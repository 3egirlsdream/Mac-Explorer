using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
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
/// Reusable A2UI Surface host view. Embeds cleanly in either <see cref="PluginSurfaceDialog"/>
/// or as a full tab page inside <see cref="ExplorerWorkspaceView"/>.
/// Handles reactive DataModel patching, incremental event dispatch, nested modals, and lifecycle cleanup.
/// </summary>
public sealed class PluginSurfaceView : UserControl, IDisposable, IWorkspaceTabChangeAware
{
    private const int MaxOutboundDataModelBytes = 1024 * 1024;
    private const int WarningOutboundDataModelBytes = 256 * 1024;
    private readonly PluginSession _session;
    private readonly bool _ownsSession;
    private readonly PluginInvocation _invocation;
    private readonly string[]? _transientAuthorizedRoots;
    private readonly CancellationTokenSource _lifetime;
    private readonly bool _showEmbeddedHeader;
    private readonly PluginDataModel _dataModel;
    private readonly HashSet<string>? _sendDataKeys;

    private readonly TextBlock _titleText = new() { FontSize = 14, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _subtitleText = new() { Classes = { "settings-description" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _headerActions = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly ContentControl _bodyHost = new();
    private readonly ProgressBar _progressBar = new() { Minimum = 0, Maximum = 100, Height = 2.5, IsIndeterminate = true, IsVisible = false };
    private readonly TextBlock _statusText = new() { Classes = { "settings-description" }, FontSize = 11.5, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Border _footerBar;
    private readonly List<IDisposable> _footerSubscriptions = [];
    private IDisposable? _footerDotBrushSub;
    private readonly bool _hasWorkspaceFooter;

    private PluginSurfaceRenderer? _renderer;
    private PluginContributionCoordinator? _coordinator;
    private DispatcherTimer? _refreshTimer;
    private string _surfaceId;
    private bool _busy;
    private bool _disposed;
    private bool _pendingBroadcastRefresh;
    private bool _workspaceVisible = true;

    public string SurfaceId => _surfaceId;
    public string CurrentTitle { get; private set; }
    public string? CurrentIcon { get; private set; }
    public StackPanel HeaderActionsHost => _headerActions;
    internal bool HasPendingBroadcastRefresh => _pendingBroadcastRefresh;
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
    {
        _session = session;
        _ownsSession = ownsSession;
        _invocation = invocation;
        _transientAuthorizedRoots = transientAuthorizedRoots;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _showEmbeddedHeader = showEmbeddedHeader;
        _surfaceId = string.IsNullOrWhiteSpace(initial.SurfaceId) ? "main" : initial.SurfaceId;
        CurrentTitle = string.IsNullOrWhiteSpace(initial.Title) ? session.Manifest.Name : initial.Title;
        CurrentIcon = initial.Icon ?? session.Manifest.Icon;
        _dataModel = new PluginDataModel(initial.DataModel);
        _sendDataKeys = initial.SendDataKeys is { } keys
            ? new HashSet<string>(keys.Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.Ordinal)
            : null;

        Styles.Add(new DialogSettingsStyles());
        if (showEmbeddedHeader)
            this.Bind(BackgroundProperty, this.GetResourceObservable("WorkspaceContentBrush"));

        _hasWorkspaceFooter = !string.IsNullOrWhiteSpace(initial.FooterLeftKey) || !string.IsNullOrWhiteSpace(initial.FooterRightKey);
        if (_hasWorkspaceFooter)
        {
            _footerBar = BuildWorkspaceFooter(initial.FooterLeftKey, initial.FooterRightKey, initial.FooterToneKey);
        }
        else
        {
            _footerBar = new Border
            {
                Padding = new Thickness(12, 4),
                Child = new StackPanel { Spacing = 3, Children = { _progressBar, _statusText } }
            };
        }

        bool renderEmbeddedHeader = showEmbeddedHeader && !initial.HideHeader;
        var root = new Grid
        {
            RowDefinitions = renderEmbeddedHeader ? new RowDefinitions("Auto,*,Auto") : new RowDefinitions("*,Auto")
        };
        if (renderEmbeddedHeader)
        {
            var headerBar = BuildEmbeddedHeader();
            Grid.SetRow(headerBar, 0);
            Grid.SetRow(_bodyHost, 1);
            Grid.SetRow(_footerBar, 2);
            root.Children.Add(headerBar);
            root.Children.Add(_bodyHost);
            root.Children.Add(_footerBar);
        }
        else
        {
            Grid.SetRow(_bodyHost, 0);
            Grid.SetRow(_footerBar, 1);
            root.Children.Add(_bodyHost);
            root.Children.Add(_footerBar);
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

        if (initial.RefreshIntervalSeconds > 0)
        {
            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Clamp(initial.RefreshIntervalSeconds, 3, 300)) };
            _refreshTimer.Tick += (_, _) =>
            {
                if (!_disposed && !_busy && _workspaceVisible && IsEffectivelyVisible)
                    _ = DispatchEventAsync("refresh", null, "timer", null, silent: true);
            };
        }
    }

    private Control BuildEmbeddedHeader()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_titleText, 0);
        Grid.SetColumn(_subtitleText, 1);
        Grid.SetColumn(_headerActions, 2);
        grid.Children.Add(_titleText);
        grid.Children.Add(_subtitleText);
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
            if (visible) _refreshTimer.Start();
            else _refreshTimer.Stop();
        }
        if (visible && _pendingBroadcastRefresh && !_busy)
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
                _headerActions.Children.Add(btn);
            }
        }
        if (statusText != null)
            _statusText.Text = statusText;
        UpdateFooterVisibility();
        HeaderChanged?.Invoke(CurrentTitle, subtitle);
    }

    private void RebuildBody(PluginUiNode? rootNode)
    {
        _renderer?.Dispose();
        _renderer = null;
        if (rootNode == null)
        {
            _bodyHost.Content = null;
            return;
        }
        _renderer = new PluginSurfaceRenderer(
            _dataModel,
            path => ResolveDisplayImagePath(path),
            (actionId, nodeId, eventType, payload) => _ = DispatchEventAsync(actionId, nodeId, eventType, payload),
            active: !_disposed && _workspaceVisible && IsEffectivelyVisible);
        _bodyHost.Content = _renderer.Render(rootNode);
    }

    private string? ResolveDisplayImagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var resolved = _session.ResolveUiImagePath(path);
        if (resolved != null) return resolved;
        if (Path.IsPathFullyQualified(path) && File.Exists(path) &&
            _invocation.Files.Any(f => string.Equals(Path.GetFullPath(f.Path), Path.GetFullPath(path), StringComparison.Ordinal)))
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
        if (_disposed || _busy) return;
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
            var req = new PluginSurfaceEventRequest
            {
                Invocation = _invocation,
                SurfaceId = _surfaceId,
                ActionId = actionId,
                NodeId = nodeId,
                EventType = eventType,
                Payload = payload,
                DataModel = outboundDataModel,
                FormValues = formValues
            };
            var update = await _session.InvokeSurfaceEventAsync(
                req, _transientAuthorizedRoots, TimeSpan.FromSeconds(60), _lifetime.Token);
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

    private async Task ApplyUpdateAsync(PluginSurfaceUpdate update)
    {
        if (update.PatchData != null || update.RemoveDataKeys != null)
            _dataModel.ApplyPatch(update.PatchData, update.RemoveDataKeys);

        if (update.ReplaceRoot != null)
            RebuildBody(update.ReplaceRoot);

        if (update.Title != null || update.Subtitle != null || update.HeaderActions != null || update.StatusText != null)
            ApplyHeader(update.Title, update.Subtitle, update.HeaderActions, update.StatusText);

        if (update.HostActions is { Length: > 0 })
            await ExecuteHostActionsAsync(update.HostActions);

        if (update.Completed)
        {
            Completed?.Invoke(update.Result);
            return;
        }

        // Allow long-lived Tab surfaces (e.g. Image Compare export) to commit outputs without closing the tab.
        if (!update.Completed && update.Result is { } inlineResult)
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
        {
            _ = OpenConfirmModalAsync(confirm);
        }
        else if (update.FormModal is { } form && !string.IsNullOrWhiteSpace(update.FormModalSubmitActionId))
        {
            _ = OpenFormModalAsync(form, update.FormModalSubmitActionId);
        }
        else if (update.ChildSurface is { } child)
        {
            _ = OpenChildSurfaceAsync(child);
        }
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
                        NavigateSurfaceRequested?.Invoke(_session.Manifest.Id, act.Target, act.Payload);
                    break;
                case "open_plugin_settings":
                    if (topWindow != null && _session.Manifest.SettingsSchema is { } settingsSchema &&
                        App.Services?.GetService(typeof(PluginManager)) is PluginManager pm)
                    {
                        var saved = await PluginFormDialog.ShowPluginSettingsAsync(
                            topWindow, pm.Storage, _session.Manifest.Id, settingsSchema);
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
        if (_disposed || !string.Equals(pluginId, _session.Manifest.Id, StringComparison.Ordinal)) return;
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

    private async Task OpenChildSurfaceAsync(PluginSurfaceSchema child)
    {
        try
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            var dialog = new PluginSurfaceDialog(_session, _invocation, child, ownsSession: false, _lifetime.Token, _transientAuthorizedRoots);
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

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _progressBar.IsVisible = busy;
        UpdateFooterVisibility();
        if (!busy && !_disposed && _pendingBroadcastRefresh && _workspaceVisible && IsEffectivelyVisible)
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
            IsVisible = !string.IsNullOrWhiteSpace(toneKey)
        };

        void ApplyDotTone(string? tone)
        {
            _footerDotBrushSub?.Dispose();
            var brushKey = (tone ?? "success").ToLowerInvariant() switch
            {
                "danger" or "error" => "DangerBrush",
                "warning" => "WarningBrush",
                "accent" => "AccentBrush",
                "muted" or "neutral" => "TextMutedBrush",
                _ => "SuccessBrush"
            };
            _footerDotBrushSub = dot.Bind(Shape.FillProperty, dot.GetResourceObservable(brushKey));
            dot.IsVisible = !string.IsNullOrEmpty(tone);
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

        var rightStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { dot, rightTb }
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

        var outerGrid = new Grid();
        _progressBar.VerticalAlignment = VerticalAlignment.Top;
        _progressBar.Height = 2;
        outerGrid.Children.Add(grid);
        outerGrid.Children.Add(_progressBar);

        var bar = new Border
        {
            Height = 28,
            Padding = new Thickness(12, 0),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = outerGrid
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
        _footerBar.IsVisible = _progressBar.IsVisible || _statusText.IsVisible;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
        if (_ownsSession)
            _ = _session.DisposeAsync();
    }
}
