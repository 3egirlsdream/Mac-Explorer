using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;

namespace MacExplorer.Views.Dialogs;

/// <summary>
/// Interactive Server-Driven Declarative Panel Dialog for Wasm plugins.
/// Uses DialogWindow's native TitleBarContent for title/subtitle/actions, supports infinite scroll auto-load,
/// and preserves scroll position across incremental refreshes.
/// </summary>
public sealed class PluginPanelDialog : DialogWindow
{
    private readonly PluginSession _session;
    private readonly PluginInvocation _invocation;
    private readonly CancellationTokenSource _lifetime;

    private readonly TextBlock _titleText = new() { FontSize = 14, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _subtitleText = new() { Classes = { "settings-description" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _headerActions = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _panesHost = new() { ColumnSpacing = 14 };
    private readonly ProgressBar _progressBar = new() { Minimum = 0, Maximum = 100, Height = 3, IsIndeterminate = true, IsVisible = false };
    private readonly TextBlock _statusText = new() { Classes = { "settings-description" }, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _hintText = new() { Classes = { "settings-description" }, FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _footerPanel;

    private readonly List<Bitmap> _loadedBitmaps = [];
    private ScrollViewer? _leftScroll;
    private ScrollViewer? _rightScroll;
    private double _savedLeftScrollY;
    private double _savedRightScrollY;
    private PluginPanelSchema _current;
    private bool _busy;
    private bool _autoLoadTriggered;
    private bool _autoLoadBlockedAtBottom;
    private bool _restoringScroll;

    public PluginPanelDialog(PluginSession session, PluginInvocation invocation, PluginPanelSchema initial, CancellationToken token)
    {
        _session = session;
        _invocation = invocation;
        _current = initial;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);

        Title = string.IsNullOrWhiteSpace(initial.Title) ? session.Manifest.Name : initial.Title;
        Width = Math.Clamp(initial.Width > 0 ? initial.Width : 900, 520, 1180);
        Height = Math.Clamp(initial.Height > 0 ? initial.Height : 620, 420, 820);
        MinWidth = 520;
        MinHeight = 420;
        ShowTitleBarDivider = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Styles.Add(new DialogSettingsStyles());

        // Place title, subtitle and header action buttons right inside the native macOS TitleBar row.
        var titleBarGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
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

        _footerPanel = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { _progressBar, _statusText, _hintText }
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Margin = new Thickness(16, 4, 16, 14)
        };
        Grid.SetRow(_panesHost, 0);
        Grid.SetRow(_footerPanel, 1);
        root.Children.Add(_panesHost);
        root.Children.Add(_footerPanel);
        Content = root;

        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            DisposeBitmaps();
        };

        ApplySchema(initial, preserveScroll: false);
    }

    private void ApplySchema(PluginPanelSchema schema, bool preserveScroll, bool blockAutoLoadAtBottom = false)
    {
        if (preserveScroll)
        {
            if (_leftScroll != null) _savedLeftScrollY = _leftScroll.Offset.Y;
            if (_rightScroll != null) _savedRightScrollY = _rightScroll.Offset.Y;
        }
        else
        {
            _savedLeftScrollY = 0;
            _savedRightScrollY = 0;
        }

        _current = schema;
        _autoLoadTriggered = false;
        _autoLoadBlockedAtBottom = preserveScroll && blockAutoLoadAtBottom;

        Title = string.IsNullOrWhiteSpace(schema.Title) ? _session.Manifest.Name : schema.Title;
        _titleText.Text = Title;
        _subtitleText.Text = string.IsNullOrWhiteSpace(schema.Subtitle) ? "" : "·  " + schema.Subtitle;
        _subtitleText.IsVisible = !string.IsNullOrWhiteSpace(schema.Subtitle);

        _statusText.Text = schema.StatusText ?? "";
        _statusText.IsVisible = !string.IsNullOrWhiteSpace(schema.StatusText);
        _hintText.Text = schema.FooterHint ?? "";
        _hintText.IsVisible = !string.IsNullOrWhiteSpace(schema.FooterHint);
        UpdateFooterVisibility();

        _headerActions.Children.Clear();
        foreach (var act in schema.HeaderActions ?? [])
        {
            var btn = CreateActionButton(act, compact: true);
            WindowDecorationProperties.SetElementRole(btn, WindowDecorationsElementRole.User);
            _headerActions.Children.Add(btn);
        }

        DisposeBitmaps();
        _panesHost.Children.Clear();
        _panesHost.ColumnDefinitions.Clear();
        _leftScroll = null;
        _rightScroll = null;

        if (schema.LeftPane != null && schema.RightPane != null)
        {
            _panesHost.ColumnDefinitions.Add(new ColumnDefinition(1.25, GridUnitType.Star) { MinWidth = 340 });
            _panesHost.ColumnDefinitions.Add(new ColumnDefinition(1.0, GridUnitType.Star) { MinWidth = 260 });
            var (left, leftScroll) = BuildPane(schema.LeftPane);
            var (right, rightScroll) = BuildPane(schema.RightPane);
            _leftScroll = leftScroll;
            _rightScroll = rightScroll;
            Grid.SetColumn(left, 0);
            Grid.SetColumn(right, 1);
            _panesHost.Children.Add(left);
            _panesHost.Children.Add(right);
        }
        else if (schema.LeftPane != null || schema.RightPane != null)
        {
            _panesHost.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            var (only, onlyScroll) = BuildPane((schema.LeftPane ?? schema.RightPane)!);
            _leftScroll = onlyScroll;
            _panesHost.Children.Add(only);
        }

        if (preserveScroll)
        {
            var restoreLeft = _savedLeftScrollY;
            var restoreRight = _savedRightScrollY;
            Dispatcher.UIThread.Post(() =>
            {
                _restoringScroll = true;
                try
                {
                    if (_leftScroll != null && restoreLeft > 0)
                    {
                        var maxLeft = Math.Max(0, _leftScroll.Extent.Height - _leftScroll.Viewport.Height);
                        _leftScroll.Offset = new Vector(_leftScroll.Offset.X, Math.Min(restoreLeft, maxLeft));
                    }
                    if (_rightScroll != null && restoreRight > 0)
                    {
                        var maxRight = Math.Max(0, _rightScroll.Extent.Height - _rightScroll.Viewport.Height);
                        _rightScroll.Offset = new Vector(_rightScroll.Offset.X, Math.Min(restoreRight, maxRight));
                    }
                }
                finally
                {
                    _restoringScroll = false;
                }
            }, DispatcherPriority.Loaded);
        }

        if (schema.Completed && schema.Result != null)
        {
            Close(schema.Result);
            return;
        }

        if (schema.FormModal != null && !string.IsNullOrWhiteSpace(schema.FormModalSubmitActionId))
        {
            _ = OpenFormModalAsync(schema.FormModal, schema.FormModalSubmitActionId);
        }
    }

    private (Control Control, ScrollViewer Scroll) BuildPane(PluginPanelPane pane)
    {
        var outer = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), RowSpacing = 8 };
        outer.Children.Add(new TextBlock
        {
            Text = pane.Title,
            Classes = { "settings-section-title" },
            Margin = new Thickness(4, 0, 0, 0)
        });

        if (!string.IsNullOrWhiteSpace(pane.SearchActionId))
        {
            var searchGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            var input = new TextBox
            {
                PlaceholderText = pane.SearchPlaceholder ?? LocalizationText.Get("搜索…"),
                Text = pane.SearchQuery ?? "",
                Height = 30,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            var searchBtn = new AppButton
            {
                Content = LocalizationText.Get("搜索"),
                Classes = { "secondary", "compact" },
                IsEnabled = !_busy
            };
            var actionId = pane.SearchActionId;
            searchBtn.Click += (_, _) => _ = DispatchActionAsync(actionId, null, input.Text, null, preserveScroll: false);
            input.KeyDown += (_, e) => { if (e.Key == Key.Enter) _ = DispatchActionAsync(actionId, null, input.Text, null, preserveScroll: false); };
            Grid.SetColumn(input, 0);
            Grid.SetColumn(searchBtn, 1);
            searchGrid.Children.Add(input);
            searchGrid.Children.Add(searchBtn);
            Grid.SetRow(searchGrid, 1);
            outer.Children.Add(searchGrid);
        }

        var itemsStack = new StackPanel { Spacing = 8 };
        if (pane.Items is not { Length: > 0 })
        {
            if (!string.IsNullOrWhiteSpace(pane.EmptyText))
            {
                itemsStack.Children.Add(new TextBlock
                {
                    Text = pane.EmptyText,
                    Classes = { "settings-description" },
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(8, 12)
                });
            }
        }
        else
        {
            foreach (var card in pane.Items)
                itemsStack.Children.Add(BuildCard(card));
        }

        if (pane.FooterAction != null)
        {
            var footerBtn = new AppButton
            {
                Content = _autoLoadBlockedAtBottom
                    ? (string.IsNullOrWhiteSpace(pane.FooterAction.Label) ? LocalizationText.Get("重试") : pane.FooterAction.Label)
                    : LocalizationText.Get("继续滚动自动加载更多…"),
                Classes = { "ghost", "compact" },
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 2),
                IsEnabled = pane.FooterAction.Enabled && !_busy
            };
            var fa = pane.FooterAction;
            footerBtn.Click += (_, _) => _ = DispatchActionAsync(fa.Id, fa.Payload, null, null, preserveScroll: true, isAutoLoad: true);
            itemsStack.Children.Add(footerBtn);
        }

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = itemsStack
        };

        if (pane.FooterAction is { } footerAction)
        {
            scroll.ScrollChanged += (_, e) =>
            {
                if (_restoringScroll || _busy || _lifetime.IsCancellationRequested) return;
                if (scroll.Extent.Height <= scroll.Viewport.Height + 1) return;
                double remaining = scroll.Extent.Height - (scroll.Offset.Y + scroll.Viewport.Height);
                if (remaining > 140)
                {
                    _autoLoadTriggered = false;
                    _autoLoadBlockedAtBottom = false;
                    return;
                }
                if (_autoLoadTriggered || _autoLoadBlockedAtBottom) return;
                if (e.OffsetDelta.Y <= 0) return;
                if (remaining <= 96)
                {
                    _autoLoadTriggered = true;
                    _ = DispatchActionAsync(footerAction.Id, footerAction.Payload, null, null, preserveScroll: true, isAutoLoad: true);
                }
            };
        }

        var cardContainer = new Border
        {
            Classes = { "settings-group" },
            Padding = new Thickness(10),
            Child = scroll
        };
        Grid.SetRow(cardContainer, 2);
        outer.Children.Add(cardContainer);
        return (outer, scroll);
    }

    private Control BuildCard(PluginPanelCard card)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };

        if (!string.IsNullOrWhiteSpace(card.ImagePath))
        {
            var resolved = _session.ResolveUiImagePath(card.ImagePath);
            if (resolved != null)
            {
                try
                {
                    var bmp = new Bitmap(resolved);
                    _loadedBitmaps.Add(bmp);
                    double ratio = bmp.PixelSize.Height > 0 ? (double)bmp.PixelSize.Width / bmp.PixelSize.Height : 1.0;
                    bool isSquare = ratio >= 0.85 && ratio <= 1.15;
                    var thumb = new Border
                    {
                        Width = isSquare ? 44 : 64,
                        Height = isSquare ? 44 : 48,
                        CornerRadius = new CornerRadius(8),
                        ClipToBounds = true,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new Image { Source = bmp, Stretch = isSquare ? Stretch.Uniform : Stretch.UniformToFill }
                    };
                    Grid.SetColumn(thumb, 0);
                    row.Children.Add(thumb);
                }
                catch { /* ignore corrupt preview cover */ }
            }
        }

        var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true };
        var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        var titleBlock = new TextBlock
        {
            Text = card.Title,
            Classes = { "settings-label" },
            FontWeight = FontWeight.Medium,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(titleBlock, 0);
        titleRow.Children.Add(titleBlock);
        if (!string.IsNullOrWhiteSpace(card.Badge))
        {
            var badgeBlock = new TextBlock
            {
                Text = card.Badge,
                Classes = { "settings-description" },
                FontSize = 11,
                MaxWidth = 88,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(badgeBlock, 1);
            titleRow.Children.Add(badgeBlock);
        }
        textStack.Children.Add(titleRow);
        if (!string.IsNullOrWhiteSpace(card.Subtitle))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = card.Subtitle,
                Classes = { "settings-description" },
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2
            });
        }
        Grid.SetColumn(textStack, 1);
        row.Children.Add(textStack);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (card.SecondaryAction != null) actions.Children.Add(CreateActionButton(card.SecondaryAction, compact: true));
        if (card.PrimaryAction != null) actions.Children.Add(CreateActionButton(card.PrimaryAction, compact: true));
        Grid.SetColumn(actions, 2);
        row.Children.Add(actions);

        return new Border
        {
            Padding = new Thickness(10, 8),
            CornerRadius = new CornerRadius(8),
            Classes = { "settings-row" },
            Child = row
        };
    }

    private AppButton CreateActionButton(PluginUiAction action, bool compact)
    {
        var btn = new AppButton
        {
            Content = action.Label,
            IsEnabled = action.Enabled && !_busy
        };
        var style = (action.Style ?? "secondary").ToLowerInvariant();
        btn.Classes.Add(style is "primary" or "ghost" ? style : "secondary");
        if (compact) btn.Classes.Add("compact");
        btn.Click += (_, _) => _ = DispatchActionAsync(action.Id, action.Payload, null, null, preserveScroll: true);
        return btn;
    }

    private async Task OpenFormModalAsync(PluginFormSchema formSchema, string submitActionId)
    {
        var dialog = new PluginFormDialog(formSchema);
        var values = await dialog.ShowDialog<Dictionary<string, JsonElement>?>(this);
        if (values != null)
        {
            await DispatchActionAsync(submitActionId, null, null, values, preserveScroll: true);
        }
    }

    private async Task DispatchActionAsync(
        string actionId,
        Dictionary<string, JsonElement>? payload,
        string? searchQuery,
        Dictionary<string, JsonElement>? formValues,
        bool preserveScroll,
        bool isAutoLoad = false)
    {
        if (_busy || _lifetime.IsCancellationRequested) return;
        int prevLeftCount = _current.LeftPane?.Items?.Length ?? 0;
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
            int newLeftCount = next.LeftPane?.Items?.Length ?? 0;
            bool blockAtBottom = isAutoLoad && newLeftCount <= prevLeftCount;
            Dispatcher.UIThread.Post(() =>
            {
                SetBusy(false, null);
                ApplySchema(next, preserveScroll, blockAutoLoadAtBottom: blockAtBottom);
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

    private void SetBusy(bool busy, string? status)
    {
        _busy = busy;
        _progressBar.IsVisible = busy;
        if (status != null)
        {
            _statusText.Text = status;
            _statusText.IsVisible = true;
        }
        UpdateFooterVisibility();
    }

    private void UpdateFooterVisibility()
    {
        _footerPanel.IsVisible = _progressBar.IsVisible || _statusText.IsVisible || _hintText.IsVisible;
    }

    private void DisposeBitmaps()
    {
        foreach (var bmp in _loadedBitmaps)
        {
            try { bmp.Dispose(); } catch { }
        }
        _loadedBitmaps.Clear();
    }
}
