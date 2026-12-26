using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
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
    public const double StackOverlap = 8;
    public const double MinFoldedSpineWidth = 28;
    private const double FoldInterceptThreshold = StackOverlap + 12;
    private const double SlideSpringOmega = 16.0;
    private const double ExitSlideSpringOmega = 15.0;
    private const double MaxExitDurationSeconds = 0.45;
    private const double MaxFoldDimOpacity = 0.025;
    private const double MaxFrameDtSeconds = 0.033;
    private const int MaxPooledSlots = 4;
    private const string ColumnWidthSettingKey = "column_view_width";
    private const int SpringLoadDelayMs = 600;
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    internal sealed class ColumnSlot
    {
        public required Border Root { get; init; }
        public required TranslateTransform Translate { get; init; }
        public required Border ShadowLayer { get; init; }
        public required Border ContentLayer { get; init; }
        public required BackdropGlassSurface StackGlass { get; init; }
        public required Border FoldDimOverlay { get; init; }
        public required Border FoldClickOverlay { get; init; }
        public required ScrollViewer VerticalScroll { get; init; }
        public required FastColumnList List { get; init; }
        public required StackPanel StatusOverlay { get; init; }
        public required TextBlock StatusTitle { get; init; }
        public required TextBlock StatusHint { get; init; }
        public required AppButton RetryButton { get; init; }
        public required Canvas RenameOverlay { get; init; }
        public required Border LeftResizeHandle { get; init; }
        public required Border ResizeHandle { get; init; }
        public int ColumnIndex { get; set; }
        public bool IsStackedTemplate { get; init; }
        public string DirectoryPath { get; set; } = string.Empty;

        // Live spring kinematics (C1 position & velocity across rapid target updates).
        public double CurrentX;
        public double VelocityX;
        public double TargetX { get; set; }
        public double CurrentOpacity = 1;
        public double VelocityOpacity;
        public double TargetOpacity { get; set; } = 1;
        public double CurrentDimOpacity { get; set; }
        public double TargetDimOpacity { get; set; }
        public double TargetFoldAmount { get; set; }
        public double ExitElapsedSeconds { get; set; }
        public bool IsExiting { get; set; }
        public bool NeedsEntrance { get; set; }
    }

    private readonly List<ColumnSlot> _slots = [];
    private readonly List<ColumnSlot> _exitingSlots = [];
    private readonly Stack<ColumnSlot> _slotPool = new();
    private readonly Dictionary<string, double> _customColumnWidths = new(StringComparer.Ordinal);
    private readonly FastFileListImages _images = new();
    private readonly PortfolioHoverController _portfolioHover = new();
    private readonly TranslateTransform _detailTranslate = new();
    private InfoPanelView? _inlineInfoPanel;
    private double _defaultColumnWidth = DefaultColumnWidth;
    private int _activeColumnIndex;
    private int _peekingColumnIndex = -1;
    private bool _visibleImagesQueued;
    private bool _hasLaidOut;
    private bool _detailDesiredVisible;
    private double _detailCurrentX;
    private double _detailVelocityX;
    private double _detailTargetX;
    private double _detailCurrentOpacity;
    private double _detailCurrentDimOpacity;
    private double _detailTargetDimOpacity;
    private double _detailExitElapsedSeconds;
    private double _detailTargetWidth = MinDetailPaneWidth;
    private bool _animationRunning;
    private bool _firstAnimationFrame;
    private bool _prewarmScheduled;
    private bool _suppressLayoutAnimation;
    private int _snapGeneration;
    private int _animationGeneration;
    private long _lastFrameTimestamp;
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
    private bool LoadFolderCovers => FolderPhotoCoverStyles.IsPortfolio(FolderIconStyle) && _images.HasCoverProvider;
    internal int ColumnCount => _slots.Count;
    internal int ExitingColumnCount => _exitingSlots.Count;
    internal int CanvasChildCount => ColumnsCanvas.Children.Count;
    internal bool IsInlineDetailVisible => _detailDesiredVisible;
    internal InfoPanelView? InlineInfoPanel => _inlineInfoPanel;
    internal bool IsStackAnimating => _animationRunning;

    internal void SetWorkspaceVisible(bool visible)
    {
        _images.SetWorkspaceVisible(visible);
        if (visible)
        {
            ScheduleVisibleImagesUpdate();
            foreach (var slot in _slots)
                slot.List.InvalidateVisual();
        }
        else
        {
            StopAnimationAndSnap();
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
    public event Action<int>? FoldedColumnClicked;
    public event Action? ColumnViewportChanged;

    public MillerColumnsView()
    {
        InitializeComponent();
        RestoreDefaultColumnWidth();
        Canvas.SetLeft(InlineDetailContainer, 0);
        Canvas.SetTop(InlineDetailContainer, 0);
        InlineDetailContainer.RenderTransform = _detailTranslate;
        WireResizeHandle(InlineDetailResizeHandle, () => _slots.Count > 0 ? _slots[^1] : null);
        InlineDetailFoldClick.PointerPressed += (_, e) =>
        {
            if (!_detailDesiredVisible || _slots.Count == 0
                || !e.GetCurrentPoint(InlineDetailFoldClick).Properties.IsLeftButtonPressed)
                return;
            FoldedColumnClicked?.Invoke(_slots.Count);
            e.Handled = true;
        };
        ColumnsViewport.SizeChanged += (_, e) =>
        {
            SyncPaneHeights();
            var widthChanged = Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5;
            // Animate smoothly when InfoDrawer opens/closes or window resizes; snap only while dragging a seam.
            var animate = _hasLaidOut && _resizingSlot == null && widthChanged && ShouldAnimate();
            UpdateStackedTargets(animate: animate, forceSnapExiting: false);
        };
        AttachedToVisualTree += (_, _) =>
        {
            _topLevel = TopLevel.GetTopLevel(this);
            SvgIconCache.FolderStyleChanged += OnFolderStyleChanged;
            SyncPaneHeights();
            UpdateStackedTargets(animate: false);
            ScheduleVisibleImagesUpdate();
            ScheduleSlotPrewarm();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            StopAnimationAndSnap();
            _topLevel = null;
            SvgIconCache.FolderStyleChanged -= OnFolderStyleChanged;
            CancelSpringLoad();
        };
    }

    /// <summary>
    /// Computes horizontally fitted pane X coordinates without ever producing horizontal overflow.
    /// When the rightmost pane is active, earlier columns fold left-heavy.
    /// When an earlier column is focused, deeper panes slide rightward and fold right-heavy.
    /// </summary>
    internal static (double[] PaneX, double DetailWidth) ComputeStackedLayout(
        IReadOnlyList<double> columnWidths,
        bool detailVisible,
        double viewportWidth,
        double stackOverlap = StackOverlap,
        double minDetailWidth = MinDetailPaneWidth,
        double minFoldedSpine = MinFoldedSpineWidth,
        int activePaneIndex = -1)
    {
        var colCount = columnWidths.Count;
        if (colCount == 0) return ([], 0);

        var paneCount = colCount + (detailVisible ? 1 : 0);
        var activeIndex = activePaneIndex < 0 ? paneCount - 1 : Math.Clamp(activePaneIndex, 0, paneCount - 1);
        var steps = new double[Math.Max(0, paneCount - 1)];
        for (var i = 0; i < steps.Length; i++)
            steps[i] = Math.Max(0, columnWidths[i] - stackOverlap);

        if (!double.IsFinite(viewportWidth) || viewportWidth <= 0)
        {
            var flat = new double[paneCount];
            for (var i = 1; i < paneCount; i++)
                flat[i] = flat[i - 1] + steps[i - 1];
            return (flat, detailVisible ? minDetailWidth : 0);
        }

        double detailWidth = 0;
        if (detailVisible)
        {
            double colsAdvance = 0;
            for (var i = 0; i < colCount; i++)
                colsAdvance += Math.Max(0, columnWidths[i] - stackOverlap);
            var naturalRemaining = viewportWidth - colsAdvance;
            if (naturalRemaining >= minDetailWidth)
            {
                detailWidth = naturalRemaining;
            }
            else
            {
                var minAllowedBySpines = Math.Max(140, viewportWidth - colCount * minFoldedSpine);
                var preferredMin = Math.Min(minDetailWidth, Math.Max(220, viewportWidth * 0.42));
                detailWidth = Math.Max(naturalRemaining, Math.Min(preferredMin, minAllowedBySpines));
                detailWidth = Math.Clamp(detailWidth, Math.Min(140, viewportWidth), viewportWidth);
            }
        }

        var lastWidth = detailVisible ? detailWidth : Math.Min(columnWidths[colCount - 1], viewportWidth);
        double totalSteps = 0;
        for (var i = 0; i < steps.Length; i++)
            totalSteps += steps[i];
        var excess = totalSteps + lastWidth - viewportWidth;

        var paneX = new double[paneCount];
        if (excess <= 0.01 || steps.Length == 0)
        {
            for (var i = 1; i < paneCount; i++)
                paneX[i] = paneX[i - 1] + steps[i - 1];
            return (paneX, detailWidth);
        }

        if (activeIndex == paneCount - 1)
        {
            FoldProgressively(steps, excess, minFoldedSpine, rightHeavy: false);
            for (var i = 1; i < paneCount; i++)
                paneX[i] = paneX[i - 1] + steps[i - 1];
            return (paneX, detailWidth);
        }

        var leftSteps = new double[activeIndex];
        double leftNatural = 0;
        for (var i = 0; i < activeIndex; i++)
        {
            leftSteps[i] = steps[i];
            leftNatural += steps[i];
        }

        var activeStep = Math.Min(steps[activeIndex], viewportWidth);
        var rightCount = paneCount - 1 - activeIndex;
        var rightVis = new double[rightCount];
        double rightNatural = 0;
        for (var r = 0; r < rightCount; r++)
        {
            var paneIdx = activeIndex + 1 + r;
            rightVis[r] = paneIdx < paneCount - 1 ? steps[paneIdx] : lastWidth;
            rightNatural += rightVis[r];
        }

        var minRightTotal = Math.Min(rightNatural, rightCount * minFoldedSpine);
        var maxLeftAllowed = Math.Max(0, viewportWidth - activeStep - minRightTotal);
        if (leftNatural > maxLeftAllowed && leftSteps.Length > 0)
            FoldProgressively(leftSteps, leftNatural - maxLeftAllowed, minFoldedSpine, rightHeavy: false);

        double leftUsed = 0;
        for (var i = 0; i < leftSteps.Length; i++)
        {
            paneX[i + 1] = paneX[i] + leftSteps[i];
            leftUsed += leftSteps[i];
        }

        var rightStart = leftUsed + activeStep;
        var rightSpace = Math.Max(0, viewportWidth - rightStart);
        var rightExcess = rightNatural - rightSpace;
        if (rightExcess > 0.01 && rightVis.Length > 0)
            FoldProgressively(rightVis, rightExcess, minFoldedSpine, rightHeavy: true);

        paneX[activeIndex + 1] = rightStart;
        for (var r = 0; r < rightVis.Length - 1; r++)
            paneX[activeIndex + 2 + r] = paneX[activeIndex + 1 + r] + rightVis[r];

        return (paneX, detailWidth);
    }

    private static void FoldProgressively(double[] values, double excess, double minSpine, bool rightHeavy)
    {
        var count = values.Length;
        var folds = new double[count];
        var remaining = excess;

        // Pass 1: preserve MinFoldedSpineWidth while weighting farther panes more heavily.
        AllocateFold(values, folds, ref remaining, minSpine, rightHeavy);

        // Pass 2: extreme depth or ultra-narrow viewport — compress spines further so zero overflow occurs.
        if (remaining > 0.1)
            AllocateFold(values, folds, ref remaining, Math.Min(8, minSpine), rightHeavy);

        if (remaining > 0.1)
            AllocateFold(values, folds, ref remaining, 0, rightHeavy);

        for (var i = 0; i < count; i++)
            values[i] = Math.Max(0, values[i] - folds[i]);
    }

    private static void AllocateFold(double[] values, double[] folds, ref double remaining, double floorSpine, bool rightHeavy)
    {
        var count = values.Length;
        for (var iter = 0; iter < count && remaining > 0.05; iter++)
        {
            double weightSum = 0;
            for (var i = 0; i < count; i++)
            {
                var available = Math.Max(0, values[i] - folds[i] - floorSpine);
                if (available > 0.01)
                    weightSum += Math.Pow(rightHeavy ? i + 1 : count - i, 2.2);
            }
            if (weightSum <= 0) break;

            double applied = 0;
            var hitCap = false;
            for (var i = 0; i < count; i++)
            {
                var available = Math.Max(0, values[i] - folds[i] - floorSpine);
                if (available <= 0.01) continue;
                var weight = Math.Pow(rightHeavy ? i + 1 : count - i, 2.2);
                var share = remaining * (weight / weightSum);
                var delta = Math.Min(available, share);
                if (delta < share - 0.001) hitCap = true;
                folds[i] += delta;
                applied += delta;
            }
            remaining -= applied;
            if (!hitCap || applied < 0.01) break;
        }
    }

    private static (double DimOpacity, bool InterceptClick) ComputeFoldChrome(
        double x,
        double width,
        double nextX,
        double viewportWidth,
        bool isFocusedPane)
    {
        var leftEdge = Math.Max(0, x);
        var maxRight = viewportWidth > 0 ? viewportWidth : double.PositiveInfinity;
        var rightEdge = Math.Min(maxRight, nextX);
        var visibleWidth = Math.Max(0, rightEdge - leftEdge);
        var foldAmount = Math.Max(0, width - visibleWidth);
        var maxFoldSpan = Math.Max(1, width - MinFoldedSpineWidth);
        var progress = Math.Clamp((foldAmount - StackOverlap) / maxFoldSpan, 0, 1);
        var interceptClick = !isFocusedPane && foldAmount > FoldInterceptThreshold && visibleWidth > 0.5;
        var dimOpacity = !isFocusedPane && visibleWidth > 0.5 && foldAmount > FoldInterceptThreshold
            ? progress * MaxFoldDimOpacity
            : 0;
        return (dimOpacity, interceptClick);
    }

    private int GetFocusedPaneIndex(bool detailActive)
    {
        var lastPane = _slots.Count - 1 + (detailActive ? 1 : 0);
        if (_peekingColumnIndex >= 0 && _peekingColumnIndex < _slots.Count && _peekingColumnIndex < lastPane)
            return _peekingColumnIndex;
        return Math.Max(0, lastPane);
    }

    private static bool StepSpring(ref double x, ref double v, double target, double omega, double dt)
    {
        var diff = x - target;
        if (Math.Abs(diff) < 0.15 && Math.Abs(v) < 1.5)
        {
            x = target;
            v = 0;
            return false;
        }
        var exp = Math.Exp(-omega * dt);
        var temp = (v + omega * diff) * dt;
        v = (v - omega * temp) * exp;
        x = target + (diff + temp) * exp;
        return true;
    }

    private double ResolveViewportWidth()
    {
        if (ColumnsViewport.Bounds.Width > 0) return ColumnsViewport.Bounds.Width;
        return Bounds.Width;
    }

    private double ResolveViewportHeight()
    {
        if (ColumnsViewport.Bounds.Height > 0) return ColumnsViewport.Bounds.Height;
        return Bounds.Height;
    }

    private void SyncPaneHeights()
    {
        var height = ResolveViewportHeight();
        if (height <= 0 || !double.IsFinite(height)) return;
        for (var i = 0; i < _slots.Count; i++)
            _slots[i].Root.Height = height;
        for (var i = 0; i < _exitingSlots.Count; i++)
            _exitingSlots[i].Root.Height = height;
        InlineDetailContainer.Height = height;
        InlineDetailHost.Height = height;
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
                _slots[i].List.AppendVisibleEntries(allVisible);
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

    internal void SetImageProviders(
        Func<FileSystemEntry, int, CancellationToken, Task<ThumbnailResult?>>? thumbnailProvider,
        Func<FileSystemEntry, int, CancellationToken, Task<Avalonia.Media.Imaging.Bitmap?>>? folderCoverProvider,
        Func<FileSystemEntry, int, CancellationToken, Task<IReadOnlyList<FrostedFolderCard>?>>? portfolioCardsProvider,
        Func<FileSystemEntry, int, CancellationToken, Task<string?>>? thumbnailPathProvider = null)
    {
        _images.ThumbnailProvider = thumbnailProvider;
        _images.ThumbnailPathProvider = thumbnailPathProvider;
        _images.FolderBitmapProvider = folderCoverProvider;
        _portfolioHover.CardsProvider = portfolioCardsProvider;
        _portfolioHover.Reset();
    }

    internal void BeginTabSwitchSnap()
    {
        StopAnimationAndSnap();
        CancelSpringLoad();
        _portfolioHover.Reset();
        _peekingColumnIndex = -1;
        foreach (var slot in _slots)
        {
            slot.List.EditingPath = null;
            slot.List.DropTargetPath = null;
            slot.List.KeyboardFocusPath = null;
        }
        _suppressLayoutAnimation = true;
        var generation = ++_snapGeneration;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation == _snapGeneration)
                _suppressLayoutAnimation = false;
        }, DispatcherPriority.Background);
    }

    internal void SuspendForTabSwitch()
    {
        StopAnimationAndSnap();
        CancelSpringLoad();
        _portfolioHover.Reset();
        _peekingColumnIndex = -1;
        _suppressLayoutAnimation = false;
        _snapGeneration++;
        for (var i = _slots.Count - 1; i >= 1; i--)
        {
            var slot = _slots[i];
            _slots.RemoveAt(i);
            RecycleSlot(slot);
        }
        if (_slots.Count == 1)
            ResetSlotContents(_slots[0]);
        _detailDesiredVisible = false;
        InlineDetailContainer.IsVisible = false;
        InlineDetailContainer.IsHitTestVisible = true;
        InlineDetailFoldClick.IsVisible = false;
        InlineDetailResizeHandle.IsVisible = false;
        _detailCurrentOpacity = 0;
        _detailCurrentDimOpacity = 0;
        _detailExitElapsedSeconds = 0;
        if (_inlineInfoPanel != null)
        {
            _ = _inlineInfoPanel.CancelAndReleaseLivePreviewAsync();
            _inlineInfoPanel.DataContext = null;
        }
    }

    internal void SyncColumnsAndDetail(
        IReadOnlyList<MillerColumnState> columns,
        int activeColumnIndex,
        int peekingColumnIndex,
        FileListViewModel? detailViewModel,
        bool detailVisible)
    {
        // Evaluate once before SyncColumnsCore can flip _hasLaidOut = true so initial render
        // and tab switches never trigger an entrance animation on the inline detail pane.
        var allowAnimate = _hasLaidOut && ShouldAnimate();
        SyncColumnsCore(columns, activeColumnIndex, peekingColumnIndex, allowAnimate);
        SyncInlineDetailCore(detailViewModel, detailVisible, allowAnimate);
    }

    public void SyncColumns(IReadOnlyList<MillerColumnState> columns, int activeColumnIndex, int peekingColumnIndex = -1)
        => SyncColumnsCore(columns, activeColumnIndex, peekingColumnIndex, _hasLaidOut && ShouldAnimate());

    private void SyncColumnsCore(IReadOnlyList<MillerColumnState> columns, int activeColumnIndex, int peekingColumnIndex, bool canAnimate)
    {
        _activeColumnIndex = Math.Clamp(activeColumnIndex, 0, Math.Max(0, columns.Count - 1));
        _peekingColumnIndex = peekingColumnIndex >= 0 && peekingColumnIndex < columns.Count
            ? peekingColumnIndex
            : -1;
        var viewportWidth = ResolveViewportWidth();

        while (_slots.Count > columns.Count)
        {
            var last = _slots[^1];
            _slots.RemoveAt(_slots.Count - 1);
            if (canAnimate && viewportWidth > 0)
            {
                BeginSlotExit(last, viewportWidth);
            }
            else
            {
                RecycleSlot(last);
            }
        }

        while (_slots.Count < columns.Count)
        {
            var slot = AcquireColumnSlot(_slots.Count);
            slot.NeedsEntrance = canAnimate;
            _slots.Add(slot);
        }

        var height = ResolveViewportHeight();
        for (var i = 0; i < columns.Count; i++)
        {
            var state = columns[i];
            var slot = _slots[i];
            var pathChanged = !string.Equals(slot.DirectoryPath, state.DirectoryPath, StringComparison.Ordinal);
            slot.ColumnIndex = i;
            slot.DirectoryPath = state.DirectoryPath;
            slot.Root.ZIndex = i;
            slot.Root.Width = GetWidthForColumn(state.DirectoryPath);
            if (height > 0 && double.IsFinite(height))
                slot.Root.Height = height;
            slot.ShadowLayer.IsVisible = i > 0;
            slot.ContentLayer.Classes.Set("stacked", i > 0);
            slot.StackGlass.IsVisible = i > 0;
            slot.LeftResizeHandle.IsVisible = i > 0;
            slot.List.ColumnIndex = i;
            slot.List.CanExpandEntry = CanExpandEntry;
            slot.List.IsActiveColumn = i == _activeColumnIndex;
            slot.List.ExpandedChildPath = state.ExpandedChildPath;
            slot.List.IsLoading = state.IsLoading;
            slot.List.SetRows(state.Entries);
            AutomationProperties.SetName(slot.List, string.IsNullOrEmpty(state.DirectoryPath)
                ? LocalizationText.Get("file_list.column_view")
                : Path.GetFileName(state.DirectoryPath.TrimEnd('/')) is { Length: > 0 } name ? name : state.DirectoryPath);

            if (pathChanged && slot.VerticalScroll.Offset != Vector.Zero)
                slot.VerticalScroll.Offset = Vector.Zero;

            UpdateColumnStatusOverlay(slot, state);
        }

        SyncStackingChrome();
        UpdateStackedTargets(animate: canAnimate, forceSnapExiting: !canAnimate);
        ScheduleVisibleImagesUpdate();
        if (_slots.Count == 1 && _slotPool.Count == 0)
            ScheduleSlotPrewarm();
    }

    private ColumnSlot AcquireColumnSlot(int index)
    {
        if (index > 0 && _slotPool.Count > 0)
        {
            var pooled = _slotPool.Pop();
            pooled.IsExiting = false;
            pooled.ExitElapsedSeconds = 0;
            pooled.ColumnIndex = index;
            pooled.DirectoryPath = string.Empty;
            pooled.VelocityX = 0;
            pooled.CurrentOpacity = 1;
            pooled.TargetOpacity = 1;
            pooled.VelocityOpacity = 0;
            pooled.CurrentDimOpacity = 0;
            pooled.TargetDimOpacity = 0;
            pooled.StatusOverlay.IsVisible = false;
            pooled.FoldClickOverlay.IsVisible = false;
            pooled.Root.ZIndex = index;
            pooled.Root.Opacity = 1;
            pooled.Root.IsHitTestVisible = true;
            pooled.Root.IsVisible = true;
            return pooled;
        }

        var slot = CreateColumnSlot(index);
        // Insert before trailing InlineDetailContainer so detail pane always stays topmost.
        var insertIndex = Math.Max(0, ColumnsCanvas.Children.Count - 1);
        ColumnsCanvas.Children.Insert(insertIndex, slot.Root);
        return slot;
    }

    private void ScheduleSlotPrewarm()
    {
        if (_prewarmScheduled || _slotPool.Count > 0 || _slots.Count != 1) return;
        _prewarmScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _prewarmScheduled = false;
            if (!IsEffectivelyVisible || _topLevel == null || _slotPool.Count > 0 || _slots.Count == 0)
                return;
            var pooled = CreateColumnSlot(1);
            pooled.Root.Width = _defaultColumnWidth;
            var height = ResolveViewportHeight();
            if (height > 0 && double.IsFinite(height))
                pooled.Root.Height = height;
            pooled.Root.IsVisible = false;
            pooled.Root.IsHitTestVisible = false;
            pooled.Root.ZIndex = -1;
            var insertIndex = Math.Max(0, ColumnsCanvas.Children.Count - 1);
            ColumnsCanvas.Children.Insert(insertIndex, pooled.Root);
            _slotPool.Push(pooled);
        }, DispatcherPriority.Background);
    }

    private void BeginSlotExit(ColumnSlot slot, double viewportWidth)
    {
        slot.IsExiting = true;
        slot.ExitElapsedSeconds = 0;
        slot.Root.IsHitTestVisible = false;
        slot.FoldClickOverlay.IsVisible = false;
        // Slide off-screen at full opacity so Skia avoids per-frame SaveLayer allocation over BackdropEffect.
        slot.CurrentOpacity = 1;
        slot.TargetOpacity = 1;
        slot.VelocityOpacity = 0;
        slot.TargetX = Math.Max(slot.CurrentX + Math.Max(110, slot.Root.Width * 0.45), viewportWidth + 28);
        slot.TargetDimOpacity = 0;
        _exitingSlots.Add(slot);
    }

    private void FlushExitingSlots()
    {
        for (var i = _exitingSlots.Count - 1; i >= 0; i--)
        {
            RecycleSlot(_exitingSlots[i]);
            _exitingSlots.RemoveAt(i);
        }
    }

    private static void ResetSlotContents(ColumnSlot slot)
    {
        slot.IsExiting = false;
        slot.NeedsEntrance = false;
        slot.ExitElapsedSeconds = 0;
        slot.DirectoryPath = string.Empty;
        slot.VelocityX = 0;
        slot.CurrentOpacity = 1;
        slot.TargetOpacity = 1;
        slot.VelocityOpacity = 0;
        slot.CurrentDimOpacity = 0;
        slot.TargetDimOpacity = 0;
        slot.List.SetRows([]);
        slot.List.ExpandedChildPath = null;
        slot.List.DropTargetPath = null;
        slot.List.EditingPath = null;
        slot.List.KeyboardFocusPath = null;
        slot.List.TrailingOverlap = 0;
        slot.VerticalScroll.Classes.Set("has-trailing-overlap", false);
        if (slot.VerticalScroll.Offset != Vector.Zero)
            slot.VerticalScroll.Offset = Vector.Zero;
        slot.StatusOverlay.IsVisible = false;
        slot.FoldClickOverlay.IsVisible = false;
        slot.FoldDimOverlay.Opacity = 0;
    }

    private void RecycleSlot(ColumnSlot slot)
    {
        if (!slot.IsStackedTemplate || _slotPool.Count >= MaxPooledSlots)
        {
            DisposeSlot(slot);
            return;
        }
        ResetSlotContents(slot);
        slot.Root.IsVisible = false;
        slot.Root.IsHitTestVisible = false;
        slot.Root.ZIndex = -1;
        _slotPool.Push(slot);
    }

    private void DisposeSlot(ColumnSlot slot)
    {
        slot.List.DetachImages();
        ColumnsCanvas.Children.Remove(slot.Root);
    }

    private void SyncStackingChrome()
    {
        var detailVisible = _detailDesiredVisible && _slots.Count > 0;
        InlineDetailContainer.ZIndex = _slots.Count + _exitingSlots.Count + 1;
        InlineDetailResizeHandle.IsVisible = detailVisible;

        for (var i = 0; i < _slots.Count; i++)
        {
            var hasTrailingStack = i < _slots.Count - 1 || detailVisible;
            var slot = _slots[i];
            slot.List.TrailingOverlap = hasTrailingStack ? StackOverlap : 0;
            slot.VerticalScroll.Classes.Set("has-trailing-overlap", hasTrailingStack);
            slot.ResizeHandle.IsVisible = !hasTrailingStack;
        }
    }

    public void SyncInlineDetail(FileListViewModel? viewModel, bool visible)
        => SyncInlineDetailCore(viewModel, visible, _hasLaidOut && ShouldAnimate());

    private void SyncInlineDetailCore(FileListViewModel? viewModel, bool visible, bool canAnimate)
    {
        var shouldShow = visible && viewModel != null && _slots.Count > 0;
        if (shouldShow)
        {
            if (_inlineInfoPanel == null)
            {
                _inlineInfoPanel = new InfoPanelView();
                _inlineInfoPanel.ConfigureForColumnView();
                // Break DataContext inheritance so tab switches never push hidden ViewModels into InfoPanelView.
                _inlineInfoPanel.DataContext = null;
                InlineDetailHost.Child = _inlineInfoPanel;
            }
            if (!ReferenceEquals(_inlineInfoPanel.DataContext, viewModel))
                _inlineInfoPanel.DataContext = viewModel;
        }
        else if (_inlineInfoPanel != null && (viewModel == null || (!canAnimate && _inlineInfoPanel.DataContext != null)))
        {
            _ = _inlineInfoPanel.CancelAndReleaseLivePreviewAsync();
            _inlineInfoPanel.DataContext = null;
        }

        var changed = shouldShow != _detailDesiredVisible;
        _detailDesiredVisible = shouldShow;
        SyncStackingChrome();

        if (shouldShow)
        {
            var wasHidden = !InlineDetailContainer.IsVisible;
            var resumingFromExit = !changed && !InlineDetailContainer.IsHitTestVisible;
            InlineDetailContainer.IsVisible = true;
            InlineDetailContainer.IsHitTestVisible = true;
            _detailExitElapsedSeconds = 0;
            if (changed || wasHidden || resumingFromExit)
                UpdateStackedTargets(animate: canAnimate, detailJustShown: wasHidden && canAnimate, forceSnapExiting: false);
        }
        else if (changed)
        {
            InlineDetailContainer.IsHitTestVisible = false;
            _detailCurrentOpacity = 1;
            _detailExitElapsedSeconds = 0;
            if (canAnimate && InlineDetailContainer.IsVisible)
            {
                var viewportWidth = ResolveViewportWidth();
                _detailTargetX = Math.Max(_detailCurrentX + 110, viewportWidth > 0 ? viewportWidth + 28 : _detailCurrentX + 140);
                UpdateStackedTargets(animate: true, forceSnapExiting: false);
            }
            else
            {
                InlineDetailContainer.IsVisible = false;
                _detailCurrentOpacity = 0;
                UpdateStackedTargets(animate: canAnimate, forceSnapExiting: !canAnimate);
            }
        }
        else if (_exitingSlots.Count > 0 && ShouldAnimate())
        {
            // Never kill an active exit transition during a no-op detail sync.
            StartAnimationLoop();
        }
    }

    private void UpdateStackedTargets(bool animate, bool detailJustShown = false, bool forceSnapExiting = true)
    {
        if (_slots.Count == 0)
        {
            if (forceSnapExiting)
                FlushExitingSlots();
            if (_exitingSlots.Count == 0 && !InlineDetailContainer.IsVisible)
                StopAnimation();
            else if (ShouldAnimate())
                StartAnimationLoop();
            else
                StopAnimationAndSnap();
            return;
        }

        var viewportWidth = ResolveViewportWidth();
        var widths = new double[_slots.Count];
        for (var i = 0; i < _slots.Count; i++)
            widths[i] = _slots[i].Root.Width;

        var detailActive = _detailDesiredVisible && _slots.Count > 0;
        var focusedPaneIndex = GetFocusedPaneIndex(detailActive);
        var (paneX, detailWidth) = ComputeStackedLayout(
            widths,
            detailActive,
            viewportWidth,
            activePaneIndex: focusedPaneIndex);

        if (detailActive)
        {
            _detailTargetWidth = detailWidth;
            _detailTargetX = paneX[^1];
            var detailFocused = focusedPaneIndex == _slots.Count;
            var detailChrome = ComputeFoldChrome(
                _detailTargetX,
                detailWidth,
                _detailTargetX + detailWidth,
                viewportWidth,
                detailFocused);
            _detailTargetDimOpacity = detailChrome.DimOpacity;
            InlineDetailFoldClick.IsVisible = detailChrome.InterceptClick;

            if (detailJustShown || !animate)
            {
                if (detailJustShown && viewportWidth > 0)
                {
                    var spawnOffset = Math.Min(96, Math.Max(56, detailWidth * 0.25));
                    _detailCurrentX = Math.Min(viewportWidth, _detailTargetX + spawnOffset);
                    _detailVelocityX = 0;
                    _detailCurrentOpacity = 1;
                    _detailCurrentDimOpacity = 0;
                    InlineDetailContainer.Width = detailWidth;
                    InlineDetailHost.Width = detailWidth;
                }
                else
                {
                    _detailCurrentX = _detailTargetX;
                    _detailVelocityX = 0;
                    _detailCurrentOpacity = 1;
                    _detailCurrentDimOpacity = _detailTargetDimOpacity;
                    InlineDetailContainer.Width = detailWidth;
                    InlineDetailHost.Width = detailWidth;
                }
                ApplyDetailTransform();
            }
            else if (detailFocused && viewportWidth > 0)
            {
                // Ensure width stays pinned to viewport right edge while left edge glides smoothly.
                var liveWidth = Math.Max(detailWidth, Math.Max(140, viewportWidth - _detailCurrentX));
                InlineDetailContainer.Width = liveWidth;
                InlineDetailHost.Width = liveWidth;
            }
            else
            {
                InlineDetailContainer.Width = detailWidth;
                InlineDetailHost.Width = detailWidth;
            }
        }
        else
        {
            _detailTargetDimOpacity = 0;
            InlineDetailFoldClick.IsVisible = false;
        }

        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            slot.TargetX = paneX[i];
            slot.TargetOpacity = 1;

            var nextX = i + 1 < paneX.Length
                ? paneX[i + 1]
                : paneX[i] + slot.Root.Width;
            var leftEdge = Math.Max(0, paneX[i]);
            var rightEdge = Math.Min(viewportWidth > 0 ? viewportWidth : double.PositiveInfinity, nextX);
            var visibleWidth = Math.Max(0, rightEdge - leftEdge);
            var foldAmount = Math.Max(0, slot.Root.Width - visibleWidth);
            var foldChrome = ComputeFoldChrome(
                paneX[i],
                slot.Root.Width,
                nextX,
                viewportWidth,
                isFocusedPane: i == focusedPaneIndex);

            slot.TargetFoldAmount = foldAmount;
            slot.FoldClickOverlay.IsVisible = foldChrome.InterceptClick;
            slot.TargetDimOpacity = foldChrome.DimOpacity;

            if (slot.NeedsEntrance)
            {
                slot.NeedsEntrance = false;
                if (animate && viewportWidth > 0)
                {
                    var spawnOffset = Math.Min(96, Math.Max(56, slot.Root.Width * 0.28));
                    slot.CurrentX = Math.Min(viewportWidth, slot.TargetX + spawnOffset);
                    slot.VelocityX = 0;
                    // Keep Opacity at 1 so Skia avoids per-frame SaveLayer allocation over BackdropEffect.
                    slot.CurrentOpacity = 1;
                    slot.VelocityOpacity = 0;
                    slot.CurrentDimOpacity = 0;
                }
                else
                {
                    slot.CurrentX = slot.TargetX;
                    slot.VelocityX = 0;
                    slot.CurrentOpacity = 1;
                    slot.VelocityOpacity = 0;
                    slot.CurrentDimOpacity = slot.TargetDimOpacity;
                }
                ApplySlotTransform(slot);
            }
            else if (!animate)
            {
                slot.CurrentX = slot.TargetX;
                slot.VelocityX = 0;
                slot.CurrentOpacity = slot.TargetOpacity;
                slot.VelocityOpacity = 0;
                slot.CurrentDimOpacity = slot.TargetDimOpacity;
                ApplySlotTransform(slot);
            }
        }

        if (viewportWidth > 0)
            _hasLaidOut = true;

        var hasActiveExit = _exitingSlots.Count > 0 || (!_detailDesiredVisible && InlineDetailContainer.IsVisible);
        if ((animate || hasActiveExit) && ShouldAnimate())
            StartAnimationLoop();
        else if (forceSnapExiting || !ShouldAnimate())
            StopAnimationAndSnap();
        else
            StopAnimation();

        ColumnViewportChanged?.Invoke();
    }

    private bool ShouldAnimate()
        => !_suppressLayoutAnimation && !ViewMotion.PrefersReducedMotion && _topLevel != null && IsEffectivelyVisible;

    private void ApplySlotTransform(ColumnSlot slot)
    {
        slot.Translate.X = slot.CurrentX;
        slot.Root.Opacity = slot.CurrentOpacity;
        slot.FoldDimOverlay.Opacity = slot.CurrentDimOpacity;
    }

    private void ApplyDetailTransform()
    {
        _detailTranslate.X = _detailCurrentX;
        InlineDetailContainer.Opacity = _detailCurrentOpacity;
        InlineDetailFoldDim.Opacity = _detailCurrentDimOpacity;
    }

    private void StartAnimationLoop()
    {
        if (_animationRunning || _topLevel == null) return;
        _animationRunning = true;
        _firstAnimationFrame = true;
        _lastFrameTimestamp = Stopwatch.GetTimestamp();
        var generation = ++_animationGeneration;
        _topLevel.RequestAnimationFrame(_ => OnAnimationFrame(generation));
    }

    private void StopAnimation()
    {
        _animationGeneration++;
        _animationRunning = false;
    }

    private void StopAnimationAndSnap()
    {
        StopAnimation();
        FlushExitingSlots();
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            slot.CurrentX = slot.TargetX;
            slot.VelocityX = 0;
            slot.CurrentOpacity = slot.TargetOpacity;
            slot.VelocityOpacity = 0;
            slot.CurrentDimOpacity = slot.TargetDimOpacity;
            ApplySlotTransform(slot);
        }
        if (_detailDesiredVisible)
        {
            _detailCurrentX = _detailTargetX;
            _detailVelocityX = 0;
            _detailCurrentOpacity = 1;
            _detailCurrentDimOpacity = _detailTargetDimOpacity;
            InlineDetailContainer.Width = _detailTargetWidth;
            InlineDetailHost.Width = _detailTargetWidth;
            ApplyDetailTransform();
        }
        else
        {
            InlineDetailContainer.IsVisible = false;
            InlineDetailFoldClick.IsVisible = false;
            _detailCurrentOpacity = 0;
            _detailCurrentDimOpacity = 0;
            _detailExitElapsedSeconds = 0;
        }
    }

    private void OnAnimationFrame(int generation)
    {
        if (generation != _animationGeneration || !_animationRunning) return;
        if (_topLevel == null || !IsEffectivelyVisible || ViewMotion.PrefersReducedMotion)
        {
            StopAnimationAndSnap();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        double dt;
        if (_firstAnimationFrame)
        {
            _firstAnimationFrame = false;
            dt = 1.0 / 60.0;
        }
        else
        {
            dt = Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalSeconds;
            dt = Math.Clamp(dt > 0 ? dt : 1.0 / 60.0, 1.0 / 240.0, MaxFrameDtSeconds);
        }
        _lastFrameTimestamp = now;
        var viewportWidth = ResolveViewportWidth();

        var anyMoving = false;
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            var moved = StepSpring(ref slot.CurrentX, ref slot.VelocityX, slot.TargetX, SlideSpringOmega, dt);
            if (moved) anyMoving = true;
        }

        var focusedPaneIndex = GetFocusedPaneIndex(_detailDesiredVisible && _slots.Count > 0);
        if (InlineDetailContainer.IsVisible)
        {
            var slideOmega = _detailDesiredVisible ? SlideSpringOmega : ExitSlideSpringOmega;
            var moved = StepSpring(ref _detailCurrentX, ref _detailVelocityX, _detailTargetX, slideOmega, dt);
            var detailFocused = _detailDesiredVisible && focusedPaneIndex == _slots.Count;

            if (detailFocused && viewportWidth > 0)
            {
                // Keep right edge pinned flush to the card edge as the left seam glides.
                var liveWidth = Math.Max(_detailTargetWidth, Math.Max(140, viewportWidth - _detailCurrentX));
                if (Math.Abs(InlineDetailContainer.Width - liveWidth) > 0.25)
                {
                    InlineDetailContainer.Width = liveWidth;
                    InlineDetailHost.Width = liveWidth;
                }
            }
            else if (_detailDesiredVisible && Math.Abs(InlineDetailContainer.Width - _detailTargetWidth) > 0.25)
            {
                InlineDetailContainer.Width = _detailTargetWidth;
                InlineDetailHost.Width = _detailTargetWidth;
            }

            if (_detailDesiredVisible)
            {
                var liveDetailChrome = ComputeFoldChrome(
                    _detailCurrentX,
                    InlineDetailContainer.Width,
                    _detailCurrentX + InlineDetailContainer.Width,
                    viewportWidth,
                    detailFocused);
                _detailCurrentDimOpacity = liveDetailChrome.DimOpacity;
            }
            else
            {
                _detailCurrentDimOpacity = 0;
            }

            ApplyDetailTransform();
            if (!_detailDesiredVisible)
            {
                _detailExitElapsedSeconds += dt;
                var offscreen = viewportWidth > 0 && _detailCurrentX >= viewportWidth + 1;
                if (!moved || offscreen || _detailExitElapsedSeconds >= MaxExitDurationSeconds)
                {
                    InlineDetailContainer.IsVisible = false;
                    InlineDetailFoldClick.IsVisible = false;
                    _detailCurrentOpacity = 0;
                    _detailCurrentDimOpacity = 0;
                    _detailExitElapsedSeconds = 0;
                }
                else
                {
                    anyMoving = true;
                }
            }
            else if (moved)
            {
                anyMoving = true;
            }
        }

        // Tie subtle recessed dimming live to each covering card's exact instantaneous position.
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            var nextX = i + 1 < _slots.Count
                ? _slots[i + 1].CurrentX
                : (InlineDetailContainer.IsVisible && _detailDesiredVisible ? _detailCurrentX : slot.CurrentX + slot.Root.Width);
            var liveChrome = ComputeFoldChrome(
                slot.CurrentX,
                slot.Root.Width,
                nextX,
                viewportWidth,
                isFocusedPane: i == focusedPaneIndex);
            slot.CurrentDimOpacity = liveChrome.DimOpacity;
            ApplySlotTransform(slot);
        }

        for (var i = _exitingSlots.Count - 1; i >= 0; i--)
        {
            var slot = _exitingSlots[i];
            slot.ExitElapsedSeconds += dt;
            var moved = StepSpring(ref slot.CurrentX, ref slot.VelocityX, slot.TargetX, ExitSlideSpringOmega, dt);
            ApplySlotTransform(slot);
            var offscreen = viewportWidth > 0 && slot.CurrentX >= viewportWidth + 1;
            if (!moved || offscreen || slot.ExitElapsedSeconds >= MaxExitDurationSeconds)
            {
                RecycleSlot(slot);
                _exitingSlots.RemoveAt(i);
            }
            else
            {
                anyMoving = true;
            }
        }

        ColumnViewportChanged?.Invoke();

        if (anyMoving)
        {
            _topLevel.RequestAnimationFrame(_ => OnAnimationFrame(generation));
        }
        else
        {
            _animationRunning = false;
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
        return _slots[columnIndex].List.Focus();
    }

    // Kept for API compatibility; stacked columns always fit inside the viewport with zero horizontal scroll.
    public void BringColumnIntoView(int columnIndex) { }
    public void BringDetailPaneIntoView() { }

    public (int ColumnIndex, FileSystemEntry? Entry, string? DirectoryPath) HitTestDropTarget(DragEventArgs e)
    {
        for (var i = _slots.Count - 1; i >= 0; i--)
        {
            var slot = _slots[i];
            if (slot.IsExiting) continue;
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
        for (var i = _slots.Count - 1; i >= 0; i--)
        {
            var slot = _slots[i];
            if (slot.IsExiting) continue;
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
        StopAnimation();
        CancelSpringLoad();
        _portfolioHover.Reset();
        foreach (var slot in _exitingSlots)
            DisposeSlot(slot);
        _exitingSlots.Clear();
        while (_slotPool.Count > 0)
            DisposeSlot(_slotPool.Pop());
        foreach (var slot in _slots)
            DisposeSlot(slot);
        _slots.Clear();
        _hasLaidOut = false;
        _suppressLayoutAnimation = false;
        _snapGeneration++;
        _detailDesiredVisible = false;
        InlineDetailContainer.IsVisible = false;
        InlineDetailFoldClick.IsVisible = false;
        InlineDetailResizeHandle.IsVisible = false;
        _detailCurrentOpacity = 0;
        _detailCurrentDimOpacity = 0;
        _peekingColumnIndex = -1;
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
            Classes = { "miller-column-scroll" },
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
        var stackGlass = new BackdropGlassSurface
        {
            Classes = { "miller-column-glass" },
            IsVisible = index > 0,
            IsHitTestVisible = false
        };
        stackGlass.Bind(CornerRadiusProperty, this.GetResourceObservable("ColumnStackCornerRadius"));

        var foldDimOverlay = new Border { Classes = { "miller-column-fold-dim" }, ZIndex = 94 };
        var foldClickOverlay = new Border
        {
            Background = Brushes.Transparent,
            Cursor = HandCursor,
            ZIndex = 98,
            IsVisible = false
        };
        var leftResizeHandle = new Border
        {
            Classes = { "miller-column-resize-handle", "left-seam" },
            ZIndex = 99,
            IsVisible = index > 0
        };
        var resizeHandle = new Border
        {
            Classes = { "miller-column-resize-handle" },
            ZIndex = 99
        };

        var grid = new Grid();
        grid.Children.Add(verticalScroll);
        grid.Children.Add(statusOverlay);
        grid.Children.Add(renameOverlay);
        grid.Children.Add(foldDimOverlay);
        grid.Children.Add(foldClickOverlay);
        grid.Children.Add(leftResizeHandle);
        grid.Children.Add(resizeHandle);

        var contentHost = new Grid { ClipToBounds = true };
        contentHost.Children.Add(stackGlass);
        contentHost.Children.Add(grid);

        var shadowLayer = new Border
        {
            Classes = { "miller-column-stack-shadow" },
            IsVisible = index > 0
        };
        var contentLayer = new Border
        {
            Classes = { "miller-column-content" },
            Child = contentHost
        };
        if (index > 0) contentLayer.Classes.Add("stacked");

        var rootHost = new Grid { ClipToBounds = false };
        rootHost.Children.Add(shadowLayer);
        rootHost.Children.Add(contentLayer);

        var translate = new TranslateTransform();
        var root = new Border
        {
            Classes = { "miller-column-pane" },
            Width = _defaultColumnWidth,
            Height = Math.Max(0, ResolveViewportHeight()),
            ZIndex = index,
            RenderTransform = translate,
            Child = rootHost
        };
        Canvas.SetLeft(root, 0);
        Canvas.SetTop(root, 0);

        var slot = new ColumnSlot
        {
            Root = root,
            Translate = translate,
            ShadowLayer = shadowLayer,
            ContentLayer = contentLayer,
            StackGlass = stackGlass,
            FoldDimOverlay = foldDimOverlay,
            FoldClickOverlay = foldClickOverlay,
            VerticalScroll = verticalScroll,
            List = list,
            StatusOverlay = statusOverlay,
            StatusTitle = statusTitle,
            StatusHint = statusHint,
            RetryButton = retryButton,
            RenameOverlay = renameOverlay,
            LeftResizeHandle = leftResizeHandle,
            ResizeHandle = resizeHandle,
            ColumnIndex = index,
            IsStackedTemplate = index > 0
        };

        foldClickOverlay.PointerPressed += (_, e) =>
        {
            if (slot.IsExiting || !e.GetCurrentPoint(foldClickOverlay).Properties.IsLeftButtonPressed) return;
            FoldedColumnClicked?.Invoke(slot.ColumnIndex);
            e.Handled = true;
        };

        retryButton.Click += (_, _) => ColumnRetryRequested?.Invoke(slot.ColumnIndex);
        list.ViewportChanged += () => ColumnViewportChanged?.Invoke();
        list.VisibleEntriesChanged += ScheduleVisibleImagesUpdate;

        list.PointerPressed += (_, e) =>
        {
            if (slot.IsExiting) return;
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
            if (e.Handled || slot.IsExiting) return;
            var source = e.Source as Visual;
            if (ReferenceEquals(source, list) || ReferenceEquals(source, resizeHandle)
                || ReferenceEquals(source, leftResizeHandle) || ReferenceEquals(source, foldClickOverlay)) return;
            if (source is ScrollBar || source?.FindAncestorOfType<ScrollBar>() != null) return;
            if (source is Button || source?.FindAncestorOfType<Button>() != null) return;
            if (source is TextBox || source?.FindAncestorOfType<TextBox>() != null) return;
            ColumnBlankPressed?.Invoke(slot.ColumnIndex, e);
        }, RoutingStrategies.Bubble);

        WireResizeHandle(resizeHandle, () => slot);
        WireResizeHandle(leftResizeHandle, () => slot.ColumnIndex > 0 && slot.ColumnIndex - 1 < _slots.Count ? _slots[slot.ColumnIndex - 1] : null);
        return slot;
    }

    private void WireResizeHandle(Border handle, Func<ColumnSlot?> resolveTarget)
    {
        handle.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            if (resolveTarget() is not { } target) return;
            _resizingSlot = target;
            _resizeStartX = e.GetPosition(this).X;
            _resizeStartWidth = target.Root.Width;
            _resizeAllColumns = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            e.Pointer.Capture(handle);
            e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (_resizingSlot is not { } target) return;
            if (!ReferenceEquals(e.Pointer.Captured, handle)) return;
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
                target.Root.Width = nextWidth;
                if (!string.IsNullOrEmpty(target.DirectoryPath))
                    _customColumnWidths[target.DirectoryPath] = nextWidth;
            }
            // Snap 1:1 with the cursor while dragging for zero rubber-band lag.
            UpdateStackedTargets(animate: false);
            e.Handled = true;
        };
        handle.PointerReleased += (_, e) =>
        {
            if (_resizingSlot == null || !ReferenceEquals(e.Pointer.Captured, handle)) return;
            FinishResize(handle, e.Pointer);
            e.Handled = true;
        };
        handle.PointerCaptureLost += (_, _) =>
        {
            if (_resizingSlot == null) return;
            if (_resizeAllColumns) PersistDefaultColumnWidth();
            _resizingSlot = null;
            _resizeAllColumns = false;
        };
        handle.DoubleTapped += (_, e) =>
        {
            if (resolveTarget() is not { } target) return;
            var ideal = target.List.MeasureIdealColumnWidth(MinColumnWidth, MaxColumnWidth);
            target.Root.Width = ideal;
            if (!string.IsNullOrEmpty(target.DirectoryPath))
                _customColumnWidths[target.DirectoryPath] = ideal;
            UpdateStackedTargets(animate: ShouldAnimate());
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
