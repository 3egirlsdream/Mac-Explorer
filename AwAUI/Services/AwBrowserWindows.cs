using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AwWindow = global::AwAUI.UI.Window;
using CompatMainWindow = MacExplorer.Views.MainWindow;

namespace MacExplorer.AwAUI.Services;

/// <summary>
/// Manages independent AwAUI browser windows (primary + secondary) with isolated DI scopes,
/// 1:1 Avalonia placement/offset behavior, DesktopLifetime/AwHostBridge synchronization,
/// active-route handoff, and safe close/exception/shutdown cleanup.
/// </summary>
public static class AwBrowserWindows
{
    private static readonly object Gate = new();
    private static readonly List<BrowserWindowEntry> Entries = [];
    private static readonly BrowserWindowPlacementTracker PlacementTracker = new();
    private static BrowserWindowEntry? _activeEntry;
    private static IBrowserWindowFactory _factory = DefaultBrowserWindowFactory.Instance;
    private static bool _closeAllActive;
    private static bool _closeAllStartedWithExplicitExit;
    private static bool _closeAllAdvancePosted;
    private static BrowserWindowEntry? _closeAllTarget;
    private static bool _inShutdown;

    internal static Func<bool>? KeepLastWindowInTray;
    internal static Action? AllWindowsClosed;

    internal static Action<AwWindow?>? SetHostBridgeMainWindowOverride;
    internal static Func<AwWindow?>? GetHostBridgeMainWindowOverride;
    internal static Func<bool>? IsWindowsPlatformOverride;
    internal static Action<Action>? PostToUiOverride;
    internal static Action<Exception>? OnErrorForTests;

    public static CompatMainWindow? ActiveWindow
    {
        get
        {
            lock (Gate)
                return ResolveActiveOrFallbackEntryLocked()?.CompatWindow;
        }
    }

    public static int OpenCount
    {
        get
        {
            lock (Gate)
                return Entries.Count;
        }
    }

    /// <summary>
    /// Registers the primary browser window created by <c>Program.Main</c>.
    /// Does not take ownership of the primary DI scope or replace the primary exit flow.
    /// </summary>
    public static void RegisterPrimary(AwWindow awWindow, CompatMainWindow compatWindow, MainShellView shell)
    {
        ArgumentNullException.ThrowIfNull(awWindow);
        ArgumentNullException.ThrowIfNull(compatWindow);
        ArgumentNullException.ThrowIfNull(shell);

        if (!ReferenceEquals(compatWindow.AwWindow, awWindow))
            compatWindow.AttachAwWindow(awWindow);
        shell.AttachOwnerWindow(compatWindow);

        var host = new AwBrowserWindowHost(awWindow, initiallyActive: true);
        RegisterPrimaryCore(
            host,
            compatWindow,
            shell.ActivateWindowRoutes,
            shell,
            () => shell.CanCloseEditorOverlayImmediately);
    }

    /// <summary>
    /// Opens a genuine independent secondary browser window with its own DI scope,
    /// <see cref="MainWindowViewModel"/>, <see cref="MainShellView"/>, and <see cref="CompatMainWindow"/> proxy.
    /// </summary>
    public static CompatMainWindow? Open(string? path = null)
    {
        if (App.IsShuttingDown)
            return null;

        lock (Gate)
            CancelCloseAllLocked();

        var normalizedPath = NormalizeTargetPath(path);
        var sourceEntry = ResolveSourceEntry();
        var placement = ComputePlacementForSecondary(sourceEntry);

        CreatedBrowserWindow? created = null;
        BrowserWindowEntry? entry = null;
        var registered = false;

        try
        {
            created = _factory.CreateSecondary(normalizedPath, placement);
            if (created == null)
                return null;

            if (created.AwWindow != null && !ReferenceEquals(created.CompatWindow.AwWindow, created.AwWindow))
                created.CompatWindow.AttachAwWindow(created.AwWindow);
            created.AttachOwner?.Invoke(created.CompatWindow);

            if (placement.HasExplicitPosition)
                TryApplyPosition(created.Host, placement);

            entry = new BrowserWindowEntry(
                created.Host,
                created.CompatWindow,
                created.ActivateRoutes,
                isPrimary: false,
                ownsScope: created.Scope != null,
                scope: created.Scope,
                viewModel: created.ViewModel,
                shell: created.Shell,
                services: created.Services,
                canCloseImmediately: created.CanCloseImmediately)
            {
                ApplyingInitialPlacement = true
            };

            RegisterEntry(entry, placement);
            registered = true;

            created.Host.Show();

            if (placement.HasExplicitPosition)
                TryApplyPosition(created.Host, placement);

            entry.ApplyingInitialPlacement = false;
            PlacementTracker.RecordInitial(entry.Host, placement);

            created.AfterShow?.Invoke(entry);
            ActivateEntry(entry, bringToFront: true);

            return created.CompatWindow;
        }
        catch (Exception ex)
        {
            ReportError("Failed to open new browser window", ex);

            if (registered && entry != null)
            {
                entry.ApplyingInitialPlacement = false;
                RollbackFailedEntry(entry);
            }
            else if (created != null)
            {
                CleanupUnregisteredCreation(created);
            }

            return null;
        }
    }

    /// <summary>
    /// Requests closing all open browser windows sequentially in MRU order, waiting for each
    /// window's actual <c>Closed</c> event before posting the next close. Respects unsaved-editor
    /// close cancellation and repeated close after save/discard; stops the queue if cancelled.
    /// Invokes <see cref="AllWindowsClosed"/> once no browser windows remain open.
    /// </summary>
    internal static void RequestCloseAll()
    {
        if (App.IsShuttingDown)
            return;

        BrowserWindowEntry? target;
        var invokeAllClosedImmediately = false;

        lock (Gate)
        {
            if (_closeAllActive && _closeAllStartedWithExplicitExit && !App.IsExplicitExitRequested)
                CancelCloseAllLocked();

            if (Entries.Count == 0)
            {
                CancelCloseAllLocked();
                invokeAllClosedImmediately = true;
                target = null;
            }
            else if (_closeAllActive)
            {
                target = _closeAllTarget is { IsClosed: false } current && Entries.Contains(current)
                    ? current
                    : null;
                if (target != null)
                {
                    // Already waiting on current target (e.g. unsaved editor prompt); bring it to front.
                    if (App.IsExplicitExitRequested)
                        _closeAllStartedWithExplicitExit = true;
                    target.ShowAndActivateForPrompt();
                    return;
                }

                if (_closeAllAdvancePosted)
                    return;

                target = PickNextCloseAllTargetLocked();
                _closeAllTarget = target;
            }
            else
            {
                _closeAllActive = true;
                _closeAllStartedWithExplicitExit = App.IsExplicitExitRequested;
                _closeAllAdvancePosted = false;
                target = PickNextCloseAllTargetLocked();
                _closeAllTarget = target;
            }
        }

        if (invokeAllClosedImmediately)
        {
            NotifyAllWindowsClosed();
            return;
        }

        if (target != null)
            CloseTargetForCloseAll(target);
    }

    internal static void CancelCloseAll()
    {
        lock (Gate)
            CancelCloseAllLocked();
    }

    /// <summary>
    /// Closes open secondary browser windows and cleans up tracked state.
    /// Does not replace the primary window exit flow or discard windows whose close is cancelled
    /// (for example by an unsaved editor prompt) when the application is not yet tearing down.
    /// </summary>
    public static void Shutdown()
    {
        BrowserWindowEntry[] snapshot;
        lock (Gate)
        {
            _inShutdown = true;
            CancelCloseAllLocked();
            snapshot = Entries.ToArray();
        }

        try
        {
            // Close secondary windows newest-first; never force-close the primary window here.
            for (var i = snapshot.Length - 1; i >= 0; i--)
            {
                var entry = snapshot[i];
                if (entry.IsPrimary)
                    continue;

                try
                {
                    if (!entry.IsClosed && !entry.Host.IsClosed)
                        entry.Host.Close();
                }
                catch (Exception ex)
                {
                    ReportError("Error closing secondary browser window during shutdown", ex);
                }

                // Respect cancelable close (e.g., unsaved editor prompt) unless app teardown is already underway.
                if (!entry.IsClosed && (entry.Host.IsClosed || App.IsShuttingDown))
                    FinalizeClosedEntry(entry, notifyAllClosed: false);
            }

            // Detach primary tracking only once closed or during final teardown; never dispose primary scope.
            for (var i = snapshot.Length - 1; i >= 0; i--)
            {
                var entry = snapshot[i];
                if (!entry.IsPrimary || entry.IsClosed)
                    continue;

                if (entry.Host.IsClosed || App.IsShuttingDown)
                    FinalizeClosedEntry(entry, notifyAllClosed: false);
            }
        }
        finally
        {
            bool clearDelegates;
            lock (Gate)
            {
                _inShutdown = false;
                clearDelegates = App.IsShuttingDown || Entries.Count == 0;
            }

            if (clearDelegates)
            {
                KeepLastWindowInTray = null;
                AllWindowsClosed = null;
            }
        }
    }

    internal static BrowserWindowEntry RegisterPrimaryCore(
        IBrowserWindowHost host,
        CompatMainWindow compatWindow,
        Action activateRoutes,
        MainShellView? shell = null,
        Func<bool>? canCloseImmediately = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(compatWindow);
        ArgumentNullException.ThrowIfNull(activateRoutes);

        BrowserWindowEntry? existing = null;
        lock (Gate)
        {
            existing = Entries.FirstOrDefault(e =>
                ReferenceEquals(e.Host, host)
                || (host.NativeWindow != null && ReferenceEquals(e.AwWindow, host.NativeWindow))
                || ReferenceEquals(e.CompatWindow, compatWindow));
        }

        if (existing != null)
        {
            if (!ReferenceEquals(existing.Host, host) && host is AwBrowserWindowHost duplicateAwHost)
                duplicateAwHost.DetachEvents();
            ActivateEntry(existing, bringToFront: false);
            return existing;
        }

        var entry = new BrowserWindowEntry(
            host,
            compatWindow,
            activateRoutes,
            isPrimary: true,
            ownsScope: false,
            scope: null,
            viewModel: null,
            shell: shell,
            services: App.Services,
            canCloseImmediately: canCloseImmediately ?? (shell != null ? () => shell.CanCloseEditorOverlayImmediately : null));

        RegisterEntry(entry, initialPlacement: null);
        ActivateEntry(entry, bringToFront: false);
        return entry;
    }

    internal static void SetFactoryForTests(IBrowserWindowFactory? factory)
    {
        lock (Gate)
            _factory = factory ?? DefaultBrowserWindowFactory.Instance;
    }

    internal static void ResetForTests()
    {
        BrowserWindowEntry[] snapshot;
        lock (Gate)
        {
            snapshot = Entries.ToArray();
            Entries.Clear();
            PlacementTracker.Clear();
            _activeEntry = null;
            _factory = DefaultBrowserWindowFactory.Instance;
            CancelCloseAllLocked();
            _inShutdown = false;
        }

        foreach (var entry in snapshot)
        {
            entry.DetachEvents();
            if (entry.OwnsScope)
                DisposeOwnedResources(entry);
        }

        KeepLastWindowInTray = null;
        AllWindowsClosed = null;
        SetHostBridgeMainWindowOverride = null;
        GetHostBridgeMainWindowOverride = null;
        IsWindowsPlatformOverride = null;
        PostToUiOverride = null;
        OnErrorForTests = null;
    }

    internal static bool TryGetRecordedPlacementForTests(IBrowserWindowHost host, out BrowserWindowPlacement placement)
    {
        lock (Gate)
            return PlacementTracker.TryGetNormal(host, out placement);
    }

    internal static string? NormalizeTargetPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var trimmed = path.Trim();
        if (VirtualPath.IsHomePath(trimmed)
            || VirtualPath.IsRemotePath(trimmed)
            || VirtualPath.IsPluginPath(trimmed)
            || ArchivePathHelper.IsArchivePath(trimmed)
            || TagPathHelper.TryParse(trimmed, out _)
            || AiPathHelper.IsAiPath(trimmed)
            || string.Equals(trimmed, VirtualPath.Network, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, VirtualPath.Disks, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, VirtualPath.Git, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, VirtualPath.Settings, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        try { return Path.GetFullPath(trimmed); }
        catch { return trimmed; }
    }

    private static BrowserWindowEntry? ResolveSourceEntry()
    {
        lock (Gate)
            return ResolveActiveOrFallbackEntryLocked();
    }

    private static BrowserWindowPlacement ComputePlacementForSecondary(BrowserWindowEntry? sourceEntry)
    {
        lock (Gate)
            return PlacementTracker.ComputeSecondary(sourceEntry?.Host);
    }

    private static void RegisterEntry(BrowserWindowEntry entry, BrowserWindowPlacement? initialPlacement)
    {
        entry.AttachEvents(
            onActivated: () => OnEntryActivated(entry),
            onIsActiveChanged: active => OnEntryIsActiveChanged(entry, active),
            onPositionChanged: () => OnEntryPositionChanged(entry),
            onClosingRequested: (isCancelled, cancel) => OnEntryClosingRequested(entry, isCancelled, cancel),
            onClosed: () => FinalizeClosedEntry(entry, notifyAllClosed: true));

        lock (Gate)
        {
            Entries.Add(entry);
            PlacementTracker.RecordInitial(entry.Host, initialPlacement);
        }

        EnsureInDesktopWindowList(entry.CompatWindow);
    }

    private static void OnEntryClosingRequested(BrowserWindowEntry entry, Func<bool> isCancelled, Action cancel)
    {
        entry.LastClosingCancelled = false;

        if (isCancelled())
        {
            entry.LastClosingCancelled = true;
            return;
        }

        // Unsaved editors must always prompt first via MainShellView.OnWindowClosing,
        // which may be subscribed after this handler.
        if (!entry.CanCloseImmediately())
            return;

        if (!ShouldKeepLastWindowInTray(entry))
            return;

        cancel();
        entry.LastClosingCancelled = true;
        entry.HideWindow();
    }

    private static bool ShouldKeepLastWindowInTray(BrowserWindowEntry entry)
    {
        if (!IsWindowsPlatform() || App.IsExplicitExitRequested || App.IsShuttingDown)
            return false;

        bool isLastWindow;
        lock (Gate)
        {
            isLastWindow = !Entries.Any(candidate => !ReferenceEquals(candidate, entry) && !candidate.IsClosed);
        }

        if (!isLastWindow)
            return false;

        var keepInTray = KeepLastWindowInTray;
        if (keepInTray == null)
            return false;

        try { return keepInTray(); }
        catch (Exception ex)
        {
            ReportError("KeepLastWindowInTray callback failed", ex);
            return false;
        }
    }

    private static void CloseTargetForCloseAll(BrowserWindowEntry target)
    {
        if (target.IsClosed || target.Host.IsClosed)
        {
            PostAdvanceCloseAll();
            return;
        }

        var canCloseImmediately = target.CanCloseImmediately();
        if (!canCloseImmediately)
            target.ShowAndActivateForPrompt();

        target.LastClosingCancelled = false;

        try
        {
            target.Host.Close();
        }
        catch (Exception ex)
        {
            ReportError("Error closing browser window during RequestCloseAll", ex);
            lock (Gate)
                CancelCloseAllLocked();
            return;
        }

        if (target.IsClosed)
            return;

        // If a clean window's close was cancelled (e.g. tray hide or external handler), stop the queue.
        // If an unsaved editor is open, keep waiting for MainShellView to either repeat Close() or cancel exit.
        if (canCloseImmediately && target.LastClosingCancelled)
        {
            lock (Gate)
                CancelCloseAllLocked();
            return;
        }

        lock (Gate)
        {
            if (_closeAllActive && _closeAllStartedWithExplicitExit && !App.IsExplicitExitRequested)
                CancelCloseAllLocked();
        }
    }

    private static void PostAdvanceCloseAll()
    {
        lock (Gate)
        {
            if (!_closeAllActive || _closeAllAdvancePosted)
                return;
            _closeAllAdvancePosted = true;
        }

        PostToUi(AdvanceCloseAll);
    }

    private static void AdvanceCloseAll()
    {
        BrowserWindowEntry? nextTarget;
        var invokeAllClosed = false;

        lock (Gate)
        {
            _closeAllAdvancePosted = false;
            if (!_closeAllActive || App.IsShuttingDown)
                return;

            if (_closeAllStartedWithExplicitExit && !App.IsExplicitExitRequested)
            {
                CancelCloseAllLocked();
                return;
            }

            nextTarget = PickNextCloseAllTargetLocked();
            if (nextTarget == null)
            {
                CancelCloseAllLocked();
                invokeAllClosed = !_inShutdown;
            }
            else
            {
                _closeAllTarget = nextTarget;
            }
        }

        if (invokeAllClosed)
        {
            NotifyAllWindowsClosed();
            return;
        }

        if (nextTarget != null)
            CloseTargetForCloseAll(nextTarget);
    }

    private static BrowserWindowEntry? PickNextCloseAllTargetLocked()
    {
        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            var candidate = Entries[i];
            if (!candidate.IsClosed)
                return candidate;
        }
        return null;
    }

    private static void CancelCloseAllLocked()
    {
        _closeAllActive = false;
        _closeAllStartedWithExplicitExit = false;
        _closeAllAdvancePosted = false;
        _closeAllTarget = null;
    }

    private static void NotifyAllWindowsClosed()
    {
        var handler = AllWindowsClosed;
        if (handler == null)
            return;

        try { handler(); }
        catch (Exception ex) { ReportError("Error in AllWindowsClosed handler", ex); }
    }

    private static void OnEntryActivated(BrowserWindowEntry entry)
    {
        if (entry.IsClosed || App.IsShuttingDown)
            return;

        lock (Gate)
        {
            if (!entry.ApplyingInitialPlacement)
                PlacementTracker.CaptureNormal(entry.Host);
        }

        ActivateEntry(entry, bringToFront: false);
    }

    private static void OnEntryIsActiveChanged(BrowserWindowEntry entry, bool isActive)
    {
        if (entry.IsClosed || App.IsShuttingDown)
            return;

        lock (Gate)
        {
            if (!entry.ApplyingInitialPlacement)
                PlacementTracker.CaptureNormal(entry.Host);
        }

        if (isActive)
            ActivateEntry(entry, bringToFront: false);
    }

    private static void OnEntryPositionChanged(BrowserWindowEntry entry)
    {
        if (entry.IsClosed || entry.ApplyingInitialPlacement)
            return;

        lock (Gate)
            PlacementTracker.CaptureNormal(entry.Host);
    }

    private static void ActivateEntry(BrowserWindowEntry entry, bool bringToFront)
    {
        if (entry.IsClosed)
            return;

        lock (Gate)
        {
            if (!Entries.Contains(entry))
                return;

            // Keep MRU order at the end of Entries, matching Avalonia LastOrDefault semantics.
            Entries.Remove(entry);
            Entries.Add(entry);
            _activeEntry = entry;
            if (!entry.ApplyingInitialPlacement)
                PlacementTracker.CaptureNormal(entry.Host);
        }

        EnsureInDesktopWindowList(entry.CompatWindow);
        App.DesktopLifetime.MainWindow = entry.CompatWindow;
        SetHostBridgeMainWindow(entry.AwWindow);

        if (bringToFront)
        {
            try { entry.CompatWindow.Activate(); }
            catch { }
        }

        try { entry.ActivateRoutes(); }
        catch (Exception ex) { ReportError("Error activating window routes", ex); }
    }

    private static void FinalizeClosedEntry(BrowserWindowEntry entry, bool notifyAllClosed = true)
    {
        BrowserWindowEntry? nextEntry = null;
        var shouldPostNextCloseAll = false;
        var shouldNotifyAllClosed = false;

        lock (Gate)
        {
            if (entry.IsClosed)
                return;
            entry.IsClosed = true;

            Entries.Remove(entry);
            PlacementTracker.Remove(entry.Host);
            if (ReferenceEquals(_activeEntry, entry))
                _activeEntry = null;

            nextEntry = ResolveActiveOrFallbackEntryLocked();
            if (nextEntry != null)
                _activeEntry = nextEntry;

            if (_closeAllActive)
            {
                if (_closeAllStartedWithExplicitExit && !App.IsExplicitExitRequested)
                {
                    CancelCloseAllLocked();
                }
                else if (Entries.Count == 0)
                {
                    CancelCloseAllLocked();
                }
                else if (ReferenceEquals(_closeAllTarget, entry))
                {
                    _closeAllTarget = null;
                    if (!_closeAllAdvancePosted)
                    {
                        _closeAllAdvancePosted = true;
                        shouldPostNextCloseAll = true;
                    }
                }
            }

            if (notifyAllClosed && !_inShutdown && !App.IsShuttingDown && Entries.Count == 0)
                shouldNotifyAllClosed = true;
        }

        entry.DetachEvents();
        entry.CleanupPlatformChrome();
        RemoveFromDesktopWindowList(entry.CompatWindow);

        if (nextEntry != null)
        {
            EnsureInDesktopWindowList(nextEntry.CompatWindow);
            App.DesktopLifetime.MainWindow = nextEntry.CompatWindow;
            SetHostBridgeMainWindow(nextEntry.AwWindow);
            try { nextEntry.ActivateRoutes(); }
            catch (Exception ex) { ReportError("Error restoring window routes after close", ex); }
        }
        else
        {
            var fallbackCompat = FindFallbackCompatWindow(entry.CompatWindow);
            if (fallbackCompat != null)
            {
                App.DesktopLifetime.MainWindow = fallbackCompat;
                SetHostBridgeMainWindow(fallbackCompat.AwWindow);
            }
            else
            {
                if (ReferenceEquals(App.DesktopLifetime.MainWindow, entry.CompatWindow))
                    App.DesktopLifetime.MainWindow = null;
                if (entry.AwWindow != null && ReferenceEquals(GetHostBridgeMainWindow(), entry.AwWindow))
                    SetHostBridgeMainWindow(null);
                else if (entry.AwWindow == null && SetHostBridgeMainWindowOverride != null)
                    SetHostBridgeMainWindow(null);
            }
        }

        if (entry.OwnsScope)
        {
            DisposeOwnedResources(entry);
            try { MemoryPressureRelief.Current.NotifyTabClosed(); }
            catch { }
        }

        if (shouldPostNextCloseAll)
            PostToUi(AdvanceCloseAll);
        else if (shouldNotifyAllClosed)
            NotifyAllWindowsClosed();
    }

    private static void RollbackFailedEntry(BrowserWindowEntry entry)
    {
        try
        {
            if (!entry.Host.IsClosed)
                entry.Host.Close();
        }
        catch { }

        FinalizeClosedEntry(entry, notifyAllClosed: false);
    }

    private static void CleanupUnregisteredCreation(CreatedBrowserWindow created)
    {
        try
        {
            if (created.Host is AwBrowserWindowHost awHost)
                awHost.DetachEvents();
        }
        catch { }

        try
        {
            if (!created.Host.IsClosed)
                created.Host.Close();
        }
        catch { }

        RemoveFromDesktopWindowList(created.CompatWindow);
        DisposeViewModelAndScope(created.ViewModel, created.Scope, created.Services);
    }

    private static void DisposeOwnedResources(BrowserWindowEntry entry)
    {
        if (entry.ResourcesDisposed)
            return;
        entry.ResourcesDisposed = true;
        DisposeViewModelAndScope(entry.ViewModel, entry.Scope, entry.Services);
    }

    private static void DisposeViewModelAndScope(
        MainWindowViewModel? vm,
        IServiceScope? scope,
        IServiceProvider? services)
    {
        if (vm != null)
        {
            var dragBridge = services?.GetService<IDragDropBridge>();
            foreach (var tab in vm.Tabs.ToArray())
            {
                try { tab.FileList.StopDirectoryWork(); } catch { }
                try { dragBridge?.Unregister(tab.FileList); } catch { }
                try { tab.Dispose(); } catch { }
                try { tab.FileList.Dispose(); } catch { }
            }
            if (vm is IDisposable disposableVm)
            {
                try { disposableVm.Dispose(); } catch { }
            }
        }

        if (scope != null)
        {
            try { scope.Dispose(); } catch { }
        }
    }

    private static BrowserWindowEntry? ResolveActiveOrFallbackEntryLocked()
    {
        if (_activeEntry != null && !_activeEntry.IsClosed && Entries.Contains(_activeEntry))
            return _activeEntry;

        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            var candidate = Entries[i];
            if (!candidate.IsClosed && candidate.Host.IsActive && candidate.Host.IsVisible)
                return candidate;
        }

        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            var candidate = Entries[i];
            if (!candidate.IsClosed && candidate.Host.IsVisible)
                return candidate;
        }

        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            var candidate = Entries[i];
            if (!candidate.IsClosed)
                return candidate;
        }

        return null;
    }

    private static CompatMainWindow? FindFallbackCompatWindow(CompatMainWindow closedWindow)
    {
        var list = App.DesktopLifetime.WindowList;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i] is CompatMainWindow candidate && !ReferenceEquals(candidate, closedWindow))
                return candidate;
        }
        return null;
    }

    private static void EnsureInDesktopWindowList(CompatMainWindow window)
    {
        if (!App.DesktopLifetime.WindowList.Contains(window))
            App.DesktopLifetime.WindowList.Add(window);
    }

    private static void RemoveFromDesktopWindowList(CompatMainWindow window)
    {
        App.DesktopLifetime.WindowList.Remove(window);
    }

    private static void SetHostBridgeMainWindow(AwWindow? window)
    {
        if (SetHostBridgeMainWindowOverride != null)
        {
            SetHostBridgeMainWindowOverride(window);
            return;
        }

        AwHostBridge.MainWindow = window;
    }

    private static AwWindow? GetHostBridgeMainWindow()
        => GetHostBridgeMainWindowOverride != null
            ? GetHostBridgeMainWindowOverride()
            : AwHostBridge.MainWindow;

    private static bool IsWindowsPlatform()
        => IsWindowsPlatformOverride?.Invoke() ?? OperatingSystem.IsWindows();

    private static void PostToUi(Action action)
    {
        if (PostToUiOverride != null)
        {
            PostToUiOverride(action);
            return;
        }
        Dispatcher.UIThread.Post(action);
    }

    private static void TryApplyPosition(IBrowserWindowHost host, BrowserWindowPlacement placement)
    {
        try { host.SetPosition(placement.PositionX, placement.PositionY); }
        catch { }
    }

    private static void ReportError(string message, Exception ex)
    {
        OnErrorForTests?.Invoke(ex);
        try
        {
            App.Services?.GetService<ILoggerFactory>()
                ?.CreateLogger("MacExplorer.AwAUI.Services.AwBrowserWindows")
                ?.LogError(ex, "{Message}", message);
        }
        catch { }
    }

    internal sealed class BrowserWindowClosingArgs
    {
        public bool Cancel { get; set; }
    }

    internal interface IBrowserWindowCloseHooks
    {
        event Action<BrowserWindowClosingArgs>? ClosingRequested;
        void Hide();
        void ShowAndActivate();
    }

    internal sealed class BrowserWindowEntry
    {
        private Action? _onActivated;
        private Action<bool>? _onIsActiveChanged;
        private Action? _onPositionChanged;
        private Action? _onClosed;
        private Action<WindowClosingEventArgs>? _onNativeClosingRequested;
        private Action<BrowserWindowClosingArgs>? _onHookClosingRequested;
        private readonly Func<bool>? _canCloseImmediately;
        private bool _eventsAttached;
#if !WINDOWS
        internal global::AwAUI.MacOS.MacWindow? MacWindow;
#endif

        public BrowserWindowEntry(
            IBrowserWindowHost host,
            CompatMainWindow compatWindow,
            Action activateRoutes,
            bool isPrimary,
            bool ownsScope,
            IServiceScope? scope,
            MainWindowViewModel? viewModel,
            MainShellView? shell,
            IServiceProvider? services,
            Func<bool>? canCloseImmediately = null)
        {
            Host = host;
            CompatWindow = compatWindow;
            ActivateRoutes = activateRoutes;
            IsPrimary = isPrimary;
            OwnsScope = ownsScope;
            Scope = scope;
            ViewModel = viewModel;
            Shell = shell;
            Services = services;
            _canCloseImmediately = canCloseImmediately;
        }

        public IBrowserWindowHost Host { get; }
        public AwWindow? AwWindow => Host.NativeWindow;
        public CompatMainWindow CompatWindow { get; }
        public Action ActivateRoutes { get; }
        public bool IsPrimary { get; }
        public bool OwnsScope { get; }
        public IServiceScope? Scope { get; }
        public MainWindowViewModel? ViewModel { get; }
        public MainShellView? Shell { get; }
        public IServiceProvider? Services { get; }
        public bool IsClosed { get; set; }
        public bool ResourcesDisposed { get; set; }
        public bool ApplyingInitialPlacement { get; set; }
        public bool LastClosingCancelled { get; set; }

        public bool CanCloseImmediately()
        {
            if (_canCloseImmediately != null)
                return _canCloseImmediately();
            return Shell?.CanCloseEditorOverlayImmediately ?? true;
        }

        public void HideWindow()
        {
            try
            {
                if (AwWindow != null)
                    AwWindow.Hide();
                else if (Host is IBrowserWindowCloseHooks closeHooks)
                    closeHooks.Hide();
            }
            catch { }
        }

        public void ShowAndActivateForPrompt()
        {
            try
            {
                if (AwWindow != null)
                {
                    if (AwWindow.WindowState == WindowState.Minimized)
                        AwWindow.WindowState = WindowState.Normal;
                    if (!AwWindow.IsVisible)
                        AwWindow.Show();
                    CompatWindow.Activate();
                }
                else if (Host is IBrowserWindowCloseHooks closeHooks)
                {
                    closeHooks.ShowAndActivate();
                }
            }
            catch { }
        }

        public void AttachEvents(
            Action onActivated,
            Action<bool> onIsActiveChanged,
            Action onPositionChanged,
            Action<Func<bool>, Action> onClosingRequested,
            Action onClosed)
        {
            if (_eventsAttached)
                return;
            _eventsAttached = true;
            _onActivated = onActivated;
            _onIsActiveChanged = onIsActiveChanged;
            _onPositionChanged = onPositionChanged;
            _onClosed = onClosed;

            Host.Activated += onActivated;
            Host.IsActiveChanged += onIsActiveChanged;
            Host.PositionChanged += onPositionChanged;
            Host.Closed += onClosed;

            if (AwWindow != null)
            {
                _onNativeClosingRequested = args => onClosingRequested(() => args.Cancel, () => args.Cancel = true);
                AwWindow.ClosingRequested += _onNativeClosingRequested;
            }
            else if (Host is IBrowserWindowCloseHooks closeHooks)
            {
                _onHookClosingRequested = args => onClosingRequested(() => args.Cancel, () => args.Cancel = true);
                closeHooks.ClosingRequested += _onHookClosingRequested;
            }
        }

        public void DetachEvents()
        {
            if (!_eventsAttached)
                return;
            _eventsAttached = false;

            if (_onActivated != null) Host.Activated -= _onActivated;
            if (_onIsActiveChanged != null) Host.IsActiveChanged -= _onIsActiveChanged;
            if (_onPositionChanged != null) Host.PositionChanged -= _onPositionChanged;
            if (_onClosed != null) Host.Closed -= _onClosed;

            if (AwWindow != null && _onNativeClosingRequested != null)
                AwWindow.ClosingRequested -= _onNativeClosingRequested;
            else if (Host is IBrowserWindowCloseHooks closeHooks && _onHookClosingRequested != null)
                closeHooks.ClosingRequested -= _onHookClosingRequested;

            _onActivated = null;
            _onIsActiveChanged = null;
            _onPositionChanged = null;
            _onClosed = null;
            _onNativeClosingRequested = null;
            _onHookClosingRequested = null;

            if (Host is AwBrowserWindowHost awHost)
                awHost.DetachEvents();
        }

        public void CleanupPlatformChrome()
        {
#if !WINDOWS
            if (IsPrimary || MacWindow == null)
                return;

            var mac = MacWindow;
            MacWindow = null;
            try
            {
                global::MacExplorer.AwAUI.Platform.MacOS.MacWindowChromeBridge.DetachBrowserDrag(mac);
            }
            catch { }
#endif
        }
    }

    internal sealed record CreatedBrowserWindow(
        IBrowserWindowHost Host,
        AwWindow? AwWindow,
        CompatMainWindow CompatWindow,
        Action ActivateRoutes,
        IServiceScope? Scope,
        MainWindowViewModel? ViewModel,
        MainShellView? Shell,
        IServiceProvider? Services,
        Action<CompatMainWindow>? AttachOwner,
        Action<BrowserWindowEntry>? AfterShow,
        Func<bool>? CanCloseImmediately = null);

    internal interface IBrowserWindowFactory
    {
        CreatedBrowserWindow? CreateSecondary(string? normalizedPath, BrowserWindowPlacement placement);
    }

    private sealed class DefaultBrowserWindowFactory : IBrowserWindowFactory
    {
        public static readonly DefaultBrowserWindowFactory Instance = new();

        public CreatedBrowserWindow? CreateSecondary(string? normalizedPath, BrowserWindowPlacement placement)
        {
            var services = App.Services;
            if (services == null)
                return null;

            IServiceScope? scope = null;
            MainWindowViewModel? vm = null;
            AwWindow? awWindow = null;

            try
            {
                scope = services.CreateScope();
                vm = scope.ServiceProvider.GetRequiredService<MainWindowViewModel>();

                if (!string.IsNullOrEmpty(normalizedPath)
                    && Path.IsPathFullyQualified(normalizedPath)
                    && (!DistributionChannel.IsAppStore || DirectoryAccess.Current.CanAccess(normalizedPath)))
                {
                    vm.FileList.PrepareInitialDirectoryView();
                }

                var shell = new MainShellView(
                    vm,
                    services,
                    captureDir: null,
                    verifyInteractions: false,
                    realTestIpcDir: null,
                    initialPath: normalizedPath,
                    initialReveal: false);

                var compatWindow = new CompatMainWindow();
                compatWindow.DataContext = vm;
                var isDark = services.GetService<IThemeService>()?.IsDarkMode ?? ThemeStylesheet.IsDark;
                var width = placement.NormalWidth > 0 ? placement.NormalWidth : BrowserWindowPlacementMath.DefaultWidth;
                var height = placement.NormalHeight > 0 ? placement.NormalHeight : BrowserWindowPlacementMath.DefaultHeight;

                var options = new WindowOptions
                {
                    Title = AppBranding.Name,
                    Size = new Size((float)width, (float)height),
                    MinWidth = (float)BrowserWindowPlacementMath.DefaultMinWidth,
                    MinHeight = (float)BrowserWindowPlacementMath.DefaultMinHeight,
                    Decorations = WindowDecorations.ExtendClientArea,
                    StartupLocation = placement.HasExplicitPosition
                        ? WindowStartupLocation.Manual
                        : WindowStartupLocation.CenterScreen,
                    Resizable = true,
                    ShowInTaskbar = true,
                    Topmost = false,
                    Theme = isDark ? WindowTheme.Dark : WindowTheme.Light
                };

                awWindow = new AwWindow(options)
                {
                    Content = shell
                };

                var host = new AwBrowserWindowHost(awWindow, initiallyActive: false);

                return new CreatedBrowserWindow(
                    host,
                    awWindow,
                    compatWindow,
                    shell.ActivateWindowRoutes,
                    scope,
                    vm,
                    shell,
                    services,
                    owner => shell.AttachOwnerWindow(owner),
                    entry => PreparePlatformChrome(awWindow, shell, entry),
                    () => shell.CanCloseEditorOverlayImmediately);
            }
            catch
            {
                if (awWindow != null)
                {
                    try
                    {
                        if (!awWindow.IsClosed)
                            awWindow.Close();
                    }
                    catch { }
                }

                DisposeViewModelAndScope(vm, scope, services);
                throw;
            }
        }

        private static void PreparePlatformChrome(AwWindow awWindow, MainShellView shell, BrowserWindowEntry entry)
        {
#if !WINDOWS
            void AttachMacChrome()
            {
                if (entry.IsClosed || awWindow.IsClosed || entry.MacWindow != null)
                    return;

                if (awWindow.Host?.Window is not global::AwAUI.MacOS.MacWindow macWindow)
                    return;

                entry.MacWindow = macWindow;
                // Install background-drag NSView subclass BEFORE me_window_chrome_prepare attaches KVO.
                global::MacExplorer.AwAUI.Platform.MacOS.MacWindowChromeBridge.PrepareBrowserDrag(
                    macWindow, shell.CanBeginBackgroundFileDragAt);
                global::MacExplorer.AwAUI.Platform.MacOS.MacWindowChromeBridge.PrepareWindow(macWindow);
                Dispatcher.UIThread.Post(() =>
                {
                    if (entry.IsClosed || awWindow.IsClosed)
                        return;
                    global::MacExplorer.AwAUI.Platform.MacOS.MacWindowChromeBridge.PrepareWindow(macWindow);
                    global::MacExplorer.AwAUI.Platform.MacOS.MacWindowChromeBridge.UpdateShadow(macWindow, 14, true);
                });
            }

            AttachMacChrome();
            if (entry.MacWindow == null)
                Dispatcher.UIThread.Post(AttachMacChrome);
#endif
        }
    }
}
