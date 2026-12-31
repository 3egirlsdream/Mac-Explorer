using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class FeatureUpgradeRoutingParityTests
{
    private sealed class FakeTrialStore(AppTrialRecord record) : IAppTrialStore
    {
        private AppTrialRecord _record = record;
        public AppTrialRecord LoadOrCreate(DateTimeOffset firstReadyAt) => _record;
        public void Save(AppTrialRecord record) => _record = record;
    }

    private sealed class InMemoryFileService : IFileService
    {
        private readonly Dictionary<string, IReadOnlyList<FileSystemEntry>> _directories;

        public InMemoryFileService(string trashDir, Dictionary<string, IReadOnlyList<FileSystemEntry>> directories)
        {
            TrashDirectory = trashDir;
            _directories = directories;
        }

        public string HomeDirectory => "/virtual/home";
        public string RootDirectory => "/virtual";
        public string TrashDirectory { get; }

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult(_directories.TryGetValue(path, out var entries) ? entries : (IReadOnlyList<FileSystemEntry>)[]);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path,
            int batchSize = 256,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_directories.TryGetValue(path, out var entries) && entries.Count > 0)
                yield return entries;
            await Task.CompletedTask;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(_directories.ContainsKey(path));
        public Task<string> CreateFolderAsync(string parentPath, string name) => Task.FromResult(CombinePath(parentPath, name));
        public Task<string> CreateFileAsync(string parentPath, string name) => Task.FromResult(CombinePath(parentPath, name));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => Task.FromResult(CombinePath(parentPath, name));
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => Task.CompletedTask;
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => Task.CompletedTask;
        public Task CopyAsync(string sourcePath, string destinationDirectory) => Task.CompletedTask;
        public string GetParentPath(string path) => System.IO.Path.GetDirectoryName(path) ?? RootDirectory;
        public string CombinePath(string directory, string name) => $"{directory.TrimEnd('/')}/{name}";
        public IReadOnlyList<string> GetVolumes() => [RootDirectory];
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class RoutingTestScope : IDisposable
    {
        private readonly FeatureAccessService? _previousAccess;
        private readonly bool _previousShuttingDown;
        private readonly List<IDisposable> _disposables = [];
        private readonly List<MainShellView> _shells = [];

        public RoutingTestScope()
        {
            _previousAccess = FeatureAccess.Current;
            _previousShuttingDown = App.IsShuttingDown;
            App.IsShuttingDown = false;
            App.ResetSessionStateForTests();
        }

        public FeatureAccessService TrackAccess(FeatureAccessService service)
        {
            _disposables.Add(service);
            FeatureAccess.Current = service;
            return service;
        }

        public (MainShellView Shell, MainWindowViewModel Vm, FileListViewModel FileList) CreateShell(
            string dir,
            params FileSystemEntry[] entries)
        {
            var fs = new InMemoryFileService(dir, new Dictionary<string, IReadOnlyList<FileSystemEntry>>(StringComparer.Ordinal)
            {
                [dir] = entries
            });
            var fl = CreateInMemoryFileList(fs);
            var services = new ServiceCollection().BuildServiceProvider();
            var vm = new MainWindowViewModel(fl);
            var shell = new MainShellView(
                vm,
                services,
                captureDir: null,
                verifyInteractions: false,
                realTestIpcDir: null,
                initialPath: fs.TrashDirectory,
                initialReveal: false,
                allowSessionRestore: false,
                explicitSession: null);

            _shells.Add(shell);
            _disposables.Add(fl);
            _disposables.Add(services);
            return (shell, vm, fl);
        }

        public void Dispose()
        {
            foreach (var shell in _shells)
                shell.DisposeSessionForTests();
            _shells.Clear();

            for (var i = _disposables.Count - 1; i >= 0; i--)
                _disposables[i].Dispose();
            _disposables.Clear();

            App.ResetSessionStateForTests();
            App.IsShuttingDown = _previousShuttingDown;
            FeatureAccess.Current = _previousAccess;
        }
    }

    private static FileSystemEntry MakeFile(string dir, string name) => new()
    {
        Name = name,
        FullPath = $"{dir.TrimEnd('/')}/{name}",
        IsDirectory = false,
        Extension = System.IO.Path.GetExtension(name),
        Size = 128,
        LastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        Created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        IconKey = "file"
    };

    private static FileListViewModel CreateInMemoryFileList(InMemoryFileService fileService)
    {
        var nav = new NavigationViewModel(fileService);
        var ops = new FileOpsViewModel(fileService: fileService);
        var search = new SearchViewModel();
        var archive = new ArchiveViewModel();
        var ai = new AiViewModel(isAnalysisSupported: false);
        var pins = new PinnedFoldersViewModel();
        var sortFilter = new SortFilterViewModel();
        return new FileListViewModel(nav, ops, search, archive, ai, pins, sortFilter, fileService);
    }

    private static async Task<FeatureAccessService> CreateFreeAccessAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var expired = new AppTrialRecord(
            now.AddDays(-10),
            now.AddDays(-3),
            SubscriberSeen: false,
            Notices: 0,
            EligibilityConfirmed: true);
        var access = new FeatureAccessService(subscription: null, store: new FakeTrialStore(expired), enabled: true);
        await access.StartAsync();
        Assert.Equal(FeatureAccessState.Free, access.Snapshot.State);
        return access;
    }

    private static FeatureAccessService CreateInitializingAccess()
    {
        var now = DateTimeOffset.UtcNow;
        var expired = new AppTrialRecord(
            now.AddDays(-10),
            now.AddDays(-3),
            SubscriberSeen: false,
            Notices: 0,
            EligibilityConfirmed: true);
        var access = new FeatureAccessService(subscription: null, store: new FakeTrialStore(expired), enabled: true);
        Assert.Equal(FeatureAccessState.Initializing, access.Snapshot.State);
        return access;
    }

    private static IEnumerable<Node> Walk(Node? node)
    {
        if (node == null) yield break;
        yield return node;
        if (node is Div div)
        {
            foreach (var child in div.Children)
            {
                foreach (var nested in Walk(child))
                    yield return nested;
            }
        }
        else if (node is AwBackdropGlassSurface glass && glass.Child != null)
        {
            foreach (var nested in Walk(glass.Child))
                yield return nested;
        }
        else if (node is WorkspacePaneGrid grid)
        {
            foreach (var pane in grid.Panes)
            {
                foreach (var nested in Walk(pane))
                    yield return nested;
            }
        }
    }

    private static T GetNonPublicField<T>(object target, string fieldName)
        => (T)target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static T InvokeNonPublic<T>(object target, string methodName, params object?[] args)
        => (T)target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args)!;

    private static void InvokeNonPublicVoid(object target, string methodName, params object?[] args)
        => target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private static Node InvokeComponentBuild(global::AwAUI.UI.Component component)
        => (Node)typeof(global::AwAUI.UI.Component)
            .GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(component, null)!;

    private static Element MakeOffsetTarget(global::AwAUI.Rect rect)
    {
        var el = new Element("div");
        var backing = typeof(Element).GetField("<BoundingRect>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("BoundingRect backing field not found on Element.");
        backing.SetValue(el, rect);
        return el;
    }

    private static void SetEventField<T>(T evt, string name, object? value)
    {
        var type = typeof(T);
        var prop = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop?.CanWrite == true)
        {
            prop.SetValue(evt, value);
            return;
        }
        var backing = type.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (backing != null)
        {
            backing.SetValue(evt, value);
            return;
        }
        var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (field != null)
        {
            field.SetValue(evt, value);
            return;
        }
        throw new InvalidOperationException($"Cannot set '{name}' on {type.Name}.");
    }

    private static PointerEvent MakePointerEvent(
        global::AwAUI.Point windowPos,
        Element? currentTarget = null,
        PointerButtons button = PointerButtons.Left,
        KeyModifiers modifiers = KeyModifiers.None,
        int clickCount = 1,
        string type = "pointerdown")
    {
        var evt = new PointerEvent(type);
        SetEventField(evt, "Position", windowPos);
        SetEventField(evt, "Button", button);
        SetEventField(evt, "Modifiers", modifiers);
        SetEventField(evt, "ClickCount", clickCount);
        if (currentTarget != null)
            SetEventField(evt, "CurrentTarget", currentTarget);
        return evt;
    }

    private static global::AwAUI.Point GetSlotClickPoint(FastFileListView view, string fullPath)
    {
        InvokeNonPublicVoid(view, "EnsureLayout", 800f);
        var rawSlots = (System.Collections.IEnumerable)GetNonPublicField<object>(view, "_slots");
        foreach (var slot in rawSlots)
        {
            var slotType = slot.GetType();
            var isHeader = (bool)slotType.GetProperty("IsGroupHeader", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(slot)!;
            if (isHeader) continue;
            var entry = (FileSystemEntry?)slotType.GetProperty("Entry", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(slot);
            if (entry != null && string.Equals(entry.FullPath, fullPath, StringComparison.Ordinal))
            {
                var bounds = (global::AwAUI.Rect)slotType.GetProperty("Bounds", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(slot)!;
                return new global::AwAUI.Point(bounds.X + 80f, bounds.Y + bounds.Height * 0.5f);
            }
        }
        throw new InvalidOperationException($"Slot not found for '{fullPath}'.");
    }

    private static void ClickEntry(
        FastFileListView view,
        Element surface,
        string fullPath,
        KeyModifiers modifiers = KeyModifiers.None)
    {
        var pt = GetSlotClickPoint(view, fullPath);
        InvokeNonPublicVoid(view, "HandlePointerDown", MakePointerEvent(pt, surface, PointerButtons.Left, modifiers, clickCount: 1, type: "pointerdown"));
        InvokeNonPublicVoid(view, "HandlePointerUp", MakePointerEvent(pt, surface, PointerButtons.Left, modifiers, clickCount: 1, type: "pointerup"));
    }

    private static void ClickEmptySpace(
        FastFileListView view,
        Element surface,
        KeyModifiers modifiers = KeyModifiers.None)
    {
        InvokeNonPublicVoid(view, "EnsureLayout", 800f);
        var contentHeight = GetNonPublicField<float>(view, "_contentHeight");
        var pt = new global::AwAUI.Point(80f, contentHeight + 60f);
        InvokeNonPublicVoid(view, "HandlePointerDown", MakePointerEvent(pt, surface, PointerButtons.Left, modifiers, clickCount: 1, type: "pointerdown"));
        InvokeNonPublicVoid(view, "HandlePointerUp", MakePointerEvent(pt, surface, PointerButtons.Left, modifiers, clickCount: 1, type: "pointerup"));
    }

    private static FastFileListView FindFastList(MainShellView shell, string? key = null)
    {
        var lists = Walk(shell.BuildForTests()).OfType<FastFileListView>().ToList();
        return key == null
            ? Assert.Single(lists)
            : Assert.Single(lists, list => string.Equals(list.Key?.ToString(), key, StringComparison.Ordinal));
    }

    private static void ReconcileFastList(MainShellView shell, FastFileListView mounted, string? key = null)
    {
        var next = FindFastList(shell, key);
        if (!InvokeNonPublic<bool>(mounted, "PropsEqual", next))
            InvokeNonPublicVoid(mounted, "AdoptProps", next);
        Assert.NotNull(InvokeComponentBuild(mounted));
    }

    private static void FlushQueue(Queue<Action> queue)
    {
        var guard = 0;
        while (queue.Count > 0)
        {
            Assert.True(++guard <= 16, "Selection sync queue should not loop infinitely.");
            queue.Dequeue().Invoke();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
            await Task.Delay(15);
    }

    [Fact]
    public async Task DualWindows_SharedVmUpgradeRequested_RoutesOnlyToActiveLiveShell_AndUnbindsOnCloseOrShutdown()
    {
        using var scope = new RoutingTestScope();
        var access = scope.TrackAccess(await CreateFreeAccessAsync());

        const string dir1 = "/virtual/upgrade-win1";
        const string dir2 = "/virtual/upgrade-win2";
        var (shell1, _, _) = scope.CreateShell(dir1, MakeFile(dir1, "a.txt"));
        var (shell2, _, _) = scope.CreateShell(dir2, MakeFile(dir2, "b.txt"));
        await Task.WhenAll(shell1.RestoredFolderTabsTask, shell2.RestoredFolderTabsTask);

        Assert.True(App.IsFeatureUpgradeRoutingRegisteredForTests);

        // Mark shell1 active -> shared VM TryUse must route ONLY to shell1 once with exact feature.
        App.RecordActiveShellWindow(shell1);
        Assert.False(FeatureAccess.TryUse(PremiumFeature.Network));
        await WaitUntilAsync(() => shell1.IsSubscriptionOpenForTests);

        Assert.True(shell1.IsSubscriptionOpenForTests);
        Assert.Equal(PremiumFeature.Network, shell1.RequestedSubscriptionFeatureForTests);
        Assert.Equal(1, shell1.SubscriptionRequestCountForTests);
        Assert.False(shell2.IsSubscriptionOpenForTests);
        Assert.Equal(0, shell2.SubscriptionRequestCountForTests);

        // Verify SubscriptionView receives RequestedFeature AND falls back to FeatureAccess.Current when DI has no service.
        var subView1 = Assert.Single(Walk(shell1.BuildForTests()).OfType<SubscriptionView>());
        Assert.Equal(PremiumFeature.Network, GetNonPublicField<PremiumFeature>(subView1, "_requestedFeature"));
        Assert.Same(access, GetNonPublicField<FeatureAccessService?>(subView1, "_featureAccess"));

        // Switch active shell to shell2 and invoke from a background thread -> Dispatcher routes ONLY to shell2.
        shell1.CloseSubscription();
        App.RecordActiveShellWindow(shell2);
        var bgResult = await Task.Run(() => FeatureAccess.TryUse(PremiumFeature.BatchRename));
        Assert.False(bgResult);
        await WaitUntilAsync(() => shell2.IsSubscriptionOpenForTests);

        Assert.True(shell2.IsSubscriptionOpenForTests);
        Assert.Equal(PremiumFeature.BatchRename, shell2.RequestedSubscriptionFeatureForTests);
        Assert.Equal(1, shell2.SubscriptionRequestCountForTests);
        Assert.False(shell1.IsSubscriptionOpenForTests);
        Assert.Equal(1, shell1.SubscriptionRequestCountForTests);

        // Closing shell2 removes it from routing; next UpgradeRequested falls back to surviving shell1.
        shell2.DisposeSessionForTests();
        Assert.True(App.IsFeatureUpgradeRoutingRegisteredForTests);

        Assert.False(FeatureAccess.TryUse(PremiumFeature.FileDelivery));
        await WaitUntilAsync(() => shell1.IsSubscriptionOpenForTests);

        Assert.True(shell1.IsSubscriptionOpenForTests);
        Assert.Equal(PremiumFeature.FileDelivery, shell1.RequestedSubscriptionFeatureForTests);
        Assert.Equal(2, shell1.SubscriptionRequestCountForTests);
        Assert.Equal(1, shell2.SubscriptionRequestCountForTests);

        // Closing the last shell unbinds the shared UpgradeRequested handler.
        shell1.DisposeSessionForTests();
        Assert.False(App.IsFeatureUpgradeRoutingRegisteredForTests);

        // Opening a new shell rebinds once, and BeginShutdown unbinds cleanly and prevents pops.
        var (shell3, _, _) = scope.CreateShell(dir1, MakeFile(dir1, "c.txt"));
        await shell3.RestoredFolderTabsTask;
        Assert.True(App.IsFeatureUpgradeRoutingRegisteredForTests);

        App.BeginShutdown();
        Assert.False(App.IsFeatureUpgradeRoutingRegisteredForTests);
        Assert.False(FeatureAccess.TryUse(PremiumFeature.SplitView));
        await Dispatcher.UIThread.InvokeAsync(() => { });
        Assert.False(shell3.IsSubscriptionOpenForTests);
        Assert.Equal(0, shell3.SubscriptionRequestCountForTests);
    }

    [Fact]
    public async Task FeatureDenied_InitializingDoesNotPop_AndExplicitWindowEntriesTargetOwnShellWithRequestedFeature()
    {
        using var scope = new RoutingTestScope();
        scope.TrackAccess(CreateInitializingAccess());

        const string dir1 = "/virtual/init-win1";
        const string dir2 = "/virtual/init-win2";
        var (shell1, _, _) = scope.CreateShell(dir1, MakeFile(dir1, "a.txt"));
        var (shell2, _, _) = scope.CreateShell(dir2, MakeFile(dir2, "b.txt"));
        await Task.WhenAll(shell1.RestoredFolderTabsTask, shell2.RestoredFolderTabsTask);

        App.RecordActiveShellWindow(shell1);

        // While Initializing: all gated entries deny without opening SubscriptionView in either window.
        Assert.False(shell2.ApplyPaneLayout(PaneLayout.TwoColumns));
        Assert.Equal(PaneLayout.Single, shell2.CurrentPaneLayout);
        Assert.False(shell2.ToggleGlobalSearch());
        Assert.False(shell2.IsGlobalSearchOpenForTests);
        shell2.NavigateFromExternal(VirtualPath.AiTextSearch);
        Assert.False(FeatureAccess.TryUse(PremiumFeature.Network));
        await Dispatcher.UIThread.InvokeAsync(() => { });

        Assert.False(shell1.IsSubscriptionOpenForTests);
        Assert.Equal(0, shell1.SubscriptionRequestCountForTests);
        Assert.False(shell2.IsSubscriptionOpenForTests);
        Assert.Equal(0, shell2.SubscriptionRequestCountForTests);

        // Transition to Free (denied with upgrade prompt).
        var freeAccess = scope.TrackAccess(await CreateFreeAccessAsync());

        // Explicit entry on inactive shell2 opens in shell2 with SplitView, without hijacking active shell1 or double-popping.
        Assert.False(shell2.ApplyPaneLayout(PaneLayout.TwoColumns));
        Assert.Equal(PaneLayout.Single, shell2.CurrentPaneLayout);
        Assert.True(shell2.IsSubscriptionOpenForTests);
        Assert.Equal(PremiumFeature.SplitView, shell2.RequestedSubscriptionFeatureForTests);
        Assert.Equal(1, shell2.SubscriptionRequestCountForTests);
        Assert.False(shell1.IsSubscriptionOpenForTests);
        Assert.Equal(0, shell1.SubscriptionRequestCountForTests);

        var subView = Assert.Single(Walk(shell2.BuildForTests()).OfType<SubscriptionView>());
        Assert.Equal(PremiumFeature.SplitView, GetNonPublicField<PremiumFeature>(subView, "_requestedFeature"));
        Assert.Same(freeAccess, GetNonPublicField<FeatureAccessService?>(subView, "_featureAccess"));

        // Explicit AI text-search navigation on shell2 keeps ContentSearch as requested feature without double-popping.
        shell2.CloseSubscription();
        // Dispatch the actual navigation handler synchronously on the headless runner UI context.
        typeof(MainShellView).GetMethod("NavigateTo", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(shell2, [VirtualPath.AiTextSearch]);
        await WaitUntilAsync(() => shell2.IsSubscriptionOpenForTests);
        Assert.Equal(PremiumFeature.ContentSearch, shell2.RequestedSubscriptionFeatureForTests);
        Assert.Equal(2, shell2.SubscriptionRequestCountForTests);
        Assert.False(shell1.IsSubscriptionOpenForTests);
        Assert.Equal(0, shell1.SubscriptionRequestCountForTests);

        // Explicit sidebar subscription button opens in current shell with PremiumFeature.None.
        shell2.CloseSubscription();
        shell2.RequestSubscription(PremiumFeature.None);
        Assert.True(shell2.IsSubscriptionOpenForTests);
        Assert.Equal(PremiumFeature.None, shell2.RequestedSubscriptionFeatureForTests);
        Assert.False(shell1.IsSubscriptionOpenForTests);
    }

    [Fact]
    public async Task GlobalSearch_IsGatedByEntitlement_WhileCurrentDirectorySearchStaysFree()
    {
        using var scope = new RoutingTestScope();
        scope.TrackAccess(await CreateFreeAccessAsync());

        const string dir = "/virtual/search-gate";
        var (shell, _, fl) = scope.CreateShell(dir, MakeFile(dir, "alpha.txt"), MakeFile(dir, "beta.txt"));
        await shell.RestoredFolderTabsTask;
        App.RecordActiveShellWindow(shell);

        // Global search is blocked when Free and requests GlobalSearch upgrade.
        Assert.False(shell.ToggleGlobalSearch());
        Assert.False(shell.IsGlobalSearchOpenForTests);
        Assert.True(shell.IsSubscriptionOpenForTests);
        Assert.Equal(PremiumFeature.GlobalSearch, shell.RequestedSubscriptionFeatureForTests);
        Assert.Equal(1, shell.SubscriptionRequestCountForTests);

        // Normal current-directory search remains free with zero upgrade prompts.
        shell.CloseSubscription();
        await fl.SearchAsync("alpha");
        Assert.True(fl.IsSearchMode);
        Assert.Equal("alpha", fl.SearchQuery);
        Assert.False(shell.IsSubscriptionOpenForTests);
        Assert.Equal(1, shell.SubscriptionRequestCountForTests);

        // Once unlocked, GlobalSearch opens cleanly without popping subscription.
        scope.TrackAccess(new FeatureAccessService(subscription: null, store: null, enabled: false));
        Assert.True(shell.ToggleGlobalSearch());
        Assert.True(shell.IsGlobalSearchOpenForTests);
        Assert.False(shell.IsSubscriptionOpenForTests);

        // Closing an open GlobalSearch overlay stays allowed even if entitlement later drops back to Free.
        scope.TrackAccess(await CreateFreeAccessAsync());
        Assert.False(shell.ToggleGlobalSearch());
        Assert.False(shell.IsGlobalSearchOpenForTests);
        Assert.False(shell.IsSubscriptionOpenForTests);
    }

    [Fact]
    public async Task GalleryAutoSelectA_ThenManualSelectB_UpdatesAnchorToB_WithoutInactivePaneStealingTrackedShell()
    {
        using var scope = new RoutingTestScope();
        scope.TrackAccess(new FeatureAccessService(subscription: null, store: null, enabled: false));

        const string dirActive = "/virtual/gallery-active";
        const string dirInactive = "/virtual/gallery-inactive";
        var activeEntries = new[] { MakeFile(dirActive, "active0.bin"), MakeFile(dirActive, "active1.bin") };
        var inactiveEntries = new[] { MakeFile(dirInactive, "a.bin"), MakeFile(dirInactive, "b.bin"), MakeFile(dirInactive, "c.bin") };

        var fileService = new InMemoryFileService(dirActive, new Dictionary<string, IReadOnlyList<FileSystemEntry>>(StringComparer.Ordinal)
        {
            [dirActive] = activeEntries,
            [dirInactive] = inactiveEntries
        });

        var flActive = CreateInMemoryFileList(fileService);
        var flInactive = CreateInMemoryFileList(fileService);
        var services = new ServiceCollection().BuildServiceProvider();
        var mainVm = new MainWindowViewModel(flActive);

        var shell = new MainShellView(
            mainVm,
            services,
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: fileService.TrashDirectory,
            initialReveal: false,
            allowSessionRestore: false,
            explicitSession: null);

        try
        {
            await shell.RestoredFolderTabsTask;

            flActive.SetViewMode(ViewMode.List);
            shell.SetSingleSelection(flActive, activeEntries[0]);

            var tabActive = mainVm.SelectedTab!;
            await flInactive.PrepareRestoredDirectoryViewAsync(dirInactive);
            flInactive.Entries.Clear();
            foreach (var entry in inactiveEntries)
                flInactive.Entries.Add(entry);
            flInactive.ClearSelection();
            flInactive.SetViewMode(ViewMode.Gallery);

            var tabInactive = mainVm.AddTab(flInactive, select: false);
            mainVm.SetPaneLayout(PaneLayout.TwoColumns);
            shell.ActivatePaneTab(tabActive);

            Assert.Same(tabActive, mainVm.SelectedTab);
            Assert.Equal(activeEntries[0].FullPath, flActive.SelectionAnchorPath);
            Assert.Equal(activeEntries[0].FullPath, shell.SelectedEntryForTests?.FullPath);

            // Step 1: Inactive Gallery auto-selects A without stealing active pane focus or tracked shell state.
            var galleries = Walk(shell.BuildForTests()).OfType<FileGalleryView>().ToList();
            var inactiveGallery = Assert.Single(galleries, g => g.Key?.ToString() == $"gallery:{tabInactive.Id:N}");

            var queue = new Queue<Action>();
            inactiveGallery.SyncSelectionSchedulerForTests = queue.Enqueue;
            inactiveGallery.SimulateMountForTests();
            FlushQueue(queue);

            Assert.Same(tabActive, mainVm.SelectedTab);
            Assert.Single(flInactive.SelectedEntries);
            Assert.Equal(inactiveEntries[0].FullPath, flInactive.SelectedEntries[0].FullPath);
            Assert.Equal(inactiveEntries[0].FullPath, flInactive.SelectionAnchorPath);
            Assert.Equal(activeEntries[0].FullPath, flActive.SelectionAnchorPath);
            Assert.Equal(activeEntries[0].FullPath, shell.SelectedEntryForTests?.FullPath);

            // Step 2: Direct SetSingleSelection on non-tracked inactive FileList updates its anchor without mutating tracked shell.
            shell.SetSingleSelection(flInactive, inactiveEntries[2]);
            Assert.Equal(inactiveEntries[2].FullPath, flInactive.SelectionAnchorPath);
            Assert.Equal(activeEntries[0].FullPath, shell.SelectedEntryForTests?.FullPath);
            Assert.Equal(activeEntries[0].FullPath, shell.KeyboardFocusPathForTests);

            // Step 3: Manual click on B in Gallery activates the pane and updates SelectionAnchorPath to B.
            inactiveGallery.SelectFilmstripEntry(inactiveEntries[1]);
            Assert.Same(tabInactive, mainVm.SelectedTab);
            Assert.Single(flInactive.SelectedEntries);
            Assert.Equal(inactiveEntries[1].FullPath, flInactive.SelectedEntries[0].FullPath);
            Assert.Equal(inactiveEntries[1].FullPath, flInactive.SelectionAnchorPath);
            Assert.Equal(inactiveEntries[1].FullPath, shell.SelectedEntryForTests?.FullPath);
            Assert.Equal(inactiveEntries[1].FullPath, shell.KeyboardFocusPathForTests);

            // Step 4: Clearing single selection via SetSingleSelection(..., null) clears SelectionAnchorPath as well.
            shell.SetSingleSelection(flInactive, null);
            Assert.Empty(flInactive.SelectedEntries);
            Assert.Null(flInactive.SelectionAnchorPath);
            Assert.Null(shell.SelectedEntryForTests);
            Assert.Null(shell.KeyboardFocusPathForTests);
        }
        finally
        {
            shell.DisposeSessionForTests();
            flActive.Dispose();
            flInactive.Dispose();
            services.Dispose();
        }
    }

    [Fact]
    public async Task FastFileList_OnSelectionChanged_PreservesRealClickAndExistingAnchor_InsteadOfLastEntry()
    {
        using var scope = new RoutingTestScope();
        scope.TrackAccess(new FeatureAccessService(subscription: null, store: null, enabled: false));

        const string dir = "/virtual/fastlist-anchor";
        var a = MakeFile(dir, "a.txt");
        var b = MakeFile(dir, "b.txt");
        var c = MakeFile(dir, "c.txt");
        var (shell, _, fl) = scope.CreateShell(dir, a, b, c);
        await shell.RestoredFolderTabsTask;
        fl.SetViewMode(ViewMode.List);

        var fastList = Assert.Single(Walk(shell.BuildForTests()).OfType<FastFileListView>());

        // 1. Click C, then Cmd+click A -> slot-ordered [A, C] must keep real clicked anchor A (NOT last entry C).
        fastList.OnSelect?.Invoke(c, false);
        fastList.OnSelectionChanged?.Invoke([c]);
        Assert.Equal(c.FullPath, fl.SelectionAnchorPath);

        fastList.OnSelect?.Invoke(a, true);
        fastList.OnSelectionChanged?.Invoke([a, c]);
        Assert.Equal(2, fl.SelectedEntries.Count);
        Assert.Equal(a.FullPath, fl.SelectionAnchorPath);
        Assert.Equal(a.FullPath, shell.SelectedEntryForTests?.FullPath);
        Assert.Equal(a.FullPath, shell.KeyboardFocusPathForTests);

        // 2. Single-select B, then Select-All OnSelectionChanged([A, B, C]) without OnSelect -> preserves existing anchor B.
        fastList.OnSelect?.Invoke(b, false);
        fastList.OnSelectionChanged?.Invoke([b]);
        Assert.Equal(b.FullPath, fl.SelectionAnchorPath);

        fastList.OnSelectionChanged?.Invoke([a, b, c]);
        Assert.Equal(3, fl.SelectedEntries.Count);
        Assert.Equal(b.FullPath, fl.SelectionAnchorPath);
        Assert.Equal(b.FullPath, shell.SelectedEntryForTests?.FullPath);
        Assert.Equal(b.FullPath, shell.KeyboardFocusPathForTests);

        // 3. Clearing selection via OnSelectionChanged([]) clears selection and anchor cleanly.
        fastList.OnSelectionChanged?.Invoke([]);
        Assert.Empty(fl.SelectedEntries);
        Assert.Null(fl.SelectionAnchorPath);
        Assert.Null(shell.SelectedEntryForTests);
        Assert.Null(shell.KeyboardFocusPathForTests);
    }

    [Fact]
    public async Task FastFileList_RealPointer_ClickB_ShiftC_RepeatedShiftD_AndReverseShiftA_PreservesAnchorB()
    {
        using var scope = new RoutingTestScope();
        scope.TrackAccess(new FeatureAccessService(subscription: null, store: null, enabled: false));

        const string dir = "/virtual/real-shift-anchor";
        var a = MakeFile(dir, "a.txt");
        var b = MakeFile(dir, "b.txt");
        var c = MakeFile(dir, "c.txt");
        var d = MakeFile(dir, "d.txt");
        var e = MakeFile(dir, "e.txt");
        var (shell, _, fl) = scope.CreateShell(dir, a, b, c, d, e);
        await shell.RestoredFolderTabsTask;
        fl.SetViewMode(ViewMode.List);

        var fastList = FindFastList(shell);
        fastList.OnBind?.Invoke(fastList);
        Assert.NotNull(InvokeComponentBuild(fastList));
        var surface = MakeOffsetTarget(new global::AwAUI.Rect(0f, 0f, 800f, 500f));

        // 1. Click B -> single selection and anchor at B.
        ClickEntry(fastList, surface, b.FullPath);
        ReconcileFastList(shell, fastList);
        Assert.Equal([b.FullPath], fl.SelectedEntries.Select(x => x.FullPath).ToArray());
        Assert.Equal(b.FullPath, fl.SelectionAnchorPath);
        Assert.Equal(b.FullPath, fastList.SelectionAnchorPath);
        Assert.Equal(b.FullPath, shell.SelectedEntryForTests?.FullPath);
        Assert.Equal(b.FullPath, shell.KeyboardFocusPathForTests);

        // 2. Shift+Click C -> selects [B, C], keeps shift start anchor B, moves visual focus to C.
        ClickEntry(fastList, surface, c.FullPath, KeyModifiers.Shift);
        ReconcileFastList(shell, fastList);
        Assert.Equal([b.FullPath, c.FullPath], fl.SelectedEntries.Select(x => x.FullPath).ToArray());
        Assert.Equal(b.FullPath, fl.SelectionAnchorPath);
        Assert.Equal(b.FullPath, fastList.SelectionAnchorPath);
        Assert.Equal(c.FullPath, shell.SelectedEntryForTests?.FullPath);
        Assert.Equal(c.FullPath, shell.KeyboardFocusPathForTests);

        // 3. Repeated Shift+Click D -> extends range from B to D ([B, C, D]), anchor stays B (NOT shifted to C).
        ClickEntry(fastList, surface, d.FullPath, KeyModifiers.Shift);
        ReconcileFastList(shell, fastList);
        Assert.Equal([b.FullPath, c.FullPath, d.FullPath], fl.SelectedEntries.Select(x => x.FullPath).ToArray());
        Assert.Equal(b.FullPath, fl.SelectionAnchorPath);
        Assert.Equal(b.FullPath, fastList.SelectionAnchorPath);
        Assert.Equal(d.FullPath, shell.SelectedEntryForTests?.FullPath);
        Assert.Equal(d.FullPath, shell.KeyboardFocusPathForTests);

        // 4. Reverse Shift+Click A -> collapses to [A, B] across anchor B, anchor still stays B.
        ClickEntry(fastList, surface, a.FullPath, KeyModifiers.Shift);
        ReconcileFastList(shell, fastList);
        Assert.Equal([a.FullPath, b.FullPath], fl.SelectedEntries.Select(x => x.FullPath).ToArray());
        Assert.Equal(b.FullPath, fl.SelectionAnchorPath);
        Assert.Equal(b.FullPath, fastList.SelectionAnchorPath);
        Assert.Equal(a.FullPath, shell.SelectedEntryForTests?.FullPath);
        Assert.Equal(a.FullPath, shell.KeyboardFocusPathForTests);

        // 5. Clicking empty space clears selection and anchor cleanly.
        ClickEmptySpace(fastList, surface);
        ReconcileFastList(shell, fastList);
        Assert.Empty(fl.SelectedEntries);
        Assert.Null(fl.SelectionAnchorPath);
        Assert.Null(fastList.SelectionAnchorPath);
        Assert.Null(shell.SelectedEntryForTests);
        Assert.Null(shell.KeyboardFocusPathForTests);
    }

    [Fact]
    public async Task GalleryToListSwitch_InjectsInitialAnchorB_SupportsImmediateShiftRange_AndClearsOnClearOrDirectoryChange()
    {
        using var scope = new RoutingTestScope();
        scope.TrackAccess(new FeatureAccessService(subscription: null, store: null, enabled: false));

        const string dir = "/virtual/gallery-to-list-anchor";
        var a = MakeFile(dir, "a.png");
        var b = MakeFile(dir, "b.png");
        var c = MakeFile(dir, "c.png");
        var d = MakeFile(dir, "d.png");
        var (shell, _, fl) = scope.CreateShell(dir, a, b, c, d);
        await shell.RestoredFolderTabsTask;

        // Start in Gallery and select B via the real FileGalleryView control.
        fl.SetViewMode(ViewMode.Gallery);
        var gallery = Assert.Single(Walk(shell.BuildForTests()).OfType<FileGalleryView>());
        gallery.SelectFilmstripEntry(b);
        Assert.Equal([b.FullPath], fl.SelectedEntries.Select(x => x.FullPath).ToArray());
        Assert.Equal(b.FullPath, fl.SelectionAnchorPath);

        // Switch Gallery -> List: new FastFileListView receives initial SelectionAnchorPath = B.
        fl.SetViewMode(ViewMode.List);
        var fastList = FindFastList(shell);
        fastList.OnBind?.Invoke(fastList);
        Assert.Equal(b.FullPath, fastList.SelectionAnchorPath);
        Assert.NotNull(InvokeComponentBuild(fastList));
        Assert.Equal(b.FullPath, fastList.SelectionAnchorPath);

        // Immediate Shift+Click D without re-clicking B extends [B, C, D] anchored at B.
        var surface = MakeOffsetTarget(new global::AwAUI.Rect(0f, 0f, 800f, 500f));
        ClickEntry(fastList, surface, d.FullPath, KeyModifiers.Shift);
        ReconcileFastList(shell, fastList);
        Assert.Equal([b.FullPath, c.FullPath, d.FullPath], fl.SelectedEntries.Select(x => x.FullPath).ToArray());
        Assert.Equal(b.FullPath, fl.SelectionAnchorPath);
        Assert.Equal(b.FullPath, fastList.SelectionAnchorPath);
        Assert.Equal(d.FullPath, shell.KeyboardFocusPathForTests);

        // Clear selection clears both VM and FastFileListView anchor through PropsEqual/AdoptProps.
        shell.SetSingleSelection(fl, null);
        ReconcileFastList(shell, fastList);
        Assert.Empty(fl.SelectedEntries);
        Assert.Null(fl.SelectionAnchorPath);
        Assert.Null(fastList.SelectionAnchorPath);

        // Directory change with a stale anchor clears SelectionAnchorPath during AdoptProps.
        ClickEntry(fastList, surface, b.FullPath);
        ReconcileFastList(shell, fastList);
        Assert.Equal(b.FullPath, fastList.SelectionAnchorPath);

        const string otherDir = "/virtual/other-dir";
        var x = MakeFile(otherDir, "x.txt");
        var dirChangeNext = new FastFileListView
        {
            Mode = ViewMode.List,
            CurrentDirectoryPath = otherDir,
            Entries = [x],
            EntriesVersion = fastList.EntriesVersion + 1,
            SelectedPath = x.FullPath,
            SelectedPaths = new HashSet<string>(StringComparer.Ordinal) { x.FullPath },
            SelectionAnchorPath = b.FullPath // stale path from previous directory
        };
        Assert.False(InvokeNonPublic<bool>(fastList, "PropsEqual", dirChangeNext));
        InvokeNonPublicVoid(fastList, "AdoptProps", dirChangeNext);
        Assert.Null(fastList.SelectionAnchorPath);
    }

    [Fact]
    public async Task FastFileList_RealPointer_CmdSingleMultiToggleAndDeselectAnchor_AndEntriesZeroClearsNull()
    {
        using var scope = new RoutingTestScope();
        scope.TrackAccess(new FeatureAccessService(subscription: null, store: null, enabled: false));

        const string dir = "/virtual/cmd-toggle-anchor";
        var a = MakeFile(dir, "a.txt");
        var b = MakeFile(dir, "b.txt");
        var c = MakeFile(dir, "c.txt");
        var d = MakeFile(dir, "d.txt");
        var (shell, _, fl) = scope.CreateShell(dir, a, b, c, d);
        await shell.RestoredFolderTabsTask;
        fl.SetViewMode(ViewMode.List);

        var fastList = FindFastList(shell);
        fastList.OnBind?.Invoke(fastList);
        Assert.NotNull(InvokeComponentBuild(fastList));
        var surface = MakeOffsetTarget(new global::AwAUI.Rect(0f, 0f, 800f, 500f));

        // 1. Click A, then Cmd+Click C -> [A, C] with anchor updated to C.
        ClickEntry(fastList, surface, a.FullPath);
        ReconcileFastList(shell, fastList);
        Assert.Equal(a.FullPath, fl.SelectionAnchorPath);

        ClickEntry(fastList, surface, c.FullPath, KeyModifiers.Meta);
        ReconcileFastList(shell, fastList);
        Assert.Equal([a.FullPath, c.FullPath], fl.SelectedEntries.Select(x => x.FullPath).ToArray());
        Assert.Equal(c.FullPath, fl.SelectionAnchorPath);
        Assert.Equal(c.FullPath, fastList.SelectionAnchorPath);
        Assert.Equal(c.FullPath, shell.SelectedEntryForTests?.FullPath);
        Assert.Equal(c.FullPath, shell.KeyboardFocusPathForTests);

        // 2. Cmd+Click C again (deselect C) -> only [A] selected, anchor lands on valid unselected C.
        ClickEntry(fastList, surface, c.FullPath, KeyModifiers.Meta);
        ReconcileFastList(shell, fastList);
        Assert.Equal([a.FullPath], fl.SelectedEntries.Select(x => x.FullPath).ToArray());
        Assert.Equal(a.FullPath, fastList.SelectedPath);
        Assert.DoesNotContain(c.FullPath, fastList.SelectedPaths);
        Assert.Equal(c.FullPath, fl.SelectionAnchorPath);
        Assert.Equal(c.FullPath, fastList.SelectionAnchorPath);
        Assert.Equal(a.FullPath, shell.SelectedEntryForTests?.FullPath);
        Assert.Equal(c.FullPath, shell.KeyboardFocusPathForTests);

        // 3. Shift+Click D uses the unselected valid anchor C -> selects [C, D], anchor remains C.
        ClickEntry(fastList, surface, d.FullPath, KeyModifiers.Shift);
        ReconcileFastList(shell, fastList);
        Assert.Equal([c.FullPath, d.FullPath], fl.SelectedEntries.Select(x => x.FullPath).ToArray());
        Assert.Equal(c.FullPath, fl.SelectionAnchorPath);
        Assert.Equal(c.FullPath, fastList.SelectionAnchorPath);
        Assert.Equal(d.FullPath, shell.KeyboardFocusPathForTests);

        // 4. Single-select B, then Cmd+Click B (deselect last remaining item -> 0 entries) clears anchor to null.
        ClickEntry(fastList, surface, b.FullPath);
        ReconcileFastList(shell, fastList);
        Assert.Equal([b.FullPath], fl.SelectedEntries.Select(x => x.FullPath).ToArray());
        Assert.Equal(b.FullPath, fl.SelectionAnchorPath);

        ClickEntry(fastList, surface, b.FullPath, KeyModifiers.Meta);
        ReconcileFastList(shell, fastList);
        Assert.Empty(fl.SelectedEntries);
        Assert.Null(fl.SelectionAnchorPath);
        Assert.Null(fastList.SelectionAnchorPath);
        Assert.Null(fastList.SelectedPath);
        Assert.Null(shell.SelectedEntryForTests);
        Assert.Null(shell.KeyboardFocusPathForTests);

        // 5. If an unselected Cmd-deselected anchor entry disappears from Entries, reconcile clears it.
        ClickEntry(fastList, surface, a.FullPath);
        ReconcileFastList(shell, fastList);
        ClickEntry(fastList, surface, c.FullPath, KeyModifiers.Meta);
        ReconcileFastList(shell, fastList);
        ClickEntry(fastList, surface, c.FullPath, KeyModifiers.Meta);
        ReconcileFastList(shell, fastList);
        Assert.Equal(c.FullPath, fastList.SelectionAnchorPath);

        fl.Entries.Remove(c);
        ReconcileFastList(shell, fastList);
        Assert.Null(fastList.SelectionAnchorPath);
    }

    [Fact]
    public async Task SplitPanes_FastFileList_InactivePaneDoesNotLeakAnchorOrPendingFocus()
    {
        using var scope = new RoutingTestScope();
        scope.TrackAccess(new FeatureAccessService(subscription: null, store: null, enabled: false));

        const string dirActive = "/virtual/split-active";
        const string dirInactive = "/virtual/split-inactive";
        var a1 = MakeFile(dirActive, "a1.txt");
        var b1 = MakeFile(dirActive, "b1.txt");
        var c1 = MakeFile(dirActive, "c1.txt");
        var d1 = MakeFile(dirActive, "d1.txt");
        var a2 = MakeFile(dirInactive, "a2.txt");
        var b2 = MakeFile(dirInactive, "b2.txt");
        var c2 = MakeFile(dirInactive, "c2.txt");
        var d2 = MakeFile(dirInactive, "d2.txt");

        var fileService = new InMemoryFileService(dirActive, new Dictionary<string, IReadOnlyList<FileSystemEntry>>(StringComparer.Ordinal)
        {
            [dirActive] = [a1, b1, c1, d1],
            [dirInactive] = [a2, b2, c2, d2]
        });

        var flActive = CreateInMemoryFileList(fileService);
        var flInactive = CreateInMemoryFileList(fileService);
        var services = new ServiceCollection().BuildServiceProvider();
        var mainVm = new MainWindowViewModel(flActive);

        var shell = new MainShellView(
            mainVm,
            services,
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: fileService.TrashDirectory,
            initialReveal: false,
            allowSessionRestore: false,
            explicitSession: null);

        try
        {
            await shell.RestoredFolderTabsTask;
            flActive.SetViewMode(ViewMode.List);

            var tabActive = mainVm.SelectedTab!;
            await flInactive.PrepareRestoredDirectoryViewAsync(dirInactive);
            flInactive.Entries.Clear();
            foreach (var entry in new[] { a2, b2, c2, d2 })
                flInactive.Entries.Add(entry);
            flInactive.ClearSelection();
            flInactive.SetViewMode(ViewMode.List);

            var tabInactive = mainVm.AddTab(flInactive, select: false);
            mainVm.SetPaneLayout(PaneLayout.TwoColumns);
            shell.ActivatePaneTab(tabActive);

            var activeKey = $"fl:{tabActive.Id:N}";
            var inactiveKey = $"fl:{tabInactive.Id:N}";
            var fastActive = FindFastList(shell, activeKey);
            var fastInactive = FindFastList(shell, inactiveKey);
            fastActive.OnBind?.Invoke(fastActive);
            fastInactive.OnBind?.Invoke(fastInactive);
            Assert.NotNull(InvokeComponentBuild(fastActive));
            Assert.NotNull(InvokeComponentBuild(fastInactive));

            var surfaceActive = MakeOffsetTarget(new global::AwAUI.Rect(0f, 0f, 800f, 500f));
            var surfaceInactive = MakeOffsetTarget(new global::AwAUI.Rect(0f, 0f, 800f, 500f));

            // Active pane: Click B1, Shift+Click C1 -> [B1, C1] anchored at B1.
            ClickEntry(fastActive, surfaceActive, b1.FullPath);
            ReconcileFastList(shell, fastActive, activeKey);
            ClickEntry(fastActive, surfaceActive, c1.FullPath, KeyModifiers.Shift);
            ReconcileFastList(shell, fastActive, activeKey);
            Assert.Equal([b1.FullPath, c1.FullPath], flActive.SelectedEntries.Select(x => x.FullPath).ToArray());
            Assert.Equal(b1.FullPath, flActive.SelectionAnchorPath);
            Assert.Equal(c1.FullPath, shell.SelectedEntryForTests?.FullPath);

            // Inactive pane selection update does NOT steal active tab or overwrite active shell anchor/focus.
            shell.SetSingleSelection(flInactive, b2);
            ReconcileFastList(shell, fastActive, activeKey);
            ReconcileFastList(shell, fastInactive, inactiveKey);
            Assert.Same(tabActive, mainVm.SelectedTab);
            Assert.Equal(b1.FullPath, flActive.SelectionAnchorPath);
            Assert.Equal(b1.FullPath, fastActive.SelectionAnchorPath);
            Assert.Equal(b2.FullPath, flInactive.SelectionAnchorPath);
            Assert.Equal(b2.FullPath, fastInactive.SelectionAnchorPath);
            Assert.Equal(c1.FullPath, shell.SelectedEntryForTests?.FullPath);
            Assert.Equal(c1.FullPath, shell.KeyboardFocusPathForTests);

            // A dangling multi OnSelect on active pane stays scoped to active tab and cannot pollute inactive pane.
            fastActive.OnSelect?.Invoke(d1, true);

            // Real Shift+Click C2 on inactive pane activates tabInactive and uses B2 (its own anchor), leaving tabActive intact.
            ClickEntry(fastInactive, surfaceInactive, c2.FullPath, KeyModifiers.Shift);
            ReconcileFastList(shell, fastActive, activeKey);
            ReconcileFastList(shell, fastInactive, inactiveKey);

            Assert.Same(tabInactive, mainVm.SelectedTab);
            Assert.Equal([b2.FullPath, c2.FullPath], flInactive.SelectedEntries.Select(x => x.FullPath).ToArray());
            Assert.Equal(b2.FullPath, flInactive.SelectionAnchorPath);
            Assert.Equal(b2.FullPath, fastInactive.SelectionAnchorPath);
            Assert.Equal(c2.FullPath, shell.SelectedEntryForTests?.FullPath);
            Assert.Equal(c2.FullPath, shell.KeyboardFocusPathForTests);

            // Active pane's original selection and anchor remain untouched.
            Assert.Equal([b1.FullPath, c1.FullPath], flActive.SelectedEntries.Select(x => x.FullPath).ToArray());
            Assert.Equal(b1.FullPath, flActive.SelectionAnchorPath);
            Assert.Equal(b1.FullPath, fastActive.SelectionAnchorPath);
        }
        finally
        {
            shell.DisposeSessionForTests();
            flActive.Dispose();
            flInactive.Dispose();
            services.Dispose();
        }
    }
}
