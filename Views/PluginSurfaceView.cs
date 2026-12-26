using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Path = System.IO.Path;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Controls.PluginUi;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.ViewModels;
using MacExplorer.Views.Dialogs;

namespace MacExplorer.Views;

/// <summary>
/// Reusable A2UI v1 &amp; v2 Surface host view. Embeds cleanly in <see cref="PluginSurfaceDialog"/>,
/// legacy dialog wrappers (Form/Panel/Result), or full tab pages inside <see cref="ExplorerWorkspaceView"/>.
/// Handles reactive DataModel patching, node-level `patchNodes`, shortcuts, nested modals, and lifecycle cleanup.
/// </summary>
public sealed class PluginSurfaceView : UserControl, IDisposable, IWorkspaceTabChangeAware
{
    private const int MaxOutboundDataModelBytes = 1024 * 1024;
    private const int WarningOutboundDataModelBytes = 256 * 1024;
    private readonly string _pluginId;
    private PluginSession? _session;
    private bool _ownsSession;
    private PluginInvocation? _invocation;
    private readonly List<string> _transientAuthorizedRoots = [];
    private readonly CancellationTokenSource _lifetime;
    private readonly bool _showEmbeddedHeader;
    private readonly PluginDataModel _dataModel;
    private HashSet<string>? _sendDataKeys;
    private PluginSurfaceShortcut[] _shortcuts = [];
    private readonly Func<string, string?, string, Dictionary<string, JsonElement>?, Task>? _localEventHandler;
    private readonly Func<string?, string?>? _localImageResolver;
    private readonly bool _allowNetworkImagesOverride;

    private readonly TextBlock _titleText = new() { FontSize = 14, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _subtitleText = new() { Classes = { "settings-description" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _headerActions = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly List<(AppButton Button, bool BaseEnabled)> _headerActionButtons = [];
    private readonly ContentControl _bodyHost = new();
    private readonly AnimatedProgressRing _loadingRing = new()
    {
        Width = 12,
        Height = 12,
        StrokeThickness = 1.6,
        IsIndeterminate = true,
        IsAnimating = false,
        Opacity = 0,
        IsHitTestVisible = false,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center
    };
    private Ellipse? _footerStatusDot;
    private bool _footerDotWantVisible;
    private readonly DispatcherTimer _loadingShowDelayTimer;
    private readonly TextBlock _statusText = new() { Classes = { "settings-description" }, FontSize = 11.5, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Border _hydrationErrorBanner = new() { IsVisible = false, Padding = new Thickness(12, 6), BorderThickness = new Thickness(0, 0, 0, 1) };
    private readonly TextBlock _hydrationErrorText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Border _footerBar;
    private readonly List<IDisposable> _footerSubscriptions = [];
    private IDisposable? _footerDotBrushSub;
    private readonly bool _hasWorkspaceFooter;

    private PluginSurfaceRenderer? _renderer;
    private PluginContributionCoordinator? _coordinator;
    private DispatcherTimer? _refreshTimer;
    private string _surfaceId;
    private string? _renderedRootJson;
    private bool _isHydrating;
    private bool _busy;
    private bool _disposed;
    private bool _pendingBroadcastRefresh;
    private bool _mountActionFired;
    private bool _workspaceVisible = true;

    public string PluginId => _pluginId;
    public string SurfaceId => _surfaceId;
    public string CurrentTitle { get; private set; }
    public string? CurrentIcon { get; private set; }
    public StackPanel HeaderActionsHost => _headerActions;
    internal bool HasPendingBroadcastRefresh => _pendingBroadcastRefresh;
    internal bool IsHydrating => _isHydrating;
    internal bool HasLiveSession => _session != null;
    internal int RootRebuildCount { get; private set; }
    public event Action<string, string?>? HeaderChanged;
    public event Action<PluginResult?>? Completed;
    public event Action<string>? OpenDirectoryRequested;
    public event Action<string, string, Dictionary<string, JsonElement>?>? NavigateSurfaceRequested;
    public event Action<string?>? DirectoryChangedRequested;

    public PluginSurfaceView(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceSchema initial,
        bool ownsSession,
        bool showEmbeddedHeader,
        CancellationToken token,
        string[]? transientAuthorizedRoots = null)
        : this(
            session.Manifest.Id,
            session.Manifest.Name,
            session.Manifest.Icon,
            session,
            invocation,
            SurfaceV1ToV2Adapter.ConvertSchema(initial),
            ownsSession,
            showEmbeddedHeader,
            hydrating: false,
            token,
            transientAuthorizedRoots,
            localEventHandler: null,
            localImageResolver: null,
            allowNetworkImagesOverride: false)
    {
    }

    public PluginSurfaceView(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceV2Schema initial,
        bool ownsSession,
        bool showEmbeddedHeader,
        CancellationToken token,
        string[]? transientAuthorizedRoots = null)
        : this(
            session.Manifest.Id,
            session.Manifest.Name,
            session.Manifest.Icon,
            session,
            invocation,
            initial,
            ownsSession,
            showEmbeddedHeader,
            hydrating: false,
            token,
            transientAuthorizedRoots,
            localEventHandler: null,
            localImageResolver: null,
            allowNetworkImagesOverride: false)
    {
    }

    internal static PluginSurfaceView CreateLocal(
        PluginSurfaceV2Schema schema,
        Func<string, string?, string, Dictionary<string, JsonElement>?, Task>? onEvent = null,
        Func<string?, string?>? resolveImagePath = null,
        CancellationToken token = default,
        bool allowNetworkImages = false)
        => new(
            "host.local",
            schema.Title,
            schema.Icon,
            session: null,
            invocation: null,
            initial: schema,
            ownsSession: false,
            showEmbeddedHeader: false,
            hydrating: false,
            token: token,
            transientAuthorizedRoots: null,
            localEventHandler: onEvent,
            localImageResolver: resolveImagePath,
            allowNetworkImagesOverride: allowNetworkImages);

    internal static PluginSurfaceView CreateHydrating(
        string pluginId,
        string fallbackTitle,
        string? fallbackIcon,
        PluginSurfaceSchema snapshot,
        bool showEmbeddedHeader,
        CancellationToken token)
        => CreateHydrating(pluginId, fallbackTitle, fallbackIcon, SurfaceV1ToV2Adapter.ConvertSchema(snapshot), showEmbeddedHeader, token);

    internal static PluginSurfaceView CreateHydrating(
        string pluginId,
        string fallbackTitle,
        string? fallbackIcon,
        PluginSurfaceV2Schema snapshot,
        bool showEmbeddedHeader,
        CancellationToken token)
        => new(
            pluginId,
            fallbackTitle,
            fallbackIcon,
            session: null,
            invocation: null,
            initial: snapshot,
            ownsSession: false,
            showEmbeddedHeader: showEmbeddedHeader,
            hydrating: true,
            token: token,
            transientAuthorizedRoots: null,
            localEventHandler: null,
            localImageResolver: null,
            allowNetworkImagesOverride: false);

    private PluginSurfaceView(
        string pluginId,
        string fallbackTitle,
        string? fallbackIcon,
        PluginSession? session,
        PluginInvocation? invocation,
        PluginSurfaceV2Schema initial,
        bool ownsSession,
        bool showEmbeddedHeader,
        bool hydrating,
        CancellationToken token,
        string[]? transientAuthorizedRoots,
        Func<string, string?, string, Dictionary<string, JsonElement>?, Task>? localEventHandler,
        Func<string?, string?>? localImageResolver,
        bool allowNetworkImagesOverride)
    {
        _pluginId = pluginId;
        _session = session;
        _ownsSession = ownsSession;
        _invocation = invocation;
        if (transientAuthorizedRoots != null) _transientAuthorizedRoots.AddRange(transientAuthorizedRoots);
        _localEventHandler = localEventHandler;
        _localImageResolver = localImageResolver;
        _allowNetworkImagesOverride = allowNetworkImagesOverride;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _showEmbeddedHeader = showEmbeddedHeader;
        _isHydrating = hydrating;
        _busy = hydrating;
        _surfaceId = string.IsNullOrWhiteSpace(initial.SurfaceId) ? "main" : initial.SurfaceId;
        CurrentTitle = string.IsNullOrWhiteSpace(initial.Title) ? fallbackTitle : initial.Title;
        CurrentIcon = initial.Icon ?? fallbackIcon;
        _dataModel = new PluginDataModel(initial.DataModel);
        _sendDataKeys = initial.SendDataKeys is { } keys
            ? new HashSet<string>(keys.Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.Ordinal)
            : null;
        _shortcuts = initial.Shortcuts ?? [];

        Styles.Add(new DialogSettingsStyles());
        if (showEmbeddedHeader)
            this.Bind(BackgroundProperty, this.GetResourceObservable("WorkspaceContentBrush"));

        _hydrationErrorText.Bind(TextBlock.ForegroundProperty, _hydrationErrorText.GetResourceObservable("DangerBrush"));
        _hydrationErrorBanner.Bind(Border.BorderBrushProperty, _hydrationErrorBanner.GetResourceObservable("WorkspaceDividerBrush"));
        _hydrationErrorBanner.Bind(Border.BackgroundProperty, _hydrationErrorBanner.GetResourceObservable("SurfaceMutedBrush"));
        _hydrationErrorBanner.Child = _hydrationErrorText;

        _hasWorkspaceFooter = !string.IsNullOrWhiteSpace(initial.FooterLeftKey) || !string.IsNullOrWhiteSpace(initial.FooterRightKey);
        _loadingShowDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _loadingShowDelayTimer.Tick += (_, _) =>
        {
            _loadingShowDelayTimer.Stop();
            if (!_disposed && _busy)
                SetLoadingRingVisible(true);
        };

        if (_hasWorkspaceFooter)
        {
            _footerBar = BuildWorkspaceFooter(initial.FooterLeftKey, initial.FooterRightKey, initial.FooterToneKey);
        }
        else
        {
            _footerBar = new Border
            {
                Padding = new Thickness(12, 4),
                Child = _statusText
            };
        }

        if (hydrating)
            SetLoadingRingVisible(true);

        bool renderEmbeddedHeader = showEmbeddedHeader && !initial.HideHeader;
        var root = new Grid
        {
            RowDefinitions = renderEmbeddedHeader ? new RowDefinitions("Auto,Auto,*,Auto") : new RowDefinitions("Auto,*,Auto")
        };
        if (renderEmbeddedHeader)
        {
            var headerBar = BuildEmbeddedHeader();
            Grid.SetRow(headerBar, 0);
            Grid.SetRow(_hydrationErrorBanner, 1);
            Grid.SetRow(_bodyHost, 2);
            Grid.SetRow(_footerBar, 3);
            root.Children.Add(headerBar);
            root.Children.Add(_hydrationErrorBanner);
            root.Children.Add(_bodyHost);
            root.Children.Add(_footerBar);
        }
        else
        {
            Grid.SetRow(_hydrationErrorBanner, 0);
            Grid.SetRow(_bodyHost, 1);
            Grid.SetRow(_footerBar, 2);
            root.Children.Add(_hydrationErrorBanner);
            root.Children.Add(_bodyHost);
            root.Children.Add(_footerBar);
            if (!_hasWorkspaceFooter)
            {
                // Non-intrusive top-right floating spinner overlay for headerless dialogs without a workspace footer.
                _loadingRing.HorizontalAlignment = HorizontalAlignment.Right;
                _loadingRing.VerticalAlignment = VerticalAlignment.Top;
                _loadingRing.Margin = new Thickness(0, 10, 12, 0);
                Grid.SetRow(_loadingRing, 1);
                root.Children.Add(_loadingRing);
            }
        }

        Content = root;

        ApplyHeader(initial.Title, initial.Subtitle, initial.HeaderActions, initial.StatusText);
        RebuildBody(initial.Root);

        _coordinator = App.Services?.GetService(typeof(PluginContributionCoordinator)) as PluginContributionCoordinator;
        if (_coordinator != null)
            _coordinator.SurfaceRefreshRequested += OnCoordinatorSurfaceRefreshRequested;

        AttachedToVisualTree += (_, _) => UpdateRefreshTimer();
        DetachedFromVisualTree += (_, _) => UpdateRefreshTimer();
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdateRefreshTimer(); };

        if (!hydrating && initial.RefreshIntervalSeconds > 0)
            ConfigureRefreshTimer(initial.RefreshIntervalSeconds);

        KeyDown += OnSurfaceKeyDown;
    }

    internal PluginDataModel DataModel => _dataModel;
    internal PluginSurfaceRenderer? Renderer => _renderer;
    internal Dictionary<string, JsonElement> GetDataModelSnapshot() => _dataModel.Snapshot();

    internal Task ApplyLocalUpdateAsync(PluginSurfaceV2Update update) => ApplyUpdateAsync(update);

    private void OnSurfaceKeyDown(object? sender, KeyEventArgs e)
    {
        if (_disposed || _shortcuts.Length == 0) return;
        foreach (var sc in _shortcuts)
        {
            if (string.IsNullOrWhiteSpace(sc.Key)) continue;
            if (!Enum.TryParse<Key>(sc.Key, ignoreCase: true, out var targetKey) || e.Key != targetKey) continue;
            bool needMeta = sc.Modifiers?.Any(m => m.Equals("Meta", StringComparison.OrdinalIgnoreCase) || m.Equals("Cmd", StringComparison.OrdinalIgnoreCase)) == true;
            bool needCtrl = sc.Modifiers?.Any(m => m.Equals("Control", StringComparison.OrdinalIgnoreCase) || m.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)) == true;
            bool needAlt = sc.Modifiers?.Any(m => m.Equals("Alt", StringComparison.OrdinalIgnoreCase) || m.Equals("Option", StringComparison.OrdinalIgnoreCase)) == true;
            bool needShift = sc.Modifiers?.Any(m => m.Equals("Shift", StringComparison.OrdinalIgnoreCase)) == true;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Meta) != needMeta ||
                e.KeyModifiers.HasFlag(KeyModifiers.Control) != needCtrl ||
                e.KeyModifiers.HasFlag(KeyModifiers.Alt) != needAlt ||
                e.KeyModifiers.HasFlag(KeyModifiers.Shift) != needShift)
                continue;

            if (sc.LocalActions is { Length: > 0 })
                _dataModel.ExecuteLocalActions(sc.LocalActions);
            if (!string.IsNullOrWhiteSpace(sc.ActionId))
                _ = DispatchEventAsync(sc.ActionId, null, "shortcut", null);
            e.Handled = true;
            return;
        }
    }

    private void ConfigureRefreshTimer(int refreshIntervalSeconds)
    {
        _refreshTimer?.Stop();
        _refreshTimer = null;
        if (refreshIntervalSeconds <= 0) return;
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Clamp(refreshIntervalSeconds, 3, 300)) };
        _refreshTimer.Tick += (_, _) =>
        {
            if (!_disposed && !_busy && _session != null && _workspaceVisible && IsEffectivelyVisible)
                _ = DispatchEventAsync("refresh", null, "timer", null, silent: true);
        };
    }

    internal void AttachLiveSession(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceSchema liveSchema,
        bool ownsSession = true)
        => AttachLiveSession(session, invocation, SurfaceV1ToV2Adapter.ConvertSchema(liveSchema), ownsSession);

    internal void AttachLiveSession(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceV2Schema liveSchema,
        bool ownsSession = true)
    {
        if (_disposed)
        {
            if (ownsSession) _ = session.DisposeAsync();
            return;
        }

        if (_ownsSession && _session != null && !ReferenceEquals(_session, session))
            _ = _session.DisposeAsync();

        _session = session;
        _invocation = invocation;
        _ownsSession = ownsSession;
        _isHydrating = false;
        _hydrationErrorBanner.IsVisible = false;
        _surfaceId = string.IsNullOrWhiteSpace(liveSchema.SurfaceId) ? _surfaceId : liveSchema.SurfaceId;
        _sendDataKeys = liveSchema.SendDataKeys is { } keys
            ? new HashSet<string>(keys.Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.Ordinal)
            : null;
        _shortcuts = liveSchema.Shortcuts ?? [];

        var incomingData = liveSchema.DataModel;
        var existingKeys = _dataModel.GetKeys();
        var removedKeys = incomingData == null
            ? existingKeys
            : existingKeys.Where(k => !incomingData.ContainsKey(k)).ToArray();
        _dataModel.ApplyPatch(incomingData, removedKeys.Length > 0 ? removedKeys : null);

        var nextRootJson = SerializeRootNode(liveSchema.Root);
        if (_renderer == null || !string.Equals(_renderedRootJson, nextRootJson, StringComparison.Ordinal))
            RebuildBody(liveSchema.Root);

        _busy = false;
        _loadingShowDelayTimer.Stop();
        SetLoadingRingVisible(false);
        ApplyHeader(liveSchema.Title, liveSchema.Subtitle, liveSchema.HeaderActions, liveSchema.StatusText);
        UpdateHeaderActionsEnabled();

        ConfigureRefreshTimer(liveSchema.RefreshIntervalSeconds);
        UpdateRefreshTimer();
    }

    internal void ShowHydrationError(string message)
    {
        if (_disposed) return;
        _isHydrating = false;
        SetBusy(false);
        _hydrationErrorText.Text = message;
        _hydrationErrorBanner.IsVisible = !string.IsNullOrWhiteSpace(message);
        if (!_hasWorkspaceFooter)
        {
            _statusText.Text = message;
            UpdateFooterVisibility();
        }
    }

    private static string? SerializeRootNode(PluginUiV2Node? rootNode)
    {
        if (rootNode == null) return null;
        try { return JsonSerializer.Serialize(rootNode, PluginJsonContext.Default.PluginUiV2Node); }
        catch { return null; }
    }

    private Control BuildEmbeddedHeader()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_titleText, 0);
        Grid.SetColumn(_subtitleText, 1);
        grid.Children.Add(_titleText);
        grid.Children.Add(_subtitleText);
        if (!_hasWorkspaceFooter)
        {
            var ringSlot = new Grid { Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center };
            ringSlot.Children.Add(_loadingRing);
            Grid.SetColumn(ringSlot, 2);
            grid.Children.Add(ringSlot);
        }
        Grid.SetColumn(_headerActions, 3);
        grid.Children.Add(_headerActions);

        var bar = new Border
        {
            Padding = new Thickness(14, 8, 14, 8),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid
        };
        bar.Bind(Border.BorderBrushProperty, bar.GetResourceObservable("WorkspaceDividerBrush"));
        return bar;
    }

    public Task DispatchExternalEventAsync(string actionId, Dictionary<string, JsonElement>? payload = null)
        => DispatchEventAsync(actionId, null, "external", payload);

    private void UpdateRefreshTimer()
    {
        bool visible = !_disposed && _workspaceVisible && IsEffectivelyVisible;
        _renderer?.SetActive(visible);
        if (_refreshTimer != null)
        {
            if (visible && _session != null) _refreshTimer.Start();
            else _refreshTimer.Stop();
        }
        if (visible && _session != null && _pendingBroadcastRefresh && !_busy)
        {
            _pendingBroadcastRefresh = false;
            _ = DispatchEventAsync("refresh", null, "broadcast", null);
        }
    }

    internal void UpdateActivity(bool workspaceVisible)
    {
        _workspaceVisible = workspaceVisible;
        UpdateRefreshTimer();
    }

    internal void NotifySurfaceRefresh(string pluginId, string? targetSurfaceId)
        => OnCoordinatorSurfaceRefreshRequested(pluginId, targetSurfaceId);

    void IWorkspaceTabChangeAware.OnTabChanging(ExplorerTabViewModel? oldTab, ExplorerTabViewModel? newTab)
    {
        if (ReferenceEquals(oldTab, newTab)) return;
        Dispatcher.UIThread.Post(UpdateRefreshTimer);
    }

    private void ApplyHeader(string? title, string? subtitle, PluginUiAction[]? headerActions, string? statusText)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            CurrentTitle = title;
            _titleText.Text = title;
        }
        if (subtitle != null)
        {
            _subtitleText.Text = string.IsNullOrWhiteSpace(subtitle) ? "" : "·  " + subtitle;
            _subtitleText.IsVisible = !string.IsNullOrWhiteSpace(subtitle);
        }
        if (headerActions != null)
        {
            _headerActions.Children.Clear();
            _headerActionButtons.Clear();
            foreach (var act in headerActions)
            {
                var btn = new AppButton
                {
                    Content = act.Label,
                    IsEnabled = act.Enabled && !_busy
                };
                btn.Classes.Add(act.Style is "primary" or "secondary" or "ghost" ? act.Style : "secondary");
                btn.Classes.Add("compact");
                var id = act.Id;
                var payload = act.Payload;
                btn.Click += (_, _) => _ = DispatchEventAsync(id, null, "header_action", payload);
                _headerActionButtons.Add((btn, act.Enabled));
                _headerActions.Children.Add(btn);
            }
        }
        if (statusText != null)
            _statusText.Text = statusText;
        UpdateFooterVisibility();
        HeaderChanged?.Invoke(CurrentTitle, subtitle);
    }

    private void UpdateHeaderActionsEnabled()
    {
        foreach (var (btn, baseEnabled) in _headerActionButtons)
            btn.IsEnabled = baseEnabled && !_busy;
    }

    private void RebuildBody(PluginUiV2Node? rootNode)
    {
        _renderer?.Dispose();
        _renderer = null;
        _renderedRootJson = SerializeRootNode(rootNode);
        if (rootNode == null)
        {
            _bodyHost.Content = null;
            return;
        }
        RootRebuildCount++;
        var bridge = App.Services?.GetService(typeof(PluginHostUiBridge)) as PluginHostUiBridge ?? new PluginHostUiBridge();
        _renderer = new PluginSurfaceRenderer(
            _dataModel,
            path => ResolveDisplayImagePath(path),
            (actionId, nodeId, eventType, payload) => _ = DispatchEventAsync(actionId, nodeId, eventType, payload),
            active: !_disposed && _workspaceVisible && IsEffectivelyVisible,
            allowNetworkImages: _session?.AllowsNetworkImages ?? _allowNetworkImagesOverride,
            pickDirectory: bridge.PickDirectoryAsync,
            pickFiles: bridge.PickFilesAsync,
            saveFile: bridge.SaveFileAsync,
            onDropPaths: paths =>
            {
                foreach (var p in paths)
                {
                    if (!_transientAuthorizedRoots.Contains(p, StringComparer.Ordinal))
                        _transientAuthorizedRoots.Add(p);
                }
            },
            onCopyText: text =>
            {
                if (TopLevel.GetTopLevel(this) is Window win && win.Clipboard != null)
                    _ = win.Clipboard.SetTextAsync(text);
            },
            onOpenUrl: url =>
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                {
                    try { Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true }); } catch { }
                }
            });
        _bodyHost.Content = _renderer.RenderV2(rootNode);
        if (!_mountActionFired && !_disposed && !_isHydrating && _session != null &&
            rootNode.On != null && rootNode.On.TryGetValue("mount", out var mountAction) &&
            !string.IsNullOrWhiteSpace(mountAction))
        {
            _mountActionFired = true;
            var capturedAction = mountAction;
            var capturedNodeId = rootNode.Id;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && _session != null)
                    _ = DispatchEventAsync(capturedAction, capturedNodeId, "mount", null);
            }, DispatcherPriority.Background);
        }
    }

    private string? ResolveDisplayImagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (_localImageResolver != null) return _localImageResolver(path);
        if (_session == null) return null;
        var resolved = _session.ResolveUiImagePath(path);
        if (resolved != null) return resolved;
        if (_invocation != null && Path.IsPathFullyQualified(path) && File.Exists(path) &&
            _invocation.Files.Any(f => string.Equals(Path.GetFullPath(f.Path), Path.GetFullPath(path), StringComparison.Ordinal)))
            return path;
        if (Path.IsPathFullyQualified(path) && File.Exists(path) &&
            _transientAuthorizedRoots.Any(r => string.Equals(Path.GetFullPath(r), Path.GetFullPath(path), StringComparison.Ordinal)))
            return path;
        return null;
    }

    private async Task DispatchEventAsync(
        string actionId,
        string? nodeId,
        string eventType,
        Dictionary<string, JsonElement>? payload,
        Dictionary<string, JsonElement>? formValues = null,
        bool silent = false)
    {
        if (_disposed) return;
        if (_localEventHandler != null)
        {
            await _localEventHandler(actionId, nodeId, eventType, payload);
            return;
        }
        if (_busy || _session == null || _invocation == null) return;
        if (!silent) SetBusy(true);
        else _busy = true;
        try
        {
            if (!_dataModel.TrySnapshot(
                    _sendDataKeys,
                    MaxOutboundDataModelBytes,
                    out var outboundDataModel,
                    out var outboundDataBytes))
            {
                throw new InvalidOperationException(
                    $"插件事件回传的 DataModel 超过 {MaxOutboundDataModelBytes / (1024 * 1024)} MiB，请在 Surface 中配置更小的 sendDataKeys。");
            }
            if (outboundDataBytes > WarningOutboundDataModelBytes)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Plugin surface {_session.Manifest.Id}:{_surfaceId} is sending {outboundDataBytes} bytes of DataModel on every event.");
            }
            var req = new PluginSurfaceV2EventRequest
            {
                SurfaceVersion = _session.Manifest.ApiVersion >= 4 ? PluginProtocol.A2UiVersion : 1,
                Invocation = _invocation,
                SurfaceId = _surfaceId,
                ActionId = actionId,
                NodeId = nodeId,
                EventType = eventType,
                Payload = payload,
                DataModel = outboundDataModel,
                FormValues = formValues
            };
            var eventTimeout = TimeSpan.FromSeconds(180);
            var roots = _transientAuthorizedRoots.Count > 0 ? _transientAuthorizedRoots.ToArray() : null;
            PluginSurfaceV2Update update;
            try
            {
                if (!_session.IsHealthy)
                    await TryRecoverSessionAsync().ConfigureAwait(true);
                update = await _session.InvokeSurfaceEventV2Async(
                    req, roots, eventTimeout, _lifetime.Token);
            }
            catch (Exception ex) when ((ex is IOException or ObjectDisposedException) && !_disposed)
            {
                if (!await TryRecoverSessionAsync().ConfigureAwait(true))
                    throw;
                update = await _session.InvokeSurfaceEventV2Async(
                    req, roots, eventTimeout, _lifetime.Token);
            }
            if (_disposed) return;
            await ApplyUpdateAsync(update);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _statusText.Text = ex.Message;
                UpdateFooterVisibility();
                if (TopLevel.GetTopLevel(this) is Window win)
                    AppToast.ShowError(win, ex.Message);
            }
        }
        finally
        {
            if (!_disposed) SetBusy(false);
        }
    }

    private async Task ApplyUpdateAsync(PluginSurfaceV2Update update)
    {
        if (update.PatchData != null || update.RemoveDataKeys != null)
            _dataModel.ApplyPatch(update.PatchData, update.RemoveDataKeys);

        if (update.ValidationErrors is { Count: > 0 })
        {
            var errPatch = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (field, msg) in update.ValidationErrors)
                errPatch[$"__errors.{field}"] = JsonSerializer.SerializeToElement(msg, PluginJsonContext.Default.String);
            _dataModel.ApplyPatch(errPatch);
        }

        if (update.ReplaceRoot != null)
            RebuildBody(update.ReplaceRoot);
        else if (update.PatchNodes is { Length: > 0 } && _renderer != null)
            _renderer.ApplyPatches(update.PatchNodes);

        if (!string.IsNullOrWhiteSpace(update.FocusNodeId) && _renderer != null)
            _renderer.FocusNode(update.FocusNodeId);

        if (update.Title != null || update.Subtitle != null || update.HeaderActions != null || update.StatusText != null)
            ApplyHeader(update.Title, update.Subtitle, update.HeaderActions, update.StatusText);

        if (update.HostActions is { Length: > 0 })
            await ExecuteHostActionsAsync(update.HostActions);

        if (update.Completed)
        {
            Completed?.Invoke(update.Result);
            return;
        }

        if (!update.Completed && update.Result is { } inlineResult && _session != null && _invocation != null)
        {
            if (inlineResult.Outputs is { Length: > 0 })
            {
                await PluginOutputCommitter.CommitAsync(
                    inlineResult.Outputs,
                    _invocation.Files,
                    _session.WorkDirectory,
                    _lifetime.Token);
                foreach (var dir in _invocation.Files.Select(f => Path.GetDirectoryName(f.Path)).OfType<string>().Distinct(StringComparer.Ordinal))
                    DirectoryChangedRequested?.Invoke(dir);
            }
            if (!string.IsNullOrEmpty(inlineResult.ClipboardText) &&
                _session.Manifest.Permissions.Contains(PluginPermissions.Clipboard, StringComparer.Ordinal) &&
                TopLevel.GetTopLevel(this) is Window win && win.Clipboard != null)
            {
                await win.Clipboard.SetTextAsync(inlineResult.ClipboardText);
            }
        }

        if (update.ConfirmModal is { } confirm)
            _ = OpenConfirmModalAsync(confirm);
        else if (update.FormModal is { } form && !string.IsNullOrWhiteSpace(update.FormModalSubmitActionId))
            _ = OpenFormModalAsync(form, update.FormModalSubmitActionId);
        else if (update.ChildSurfaceV2 is { } childV2)
            _ = OpenChildSurfaceAsync(childV2);
        else if (update.ChildSurface is { } child)
            _ = OpenChildSurfaceAsync(SurfaceV1ToV2Adapter.ConvertSchema(child));
    }

    private async Task ExecuteHostActionsAsync(PluginHostAction[] actions)
    {
        var topWindow = TopLevel.GetTopLevel(this) as Window;
        foreach (var act in actions)
        {
            switch ((act.Type ?? "").ToLowerInvariant())
            {
                case "toast":
                    if (topWindow != null && !string.IsNullOrWhiteSpace(act.Message))
                    {
                        if (string.Equals(act.Severity, "error", StringComparison.OrdinalIgnoreCase))
                            AppToast.ShowError(topWindow, act.Message);
                        else
                            AppToast.ShowSuccess(topWindow, act.Message);
                    }
                    break;
                case "copy_text":
                    if (topWindow?.Clipboard != null && act.Message != null)
                        await topWindow.Clipboard.SetTextAsync(act.Message);
                    break;
                case "open_folder":
                    if (!string.IsNullOrWhiteSpace(act.Target))
                        OpenDirectoryRequested?.Invoke(act.Target);
                    break;
                case "open_terminal":
                    if (!string.IsNullOrWhiteSpace(act.Target) &&
                        App.Services?.GetService(typeof(IApplicationLauncherService)) is IApplicationLauncherService launcher)
                        await launcher.OpenInTerminalAsync(act.Target);
                    break;
                case "refresh_directory":
                    DirectoryChangedRequested?.Invoke(act.Target);
                    break;
                case "navigate_surface":
                    if (!string.IsNullOrWhiteSpace(act.Target))
                        NavigateSurfaceRequested?.Invoke(_pluginId, act.Target, act.Payload);
                    break;
                case "open_plugin_settings":
                    if (topWindow != null && _session?.Manifest.SettingsSchema is { } settingsSchema &&
                        App.Services?.GetService(typeof(PluginManager)) is PluginManager pm)
                    {
                        var saved = await PluginFormDialog.ShowPluginSettingsAsync(
                            topWindow, pm.Storage, _pluginId, settingsSchema);
                        if (saved && !_disposed)
                        {
                            AppToast.ShowSuccess(topWindow, LocalizationText.Get("已保存插件配置。"));
                            Dispatcher.UIThread.Post(() => _ = DispatchEventAsync("refresh", null, "settings_saved", null));
                        }
                    }
                    break;
            }
        }
    }

    private void OnCoordinatorSurfaceRefreshRequested(string pluginId, string? targetSurfaceId)
    {
        if (_disposed || !string.Equals(pluginId, _pluginId, StringComparison.Ordinal)) return;
        if (!string.IsNullOrEmpty(targetSurfaceId) && !string.Equals(targetSurfaceId, _surfaceId, StringComparison.Ordinal)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            _pendingBroadcastRefresh = true;
            UpdateRefreshTimer();
        });
    }

    private async Task OpenConfirmModalAsync(PluginConfirmModal confirm)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var dialog = new ConfirmDialog(
            string.IsNullOrWhiteSpace(confirm.Title) ? LocalizationText.Get("确认操作") : confirm.Title,
            confirm.Message,
            string.IsNullOrWhiteSpace(confirm.ConfirmLabel) ? LocalizationText.Get("确定") : confirm.ConfirmLabel,
            string.IsNullOrWhiteSpace(confirm.CancelLabel) ? LocalizationText.Get("取消") : confirm.CancelLabel);
        var confirmed = await dialog.ShowDialog<bool>(owner);
        if (confirmed && !_disposed)
            await DispatchEventAsync(confirm.SubmitActionId, null, "confirm", confirm.Payload);
    }

    private async Task OpenFormModalAsync(PluginFormSchema form, string submitActionId)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var dialog = new PluginFormDialog(form);
        var values = await dialog.ShowDialog<Dictionary<string, JsonElement>?>(owner);
        if (values != null && !_disposed)
            await DispatchEventAsync(submitActionId, null, "form_submit", null, values);
    }

    private async Task OpenChildSurfaceAsync(PluginSurfaceV2Schema child)
    {
        try
        {
            if (_session == null || _invocation == null || TopLevel.GetTopLevel(this) is not Window owner) return;
            var roots = _transientAuthorizedRoots.Count > 0 ? _transientAuthorizedRoots.ToArray() : null;
            var dialog = new PluginSurfaceDialog(_session, _invocation, child, ownsSession: false, _lifetime.Token, roots);
            var result = await dialog.ShowDialog<PluginResult?>(owner);
            if (result != null && !_disposed)
            {
                DirectoryChangedRequested?.Invoke(null);
                await DispatchEventAsync("refresh", null, "child_completed", null, silent: true);
            }
        }
        catch (Exception ex) when (!_disposed)
        {
            _statusText.Text = ex.Message;
            UpdateFooterVisibility();
        }
    }

    private async Task<bool> TryRecoverSessionAsync()
    {
        if (_disposed || !_ownsSession || _invocation == null) return false;
        if (App.Services?.GetService(typeof(PluginManager)) is not PluginManager pm) return false;
        try
        {
            var fresh = await pm.OpenSurfaceSessionAsync(_pluginId, _invocation.Files, _lifetime.Token);
            if (_disposed)
            {
                _ = fresh.DisposeAsync();
                return false;
            }
            var old = _session;
            _session = fresh;
            if (old != null && !ReferenceEquals(old, fresh))
                _ = old.DisposeAsync();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void SetLoadingRingVisible(bool visible)
    {
        _loadingRing.IsAnimating = visible;
        _loadingRing.Opacity = visible ? 1 : 0;
        if (_footerStatusDot != null)
            _footerStatusDot.Opacity = visible ? 0 : (_footerDotWantVisible ? 1 : 0);
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        if (busy)
        {
            _loadingShowDelayTimer.Stop();
            _loadingShowDelayTimer.Start();
        }
        else
        {
            _loadingShowDelayTimer.Stop();
            SetLoadingRingVisible(false);
        }
        UpdateHeaderActionsEnabled();
        UpdateFooterVisibility();
        if (!busy && !_disposed && _session != null && _pendingBroadcastRefresh && _workspaceVisible && IsEffectivelyVisible)
        {
            _pendingBroadcastRefresh = false;
            _ = DispatchEventAsync("refresh", null, "broadcast", null);
        }
    }

    private Border BuildWorkspaceFooter(string? leftKey, string? rightKey, string? toneKey)
    {
        var leftTb = new TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        leftTb.Bind(TextBlock.ForegroundProperty, leftTb.GetResourceObservable("TextMutedBrush"));

        var rightTb = new TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        rightTb.Bind(TextBlock.ForegroundProperty, rightTb.GetResourceObservable("TextMutedBrush"));

        var dot = new Ellipse
        {
            Width = 6.5,
            Height = 6.5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _footerStatusDot = dot;
        _footerDotWantVisible = !string.IsNullOrWhiteSpace(toneKey);
        dot.Opacity = _footerDotWantVisible ? 1 : 0;

        void ApplyDotTone(string? tone)
        {
            _footerDotBrushSub?.Dispose();
            var normalized = (tone ?? "").Trim().ToLowerInvariant();
            _footerDotWantVisible = !string.IsNullOrEmpty(normalized) && normalized != "none";
            var brushKey = normalized switch
            {
                "danger" or "error" => "DangerBrush",
                "warning" => "WarningBrush",
                "accent" => "AccentBrush",
                "muted" or "neutral" => "TextMutedBrush",
                _ => "SuccessBrush"
            };
            _footerDotBrushSub = dot.Bind(Shape.FillProperty, dot.GetResourceObservable(brushKey));
            dot.Opacity = _loadingRing.IsAnimating ? 0 : (_footerDotWantVisible ? 1 : 0);
        }

        if (!string.IsNullOrWhiteSpace(leftKey))
        {
            leftTb.Text = _dataModel.Get(leftKey) is { ValueKind: JsonValueKind.String } s ? (s.GetString() ?? "") : "";
            _footerSubscriptions.Add(_dataModel.Subscribe(leftKey, el =>
            {
                var txt = el is { ValueKind: JsonValueKind.String } sv ? (sv.GetString() ?? "") : "";
                Dispatcher.UIThread.Post(() => leftTb.Text = txt);
            }));
        }
        if (!string.IsNullOrWhiteSpace(rightKey))
        {
            rightTb.Text = _dataModel.Get(rightKey) is { ValueKind: JsonValueKind.String } s ? (s.GetString() ?? "") : "";
            _footerSubscriptions.Add(_dataModel.Subscribe(rightKey, el =>
            {
                var txt = el is { ValueKind: JsonValueKind.String } sv ? (sv.GetString() ?? "") : "";
                Dispatcher.UIThread.Post(() => rightTb.Text = txt);
            }));
        }
        if (!string.IsNullOrWhiteSpace(toneKey))
        {
            ApplyDotTone(_dataModel.Get(toneKey) is { ValueKind: JsonValueKind.String } s ? s.GetString() : "success");
            _footerSubscriptions.Add(_dataModel.Subscribe(toneKey, el =>
            {
                var t = el is { ValueKind: JsonValueKind.String } sv ? sv.GetString() : null;
                Dispatcher.UIThread.Post(() => ApplyDotTone(t));
            }));
        }

        // Fixed 12x12 indicator slot: swaps status dot <-> compact AnimatedProgressRing in place with zero layout shift.
        var indicatorSlot = new Grid
        {
            Width = 12,
            Height = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { dot, _loadingRing }
        };

        var rightStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { indicatorSlot, rightTb }
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(leftTb, 0);
        Grid.SetColumn(rightStack, 1);
        grid.Children.Add(leftTb);
        grid.Children.Add(rightStack);

        var bar = new Border
        {
            Height = 28,
            Padding = new Thickness(12, 0),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = grid
        };
        bar.Bind(Border.BorderBrushProperty, bar.GetResourceObservable("WorkspaceDividerBrush"));
        bar.Bind(Border.BackgroundProperty, bar.GetResourceObservable("WorkspaceContentBrush"));
        return bar;
    }

    private void UpdateFooterVisibility()
    {
        if (_hasWorkspaceFooter)
        {
            _footerBar.IsVisible = true;
            return;
        }
        _statusText.IsVisible = !string.IsNullOrWhiteSpace(_statusText.Text);
        _footerBar.IsVisible = _statusText.IsVisible;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loadingShowDelayTimer.Stop();
        _loadingRing.IsAnimating = false;
        foreach (var sub in _footerSubscriptions) sub.Dispose();
        _footerSubscriptions.Clear();
        _footerDotBrushSub?.Dispose();
        _footerDotBrushSub = null;
        if (_coordinator != null)
        {
            _coordinator.SurfaceRefreshRequested -= OnCoordinatorSurfaceRefreshRequested;
            _coordinator = null;
        }
        _refreshTimer?.Stop();
        _refreshTimer = null;
        _pendingBroadcastRefresh = false;
        try { _lifetime.Cancel(); } catch { }
        _lifetime.Dispose();
        _renderer?.Dispose();
        _renderer = null;
        if (_ownsSession && _session != null)
            _ = _session.DisposeAsync();
    }
}
