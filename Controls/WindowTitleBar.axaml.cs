using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;

namespace MacExplorer.Controls;

public partial class WindowTitleBar : UserControl
{
    private AppWindow? _ownerWindow;

    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<WindowTitleBar, string?>(nameof(Title));

    public static readonly StyledProperty<bool> ShowDividerProperty =
        AvaloniaProperty.Register<WindowTitleBar, bool>(nameof(ShowDivider), true);

    public bool ShowDivider
    {
        get => GetValue(ShowDividerProperty);
        set => SetValue(ShowDividerProperty, value);
    }

    public static readonly StyledProperty<Control?> TitleBarContentProperty =
        AvaloniaProperty.Register<WindowTitleBar, Control?>(nameof(TitleBarContent));

    public static readonly StyledProperty<Control?> TitleBarBackgroundContentProperty =
        AvaloniaProperty.Register<WindowTitleBar, Control?>(nameof(TitleBarBackgroundContent));

    public Control? TitleBarBackgroundContent
    {
        get => GetValue(TitleBarBackgroundContentProperty);
        set => SetValue(TitleBarBackgroundContentProperty, value);
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public Control? TitleBarContent
    {
        get => GetValue(TitleBarContentProperty);
        set => SetValue(TitleBarContentProperty, value);
    }

    public WindowTitleBar()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) =>
        {
            if (_ownerWindow is { IsModalInteractionBlocked: false } window)
                window.Close();
        };
        MinimizeButton.Click += (_, _) =>
        {
            if (_ownerWindow is { CanMinimize: true, IsModalInteractionBlocked: false } window)
                window.WindowState = WindowState.Minimized;
        };
        FullScreenButton.Click += (_, _) => _ownerWindow?.ToggleFullScreen();
        WinCloseButton.Click += (_, _) =>
        {
            if (_ownerWindow is { IsModalInteractionBlocked: false } window)
                window.Close();
        };
        WinMinimizeButton.Click += (_, _) =>
        {
            if (_ownerWindow is { CanMinimize: true, IsModalInteractionBlocked: false } window)
                window.WindowState = WindowState.Minimized;
        };
        WinMaximizeButton.Click += (_, _) =>
        {
            if (_ownerWindow is { CanMaximize: true, IsModalInteractionBlocked: false } window)
                window.ToggleMaximize("caption-button");
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _ownerWindow = TopLevel.GetTopLevel(this) as AppWindow;
        if (_ownerWindow != null)
        {
            _ownerWindow.PropertyChanged += OnOwnerPropertyChanged;
            _ownerWindow.Activated += OnOwnerActivationChanged;
            _ownerWindow.Deactivated += OnOwnerActivationChanged;
        }
        UpdateWindowControlState();
        UpdateTitleBarContentState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_ownerWindow != null)
        {
            _ownerWindow.PropertyChanged -= OnOwnerPropertyChanged;
            _ownerWindow.Activated -= OnOwnerActivationChanged;
            _ownerWindow.Deactivated -= OnOwnerActivationChanged;
            _ownerWindow = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TitleBarContentProperty || change.Property == TitleProperty || change.Property == ShowDividerProperty)
            UpdateTitleBarContentState();
    }

    private void OnOwnerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == AppWindow.ExtendContentToTopProperty
            || e.Property == Window.CanMinimizeProperty
            || e.Property == Window.CanMaximizeProperty
            || e.Property == Window.WindowStateProperty
            || e.Property == AppWindow.IsModalInteractionBlockedProperty)
        {
            UpdateWindowControlState();
            UpdateTitleBarContentState();
        }
    }

    private void OnOwnerActivationChanged(object? sender, EventArgs e) => UpdateWindowControlState();

    private void UpdateTitleBarContentState()
    {
        var captionOnly = Classes.Contains("caption-only");
        PseudoClasses.Set(":overlay", captionOnly || _ownerWindow?.ExtendContentToTop == true);
        var hasContent = !captionOnly && TitleBarContent is not null;
        TitleBarContentRow.IsVisible = hasContent;
        TitleText.IsVisible = !captionOnly && !hasContent && _ownerWindow?.ExtendContentToTop != true;
        TitleBarDivider.IsVisible = !captionOnly && ShowDivider && (hasContent || TitleText.IsVisible && !string.IsNullOrWhiteSpace(Title));
        UpdateTitleBarInsets();
    }

    internal static Thickness ComputeContentRowMargin(bool isWindows, bool showMinMax, bool isCentered)
    {
        if (isWindows)
        {
            var rightReserve = showMinMax ? 148.0 : 52.0;
            return isCentered
                ? new Thickness(rightReserve, 0, rightReserve, 0)
                : new Thickness(8, 0, rightReserve, 0);
        }

        return isCentered
            ? new Thickness(104, 0, 104, 0)
            : new Thickness(104, 0, 8, 0);
    }

    private void UpdateTitleBarInsets()
    {
        var showMinMax = _ownerWindow is { } window && (window.CanMinimize || window.CanMaximize);
        var isCentered = TitleBarContent is { } content && content.Classes.Contains("centered");
        var isWindows = OperatingSystem.IsWindows();
        var titleReserve = isWindows ? (showMinMax ? 148.0 : 52.0) : 104.0;
        TitleText.Margin = new Thickness(titleReserve, 0, titleReserve, 0);
        TitleBarContentRow.Margin = ComputeContentRowMargin(isWindows, showMinMax, isCentered);
    }

    private void UpdateWindowControlState()
    {
        if (_ownerWindow is not { } window)
            return;

        var blocked = window.IsModalInteractionBlocked;
        CloseButton.IsEnabled = !blocked;
        MinimizeButton.IsEnabled = window.CanMinimize && !blocked;
        FullScreenButton.IsEnabled = window.CanMaximize && !blocked;

        WinCloseButton.IsEnabled = !blocked;
        WinMinimizeButton.IsEnabled = window.CanMinimize && !blocked;
        WinMaximizeButton.IsEnabled = window.CanMaximize && !blocked;

        if (OperatingSystem.IsWindows())
        {
            var showMinMax = window.CanMinimize || window.CanMaximize;
            WinMinimizeButton.IsVisible = showMinMax;
            WinMaximizeButton.IsVisible = showMinMax;
        }

        UpdateTitleBarInsets();

        var isMaximized = window.WindowState == WindowState.Maximized;
        var maximizeLabel = isMaximized ? "还原窗口" : "最大化窗口";
        ToolTip.SetTip(WinMaximizeButton, maximizeLabel);
        AutomationProperties.SetName(WinMaximizeButton, maximizeLabel);

        var isFullScreen = window.WindowState == WindowState.FullScreen;
        var fullScreenLabel = isFullScreen ? "退出全屏" : "进入全屏";
        ToolTip.SetTip(FullScreenButton, fullScreenLabel);
        AutomationProperties.SetName(FullScreenButton, fullScreenLabel);
        PseudoClasses.Set(":maximized", isMaximized);
        PseudoClasses.Set(":fullscreen", isFullScreen);
        PseudoClasses.Set(":inactive", !window.IsActive);
        PseudoClasses.Set(":modal-blocked", blocked);
    }
}
