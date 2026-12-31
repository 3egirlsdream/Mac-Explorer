using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Threading;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Controls.PluginUi;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Controls.PluginUi;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Full 1:1 AwAUI port of Views/PluginSurfaceView.cs.
/// Reusable A2UI v1 &amp; v2 Surface host view supporting persistent renderer instance,
/// reactive DataModel patching, node-level `patchNodes`, shortcuts, nested modals,
/// stale-while-revalidate hydration, broadcast refresh, session recovery, and lifecycle cleanup.
/// </summary>
public sealed class AwPluginSurfaceView : global::AwAUI.UI.Component, IDisposable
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
    private bool _hideHeader;
    private readonly PluginDataModel _dataModel;
    private HashSet<string>? _sendDataKeys;
    private PluginSurfaceShortcut[] _shortcuts = [];
    private readonly Func<string, string?, string, Dictionary<string, JsonElement>?, Task>? _localEventHandler;
    private readonly Func<string?, string?>? _localImageResolver;
    private readonly bool _allowNetworkImagesOverride;

    private string _subtitle = string.Empty;
    private PluginUiAction[] _headerActions = [];
    private string _statusText = string.Empty;
    private string _hydrationErrorMessage = string.Empty;
    private bool _hydrationErrorVisible;

    private readonly bool _hasWorkspaceFooter;
    private string _footerLeftText = string.Empty;
    private string _footerRightText = string.Empty;
    private string? _footerTone;
    private bool _footerDotWantVisible;
    private readonly List<IDisposable> _footerSubscriptions = [];

    private readonly DispatcherTimer _loadingShowDelayTimer;
    private bool _showLoadingRing;

    private PluginSurfaceRenderer? _renderer;
    private Node? _renderedBody;
    private bool _renderedRootShouldFill;
    private PluginContributionCoordinator? _coordinator;
    private DispatcherTimer? _refreshTimer;
    private string _surfaceId;
    private string? _renderedRootJson;
    private bool _isHydrating;
    private bool _busy;
    private bool _disposed;
    private bool _isMounted;
    private bool _pendingBroadcastRefresh;
    private bool _mountActionFired;
    private bool _workspaceVisible = true;

    public bool DisposeOnUnmount { get; set; } = true;

    public string PluginId => _pluginId;
    public string SurfaceId => _surfaceId;
    public string CurrentTitle { get; private set; }
    public string? CurrentIcon { get; private set; }
    public PluginUiAction[] CurrentHeaderActions => _headerActions;
    public bool HasPendingBroadcastRefresh => _pendingBroadcastRefresh;
    public bool IsHydrating => _isHydrating;
    public bool HasLiveSession => _session != null;
    public int RootRebuildCount { get; private set; }
    public PluginDataModel DataModel => _dataModel;
    public PluginSurfaceRenderer? Renderer => _renderer;

    public event Action<string, string?>? HeaderChanged;
    public event Action<PluginUiAction[]>? HeaderActionsChanged;
    public event Action<PluginResult?>? Completed;
    public event Action<string>? OpenDirectoryRequested;
    public event Action<string, string, Dictionary<string, JsonElement>?>? NavigateSurfaceRequested;
    public event Action<string?>? DirectoryChangedRequested;

    public AwPluginSurfaceView(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceSchema initial,
        bool ownsSession = false,
        bool showHeader = true,
        CancellationToken ct = default,
        string[]? transientAuthorizedRoots = null)
        : this(
            session.Manifest.Id,
            session.Manifest.Name,
            session.Manifest.Icon,
            session,
            invocation,
            SurfaceV1ToV2Adapter.ConvertSchema(initial),
            ownsSession,
            showHeader,
            hydrating: false,
            ct,
            transientAuthorizedRoots,
            localEventHandler: null,
            localImageResolver: null,
            allowNetworkImagesOverride: false)
    {
    }

    public AwPluginSurfaceView(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceV2Schema initial,
        bool ownsSession = false,
        bool showHeader = true,
        CancellationToken ct = default,
        string[]? transientAuthorizedRoots = null)
        : this(
            session.Manifest.Id,
            session.Manifest.Name,
            session.Manifest.Icon,
            session,
            invocation,
            initial,
            ownsSession,
            showHeader,
            hydrating: false,
            ct,
            transientAuthorizedRoots,
            localEventHandler: null,
            localImageResolver: null,
            allowNetworkImagesOverride: false)
    {
    }

    public static AwPluginSurfaceView CreateLocal(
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

    public static AwPluginSurfaceView CreateHydrating(
        string pluginId,
        string fallbackTitle,
        string? fallbackIcon,
        PluginSurfaceSchema snapshot,
        bool showHeader,
        CancellationToken token)
        => CreateHydrating(
            pluginId,
            fallbackTitle,
            fallbackIcon,
            SurfaceV1ToV2Adapter.ConvertSchema(snapshot),
            showHeader,
            token);

    public static AwPluginSurfaceView CreateHydrating(
        string pluginId,
        string fallbackTitle,
        string? fallbackIcon,
        PluginSurfaceV2Schema snapshot,
        bool showHeader,
        CancellationToken token)
        => new(
            pluginId,
            fallbackTitle,
            fallbackIcon,
            session: null,
            invocation: null,
            initial: snapshot,
            ownsSession: false,
            showEmbeddedHeader: showHeader,
            hydrating: true,
            token: token,
            transientAuthorizedRoots: null,
            localEventHandler: null,
            localImageResolver: null,
            allowNetworkImagesOverride: false);

    private AwPluginSurfaceView(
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
        if (transientAuthorizedRoots != null)
            AddTransientAuthorizedRoots(transientAuthorizedRoots);
        _localEventHandler = localEventHandler;
        _localImageResolver = localImageResolver;
        _allowNetworkImagesOverride = allowNetworkImagesOverride;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _showEmbeddedHeader = showEmbeddedHeader;
        _hideHeader = initial.HideHeader;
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

        _hasWorkspaceFooter = !string.IsNullOrWhiteSpace(initial.FooterLeftKey)
            || !string.IsNullOrWhiteSpace(initial.FooterRightKey);
        _loadingShowDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _loadingShowDelayTimer.Tick += OnLoadingShowDelayTick;

        if (_hasWorkspaceFooter)
            InitWorkspaceFooterSubscriptions(initial.FooterLeftKey, initial.FooterRightKey, initial.FooterToneKey);

        if (hydrating)
            _showLoadingRing = true;

        ApplyHeader(initial.Title, initial.Subtitle, initial.HeaderActions, initial.StatusText);
        RebuildBody(initial.Root);

        _coordinator = App.Services?.GetService(typeof(PluginContributionCoordinator)) as PluginContributionCoordinator;
        if (_coordinator != null)
            _coordinator.SurfaceRefreshRequested += OnCoordinatorSurfaceRefreshRequested;

        if (!hydrating && initial.RefreshIntervalSeconds > 0)
            ConfigureRefreshTimer(initial.RefreshIntervalSeconds);
    }

    public Dictionary<string, JsonElement> GetDataModelSnapshot() => _dataModel.Snapshot();

    public Task ApplyLocalUpdateAsync(PluginSurfaceV2Update update) => ApplyUpdateAsync(update);

    public void InvokeHeaderAction(PluginUiAction action)
    {
        if (_disposed || !action.Enabled || _busy) return;
        _ = DispatchEventAsync(action.Id, null, "header_action", action.Payload);
    }

    public void AddTransientAuthorizedRoots(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            if (!string.IsNullOrWhiteSpace(p) && !_transientAuthorizedRoots.Contains(p, StringComparer.Ordinal))
                _transientAuthorizedRoots.Add(p);
        }
    }

    public void AttachLiveSession(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceSchema liveSchema,
        bool ownsSession = true)
        => AttachLiveSession(session, invocation, SurfaceV1ToV2Adapter.ConvertSchema(liveSchema), ownsSession);

    public void AttachLiveSession(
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
        _hydrationErrorVisible = false;
        _hydrationErrorMessage = string.Empty;
        _hideHeader = liveSchema.HideHeader;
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
        _showLoadingRing = false;
        ApplyHeader(liveSchema.Title, liveSchema.Subtitle, liveSchema.HeaderActions, liveSchema.StatusText);

        ConfigureRefreshTimer(liveSchema.RefreshIntervalSeconds);
        UpdateRefreshTimer();
        RequestInvalidate();
    }

    public void ShowHydrationError(string message)
    {
        if (_disposed) return;
        _isHydrating = false;
        SetBusy(false);
        _hydrationErrorMessage = message ?? string.Empty;
        _hydrationErrorVisible = !string.IsNullOrWhiteSpace(_hydrationErrorMessage);
        if (!_hasWorkspaceFooter)
            _statusText = _hydrationErrorMessage;
        RequestInvalidate();
    }

    public Task DispatchExternalEventAsync(string actionId, Dictionary<string, JsonElement>? payload = null)
        => DispatchEventAsync(actionId, null, "external", payload);

    public void UpdateActivity(bool workspaceVisible)
    {
        _workspaceVisible = workspaceVisible;
        UpdateRefreshTimer();
    }

    public void NotifySurfaceRefresh(string pluginId, string? targetSurfaceId)
        => OnCoordinatorSurfaceRefreshRequested(pluginId, targetSurfaceId);

    protected override void OnMount()
    {
        base.OnMount();
        _isMounted = true;
        if (!_disposed && _coordinator == null)
        {
            _coordinator = App.Services?.GetService(typeof(PluginContributionCoordinator)) as PluginContributionCoordinator;
            if (_coordinator != null)
                _coordinator.SurfaceRefreshRequested += OnCoordinatorSurfaceRefreshRequested;
        }
        UpdateRefreshTimer();
    }

    protected override void OnUnmount()
    {
        _isMounted = false;
        if (DisposeOnUnmount)
            Dispose();
        else
            UpdateRefreshTimer();
        base.OnUnmount();
    }

    protected override Node Build()
    {
        var renderEmbeddedHeader = _showEmbeddedHeader && !_hideHeader;
        var rootStyle = "position:relative;display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;width:100%;height:100%;outline:none;";
        if (_showEmbeddedHeader)
            rootStyle += "background:var(--workspace-content-bg);";

        var root = new Div
        {
            Style = rootStyle,
            OnKeyDown = OnSurfaceKeyDown
        };
        root.Attributes["tabindex"] = "0";

        if (renderEmbeddedHeader)
            root.Children.Add(BuildEmbeddedHeader());

        if (_hydrationErrorVisible && !string.IsNullOrWhiteSpace(_hydrationErrorMessage))
        {
            root.Children.Add(new Div
            {
                Style = "padding:6px 12px;background:var(--surface-muted);border-bottom:1px solid var(--workspace-divider);flex-shrink:0;",
                Children =
                {
                    new Span(_hydrationErrorMessage)
                    {
                        Style = "font-size:12px;color:var(--danger);white-space:pre-wrap;line-height:1.4;"
                    }
                }
            });
        }

        var bodyHost = new Div
        {
            Style = "position:relative;flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;overflow:hidden;"
        };
        if (_renderer?.RefreshBindings() is { } refreshed)
            _renderedBody = refreshed;
        if (_renderedBody != null)
        {
            if (_renderedRootShouldFill && _renderedBody is ElementNode bodyEl)
            {
                var raw = bodyEl.Style.Text ?? string.Empty;
                if (!raw.Contains("flex:1", StringComparison.OrdinalIgnoreCase))
                    bodyEl.Style = raw.Length == 0
                        ? "flex:1;min-height:0;height:100%;"
                        : (raw.EndsWith(';') ? raw + "flex:1;min-height:0;height:100%;" : raw + ";flex:1;min-height:0;height:100%;");
            }
            bodyHost.Children.Add(_renderedBody);
        }

        if (!renderEmbeddedHeader && !_hasWorkspaceFooter && _showLoadingRing)
        {
            bodyHost.Children.Add(new Div
            {
                Style = "position:absolute;top:10px;right:12px;width:12px;height:12px;pointer-events:none;z-index:20;display:flex;align-items:center;justify-content:center;",
                Children = { CreateLoadingRing() }
            });
        }

        root.Children.Add(bodyHost);

        if (_hasWorkspaceFooter)
            root.Children.Add(BuildWorkspaceFooter());
        else if (!string.IsNullOrWhiteSpace(_statusText))
            root.Children.Add(BuildSimpleFooter());

        return root;
    }

    private Node BuildEmbeddedHeader()
    {
        var bar = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;padding:8px 14px;border-bottom:1px solid var(--workspace-divider);flex-shrink:0;min-height:40px;box-sizing:border-box;"
        };

        bar.Children.Add(new Span(CurrentTitle)
        {
            Style = "font-size:14px;font-weight:600;color:var(--text-primary);white-space:nowrap;flex-shrink:0;"
        });

        var sub = new Span(string.IsNullOrWhiteSpace(_subtitle) ? "" : "·  " + _subtitle)
        {
            Style = "flex:1;min-width:0;font-size:12px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
        };
        bar.Children.Add(sub);

        if (!_hasWorkspaceFooter)
        {
            var ringSlot = new Div
            {
                Style = "width:14px;height:14px;display:flex;align-items:center;justify-content:center;flex-shrink:0;"
            };
            if (_showLoadingRing)
                ringSlot.Children.Add(CreateLoadingRing());
            bar.Children.Add(ringSlot);
        }

        if (_headerActions.Length > 0)
        {
            var actions = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;"
            };
            foreach (var act in _headerActions)
            {
                var captured = act;
                var variant = captured.Style is "primary" or "secondary" or "ghost" ? captured.Style : "secondary";
                actions.Children.Add(GlobalControls.Button(
                    captured.Label,
                    () => InvokeHeaderAction(captured),
                    variant,
                    compact: true,
                    enabled: captured.Enabled && !_busy));
            }
            bar.Children.Add(actions);
        }

        return bar;
    }

    private Node BuildWorkspaceFooter()
    {
        var bar = new Div
        {
            Style = "height:28px;min-height:28px;padding:0 12px;border-top:1px solid var(--workspace-divider);background:var(--workspace-content-bg);display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;flex-shrink:0;box-sizing:border-box;"
        };

        bar.Children.Add(new Span(_footerLeftText)
        {
            Style = "flex:1;min-width:0;font-size:11.5px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
        });

        var right = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;"
        };

        // Fixed 12x12 indicator slot: swaps status dot <-> compact AwAnimatedProgressRing in place with zero layout shift.
        var indicatorSlot = new Div
        {
            Style = "width:12px;height:12px;display:flex;align-items:center;justify-content:center;flex-shrink:0;"
        };
        if (_showLoadingRing)
        {
            indicatorSlot.Children.Add(CreateLoadingRing());
        }
        else if (_footerDotWantVisible)
        {
            var dotColor = ResolveFooterToneCssColor(_footerTone);
            indicatorSlot.Children.Add(new Div
            {
                Style = $"width:6.5px;height:6.5px;border-radius:999px;background:{dotColor};flex-shrink:0;"
            });
        }

        right.Children.Add(indicatorSlot);
        right.Children.Add(new Span(_footerRightText)
        {
            Style = "font-size:11.5px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
        });

        bar.Children.Add(right);
        return bar;
    }

    private Node BuildSimpleFooter() => new Div
    {
        Style = "padding:4px 12px;flex-shrink:0;",
        Children =
        {
            new Span(_statusText)
            {
                Style = "font-size:11.5px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            }
        }
    };

    private static AwAnimatedProgressRing CreateLoadingRing() => new()
    {
        Size = 12f,
        StrokeWidth = 1.6f,
        IsIndeterminate = true
    };

    private static string ResolveFooterToneCssColor(string? tone)
    {
        var normalized = (tone ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "danger" or "error" => "var(--danger)",
            "warning" => "var(--warning)",
            "accent" => "var(--accent)",
            "muted" or "neutral" => "var(--text-muted)",
            _ => "var(--success)"
        };
    }

    private void InitWorkspaceFooterSubscriptions(string? leftKey, string? rightKey, string? toneKey)
    {
        if (!string.IsNullOrWhiteSpace(leftKey))
        {
            _footerLeftText = ReadStringKey(leftKey);
            _footerSubscriptions.Add(_dataModel.Subscribe(leftKey, el =>
            {
                var txt = el is { ValueKind: JsonValueKind.String } sv ? (sv.GetString() ?? string.Empty) : string.Empty;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || string.Equals(_footerLeftText, txt, StringComparison.Ordinal)) return;
                    _footerLeftText = txt;
                    RequestInvalidate();
                });
            }));
        }
        if (!string.IsNullOrWhiteSpace(rightKey))
        {
            _footerRightText = ReadStringKey(rightKey);
            _footerSubscriptions.Add(_dataModel.Subscribe(rightKey, el =>
            {
                var txt = el is { ValueKind: JsonValueKind.String } sv ? (sv.GetString() ?? string.Empty) : string.Empty;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || string.Equals(_footerRightText, txt, StringComparison.Ordinal)) return;
                    _footerRightText = txt;
                    RequestInvalidate();
                });
            }));
        }
        if (!string.IsNullOrWhiteSpace(toneKey))
        {
            ApplyFooterTone(_dataModel.Get(toneKey) is { ValueKind: JsonValueKind.String } s ? s.GetString() : "success");
            _footerSubscriptions.Add(_dataModel.Subscribe(toneKey, el =>
            {
                var tone = el is { ValueKind: JsonValueKind.String } sv ? sv.GetString() : null;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed) return;
                    ApplyFooterTone(tone);
                    RequestInvalidate();
                });
            }));
        }
    }

    private void ApplyFooterTone(string? tone)
    {
        _footerTone = tone;
        var normalized = (tone ?? string.Empty).Trim().ToLowerInvariant();
        _footerDotWantVisible = !string.IsNullOrEmpty(normalized) && normalized != "none";
    }

    private string ReadStringKey(string key)
        => _dataModel.Get(key) is { ValueKind: JsonValueKind.String } s ? (s.GetString() ?? string.Empty) : string.Empty;

    private void OnLoadingShowDelayTick(object? sender, EventArgs e)
    {
        _loadingShowDelayTimer.Stop();
        if (!_disposed && _busy && !_showLoadingRing)
        {
            _showLoadingRing = true;
            RequestInvalidate();
        }
    }

    private void OnSurfaceKeyDown(KeyEvent ke)
    {
        if (_disposed || _shortcuts.Length == 0) return;
        if (!ShortcutDispatcher.TryMapKey(ke.Key, out var pressedKey)) return;
        var mods = ShortcutDispatcher.MapModifiers(ke.Modifiers);

        foreach (var sc in _shortcuts)
        {
            if (string.IsNullOrWhiteSpace(sc.Key)) continue;
            if (!TryParseShortcutKey(sc.Key, out var targetKey) || pressedKey != targetKey) continue;

            var needMeta = sc.Modifiers?.Any(m => m.Equals("Meta", StringComparison.OrdinalIgnoreCase) || m.Equals("Cmd", StringComparison.OrdinalIgnoreCase)) == true;
            var needCtrl = sc.Modifiers?.Any(m => m.Equals("Control", StringComparison.OrdinalIgnoreCase) || m.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)) == true;
            var needAlt = sc.Modifiers?.Any(m => m.Equals("Alt", StringComparison.OrdinalIgnoreCase) || m.Equals("Option", StringComparison.OrdinalIgnoreCase)) == true;
            var needShift = sc.Modifiers?.Any(m => m.Equals("Shift", StringComparison.OrdinalIgnoreCase)) == true;

            if (mods.HasFlag(KeyModifiers.Meta) != needMeta ||
                mods.HasFlag(KeyModifiers.Control) != needCtrl ||
                mods.HasFlag(KeyModifiers.Alt) != needAlt ||
                mods.HasFlag(KeyModifiers.Shift) != needShift)
            {
                continue;
            }

            if (sc.LocalActions is { Length: > 0 })
                _dataModel.ExecuteLocalActions(sc.LocalActions);
            if (!string.IsNullOrWhiteSpace(sc.ActionId))
                _ = DispatchEventAsync(sc.ActionId, null, "shortcut", null);
            ke.PreventDefault();
            ke.StopPropagation();
            return;
        }
    }

    private static bool TryParseShortcutKey(string raw, out Avalonia.Input.Key key)
    {
        if (Enum.TryParse(raw, ignoreCase: true, out key) && key != Avalonia.Input.Key.None)
            return true;
        return ShortcutDispatcher.TryMapKey(raw, out key);
    }

    private void ConfigureRefreshTimer(int refreshIntervalSeconds)
    {
        _refreshTimer?.Stop();
        _refreshTimer?.Dispose();
        _refreshTimer = null;
        if (refreshIntervalSeconds <= 0) return;

        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Clamp(refreshIntervalSeconds, 3, 300))
        };
        _refreshTimer.Tick += (_, _) =>
        {
            if (!_disposed && !_busy && _session != null && _workspaceVisible && _isMounted)
                _ = DispatchEventAsync("refresh", null, "timer", null, silent: true);
        };
    }

    private void UpdateRefreshTimer()
    {
        var visible = !_disposed && _workspaceVisible && _isMounted;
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

    private void ApplyHeader(string? title, string? subtitle, PluginUiAction[]? headerActions, string? statusText)
    {
        if (!string.IsNullOrWhiteSpace(title))
            CurrentTitle = title;
        if (subtitle != null)
            _subtitle = subtitle;
        if (headerActions != null)
        {
            _headerActions = headerActions;
            HeaderActionsChanged?.Invoke(_headerActions);
        }
        if (statusText != null)
            _statusText = statusText;
        HeaderChanged?.Invoke(CurrentTitle, subtitle);
    }

    private void RebuildBody(PluginUiV2Node? rootNode)
    {
        _renderer?.Dispose();
        _renderer = null;
        _renderedBody = null;
        _renderedRootShouldFill = ShouldFillRoot(rootNode);
        _renderedRootJson = SerializeRootNode(rootNode);
        if (rootNode == null)
            return;

        RootRebuildCount++;
        var bridge = App.Services?.GetService(typeof(PluginHostUiBridge)) as PluginHostUiBridge ?? new PluginHostUiBridge();
        _renderer = new PluginSurfaceRenderer(
            _dataModel,
            ResolveDisplayImagePath,
            (actionId, nodeId, eventType, payload) => _ = DispatchEventAsync(actionId, nodeId, eventType, payload),
            active: !_disposed && _workspaceVisible && _isMounted,
            allowNetworkImages: _session?.AllowsNetworkImages ?? _allowNetworkImagesOverride,
            pickDirectory: bridge.PickDirectoryAsync,
            pickFiles: bridge.PickFilesAsync,
            saveFile: bridge.SaveFileAsync,
            onDropPaths: AddTransientAuthorizedRoots,
            onCopyText: text => _ = CopyTextToClipboardAsync(text),
            onOpenUrl: OpenExternalUrl,
            requestRebuild: RequestInvalidate);

        _renderedBody = _renderer.RenderV2(rootNode);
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
                Debug.WriteLine(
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
            var appliedChanges = false;
            if (Dispatcher.UIThread.CheckAccess())
                appliedChanges = await ApplyUpdateAsync(update, silent);
            else
                appliedChanges = await Dispatcher.UIThread.InvokeAsync(() => ApplyUpdateAsync(update, silent));
            if (silent && !appliedChanges && _busy)
            {
                // Avoid triggering unnecessary full-view invalidations on silent no-op timer ticks.
                _busy = false;
                _loadingShowDelayTimer.Stop();
                _showLoadingRing = false;
                if (!_disposed && _session != null && _pendingBroadcastRefresh && _workspaceVisible && _isMounted)
                {
                    _pendingBroadcastRefresh = false;
                    _ = DispatchEventAsync("refresh", null, "broadcast", null);
                }
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _statusText = ex.Message;
                ToastManager.Show(ex.Message, "error");
                RequestInvalidate();
            }
        }
        finally
        {
            if (!_disposed && _busy) SetBusy(false);
        }
    }

    private async Task<bool> ApplyUpdateAsync(PluginSurfaceV2Update update, bool silent = false)
    {
        var changed = false;
        if (update.PatchData != null || update.RemoveDataKeys != null)
        {
            _dataModel.ApplyPatch(update.PatchData, update.RemoveDataKeys);
            changed = true;
        }

        if (update.ValidationErrors is { Count: > 0 })
        {
            var errPatch = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (field, msg) in update.ValidationErrors)
                errPatch[$"__errors.{field}"] = JsonSerializer.SerializeToElement(msg, PluginJsonContext.Default.String);
            _dataModel.ApplyPatch(errPatch);
            changed = true;
        }

        if (update.ReplaceRoot != null)
        {
            RebuildBody(update.ReplaceRoot);
            changed = true;
        }
        else if (update.PatchNodes is { Length: > 0 } && _renderer != null)
        {
            _renderer.ApplyPatches(update.PatchNodes);
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(update.FocusNodeId) && _renderer != null)
        {
            _renderer.FocusNode(update.FocusNodeId);
            changed = true;
        }

        if (update.Title != null || update.Subtitle != null || update.HeaderActions != null || update.StatusText != null)
        {
            ApplyHeader(update.Title, update.Subtitle, update.HeaderActions, update.StatusText);
            changed = true;
        }

        if (update.HostActions is { Length: > 0 })
        {
            await ExecuteHostActionsAsync(update.HostActions);
            changed = true;
        }

        if (changed || !silent)
            RequestInvalidate();

        if (update.Completed)
        {
            Completed?.Invoke(update.Result);
            return true;
        }

        if (!update.Completed && update.Result is { } inlineResult && _session != null && _invocation != null)
        {
            changed = true;
            if (inlineResult.Outputs is { Length: > 0 })
            {
                await PluginOutputCommitter.CommitAsync(
                    inlineResult.Outputs,
                    _invocation.Files,
                    _session.WorkDirectory,
                    _lifetime.Token);
                foreach (var dir in _invocation.Files
                    .Select(f => Path.GetDirectoryName(f.Path))
                    .OfType<string>()
                    .Distinct(StringComparer.Ordinal))
                {
                    DirectoryChangedRequested?.Invoke(dir);
                }
            }
            if (!string.IsNullOrEmpty(inlineResult.ClipboardText) &&
                _session.Manifest.Permissions.Contains(PluginPermissions.Clipboard, StringComparer.Ordinal))
            {
                await CopyTextToClipboardAsync(inlineResult.ClipboardText);
            }
        }

        if (update.ConfirmModal is { } confirm)
        {
            changed = true;
            _ = OpenConfirmModalAsync(confirm);
        }
        else if (update.FormModal is { } form && !string.IsNullOrWhiteSpace(update.FormModalSubmitActionId))
        {
            changed = true;
            _ = OpenFormModalAsync(form, update.FormModalSubmitActionId);
        }
        else if (update.ChildSurfaceV2 is { } childV2)
        {
            changed = true;
            _ = OpenChildSurfaceAsync(childV2);
        }
        else if (update.ChildSurface is { } child)
        {
            changed = true;
            _ = OpenChildSurfaceAsync(SurfaceV1ToV2Adapter.ConvertSchema(child));
        }

        return changed;
    }

    private async Task ExecuteHostActionsAsync(PluginHostAction[] actions)
    {
        foreach (var act in actions)
        {
            switch ((act.Type ?? string.Empty).ToLowerInvariant())
            {
                case "toast":
                    if (!string.IsNullOrWhiteSpace(act.Message))
                    {
                        var isError = string.Equals(act.Severity, "error", StringComparison.OrdinalIgnoreCase);
                        ToastManager.Show(act.Message, isError ? "error" : "success");
                    }
                    break;
                case "copy_text":
                    if (act.Message != null)
                        await CopyTextToClipboardAsync(act.Message);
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
                    if (_session?.Manifest.SettingsSchema is { } settingsSchema &&
                        App.Services?.GetService(typeof(PluginManager)) is PluginManager pm)
                    {
                        var saved = await AwPluginSurfaceDialog.ShowPluginSettingsAsync(
                            pm.Storage, _pluginId, settingsSchema);
                        if (saved && !_disposed)
                        {
                            ToastManager.Show(LocalizationText.Get("已保存插件配置。"), "success");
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
        var confirmed = await AwCoreDialogs.ConfirmAsync(
            string.IsNullOrWhiteSpace(confirm.Title) ? LocalizationText.Get("确认操作") : confirm.Title,
            confirm.Message,
            string.IsNullOrWhiteSpace(confirm.ConfirmLabel) ? LocalizationText.Get("确定") : confirm.ConfirmLabel,
            string.IsNullOrWhiteSpace(confirm.CancelLabel) ? LocalizationText.Get("取消") : confirm.CancelLabel);
        if (confirmed && !_disposed)
            await DispatchEventAsync(confirm.SubmitActionId, null, "confirm", confirm.Payload);
    }

    private async Task OpenFormModalAsync(PluginFormSchema form, string submitActionId)
    {
        var values = await AwPluginSurfaceDialog.ShowFormModalAsync(form);
        if (values != null && !_disposed)
            await DispatchEventAsync(submitActionId, null, "form_submit", null, values);
    }

    private async Task OpenChildSurfaceAsync(PluginSurfaceV2Schema child)
    {
        try
        {
            if (_session == null || _invocation == null) return;
            var roots = _transientAuthorizedRoots.Count > 0 ? _transientAuthorizedRoots.ToArray() : null;
            var result = await AwPluginSurfaceDialog.ShowSurfaceModalAsync(
                _session, _invocation, child, ownsSession: false, _lifetime.Token, roots);
            if (result != null && !_disposed)
            {
                DirectoryChangedRequested?.Invoke(null);
                await DispatchEventAsync("refresh", null, "child_completed", null, silent: true);
            }
        }
        catch (Exception ex) when (!_disposed)
        {
            _statusText = ex.Message;
            RequestInvalidate();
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
            _showLoadingRing = false;
        }
        RequestInvalidate();
        if (!busy && !_disposed && _session != null && _pendingBroadcastRefresh && _workspaceVisible && _isMounted)
        {
            _pendingBroadcastRefresh = false;
            _ = DispatchEventAsync("refresh", null, "broadcast", null);
        }
    }

    private void RequestInvalidate()
    {
        if (_disposed || !_isMounted) return;
        if (Dispatcher.UIThread.CheckAccess()) Invalidate();
        else Dispatcher.UIThread.Post(() => { if (!_disposed && _isMounted) Invalidate(); });
    }

    private static string? SerializeRootNode(PluginUiV2Node? rootNode)
    {
        if (rootNode == null) return null;
        try { return JsonSerializer.Serialize(rootNode, PluginJsonContext.Default.PluginUiV2Node); }
        catch { return null; }
    }

    private static async Task CopyTextToClipboardAsync(string text)
    {
        if (App.Services?.GetService<IClipboardService>() is { } clipboard)
        {
            await clipboard.CopyTextAsync(text);
            return;
        }
        if (App.DesktopLifetime.MainWindow?.Clipboard is { } winClip)
            await winClip.SetTextAsync(text);
    }

    private static void OpenExternalUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            try { Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true }); } catch { }
        }
    }

    private static bool ShouldFillRoot(PluginUiV2Node? root)
    {
        if (root == null) return false;
        var type = (root.Type ?? string.Empty).ToLowerInvariant();
        if (type is "pane" or "split_pane" or "grid" or "dock" or "tabs" or "scroll" or "overlay")
            return true;
        if (root.Style?.FlexGrow is > 0)
            return true;
        if (root.Children != null)
        {
            foreach (var c in root.Children)
            {
                if (c.Style?.FlexGrow is > 0) return true;
                if (c.Props != null && c.Props.TryGetValue("flexGrow", out var fg) && fg.ValueKind == JsonValueKind.Number && fg.TryGetDouble(out var d) && d > 0)
                    return true;
            }
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loadingShowDelayTimer.Stop();
        _loadingShowDelayTimer.Dispose();
        _showLoadingRing = false;
        foreach (var sub in _footerSubscriptions) sub.Dispose();
        _footerSubscriptions.Clear();
        if (_coordinator != null)
        {
            _coordinator.SurfaceRefreshRequested -= OnCoordinatorSurfaceRefreshRequested;
            _coordinator = null;
        }
        _refreshTimer?.Stop();
        _refreshTimer?.Dispose();
        _refreshTimer = null;
        _pendingBroadcastRefresh = false;
        try { _lifetime.Cancel(); } catch { }
        _lifetime.Dispose();
        _renderer?.Dispose();
        _renderer = null;
        _renderedBody = null;
        if (_ownsSession && _session != null)
            _ = _session.DisposeAsync();
    }
}
