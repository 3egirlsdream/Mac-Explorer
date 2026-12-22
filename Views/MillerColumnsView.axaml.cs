using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class MillerColumnsView : UserControl
{
    public const double DefaultColumnWidth = 240;
    public const double MinColumnWidth = 160;
    public const double MaxColumnWidth = 520;
    public const double MinDetailPaneWidth = 320;
    private const string ColumnWidthSettingKey = "column_view_width";
    private const int SpringLoadDelayMs = 600;

    internal sealed class ColumnSlot
    {
        public required Border Root { get; init; }
        public required ScrollViewer VerticalScroll { get; init; }
        public required FastColumnList List { get; init; }
        public required StackPanel StatusOverlay { get; init; }
        public required TextBlock StatusTitle { get; init; }
        public required TextBlock StatusHint { get; init; }
        public required AppButton RetryButton { get; init; }
        public required Canvas RenameOverlay { get; init; }
        public required Border ResizeHandle { get; init; }
        public int ColumnIndex { get; set; }
        public string DirectoryPath { get; set; } = string.Empty;
    }

    private readonly List<ColumnSlot> _slots = [];
    private readonly Dictionary<string, double> _customColumnWidths = new(StringComparer.Ordinal);
    private readonly FastFileListImages _images = new();
    private readonly PortfolioHoverController _portfolioHover = new();
    private InfoPanelView? _inlineInfoPanel;
    private double _defaultColumnWidth = DefaultColumnWidth;
    private int _activeColumnIndex;
    private int _previousColumnCount;
    private bool _wasInlineDetailVisible;
    private bool _visibleImagesQueued;
    private TopLevel? _topLevel;

    private ColumnSlot? _resizingSlot;
    private double _resizeStartX;
    private double _resizeStartWidth;
    private bool _resizeAllColumns;

    private CancellationTokenSource? _springLoadCts;
    private string? _springLoadPath;

    public Func<FileSystemEntry, bool>? CanExpandEntry { get; set; }

    internal FastFileListImages Images => _images;
    internal Func<FileSystemEntry, int, CancellationToken, Task<ThumbnailResult?>>? FolderCoverProvider
    {
        get => _images.FolderCoverProvider;
        set { _images.FolderCoverProvider = value; InvalidateColumnIcons(); }
    }
    internal Func<FileSystemEntry, int, CancellationToken, Task<IReadOnlyList<FrostedFolderCard>?>>? PortfolioCardsProvider
    {
        get => _portfolioHover.CardsProvider;
        set { _portfolioHover.CardsProvider = value; _portfolioHover.Reset(); InvalidateColumnIcons(); }
    }
    private bool LoadFolderCovers => FolderPhotoCoverStyles.IsPortfolio(FolderIconStyle) && FolderCoverProvider != null;
    internal int ColumnCount => _slots.Count;
    internal bool IsInlineDetailVisible => InlineDetailHost.IsVisible;
    internal InfoPanelView? InlineInfoPanel => _inlineInfoPanel;
    internal void SetWorkspaceVisible(bool visible)
    {
        _images.SetWorkspaceVisible(visible);
        if (visible)
        {
            ScheduleVisibleImagesUpdate();
            foreach (var slot in _slots)
                slot.List.InvalidateVisual();
        }
    }

    internal FolderPhotoCoverStyle FolderIconStyle
    {
        get => _images.FolderStyle;
        set
        {
            if (_images.FolderStyle == value) return;
            _images.FolderStyle = value;
            _portfolioHover.Reset();
            InvalidateColumnIcons();
        }
    }

    public event Action<int, FileSystemEntry, PointerPressedEventArgs>? EntryPointerPressed;
    public event Action<int, FileSystemEntry>? EntryDoubleClicked;
    public event Action<int, PointerPressedEventArgs>? ColumnBlankPressed;
    public event Action<int, PointerEventArgs>? EntryPointerMoved;
    public event Action<int, PointerReleasedEventArgs>? EntryPointerReleased;
    public event Action<int>? ColumnRetryRequested;
    public event Action<int, FileSystemEntry>? SpringLoadRequested;
    public event Action? ColumnViewportChanged;

    public MillerColumnsView()
    {
        InitializeComponent();
        RestoreDefaultColumnWidth();
        ColumnsScrollViewer.SizeChanged += (_, _) => UpdateInlineDetailWidth();
        AttachedToVisualTree += (_, _) =>
        {
            _topLevel = TopLevel.GetTopLevel(this);
            SvgIconCache.FolderStyleChanged += OnFolderStyleChanged;
            UpdateInlineDetailWidth();
            ScheduleVisibleImagesUpdate();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _topLevel = null;
            SvgIconCache.FolderStyleChanged -= OnFolderStyleChanged;
            CancelSpringLoad();
        };
    }

    private void OnFolderStyleChanged()
    {
        Dispatcher.UIThread.Post(InvalidateColumnIcons, DispatcherPriority.Render);
    }

    internal void InvalidateColumnIcons()
    {
        _portfolioHover.Reset();
        _images.InvalidateFolderCovers();
        foreach (var slot in _slots)
            slot.List.InvalidateIcons();
        ScheduleVisibleImagesUpdate();
    }

    private void ScheduleVisibleImagesUpdate()
    {
        if (_visibleImagesQueued) return;
        _visibleImagesQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _visibleImagesQueued = false;
            if (!IsEffectivelyVisible || !_images.IsWorkspaceVisible || _slots.Count == 0) return;
            var allVisible = new List<FileSystemEntry>();
            for (var i = 0; i < _slots.Count; i++)
            {
                var visible = _slots[i].List.CollectVisibleEntries();
                if (visible.Count > 0) allVisible.AddRange(visible);
            }
            var pixels = FileThumbnailSizing.GetPixelSize(FastColumnList.IconSize, _topLevel?.RenderScaling ?? 1);
            _images.UpdateVisible(allVisible, pixels, 48, folderCoversEnabled: LoadFolderCovers, reuseSizes: false);
        }, DispatcherPriority.Background);
    }

    private void RestoreDefaultColumnWidth()
    {
        var saved = App.Services?.GetService<ISettingsService>()?.Get(ColumnWidthSettingKey, DefaultColumnWidth)
            ?? DefaultColumnWidth;
        _defaultColumnWidth = Math.Clamp(saved, MinColumnWidth, MaxColumnWidth);
    }

    private void PersistDefaultColumnWidth()
    {
        App.Services?.GetService<ISettingsService>()?.Set(ColumnWidthSettingKey, _defaultColumnWidth);
    }

    public void SyncColumns(IReadOnlyList<MillerColumnState> columns, int activeColumnIndex)
    {
        _activeColumnIndex = Math.Clamp(activeColumnIndex, 0, Math.Max(0, columns.Count - 1));
        var countGrew = columns.Count > _previousColumnCount;
        _previousColumnCount = columns.Count;

        while (_slots.Count > columns.Count)
        {
            var last = _slots[^1];
            last.List.DetachImages();
            ColumnsPanel.Children.Remove(last.Root);
            _slots.RemoveAt(_slots.Count - 1);
        }

        while (_slots.Count < columns.Count)
        {
            var slot = CreateColumnSlot(_slots.Count);
            _slots.Add(slot);
            // Insert before trailing InlineDetailHost so detail pane always stays rightmost.
            var insertIndex = Math.Max(0, ColumnsPanel.Children.Count - 1);
            ColumnsPanel.Children.Insert(insertIndex, slot.Root);
        }

        for (var i = 0; i < columns.Count; i++)
        {
            var state = columns[i];
            var slot = _slots[i];
            var pathChanged = !string.Equals(slot.DirectoryPath, state.DirectoryPath, StringComparison.Ordinal);
            slot.ColumnIndex = i;
            slot.DirectoryPath = state.DirectoryPath;
            slot.List.ColumnIndex = i;
            slot.List.CanExpandEntry = CanExpandEntry;
            slot.List.IsActiveColumn = i == _activeColumnIndex;
            slot.List.ExpandedChildPath = state.ExpandedChildPath;
            slot.List.IsLoading = state.IsLoading;
            slot.List.SetRows(state.Entries);
            slot.Root.Width = GetWidthForColumn(state.DirectoryPath);
            AutomationProperties.SetName(slot.List, string.IsNullOrEmpty(state.DirectoryPath)
                ? LocalizationText.Get("file_list.column_view")
                : Path.GetFileName(state.DirectoryPath.TrimEnd('/')) is { Length: > 0 } name ? name : state.DirectoryPath);

            if (pathChanged)
                slot.VerticalScroll.Offset = Vector.Zero;

            UpdateColumnStatusOverlay(slot, state);
            slot.List.InvalidateVisual();
        }

        UpdateInlineDetailWidth();
        ScheduleVisibleImagesUpdate();

        if (countGrew && columns.Count > 0)
            Dispatcher.UIThread.Post(() => BringColumnIntoView(columns.Count - 1), DispatcherPriority.Loaded);
    }

    public void SyncInlineDetail(FileListViewModel? viewModel, bool visible)
    {
        var shouldShow = visible && viewModel != null && _slots.Count > 0;
        if (shouldShow)
        {
            if (_inlineInfoPanel == null)
            {
                _inlineInfoPanel = new InfoPanelView();
                _inlineInfoPanel.ConfigureForColumnView();
                InlineDetailHost.Child = _inlineInfoPanel;
            }
            if (!ReferenceEquals(_inlineInfoPanel.DataContext, viewModel))
                _inlineInfoPanel.DataContext = viewModel;
        }
        else if (_inlineInfoPanel != null && viewModel == null)
        {
            _inlineInfoPanel.DataContext = null;
        }

        var becameVisible = shouldShow && !_wasInlineDetailVisible;
        _wasInlineDetailVisible = shouldShow;
        InlineDetailHost.IsVisible = shouldShow;
        UpdateInlineDetailWidth();

        if (becameVisible)
            Dispatcher.UIThread.Post(BringDetailPaneIntoView, DispatcherPriority.Loaded);
    }

    private void UpdateInlineDetailWidth()
    {
        if (!InlineDetailHost.IsVisible) return;
        var viewportWidth = ColumnsScrollViewer.Viewport.Width > 0
            ? ColumnsScrollViewer.Viewport.Width
            : Bounds.Width;
        double columnsWidth = 0;
        for (var i = 0; i < _slots.Count; i++)
            columnsWidth += _slots[i].Root.Width;

        var remaining = viewportWidth - columnsWidth;
        InlineDetailHost.Width = Math.Max(MinDetailPaneWidth, double.IsFinite(remaining) ? remaining : MinDetailPaneWidth);
    }

    public void BringDetailPaneIntoView()
    {
        if (!InlineDetailHost.IsVisible) return;
        UpdateInlineDetailWidth();
        var viewportWidth = ColumnsScrollViewer.Viewport.Width;
        if (viewportWidth <= 0) return;

        double left = 0;
        for (var i = 0; i < _slots.Count; i++)
            left += _slots[i].Root.Width;
        var right = left + InlineDetailHost.Width;
        var currentX = ColumnsScrollViewer.Offset.X;
        if (right > currentX + viewportWidth)
        {
            var maxScroll = Math.Max(0, right - viewportWidth);
            ColumnsScrollViewer.Offset = new Vector(maxScroll, 0);
        }
    }

    public void RefreshVisuals()
    {
        foreach (var slot in _slots)
            slot.List.InvalidateVisual();
    }

    public FastColumnList? GetColumnList(int columnIndex)
        => columnIndex >= 0 && columnIndex < _slots.Count ? _slots[columnIndex].List : null;

    internal ColumnSlot? GetColumnSlot(int columnIndex)
        => columnIndex >= 0 && columnIndex < _slots.Count ? _slots[columnIndex] : null;

    public bool FocusColumn(int columnIndex, bool scrollIntoView = true)
    {
        if (columnIndex < 0 || columnIndex >= _slots.Count) return false;
        if (scrollIntoView) BringColumnIntoView(columnIndex);
        return _slots[columnIndex].List.Focus();
    }

    public void BringColumnIntoView(int columnIndex)
    {
        if (columnIndex < 0 || columnIndex >= _slots.Count) return;
        var viewportWidth = ColumnsScrollViewer.Viewport.Width;
        if (viewportWidth <= 0) return;

        double left = 0;
        for (var i = 0; i < columnIndex; i++)
            left += _slots[i].Root.Width;
        var right = left + _slots[columnIndex].Root.Width;

        var currentX = ColumnsScrollViewer.Offset.X;
        double targetX = currentX;
        if (right > currentX + viewportWidth)
            targetX = right - viewportWidth + (columnIndex < _slots.Count - 1 ? 16 : 0);
        else if (left < currentX)
            targetX = left;

        var maxScroll = Math.Max(0, ColumnsScrollViewer.Extent.Width - viewportWidth);
        targetX = Math.Clamp(targetX, 0, maxScroll);
        if (Math.Abs(targetX - currentX) > 0.5)
            ColumnsScrollViewer.Offset = new Vector(targetX, 0);
    }

    public (int ColumnIndex, FileSystemEntry? Entry, string? DirectoryPath) HitTestDropTarget(DragEventArgs e)
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            var posInRoot = e.GetPosition(slot.Root);
            if (posInRoot.X < 0 || posInRoot.Y < 0 || posInRoot.X > slot.Root.Bounds.Width || posInRoot.Y > slot.Root.Bounds.Height)
                continue;
            var posInList = e.GetPosition(slot.List);
            var entry = slot.List.EntryAt(posInList);
            return (i, entry, slot.DirectoryPath);
        }
        return (-1, null, null);
    }

    internal (int ColumnIndex, FileSystemEntry? Entry, FastColumnList? List) HitTestColumn(PointerEventArgs e)
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            var posInRoot = e.GetPosition(slot.Root);
            if (posInRoot.X < 0 || posInRoot.Y < 0 || posInRoot.X > slot.Root.Bounds.Width || posInRoot.Y > slot.Root.Bounds.Height)
                continue;
            var posInList = e.GetPosition(slot.List);
            return (i, slot.List.EntryAt(posInList), slot.List);
        }
        return (-1, null, null);
    }

    public void SetDropTargetHighlight(int columnIndex, FileSystemEntry? folder)
    {
        for (var i = 0; i < _slots.Count; i++)
            _slots[i].List.DropTargetPath = i == columnIndex && folder != null ? folder.FullPath : null;

        if (columnIndex >= 0 && folder != null && (CanExpandEntry?.Invoke(folder) ?? folder.IsFolder))
            ScheduleSpringLoad(columnIndex, folder);
        else
            CancelSpringLoad();
    }

    public void ClearDropTargetHighlight()
    {
        CancelSpringLoad();
        foreach (var slot in _slots)
            slot.List.DropTargetPath = null;
    }

    public void SetEditingPath(string? path)
    {
        foreach (var slot in _slots)
            slot.List.EditingPath = path;
    }

    public void ReleaseResources()
    {
        CancelSpringLoad();
        _portfolioHover.Reset();
        foreach (var slot in _slots)
        {
            slot.List.DetachImages();
            ColumnsPanel.Children.Remove(slot.Root);
        }
        _slots.Clear();
        _previousColumnCount = 0;
        _wasInlineDetailVisible = false;
        InlineDetailHost.IsVisible = false;
        if (_inlineInfoPanel != null)
        {
            _ = _inlineInfoPanel.CancelAndReleaseLivePreviewAsync();
            _inlineInfoPanel.DataContext = null;
        }
        _images.Clear();
    }

    private double GetWidthForColumn(string directoryPath)
        => !string.IsNullOrEmpty(directoryPath) && _customColumnWidths.TryGetValue(directoryPath, out var width)
            ? width
            : _defaultColumnWidth;

    private ColumnSlot CreateColumnSlot(int index)
    {
        var list = new FastColumnList
        {
            ColumnIndex = index,
            CanExpandEntry = CanExpandEntry,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        list.AttachImages(_images);
        list.AttachPortfolioHover(_portfolioHover);

        var verticalScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = list
        };

        var statusTitle = new TextBlock { Classes = { "miller-column-status" } };
        var statusHint = new TextBlock
        {
            Classes = { "miller-column-status" },
            Opacity = 0.85,
            IsVisible = false
        };
        var retryButton = new AppButton
        {
            Content = LocalizationText.Get("ui.093"),
            Classes = { "secondary", "compact" },
            HorizontalAlignment = HorizontalAlignment.Center,
            IsVisible = false
        };
        var statusOverlay = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            Children = { statusTitle, statusHint, retryButton }
        };

        var renameOverlay = new Canvas { ZIndex = 90 };

        var resizeHandle = new Border
        {
            Classes = { "miller-column-resize-handle" },
            ZIndex = 95
        };

        var grid = new Grid();
        grid.Children.Add(verticalScroll);
        grid.Children.Add(statusOverlay);
        grid.Children.Add(renameOverlay);
        grid.Children.Add(resizeHandle);

        var root = new Border
        {
            Classes = { "miller-column-pane" },
            Width = _defaultColumnWidth,
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = grid
        };

        var slot = new ColumnSlot
        {
            Root = root,
            VerticalScroll = verticalScroll,
            List = list,
            StatusOverlay = statusOverlay,
            StatusTitle = statusTitle,
            StatusHint = statusHint,
            RetryButton = retryButton,
            RenameOverlay = renameOverlay,
            ResizeHandle = resizeHandle,
            ColumnIndex = index
        };

        retryButton.Click += (_, _) => ColumnRetryRequested?.Invoke(slot.ColumnIndex);
        list.ViewportChanged += () => ColumnViewportChanged?.Invoke();
        list.VisibleEntriesChanged += ScheduleVisibleImagesUpdate;

        list.PointerPressed += (_, e) =>
        {
            var pos = e.GetPosition(list);
            var entry = list.EntryAt(pos);
            if (entry != null)
            {
                if (e.ClickCount == 2 && e.GetCurrentPoint(list).Properties.IsLeftButtonPressed)
                {
                    EntryDoubleClicked?.Invoke(slot.ColumnIndex, entry);
                    e.Handled = true;
                    return;
                }
                EntryPointerPressed?.Invoke(slot.ColumnIndex, entry, e);
            }
            else
            {
                ColumnBlankPressed?.Invoke(slot.ColumnIndex, e);
            }
        };
        list.PointerMoved += (_, e) => EntryPointerMoved?.Invoke(slot.ColumnIndex, e);
        list.PointerReleased += (_, e) => EntryPointerReleased?.Invoke(slot.ColumnIndex, e);

        grid.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.Handled) return;
            var source = e.Source as Visual;
            if (ReferenceEquals(source, list) || ReferenceEquals(source, resizeHandle)) return;
            if (source is ScrollBar || source?.FindAncestorOfType<ScrollBar>() != null) return;
            if (source is Button || source?.FindAncestorOfType<Button>() != null) return;
            if (source is TextBox || source?.FindAncestorOfType<TextBox>() != null) return;
            ColumnBlankPressed?.Invoke(slot.ColumnIndex, e);
        }, RoutingStrategies.Bubble);

        WireResizeHandle(slot);
        return slot;
    }

    private void WireResizeHandle(ColumnSlot slot)
    {
        var handle = slot.ResizeHandle;
        handle.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            _resizingSlot = slot;
            _resizeStartX = e.GetPosition(this).X;
            _resizeStartWidth = slot.Root.Width;
            _resizeAllColumns = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            e.Pointer.Capture(handle);
            e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (!ReferenceEquals(_resizingSlot, slot)) return;
            var delta = e.GetPosition(this).X - _resizeStartX;
            var nextWidth = Math.Round(Math.Clamp(_resizeStartWidth + delta, MinColumnWidth, MaxColumnWidth));
            if (_resizeAllColumns)
            {
                _defaultColumnWidth = nextWidth;
                _customColumnWidths.Clear();
                foreach (var item in _slots)
                    item.Root.Width = nextWidth;
            }
            else
            {
                slot.Root.Width = nextWidth;
                if (!string.IsNullOrEmpty(slot.DirectoryPath))
                    _customColumnWidths[slot.DirectoryPath] = nextWidth;
            }
            UpdateInlineDetailWidth();
            e.Handled = true;
        };
        handle.PointerReleased += (_, e) =>
        {
            if (!ReferenceEquals(_resizingSlot, slot)) return;
            FinishResize(handle, e.Pointer);
            e.Handled = true;
        };
        handle.PointerCaptureLost += (_, _) =>
        {
            if (!ReferenceEquals(_resizingSlot, slot)) return;
            if (_resizeAllColumns) PersistDefaultColumnWidth();
            _resizingSlot = null;
            _resizeAllColumns = false;
        };
        handle.DoubleTapped += (_, e) =>
        {
            var ideal = slot.List.MeasureIdealColumnWidth(MinColumnWidth, MaxColumnWidth);
            slot.Root.Width = ideal;
            if (!string.IsNullOrEmpty(slot.DirectoryPath))
                _customColumnWidths[slot.DirectoryPath] = ideal;
            UpdateInlineDetailWidth();
            e.Handled = true;
        };
    }

    private void FinishResize(Border handle, IPointer pointer)
    {
        if (Equals(pointer.Captured, handle)) pointer.Capture(null);
        if (_resizeAllColumns) PersistDefaultColumnWidth();
        _resizingSlot = null;
        _resizeAllColumns = false;
    }

    private static void UpdateColumnStatusOverlay(ColumnSlot slot, MillerColumnState state)
    {
        if (state.IsLoading)
        {
            slot.StatusOverlay.IsVisible = false;
            return;
        }
        if (state.HasError)
        {
            slot.StatusTitle.Text = LocalizationText.Get("无法读取此位置");
            slot.StatusHint.Text = state.ErrorMessage ?? string.Empty;
            slot.StatusHint.IsVisible = !string.IsNullOrWhiteSpace(state.ErrorMessage);
            slot.RetryButton.IsVisible = !state.IsRoot;
            slot.StatusOverlay.IsVisible = true;
            return;
        }
        if (state.Entries.Count == 0)
        {
            slot.StatusTitle.Text = LocalizationText.Get("此文件夹为空");
            slot.StatusHint.IsVisible = false;
            slot.RetryButton.IsVisible = false;
            slot.StatusOverlay.IsVisible = true;
            return;
        }
        slot.StatusOverlay.IsVisible = false;
    }

    private void ScheduleSpringLoad(int columnIndex, FileSystemEntry folder)
    {
        if (string.Equals(_springLoadPath, folder.FullPath, StringComparison.Ordinal)) return;
        CancelSpringLoad();
        _springLoadPath = folder.FullPath;
        var cts = new CancellationTokenSource();
        _springLoadCts = cts;
        _ = RunSpringLoadAsync(columnIndex, folder, cts);
    }

    private async Task RunSpringLoadAsync(int columnIndex, FileSystemEntry folder, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(SpringLoadDelayMs, cts.Token);
            if (cts.IsCancellationRequested) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!cts.IsCancellationRequested)
                    SpringLoadRequested?.Invoke(columnIndex, folder);
            });
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_springLoadCts, cts))
            {
                _springLoadCts = null;
                _springLoadPath = null;
            }
            cts.Dispose();
        }
    }

    private void CancelSpringLoad()
    {
        var cts = _springLoadCts;
        _springLoadCts = null;
        _springLoadPath = null;
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
    }
}
