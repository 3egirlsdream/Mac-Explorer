using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using MacExplorer.Assets;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class MainWindow
{
    private VerticalTabBar? _verticalTabBarControl;
    private VerticalTabStripInteraction? _verticalTabInteraction;
    private bool _isVerticalTabsEnabled;
    private bool _isVerticalTabsPinned = true;
    private double _verticalTabsWidth = VerticalTabBarPreferences.DefaultExpandedWidth;

    internal bool IsVerticalTabsEnabled => _isVerticalTabsEnabled;
    internal bool IsVerticalTabsPinned => _isVerticalTabsPinned;

    internal VerticalTabBar EnsureVerticalTabBarForTesting() => EnsureVerticalTabBar();

    private VerticalTabBar EnsureVerticalTabBar()
    {
        if (_verticalTabBarControl != null)
            return _verticalTabBarControl;

        var bar = new VerticalTabBar
        {
            Name = "VerticalTabBarControl",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            IsVisible = false
        };

        _verticalTabInteraction = new VerticalTabStripInteraction(
            bar,
            CanInteractWithTabs,
            (item, anchor, after, ungroup) => _vm?.MoveStripItem(item, anchor, after, ungroup),
            ShowTabContextMenu,
            group => _vm?.ToggleGroup(group),
            ShowGroupContextMenu,
            tab => _ = CloseTabCoreAsync(tab));

        bar.CanCollapseHover = () =>
            !IsModalInteractionBlocked
            && !_verticalTabInteraction.IsPointerDown
            && !bar.IsResizing
            && _tabContextMenu?.IsOpen != true
            && !IsPaneLayoutPopupOpen;
        bar.CanAcceptFileDrag = CanInteractWithTabs;

        bar.AddTabRequested += () => _ = ExecuteWindowCapabilityAsync("ui.new-tab", "{}");
        bar.CloseTabRequested += tab => _ = CloseTabCoreAsync(tab);
        bar.GroupNewTabRequested += group => _ = AddTabInGroupAsync(group);
        bar.GroupRenameRequested += group => _ = RenameGroupAsync(group);
        bar.GroupPresetsRequested += ShowGroupPresetsForControl;
        bar.PaneLayoutRequested += TogglePaneLayoutPopupForControl;
        bar.CopilotRequested += ToggleCopilotCore;
        bar.UpdateRequested += OpenAvailableUpdate;
        bar.PinStateChanged += OnVerticalTabBarPinChanged;
        bar.ExpandedWidthPreviewChanged += OnVerticalTabBarWidthPreviewChanged;
        bar.ExpandedWidthCommitted += OnVerticalTabBarWidthCommitted;
        bar.BlankDragPressed += e => OnTitleBarBlankPointerPressed(bar, e);
        bar.BlankContextMenuRequested += ShowVerticalTabBarBlankContextMenu;

        bar.CopilotStatusButton.IsVisible = CopilotStatusButton.IsVisible;
        SyncUpdateBadgeToVerticalTabBar(bar, _availableUpdateVersion);

        _verticalTabBarControl = bar;
        AttachLazyHost(VerticalTabBarHost, bar);
        RegisterHostNames(("VerticalTabBarControl", bar));
        return bar;
    }

    private void InitializeVerticalTabBar()
    {
        SizeChanged += OnMainWindowSizeChangedForVerticalTabs;

        var settings = App.Services.GetRequiredService<ISettingsService>();
        settings.SettingChanged += OnVerticalTabSettingChanged;
        LoadVerticalTabSettings(settings);
        ApplyVerticalTabLayout(suppressHoverIfUnpinning: false);
    }

    private void DisposeVerticalTabBar()
    {
        App.Services.GetRequiredService<ISettingsService>().SettingChanged -= OnVerticalTabSettingChanged;
        SizeChanged -= OnMainWindowSizeChangedForVerticalTabs;
        _verticalTabInteraction?.Dispose();
        _verticalTabInteraction = null;
        VerticalTabBarHost.Content = null;
        _verticalTabBarControl = null;
    }

    private bool CanInteractWithTabs()
        => _vm != null && !IsModalInteractionBlocked && !_shutdownStarted && !IsGlobalSearchOpen;

    private void LoadVerticalTabSettings(ISettingsService settings)
    {
        _isVerticalTabsEnabled = VerticalTabBarPreferences.IsEnabled(settings);
        _isVerticalTabsPinned = VerticalTabBarPreferences.IsPinned(settings);
        _verticalTabsWidth = VerticalTabBarPreferences.GetWidth(settings);
    }

    private void OnVerticalTabSettingChanged(string key)
    {
        if (!VerticalTabBarPreferences.IsRelatedSetting(key)) return;
        if (Dispatcher.UIThread.CheckAccess()) SyncVerticalTabSettingsFromStore();
        else Dispatcher.UIThread.Post(SyncVerticalTabSettingsFromStore);
    }

    private void SyncVerticalTabSettingsFromStore()
    {
        if (_shutdownStarted) return;
        var settings = App.Services.GetRequiredService<ISettingsService>();
        var wasEnabled = _isVerticalTabsEnabled;
        var wasPinned = _isVerticalTabsPinned;
        LoadVerticalTabSettings(settings);
        if (wasEnabled == _isVerticalTabsEnabled && wasPinned == _isVerticalTabsPinned
            && (_verticalTabBarControl == null || Math.Abs(_verticalTabBarControl.ExpandedWidth - _verticalTabsWidth) < 0.5))
            return;
        ApplyVerticalTabLayout(suppressHoverIfUnpinning: wasPinned && !_isVerticalTabsPinned,
            animatePinTransition: wasEnabled && _isVerticalTabsEnabled && wasPinned != _isVerticalTabsPinned);
    }

    internal void SetVerticalTabsEnabled(bool enabled)
    {
        if (_isVerticalTabsEnabled == enabled) return;
        _isVerticalTabsEnabled = enabled;
        VerticalTabBarPreferences.SetEnabled(App.Services.GetRequiredService<ISettingsService>(), enabled);
        ApplyVerticalTabLayout(suppressHoverIfUnpinning: false);
    }

    internal void SetVerticalTabsPinned(bool pinned, bool animate = false)
    {
        if (_isVerticalTabsPinned == pinned) return;
        var unpinning = _isVerticalTabsPinned && !pinned;
        _isVerticalTabsPinned = pinned;
        VerticalTabBarPreferences.SetPinned(App.Services.GetRequiredService<ISettingsService>(), pinned);
        ApplyVerticalTabLayout(suppressHoverIfUnpinning: unpinning, animatePinTransition: animate);
    }

    private void OnVerticalTabBarPinChanged(bool pinned)
    {
        _isVerticalTabsPinned = pinned;
        UpdateVerticalTabSlotWidth();
        VerticalTabBarPreferences.SetPinned(App.Services.GetRequiredService<ISettingsService>(), pinned);
    }

    private void OnVerticalTabBarWidthPreviewChanged(double width)
    {
        _verticalTabsWidth = width;
        if (_isVerticalTabsEnabled && _isVerticalTabsPinned)
            VerticalTabSlot.Width = width;
    }

    private void OnVerticalTabBarWidthCommitted(double width)
    {
        _verticalTabsWidth = width;
        VerticalTabBarPreferences.SetWidth(App.Services.GetRequiredService<ISettingsService>(), width);
        UpdateVerticalTabSlotWidth();
    }

    private void OnMainWindowSizeChangedForVerticalTabs(object? sender, SizeChangedEventArgs e)
    {
        if (!_isVerticalTabsEnabled || _verticalTabBarControl == null) return;
        var clamped = VerticalTabBarPreferences.ClampWidth(_verticalTabsWidth, e.NewSize.Width);
        _verticalTabBarControl.ClampWidthForWindow(e.NewSize.Width);
        if (_isVerticalTabsPinned)
            VerticalTabSlot.Width = clamped;
    }

    private void ApplyVerticalTabLayout(bool suppressHoverIfUnpinning, bool animatePinTransition = false)
    {
        _tabInteraction.Cancel();
        _verticalTabInteraction?.Cancel();
        ClosePaneLayoutPopup();
        _tabContextMenu?.Close();

        var hideTitleBar = _isVerticalTabsEnabled && OperatingSystem.IsMacOS();
        ShowTitleBar = !hideTitleBar;
        ExtendClientAreaTitleBarHeightHint = hideTitleBar ? 0 : (OperatingSystem.IsWindows() ? 44 : 40);
        TabContentJoin.IsVisible = !_isVerticalTabsEnabled;
        VerticalTabSlot.IsVisible = _isVerticalTabsEnabled;
        UpdateVerticalTabSlotWidth();

        if (_isVerticalTabsEnabled)
        {
            var bar = EnsureVerticalTabBar();
            VerticalTabBarHost.IsVisible = true;
            bar.IsVisible = true;
            var windowWidth = Bounds.Width > 0 ? Bounds.Width : Width;
            var clampedWidth = VerticalTabBarPreferences.ClampWidth(_verticalTabsWidth, windowWidth);
            bar.ApplyConfiguration(_isVerticalTabsPinned, clampedWidth, suppressHoverIfUnpinning, animate: animatePinTransition);
            bar.RefreshGroupVisualClasses();
        }
        else if (_verticalTabBarControl is { } bar)
        {
            bar.IsVisible = false;
            VerticalTabBarHost.IsVisible = false;
        }

        if (_paneLayoutPopup is { } popup)
        {
            popup.PlacementTarget = _isVerticalTabsEnabled && _verticalTabBarControl != null
                ? _verticalTabBarControl.PaneLayoutButton
                : PaneLayoutButton;
            popup.Placement = _isVerticalTabsEnabled ? PlacementMode.RightEdgeAlignedBottom : PlacementMode.BottomEdgeAlignedRight;
        }
    }

    private void UpdateVerticalTabSlotWidth()
    {
        var windowWidth = Bounds.Width > 0 ? Bounds.Width : Width;
        var clampedWidth = VerticalTabBarPreferences.ClampWidth(_verticalTabsWidth, windowWidth);
        VerticalTabSlot.Width = _isVerticalTabsPinned ? clampedWidth : VerticalTabBarPreferences.CollapsedWidth;
    }

    private void ShowVerticalTabBarBlankContextMenu(Control target)
    {
        if (_vm == null) return;
        _tabContextMenu?.Close();
        var menu = new ContextMenu();

        var newTabItem = new MenuItem
        {
            Header = LocalizationText.Get("ui.066"),
            IsEnabled = !_closingTabs,
            Icon = CreateTabMenuIcon(Icons.TabAdd)
        };
        newTabItem.Click += async (_, e) =>
        {
            e.Handled = true;
            menu.Close();
            await ExecuteWindowCapabilityAsync("ui.new-tab", "{}");
        };
        menu.Items.Add(newTabItem);

        var pinItem = new MenuItem
        {
            Header = LocalizationText.Get(_isVerticalTabsPinned ? "tabs.vertical.collapse" : "tabs.vertical.pin"),
            Icon = CreateTabMenuIcon(_isVerticalTabsPinned ? Icons.PanelLeftContract : Icons.Pin)
        };
        pinItem.Click += (_, e) =>
        {
            e.Handled = true;
            menu.Close();
            SetVerticalTabsPinned(!_isVerticalTabsPinned, animate: true);
        };
        menu.Items.Add(pinItem);

        menu.Items.Add(new Separator());

        var disableItem = new MenuItem
        {
            Header = LocalizationText.Get("tabs.vertical.disable"),
            Icon = CreateTabMenuIcon(Icons.PanelLeft)
        };
        disableItem.Click += (_, e) =>
        {
            e.Handled = true;
            menu.Close();
            SetVerticalTabsEnabled(false);
        };
        menu.Items.Add(disableItem);

        OpenTabMenu(menu, target);
    }
}
