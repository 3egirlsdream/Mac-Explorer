using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class StartupSessionParityTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly IServiceProvider? _savedServices;
    private readonly FeatureAccessService? _savedFeatureAccess;
    private readonly Avalonia.Controls.Window? _savedMainWindow;
    private readonly Avalonia.Controls.Window[] _savedWindowList;
    private readonly Action<int>? _savedShutdownAction;
    private readonly bool _savedShuttingDown;
    private readonly bool _savedExplicitExit;
    private readonly bool _savedBrowserLifetimeActive;
    private readonly List<MainShellView> _shellsToClean = [];
    private readonly List<IServiceScope> _scopesToClean = [];
    private readonly List<ServiceProvider> _providersToClean = [];

    public StartupSessionParityTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "fkfinder-startup-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);

        _savedServices = App.Services;
        _savedFeatureAccess = FeatureAccess.Current;
        _savedMainWindow = App.DesktopLifetime.MainWindow;
        _savedWindowList = App.DesktopLifetime.WindowList.ToArray();
        _savedShutdownAction = App.DesktopLifetime.ShutdownAction;
        _savedShuttingDown = App.IsShuttingDown;
        _savedExplicitExit = App.IsExplicitExitRequested;
        _savedBrowserLifetimeActive = App.BrowserLifetimeActive;

        FeatureAccess.Current = null;
        App.DesktopLifetime.MainWindow = null;
        App.DesktopLifetime.WindowList.Clear();
        App.DesktopLifetime.ShutdownAction = null;
        App.IsShuttingDown = false;
        App.IsExplicitExitRequested = false;
        App.BrowserLifetimeActive = false;
        AwBrowserWindows.ResetForTests();
        App.ResetSessionStateForTests();
    }

    public void Dispose()
    {
        foreach (var shell in _shellsToClean)
        {
            try { shell.DisposeSessionForTests(); } catch { }
        }
        foreach (var scope in _scopesToClean)
        {
            try { scope.Dispose(); } catch { }
        }
        foreach (var provider in _providersToClean)
        {
            try { provider.Dispose(); } catch { }
        }

        App.ResetSessionStateForTests();
        AwBrowserWindows.ResetForTests();
        FeatureAccess.Current = _savedFeatureAccess;
        App.Services = _savedServices!;
        App.DesktopLifetime.WindowList.Clear();
        foreach (var w in _savedWindowList)
            App.DesktopLifetime.WindowList.Add(w);
        App.DesktopLifetime.MainWindow = _savedMainWindow;
        App.DesktopLifetime.ShutdownAction = _savedShutdownAction;
        App.IsShuttingDown = _savedShuttingDown;
        App.IsExplicitExitRequested = _savedExplicitExit;
        App.BrowserLifetimeActive = _savedBrowserLifetimeActive;

        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void RestoreFolderTabsDefault_IsFalse_InSettingsViewAndCoordinator_AndPreservesHistoricalTrue()
    {
        var settings = new InMemorySettingsService();
        var provider = CreateTestServices(settings);
        using var scope = provider.CreateScope();
        var fileList = scope.ServiceProvider.GetRequiredService<FileListViewModel>();

        Assert.False(TabGroupCoordinator.IsSessionRestoreEnabled(settings));

        var settingsViewDefault = new AwSettingsView(fileList, provider, onBack: () => { });
        Assert.False(ReadSettingsViewRestoreTabsFlag(settingsViewDefault));

        // Historical Avalonia setting ("restore_folder_tabs" = true) must be preserved.
        settings.Set(FolderTabSession.EnabledKey, true);
        Assert.True(TabGroupCoordinator.IsSessionRestoreEnabled(settings));

        var settingsViewEnabled = new AwSettingsView(fileList, provider, onBack: () => { });
        Assert.True(ReadSettingsViewRestoreTabsFlag(settingsViewEnabled));
    }

    [Fact]
    public async Task TwoWindows_SaveAndColdRestore_PreservesGroupsSplitLayoutPathsActiveTabsViewsAndSidebars()
    {
        var dirA = CreateDir("win0-a");
        var dirB = CreateDir("win0-b");
        var dirC = CreateDir("win0-c");
        var dirD = CreateDir("win1-d");
        var dirE = CreateDir("win1-e");

        var settings = new InMemorySettingsService();
        settings.Set(FolderTabSession.EnabledKey, true);
        var saveProvider = CreateTestServices(settings);
        App.Services = saveProvider;

        // Window 0: 3 tabs, named group with TwoColumns split (active slot 1),
        // distinct views/sort/info panel, single sidebar closed, split sidebar open on tab 1.
        var win0 = CreateShell(saveProvider, initialPath: dirA, allowSessionRestore: false);
        await win0.RestoredFolderTabsTask;
        win0.ViewModelForSession.FileList.SetViewMode(ViewMode.Grid);
        win0.ViewModelForSession.FileList.GroupField = GroupField.Type;
        win0.ViewModelForSession.FileList.SetSort(SortField.Size, ascending: false);
        win0.ViewModelForSession.FileList.IsInfoPanelVisible = true;

        var tab0B = AddFolderTab(saveProvider, win0);
        await tab0B.FileList.NavigateToAsync(dirB);
        tab0B.FileList.SetViewMode(ViewMode.Column);
        tab0B.IsSplitSidebarOpen = true;

        var tab0C = AddFolderTab(saveProvider, win0);
        await tab0C.FileList.NavigateToAsync(dirC);
        tab0C.FileList.SetViewMode(ViewMode.List);

        // Set single-pane sidebar closed before entering split view (matches real user workflow).
        SetSingleSidebarOpen(win0, open: false);

        var tab0A = win0.ViewModelForSession.Tabs[0];
        var group0 = win0.ViewModelForSession.CreateGroup([tab0A, tab0B], "WorkSplit");
        win0.ViewModelForSession.SelectedTab = tab0B;
        win0.ViewModelForSession.SetPaneLayout(PaneLayout.TwoColumns);
        win0.ViewModelForSession.ActivatePane(tab0B);

        // Window 1 (active): 2 tabs, Tree + Gallery views, active tab index 1, single sidebar open.
        var win1 = CreateShell(saveProvider, initialPath: dirD, allowSessionRestore: false);
        await win1.RestoredFolderTabsTask;
        win1.ViewModelForSession.FileList.SetViewMode(ViewMode.Tree);

        var tab1E = AddFolderTab(saveProvider, win1);
        await tab1E.FileList.NavigateToAsync(dirE);
        tab1E.FileList.SetViewMode(ViewMode.Gallery);
        win1.ViewModelForSession.SelectedTab = tab1E;
        SetSingleSidebarOpen(win1, open: true);

        App.RecordActiveShellWindow(win1);

        // Simulate app shutdown / explicit exit save while both windows are open.
        App.RequestExplicitExit();

        // Subsequent individual closes during explicit exit must NOT overwrite the 2-window snapshot.
        win1.HandleWindowClosingForSession(cancelled: false, hiddenForTray: false, settings);
        win0.HandleWindowClosingForSession(cancelled: false, hiddenForTray: false, settings);

        // Verify persisted using shared FolderTabSession.SessionKey and readable by FolderWindowSession.Read.
        var rawJson = settings.Get(FolderTabSession.SessionKey);
        Assert.False(string.IsNullOrWhiteSpace(rawJson));
        var persisted = FolderWindowSession.Read(settings, TabGroupCoordinator.CanRestoreFolder);
        Assert.NotNull(persisted);
        Assert.Equal(2, persisted!.Windows.Length);
        Assert.Equal(1, persisted.SelectedWindowIndex);

        // Cold startup restore into fresh shells with a brand-new empty IDirectoryPreferencesService
        // (sharing ONLY settings) to prove views/sort/info panel come strictly from FolderWindowSession.
        win0.DisposeSessionForTests();
        win1.DisposeSessionForTests();
        App.IsShuttingDown = false;
        App.IsExplicitExitRequested = false;
        App.BrowserLifetimeActive = false;
        App.ResetSessionStateForTests();

        var restoreProvider = CreateTestServices(settings);
        App.Services = restoreProvider;

        var restoredSiblings = new List<MainShellView>();
        App.OpenRestoredWindowOverride = session =>
        {
            var sibling = CreateShell(restoreProvider, explicitSession: session);
            restoredSiblings.Add(sibling);
            return sibling;
        };

        var primaryRestored = CreateShell(restoreProvider, initialPath: null, allowSessionRestore: null);
        await primaryRestored.RestoredFolderTabsTask;

        Assert.NotNull(primaryRestored.PendingRestoredSiblingWindows);
        primaryRestored.FlushPendingRestoredSiblingWindows();

        // Calling Flush again must NOT spawn duplicate windows.
        primaryRestored.FlushPendingRestoredSiblingWindows();
        var siblingRestored = Assert.Single(restoredSiblings);
        await siblingRestored.RestoredFolderTabsTask;
        Assert.Null(siblingRestored.PendingRestoredSiblingWindows);

        // Primary restored window corresponds to saved active Window 1.
        Assert.Equal([dirD, dirE], primaryRestored.ViewModelForSession.Tabs.Select(t => t.FileList.CurrentPath).ToArray());
        Assert.Equal(1, primaryRestored.ViewModelForSession.Tabs.IndexOf(primaryRestored.ViewModelForSession.SelectedTab!));
        Assert.Equal(ViewMode.Tree, primaryRestored.ViewModelForSession.Tabs[0].FileList.ViewMode);
        Assert.Equal(ViewMode.Gallery, primaryRestored.ViewModelForSession.Tabs[1].FileList.ViewMode);
        Assert.True(primaryRestored.IsSingleSidebarOpenForSession);

        // Sibling restored window corresponds to saved Window 0 (groups, split layout, views, sidebars).
        var vm0 = siblingRestored.ViewModelForSession;
        Assert.Equal([dirA, dirB, dirC], vm0.Tabs.Select(t => t.FileList.CurrentPath).ToArray());
        Assert.Equal(1, vm0.Tabs.IndexOf(vm0.SelectedTab!));

        var restoredGroup = Assert.Single(vm0.Groups);
        Assert.Equal("WorkSplit", restoredGroup.Name);
        Assert.Equal(group0.ColorIndex, restoredGroup.ColorIndex);
        Assert.Equal(PaneLayout.TwoColumns, vm0.PaneLayout);
        Assert.Equal(2, vm0.VisiblePanes.Count);
        Assert.Same(vm0.Tabs[1], vm0.SelectedTab);
        Assert.Equal(PaneLayoutMode.SplitHorizontal, siblingRestored.CurrentPaneLayoutMode);
        Assert.Equal(vm0.ActivePaneSlotIndex, siblingRestored.ActivePaneIndexForSession);

        Assert.Equal(ViewMode.Grid, vm0.Tabs[0].FileList.ViewMode);
        Assert.Equal(GroupField.Type, vm0.Tabs[0].FileList.GroupField);
        Assert.Equal(SortField.Size, vm0.Tabs[0].FileList.SortField);
        Assert.False(vm0.Tabs[0].FileList.SortAscending);
        Assert.True(vm0.Tabs[0].FileList.IsInfoPanelVisible);
        Assert.Equal(ViewMode.Column, vm0.Tabs[1].FileList.ViewMode);
        Assert.Equal(ViewMode.List, vm0.Tabs[2].FileList.ViewMode);

        Assert.False(siblingRestored.IsSingleSidebarOpenForSession);
        Assert.False(vm0.Tabs[0].IsSplitSidebarOpen);
        Assert.True(vm0.Tabs[1].IsSplitSidebarOpen);
        Assert.False(vm0.Tabs[2].IsSplitSidebarOpen);
    }

    [Fact]
    public async Task DisabledRestoreToggle_DoesNotRestoreSavedSessionOrOpenSiblingWindows()
    {
        var dirA = CreateDir("disabled-a");
        var dirB = CreateDir("disabled-b");

        var settings = new InMemorySettingsService();
        settings.Set(FolderTabSession.EnabledKey, true);
        TabGroupCoordinator.SaveWindowSession(
            settings,
            [
                FolderTabSession.Capture([dirA], 0, sidebarOpen: false),
                FolderTabSession.Capture([dirB], 0, sidebarOpen: false)
            ],
            selectedWindowIndex: 1);

        // Turn off restore toggle (also covers default-off state).
        settings.Set(FolderTabSession.EnabledKey, false);

        var provider = CreateTestServices(settings);
        App.Services = provider;

        var siblingOpens = 0;
        App.OpenRestoredWindowOverride = _ => { siblingOpens++; return null; };

        var shell = CreateShell(provider, initialPath: null, allowSessionRestore: null);
        await shell.RestoredFolderTabsTask;
        shell.FlushPendingRestoredSiblingWindows();

        Assert.Equal(0, siblingOpens);
        Assert.Null(shell.PendingRestoredSiblingWindows);
        Assert.Single(shell.ViewModelForSession.Tabs);
        Assert.NotEqual(dirA, shell.ViewModelForSession.FileList.CurrentPath);
        Assert.NotEqual(dirB, shell.ViewModelForSession.FileList.CurrentPath);
        Assert.True(shell.IsSingleSidebarOpenForSession);
    }

    [Fact]
    public async Task ExplicitOpenDirectory_TakesPriorityOverSavedMultiWindowSession()
    {
        var savedDirA = CreateDir("saved-a");
        var savedDirB = CreateDir("saved-b");
        var explicitDir = CreateDir("explicit-target");

        var settings = new InMemorySettingsService();
        settings.Set(FolderTabSession.EnabledKey, true);
        TabGroupCoordinator.SaveWindowSession(
            settings,
            [
                FolderTabSession.Capture([savedDirA], 0, sidebarOpen: false),
                FolderTabSession.Capture([savedDirB], 0, sidebarOpen: false)
            ],
            selectedWindowIndex: 1);

        var provider = CreateTestServices(settings);
        App.Services = provider;

        var siblingOpens = 0;
        App.OpenRestoredWindowOverride = _ => { siblingOpens++; return null; };

        var shell = CreateShell(provider, initialPath: explicitDir, allowSessionRestore: null);
        await shell.RestoredFolderTabsTask;
        shell.FlushPendingRestoredSiblingWindows();

        Assert.Equal(0, siblingOpens);
        Assert.Null(shell.PendingRestoredSiblingWindows);
        Assert.Single(shell.ViewModelForSession.Tabs);
        Assert.Equal(explicitDir, shell.ViewModelForSession.FileList.CurrentPath);
        Assert.True(shell.IsSingleSidebarOpenForSession);
    }

    [Fact]
    public async Task IndividualLastWindowClose_SavesOnlyLastWindow_AndZeroWindowShutdownPreservesIt()
    {
        var dirA = CreateDir("close-a");
        var dirB = CreateDir("close-b");
        var dirC = CreateDir("close-c");

        var settings = new InMemorySettingsService();
        settings.Set(FolderTabSession.EnabledKey, true);
        var provider = CreateTestServices(settings);
        App.Services = provider;

        var win0 = CreateShell(provider, initialPath: dirA, allowSessionRestore: false);
        await win0.RestoredFolderTabsTask;

        var win1 = CreateShell(provider, initialPath: dirB, allowSessionRestore: false);
        await win1.RestoredFolderTabsTask;
        var tab1C = AddFolderTab(provider, win1);
        await tab1C.FileList.NavigateToAsync(dirC);
        win1.ViewModelForSession.SelectedTab = tab1C;

        // Closing win0 while win1 is still open must NOT save win0 alone.
        win0.HandleWindowClosingForSession(cancelled: false, hiddenForTray: false, settings);
        win0.DisposeSessionForTests();
        Assert.Null(FolderWindowSession.Read(settings, TabGroupCoordinator.CanRestoreFolder));

        // Closing win1 (the last open window) saves only win1.
        win1.HandleWindowClosingForSession(cancelled: false, hiddenForTray: false, settings);
        win1.DisposeSessionForTests();

        var afterLastClose = FolderWindowSession.Read(settings, TabGroupCoordinator.CanRestoreFolder);
        Assert.NotNull(afterLastClose);
        Assert.Single(afterLastClose!.Windows);
        Assert.Equal([dirB, dirC], afterLastClose.Windows[0].Paths);
        Assert.Equal(1, afterLastClose.Windows[0].SelectedIndex);

        // Quitting with 0 open windows must preserve that last-closed window session.
        App.BeginShutdown();
        var afterQuit = FolderWindowSession.Read(settings, TabGroupCoordinator.CanRestoreFolder);
        Assert.NotNull(afterQuit);
        Assert.Single(afterQuit!.Windows);
        Assert.Equal([dirB, dirC], afterQuit.Windows[0].Paths);
        Assert.Equal(1, afterQuit.Windows[0].SelectedIndex);
    }

    [Fact]
    public async Task TrayHiddenLastWindow_SavesSession_AndShutdownDoesNotOverwrite()
    {
        var dirA = CreateDir("tray-a");
        var dirB = CreateDir("tray-b");

        var settings = new InMemorySettingsService();
        settings.Set(FolderTabSession.EnabledKey, true);
        var provider = CreateTestServices(settings);
        App.Services = provider;

        var win = CreateShell(provider, initialPath: dirA, allowSessionRestore: false);
        await win.RestoredFolderTabsTask;
        var tabB = AddFolderTab(provider, win);
        await tabB.FileList.NavigateToAsync(dirB);
        win.ViewModelForSession.SelectedTab = tabB;

        // Simulate Windows tray-resident hide on last window close.
        win.HandleWindowClosingForSession(cancelled: true, hiddenForTray: true, settings);
        Assert.True(win.IsHiddenForTrayResident);

        var afterTrayHide = FolderWindowSession.Read(settings, TabGroupCoordinator.CanRestoreFolder);
        Assert.NotNull(afterTrayHide);
        Assert.Single(afterTrayHide!.Windows);
        Assert.Equal([dirA, dirB], afterTrayHide.Windows[0].Paths);
        Assert.Equal(1, afterTrayHide.Windows[0].SelectedIndex);

        // Subsequent shutdown while hidden in tray keeps the saved snapshot.
        App.BeginShutdown();
        var afterShutdown = FolderWindowSession.Read(settings, TabGroupCoordinator.CanRestoreFolder);
        Assert.NotNull(afterShutdown);
        Assert.Equal([dirA, dirB], afterShutdown!.Windows[0].Paths);
    }

    [Fact]
    public async Task NormalNewWindowAfterStartup_DoesNotReTriggerSessionRestore()
    {
        var savedDirA = CreateDir("noreopen-a");
        var savedDirB = CreateDir("noreopen-b");

        var settings = new InMemorySettingsService();
        settings.Set(FolderTabSession.EnabledKey, true);
        TabGroupCoordinator.SaveWindowSession(
            settings,
            [
                FolderTabSession.Capture([savedDirA], 0),
                FolderTabSession.Capture([savedDirB], 0)
            ],
            selectedWindowIndex: 0);

        var provider = CreateTestServices(settings);
        App.Services = provider;

        var primary = CreateShell(provider, initialPath: null, allowSessionRestore: null);
        await primary.RestoredFolderTabsTask;
        Assert.Equal([savedDirA], primary.ViewModelForSession.Tabs.Select(t => t.FileList.CurrentPath).ToArray());

        // Subsequent user-opened new window (initialPath: null, BrowserLifetimeActive = true) must NOT restore saved session again.
        App.BrowserLifetimeActive = true;
        var extra = CreateShell(provider, initialPath: null, allowSessionRestore: null);
        await extra.RestoredFolderTabsTask;

        Assert.Null(extra.PendingRestoredSiblingWindows);
        Assert.Single(extra.ViewModelForSession.Tabs);
        Assert.NotEqual(savedDirA, extra.ViewModelForSession.FileList.CurrentPath);
        Assert.NotEqual(savedDirB, extra.ViewModelForSession.FileList.CurrentPath);
    }

    [Fact]
    public async Task DefaultStartup_WithoutInitialPathOrRestore_OpensHomeWorkbench()
    {
        var settings = new InMemorySettingsService();
        var provider = CreateTestServices(settings);
        App.Services = provider;

        var shell = CreateShell(provider, initialPath: null, allowSessionRestore: null);
        await shell.RestoredFolderTabsTask;

        Assert.Single(shell.ViewModelForSession.Tabs);
        Assert.True(shell.ViewModelForSession.FileList.IsHomePage);
        Assert.Equal("Home", shell.ActivePageForTests);
    }

    private string CreateDir(string name)
    {
        var path = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "sample.txt"), name);
        return path;
    }

    private ServiceProvider CreateTestServices(ISettingsService settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<IFileService>(new TempLocalFileService(_tempRoot));
        services.AddSingleton<IDirectoryPreferencesService>(new InMemoryDirectoryPreferencesService());
        services.AddTransient<FileListColumnLayoutService>();
        services.AddScoped<NavigationViewModel>();
        services.AddScoped<FileOpsViewModel>();
        services.AddScoped<SearchViewModel>();
        services.AddScoped<ArchiveViewModel>();
        services.AddScoped<AiViewModel>();
        services.AddScoped<PinnedFoldersViewModel>();
        services.AddScoped<SortFilterViewModel>();
        services.AddScoped<FileListViewModel>(sp =>
        {
            var vm = new FileListViewModel(
                sp.GetRequiredService<NavigationViewModel>(),
                sp.GetRequiredService<FileOpsViewModel>(),
                sp.GetRequiredService<SearchViewModel>(),
                sp.GetRequiredService<ArchiveViewModel>(),
                sp.GetRequiredService<AiViewModel>(),
                sp.GetRequiredService<PinnedFoldersViewModel>(),
                sp.GetRequiredService<SortFilterViewModel>(),
                sp.GetRequiredService<IFileService>(),
                settingsService: sp.GetRequiredService<ISettingsService>());
            vm.UseColumnLayoutService(sp.GetRequiredService<FileListColumnLayoutService>());
            vm.UseDirectoryPreferences(sp.GetRequiredService<IDirectoryPreferencesService>());
            return vm;
        });
        services.AddScoped<MainWindowViewModel>();
        var provider = services.BuildServiceProvider();
        _providersToClean.Add(provider);
        return provider;
    }

    private MainShellView CreateShell(
        ServiceProvider provider,
        string? initialPath = null,
        bool? allowSessionRestore = null,
        FolderTabSession? explicitSession = null)
    {
        var scope = provider.CreateScope();
        _scopesToClean.Add(scope);
        var vm = scope.ServiceProvider.GetRequiredService<MainWindowViewModel>();
        var shell = new MainShellView(
            vm,
            provider,
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: initialPath,
            initialReveal: false,
            allowSessionRestore: allowSessionRestore,
            explicitSession: explicitSession);
        _shellsToClean.Add(shell);
        return shell;
    }

    private ExplorerTabViewModel AddFolderTab(ServiceProvider provider, MainShellView shell)
    {
        var scope = provider.CreateScope();
        _scopesToClean.Add(scope);
        var list = scope.ServiceProvider.GetRequiredService<FileListViewModel>();
        return shell.ViewModelForSession.AddTab(list, select: false, inheritGroup: false);
    }

    private static void SetSingleSidebarOpen(MainShellView shell, bool open)
    {
        var method = typeof(MainShellView).GetMethod("SetRailMode", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(shell, [!open]);
    }

    private static bool ReadSettingsViewRestoreTabsFlag(AwSettingsView view)
    {
        var field = typeof(AwSettingsView).GetField("_restoreTabs", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<bool>(field!.GetValue(view));
    }

    private sealed class InMemorySettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public event Action<string>? SettingChanged;

        public string? Get(string key) => _values.TryGetValue(key, out var val) ? val : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw))
                return defaultValue;
            try
            {
                var target = typeof(T);
                if (target.IsEnum) return (T)Enum.Parse(target, raw, ignoreCase: true);
                if (target == typeof(bool)) return (T)(object)bool.Parse(raw);
                if (target == typeof(int)) return (T)(object)int.Parse(raw);
                if (target == typeof(double)) return (T)(object)double.Parse(raw);
                return (T)(object)raw;
            }
            catch
            {
                return defaultValue;
            }
        }

        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }

        public void Set<T>(string key, T value) => Set(key, value?.ToString() ?? "");

        public Dictionary<string, string> GetAll() => new(_values, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class InMemoryDirectoryPreferencesService : IDirectoryPreferencesService
    {
        private readonly Dictionary<string, DirectoryPreferences> _prefs = new(StringComparer.Ordinal);

        public Task<DirectoryPreferences?> ReadAsync(string path)
        {
            var key = DirectoryPreferencesPath.Normalize(path);
            return Task.FromResult(_prefs.TryGetValue(key, out var value) ? value : null);
        }

        public Task SaveAsync(string path, DirectoryPreferences preferences)
        {
            _prefs[DirectoryPreferencesPath.Normalize(path)] = preferences;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string path)
        {
            _prefs.Remove(DirectoryPreferencesPath.Normalize(path));
            return Task.CompletedTask;
        }
    }

    private sealed class TempLocalFileService(string homeDirectory) : IFileService
    {
        private readonly string _normalizedRoot = Path.GetFullPath(homeDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        public string HomeDirectory => homeDirectory;
        public string RootDirectory => Path.GetPathRoot(homeDirectory) ?? "/";
        public string TrashDirectory => Path.Combine(homeDirectory, ".Trash");

        private bool IsInsideTempRoot(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(full, _normalizedRoot, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(_normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
        {
            if (!IsInsideTempRoot(path) || !Directory.Exists(path))
                return Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);

            var list = new List<FileSystemEntry>();
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(path))
            {
                var isDir = Directory.Exists(entryPath);
                list.Add(new FileSystemEntry
                {
                    FullPath = entryPath,
                    Name = Path.GetFileName(entryPath),
                    IsDirectory = isDir,
                    Extension = isDir ? string.Empty : Path.GetExtension(entryPath),
                    IsReadable = true,
                    IsWritable = true
                });
            }
            return Task.FromResult<IReadOnlyList<FileSystemEntry>>(list);
        }

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var items = await GetDirectoryContentsAsync(path, cancellationToken).ConfigureAwait(false);
            yield return items;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path)
        {
            if (!IsInsideTempRoot(path) || (!Directory.Exists(path) && !File.Exists(path)))
                return Task.FromResult<FileSystemEntry?>(null);
            var isDir = Directory.Exists(path);
            return Task.FromResult<FileSystemEntry?>(new FileSystemEntry
            {
                FullPath = path,
                Name = Path.GetFileName(path),
                IsDirectory = isDir,
                Extension = isDir ? string.Empty : Path.GetExtension(path),
                IsReadable = true,
                IsWritable = true
            });
        }

        public Task<bool> ExistsAsync(string path) => Task.FromResult(IsInsideTempRoot(path) && (Directory.Exists(path) || File.Exists(path)));
        public Task<string> CreateFolderAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool moveToTrash = true) => throw new NotSupportedException();
        public Task RenameAsync(string path, string newName) => throw new NotSupportedException();
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => throw new NotSupportedException();
        public Task CopyAsync(string sourcePath, string destinationDirectory) => throw new NotSupportedException();
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? path;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => [RootDirectory];
        public Task DeletePermanentlyAsync(string path) => throw new NotSupportedException();
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
