using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Icons = MacExplorer.Assets.Icons;

namespace MacExplorer.Controls;

/// <summary>
/// Lightweight virtualized custom-drawn list for a single Miller column.
/// Shares FastFileListImages icon/thumbnail cache across columns and distinguishes
/// active-column selection from ancestor-path selection.
/// </summary>
public sealed class FastColumnList : Control, ILogicalScrollable
{
    public const double RowHeight = 28;
    internal const double OuterInsetX = 6;
    internal const double InnerInsetX = 6;
    internal const double IconSize = 18;
    internal const double ChevronSlotWidth = 18;
    private const int TextCacheLimit = 512;

    public static readonly StyledProperty<IBrush?> BackgroundProperty = AvaloniaProperty.Register<FastColumnList, IBrush?>(nameof(Background));
    public static readonly StyledProperty<IBrush?> ForegroundProperty = AvaloniaProperty.Register<FastColumnList, IBrush?>(nameof(Foreground), Brushes.Black);
    public static readonly StyledProperty<IBrush?> SecondaryProperty = AvaloniaProperty.Register<FastColumnList, IBrush?>(nameof(Secondary), Brushes.Gray);
    public static readonly StyledProperty<IBrush?> HoverProperty = AvaloniaProperty.Register<FastColumnList, IBrush?>(nameof(Hover));
    public static readonly StyledProperty<IBrush?> SelectedProperty = AvaloniaProperty.Register<FastColumnList, IBrush?>(nameof(Selected));
    public static readonly StyledProperty<IBrush?> SelectedHoverProperty = AvaloniaProperty.Register<FastColumnList, IBrush?>(nameof(SelectedHover));
    public static readonly StyledProperty<IBrush?> InactiveSelectedProperty = AvaloniaProperty.Register<FastColumnList, IBrush?>(nameof(InactiveSelected));
    public static readonly StyledProperty<IBrush?> DropBrushProperty = AvaloniaProperty.Register<FastColumnList, IBrush?>(nameof(DropBrush));
    public static readonly StyledProperty<IBrush?> FocusRingProperty = AvaloniaProperty.Register<FastColumnList, IBrush?>(nameof(FocusRing));
    public static readonly StyledProperty<BoxShadows> SelectionOutlineProperty = AvaloniaProperty.Register<FastColumnList, BoxShadows>(nameof(SelectionOutline));
    public static readonly StyledProperty<BoxShadows> InactiveSelectionOutlineProperty = AvaloniaProperty.Register<FastColumnList, BoxShadows>(nameof(InactiveSelectionOutline));
    public static readonly StyledProperty<BoxShadows> FocusOutlineProperty = AvaloniaProperty.Register<FastColumnList, BoxShadows>(nameof(FocusOutline));
    public static readonly StyledProperty<BoxShadows> ThumbnailShadowProperty = AvaloniaProperty.Register<FastColumnList, BoxShadows>(nameof(ThumbnailShadow));
    public static readonly StyledProperty<FontFamily> FontFamilyProperty = AvaloniaProperty.Register<FastColumnList, FontFamily>(nameof(FontFamily), FontFamily.Default);
    public static readonly StyledProperty<FontWeight> FontWeightProperty = AvaloniaProperty.Register<FastColumnList, FontWeight>(nameof(FontWeight), FontWeight.Normal);
    public static readonly StyledProperty<double> FontSizeProperty = AvaloniaProperty.Register<FastColumnList, double>(nameof(FontSize), 13);
    public static readonly StyledProperty<CornerRadius> RowCornerRadiusProperty = AvaloniaProperty.Register<FastColumnList, CornerRadius>(nameof(RowCornerRadius), new CornerRadius(6));
    public static readonly StyledProperty<bool> IsLoadingProperty = AvaloniaProperty.Register<FastColumnList, bool>(nameof(IsLoading));
    public static readonly StyledProperty<bool> IsActiveColumnProperty = AvaloniaProperty.Register<FastColumnList, bool>(nameof(IsActiveColumn));

    public IBrush? Background { get => GetValue(BackgroundProperty); set => SetValue(BackgroundProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public IBrush? Secondary { get => GetValue(SecondaryProperty); set => SetValue(SecondaryProperty, value); }
    public IBrush? Hover { get => GetValue(HoverProperty); set => SetValue(HoverProperty, value); }
    public IBrush? Selected { get => GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }
    public IBrush? SelectedHover { get => GetValue(SelectedHoverProperty); set => SetValue(SelectedHoverProperty, value); }
    public IBrush? InactiveSelected { get => GetValue(InactiveSelectedProperty); set => SetValue(InactiveSelectedProperty, value); }
    public IBrush? DropBrush { get => GetValue(DropBrushProperty); set => SetValue(DropBrushProperty, value); }
    public IBrush? FocusRing { get => GetValue(FocusRingProperty); set => SetValue(FocusRingProperty, value); }
    public BoxShadows SelectionOutline { get => GetValue(SelectionOutlineProperty); set => SetValue(SelectionOutlineProperty, value); }
    public BoxShadows InactiveSelectionOutline { get => GetValue(InactiveSelectionOutlineProperty); set => SetValue(InactiveSelectionOutlineProperty, value); }
    public BoxShadows FocusOutline { get => GetValue(FocusOutlineProperty); set => SetValue(FocusOutlineProperty, value); }
    public BoxShadows ThumbnailShadow { get => GetValue(ThumbnailShadowProperty); set => SetValue(ThumbnailShadowProperty, value); }
    public FontFamily FontFamily { get => GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
    public FontWeight FontWeight { get => GetValue(FontWeightProperty); set => SetValue(FontWeightProperty, value); }
    public double FontSize { get => GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public CornerRadius RowCornerRadius { get => GetValue(RowCornerRadiusProperty); set => SetValue(RowCornerRadiusProperty, value); }
    public bool IsLoading { get => GetValue(IsLoadingProperty); set => SetValue(IsLoadingProperty, value); }
    public bool IsActiveColumn { get => GetValue(IsActiveColumnProperty); set => SetValue(IsActiveColumnProperty, value); }

    private const int GitBadgeBrushCacheLimit = 64;
    private static readonly IBrush DefaultGitBadgeBrush = new ImmutableSolidColorBrush(Color.Parse("#E2B714"));
    private static readonly Dictionary<string, IBrush> GitBadgeBrushes = new(StringComparer.Ordinal);
    private static readonly ImmutablePen GitBadgePen = new(Brushes.White, 1);

    private readonly Geometry _fileFallback = Geometry.Parse(Icons.File);
    private readonly Geometry _folderFallback = Geometry.Parse(Icons.Folder);
    private readonly Geometry _chevronRight = Icons.ChevronRightGeometry;

    private FastFileListImages? _images;
    private DispatcherTimer? _cloudWaveTimer;
    private double _cloudWavePhase;
    private bool _hasCloudDownloadingRows;
    private PortfolioHoverController? _portfolioHover;
    private bool _deferPortfolioIcon;
    private (FileSystemEntry Entry, Rect Bounds)? _deferredPortfolioIcon;
    private IReadOnlyList<FileSystemEntry> _rows = [];
    private readonly Dictionary<string, int> _indices = new(StringComparer.Ordinal);
    private readonly HashSet<FileSystemEntry> _observed = [];
    private readonly HashSet<FileSystemEntry> _nextObserved = [];
    private readonly List<FileSystemEntry> _staleObserved = [];
    private readonly List<FileSystemEntry> _visibleRowsBuffer = [];
    private readonly Dictionary<(string Name, double Width), TextLayout> _nameCache = [];
    private readonly Dictionary<string, TextLayout> _badgeCache = new(StringComparer.Ordinal);
    private IBrush? _cachedFocusBrush;
    private IPen? _focusPen1;
    private int _lastHoverRow = -2;
    private double _offset;
    private double _trailingOverlap;
    private double _lastRenderedWidth;
    private Point? _pointerPosition;
    private readonly DynamicToolTipController _toolTip = new();
    private string? _expandedChildPath;
    private string? _dropTargetPath;
    private string? _editingPath;
    private string? _keyboardFocusPath;
    private bool _attached;
    private FileNameTruncationMode _lastTruncationMode = FileNameText.Mode;

    public int ColumnIndex { get; internal set; }
    public Func<FileSystemEntry, bool>? CanExpandEntry { get; set; }
    public IReadOnlyList<FileSystemEntry> Rows => _rows;
    internal double TrailingOverlap
    {
        get => _trailingOverlap;
        set
        {
            var next = double.IsFinite(value) ? Math.Max(0, value) : 0;
            if (Math.Abs(_trailingOverlap - next) < 0.01) return;
            _trailingOverlap = next;
            ClearTextCache();
            InvalidateVisual();
        }
    }
    public event EventHandler? ScrollInvalidated;
    public event Action? ViewportChanged;
    internal event Action? VisibleEntriesChanged;

    public string? ExpandedChildPath
    {
        get => _expandedChildPath;
        set
        {
            if (string.Equals(_expandedChildPath, value, StringComparison.Ordinal)) return;
            _expandedChildPath = value;
            InvalidateVisual();
        }
    }

    public string? DropTargetPath
    {
        get => _dropTargetPath;
        set
        {
            if (string.Equals(_dropTargetPath, value, StringComparison.Ordinal)) return;
            _dropTargetPath = value;
            InvalidateVisual();
        }
    }

    public string? EditingPath
    {
        get => _editingPath;
        set
        {
            if (string.Equals(_editingPath, value, StringComparison.Ordinal)) return;
            _editingPath = value;
            if (value != null) _toolTip.Clear(this);
            InvalidateVisual();
        }
    }

    public string? KeyboardFocusPath
    {
        get => _keyboardFocusPath;
        set
        {
            if (string.Equals(_keyboardFocusPath, value, StringComparison.Ordinal)) return;
            _keyboardFocusPath = value;
            InvalidateVisual();
        }
    }

    static FastColumnList()
    {
        AffectsRender<FastColumnList>(
            BackgroundProperty, ForegroundProperty, SecondaryProperty, HoverProperty,
            SelectedProperty, SelectedHoverProperty, InactiveSelectedProperty, DropBrushProperty,
            FocusRingProperty, SelectionOutlineProperty, InactiveSelectionOutlineProperty,
            FocusOutlineProperty, ThumbnailShadowProperty, FontFamilyProperty, FontWeightProperty, FontSizeProperty,
            RowCornerRadiusProperty, IsLoadingProperty, IsActiveColumnProperty);
    }

    public FastColumnList()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    internal void AttachImages(FastFileListImages images)
    {
        if (ReferenceEquals(_images, images)) return;
        if (_images != null) _images.Changed -= OnImagesChanged;
        _images = images;
        _images.Changed += OnImagesChanged;
        ScheduleVisibleUpdate();
    }

    internal void DetachImages()
    {
        if (_images != null)
        {
            _images.Changed -= OnImagesChanged;
            _images = null;
        }
        DetachPortfolioHover();
        ClearObserved();
        ClearTextCache();
    }

    internal void AttachPortfolioHover(PortfolioHoverController hover)
    {
        if (ReferenceEquals(_portfolioHover, hover)) return;
        _portfolioHover?.Reset(this);
        _portfolioHover = hover;
        UpdatePortfolioHover();
    }

    internal void DetachPortfolioHover()
    {
        _portfolioHover?.Reset(this);
        _portfolioHover = null;
        _deferredPortfolioIcon = null;
    }

    private FolderPhotoCoverStyle CurrentFolderStyle => _images?.FolderStyle ?? FolderPhotoCoverStyle.Default;
    private bool LoadFolderCovers => FolderPhotoCoverStyles.IsPortfolio(CurrentFolderStyle) && _images?.HasCoverProvider == true;

    internal bool IsPortfolioHoverExpanded => _portfolioHover?.IsExpanded == true;

    private void UpdatePortfolioHover()
    {
        if (_portfolioHover == null) return;
        FileSystemEntry? target = null;
        if (!IsLoading && _pointerPosition is { } pos)
        {
            var idx = RowIndexAt(pos);
            if (idx >= 0 && _rows[idx].IsDirectory) target = _rows[idx];
        }
        var pixels = FileThumbnailSizing.GetPixelSize(IconSize, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
        _portfolioHover.Update(this, CurrentFolderStyle, target, pixels);
    }

    internal void InvalidateIcons()
    {
        ScheduleVisibleUpdate();
        InvalidateVisual();
    }

    private void OnImagesChanged() => Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Render);

    public void SetRows(IReadOnlyList<FileSystemEntry> rows)
    {
        if (ReferenceEquals(_rows, rows)) return;
        _rows = rows;
        _indices.Clear();
        for (var i = 0; i < rows.Count; i++)
            _indices[rows[i].FullPath] = i;

        var clamped = ClampOffset(_offset);
        if (Math.Abs(clamped - _offset) > 0.5)
            _offset = clamped;

        RaiseScrollInvalidated();
        ScheduleVisibleUpdate();
        UpdatePortfolioHover();
        InvalidateVisual();
    }

    public int IndexOfPath(string? path)
        => path != null && _indices.TryGetValue(path, out var idx) ? idx : -1;

    public int IndexOf(FileSystemEntry entry) => IndexOfPath(entry.FullPath);

    public int RowIndexAt(Point point)
    {
        if (IsLoading || _rows.Count == 0 || point.Y < 0 || point.X < 0 || point.X > Bounds.Width)
            return -1;
        var index = (int)Math.Floor((point.Y + _offset - 4) / RowHeight);
        return index >= 0 && index < _rows.Count ? index : -1;
    }

    public FileSystemEntry? EntryAt(Point point)
    {
        var index = RowIndexAt(point);
        return index >= 0 ? _rows[index] : null;
    }

    public Rect RowBounds(int index)
        => new(OuterInsetX, 4 + index * RowHeight - _offset, Math.Max(0, Bounds.Width - OuterInsetX * 2), RowHeight);

    public Rect NameEditorBounds(int index)
    {
        var row = RowBounds(index);
        var x = OuterInsetX + InnerInsetX + IconSize + 6;
        var right = Bounds.Width - OuterInsetX - _trailingOverlap - ChevronSlotWidth - 4;
        return new Rect(x, row.Y + 2, Math.Max(40, right - x), RowHeight - 4);
    }

    public bool ScrollToEntry(FileSystemEntry entry)
    {
        var index = IndexOf(entry);
        if (index < 0) return false;
        var top = 4 + index * RowHeight;
        var bottom = top + RowHeight;
        var target = _offset;
        if (top < _offset) target = top - 4;
        else if (bottom > _offset + Viewport.Height) target = bottom - Viewport.Height + 4;
        if (Math.Abs(target - _offset) > 0.5) ScrollToOffset(target);
        return true;
    }

    public void ScrollToOffset(double y)
    {
        var clamped = ClampOffset(y);
        if (this.FindAncestorOfType<ScrollViewer>() is { } owner)
            owner.SetCurrentValue(ScrollViewer.OffsetProperty, new Vector(0, clamped));
        else
            Offset = new Vector(0, clamped);
    }

    /// <summary>Measures the ideal column width to fit visible/sample filenames without truncation.</summary>
    public double MeasureIdealColumnWidth(double minWidth = 160, double maxWidth = 480)
    {
        if (_rows.Count == 0) return minWidth;
        var (first, end) = VisibleRange;
        var start = Math.Max(0, first - 10);
        var stop = Math.Min(_rows.Count, Math.Max(end + 10, start + 120));
        double maxName = 0;
        var typeface = new Typeface(FontFamily, weight: FontWeight);
        for (var i = start; i < stop; i++)
        {
            using var layout = new TextLayout(_rows[i].DisplayName, typeface, FontSize, Foreground,
                textWrapping: TextWrapping.NoWrap, maxWidth: maxWidth);
            if (layout.WidthIncludingTrailingWhitespace > maxName)
                maxName = layout.WidthIncludingTrailingWhitespace;
        }
        var chrome = OuterInsetX * 2 + InnerInsetX * 2 + IconSize + 8 + ChevronSlotWidth + 12 + _trailingOverlap;
        return Math.Clamp(Math.Ceiling(maxName + chrome), minWidth, maxWidth);
    }

    // ── ILogicalScrollable ──

    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; } = true;
    public bool IsLogicalScrollEnabled => true;
    public Size ScrollSize => new(20, RowHeight);
    public Size PageScrollSize => new(Math.Max(20, Viewport.Width), Math.Max(RowHeight, Viewport.Height - RowHeight));
    public Size Extent => new(Bounds.Width, Math.Max(Bounds.Height, _rows.Count * RowHeight + 8));
    public Size Viewport => Bounds.Size;

    public Vector Offset
    {
        get => new(0, _offset);
        set
        {
            var next = ClampOffset(value.Y);
            if (Math.Abs(_offset - next) < 0.5) return;
            _offset = next;
            _lastHoverRow = -2;
            if (_pointerPosition is { } position)
                UpdatePointerToolTip(position, allowImmediateReopen: false);
            UpdatePortfolioHover();
            ScheduleVisibleUpdate();
            ViewportChanged?.Invoke();
            InvalidateVisual();
            RaiseScrollInvalidated();
        }
    }

    public bool BringIntoView(Control target, Rect targetRect) => false;
    public Control? GetControlInDirection(NavigationDirection direction, Control? from) => null;
    public void RaiseScrollInvalidated(EventArgs e) => ScrollInvalidated?.Invoke(this, e);
    private void RaiseScrollInvalidated() => ScrollInvalidated?.Invoke(this, EventArgs.Empty);

    private double ClampOffset(double y)
    {
        var max = Math.Max(0, Extent.Height - Viewport.Height);
        return Math.Clamp(double.IsFinite(y) ? y : 0, 0, max);
    }

    internal (int First, int End) VisibleRange
    {
        get
        {
            if (_rows.Count == 0 || Bounds.Height <= 0) return (0, 0);
            var first = Math.Clamp((int)Math.Floor((_offset - 4) / RowHeight), 0, _rows.Count);
            var end = Math.Clamp((int)Math.Ceiling((_offset + Bounds.Height - 4) / RowHeight) + 1, first, _rows.Count);
            return (first, end);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        FileNameText.ModeChanged += OnFileNameTruncationModeChanged;
        if (_lastTruncationMode != FileNameText.Mode)
        {
            _lastTruncationMode = FileNameText.Mode;
            ClearTextCache();
        }
        ScheduleVisibleUpdate();
    }

    private DispatcherTimer CreateCloudWaveTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        timer.Tick += (_, _) =>
        {
            if (!_attached || !_hasCloudDownloadingRows)
            {
                timer.Stop();
                return;
            }
            _cloudWavePhase += 0.033;
            InvalidateVisual();
        };
        return timer;
    }

    private void SyncCloudDownloadingPresence()
    {
        var hasDownloading = false;
        foreach (var entry in _observed)
        {
            if (entry.IsCloudDownloading) { hasDownloading = true; break; }
        }
        _hasCloudDownloadingRows = hasDownloading;
        if (_attached && _hasCloudDownloadingRows)
        {
            _cloudWaveTimer ??= CreateCloudWaveTimer();
            if (!_cloudWaveTimer.IsEnabled) _cloudWaveTimer.Start();
        }
        else
        {
            _cloudWaveTimer?.Stop();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _cloudWaveTimer?.Stop();
        _hasCloudDownloadingRows = false;
        FileNameText.ModeChanged -= OnFileNameTruncationModeChanged;
        _toolTip.Clear(this);
        _portfolioHover?.Reset(this);
        _deferredPortfolioIcon = null;
        ClearObserved();
        ClearTextCache();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnFileNameTruncationModeChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnFileNameTruncationModeChanged);
            return;
        }
        if (_lastTruncationMode == FileNameText.Mode) return;
        _lastTruncationMode = FileNameText.Mode;
        ClearTextCache();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(
        double.IsFinite(availableSize.Width) ? availableSize.Width : 240,
        double.IsFinite(availableSize.Height) ? availableSize.Height : Math.Min(Extent.Height, RowHeight * 20));

    protected override Size ArrangeOverride(Size finalSize)
    {
        var result = base.ArrangeOverride(finalSize);
        if (Math.Abs(_lastRenderedWidth - result.Width) > 0.5)
        {
            _lastRenderedWidth = result.Width;
            ClearTextCache();
        }
        RaiseScrollInvalidated();
        ScheduleVisibleUpdate();
        ViewportChanged?.Invoke();
        return result;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ForegroundProperty || change.Property == FontFamilyProperty
            || change.Property == FontSizeProperty || change.Property == FontWeightProperty)
        {
            ClearTextCache();
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        _pointerPosition = pos;
        UpdatePortfolioHover();
        UpdatePointerToolTip(pos, allowImmediateReopen: true);
        var hoverRow = RowIndexAt(pos);
        if (hoverRow != _lastHoverRow)
        {
            _lastHoverRow = hoverRow;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        _toolTip.Clear(this);
        base.OnPointerPressed(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        _toolTip.Clear(this);
        base.OnPointerWheelChanged(e);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointerPosition = null;
        _toolTip.Clear(this);
        UpdatePortfolioHover();
        if (_lastHoverRow != -1)
        {
            _lastHoverRow = -1;
            InvalidateVisual();
        }
    }

    internal Bitmap? GetEntryBitmap(FileSystemEntry entry) => _images?.Get(entry);

    private void UpdatePointerToolTip(Point pos, bool allowImmediateReopen)
    {
        if (EditingPath != null)
        {
            _toolTip.Clear(this);
            return;
        }
        var entry = EntryAt(pos);
        _toolTip.Update(this, entry?.FullPath, entry?.DisplayName, allowImmediateReopen);
    }

    internal void AppendVisibleEntries(List<FileSystemEntry> destination)
    {
        if (!_attached || !IsEffectivelyVisible || IsLoading)
        {
            _visibleRowsBuffer.Clear();
            ObserveRows(_visibleRowsBuffer);
            return;
        }
        var (first, end) = VisibleRange;
        _visibleRowsBuffer.Clear();
        for (var i = first; i < end; i++) _visibleRowsBuffer.Add(_rows[i]);
        ObserveRows(_visibleRowsBuffer);
        destination.AddRange(_visibleRowsBuffer);
    }

    private void ScheduleVisibleUpdate()
    {
        if (!_attached) return;
        VisibleEntriesChanged?.Invoke();
    }

    private void ObserveRows(IReadOnlyList<FileSystemEntry> visible)
    {
        _nextObserved.Clear();
        for (var i = 0; i < visible.Count; i++) _nextObserved.Add(visible[i]);
        _staleObserved.Clear();
        foreach (var old in _observed)
            if (!_nextObserved.Contains(old)) _staleObserved.Add(old);
        for (var i = 0; i < _staleObserved.Count; i++)
        {
            var old = _staleObserved[i];
            old.PropertyChanged -= OnEntryChanged;
            _observed.Remove(old);
        }
        _staleObserved.Clear();
        for (var i = 0; i < visible.Count; i++)
        {
            var entry = visible[i];
            if (_observed.Add(entry))
                entry.PropertyChanged += OnEntryChanged;
        }
        _nextObserved.Clear();
        SyncCloudDownloadingPresence();
    }

    private void ClearObserved()
    {
        foreach (var entry in _observed)
            entry.PropertyChanged -= OnEntryChanged;
        _observed.Clear();
    }

    private void OnEntryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FileSystemEntry.IsCloudDownloading))
            SyncCloudDownloadingPresence();
        InvalidateVisual();
        if (e.PropertyName is nameof(FileSystemEntry.IconUrl) or nameof(FileSystemEntry.ThumbnailUrl)
            or nameof(FileSystemEntry.IsCloudOnly))
            ScheduleVisibleUpdate();
    }

    private void ClearTextCache()
    {
        foreach (var layout in _nameCache.Values) layout.Dispose();
        _nameCache.Clear();
    }

    private IPen? GetFocusPen()
    {
        var brush = FocusRing;
        if (brush == null) return null;
        if (!ReferenceEquals(_cachedFocusBrush, brush))
        {
            _cachedFocusBrush = brush;
            _focusPen1 = new Pen(brush, 1);
        }
        return _focusPen1;
    }

    public override void Render(DrawingContext context)
    {
        if (Background != null)
            context.DrawRectangle(Background, null, new Rect(Bounds.Size));

        if (IsLoading)
        {
            RenderSkeleton(context);
            return;
        }

        var (first, end) = VisibleRange;
        if (end <= first) return;

        _images?.BeginRenderTick();
        var hoverIndex = _pointerPosition is { } pos ? RowIndexAt(pos) : -1;
        var focusVisible = IsFocused && PseudoClasses.Contains(":focus-visible");
        var rowRadius = Math.Max(0, RowCornerRadius.TopLeft - 0.5);
        _deferPortfolioIcon = true;
        for (var i = first; i < end; i++)
        {
            var entry = _rows[i];
            var row = RowBounds(i);
            var isSelected = IsActiveColumn && entry.IsSelected;
            var isAncestor = !isSelected && _expandedChildPath != null
                && string.Equals(entry.FullPath, _expandedChildPath, StringComparison.Ordinal);
            var isDropTarget = _dropTargetPath != null
                && string.Equals(entry.FullPath, _dropTargetPath, StringComparison.Ordinal);
            var isHovered = i == hoverIndex;
            var hasFocus = focusVisible
                && string.Equals(entry.FullPath, _keyboardFocusPath, StringComparison.Ordinal);

            IBrush? fill = isDropTarget ? DropBrush
                : isSelected ? (isHovered ? SelectedHover ?? Selected : Selected)
                : isAncestor ? (isHovered ? Hover : InactiveSelected)
                : isHovered ? Hover
                : null;

            var outline = hasFocus ? FocusOutline
                : isSelected ? SelectionOutline
                : isAncestor ? InactiveSelectionOutline
                : default;

            if (fill != null || hasFocus)
            {
                context.DrawRectangle(
                    fill,
                    hasFocus ? GetFocusPen() : null,
                    new RoundedRect(row.Deflate(0.5), rowRadius));
            }
            if (outline != default)
            {
                context.DrawRectangle(null, null, new RoundedRect(row.Deflate(1), RowCornerRadius), outline);
            }

            using var opacity = entry.IsCut ? context.PushOpacity(0.45) : default;

            var iconX = row.X + InnerInsetX;
            var iconRect = new Rect(iconX, row.Y + (RowHeight - IconSize) / 2, IconSize, IconSize);
            DrawIcon(context, entry, iconRect);

            var showChevron = CanExpandEntry?.Invoke(entry) ?? entry.IsFolder;
            var contentRight = row.Right - _trailingOverlap;
            var nameX = iconRect.Right + 6;
            var rightEdge = contentRight - InnerInsetX - (showChevron ? ChevronSlotWidth : 2);
            var maxNameWidth = Math.Max(1, rightEdge - nameX);

            if (!string.Equals(entry.FullPath, _editingPath, StringComparison.Ordinal))
            {
                var layout = GetNameLayout(entry.DisplayName, maxNameWidth);
                var textY = row.Y + Math.Round((RowHeight - Math.Ceiling(layout.Height)) / 2);
                layout.Draw(context, new Point(Math.Round(nameX), textY));
            }

            if (showChevron)
            {
                var chevronX = contentRight - InnerInsetX - 11;
                var chevronY = row.Y + (RowHeight - 11) / 2;
                using var transform = context.PushTransform(
                    Matrix.CreateScale(11d / 24d, 11d / 24d) * Matrix.CreateTranslation(chevronX, chevronY));
                context.DrawGeometry(Secondary, null, _chevronRight);
            }
        }
        DrawDeferredPortfolioIcon(context);
    }

    private void DrawDeferredPortfolioIcon(DrawingContext context)
    {
        _deferPortfolioIcon = false;
        if (_deferredPortfolioIcon is not var (entry, bounds)) return;
        _deferredPortfolioIcon = null;
        using var opacity = entry.IsCut ? context.PushOpacity(0.45) : default;
        DrawIcon(context, entry, bounds);
    }

    private void RenderSkeleton(DrawingContext context)
    {
        using var opacity = context.PushOpacity(0.16);
        var count = Math.Min(18, (int)Math.Ceiling(Bounds.Height / RowHeight));
        for (var i = 0; i < count; i++)
        {
            var y = 4 + i * RowHeight;
            var iconX = OuterInsetX + InnerInsetX;
            context.DrawRectangle(Secondary, null, new RoundedRect(new Rect(iconX, y + 5, 18, 18), 4));
            var barX = iconX + IconSize + 8;
            var maxW = Math.Max(20, Bounds.Width - barX - 24);
            var w = maxW * (0.45 + (i % 4) * 0.13);
            context.DrawRectangle(Secondary, null, new RoundedRect(new Rect(barX, y + 9, w, 10), 3));
        }
    }

    private void DrawIcon(DrawingContext context, FileSystemEntry entry, Rect bounds)
    {
        if (_deferPortfolioIcon && _portfolioHover?.IsLive(this, entry) == true)
        {
            _deferredPortfolioIcon = (entry, bounds);
            return;
        }
        var isThumbnail = false;
        var image = _images?.Get(entry, folderCoversEnabled: LoadFolderCovers, out isThumbnail);
        if (_portfolioHover?.TryDraw(context, this, entry, bounds, CurrentFolderStyle) == true) { }
        else if (image != null)
        {
            var scale = Math.Min(bounds.Width / image.Size.Width, bounds.Height / image.Size.Height);
            var size = new Size(image.Size.Width * scale, image.Size.Height * scale);
            var dest = new Rect(bounds.Center - new Vector(size.Width / 2, size.Height / 2), size);
            if (isThumbnail) ThumbnailAppearance.DrawShadow(context, dest, ThumbnailShadow);
            context.DrawImage(image, dest);
        }
        else
        {
            using var transform = context.PushTransform(
                Matrix.CreateScale(bounds.Width / 24, bounds.Height / 24) * Matrix.CreateTranslation(bounds.X, bounds.Y));
            context.DrawGeometry(Secondary, null, entry.DetailsIconSource.IsDirectory ? _folderFallback : _fileFallback);
        }

        if (entry.IsCloudDownloading)
        {
            CloudIconOverlay.DrawWaveOverlay(
                context, bounds, _cloudWavePhase,
                CloudIconOverlay.ResolveAccentColor(this),
                isCompact: true);
        }
        else if (entry.IsCloudOnly)
        {
            CloudIconOverlay.DrawCloudBadge(
                context, bounds,
                isLarge: false,
                isDark: ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark,
                avoidBottomRight: entry.HasStatusBadge);
        }
        if (!entry.HasStatusBadge) return;
        const double badgeSize = 10;
        const double outset = 2;
        var badge = new Rect(bounds.Right - badgeSize + outset, bounds.Bottom - badgeSize + outset, badgeSize, badgeSize);
        var colorKey = entry.StatusBadgeColor;
        if (!GitBadgeBrushes.TryGetValue(colorKey, out var badgeBrush))
        {
            if (GitBadgeBrushes.Count >= GitBadgeBrushCacheLimit)
                GitBadgeBrushes.Clear();
            try { badgeBrush = Brush.Parse(colorKey); } catch { badgeBrush = DefaultGitBadgeBrush; }
            GitBadgeBrushes[colorKey] = badgeBrush;
        }
        context.DrawRectangle(badgeBrush, GitBadgePen, badge.Deflate(0.5), 4.5, 4.5);
        var badgeText = entry.StatusBadgeText;
        if (!_badgeCache.TryGetValue(badgeText, out var glyph))
        {
            glyph = new TextLayout(badgeText, new Typeface(FontFamily, weight: FontWeight.Bold), 6,
                Brushes.White, textWrapping: TextWrapping.NoWrap);
            _badgeCache[badgeText] = glyph;
        }
        glyph.Draw(context, new Point(
            Math.Round(badge.Center.X - Math.Ceiling(glyph.Width) / 2),
            Math.Round(badge.Center.Y - Math.Ceiling(glyph.Height) / 2)));
    }

    private TextLayout GetNameLayout(string name, double width)
    {
        var roundedWidth = Math.Max(1, Math.Floor(width));
        var key = (name, roundedWidth);
        if (_nameCache.TryGetValue(key, out var cached)) return cached;
        if (_nameCache.Count >= TextCacheLimit) ClearTextCache();
        var layout = FileNameText.CreateLayout(name, text => new TextLayout(
            text,
            new Typeface(FontFamily, weight: FontWeight),
            FontSize,
            Foreground,
            textWrapping: TextWrapping.NoWrap,
            maxWidth: roundedWidth,
            maxLines: 1));
        _nameCache[key] = layout;
        return layout;
    }
}
