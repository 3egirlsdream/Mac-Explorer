using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Controls.PluginUi;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;

namespace MacExplorer.Views.Dialogs;

/// <summary>
/// Thin DialogWindow wrapper rendering legacy dual-pane <see cref="PluginPanelSchema"/> through
/// the unified A2UI v2 engine (`split_pane` + `repeat` + adaptive thumbnails + scroll `load_more`).
/// Preserves scroll position, auto-load guards, FormModal, Completed/Result, and HOST-BUG-03 FileName fidelity.
/// </summary>
public sealed class PluginPanelDialog : DialogWindow
{
    private readonly PluginSession _session;
    private readonly PluginInvocation _invocation;
    private readonly CancellationTokenSource _lifetime;
    private readonly PluginSurfaceView _surfaceView;
    private readonly TextBlock _titleText = new() { Classes = { "dialog-window-title" } };
    private readonly TextBlock _subtitleText = new() { Classes = { "settings-description" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _headerActions = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };

    private PluginPanelSchema _current;
    private bool _busy;
    private bool _autoLoadBlockedAtBottom;
    private bool _closed;

    public PluginPanelDialog(PluginSession session, PluginInvocation invocation, PluginPanelSchema initial, CancellationToken token)
    {
        _session = session;
        _invocation = invocation;
        _current = initial;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);

        var surface = PluginPanelSurfaceAdapter.BuildSurface(initial, session.Manifest.Name);

        Resources["TitleBarBackgroundBrush"] = Brushes.Transparent;
        Title = surface.Title;
        Width = surface.Width;
        Height = surface.Height;
        MinWidth = 520;
        MinHeight = 420;
        CanResize = true;
        ShowTitleBarDivider = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Styles.Add(new DialogSettingsStyles());

        _titleText.Text = Title;
        _subtitleText.Text = string.IsNullOrWhiteSpace(initial.Subtitle) ? "" : "·  " + initial.Subtitle;
        _subtitleText.IsVisible = !string.IsNullOrWhiteSpace(initial.Subtitle);

        var titleBarGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = OperatingSystem.IsWindows() ? new Thickness(8, 0, 8, 0) : new Thickness(0, 0, 8, 0)
        };
        var titleStack = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        Grid.SetColumn(_titleText, 0);
        Grid.SetColumn(_subtitleText, 1);
        titleStack.Children.Add(_titleText);
        titleStack.Children.Add(_subtitleText);
        WindowDecorationProperties.SetElementRole(_headerActions, WindowDecorationsElementRole.User);
        Grid.SetColumn(titleStack, 0);
        Grid.SetColumn(_headerActions, 1);
        titleBarGrid.Children.Add(titleStack);
        titleBarGrid.Children.Add(_headerActions);
        TitleBarContent = titleBarGrid;

        _surfaceView = PluginSurfaceView.CreateLocal(
            surface,
            HandlePanelEventAsync,
            path => _session.ResolveUiImagePath(path),
            _lifetime.Token,
            allowNetworkImages: _session.AllowsNetworkImages);

        Content = new Border
        {
            Padding = new Thickness(16, 12, 16, 14),
            Child = _surfaceView
        };

        Closed += (_, _) =>
        {
            _closed = true;
            _lifetime.Cancel();
            _surfaceView.Dispose();
            _lifetime.Dispose();
        };

        RebuildHeaderActions(initial.HeaderActions);
        if (initial.FormModal != null && !string.IsNullOrWhiteSpace(initial.FormModalSubmitActionId))
            _ = OpenFormModalAsync(initial.FormModal, initial.FormModalSubmitActionId);
    }

    private void RebuildHeaderActions(PluginUiAction[]? actions)
    {
        _headerActions.Children.Clear();
        foreach (var act in actions ?? [])
        {
            var btn = new AppButton
            {
                Content = act.Label,
                IsEnabled = act.Enabled && !_busy
            };
            var style = (act.Style ?? "secondary").ToLowerInvariant();
            btn.Classes.Add(style is "primary" or "ghost" ? style : "secondary");
            btn.Classes.Add("compact");
            WindowDecorationProperties.SetElementRole(btn, WindowDecorationsElementRole.User);
            var captured = act;
            btn.Click += (_, _) => _ = DispatchActionAsync(captured.Id, captured.Payload, null, null, preserveScroll: true);
            _headerActions.Children.Add(btn);
        }
    }

    private Task HandlePanelEventAsync(string actionId, string? nodeId, string eventType, Dictionary<string, JsonElement>? payload)
    {
        if (actionId.StartsWith(PluginPanelSurfaceAdapter.LeftSearchActionPrefix, StringComparison.Ordinal))
        {
            var realAction = actionId[PluginPanelSurfaceAdapter.LeftSearchActionPrefix.Length..];
            var query = _surfaceView.DataModel.Get("__panel_left_query")?.GetString() ?? "";
            return DispatchActionAsync(realAction, null, query, null, preserveScroll: false);
        }
        if (actionId.StartsWith(PluginPanelSurfaceAdapter.RightSearchActionPrefix, StringComparison.Ordinal))
        {
            var realAction = actionId[PluginPanelSurfaceAdapter.RightSearchActionPrefix.Length..];
            var query = _surfaceView.DataModel.Get("__panel_right_query")?.GetString() ?? "";
            return DispatchActionAsync(realAction, null, query, null, preserveScroll: false);
        }
        if (actionId.StartsWith(PluginPanelSurfaceAdapter.LoadMoreActionPrefix, StringComparison.Ordinal))
        {
            var side = actionId[PluginPanelSurfaceAdapter.LoadMoreActionPrefix.Length..];
            var pane = side == "right" ? _current.RightPane : _current.LeftPane;
            if (pane?.FooterAction is { Enabled: true } fa)
                return DispatchActionAsync(fa.Id, fa.Payload, null, null, preserveScroll: true, isAutoLoad: true);
            return Task.CompletedTask;
        }
        if (actionId.StartsWith(PluginPanelSurfaceAdapter.CardActionPrefix, StringComparison.Ordinal))
        {
            var which = actionId[PluginPanelSurfaceAdapter.CardActionPrefix.Length..];
            var itemId = payload != null && payload.TryGetValue("itemId", out var idEl) ? idEl.GetString() : null;
            var card = FindCardById(itemId);
            var act = which == "secondary" ? card?.SecondaryAction : card?.PrimaryAction;
            if (act is { Enabled: true })
                return DispatchActionAsync(act.Id, act.Payload, null, null, preserveScroll: true);
            return Task.CompletedTask;
        }
        return DispatchActionAsync(actionId, payload, null, null, preserveScroll: true);
    }

    private PluginPanelCard? FindCardById(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        return _current.LeftPane?.Items?.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal))
            ?? _current.RightPane?.Items?.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
    }

    private async Task OpenFormModalAsync(PluginFormSchema formSchema, string submitActionId)
    {
        var dialog = new PluginFormDialog(formSchema);
        var values = await dialog.ShowDialog<Dictionary<string, JsonElement>?>(this);
        if (values != null && !_closed)
            await DispatchActionAsync(submitActionId, null, null, values, preserveScroll: true);
    }

    private async Task DispatchActionAsync(
        string actionId,
        Dictionary<string, JsonElement>? payload,
        string? searchQuery,
        Dictionary<string, JsonElement>? formValues,
        bool preserveScroll,
        bool isAutoLoad = false)
    {
        if (_busy || _closed || _lifetime.IsCancellationRequested) return;
        if (isAutoLoad && _autoLoadBlockedAtBottom) return;

        int prevLeftCount = _current.LeftPane?.Items?.Length ?? 0;
        int prevRightCount = _current.RightPane?.Items?.Length ?? 0;
        double savedLeftY = GetScrollY("__panel_left_scroll");
        double savedRightY = GetScrollY("__panel_right_scroll");

        SetBusy(true, LocalizationText.Get("正在加载…"));
        try
        {
            var req = new PluginPanelActionRequest
            {
                Invocation = _invocation,
                ActionId = actionId,
                Payload = payload,
                SearchQuery = searchQuery,
                FormValues = formValues
            };
            var timeout = TimeSpan.FromSeconds(120 + 30 * Math.Max(0, _invocation.Files.Length - 1));
            var next = await _session.InvokeUiActionAsync(req, timeout, _lifetime.Token);
            if (_closed) return;

            int newLeftCount = next.LeftPane?.Items?.Length ?? 0;
            int newRightCount = next.RightPane?.Items?.Length ?? 0;
            _autoLoadBlockedAtBottom = isAutoLoad && newLeftCount <= prevLeftCount && newRightCount <= prevRightCount;

            Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                SetBusy(false, null);
                ApplySchema(next, preserveScroll, savedLeftY, savedRightY);
            });
        }
        catch (OperationCanceledException)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (isAutoLoad) _autoLoadBlockedAtBottom = true;
                SetBusy(false, LocalizationText.Get("已取消"));
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (isAutoLoad) _autoLoadBlockedAtBottom = true;
                SetBusy(false, ex.Message);
            });
        }
    }

    private void ApplySchema(PluginPanelSchema next, bool preserveScroll, double savedLeftY, double savedRightY)
    {
        _current = next;
        Title = string.IsNullOrWhiteSpace(next.Title) ? _session.Manifest.Name : next.Title;
        _titleText.Text = Title;
        _subtitleText.Text = string.IsNullOrWhiteSpace(next.Subtitle) ? "" : "·  " + next.Subtitle;
        _subtitleText.IsVisible = !string.IsNullOrWhiteSpace(next.Subtitle);
        RebuildHeaderActions(next.HeaderActions);

        var dmPatch = PluginPanelSurfaceAdapter.BuildDataModel(next, busy: false);
        _surfaceView.DataModel.ApplyPatch(dmPatch);

        if (preserveScroll)
        {
            Dispatcher.UIThread.Post(() =>
            {
                RestoreScrollY("__panel_left_scroll", savedLeftY);
                RestoreScrollY("__panel_right_scroll", savedRightY);
            }, DispatcherPriority.Loaded);
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                RestoreScrollY("__panel_left_scroll", 0);
                RestoreScrollY("__panel_right_scroll", 0);
            }, DispatcherPriority.Loaded);
        }

        if (next.Completed && next.Result != null)
        {
            Close(next.Result);
            return;
        }

        if (next.FormModal != null && !string.IsNullOrWhiteSpace(next.FormModalSubmitActionId))
            _ = OpenFormModalAsync(next.FormModal, next.FormModalSubmitActionId);
    }

    private double GetScrollY(string scrollNodeId)
        => _surfaceView.Renderer?.Registry.TryGet(scrollNodeId, out var entry) == true && entry?.Control is ScrollViewer sv
            ? sv.Offset.Y
            : 0;

    private void RestoreScrollY(string scrollNodeId, double y)
    {
        if (_surfaceView.Renderer?.Registry.TryGet(scrollNodeId, out var entry) == true && entry?.Control is ScrollViewer sv)
        {
            var maxY = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
            sv.Offset = new Vector(sv.Offset.X, Math.Clamp(y, 0, maxY));
        }
    }

    private void SetBusy(bool busy, string? status)
    {
        _busy = busy;
        _surfaceView.DataModel.TrySetBool("__panel_busy", busy);
        if (status != null)
            _surfaceView.DataModel.TrySetString("__panel_status", status);
        RebuildHeaderActions(_current.HeaderActions);
    }
}
