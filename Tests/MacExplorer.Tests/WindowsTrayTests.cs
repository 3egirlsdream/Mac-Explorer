using System;
using System.Collections.Generic;
using MacExplorer.AwAUI.Platform.Windows;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class WindowsTrayTests
{
    [Fact]
    public void Constructor_ThrowsOnNullCallbacks()
    {
        Assert.Throws<ArgumentNullException>(() => new AwWindowsTrayController(null!, () => { }, () => { }));
        Assert.Throws<ArgumentNullException>(() => new AwWindowsTrayController(() => { }, null!, () => { }));
        Assert.Throws<ArgumentNullException>(() => new AwWindowsTrayController(() => { }, () => { }, null!));
    }

    [Fact]
    public void Constructor_IsLazyAndDoesNotCreateIconOrSubscribeLanguage()
    {
        var backend = new FakeTrayBackend();
        var lang = new FakeLanguageHub();

        using var controller = CreateController(backend, lang, () => { }, () => { }, () => { });

        Assert.False(controller.IsVisible);
        Assert.Equal(0, backend.ShowCount);
        Assert.Equal(0, backend.HideCount);
        Assert.Equal(0, lang.ActiveSubscribers);
    }

    [Fact]
    public void SetVisible_True_ShowsIconOnceWithLocalizedLabelsAndIsIdempotent()
    {
        var backend = new FakeTrayBackend();
        var lang = new FakeLanguageHub();

        using var controller = CreateController(backend, lang, () => { }, () => { }, () => { });
        controller.SetVisible(true);
        controller.SetVisible(true);

        Assert.True(controller.IsVisible);
        Assert.Equal(1, backend.ShowCount);
        Assert.Equal(1, lang.ActiveSubscribers);
        Assert.Equal("MExplorer", backend.LastLabels.Tooltip);
        Assert.Equal("Open MExplorer", backend.LastLabels.OpenText);
        Assert.Equal("New Window", backend.LastLabels.NewWindowText);
        Assert.Equal("Quit", backend.LastLabels.QuitText);
    }

    [Fact]
    public void SetVisible_False_HidesIconUnsubscribesAndSupportsReEnableWithUpdatedLabels()
    {
        var backend = new FakeTrayBackend();
        var lang = new FakeLanguageHub();

        using var controller = CreateController(backend, lang, () => { }, () => { }, () => { });
        controller.SetVisible(true);
        Assert.True(controller.IsVisible);

        controller.SetVisible(false);
        controller.SetVisible(false);

        Assert.False(controller.IsVisible);
        Assert.Equal(1, backend.HideCount);
        Assert.Equal(0, lang.ActiveSubscribers);

        // Language changes while hidden must not touch backend.
        lang.SetChinese();
        Assert.Equal(0, backend.UpdateCount);

        // Re-enabling picks up the latest language and re-subscribes.
        controller.SetVisible(true);
        Assert.True(controller.IsVisible);
        Assert.Equal(2, backend.ShowCount);
        Assert.Equal(1, lang.ActiveSubscribers);
        Assert.Equal("打开 MExplorer", backend.LastLabels.OpenText);
        Assert.Equal("新建窗口", backend.LastLabels.NewWindowText);
        Assert.Equal("退出", backend.LastLabels.QuitText);
    }

    [Fact]
    public void LanguageChanged_UpdatesVisibleTrayLabelsAndTooltip()
    {
        var backend = new FakeTrayBackend();
        var lang = new FakeLanguageHub();

        using var controller = CreateController(backend, lang, () => { }, () => { }, () => { });
        controller.SetVisible(true);

        lang.SetChinese();

        Assert.Equal(1, backend.UpdateCount);
        Assert.Equal("打开 MExplorer", backend.LastLabels.OpenText);
        Assert.Equal("新建窗口", backend.LastLabels.NewWindowText);
        Assert.Equal("退出", backend.LastLabels.QuitText);
        Assert.Equal("打开 MExplorer", controller.CurrentLabels.OpenText);
    }

    [Fact]
    public void TrayActions_RouteToExpectedCallbacksAndIgnoreEventsWhenHidden()
    {
        var backend = new FakeTrayBackend();
        var lang = new FakeLanguageHub();
        var openCount = 0;
        var newWindowCount = 0;
        var quitCount = 0;

        using var controller = CreateController(
            backend,
            lang,
            () => openCount++,
            () => newWindowCount++,
            () => quitCount++);

        controller.SetVisible(true);
        backend.SimulateAction(AwWindowsTrayAction.OpenMainWindow);
        backend.SimulateAction(AwWindowsTrayAction.OpenNewWindow);
        backend.SimulateAction(AwWindowsTrayAction.Quit);

        Assert.Equal(1, openCount);
        Assert.Equal(1, newWindowCount);
        Assert.Equal(1, quitCount);

        controller.SetVisible(false);
        backend.SimulateAction(AwWindowsTrayAction.OpenMainWindow);
        backend.SimulateAction(AwWindowsTrayAction.OpenNewWindow);
        backend.SimulateAction(AwWindowsTrayAction.Quit);

        Assert.Equal(1, openCount);
        Assert.Equal(1, newWindowCount);
        Assert.Equal(1, quitCount);
    }

    [Fact]
    public void QuitAction_DisposingControllerSynchronously_CleansUpSafely()
    {
        var backend = new FakeTrayBackend();
        var lang = new FakeLanguageHub();
        AwWindowsTrayController? controller = null;
        var quitInvoked = 0;

        controller = CreateController(
            backend,
            lang,
            () => { },
            () => { },
            () =>
            {
                quitInvoked++;
                controller!.Dispose();
            });

        controller.SetVisible(true);
        backend.SimulateAction(AwWindowsTrayAction.Quit);

        Assert.Equal(1, quitInvoked);
        Assert.False(controller.IsVisible);
        Assert.Equal(1, backend.HideCount);
        Assert.Equal(1, backend.DisposeCount);
        Assert.Equal(0, lang.ActiveSubscribers);
    }

    [Fact]
    public void Dispose_CleansUpIsIdempotentAndPreventsSubsequentShow()
    {
        var backend = new FakeTrayBackend();
        var lang = new FakeLanguageHub();

        var controller = CreateController(backend, lang, () => { }, () => { }, () => { });
        controller.SetVisible(true);
        controller.Dispose();
        controller.Dispose();
        controller.SetVisible(true);

        Assert.False(controller.IsVisible);
        Assert.Equal(1, backend.ShowCount);
        Assert.Equal(1, backend.HideCount);
        Assert.Equal(1, backend.DisposeCount);
        Assert.Equal(0, lang.ActiveSubscribers);
    }

    [Fact]
    public void SetVisible_True_WhenBackendFails_RollsBackSubscriptionAndRemainsHidden()
    {
        var backend = new FakeTrayBackend { ShowResult = false };
        var lang = new FakeLanguageHub();

        using var controller = CreateController(backend, lang, () => { }, () => { }, () => { });
        controller.SetVisible(true);

        Assert.False(controller.IsVisible);
        Assert.Equal(1, backend.ShowCount);
        Assert.Equal(0, lang.ActiveSubscribers);
    }

    [Fact]
    public void MessageMap_ClassifiesWin32TrayMessagesAndMenuCommandsCorrectly()
    {
        Assert.Equal(AwWindowsTrayAction.OpenMainWindow,
            AwWindowsTrayMessageMap.ClassifyTrayCallbackMessage(new IntPtr(AwWindowsTrayMessageMap.WmLButtonDblClk)));
        Assert.Equal(AwWindowsTrayAction.OpenMainWindow,
            AwWindowsTrayMessageMap.ClassifyTrayCallbackMessage(new IntPtr(AwWindowsTrayMessageMap.NinKeySelect)));
        Assert.Equal(AwWindowsTrayAction.None,
            AwWindowsTrayMessageMap.ClassifyTrayCallbackMessage(new IntPtr(AwWindowsTrayMessageMap.WmLButtonUp)));
        Assert.Equal(AwWindowsTrayAction.ShowContextMenu,
            AwWindowsTrayMessageMap.ClassifyTrayCallbackMessage(new IntPtr(AwWindowsTrayMessageMap.WmRButtonUp)));
        Assert.Equal(AwWindowsTrayAction.ShowContextMenu,
            AwWindowsTrayMessageMap.ClassifyTrayCallbackMessage(new IntPtr(AwWindowsTrayMessageMap.WmContextMenu)));

        // High-word icon ID packed with low-word mouse event still routes properly.
        var packedDoubleClick = new IntPtr((1 << 16) | (int)AwWindowsTrayMessageMap.WmLButtonDblClk);
        Assert.Equal(AwWindowsTrayAction.OpenMainWindow,
            AwWindowsTrayMessageMap.ClassifyTrayCallbackMessage(packedDoubleClick));

        Assert.Equal(AwWindowsTrayAction.OpenMainWindow, AwWindowsTrayMessageMap.ClassifyMenuCommand(AwWindowsTrayMessageMap.CmdOpen));
        Assert.Equal(AwWindowsTrayAction.OpenNewWindow, AwWindowsTrayMessageMap.ClassifyMenuCommand(AwWindowsTrayMessageMap.CmdNewWindow));
        Assert.Equal(AwWindowsTrayAction.Quit, AwWindowsTrayMessageMap.ClassifyMenuCommand(AwWindowsTrayMessageMap.CmdQuit));
        Assert.Equal(AwWindowsTrayAction.None, AwWindowsTrayMessageMap.ClassifyMenuCommand(0));
        Assert.Equal(AwWindowsTrayAction.None, AwWindowsTrayMessageMap.ClassifyMenuCommand(9999));
    }

    [Fact]
    public void MessageMap_FormatTooltip_TruncatesToWin32LimitAndHandlesBlankInput()
    {
        Assert.Equal("MExplorer", AwWindowsTrayMessageMap.FormatTooltip(null));
        Assert.Equal("MExplorer", AwWindowsTrayMessageMap.FormatTooltip("   "));

        var overlong = new string('A', 200);
        var formatted = AwWindowsTrayMessageMap.FormatTooltip(overlong);
        Assert.Equal(AwWindowsTrayMessageMap.MaxTooltipLength, formatted.Length);
    }

    [Fact]
    public void PublicConstructor_DisposeWithoutShowing_NeverTouchesSystemTray()
    {
        using var controller = new AwWindowsTrayController(() => { }, () => { }, () => { });
        Assert.False(controller.IsVisible);
    }

    private static AwWindowsTrayController CreateController(
        FakeTrayBackend backend,
        FakeLanguageHub lang,
        Action openMain,
        Action openNew,
        Action quit) => new(
            openMain,
            openNew,
            quit,
            backend,
            lang.Get,
            static () => "MExplorer",
            lang.Subscribe,
            lang.Unsubscribe);

    private sealed class FakeTrayBackend : IAwWindowsTrayBackend
    {
        private Action<AwWindowsTrayAction>? _onAction;

        public bool ShowResult { get; set; } = true;
        public int ShowCount { get; private set; }
        public int UpdateCount { get; private set; }
        public int HideCount { get; private set; }
        public int DisposeCount { get; private set; }
        public AwWindowsTrayLabels LastLabels { get; private set; }

        public bool Show(AwWindowsTrayLabels labels, Action<AwWindowsTrayAction> onAction)
        {
            ShowCount++;
            LastLabels = labels;
            if (!ShowResult)
                return false;
            _onAction = onAction;
            return true;
        }

        public void UpdateLabels(AwWindowsTrayLabels labels)
        {
            UpdateCount++;
            LastLabels = labels;
        }

        public void Hide()
        {
            HideCount++;
            _onAction = null;
        }

        public void Dispose()
        {
            DisposeCount++;
            _onAction = null;
        }

        public void SimulateAction(AwWindowsTrayAction action) => _onAction?.Invoke(action);
    }

    private sealed class FakeLanguageHub
    {
        private readonly List<Action> _subscribers = [];
        private Dictionary<string, string> _strings = new()
        {
            ["tray.open"] = "Open MExplorer",
            ["tray.new_window"] = "New Window",
            ["tray.quit"] = "Quit"
        };

        public int ActiveSubscribers => _subscribers.Count;

        public string Get(string key) => _strings.TryGetValue(key, out var value) ? value : key;

        public void Subscribe(Action handler) => _subscribers.Add(handler);

        public void Unsubscribe(Action handler) => _subscribers.Remove(handler);

        public void SetChinese()
        {
            _strings = new()
            {
                ["tray.open"] = "打开 MExplorer",
                ["tray.new_window"] = "新建窗口",
                ["tray.quit"] = "退出"
            };
            foreach (var handler in _subscribers.ToArray())
                handler();
        }
    }
}
