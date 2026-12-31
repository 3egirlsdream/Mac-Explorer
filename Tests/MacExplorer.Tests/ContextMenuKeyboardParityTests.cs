using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Platform.MacOS;
using MacExplorer.AwAUI.Views;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class ContextMenuKeyboardParityTests : IDisposable
{
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");
    private static readonly MethodInfo ComponentOnMountMethod =
        typeof(Component).GetMethod("OnMount", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.OnMount() not found.");
    private static readonly MethodInfo ComponentOnUnmountMethod =
        typeof(Component).GetMethod("OnUnmount", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.OnUnmount() not found.");
    private static readonly PropertyInfo ComponentIsMountedProp =
        typeof(Component).GetProperty("IsMounted", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.IsMounted not found.");

    public ContextMenuKeyboardParityTests()
    {
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    [Fact]
    public void MenuRows_AreKeyboardFocusable_ArrowsSkipDisabled_AndEnterActivates()
    {
        var actions = new List<string>();
        var dismissed = 0;
        var token = new object();
        var restored = new List<object?>();
        var menu = new AwContextMenuView
        {
            Items =
            [
                new("复制", null, () => actions.Add("copy"), IsQuickAction: true),
                ContextMenuEntry.Separator(),
                new("打开", null, () => actions.Add("open")),
                new("禁用", null, () => actions.Add("disabled"), IsDisabled: true),
                new("打开方式", null, () => actions.Add("parent"), SubMenuItems:
                [
                    new("编辑器", null, () => actions.Add("editor"))
                ])
            ],
            CaptureFocusForTest = () => token,
            RestoreFocusForTest = restored.Add,
            OnDismiss = () => dismissed++
        };

        var root = BuildNode(menu);
        MountComponent(menu);
        try
        {
            Assert.Equal("q:0", menu.FocusedKeyForTest);

            var quick = Assert.Single(FindElements(root).OfType<Div>(), e => HasClass(e, "ctx-quick-surface"));
            Assert.Equal(0, quick.TabIndex);
            Assert.Equal("menuitem", quick.Attributes["role"]);
            Assert.Equal("复制", quick.Attributes["aria-label"]);

            var open = RequireMenuItem(root, "打开");
            var disabled = RequireMenuItem(root, "禁用");
            var openWith = RequireMenuItem(root, "打开方式");
            Assert.Equal(0, open.TabIndex);
            Assert.Equal("menuitem", open.Attributes["role"]);
            Assert.Equal("menu", openWith.Attributes["aria-haspopup"]);
            Assert.Equal("false", openWith.Attributes["aria-expanded"]);
            Assert.Equal(-1, disabled.TabIndex);
            Assert.Equal("true", disabled.Attributes["aria-disabled"]);
            Assert.Null(disabled.OnKeyDown);

            PressKey(quick, "ArrowDown");
            Assert.Equal("r:0", menu.FocusedKeyForTest);
            PressKey(open, "ArrowDown");
            Assert.Equal("r:2", menu.FocusedKeyForTest);
            PressKey(openWith, "ArrowDown");
            Assert.Equal("q:0", menu.FocusedKeyForTest);
            PressKey(quick, "ArrowUp");
            Assert.Equal("r:2", menu.FocusedKeyForTest);

            PressKey(open, "Enter");
            Assert.Equal(["open"], actions);
            Assert.Equal(1, dismissed);
            Assert.Equal([token], restored);
        }
        finally
        {
            UnmountComponent(menu);
        }
    }

    [Fact]
    public void Submenu_ArrowRightOpens_ArrowLeftClosesOneLevel_AndEnterActivatesChild()
    {
        var actions = new List<string>();
        var dismissed = 0;
        var token = new object();
        var restored = new List<object?>();
        var menu = new AwContextMenuView
        {
            Items =
            [
                new("打开", null, () => actions.Add("open")),
                new("打开方式", null, () => actions.Add("parent"), SubMenuItems:
                [
                    new("编辑器 A", null, () => actions.Add("editor-a")),
                    new("禁用", null, () => actions.Add("disabled"), IsDisabled: true),
                    new("编辑器 B", null, () => actions.Add("editor-b"))
                ])
            ],
            CaptureFocusForTest = () => token,
            RestoreFocusForTest = restored.Add,
            OnDismiss = () => dismissed++
        };

        var root = BuildNode(menu);
        MountComponent(menu);
        try
        {
            var openWith = RequireMenuItem(root, "打开方式");
            PressKey(openWith, "ArrowRight");
            Assert.Equal([1], menu.OpenSubmenuPathForTest);
            Assert.Equal("r:1.0", menu.FocusedKeyForTest);

            var expanded = BuildNode(menu);
            Assert.Equal("true", RequireMenuItem(expanded, "打开方式").Attributes["aria-expanded"]);
            var editorA = RequireMenuItem(expanded, "编辑器 A");
            Assert.NotNull(FindMenuItem(expanded, "编辑器 B"));
            PressKey(editorA, "ArrowDown");
            Assert.Equal("r:1.2", menu.FocusedKeyForTest);

            PressKey(editorA, "ArrowLeft");
            Assert.Empty(menu.OpenSubmenuPathForTest);
            Assert.Equal("r:1", menu.FocusedKeyForTest);
            Assert.Equal(0, dismissed);
            Assert.Empty(restored);

            var collapsed = BuildNode(menu);
            Assert.Null(FindMenuItem(collapsed, "编辑器 A"));
            var openWithAgain = RequireMenuItem(collapsed, "打开方式");
            PressKey(openWithAgain, "Enter");
            Assert.Equal([1], menu.OpenSubmenuPathForTest);
            Assert.Equal("r:1.0", menu.FocusedKeyForTest);

            var reopened = BuildNode(menu);
            PressKey(RequireMenuItem(reopened, "编辑器 B"), "Enter");
            Assert.Equal(["editor-b"], actions);
            Assert.Equal(1, dismissed);
            Assert.Equal([token], restored);
        }
        finally
        {
            UnmountComponent(menu);
        }
    }

    [Fact]
    public void Escape_FromSubmenu_ClosesWholeMenuAndRestoresFocusOnce()
    {
        var dismissed = 0;
        var token = new object();
        var restored = new List<object?>();
        var menu = new AwContextMenuView
        {
            Items =
            [
                new("打开方式", null, () => { }, SubMenuItems:
                [
                    new("编辑器 A", null, () => { }),
                    new("编辑器 B", null, () => { })
                ])
            ],
            CaptureFocusForTest = () => token,
            RestoreFocusForTest = restored.Add,
            OnDismiss = () => dismissed++
        };

        var root = BuildNode(menu);
        MountComponent(menu);
        var mounted = true;
        try
        {
            PressKey(RequireMenuItem(root, "打开方式"), "ArrowRight");
            Assert.Equal([0], menu.OpenSubmenuPathForTest);
            var expanded = BuildNode(menu);
            var escape = MakeKeyEvent("Escape");
            var editorA = RequireMenuItem(expanded, "编辑器 A");
            Assert.NotNull(editorA.OnKeyDown);
            editorA.OnKeyDown!(escape);
            Assert.True(escape.DefaultPrevented);
            Assert.True(escape.IsPropagationStopped);
            Assert.Empty(menu.OpenSubmenuPathForTest);
            Assert.Equal(1, dismissed);
            Assert.Equal([token], restored);

            UnmountComponent(menu);
            mounted = false;
            Assert.Equal(1, dismissed);
            Assert.Equal([token], restored);
        }
        finally
        {
            if (mounted)
                UnmountComponent(menu);
        }
    }

    [Fact]
    public async Task RootPreviewEscape_DefersToMenu_AndSingleEscapeClosesWholeMenuWithFocusRestore()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"awaui-menu-root-preview-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var fs = new MacExplorer.Platforms.MacCatalyst.Services.MacFileService();
        using var fl = new FileListViewModel(
            new NavigationViewModel(fs),
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fs);
        var shell = new MainShellView(new MainWindowViewModel(fl), provider, initialPath: tempDir);
        AwContextMenuView? menu = null;
        var mounted = false;
        var focusToken = new object();
        var restored = new List<object?>();
        try
        {
            await shell.RestoredFolderTabsTask;
            menu = shell.ShowContextMenuForTests(
                [
                    new ContextMenuEntry("打开方式", null, () => { }, SubMenuItems:
                    [
                        new ContextMenuEntry("编辑器 A", null, () => { })
                    ])
                ],
                new global::AwAUI.Point(10, 10));
            Assert.NotNull(menu);
            menu.CaptureFocusForTest = () => focusToken;
            menu.RestoreFocusForTest = restored.Add;
            var initialRoot = Assert.IsType<Div>(BuildNode(menu));
            MountComponent(menu);
            mounted = true;
            PressKey(RequireMenuItem(initialRoot, "打开方式"), "ArrowRight");
            Assert.Equal([0], menu.OpenSubmenuPathForTest);

            var onPreview = typeof(MainShellView).GetMethod(
                "OnRootPreviewKeyDown",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var escape = MakeKeyEvent("Escape");
            onPreview.Invoke(shell, [escape]);
            Assert.False(escape.DefaultPrevented);
            Assert.False(escape.IsPropagationStopped);
            Assert.Same(menu, shell.ContextMenuForTests);
            Assert.Equal([0], menu.OpenSubmenuPathForTest);

            var expandedRoot = Assert.IsType<Div>(BuildNode(menu));
            var editorA = RequireMenuItem(expandedRoot, "编辑器 A");
            Assert.NotNull(editorA.OnKeyDown);
            editorA.OnKeyDown!(escape);
            Assert.True(escape.DefaultPrevented);
            Assert.True(escape.IsPropagationStopped);
            Assert.Empty(menu.OpenSubmenuPathForTest);
            Assert.Null(shell.ContextMenuForTests);
            Assert.Equal([focusToken], restored);
            Assert.False(shell.DismissContextMenuForTests());
        }
        finally
        {
            if (mounted && menu != null)
                UnmountComponent(menu);
            shell.DisposeSessionForTests();
            App.ResetSessionStateForTests();
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativePopupEscape_WithOpenSubmenu_DismissesWholeMenu(bool isSubmenuWindow)
    {
        var dismissed = 0;
        var submenuClosed = 0;
        var restored = 0;
        var menu = new AwContextMenuView
        {
            Items =
            [
                new("打开方式", null, () => { }, SubMenuItems:
                [
                    new("编辑器 A", null, () => { })
                ])
            ],
            IsNativePopupHost = true,
            IsSubmenuWindow = isSubmenuWindow,
            CaptureFocusForTest = () => new object(),
            RestoreFocusForTest = _ => restored++,
            OnDismiss = () => dismissed++,
            OnSubmenuCloseRequested = () => submenuClosed++
        };

        var root = BuildNode(menu);
        MountComponent(menu);
        try
        {
            PressKey(RequireMenuItem(root, "打开方式"), "ArrowRight");
            Assert.Equal([0], menu.OpenSubmenuPathForTest);

            var escape = MakeKeyEvent("Escape");
            var openWith = RequireMenuItem(BuildNode(menu), "打开方式");
            Assert.NotNull(openWith.OnKeyDown);
            openWith.OnKeyDown!(escape);
            Assert.True(escape.DefaultPrevented);
            Assert.True(escape.IsPropagationStopped);
            Assert.Equal(1, dismissed);
            Assert.Equal(0, submenuClosed);
            Assert.Empty(menu.OpenSubmenuPathForTest);
            Assert.Equal(isSubmenuWindow ? 0 : 1, restored);
        }
        finally
        {
            UnmountComponent(menu);
        }
    }

    [Fact]
    public void BackdropClick_DismissesWithoutStealingFocus()
    {
        var dismissed = 0;
        var restored = 0;
        var menu = new AwContextMenuView
        {
            Items = [new("打开", null, () => { })],
            CaptureFocusForTest = () => new object(),
            RestoreFocusForTest = _ => restored++,
            OnDismiss = () => dismissed++
        };

        var root = BuildNode(menu);
        MountComponent(menu);
        try
        {
            Assert.DoesNotContain(FindElements(root).OfType<Div>(), e =>
                e.Style.Text?.Contains("position:fixed", StringComparison.Ordinal) == true
                && e.Style.Text.Contains("inset:0", StringComparison.Ordinal));
            var watcher = FindWatcher(root);
            Assert.NotNull(watcher);
            watcher!.HandlePreviewPointerDown(new PointerEvent("pointerdown", false));
            Assert.Equal(1, dismissed);
            Assert.Equal(0, restored);
        }
        finally
        {
            UnmountComponent(menu);
        }
    }

    private static LightDismissWatcher? FindWatcher(Node node)
    {
        if (node is LightDismissWatcher w) return w;
        if (node is ElementNode el)
            foreach (var c in el.Children)
                if (FindWatcher(c) is { } found) return found;
        return null;
    }

    [Fact]
    public void Submenu_ArrowRight_FocusesChildAfterBuildAndMount_AndArrowDownStaysInSubmenu()
    {
        var dispatcher = new TestDispatcherScope();
        var menu = new AwContextMenuView { Items = BuildSubmenuItems() };
        var root = new UIRoot();
        try
        {
            root.Mount(menu);
            dispatcher.Drain();
            RequireFocusedElement(root, "打开方式");

            DispatchKey(root, PhysicalKey.ArrowRight, "ArrowRight");
            dispatcher.Drain();
            root.RunFrame();
            dispatcher.Drain();

            Assert.Equal([0], menu.OpenSubmenuPathForTest);
            Assert.Equal("r:0.0", menu.FocusedKeyForTest);
            RequireFocusedElement(root, "编辑器 A");

            DispatchKey(root, PhysicalKey.ArrowDown, "ArrowDown");
            Assert.Equal("r:0.2", menu.FocusedKeyForTest);
            RequireFocusedElement(root, "编辑器 B");
        }
        finally
        {
            root.Unmount();
            dispatcher.Dispose();
        }
    }

    [Fact]
    public void StaleSubmenuFocusRequest_DoesNotStealFocusAfterArrowDown()
    {
        var dispatcher = new TestDispatcherScope();
        var menu = new AwContextMenuView { Items = BuildSubmenuItems() };
        var root = new UIRoot();
        try
        {
            root.Mount(menu);
            dispatcher.Drain();
            RequireFocusedElement(root, "打开方式");

            DispatchKey(root, PhysicalKey.ArrowRight, "ArrowRight");
            root.RunFrame();
            Assert.True(dispatcher.PendingCount > 0);

            DispatchKey(root, PhysicalKey.ArrowDown, "ArrowDown");
            Assert.Equal("r:1", menu.FocusedKeyForTest);
            RequireFocusedElement(root, "复制");

            dispatcher.Drain();
            Assert.Equal("r:1", menu.FocusedKeyForTest);
            RequireFocusedElement(root, "复制");
        }
        finally
        {
            root.Unmount();
            dispatcher.Dispose();
        }
    }

    [Fact]
    public void ReplaceItems_WithOpenSubmenu_PreservesSubmenuAndFocusedElement()
    {
        var dispatcher = new TestDispatcherScope();
        var menu = new AwContextMenuView { Items = BuildSubmenuItems("编辑器 A") };
        var root = new UIRoot();
        try
        {
            root.Mount(menu);
            dispatcher.Drain();
            DispatchKey(root, PhysicalKey.ArrowRight, "ArrowRight");
            root.RunFrame();
            dispatcher.Drain();
            RequireFocusedElement(root, "编辑器 A");

            menu.ReplaceItems(BuildSubmenuItems("编辑器 A 更新"), resetSubmenu: false);
            root.RunFrame();
            dispatcher.Drain();

            Assert.Equal([0], menu.OpenSubmenuPathForTest);
            RequireFocusedElement(root, "编辑器 A 更新");

            menu.ReplaceItems(BuildSubmenuItems("编辑器 A 重置"), resetSubmenu: true);
            root.RunFrame();
            dispatcher.Drain();

            Assert.Empty(menu.OpenSubmenuPathForTest);
            RequireFocusedElement(root, "打开方式");
        }
        finally
        {
            root.Unmount();
            dispatcher.Dispose();
        }
    }

    [Fact]
    public void Escape_FromSubmenu_ClosesWholeMenu_AndRestoresActualFocusManagerFocus()
    {
        var dispatcher = new TestDispatcherScope();
        var host = new MenuHostComponent();
        var menu = new AwContextMenuView { Items = BuildSubmenuItems() };
        var dismissed = 0;
        menu.OnDismiss = () =>
        {
            dismissed++;
            host.Menu = null;
            host.Refresh();
        };
        var root = new UIRoot();
        try
        {
            root.Mount(host);
            var trigger = RequireElementByAriaLabel(root, "trigger");
            Assert.True(trigger.Focus());
            RequireFocusedElement(root, "trigger");

            host.Menu = menu;
            host.Refresh();
            root.RunFrame();
            dispatcher.Drain();
            RequireFocusedElement(root, "打开方式");

            DispatchKey(root, PhysicalKey.ArrowRight, "ArrowRight");
            root.RunFrame();
            dispatcher.Drain();
            RequireFocusedElement(root, "编辑器 A");

            DispatchKey(root, PhysicalKey.Escape, "Escape");
            root.RunFrame();
            dispatcher.Drain();

            Assert.Equal(1, dismissed);
            Assert.Null(host.Menu);
            RequireFocusedElement(root, "trigger");
        }
        finally
        {
            root.Unmount();
            dispatcher.Dispose();
        }
    }

    [Fact]
    public void Escape_BeforeSubmenuFocusCallback_CancelsStaleFocusAndRestoresTrigger()
    {
        var dispatcher = new TestDispatcherScope();
        var host = new MenuHostComponent();
        var menu = new AwContextMenuView { Items = BuildSubmenuItems() };
        menu.OnDismiss = () =>
        {
            host.Menu = null;
            host.Refresh();
        };
        var root = new UIRoot();
        try
        {
            root.Mount(host);
            var trigger = RequireElementByAriaLabel(root, "trigger");
            Assert.True(trigger.Focus());

            host.Menu = menu;
            host.Refresh();
            root.RunFrame();
            dispatcher.Drain();

            DispatchKey(root, PhysicalKey.ArrowRight, "ArrowRight");
            root.RunFrame();
            Assert.True(dispatcher.PendingCount > 0);

            DispatchKey(root, PhysicalKey.Escape, "Escape");
            dispatcher.Drain();
            root.RunFrame();

            Assert.Null(host.Menu);
            RequireFocusedElement(root, "trigger");
        }
        finally
        {
            root.Unmount();
            dispatcher.Dispose();
        }
    }

    [Fact]
    public void NativePopupHost_RoutesArrowDownThroughMenuView_WithRealFocusManager()
    {
        var dispatcher = new TestDispatcherScope();
        var menu = new AwContextMenuView
        {
            IsNativePopupHost = true,
            Items =
            [
                new("A", null, () => { }),
                new("B", null, () => { })
            ]
        };
        var host = new MacNativeContextMenuHost();
        var root = new UIRoot();
        try
        {
            root.Mount(menu);
            dispatcher.Drain();
            RequireFocusedElement(root, "A");

            SetPrivateField(host, "_menuView", menu);
            SetPrivateField(host, "_isOpen", true);
            var key = MakeKeyEvent("ArrowDown");

            Assert.True(host.HandleKeyDown(key));
            Assert.True(key.DefaultPrevented);
            Assert.True(key.IsPropagationStopped);
            Assert.Equal("r:1", menu.FocusedKeyForTest);
            RequireFocusedElement(root, "B");
        }
        finally
        {
            host.Dispose();
            root.Unmount();
            dispatcher.Dispose();
        }
    }

    [Fact]
    public void NativePopupHost_FocusRowByLabel_ClearsSubmenuPath_AndRestoresParentFocus()
    {
        var dispatcher = new TestDispatcherScope();
        var menu = new AwContextMenuView
        {
            IsNativePopupHost = true,
            Items = BuildSubmenuItems(),
            OnSubmenuOpenRequested = (_, _, _) => { }
        };
        var root = new UIRoot();
        try
        {
            root.Mount(menu);
            dispatcher.Drain();
            RequireFocusedElement(root, "打开方式");

            DispatchKey(root, PhysicalKey.ArrowRight, "ArrowRight");
            Assert.Equal([0], menu.OpenSubmenuPathForTest);
            Assert.True(menu.FocusRowByLabel("打开方式"));

            root.RunFrame();
            dispatcher.Drain();
            Assert.Empty(menu.OpenSubmenuPathForTest);
            RequireFocusedElement(root, "打开方式");
        }
        finally
        {
            root.Unmount();
            dispatcher.Dispose();
        }
    }

    [Fact]
    public async Task MainShell_ReopenContextMenu_ReplacesLiveInstance_AndHydrationUpdatesLiveMenu()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"awaui-menu-reopen-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var fs = new MacExplorer.Platforms.MacCatalyst.Services.MacFileService();
        using var fl = new FileListViewModel(
            new NavigationViewModel(fs),
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fs);
        var shell = new MainShellView(new MainWindowViewModel(fl), provider, initialPath: tempDir);
        TestDispatcherScope? dispatcher = null;
        UIRoot? root = null;
        try
        {
            await shell.RestoredFolderTabsTask;
            dispatcher = new TestDispatcherScope();
            var host = new MenuHostComponent
            {
                MenuProvider = () => shell.ContextMenuForTests
            };
            root = new UIRoot();
            var first = shell.ShowContextMenuForTests(
                [new("原始 A", null, () => { })],
                new global::AwAUI.Point(10, 10));
            Assert.NotNull(first);
            var firstMenu = first!;
            var firstKey = firstMenu.Key as string;
            Assert.False(string.IsNullOrWhiteSpace(firstKey));
            Assert.Same(firstMenu, shell.ContextMenuForTests);

            root.Mount(host);
            dispatcher.Drain();
            RequireFocusedElement(root, "原始 A");

            var second = shell.ShowContextMenuForTests(
                [
                    new("重开 B", null, () => { }),
                    new("重开 C", null, () => { })
                ],
                new global::AwAUI.Point(20, 20));
            Assert.NotNull(second);
            var secondMenu = second!;
            Assert.NotSame(firstMenu, secondMenu);
            Assert.NotEqual(firstKey, secondMenu.Key as string);
            Assert.Same(secondMenu, shell.ContextMenuForTests);

            host.Refresh();
            root.RunFrame();
            dispatcher.Drain();

            Assert.False(firstMenu.IsMounted);
            Assert.True(secondMenu.IsMounted);
            RequireFocusedElement(root, "重开 B");

            var sessionField = typeof(MainShellView).GetField(
                "_activeContextMenuSession",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var session = sessionField.GetValue(shell);
            Assert.NotNull(session);
            var apply = typeof(MainShellView).GetMethod(
                "TryApplyHydratedContextMenu",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            IReadOnlyList<ContextMenuEntry> hydrated =
            [
                new("重开 B 已更新", null, () => { }),
                new("重开 C", null, () => { })
            ];
            Assert.True((bool)apply.Invoke(shell, [session, hydrated])!);

            root.RunFrame();
            dispatcher.Drain();
            RequireFocusedElement(root, "重开 B 已更新");
            Assert.NotNull(FindElementByAriaLabel(root, "重开 B 已更新"));
        }
        finally
        {
            root?.Unmount();
            dispatcher?.Dispose();
            shell.DisposeSessionForTests();
            App.ResetSessionStateForTests();
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    private static IReadOnlyList<ContextMenuEntry> BuildSubmenuItems(string editorLabel = "编辑器 A")
        =>
        [
            new("打开方式", null, () => { }, SubMenuItems:
            [
                new(editorLabel, null, () => { }),
                new("禁用", null, () => { }, IsDisabled: true),
                new("编辑器 B", null, () => { })
            ]),
            new("复制", null, () => { })
        ];

    private static void DispatchKey(UIRoot root, PhysicalKey physicalKey, string key)
        => root.Input.DispatchKey(new RawKeyEvent(
            RawKeyEventType.Down,
            physicalKey,
            KeyModifiers.None,
            false,
            0,
            TimeSpan.Zero,
            key));

    private static Element RequireElementByAriaLabel(UIRoot root, string label)
        => FindElementByAriaLabel(root, label)
           ?? throw new InvalidOperationException($"Element '{label}' not found.");

    private static Element? FindElementByAriaLabel(UIRoot root, string label)
        => FindElementByAriaLabel(root.RootElement, label);

    private static Element? FindElementByAriaLabel(Element? element, string label)
    {
        if (element == null) return null;
        if (string.Equals(AriaLabelOf(element), label, StringComparison.Ordinal))
            return element;
        foreach (var child in element.Children)
        {
            if (FindElementByAriaLabel(child, label) is { } found)
                return found;
        }
        return null;
    }

    private static Element RequireFocusedElement(UIRoot root, string expectedAriaLabel)
    {
        var focused = root.FocusManager.FocusedElement;
        Assert.NotNull(focused);
        Assert.Equal(expectedAriaLabel, AriaLabelOf(focused!) ?? string.Empty);
        return focused;
    }

    private static string? AriaLabelOf(Element element)
        => !string.IsNullOrEmpty(element.AriaLabel) ? element.AriaLabel : element.GetAttribute("aria-label");

    private static void SetPrivateField<T>(object target, string name, T value)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field '{name}' not found on {target.GetType().Name}.");
        field.SetValue(target, value);
    }

    private sealed class MenuHostComponent : Component
    {
        public AwContextMenuView? Menu { get; set; }
        public Func<AwContextMenuView?>? MenuProvider { get; set; }
        public void Refresh() => Invalidate();

        protected override Node Build()
        {
            var root = new Div { Style = "position:relative;width:400px;height:300px;" };
            root.Children.Add(new Div
            {
                TabIndex = 0,
                AriaLabel = "trigger",
                Style = "width:20px;height:20px;"
            });
            var menu = MenuProvider?.Invoke() ?? Menu;
            if (menu != null)
                root.Children.Add(menu);
            return root;
        }
    }

    private sealed class TestDispatcherScope : IDisposable
    {
        private static readonly FieldInfo AwDispatcherField = typeof(Dispatcher)
            .GetField("_awDispatcher", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("_awDispatcher field not found.");
        private static readonly FieldInfo UiThreadIdField = typeof(Dispatcher)
            .GetField("_uiThreadId", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("_uiThreadId field not found.");

        private readonly object? _savedAwDispatcher;
        private readonly int _savedUiThreadId;
        private readonly QueuedDispatcher _dispatcher = new();

        public int PendingCount => _dispatcher.PendingCount;

        public TestDispatcherScope()
        {
            _savedAwDispatcher = AwDispatcherField.GetValue(null);
            _savedUiThreadId = (int)(UiThreadIdField.GetValue(null) ?? 0);
            AwDispatcherField.SetValue(null, _dispatcher);
            UiThreadIdField.SetValue(null, Environment.CurrentManagedThreadId);
        }

        public int Drain() => _dispatcher.Drain();

        public void Dispose()
        {
            AwDispatcherField.SetValue(null, _savedAwDispatcher);
            UiThreadIdField.SetValue(null, _savedUiThreadId);
        }

        private sealed class QueuedDispatcher : global::AwAUI.Threading.IDispatcher
        {
            private readonly Queue<Action> _queue = new();
            private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;

            public int PendingCount => _queue.Count;

            public bool CheckAccess() => Environment.CurrentManagedThreadId == _ownerThreadId;

            public void Post(Action action) => _queue.Enqueue(action);

            public int Drain()
            {
                var count = 0;
                while (_queue.Count > 0)
                {
                    var action = _queue.Dequeue();
                    action();
                    count++;
                }
                return count;
            }
        }
    }

    private static Node BuildNode(Component component)
        => (Node)(ComponentBuildMethod.Invoke(component, null)
            ?? throw new InvalidOperationException($"{component.GetType().Name}.Build() returned null."));

    private static void MountComponent(Component component)
    {
        SetMountedFlag(component, true);
        ComponentOnMountMethod.Invoke(component, null);
    }

    private static void UnmountComponent(Component component)
    {
        ComponentOnUnmountMethod.Invoke(component, null);
        SetMountedFlag(component, false);
    }

    private static void SetMountedFlag(Component component, bool mounted)
    {
        var setter = ComponentIsMountedProp.GetSetMethod(nonPublic: true);
        if (setter != null)
        {
            setter.Invoke(component, [mounted]);
            return;
        }
        var field = typeof(Component).GetField("_isMounted", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(Component).GetField("_mounted", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(Component).GetField("<IsMounted>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        field?.SetValue(component, mounted);
    }

    private static List<ElementNode> FindElements(Node? root)
    {
        var results = new List<ElementNode>();
        Walk(root, results);
        return results;

        static void Walk(Node? node, List<ElementNode> target)
        {
            if (node == null) return;
            if (node is AwBackdropGlassSurface glass)
            {
                Walk(glass.Child, target);
                return;
            }
            if (node is Component component)
            {
                Walk(BuildNode(component), target);
                return;
            }
            if (node is ElementNode element)
            {
                target.Add(element);
                foreach (var child in element.Children)
                    Walk(child, target);
            }
        }
    }

    private static Div RequireMenuItem(Node root, string label)
        => FindMenuItem(root, label) ?? throw new InvalidOperationException($"Menu item '{label}' not found.");

    private static Div? FindMenuItem(Node root, string label)
        => FindElements(root).OfType<Div>().FirstOrDefault(e =>
            HasClass(e, "ctx-menu-row")
            && string.Equals(DirectMenuItemLabel(e), label, StringComparison.Ordinal));

    private static string DirectMenuItemLabel(Div row)
    {
        var labelSpan = row.Children.OfType<Span>().FirstOrDefault();
        return labelSpan == null ? string.Empty : ExtractSpanText(labelSpan);
    }

    private static bool HasClass(Div element, string className)
        => HasClassText(element.Class.Text, className);

    private static bool HasClassText(string? classText, string className)
        => !string.IsNullOrWhiteSpace(classText)
           && classText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .Contains(className, StringComparer.Ordinal);

    private static string ExtractSpanText(Span span)
    {
        var type = span.GetType();
        if (type.GetProperty("Text")?.GetValue(span) is string text && !string.IsNullOrEmpty(text)) return text;
        if (type.GetProperty("Content")?.GetValue(span) is string content && !string.IsNullOrEmpty(content)) return content;
        if (type.GetProperty("Value")?.GetValue(span) is string value && !string.IsNullOrEmpty(value)) return value;
        if (type.GetProperty("Children")?.GetValue(span) is IEnumerable children)
        {
            var parts = new List<string>();
            foreach (var child in children)
            {
                if (child == null) continue;
                var childType = child.GetType();
                var childText = childType.GetProperty("Text")?.GetValue(child) as string
                    ?? childType.GetProperty("Value")?.GetValue(child) as string
                    ?? childType.GetProperty("Content")?.GetValue(child) as string
                    ?? child.ToString();
                if (!string.IsNullOrEmpty(childText)) parts.Add(childText);
            }
            if (parts.Count > 0) return string.Concat(parts);
        }
        return span.ToString() ?? string.Empty;
    }

    private static void PressKey(ElementNode element, string key)
    {
        Assert.NotNull(element.OnKeyDown);
        var ke = new KeyEvent("keydown");
        typeof(KeyEvent).GetProperty(nameof(ke.Key))!.SetValue(ke, key);
        element.OnKeyDown!(ke);
    }

    [Fact]
    public void FocusHighlight_IsHiddenOnInitialMount_EnabledOnArrowKey_AndClearedOnPointerEnter()
    {
        var menu = new AwContextMenuView
        {
            Items =
            [
                new("编辑", null, () => { }, IsQuickAction: true),
                ContextMenuEntry.Separator(),
                new("打开", null, () => { }),
                new("打开方式", null, () => { }, SubMenuItems:
                [
                    new("编辑器 A", null, () => { })
                ])
            ]
        };

        var root = BuildNode(menu);
        MountComponent(menu);
        try
        {
            Assert.Equal("q:0", menu.FocusedKeyForTest);
            Assert.False(menu.KeyboardFocusVisibleForTest);
            var surface = Assert.Single(FindElements(root).OfType<Div>(), e => HasClass(e, "ctx-menu-surface"));
            Assert.False(HasClass(surface, "keyboard-focus"));

            var quick = Assert.Single(FindElements(root).OfType<Div>(), e => HasClass(e, "ctx-quick-surface"));
            PressKey(quick, "ArrowDown");
            Assert.True(menu.KeyboardFocusVisibleForTest);
            Assert.Equal("r:0", menu.FocusedKeyForTest);

            var kbRoot = BuildNode(menu);
            var kbSurface = Assert.Single(FindElements(kbRoot).OfType<Div>(), e => HasClass(e, "ctx-menu-surface"));
            Assert.True(HasClass(kbSurface, "keyboard-focus"));

            var open = RequireMenuItem(kbRoot, "打开");
            Assert.NotNull(open.OnPointerEnter);
            open.OnPointerEnter!(new PointerEvent("pointerenter"));
            Assert.False(menu.KeyboardFocusVisibleForTest);

            var hoverRoot = BuildNode(menu);
            var hoverSurface = Assert.Single(FindElements(hoverRoot).OfType<Div>(), e => HasClass(e, "ctx-menu-surface"));
            Assert.False(HasClass(hoverSurface, "keyboard-focus"));

            // Reusing a native submenu popup with new items resets keyboard focus visual state.
            PressKey(RequireMenuItem(hoverRoot, "打开"), "ArrowDown");
            Assert.True(menu.KeyboardFocusVisibleForTest);
            menu.ReplaceItems([new("新项目", null, () => { })], resetSubmenu: true);
            Assert.False(menu.KeyboardFocusVisibleForTest);
        }
        finally
        {
            UnmountComponent(menu);
        }
    }

    private static KeyEvent MakeKeyEvent(string key)
    {
        var evt = new KeyEvent("keydown");
        typeof(KeyEvent).GetProperty(nameof(evt.Key))!.SetValue(evt, key);
        return evt;
    }
}
