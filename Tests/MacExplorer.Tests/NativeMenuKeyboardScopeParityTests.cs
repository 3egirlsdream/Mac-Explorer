using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Input;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class NativeMenuKeyboardScopeParityTests : IDisposable
{
    private static readonly AwKeyModifiers Primary = OperatingSystem.IsMacOS()
        ? AwKeyModifiers.Meta
        : AwKeyModifiers.Control;

    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        $"awaui-native-menu-keys-{Guid.NewGuid():N}");

    public NativeMenuKeyboardScopeParityTests()
    {
        Directory.CreateDirectory(_tempDir);
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

#if !WINDOWS
    [Fact]
    public async Task RealNativeHost_RootArrowsReturnSpaceEscape_OnlyActivateMenu()
    {
        await using var fixture = await CreateShellAsync();
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        using var host = new MacExplorer.AwAUI.Platform.MacOS.MacNativeContextMenuHost();
        typeof(MainShellView).GetField("_nativeContextMenu", fields)!.SetValue(fixture.Shell, host);
        foreach (var key in new[] { "Return", "NumpadEnter", "Space", "Escape" })
        {
            var actions = new List<string>();
            var dismissed = 0;
            var menu = new AwContextMenuView
            {
                IsNativePopupHost = true,
                Items = [new("A", null, () => actions.Add("A")), new("B", null, () => actions.Add("B"))],
                OnDismiss = host.Hide
            };
            var root = new UIRoot();
            try
            {
                root.Mount(menu);
                host.GetType().GetField("_menuView", fields)!.SetValue(host, menu);
                host.GetType().GetField("_isOpen", fields)!.SetValue(host, true);
                host.GetType().GetField("_onDismiss", fields)!.SetValue(host, (Action)(() => dismissed++));
                foreach (var arrow in new[] { "ArrowDown", "ArrowUp", "ArrowDown" })
                {
                    var input = PressRootKey(fixture.Shell, arrow);
                    Assert.True(input.DefaultPrevented && input.IsPropagationStopped);
                    Assert.Equal(arrow == "ArrowUp" ? "r:0" : "r:1", menu.FocusedKeyForTest);
                }
                var activate = PressRootKey(fixture.Shell, key);
                Assert.True(activate.DefaultPrevented && activate.IsPropagationStopped);
                Assert.False(host.IsOpen);
                host.Hide();
                Assert.Equal(1, dismissed);
                if (key == "Escape") Assert.Empty(actions);
                else Assert.Equal(["B"], actions);
            }
            finally { root.Unmount(); }
        }
    }
#endif

    [Fact]
    public async Task NativeMenuNavigation_RoutesToTestHost_AndDoesNotReachBackgroundController()
    {
        await using var fixture = await CreateShellAsync();
        var host = new FakeNativeMenuHost
        {
            OnKey = ke => ke.Key is "ArrowDown" or "ArrowUp" or "Home" or "End" or "Enter"
        };
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        foreach (var key in new[] { "ArrowDown", "Enter", "Home" })
        {
            var ke = PressRootKey(fixture.Shell, key);
            Assert.True(ke.DefaultPrevented);
            Assert.True(ke.IsPropagationStopped);
        }

        Assert.Equal(["ArrowDown", "Enter", "Home"], host.HandledKeys);
        Assert.Empty(controller.Events);
        Assert.True(host.IsOpen);
    }

    [Fact]
    public async Task NativeMenuEscape_ClosesThroughTestHost_WithoutFiringBackgroundShortcut()
    {
        await using var fixture = await CreateShellAsync();
        var host = new FakeNativeMenuHost();
        host.OnKey = ke =>
        {
            if (!string.Equals(ke.Key, "Escape", StringComparison.Ordinal))
                return false;
            host.Hide();
            return true;
        };
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        var ke = PressRootKey(fixture.Shell, "Escape");

        Assert.True(ke.DefaultPrevented);
        Assert.True(ke.IsPropagationStopped);
        Assert.Equal(["Escape"], host.HandledKeys);
        Assert.False(host.IsOpen);
        Assert.Empty(controller.Events);
    }

    [Fact]
    public async Task NativeMenuDeclinedEnterOrSpace_StaysMenuOwnedWithoutFileShortcut()
    {
        await using var fixture = await CreateShellAsync();
        SelectSyntheticEntry(fixture);
        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        var enter = PressRootKey(fixture.Shell, "Enter");
        var space = PressRootKey(fixture.Shell, "Space");

        Assert.True(enter.DefaultPrevented);
        Assert.True(enter.IsPropagationStopped);
        Assert.True(space.DefaultPrevented);
        Assert.True(space.IsPropagationStopped);
        Assert.True(host.IsOpen);
        Assert.Empty(controller.Events);
    }

    [Fact]
    public async Task NativeMenuDelete_WithSelection_ClosesMenuBeforeFakeDelete()
    {
        await using var fixture = await CreateShellAsync();
        SelectSyntheticEntry(fixture);
        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        var ke = PressRootKey(fixture.Shell, "Delete");

        Assert.True(ke.DefaultPrevented);
        Assert.True(ke.IsPropagationStopped);
        Assert.False(host.IsOpen);
        var fired = Assert.Single(controller.Events);
        Assert.Equal(ShortcutIds.Delete, fired.Action);
        Assert.False(fired.MenuOpenAtInvocation);
    }

    [Fact]
    public async Task NativeMenuDelete_WithoutSelection_IsConsumedWithoutClosingMenu()
    {
        await using var fixture = await CreateShellAsync();
        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        var ke = PressRootKey(fixture.Shell, "Delete");

        Assert.True(ke.DefaultPrevented);
        Assert.True(ke.IsPropagationStopped);
        Assert.True(host.IsOpen);
        Assert.Empty(controller.Events);
    }

    [Fact]
    public async Task NativeMenuNonFileSurface_BlocksDeleteWithoutDispatchingFileShortcut()
    {
        await using var fixture = await CreateShellAsync();
        SelectSyntheticEntry(fixture);
        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller, entryMenu: false);

        var ke = PressRootKey(fixture.Shell, "Delete");

        Assert.True(ke.DefaultPrevented);
        Assert.True(ke.IsPropagationStopped);
        Assert.True(host.IsOpen);
        Assert.Empty(controller.Events);
    }

    [Fact]
    public async Task NativeMenuF5_RefreshesOnlyWhenFileBindingExists_AndClosesMenuFirst()
    {
        await using var fixture = await CreateShellAsync();
        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        var ke = PressRootKey(fixture.Shell, "F5");

        Assert.True(ke.DefaultPrevented);
        if (OperatingSystem.IsMacOS())
        {
            Assert.True(host.IsOpen);
            Assert.Empty(controller.Events);
        }
        else
        {
            Assert.False(host.IsOpen);
            var fired = Assert.Single(controller.Events);
            Assert.Equal(ShortcutIds.Refresh, fired.Action);
            Assert.False(fired.MenuOpenAtInvocation);
        }
    }

    [Fact]
    public async Task NativeMenuConfiguredF5_ClosesMenuBeforeRefresh()
    {
        var shortcuts = new ShortcutService(null);
        Assert.True(shortcuts.TryClear(ShortcutIds.Refresh, out var clearError), clearError);
        Assert.True(
            shortcuts.TrySet(
                ShortcutIds.Refresh,
                new ShortcutBinding(Key.F5, KeyModifiers.None),
                out var setError,
                out _),
            setError);
        await using var fixture = await CreateShellAsync(shortcuts);
        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        var ke = PressRootKey(fixture.Shell, "F5");

        Assert.True(ke.DefaultPrevented);
        Assert.False(host.IsOpen);
        var fired = Assert.Single(controller.Events);
        Assert.Equal(ShortcutIds.Refresh, fired.Action);
        Assert.False(fired.MenuOpenAtInvocation);
    }

    [Fact]
    public async Task NativeMenuCustomSingleCharacterFileShortcut_ClosesMenuBeforeExecuting()
    {
        var shortcuts = new ShortcutService(null);
        Assert.True(
            shortcuts.TrySet(
                ShortcutIds.Delete,
                new ShortcutBinding(Key.J, KeyModifiers.None),
                out var error,
                out _),
            error);
        await using var fixture = await CreateShellAsync(shortcuts);
        SelectSyntheticEntry(fixture);
        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        var ke = PressRootKey(fixture.Shell, "j");

        Assert.True(ke.DefaultPrevented);
        Assert.True(ke.IsPropagationStopped);
        Assert.False(host.IsOpen);
        var fired = Assert.Single(controller.Events);
        Assert.Equal(ShortcutIds.Delete, fired.Action);
        Assert.False(fired.MenuOpenAtInvocation);
    }

    [Fact]
    public async Task NativeMenuFileScopedCommandKey_ClosesMenuBeforeCopy()
    {
        await using var fixture = await CreateShellAsync();
        SelectSyntheticEntry(fixture);
        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        var ke = PressRootKey(fixture.Shell, "c", Primary);

        Assert.True(ke.DefaultPrevented);
        Assert.True(ke.IsPropagationStopped);
        Assert.False(host.IsOpen);
        var fired = Assert.Single(controller.Events);
        Assert.Equal(ShortcutIds.Copy, fired.Action);
        Assert.False(fired.MenuOpenAtInvocation);
    }

    [Fact]
    public async Task NativeMenuGlobalShortcuts_AreBlocked_AndStillWorkAfterMenuCloses()
    {
        await using var fixture = await CreateShellAsync();
        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        foreach (var (key, modifiers) in new[]
        {
            ("t", Primary),
            ("w", Primary),
            ("k", Primary),
            ("g", Primary | AwKeyModifiers.Shift),
            ("l", Primary),
            ("z", Primary)
        })
        {
            var ke = PressRootKey(fixture.Shell, key, modifiers);
            Assert.True(ke.DefaultPrevented);
            Assert.True(ke.IsPropagationStopped);
        }

        Assert.Empty(controller.Events);
        Assert.True(host.IsOpen);

        Assert.False(fixture.Shell.HandleGlobalKeyDownForTests("t", Primary, isTextInput: false));
        Assert.Empty(controller.Events);

        host.Hide();
        Assert.True(fixture.Shell.HandleGlobalKeyDownForTests("t", Primary, isTextInput: false));
        var newTab = Assert.Single(controller.Events);
        Assert.Equal(ShortcutIds.NewTab, newTab.Action);
        Assert.False(newTab.MenuOpenAtInvocation);

        controller.Events.Clear();
        Assert.True(fixture.Shell.HandleGlobalKeyDownForTests(
            "g",
            Primary | AwKeyModifiers.Shift,
            isTextInput: false));
        var git = Assert.Single(controller.Events);
        Assert.Equal(ShortcutIds.GitWorkspace, git.Action);
    }

    [Fact]
    public async Task NativeMenuBlocksGitWorkspaceKeys_AndGitStillWorksAfterClose()
    {
        await using var fixture = await CreateShellAsync();
        var gitView = new GitWorkspaceView(fixture.Provider, _tempDir);
        var state = typeof(MainShellView)
            .GetProperty("ActiveTabState", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Shell)!;
        var stateType = state.GetType();
        stateType.GetProperty("Page", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(state, "Git");
        stateType.GetProperty("GitView", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(state, gitView);

        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        var blocked = PressRootKey(fixture.Shell, "2", Primary);
        Assert.True(blocked.DefaultPrevented);
        Assert.True(host.IsOpen);
        Assert.Equal("changes", gitView.ActiveTab);

        host.Hide();
        var allowed = PressRootKey(fixture.Shell, "2", Primary);
        Assert.True(allowed.DefaultPrevented);
        Assert.Equal("history", gitView.ActiveTab);
    }

    [Fact]
    public async Task NativeMenuOpen_RecordingStillCapturesInsteadOfExecutingFileShortcut()
    {
        var shortcuts = new ShortcutService(null);
        Assert.True(
            shortcuts.TrySet(
                ShortcutIds.Delete,
                new ShortcutBinding(Key.J, KeyModifiers.None),
                out var error,
                out _),
            error);
        await using var fixture = await CreateShellAsync(shortcuts);
        SelectSyntheticEntry(fixture);
        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        var captured = new List<(Key Key, KeyModifiers Modifiers)>();
        using (shortcuts.BeginRecording((key, modifiers) => captured.Add((key, modifiers))))
        {
            var ke = PressRootKey(fixture.Shell, "j");
            Assert.True(ke.DefaultPrevented);
            Assert.True(ke.IsPropagationStopped);
        }

        var recorded = Assert.Single(captured);
        Assert.Equal(Key.J, recorded.Key);
        Assert.Equal(KeyModifiers.None, recorded.Modifiers);
        Assert.True(host.IsOpen);
        Assert.Empty(controller.Events);
    }

    [Fact]
    public async Task MenuClosed_FileShortcutStillDispatchesThroughUnchangedPath()
    {
        await using var fixture = await CreateShellAsync();
        SelectSyntheticEntry(fixture);
        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        fixture.Shell.NativeContextMenuHostForTests = host;
        fixture.Shell.GlobalShortcutCallbacksTransformForTests =
            callbacks => WithFakeActions(callbacks, host, controller);

        var ke = PressRootKey(fixture.Shell, "Delete");

        Assert.True(ke.DefaultPrevented);
        var fired = Assert.Single(controller.Events);
        Assert.Equal(ShortcutIds.Delete, fired.Action);
        Assert.False(fired.MenuOpenAtInvocation);
    }

    [Fact]
    public async Task NativeMenuOpen_DoesNotOccludeInfoPanelPreview_AndKeepsMenuKeyScope()
    {
        await using var fixture = await CreateShellAsync();
        var host = new FakeNativeMenuHost();
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        var computeOccluded = typeof(MainShellView).GetMethod(
            "ComputeInfoPanelOccluded",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ComputeInfoPanelOccluded not found.");
        Assert.False((bool)computeOccluded.Invoke(fixture.Shell, null)!);

        var down = PressRootKey(fixture.Shell, "ArrowDown");
        Assert.True(down.DefaultPrevented);
        Assert.True(down.IsPropagationStopped);
        Assert.True(host.IsOpen);
        Assert.Empty(controller.Events);
        Assert.False((bool)computeOccluded.Invoke(fixture.Shell, null)!);
    }

    [Fact]
    public async Task NativeMenuWithoutInputProtection_StaysNativeAndOccludesPreview()
    {
        await using var fixture = await CreateShellAsync();
        var host = new FakeNativeMenuHost { OccludePreview = true };
        var controller = new FakeShortcutController();
        OpenNativeMenu(fixture, host, controller);

        var computeOccluded = typeof(MainShellView).GetMethod(
            "ComputeInfoPanelOccluded", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True(host.IsOpen);
        Assert.Null(fixture.Shell.ContextMenuForTests);
        Assert.True((bool)computeOccluded.Invoke(fixture.Shell, null)!);

        fixture.Shell.DismissContextMenuForTests();
        Assert.False(host.IsOpen);
        Assert.False((bool)computeOccluded.Invoke(fixture.Shell, null)!);
    }

    [Fact]
    public async Task InWindowMenuFallback_StillOccludesPreview_ToAvoidNativeOverlayClipping()
    {
        await using var fixture = await CreateShellAsync();
        fixture.Shell.ShowContextMenuForTests(
            [new ContextMenuEntry("打开", null, () => { })],
            new global::AwAUI.Point(10, 10),
            entryMenu: true);

        var computeOccluded = typeof(MainShellView).GetMethod(
            "ComputeInfoPanelOccluded",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ComputeInfoPanelOccluded not found.");
        Assert.True((bool)computeOccluded.Invoke(fixture.Shell, null)!);

        fixture.Shell.DismissContextMenuForTests();
        Assert.False((bool)computeOccluded.Invoke(fixture.Shell, null)!);
    }

    private async Task<ShellFixture> CreateShellAsync(IShortcutService? shortcuts = null)
    {
        shortcuts ??= new ShortcutService(null);
        var services = new ServiceCollection();
        services.AddSingleton<IShortcutService>(shortcuts);
        var provider = services.BuildServiceProvider();
        var fs = new MacExplorer.Platforms.MacCatalyst.Services.MacFileService();
        var fileList = new FileListViewModel(
            new NavigationViewModel(fs),
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fs);
        var shell = new MainShellView(
            new MainWindowViewModel(fileList),
            provider,
            initialPath: _tempDir);
        await shell.RestoredFolderTabsTask;
        return new ShellFixture(provider, fileList, shell, shortcuts);
    }

    private static void OpenNativeMenu(
        ShellFixture fixture,
        FakeNativeMenuHost host,
        FakeShortcutController controller,
        bool entryMenu = true)
    {
        fixture.Shell.NativeContextMenuHostForTests = host;
        fixture.Shell.ShowContextMenuForTests(
            [new ContextMenuEntry("打开", null, () => { })],
            new global::AwAUI.Point(10, 10),
            entryMenu: entryMenu);
        fixture.Shell.GlobalShortcutCallbacksTransformForTests =
            callbacks => WithFakeActions(callbacks, host, controller);
    }

    private static void SelectSyntheticEntry(ShellFixture fixture)
    {
        fixture.FileList.SelectedEntries = new ObservableCollection<FileSystemEntry>
        {
            new()
            {
                Name = "probe.txt",
                FullPath = "/tmp/awaui-probe.txt",
                IsDirectory = false
            }
        };
    }

    private static KeyEvent PressRootKey(
        MainShellView shell,
        string key,
        AwKeyModifiers modifiers = AwKeyModifiers.None)
    {
        var ke = MakeKeyEvent(key, modifiers);
        var method = typeof(MainShellView).GetMethod(
            "OnRootPreviewKeyDown",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("OnRootPreviewKeyDown not found.");
        method.Invoke(shell, [ke]);
        return ke;
    }

    private static KeyEvent MakeKeyEvent(
        string key,
        AwKeyModifiers modifiers = AwKeyModifiers.None)
    {
        var evt = new KeyEvent("keydown");
        SetEventProp(evt, nameof(KeyEvent.Key), key);
        SetEventProp(evt, nameof(KeyEvent.Modifiers), modifiers);
        return evt;
    }

    private static void SetEventProp(object evt, string propName, object? value)
    {
        var type = evt.GetType();
        while (type != null)
        {
            var field = type.GetField(
                $"<{propName}>k__BackingField",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (field != null)
            {
                field.SetValue(evt, value);
                return;
            }
            type = type.BaseType;
        }
        var prop = evt.GetType().GetProperty(
            propName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        prop?.SetValue(evt, value);
    }

    private static ShortcutCallbacks WithFakeActions(
        ShortcutCallbacks real,
        FakeNativeMenuHost host,
        FakeShortcutController controller)
    {
        return new ShortcutCallbacks
        {
            IsFilePage = real.IsFilePage,
            IsOverlayOpen = real.IsOverlayOpen,
            CanExecuteFileShortcut = real.CanExecuteFileShortcut,
            DismissContextMenu = real.DismissContextMenu,
            DismissModal = real.DismissModal,
            DismissSuperPreview = real.DismissSuperPreview,
            DismissGlobalSearch = real.DismissGlobalSearch,
            DismissToolbarPopovers = real.DismissToolbarPopovers,
            CancelInlineRename = real.CancelInlineRename,
            ClearSearch = real.ClearSearch,
            TryEscape = real.TryEscape,
            PageSearch = () => controller.Record(ShortcutIds.PageSearch, host),
            GlobalSearch = () => controller.Record(ShortcutIds.GlobalSearch, host),
            GitWorkspace = () => controller.Record(ShortcutIds.GitWorkspace, host),
            NewTab = () => controller.Record(ShortcutIds.NewTab, host),
            CloseTab = () => controller.Record(ShortcutIds.CloseTab, host),
            NextTab = () => controller.Record(ShortcutIds.NextTab, host),
            PreviousTab = () => controller.Record(ShortcutIds.PreviousTab, host),
            SelectTabByNumber = n => controller.Record($"tab:{n}", host),
            PathInput = () => controller.Record(ShortcutIds.PathInput, host),
            Home = () => controller.Record(ShortcutIds.Home, host),
            Up = () => controller.Record(ShortcutIds.Up, host),
            Back = () => controller.Record(ShortcutIds.Back, host),
            Forward = () => controller.Record(ShortcutIds.Forward, host),
            Refresh = () => controller.Record(ShortcutIds.Refresh, host),
            Copy = () => controller.Record(ShortcutIds.Copy, host),
            Cut = () => controller.Record(ShortcutIds.Cut, host),
            Paste = () => controller.Record(ShortcutIds.Paste, host),
            Duplicate = () => controller.Record("file.duplicate", host),
            Rename = () => controller.Record(ShortcutIds.Rename, host),
            Delete = () => controller.Record(ShortcutIds.Delete, host),
            SelectAll = () => controller.Record(ShortcutIds.SelectAll, host),
            Undo = () => controller.Record(ShortcutIds.Undo, host),
            Open = () => controller.Record(ShortcutIds.Open, host),
            NewFolder = () => controller.Record(ShortcutIds.NewFolder, host),
            NewFile = () => controller.Record(ShortcutIds.NewFile, host),
            CopyPath = () => controller.Record(ShortcutIds.CopyPath, host),
            BatchRename = () => controller.Record(ShortcutIds.BatchRename, host),
            QuickPreview = () => controller.Record(ShortcutIds.Preview, host),
            TogglePreviewPane = () => controller.Record(ShortcutIds.PreviewPane, host),
            ToggleInfoPanel = () => controller.Record(ShortcutIds.Info, host),
            OpenSettings = () => controller.Record("settings", host),
            SetViewMode = mode => controller.Record($"view:{mode}", host),
            ToggleSidebar = () => controller.Record("sidebar", host),
            ToggleCopilot = () => controller.Record("copilot", host),
            ToggleFileDelivery = () => controller.Record("delivery", host),
            OpenTrash = () => controller.Record("trash", host)
        };
    }

    private readonly record struct ShortcutEvent(string Action, bool MenuOpenAtInvocation);

    private sealed class FakeShortcutController
    {
        public List<ShortcutEvent> Events { get; } = [];

        public void Record(string action, FakeNativeMenuHost host)
            => Events.Add(new ShortcutEvent(action, host.IsOpen));
    }

    private sealed class FakeNativeMenuHost : MainShellView.INativeContextMenuHostForTests
    {
        public bool IsOpen { get; private set; }
        public bool OccludePreview { get; init; }
        public bool RequiresPreviewOcclusion => IsOpen && OccludePreview;
        public IReadOnlyList<ContextMenuEntry> Items { get; private set; } = [];
        public List<string> HandledKeys { get; } = [];
        public Func<KeyEvent, bool>? OnKey { get; set; }

        public void Show(
            IReadOnlyList<ContextMenuEntry> items,
            global::AwAUI.Point pos,
            Action? onDismiss,
            Action<global::AwAUI.Point>? onRightClickElsewhere)
        {
            Items = items;
            IsOpen = true;
        }

        public void UpdateItems(IReadOnlyList<ContextMenuEntry> items) => Items = items;

        public void Hide() => IsOpen = false;

        public bool HandleKeyDown(KeyEvent ke)
        {
            if (!IsOpen || OnKey == null || !OnKey(ke))
                return false;
            ke.PreventDefault();
            ke.StopPropagation();
            HandledKeys.Add(ke.Key);
            return true;
        }
    }

    private sealed class ShellFixture : IAsyncDisposable
    {
        public ShellFixture(
            ServiceProvider provider,
            FileListViewModel fileList,
            MainShellView shell,
            IShortcutService shortcuts)
        {
            Provider = provider;
            FileList = fileList;
            Shell = shell;
            Shortcuts = shortcuts;
        }

        public ServiceProvider Provider { get; }
        public FileListViewModel FileList { get; }
        public MainShellView Shell { get; }
        public IShortcutService Shortcuts { get; }

        public async ValueTask DisposeAsync()
        {
            Shell.DismissContextMenuForTests();
            Shell.DisposeSessionForTests();
            App.ResetSessionStateForTests();
            FileList.Dispose();
            await Provider.DisposeAsync();
        }
    }
}
