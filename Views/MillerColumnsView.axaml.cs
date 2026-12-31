using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Text;
using AwAUI.UI;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Source-level 1:1 AwAUI replica of the Avalonia Miller Columns view
/// (<c>Views/MillerColumnsView.axaml(.cs)</c> + <c>Controls/FastColumnList.cs</c>).
/// Binds directly to <see cref="FileListViewModel.MillerColumns"/> (zero fabricated ancestor columns):
/// ONE virtualized <see cref="DrawingSurface"/> per column, progressive horizontal stacking
/// (<see cref="ComputeStackedLayout"/>), outer-only left-edge <c>ColumnStackShadow</c>,
/// 1px <c>--workspace-divider</c> seam between adjacent panes, <c>DirectoryPath</c>-keyed draggable
/// resize handles (<c>Alt</c>-drag equal-width sync persisted to <c>column_view_width</c>,
/// double-click auto-fit), middle-ellipsis filename truncation preserving extensions,
/// active vs ancestor selection distinction, loading skeleton / empty / error+retry status overlays,
/// 18px thumbnails with <c>ThumbnailShadow</c>, folder photo covers, Space preview, double-click dedup,
/// drag &amp; drop with 600ms spring-load hover expansion, and inline borderless <see cref="InfoPanelView"/>.
/// </summary>
public sealed class MillerColumnsView : global::AwAUI.UI.Component
{
    public const float RowHeight = 28f;
    public const float DefaultColumnWidth = 240f;
    public const float MinColumnWidth = 160f;
    public const float MaxColumnWidth = 520f;
    public const float MinDetailPaneWidth = 320f;
    public const float StackOverlap = 8f;
    public const float MinFoldedSpineWidth = 28f;

    private const float FoldInterceptThreshold = StackOverlap + 12f;
    private const float SlideSpringOmega = 16f;
    private const float ExitSlideSpringOmega = 15f;
    private const float MaxExitDurationSeconds = 0.45f;
    private const float MaxFrameDtSeconds = 0.033f;
    private const float MaxFoldDimOpacity = 0.025f;
    private const long SkeletonDelayMs = 120;
    private const int SkeletonFallbackDelayMs = 125;
    private const float TopPadding = 4f;
    private const float OuterInsetX = 6f;
    private const float InnerInsetX = 6f;
    private const float IconSize = 18f;
    private const float ChevronSlotWidth = 18f;
    private const float RowCornerRadius = 8f;
    private const float StackCornerRadius = 12f;
    private const float ShadowMarginLeft = 28f;
    private const float ShadowTotalWidth = ShadowMarginLeft + StackCornerRadius + 2f;
    private const float MinAutoFitWidth = 160f;
    private const float MaxAutoFitWidth = 520f;
    private const long SlowRenameCooldownMs = 700;
    private const string ColumnWidthSettingKey = "column_view_width";
    private const string TruncationModeSettingKey = "file_name_truncation_mode";

    public IReadOnlyList<MillerColumnState> Columns { get; set; } = [];
    public int ActiveColumnIndex { get; set; }
    public int PeekingColumnIndex { get; set; } = -1;
    public FileSystemEntry? SelectedEntry { get; set; }
    public IReadOnlySet<string>? SelectedPaths { get; set; }
    public bool IsInlineDetailVisible { get; set; }
    public bool IsPaneFocused { get; set; } = true;
    internal bool InlinePreviewLiveEnabled { get; set; } = true;
    internal bool InlinePreviewOccluded { get; set; }
    private InfoPanelView? _inlinePreviewPanel;
    private string? _inlinePreviewPanelPath;

    internal void SetInlinePreviewVisibility(bool liveEnabled, bool occluded)
    {
        InlinePreviewLiveEnabled = liveEnabled;
        InlinePreviewOccluded = occluded;
        if (_inlinePreviewPanel == null) return;
        var activeDetail = IsInlineDetailVisible && !_detailExiting && SelectedEntry != null
            && string.Equals(SelectedEntry.FullPath, _inlinePreviewPanelPath, StringComparison.Ordinal);
        ApplyInlinePreviewVisibility(_inlinePreviewPanel, activeDetail && liveEnabled, occluded || !activeDetail);
    }

    private static void ApplyInlinePreviewVisibility(InfoPanelView panel, bool live, bool occluded)
    {
        // Hide before stopping a covered native view, and before making a newly live one eligible to mount.
        panel.SetOccluded(occluded || !live);
        panel.SetLivePreviewEnabled(live);
    }

    private void ReleaseInlinePreviewPanel()
    {
        if (_inlinePreviewPanel != null) ApplyInlinePreviewVisibility(_inlinePreviewPanel, false, true);
        _inlinePreviewPanel = null;
        _inlinePreviewPanelPath = null;
    }

    public bool IsBrowseOnly { get; set; }
    public bool IsReadOnly { get; set; }
    public bool IsArchiveView { get; set; }
    public string? PendingRenamePath { get; set; }
    public HashSet<string> CutPaths { get; set; } = new(StringComparer.Ordinal);
    public Func<FileSystemEntry, bool>? CanExpandEntry { get; set; }
    public IThumbnailService? ThumbnailService { get; set; }
    public ISettingsService? Settings { get; set; }
    public IFileTagService? TagService { get; set; }
    public IMetadataService? MetadataService { get; set; }
    public Action<int, FileSystemEntry>? OnSelectEntry { get; set; }
    public Action<int, FileSystemEntry>? OnOpenEntry { get; set; }
    public Action<int>? OnBlankClick { get; set; }
    public Action<int, FileSystemEntry?, global::AwAUI.Point>? OnContextMenu { get; set; }
    public Action<int>? OnRetryColumn { get; set; }
    public Action<int>? OnFoldedColumnClick { get; set; }
    public Action<int, FileSystemEntry>? OnSpringLoad { get; set; }
    public Action<IReadOnlyList<string>, string, bool>? OnDropFiles { get; set; }
    public Action? OnMoveFocusLeft { get; set; }
    public Action? OnMoveFocusRight { get; set; }
    public Action<int, int, bool>? OnSelectRowIndex { get; set; }
    public Action<FileSystemEntry?>? OnPreview { get; set; }
    public Action<FileSystemEntry>? OnRename { get; set; }
    public Action<FileSystemEntry, string>? OnRenameCommitted { get; set; }
    public Action? OnRenameCancelled { get; set; }
    public Action<string>? OnFindPreviewPlugin { get; set; }
    public Action<string, Exception>? OnAccessDenied { get; set; }
    public Action<MillerColumnsView?>? OnBind { get; set; }

    public int ColumnCount => _lastColumns.Count;
    public bool IsInlineDetailShowing => IsInlineDetailVisible && SelectedEntry != null && _lastColumns.Count > 0;
    public bool IsStackAnimating => _animRunning;
    public bool IsRenaming => _editingEntry != null;
    public bool UsesSingleSurfacePerColumn => true;
    public int ColumnSurfaceDrawCount { get; private set; }

    internal IReadOnlyList<ColumnAnimSlot> AnimSlots => _animSlots;
    internal int ExitingPaneCount => _exitingPanes.Count;
    internal bool IsDetailExiting => _detailExiting;
    internal float DetailCurrentX => _detailCurrentX;
    internal float DetailTargetX => _detailTargetX;
    internal int CoalescedRepaintPostCount { get; private set; }
    internal bool? ReducedMotionOverrideForTesting { get; set; }
    private bool PrefersReducedMotion => ReducedMotionOverrideForTesting ?? MotionHelpers.PrefersReducedMotion;

    private readonly Ref<Element> _viewportRef = new();
    private readonly Ref<Element> _detailHostRef = new();
    private readonly Dictionary<int, Ref<Element>> _columnRefs = new();
    private readonly Dictionary<int, AppScrollBarController> _columnScrollBars = new();
    private readonly Dictionary<string, float> _columnScrollY = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _columnViewportHeights = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _columnViewportWidths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _customColumnWidths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _loadingStartTicks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _skeletonTimerScheduled = new(StringComparer.Ordinal);
    private CancellationTokenSource? _skeletonFallbackCts;
    private List<ColumnData> _lastColumns = [];
    private float _measuredViewportWidth;
    private float _lastLayoutViewportWidth;
    private bool _measureQueued;
    private int _paintVersion;
    private int _repaintCoalesce;

    private readonly List<ColumnAnimSlot> _animSlots = [];
    private readonly List<ExitingColumnPane> _exitingPanes = [];
    private long _nextExitId;
    private bool _hasAnimatedLayout;
    private bool _detailWasVisible;
    private bool _detailExiting;
    private FileSystemEntry? _lastDetailEntry;
    private FileSystemEntry? _detailExitingEntry;
    private float _detailCurrentX;
    private float _detailVelocityX;
    private float _detailTargetX;
    private float _detailCurrentWidth;
    private float _detailTargetWidth;
    private float _detailCurrentDim;
    private float _detailTargetDim;
    private float _detailExitElapsed;
    private bool _animRunning;
    private int _animRunningFlag;
    private int _animGeneration;
    private int _animFrameTick;
    private bool _firstAnimFrame;
    private long _lastAnimTimestamp;
    private CancellationTokenSource? _animCts;

    private float _defaultColumnWidth = DefaultColumnWidth;
    private bool _defaultWidthLoaded;
    private int _resizingTargetColumn = -1;
    private string _resizingTargetKey = string.Empty;
    private string? _resizingHandleId;
    private string? _hoveredHandleId;
    private float _resizeStartX;
    private float _resizeStartWidth;
    private bool _resizeSyncAll;
    private float _lastSyncedWidth;
    private long _resizePointerId = -1;
    private Element? _resizeCaptureElement;
    private long _lastHandleClickMs;
    private string? _lastHandleClickId;

    private int _hoveredColumnIndex = -1;
    private int _hoveredRowIndex = -1;
    private int _hoveredTooltipColumn = -1;
    private string? _hoveredBadgeTooltip;
    private int _focusedColumnIndex = -1;
    private string? _keyboardFocusPath;
    private bool _keyboardFocusVisible;
    internal bool IsKeyboardFocusVisibleForTesting => _keyboardFocusVisible;
    private string? _dragOverPath;
    private string? _dragOverColumnPath;
    private int _dragOverColumnIndex = -1;
    private bool _dragPending;
    private int _dragColumnIndex = -1;
    private FileSystemEntry? _dragEntry;
    private global::AwAUI.Point _dragStartWindowPos;
    private Element? _dragSourceElement;

    private readonly FileDragService.DoubleClickTracker _doubleClick = new();
    private readonly FileDragService.HoverOpenScheduler _hoverOpen = new(FileDragService.HoverOpenDelayMs);
    private Action<bool>? _themeChangedHandler;

    private FileSystemEntry? _editingEntry;
    private int _editingColumnIndex = -1;
    private string _editingColumnDir = string.Empty;
    private string _editingDraft = string.Empty;
    private string? _lastPendingRenamePath;
    private string? _renameAutoFocusedPath;
    private string? _renameSelectionAppliedPath;
    private readonly Ref<Element> _renameInputRef = new();
    private bool _finishingRename;
    private bool _suppressNextEnter;
    private bool _suppressBlurCommit;
    private CancellationTokenSource? _slowRenameCts;
    private string? _suppressSlowRenamePath;
    private long _suppressSlowRenameUntilMs;
    private TextEngine? _lastTextEngine;

    private readonly record struct TextCacheKey(string Text, int FontSizeHalfPx, int WidthPx, bool MiddleMode);
    internal readonly record struct CachedTextLayout(string FittedText, TextLayout Layout);
    private readonly BoundedLruDictionary<TextCacheKey, CachedTextLayout> _textLayoutCache = new(1024);
    private TextEngine? _textLayoutCacheEngine;
    private ISettingsService? _subscribedSettings;
    private Action<string>? _settingsChangedHandler;
    private int _settingsSubscriptionGeneration;
    private bool _isMountedLifecycle;
    private bool _lastMiddleTruncationMode = true;
    private string? _lastPaintedFittedText;

    internal int PaintVersionForTest => _paintVersion;
    internal int TextLayoutCacheCountForTest => _textLayoutCache.Count;
    internal int FastRepaintRequestCountForTest { get; private set; }
    internal bool LastMiddleTruncationModeForTest => _lastMiddleTruncationMode;
    internal string? LastPaintedFittedTextForTest => _lastPaintedFittedText;
    internal Func<bool>? CheckUiThreadAccessForTesting { get; set; }
    internal Action<Action>? PostToUiThreadForTesting { get; set; }

    internal const int SharedFolderCoverCacheCapacity = 512;
    private static readonly BoundedBitmapLruCache ThumbCache = BoundedBitmapLruCache.SharedThumbnails;
    private static readonly ConcurrentDictionary<string, byte> ThumbInflight = new(StringComparer.Ordinal);
    private readonly record struct ColumnTypeIconKey(string Icon, string Extension, bool IsDirectory, int Size, FolderPhotoCoverStyle Style);
    private readonly Dictionary<ColumnTypeIconKey, Avalonia.Media.Imaging.Bitmap> _typeIconCache = new();
    private readonly ConcurrentDictionary<string, long> _thumbFailedTicks = new(StringComparer.Ordinal);
    private const int MaxThumbFailedEntries = 1024;
    private const long ThumbFailureTtlMs = 5L * 60L * 1000L;
    private static readonly ConcurrentDictionary<bool, LeftShadowStrip> LeftShadowCache = new();
    internal static readonly BoundedLruDictionary<string, Avalonia.Media.Imaging.Bitmap?> SharedFolderCoverCache = new(SharedFolderCoverCacheCapacity, StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> SharedFolderCoverInflight = new(StringComparer.Ordinal);
    private static int _sharedFolderCoverGeneration;

    static MillerColumnsView()
    {
        SvgIconCache.FolderStyleChanged += OnSharedFolderStyleChanged;
    }

    private static void OnSharedFolderStyleChanged()
    {
        Interlocked.Increment(ref _sharedFolderCoverGeneration);
        SharedFolderCoverCache.Clear();
        SharedFolderCoverInflight.Clear();
    }

    private FolderPhotoCoverService? _ownedPhotoCoverService;
    private IThumbnailService? _ownedPhotoCoverThumbService;

    // iCloud Drive water-wave animation & entry observation (1:1 Controls/FastColumnList.cs)
    private readonly List<FileSystemEntry> _observedCloudEntries = [];
    private Timer? _cloudWaveTimer;
    private readonly object _cloudWaveTimerLock = new();
    private float _cloudWavePhase;
    private bool _hasCloudDownloadingRows;

    internal float CloudWavePhaseForTest => _cloudWavePhase;
    internal bool HasCloudDownloadingRowsForTest => _hasCloudDownloadingRows;
    internal bool IsCloudWaveTimerActiveForTest
    {
        get { lock (_cloudWaveTimerLock) return _cloudWaveTimer != null; }
    }

    internal sealed class ColumnAnimSlot
    {
        public string DirectoryPath = string.Empty;
        public float CurrentX;
        public float VelocityX;
        public float TargetX;
        public float Width;
        public float CurrentDimOpacity;
        public float TargetDimOpacity;
    }

    private sealed class ExitingColumnPane
    {
        public required ColumnData Snapshot { get; init; }
        public float CurrentX;
        public float VelocityX;
        public float TargetX;
        public float Width;
        public float ExitElapsedSeconds;
        public long ExitId;
    }

    private readonly record struct ColumnData(
        int Index,
        string DirectoryPath,
        IReadOnlyList<FileSystemEntry> Items,
        string? ExpandedChildPath,
        bool IsLoading,
        bool HasError,
        string? ErrorMessage,
        bool IsRoot);

    private sealed class LeftShadowStrip
    {
        public required float Width { get; init; }
        public required float CornerHeight { get; init; }
        public required global::AwAUI.Graphics.Bitmap Top { get; init; }
        public required global::AwAUI.Graphics.Bitmap Middle { get; init; }
        public required global::AwAUI.Graphics.Bitmap Bottom { get; init; }
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component next)
        => next is MillerColumnsView;

    protected override bool PropsEqual(global::AwAUI.UI.Component next)
    {
        if (next is not MillerColumnsView o) return false;
        return ActiveColumnIndex == o.ActiveColumnIndex
            && PeekingColumnIndex == o.PeekingColumnIndex
            && string.Equals(SelectedEntry?.FullPath, o.SelectedEntry?.FullPath, StringComparison.Ordinal)
            && IsInlineDetailVisible == o.IsInlineDetailVisible
            && IsPaneFocused == o.IsPaneFocused
            && InlinePreviewLiveEnabled == o.InlinePreviewLiveEnabled
            && InlinePreviewOccluded == o.InlinePreviewOccluded
            && IsBrowseOnly == o.IsBrowseOnly
            && IsReadOnly == o.IsReadOnly
            && IsArchiveView == o.IsArchiveView
            && string.Equals(PendingRenamePath, o.PendingRenamePath, StringComparison.Ordinal)
            && SetEqualsOrdinal(SelectedPaths, o.SelectedPaths)
            && SetEqualsOrdinal(CutPaths, o.CutPaths)
            && SnapshotMatches(_lastColumns, o.Columns)
            && ReferenceEquals(ThumbnailService, o.ThumbnailService)
            && ReferenceEquals(Settings, o.Settings)
            && ReferenceEquals(TagService, o.TagService)
            && ReferenceEquals(MetadataService, o.MetadataService);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component next)
    {
        if (next is not MillerColumnsView o) return;
        var prevPendingRename = PendingRenamePath;
        Columns = o.Columns;
        ActiveColumnIndex = o.ActiveColumnIndex;
        PeekingColumnIndex = o.PeekingColumnIndex;
        SelectedEntry = o.SelectedEntry;
        SelectedPaths = o.SelectedPaths;
        IsInlineDetailVisible = o.IsInlineDetailVisible;
        IsPaneFocused = o.IsPaneFocused;
        SetInlinePreviewVisibility(o.InlinePreviewLiveEnabled, o.InlinePreviewOccluded);
        IsBrowseOnly = o.IsBrowseOnly;
        IsReadOnly = o.IsReadOnly;
        IsArchiveView = o.IsArchiveView;
        PendingRenamePath = o.PendingRenamePath;
        CutPaths = o.CutPaths;
        CanExpandEntry = o.CanExpandEntry;
        ThumbnailService = o.ThumbnailService;
        Settings = o.Settings;
        TagService = o.TagService;
        MetadataService = o.MetadataService;
        OnSelectEntry = o.OnSelectEntry;
        OnOpenEntry = o.OnOpenEntry;
        OnBlankClick = o.OnBlankClick;
        OnContextMenu = o.OnContextMenu;
        OnRetryColumn = o.OnRetryColumn;
        OnFoldedColumnClick = o.OnFoldedColumnClick;
        OnSpringLoad = o.OnSpringLoad;
        OnDropFiles = o.OnDropFiles;
        OnMoveFocusLeft = o.OnMoveFocusLeft;
        OnMoveFocusRight = o.OnMoveFocusRight;
        OnSelectRowIndex = o.OnSelectRowIndex;
        OnPreview = o.OnPreview;
        OnRename = o.OnRename;
        OnRenameCommitted = o.OnRenameCommitted;
        OnRenameCancelled = o.OnRenameCancelled;
        OnFindPreviewPlugin = o.OnFindPreviewPlugin;
        OnAccessDenied = o.OnAccessDenied;
        OnBind = o.OnBind;

        if (string.IsNullOrEmpty(PendingRenamePath)
            && (!string.IsNullOrEmpty(prevPendingRename) || !string.IsNullOrEmpty(_lastPendingRenamePath)))
        {
            _lastPendingRenamePath = null;
            if (_editingEntry != null)
                ClearEditingState(suppressSlowRename: true, restoreFocus: true, invokeCancelled: false, requestRepaint: false);
        }

        if ((IsMounted || _isMountedLifecycle) && !ReferenceEquals(_subscribedSettings, ResolveSettings()))
            RebindSettingsSubscription();

        SyncTruncationModeCache();
        _paintVersion++;
        if (IsMounted)
        {
            ObserveCloudEntries();
            OnBind?.Invoke(this);
            ScheduleViewportMeasure();
            Invalidate();
        }
    }

    private static bool SetEqualsOrdinal(IReadOnlySet<string>? a, IReadOnlySet<string>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return false;
        return a.Count == b.Count && a.SetEquals(b);
    }

    private static bool SnapshotMatches(List<ColumnData> snapshot, IReadOnlyList<MillerColumnState>? next)
    {
        if (next == null) return snapshot.Count == 0;
        if (snapshot.Count != next.Count) return false;
        for (var i = 0; i < snapshot.Count; i++)
        {
            var prev = snapshot[i];
            var cur = next[i];
            if (prev.Index != cur.Index
                || prev.IsLoading != cur.IsLoading
                || prev.HasError != cur.HasError
                || prev.IsRoot != cur.IsRoot
                || !string.Equals(prev.DirectoryPath, cur.DirectoryPath ?? string.Empty, StringComparison.Ordinal)
                || !string.Equals(prev.ExpandedChildPath, cur.ExpandedChildPath, StringComparison.Ordinal)
                || !string.Equals(prev.ErrorMessage, cur.ErrorMessage, StringComparison.Ordinal)
                || !EntriesEquivalent(prev.Items, cur.Entries ?? []))
            {
                return false;
            }
        }
        return true;
    }

    private static bool EntriesEquivalent(IReadOnlyList<FileSystemEntry> a, IReadOnlyList<FileSystemEntry> b)
    {
        if (ReferenceEquals(a, b)) return true;
        var count = a.Count;
        if (count != b.Count) return false;
        for (var i = 0; i < count; i++)
        {
            if (!ReferenceEquals(a[i], b[i]))
                return false;
        }
        return true;
    }

    protected override void OnMount()
    {
        base.OnMount();
        _isMountedLifecycle = true;
        _skeletonFallbackCts = new CancellationTokenSource();
        RebindSettingsSubscription();
        var middleMode = ResolveMiddleTruncationMode();
        if (middleMode != _lastMiddleTruncationMode)
        {
            _lastMiddleTruncationMode = middleMode;
            _textLayoutCache.Clear();
            RequestFastRepaintAll();
        }
        SvgIconCache.FolderStyleChanged += OnFolderStyleChanged;
        _themeChangedHandler = _ =>
        {
            _textLayoutCache.Clear();
            RequestFastRepaintAll();
            if (IsMounted) Invalidate();
        };
        ThemeStylesheet.Changed += _themeChangedHandler;
        OnBind?.Invoke(this);
        ObserveCloudEntries();
        ScheduleViewportMeasure();
        if (_animRunning && _animCts == null)
            StartAnimationLoop();
    }

    protected override void OnUnmount()
    {
        _isMountedLifecycle = false;
        ReleaseInlinePreviewPanel();
        DetachSettingsSubscription();
        OnBind?.Invoke(null);
        CancelPendingSlowRename();
        StopAnimationLoop();
        StopCloudWaveTimer();
        ClearObservedCloudEntries();
        var skelCts = _skeletonFallbackCts;
        _skeletonFallbackCts = null;
        if (skelCts != null)
        {
            try { skelCts.Cancel(); } catch (ObjectDisposedException) { }
            skelCts.Dispose();
        }
        _loadingStartTicks.Clear();
        _skeletonTimerScheduled.Clear();
        _typeIconCache.Clear();
        _thumbFailedTicks.Clear();
        Interlocked.Exchange(ref _repaintCoalesce, 0);
        SvgIconCache.FolderStyleChanged -= OnFolderStyleChanged;
        if (_themeChangedHandler != null)
            ThemeStylesheet.Changed -= _themeChangedHandler;
        _themeChangedHandler = null;
        _hoverOpen.Dispose();
        foreach (var sb in _columnScrollBars.Values) sb.Dispose();
        _columnScrollBars.Clear();
        ReleaseResizeCapture();
        _textLayoutCache.Clear();
        _textLayoutCacheEngine = null;
        _lastTextEngine = null;
        _ownedPhotoCoverService?.ClearPortfolioCache();
        base.OnUnmount();
    }

    // ------------------------------------------------------------------
    // Inline rename API (1:1 parity with FastFileListView & legacy Miller)
    // ------------------------------------------------------------------

    public void BeginInlineRename(int colIndex, FileSystemEntry entry)
    {
        if (!CanRenameEntry(entry)) return;
        if (colIndex < 0 || colIndex >= _lastColumns.Count)
        {
            var snapshot = SnapshotColumns();
            if (colIndex < 0 || colIndex >= snapshot.Count) return;
            _lastColumns = snapshot;
        }
        CancelPendingSlowRename();
        StartEditing(colIndex, entry, _lastColumns[colIndex].DirectoryPath, scrollIntoView: true);
        _paintVersion++;
        if (IsMounted) Invalidate();
    }

    public void CancelInlineRename()
    {
        if (_finishingRename) return;
        CancelPendingSlowRename();
        var hadEditingOrPending = _editingEntry != null
            || !string.IsNullOrEmpty(_lastPendingRenamePath)
            || !string.IsNullOrEmpty(PendingRenamePath);
        SuppressSlowRename(_editingEntry?.FullPath ?? PendingRenamePath);
        if (!hadEditingOrPending) return;
        ClearEditingState(suppressSlowRename: false, restoreFocus: true, invokeCancelled: true, requestRepaint: true);
    }

    private bool CanRenameEntry(FileSystemEntry? entry)
        => !IsBrowseOnly && !IsReadOnly && !IsArchiveView && FastFileListView.CanExplicitlyRenameEntry(entry);

    private bool CanSlowRenameEntry(FileSystemEntry? entry)
        => !IsBrowseOnly && !IsReadOnly && !IsArchiveView && entry != null && !entry.IsVirtual;

    private void TriggerRename(int colIndex, FileSystemEntry entry)
    {
        if (!CanRenameEntry(entry)) return;
        CancelPendingSlowRename();
        if (OnRename != null)
            OnRename(entry);
        else
            BeginInlineRename(colIndex, entry);
    }

    private void StartEditing(int colIndex, FileSystemEntry entry, string columnDir, bool scrollIntoView)
    {
        _editingEntry = entry;
        _editingColumnIndex = colIndex;
        _editingColumnDir = columnDir ?? string.Empty;
        _editingDraft = entry.Name;
        _renameAutoFocusedPath = null;
        _renameSelectionAppliedPath = null;
        _suppressNextEnter = false;
        _suppressBlurCommit = false;
        if (scrollIntoView && colIndex >= 0 && colIndex < _lastColumns.Count)
        {
            var items = _lastColumns[colIndex].Items;
            var idx = FindIndex(items, entry.FullPath);
            if (idx >= 0)
                EnsureRowVisible(_lastColumns[colIndex].DirectoryPath, idx, items.Count);
        }
    }

    private void ClearEditingState(bool suppressSlowRename, bool restoreFocus, bool invokeCancelled, bool requestRepaint)
    {
        if (_finishingRename) return;
        _finishingRename = true;
        var prevPath = _editingEntry?.FullPath ?? PendingRenamePath;
        var focusCol = _editingColumnIndex >= 0 ? _editingColumnIndex : ActiveColumnIndex;
        _suppressBlurCommit = true;
        try
        {
            if (suppressSlowRename)
                SuppressSlowRename(prevPath);
            _editingEntry = null;
            _editingColumnIndex = -1;
            _editingColumnDir = string.Empty;
            _editingDraft = string.Empty;
            _lastPendingRenamePath = null;
            _renameAutoFocusedPath = null;
            _renameSelectionAppliedPath = null;
            _suppressNextEnter = false;

            if (invokeCancelled)
                OnRenameCancelled?.Invoke();
            if (restoreFocus)
                RestoreColumnFocus(focusCol);
            if (requestRepaint)
            {
                _paintVersion++;
                if (IsMounted) Invalidate();
            }
        }
        finally
        {
            _finishingRename = false;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => _suppressBlurCommit = false);
        }
    }

    private void CommitInlineRename()
    {
        if (_finishingRename || _editingEntry == null) return;
        _finishingRename = true;
        _suppressBlurCommit = true;
        CancelPendingSlowRename();
        var entry = _editingEntry;
        var colIdx = _editingColumnIndex;
        var colDir = _editingColumnDir;
        var trimmed = _editingDraft.Trim();
        var validTarget = CanRenameEntry(entry)
            && colIdx >= 0
            && colIdx < _lastColumns.Count
            && PathsEqual(_lastColumns[colIdx].DirectoryPath, colDir)
            && FindIndex(_lastColumns[colIdx].Items, entry.FullPath) is var currentIdx
            && currentIdx >= 0
            && FastFileListView.IsSameRenameIdentity(entry, _lastColumns[colIdx].Items[currentIdx]);
        try
        {
            SuppressSlowRename(entry.FullPath);
            _editingEntry = null;
            _editingColumnIndex = -1;
            _editingColumnDir = string.Empty;
            _editingDraft = string.Empty;
            _lastPendingRenamePath = null;
            _renameAutoFocusedPath = null;
            _renameSelectionAppliedPath = null;
            _suppressNextEnter = false;

            if (!validTarget || string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, entry.Name, StringComparison.Ordinal))
                OnRenameCancelled?.Invoke();
            else
                OnRenameCommitted?.Invoke(entry, trimmed);

            RestoreColumnFocus(colIdx);
            _paintVersion++;
            if (IsMounted) Invalidate();
        }
        finally
        {
            _finishingRename = false;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => _suppressBlurCommit = false);
        }
    }

    private void RestoreColumnFocus(int colIndex)
    {
        if (!IsMounted || _lastColumns.Count == 0) return;
        var target = colIndex >= 0 && colIndex < _lastColumns.Count
            ? colIndex
            : Math.Clamp(ActiveColumnIndex, 0, _lastColumns.Count - 1);
        if (_columnRefs.TryGetValue(target, out var colRef) && colRef.Current is { } el)
        {
            _focusedColumnIndex = target;
            el.Focus();
        }
    }

    private void SuppressSlowRename(string? path)
    {
        _suppressSlowRenamePath = path;
        _suppressSlowRenameUntilMs = Environment.TickCount64 + SlowRenameCooldownMs;
    }

    private bool IsSlowRenameSuppressed(string path)
        => Environment.TickCount64 < _suppressSlowRenameUntilMs
            && (string.IsNullOrEmpty(_suppressSlowRenamePath) || PathsEqual(_suppressSlowRenamePath, path));

    private void CancelPendingSlowRename()
    {
        var cts = _slowRenameCts;
        _slowRenameCts = null;
        if (cts == null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private void ScheduleSlowRename(int colIndex, FileSystemEntry entry, string colDir)
    {
        if (!CanSlowRenameEntry(entry) || _editingEntry != null || IsSlowRenameSuppressed(entry.FullPath))
            return;
        CancelPendingSlowRename();
        var cts = new CancellationTokenSource();
        _slowRenameCts = cts;
        var token = cts.Token;
        var targetPath = entry.FullPath;
        var delayMs = Math.Max(400, FileDragService.DoubleClickIntervalMs);
        var task = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(_slowRenameCts, cts)) return;
                    _slowRenameCts = null;
                    cts.Dispose();
                    if (token.IsCancellationRequested || !IsMounted) return;
                    if (IsBrowseOnly || IsReadOnly || IsArchiveView || _editingEntry != null) return;
                    if (_dragPending || FileDragService.IsInternalDragActive) return;
                    if (ActiveColumnIndex != colIndex || IsSlowRenameSuppressed(targetPath)) return;
                    if (colIndex < 0 || colIndex >= _lastColumns.Count) return;
                    var col = _lastColumns[colIndex];
                    if (!PathsEqual(col.DirectoryPath, colDir)) return;
                    var idx = FindIndex(col.Items, targetPath);
                    if (idx < 0) return;
                    var match = col.Items[idx];
                    if (!CanSlowRenameEntry(match)) return;
                    if (!IsSingleSelected(colIndex, match.FullPath)) return;
                    TriggerRename(colIndex, match);
                });
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        });
        GC.KeepAlive(task);
    }

    private bool IsSingleSelected(int colIndex, string fullPath)
    {
        if (ActiveColumnIndex != colIndex) return false;
        if (SelectedPaths != null)
            return SelectedPaths.Count == 1 && SelectedPaths.Contains(fullPath);
        return SelectedEntry != null && PathsEqual(SelectedEntry.FullPath, fullPath);
    }

    private void SyncRenameState(List<ColumnData> columns)
    {
        if (IsBrowseOnly || IsReadOnly || IsArchiveView)
        {
            CancelPendingSlowRename();
            var hadState = _editingEntry != null || !string.IsNullOrEmpty(_lastPendingRenamePath);
            _lastPendingRenamePath = null;
            if (hadState && _editingEntry != null)
                ClearEditingState(suppressSlowRename: false, restoreFocus: false, invokeCancelled: false, requestRepaint: false);
            return;
        }

        if (string.IsNullOrEmpty(PendingRenamePath))
        {
            if (!string.IsNullOrEmpty(_lastPendingRenamePath))
            {
                _lastPendingRenamePath = null;
                if (_editingEntry != null)
                    ClearEditingState(suppressSlowRename: true, restoreFocus: true, invokeCancelled: false, requestRepaint: false);
            }
        }
        else if (!string.Equals(PendingRenamePath, _lastPendingRenamePath, StringComparison.Ordinal))
        {
            var found = FindColumnAndEntryByPath(columns, PendingRenamePath);
            if (found is { } match)
            {
                _lastPendingRenamePath = PendingRenamePath;
                if (CanRenameEntry(match.Entry)
                    && (!match.Entry.IsVirtual || string.Equals(PendingRenamePath, match.Entry.FullPath, StringComparison.Ordinal)))
                {
                    StartEditing(match.ColumnIndex, match.Entry, columns[match.ColumnIndex].DirectoryPath, scrollIntoView: true);
                }
                else if (_editingEntry != null)
                {
                    CancelPendingSlowRename();
                    ClearEditingState(suppressSlowRename: true, restoreFocus: false, invokeCancelled: true, requestRepaint: false);
                }
            }
            else if (columns.All(c => !c.IsLoading))
            {
                _lastPendingRenamePath = PendingRenamePath;
                if (_editingEntry != null)
                {
                    CancelPendingSlowRename();
                    ClearEditingState(suppressSlowRename: true, restoreFocus: false, invokeCancelled: true, requestRepaint: false);
                }
            }
        }

        if (_editingEntry != null)
        {
            var stillValid = false;
            if (_editingColumnIndex >= 0
                && _editingColumnIndex < columns.Count
                && PathsEqual(columns[_editingColumnIndex].DirectoryPath, _editingColumnDir))
            {
                var currentIdx = FindIndex(columns[_editingColumnIndex].Items, _editingEntry.FullPath);
                if (currentIdx >= 0)
                {
                    var current = columns[_editingColumnIndex].Items[currentIdx];
                    stillValid = CanRenameEntry(current)
                        && FastFileListView.IsSameRenameIdentity(_editingEntry, current);
                }
            }
            if (!stillValid)
            {
                CancelPendingSlowRename();
                ClearEditingState(suppressSlowRename: true, restoreFocus: false, invokeCancelled: true, requestRepaint: false);
            }
        }
    }

    private (int ColumnIndex, FileSystemEntry Entry)? FindColumnAndEntryByPath(List<ColumnData> columns, string path)
    {
        if (ActiveColumnIndex >= 0 && ActiveColumnIndex < columns.Count)
        {
            var activeIdx = FindIndex(columns[ActiveColumnIndex].Items, path);
            if (activeIdx >= 0)
                return (ActiveColumnIndex, columns[ActiveColumnIndex].Items[activeIdx]);
        }
        for (var c = columns.Count - 1; c >= 0; c--)
        {
            if (c == ActiveColumnIndex) continue;
            var idx = FindIndex(columns[c].Items, path);
            if (idx >= 0)
                return (c, columns[c].Items[idx]);
        }
        return null;
    }

    private float MeasureRenameTextWidth(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        if (_lastTextEngine is { } engine)
        {
            try
            {
                var style = new ParagraphStyle
                {
                    TextAlign = TextAlign.Left,
                    MaxLines = 1,
                    Ellipsis = null,
                    TextStyle = new TextStyle { FontSize = 13f }
                };
                return engine.CreateLayout(text, style, 100000f).Width;
            }
            catch { }
        }
        return EstimateTextWidth(text);
    }

    private void ScheduleRenameInputFocus(FileSystemEntry editingEntry, string editingPath, int stemLen, int attempt = 0)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || !ReferenceEquals(_editingEntry, editingEntry) || !string.Equals(_editingEntry.FullPath, editingPath, StringComparison.Ordinal))
                return;
            if (_renameInputRef.Current is { } el)
            {
                if (!el.IsFocused)
                    el.Focus();
                if (!string.Equals(_renameSelectionAppliedPath, editingPath, StringComparison.Ordinal)
                    && el is InputElement inputEl)
                {
                    _renameSelectionAppliedPath = editingPath;
                    inputEl.SetSelectionRange(0, Math.Clamp(stemLen, 0, _editingDraft.Length));
                }
            }
            else if (attempt < 2)
            {
                ScheduleRenameInputFocus(editingEntry, editingPath, stemLen, attempt + 1);
            }
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnFolderStyleChanged()
    {
        _ownedPhotoCoverService?.ClearPortfolioCache();
        PostRepaintAllIfMounted();
    }

    internal void PostRepaintAllIfMounted()
    {
        if (Interlocked.CompareExchange(ref _repaintCoalesce, 1, 0) != 0)
            return;
        CoalescedRepaintPostCount++;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _repaintCoalesce, 0);
            if (IsMounted) RequestFastRepaintAll();
        });
    }

    private void RequestFastRepaintAll()
    {
        FastRepaintRequestCountForTest++;
        _paintVersion++;
        var markedAny = false;
        foreach (var colRef in _columnRefs.Values)
        {
            if (colRef.Current is { } el)
            {
                el.MarkDirty(ElementDirtyFlags.Paint);
                markedAny = true;
            }
        }
        if (!markedAny && IsMounted) Invalidate();
    }

    private void RequestColumnRepaint(int colIndex)
    {
        _paintVersion++;
        if (_columnRefs.TryGetValue(colIndex, out var colRef) && colRef.Current is { } el)
        {
            el.MarkDirty(ElementDirtyFlags.Paint);
            return;
        }
        if (IsMounted) Invalidate();
    }

    private Ref<Element> GetColumnRef(int colIndex)
    {
        if (!_columnRefs.TryGetValue(colIndex, out var r))
        {
            r = new Ref<Element>();
            _columnRefs[colIndex] = r;
        }
        return r;
    }

    private void ScheduleViewportMeasure()
    {
        if (_measureQueued || !IsMounted) return;
        _measureQueued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _measureQueued = false;
            if (!IsMounted || _viewportRef.Current is not { } el) return;
            var rect = el.GetBoundingClientRect();
            if (rect.Width > 1f && MathF.Abs(rect.Width - _measuredViewportWidth) > 0.5f)
            {
                _measuredViewportWidth = rect.Width;
                Invalidate();
            }
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void CheckViewportWidthChanged()
    {
        if (_measureQueued || !IsMounted || _viewportRef.Current is not { } el) return;
        var w = el.GetBoundingClientRect().Width;
        if (w > 1f && MathF.Abs(w - _measuredViewportWidth) > 0.5f)
            ScheduleViewportMeasure();
    }

    private FolderPhotoCoverService? GetPhotoCoverService()
    {
        if (ThumbnailService == null) return null;
        if (_ownedPhotoCoverService == null || !ReferenceEquals(_ownedPhotoCoverThumbService, ThumbnailService))
        {
            _ownedPhotoCoverService?.ClearPortfolioCache();
            _ownedPhotoCoverThumbService = ThumbnailService;
            _ownedPhotoCoverService = new FolderPhotoCoverService(ThumbnailService);
        }
        return _ownedPhotoCoverService;
    }

    private void EnsureDefaultWidthLoaded()
    {
        if (_defaultWidthLoaded) return;
        if (Settings != null)
        {
            var saved = Settings.Get(ColumnWidthSettingKey, (int)DefaultColumnWidth);
            _defaultColumnWidth = Math.Clamp(saved, MinColumnWidth, MaxColumnWidth);
            _defaultWidthLoaded = true;
        }
    }

    private void PersistColumnWidth(float width)
    {
        var clamped = Math.Clamp(width, MinColumnWidth, MaxColumnWidth);
        _defaultColumnWidth = clamped;
        _defaultWidthLoaded = true;
        Settings?.Set(ColumnWidthSettingKey, (int)Math.Round(clamped));
    }

    private ISettingsService? ResolveSettings()
        => Settings ?? App.Services?.GetService<ISettingsService>();

    private bool ResolveMiddleTruncationMode()
    {
        var raw = ResolveSettings()?.Get(TruncationModeSettingKey);
        if (string.IsNullOrWhiteSpace(raw)) return true;
        return !string.Equals(raw.Trim(), "End", StringComparison.OrdinalIgnoreCase);
    }

    private void SyncTruncationModeCache()
    {
        var middle = ResolveMiddleTruncationMode();
        if (middle != _lastMiddleTruncationMode)
        {
            _lastMiddleTruncationMode = middle;
            _textLayoutCache.Clear();
        }
    }

    private void RebindSettingsSubscription()
    {
        DetachSettingsSubscription();
        var settings = ResolveSettings();
        if (settings == null) return;
        var generation = Interlocked.Increment(ref _settingsSubscriptionGeneration);
        Action<string> handler = key => OnSettingChanged(key, generation, settings);
        Volatile.Write(ref _subscribedSettings, settings);
        Volatile.Write(ref _settingsChangedHandler, handler);
        settings.SettingChanged += handler;
    }

    private void DetachSettingsSubscription()
    {
        Interlocked.Increment(ref _settingsSubscriptionGeneration);
        var subscribed = Interlocked.Exchange(ref _subscribedSettings, null);
        var handler = Interlocked.Exchange(ref _settingsChangedHandler, null);
        if (subscribed != null && handler != null)
            subscribed.SettingChanged -= handler;
    }

    private void OnSettingChanged(string key, int generation, ISettingsService sourceSettings)
    {
        if (!string.Equals(key, TruncationModeSettingKey, StringComparison.OrdinalIgnoreCase))
            return;
        if (Volatile.Read(ref _settingsSubscriptionGeneration) != generation
            || !ReferenceEquals(Volatile.Read(ref _subscribedSettings), sourceSettings))
        {
            return;
        }

        var onUiThread = CheckUiThreadAccessForTesting?.Invoke()
            ?? Avalonia.Threading.Dispatcher.UIThread.CheckAccess();
        if (onUiThread)
        {
            ApplyTruncationModeSettingChange(generation, sourceSettings);
        }
        else
        {
            Action apply = () => ApplyTruncationModeSettingChange(generation, sourceSettings);
            if (PostToUiThreadForTesting != null)
                PostToUiThreadForTesting(apply);
            else
                Avalonia.Threading.Dispatcher.UIThread.Post(apply);
        }
    }

    private void ApplyTruncationModeSettingChange(int generation, ISettingsService sourceSettings)
    {
        if ((!IsMounted && !_isMountedLifecycle)
            || Volatile.Read(ref _settingsSubscriptionGeneration) != generation
            || !ReferenceEquals(Volatile.Read(ref _subscribedSettings), sourceSettings))
        {
            return;
        }

        var nextMode = ResolveMiddleTruncationMode();
        if (nextMode == _lastMiddleTruncationMode)
            return;

        _lastMiddleTruncationMode = nextMode;
        _textLayoutCache.Clear();
        RequestFastRepaintAll();
    }

    /// <summary>
    /// Exact float port of Avalonia <c>MillerColumnsView.ComputeStackedLayout</c>.
    /// Fits all panes inside <paramref name="viewportWidth"/> with zero horizontal overflow:
    /// when the rightmost pane is active, earlier columns fold left-heavy;
    /// when an earlier column is focused, deeper panes slide rightward and fold right-heavy.
    /// </summary>
    public static (float[] PaneX, float DetailWidth) ComputeStackedLayout(
        IReadOnlyList<float> columnWidths,
        bool detailVisible,
        float viewportWidth,
        float stackOverlap = StackOverlap,
        float minDetailWidth = MinDetailPaneWidth,
        float minFoldedSpine = MinFoldedSpineWidth,
        int activePaneIndex = -1)
    {
        var colCount = columnWidths.Count;
        if (colCount == 0) return ([], 0f);

        var paneCount = colCount + (detailVisible ? 1 : 0);
        var activeIndex = activePaneIndex < 0 ? paneCount - 1 : Math.Clamp(activePaneIndex, 0, paneCount - 1);
        var steps = new float[Math.Max(0, paneCount - 1)];
        for (var i = 0; i < steps.Length; i++)
            steps[i] = MathF.Max(0f, columnWidths[i] - stackOverlap);

        if (!float.IsFinite(viewportWidth) || viewportWidth <= 0f)
        {
            var flat = new float[paneCount];
            for (var i = 1; i < paneCount; i++)
                flat[i] = flat[i - 1] + steps[i - 1];
            return (flat, detailVisible ? minDetailWidth : 0f);
        }

        var detailWidth = 0f;
        if (detailVisible)
        {
            var colsAdvance = 0f;
            for (var i = 0; i < colCount; i++)
                colsAdvance += MathF.Max(0f, columnWidths[i] - stackOverlap);
            var naturalRemaining = viewportWidth - colsAdvance;
            if (naturalRemaining >= minDetailWidth)
            {
                detailWidth = naturalRemaining;
            }
            else
            {
                var minAllowedBySpines = MathF.Max(140f, viewportWidth - colCount * minFoldedSpine);
                var preferredMin = MathF.Min(minDetailWidth, MathF.Max(220f, viewportWidth * 0.42f));
                detailWidth = MathF.Max(naturalRemaining, MathF.Min(preferredMin, minAllowedBySpines));
                detailWidth = Math.Clamp(detailWidth, MathF.Min(140f, viewportWidth), viewportWidth);
            }
        }

        var lastWidth = detailVisible ? detailWidth : MathF.Min(columnWidths[colCount - 1], viewportWidth);
        var totalSteps = 0f;
        for (var i = 0; i < steps.Length; i++)
            totalSteps += steps[i];
        var excess = totalSteps + lastWidth - viewportWidth;

        var paneX = new float[paneCount];
        if (excess <= 0.01f || steps.Length == 0)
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

        var leftSteps = new float[activeIndex];
        var leftNatural = 0f;
        for (var i = 0; i < activeIndex; i++)
        {
            leftSteps[i] = steps[i];
            leftNatural += steps[i];
        }

        var activeStep = MathF.Min(steps[activeIndex], viewportWidth);
        var rightCount = paneCount - 1 - activeIndex;
        var rightVis = new float[rightCount];
        var rightNatural = 0f;
        for (var r = 0; r < rightCount; r++)
        {
            var paneIdx = activeIndex + 1 + r;
            rightVis[r] = paneIdx < paneCount - 1 ? steps[paneIdx] : lastWidth;
            rightNatural += rightVis[r];
        }

        var minRightTotal = MathF.Min(rightNatural, rightCount * minFoldedSpine);
        var maxLeftAllowed = MathF.Max(0f, viewportWidth - activeStep - minRightTotal);
        if (leftNatural > maxLeftAllowed && leftSteps.Length > 0)
            FoldProgressively(leftSteps, leftNatural - maxLeftAllowed, minFoldedSpine, rightHeavy: false);

        var leftUsed = 0f;
        for (var i = 0; i < leftSteps.Length; i++)
        {
            paneX[i + 1] = paneX[i] + leftSteps[i];
            leftUsed += leftSteps[i];
        }

        var rightStart = leftUsed + activeStep;
        var rightSpace = MathF.Max(0f, viewportWidth - rightStart);
        var rightExcess = rightNatural - rightSpace;
        if (rightExcess > 0.01f && rightVis.Length > 0)
            FoldProgressively(rightVis, rightExcess, minFoldedSpine, rightHeavy: true);

        paneX[activeIndex + 1] = rightStart;
        for (var r = 0; r < rightVis.Length - 1; r++)
            paneX[activeIndex + 2 + r] = paneX[activeIndex + 1 + r] + rightVis[r];

        return (paneX, detailWidth);
    }

    private static void FoldProgressively(float[] values, float excess, float minSpine, bool rightHeavy)
    {
        var count = values.Length;
        var folds = new float[count];
        var remaining = excess;

        AllocateFold(values, folds, ref remaining, minSpine, rightHeavy);
        if (remaining > 0.1f)
            AllocateFold(values, folds, ref remaining, MathF.Min(8f, minSpine), rightHeavy);
        if (remaining > 0.1f)
            AllocateFold(values, folds, ref remaining, 0f, rightHeavy);

        for (var i = 0; i < count; i++)
            values[i] = MathF.Max(0f, values[i] - folds[i]);
    }

    private static void AllocateFold(float[] values, float[] folds, ref float remaining, float floorSpine, bool rightHeavy)
    {
        var count = values.Length;
        for (var iter = 0; iter < count && remaining > 0.05f; iter++)
        {
            var weightSum = 0f;
            for (var i = 0; i < count; i++)
            {
                var available = MathF.Max(0f, values[i] - folds[i] - floorSpine);
                if (available > 0.01f)
                    weightSum += MathF.Pow(rightHeavy ? i + 1 : count - i, 2.2f);
            }
            if (weightSum <= 0f) break;

            var applied = 0f;
            var hitCap = false;
            for (var i = 0; i < count; i++)
            {
                var available = MathF.Max(0f, values[i] - folds[i] - floorSpine);
                if (available <= 0.01f) continue;
                var weight = MathF.Pow(rightHeavy ? i + 1 : count - i, 2.2f);
                var share = remaining * (weight / weightSum);
                var delta = MathF.Min(available, share);
                if (delta < share - 0.001f) hitCap = true;
                folds[i] += delta;
                applied += delta;
            }
            remaining -= applied;
            if (!hitCap || applied < 0.01f) break;
        }
    }

    private static (float DimOpacity, bool InterceptClick) ComputeFoldChrome(
        float x,
        float width,
        float nextX,
        float viewportWidth,
        bool isFocusedPane)
    {
        var leftEdge = MathF.Max(0f, x);
        var maxRight = viewportWidth > 0f ? viewportWidth : float.PositiveInfinity;
        var rightEdge = MathF.Min(maxRight, nextX);
        var visibleWidth = MathF.Max(0f, rightEdge - leftEdge);
        var foldAmount = MathF.Max(0f, width - visibleWidth);
        var maxFoldSpan = MathF.Max(1f, width - MinFoldedSpineWidth);
        var progress = Math.Clamp((foldAmount - StackOverlap) / maxFoldSpan, 0f, 1f);
        var interceptClick = !isFocusedPane && foldAmount > FoldInterceptThreshold && visibleWidth > 0.5f;
        var dimOpacity = !isFocusedPane && visibleWidth > 0.5f && foldAmount > FoldInterceptThreshold
            ? progress * MaxFoldDimOpacity
            : 0f;
        return (dimOpacity, interceptClick);
    }

    internal static bool StepSpring(ref float x, ref float v, float target, float omega, float dt)
    {
        var diff = x - target;
        if (MathF.Abs(diff) < 0.15f && MathF.Abs(v) < 1.5f)
        {
            x = target;
            v = 0f;
            return false;
        }
        var exp = MathF.Exp(-omega * dt);
        var temp = (v + omega * diff) * dt;
        v = (v - omega * temp) * exp;
        x = target + (diff + temp) * exp;
        return true;
    }

    internal void SetViewportWidthForTesting(float width)
        => _measuredViewportWidth = width;

    private float ResolveViewportWidth()
    {
        if (_measuredViewportWidth > 1f)
            return _measuredViewportWidth;
        if (_viewportRef.Current is { } vpEl)
        {
            var measured = vpEl.GetBoundingClientRect().Width;
            if (measured > 1f)
            {
                _measuredViewportWidth = measured;
                return measured;
            }
        }
        return 0f;
    }

    private void StartAnimationLoop()
    {
        if (_animRunning && (_animCts != null || !IsMounted))
            return;

        _animRunning = true;
        Volatile.Write(ref _animRunningFlag, 1);
        _firstAnimFrame = true;
        _lastAnimTimestamp = Stopwatch.GetTimestamp();

        if (!IsMounted)
            return;

        var old = _animCts;
        var cts = new CancellationTokenSource();
        _animCts = cts;
        if (old != null)
        {
            try { old.Cancel(); } catch (ObjectDisposedException) { }
        }

        var generation = ++_animGeneration;
        var task = RunAnimationLoopAsync(generation, cts);
        GC.KeepAlive(task);
    }

    private void StopAnimationLoop()
    {
        _animGeneration++;
        _animRunning = false;
        Volatile.Write(ref _animRunningFlag, 0);
        var old = _animCts;
        _animCts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void StopAnimationAndSnap()
    {
        StopAnimationLoop();
        _exitingPanes.Clear();
        for (var i = 0; i < _animSlots.Count; i++)
        {
            var slot = _animSlots[i];
            slot.CurrentX = slot.TargetX;
            slot.VelocityX = 0f;
            slot.CurrentDimOpacity = slot.TargetDimOpacity;
        }
        if (_detailWasVisible)
        {
            _detailCurrentX = _detailTargetX;
            _detailVelocityX = 0f;
            _detailCurrentWidth = _detailTargetWidth;
            _detailCurrentDim = _detailTargetDim;
        }
        _detailExiting = false;
        _detailExitingEntry = null;
        _detailExitElapsed = 0f;
    }

    private async Task RunAnimationLoopAsync(int generation, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var pending = 0;
        try
        {
            while (!token.IsCancellationRequested
                && Volatile.Read(ref _animRunningFlag) != 0
                && _animGeneration == generation)
            {
                await Task.Delay(12, token).ConfigureAwait(false);
                if (token.IsCancellationRequested
                    || Volatile.Read(ref _animRunningFlag) == 0
                    || _animGeneration != generation)
                    return;

                if (Interlocked.CompareExchange(ref pending, 1, 0) != 0)
                    continue;

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    Interlocked.Exchange(ref pending, 0);
                    if (_animGeneration != generation
                        || !IsMounted
                        || Volatile.Read(ref _animRunningFlag) == 0)
                        return;

                    if (PrefersReducedMotion)
                    {
                        StopAnimationAndSnap();
                        Invalidate();
                        return;
                    }

                    var now = Stopwatch.GetTimestamp();
                    float dt;
                    if (_firstAnimFrame)
                    {
                        _firstAnimFrame = false;
                        dt = 1f / 60f;
                    }
                    else
                    {
                        dt = (float)Stopwatch.GetElapsedTime(_lastAnimTimestamp, now).TotalSeconds;
                        dt = Math.Clamp(dt > 0f ? dt : 1f / 60f, 1f / 240f, MaxFrameDtSeconds);
                    }
                    _lastAnimTimestamp = now;

                    AdvanceAnimationStep(dt);
                    Invalidate();
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (ReferenceEquals(_animCts, cts))
                _animCts = null;
            cts.Dispose();
        }
    }

    internal bool AdvanceAnimationStep(float dt)
    {
        var clampedDt = Math.Clamp(dt > 0f ? dt : 1f / 60f, 1f / 240f, MaxFrameDtSeconds);
        var viewportWidth = ResolveViewportWidth();
        var anyMoving = false;

        for (var i = 0; i < _animSlots.Count; i++)
        {
            var slot = _animSlots[i];
            if (StepSpring(ref slot.CurrentX, ref slot.VelocityX, slot.TargetX, SlideSpringOmega, clampedDt))
                anyMoving = true;
        }

        var detailActive = _detailWasVisible && _animSlots.Count > 0;
        var detailShown = detailActive || _detailExiting;
        var focusedPaneIndex = GetFocusedPaneIndex(_animSlots.Count, detailActive);

        if (detailShown)
        {
            var slideOmega = detailActive ? SlideSpringOmega : ExitSlideSpringOmega;
            var moved = StepSpring(ref _detailCurrentX, ref _detailVelocityX, _detailTargetX, slideOmega, clampedDt);
            var detailFocused = detailActive && focusedPaneIndex == _animSlots.Count;

            if (detailFocused && viewportWidth > 0f)
            {
                _detailCurrentWidth = MathF.Max(_detailTargetWidth, MathF.Max(140f, viewportWidth - _detailCurrentX));
            }
            else if (detailActive)
            {
                _detailCurrentWidth = _detailTargetWidth;
            }

            if (detailActive)
            {
                var liveDetailChrome = ComputeFoldChrome(
                    _detailCurrentX,
                    _detailCurrentWidth,
                    _detailCurrentX + _detailCurrentWidth,
                    viewportWidth,
                    detailFocused);
                _detailCurrentDim = liveDetailChrome.DimOpacity;
                if (moved) anyMoving = true;
            }
            else
            {
                _detailCurrentDim = 0f;
                _detailExitElapsed += clampedDt;
                var offscreen = viewportWidth > 0f && _detailCurrentX >= viewportWidth + 1f;
                if (!moved || offscreen || _detailExitElapsed >= MaxExitDurationSeconds)
                {
                    _detailExiting = false;
                    _detailExitingEntry = null;
                    _detailExitElapsed = 0f;
                    _detailVelocityX = 0f;
                    _detailCurrentDim = 0f;
                }
                else
                {
                    anyMoving = true;
                }
            }
        }

        // Tie recessed dimming live to each covering card's instantaneous CurrentX.
        for (var i = 0; i < _animSlots.Count; i++)
        {
            var slot = _animSlots[i];
            var nextX = i + 1 < _animSlots.Count
                ? _animSlots[i + 1].CurrentX
                : (detailActive ? _detailCurrentX : slot.CurrentX + slot.Width);
            var liveChrome = ComputeFoldChrome(
                slot.CurrentX,
                slot.Width,
                nextX,
                viewportWidth,
                isFocusedPane: i == focusedPaneIndex);
            slot.CurrentDimOpacity = liveChrome.DimOpacity;
        }

        for (var i = _exitingPanes.Count - 1; i >= 0; i--)
        {
            var ex = _exitingPanes[i];
            ex.ExitElapsedSeconds += clampedDt;
            var moved = StepSpring(ref ex.CurrentX, ref ex.VelocityX, ex.TargetX, ExitSlideSpringOmega, clampedDt);
            var offscreen = viewportWidth > 0f && ex.CurrentX >= viewportWidth + 1f;
            if (!moved || offscreen || ex.ExitElapsedSeconds >= MaxExitDurationSeconds)
            {
                _exitingPanes.RemoveAt(i);
            }
            else
            {
                anyMoving = true;
            }
        }

        _animFrameTick++;

        if (!anyMoving)
            StopAnimationLoop();

        return anyMoving;
    }

    private void SyncLoadingTrackers(List<ColumnData> columns)
    {
        if (columns.Count == 0)
        {
            _loadingStartTicks.Clear();
            _skeletonTimerScheduled.Clear();
            return;
        }

        var activeDirs = new HashSet<string>(StringComparer.Ordinal);
        var now = Stopwatch.GetTimestamp();
        for (var i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            activeDirs.Add(col.DirectoryPath);
            if (col.IsLoading)
            {
                if (_loadingStartTicks.TryAdd(col.DirectoryPath, now)
                    && IsMounted
                    && _skeletonTimerScheduled.Add(col.DirectoryPath))
                {
                    var loadingDir = col.DirectoryPath;
                    var loadingColIndex = col.Index;
                    var token = _skeletonFallbackCts?.Token ?? CancellationToken.None;
                    var task = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(SkeletonFallbackDelayMs, token).ConfigureAwait(false);
                            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            {
                                _skeletonTimerScheduled.Remove(loadingDir);
                                if (!IsMounted) return;
                                if (_loadingStartTicks.ContainsKey(loadingDir))
                                    RequestColumnRepaint(loadingColIndex);
                            });
                        }
                        catch (OperationCanceledException) { }
                        catch (ObjectDisposedException) { }
                    });
                    GC.KeepAlive(task);
                }
            }
            else
            {
                _loadingStartTicks.Remove(col.DirectoryPath);
                _skeletonTimerScheduled.Remove(col.DirectoryPath);
            }
        }

        if (_loadingStartTicks.Count > activeDirs.Count)
        {
            foreach (var k in _loadingStartTicks.Keys.Where(k => !activeDirs.Contains(k)).ToList())
            {
                _loadingStartTicks.Remove(k);
                _skeletonTimerScheduled.Remove(k);
            }
        }
    }

    private void SyncAnimationTargets(
        List<ColumnData> prevColumns,
        List<ColumnData> columns,
        float[] widths,
        bool detailVisible,
        float viewportWidth,
        int focusedPaneIndex,
        float[] paneX,
        float detailWidth)
    {
        var reducedMotion = PrefersReducedMotion;
        var isResizing = _resizingTargetColumn >= 0;
        var viewportResized = _hasAnimatedLayout && MathF.Abs(viewportWidth - _lastLayoutViewportWidth) > 0.5f;
        var canAnimate = _hasAnimatedLayout && viewportWidth > 1f && !reducedMotion && !isResizing && !viewportResized;

        var anyTargetChanged = false;
        var prevCount = _animSlots.Count;
        var newCount = columns.Count;

        // 1. Truncated deeper columns -> move into _exitingPanes to slide smoothly off-screen right.
        if (prevCount > newCount)
        {
            for (var i = newCount; i < prevCount; i++)
            {
                var removedSlot = _animSlots[i];
                if (canAnimate && i < prevColumns.Count)
                {
                    var snap = prevColumns[i];
                    var targetExitX = MathF.Max(
                        removedSlot.CurrentX + MathF.Max(110f, removedSlot.Width * 0.45f),
                        viewportWidth + 28f);
                    _exitingPanes.Add(new ExitingColumnPane
                    {
                        Snapshot = snap,
                        CurrentX = removedSlot.CurrentX,
                        VelocityX = removedSlot.VelocityX,
                        TargetX = targetExitX,
                        Width = removedSlot.Width,
                        ExitElapsedSeconds = 0f,
                        ExitId = ++_nextExitId
                    });
                    anyTargetChanged = true;
                }
            }
            _animSlots.RemoveRange(newCount, prevCount - newCount);
        }

        // 2. Existing & newly opened columns.
        for (var i = 0; i < newCount; i++)
        {
            var targetX = paneX[i];
            var colWidth = widths[i];
            var nextTargetX = i + 1 < paneX.Length ? paneX[i + 1] : targetX + colWidth;
            var fold = ComputeFoldChrome(targetX, colWidth, nextTargetX, viewportWidth, isFocusedPane: i == focusedPaneIndex);

            if (i < _animSlots.Count)
            {
                var slot = _animSlots[i];
                if (MathF.Abs(slot.TargetX - targetX) > 0.25f)
                    anyTargetChanged = true;
                slot.DirectoryPath = columns[i].DirectoryPath;
                slot.TargetX = targetX;
                slot.Width = colWidth;
                slot.TargetDimOpacity = fold.DimOpacity;
                if (!canAnimate)
                {
                    slot.CurrentX = targetX;
                    slot.VelocityX = 0f;
                    slot.CurrentDimOpacity = fold.DimOpacity;
                }
            }
            else
            {
                float currentX;
                float currentDim;
                if (canAnimate)
                {
                    var spawnOffset = Math.Clamp(colWidth * 0.28f, 56f, 96f);
                    currentX = MathF.Min(viewportWidth, targetX + spawnOffset);
                    currentDim = 0f;
                    anyTargetChanged = true;
                }
                else
                {
                    currentX = targetX;
                    currentDim = fold.DimOpacity;
                }
                _animSlots.Add(new ColumnAnimSlot
                {
                    DirectoryPath = columns[i].DirectoryPath,
                    CurrentX = currentX,
                    VelocityX = 0f,
                    TargetX = targetX,
                    Width = colWidth,
                    CurrentDimOpacity = currentDim,
                    TargetDimOpacity = fold.DimOpacity
                });
            }
        }

        // 3. Inline detail pane spring state (enter, move/peek, exit).
        var detailFocused = detailVisible && focusedPaneIndex == newCount;
        if (detailVisible)
        {
            var targetX = paneX[^1];
            var detailFold = ComputeFoldChrome(targetX, detailWidth, targetX + detailWidth, viewportWidth, isFocusedPane: detailFocused);
            var wasHidden = !_detailWasVisible && !_detailExiting;
            var resumingFromExit = _detailExiting;

            if (!_detailWasVisible || MathF.Abs(_detailTargetX - targetX) > 0.25f || MathF.Abs(_detailTargetWidth - detailWidth) > 0.25f)
                anyTargetChanged = true;

            _detailExiting = false;
            _detailExitingEntry = null;
            _detailExitElapsed = 0f;
            _detailTargetX = targetX;
            _detailTargetWidth = detailWidth;
            _detailTargetDim = detailFold.DimOpacity;
            _lastDetailEntry = SelectedEntry;

            if (!canAnimate)
            {
                _detailCurrentX = targetX;
                _detailVelocityX = 0f;
                _detailCurrentWidth = detailWidth;
                _detailCurrentDim = detailFold.DimOpacity;
            }
            else if (wasHidden)
            {
                var spawnOffset = Math.Clamp(detailWidth * 0.25f, 56f, 96f);
                _detailCurrentX = MathF.Min(viewportWidth, targetX + spawnOffset);
                _detailVelocityX = 0f;
                _detailCurrentDim = 0f;
                _detailCurrentWidth = detailFocused
                    ? MathF.Max(detailWidth, MathF.Max(140f, viewportWidth - _detailCurrentX))
                    : detailWidth;
            }
            else
            {
                // Resuming from exit or updating target while visible: preserve C1 CurrentX/VelocityX!
                _detailCurrentWidth = detailFocused
                    ? MathF.Max(detailWidth, MathF.Max(140f, viewportWidth - _detailCurrentX))
                    : detailWidth;
                if (resumingFromExit)
                    anyTargetChanged = true;
            }
        }
        else if (_detailWasVisible)
        {
            // Detail just closed.
            if (canAnimate && _lastDetailEntry != null)
            {
                _detailExiting = true;
                _detailExitingEntry = _lastDetailEntry;
                _detailExitElapsed = 0f;
                _detailTargetX = MathF.Max(_detailCurrentX + 110f, viewportWidth + 28f);
                _detailTargetDim = 0f;
                _detailCurrentDim = 0f;
                anyTargetChanged = true;
            }
            else
            {
                _detailExiting = false;
                _detailExitingEntry = null;
                _detailExitElapsed = 0f;
                _detailVelocityX = 0f;
                _detailCurrentDim = 0f;
                _detailTargetDim = 0f;
            }
        }
        else if (_detailExiting && (reducedMotion || isResizing))
        {
            _detailExiting = false;
            _detailExitingEntry = null;
            _detailExitElapsed = 0f;
            _detailVelocityX = 0f;
        }

        _detailWasVisible = detailVisible;
        _hasAnimatedLayout = true;
        _lastLayoutViewportWidth = viewportWidth;

        if (reducedMotion || isResizing)
        {
            StopAnimationAndSnap();
            return;
        }

        if (anyTargetChanged || _exitingPanes.Count > 0 || _detailExiting)
        {
            if (HasPendingMotion())
                StartAnimationLoop();
            else if (_animRunning)
                StopAnimationLoop();
        }
    }

    private bool HasPendingMotion()
    {
        if (_exitingPanes.Count > 0 || _detailExiting)
            return true;
        for (var i = 0; i < _animSlots.Count; i++)
        {
            var s = _animSlots[i];
            if (MathF.Abs(s.CurrentX - s.TargetX) >= 0.15f || MathF.Abs(s.VelocityX) >= 1.5f)
                return true;
        }
        if (_detailWasVisible && (MathF.Abs(_detailCurrentX - _detailTargetX) >= 0.15f || MathF.Abs(_detailVelocityX) >= 1.5f))
            return true;
        return false;
    }

    /// <summary>
    /// Exact port of <c>Controls/FileNameText.cs</c> grapheme-cluster truncation.
    /// In middle mode (<paramref name="middleMode"/> = true), preserves the full file extension.
    /// </summary>
    internal static string FormatEntryName(
        string name,
        float maxWidth,
        Func<string, float> measureWidth,
        bool middleMode)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        var fullWidth = measureWidth(name);
        if (fullWidth <= maxWidth + 0.01f) return name;

        var initialRatio = fullWidth > 0f && maxWidth > 0f && float.IsFinite(fullWidth) && float.IsFinite(maxWidth)
            ? Math.Clamp(maxWidth / fullWidth, 0.05f, 0.98f)
            : 0.5f;

        var boundaries = StringInfo.ParseCombiningCharacters(name);
        if (boundaries.Length == 0) return name;

        if (!middleMode)
        {
            var low = 0;
            var high = boundaries.Length - 1;
            var firstPivot = Math.Clamp((int)MathF.Round(boundaries.Length * initialRatio), low, high);
            var hasPivot = true;
            var result = "…";
            while (low <= high)
            {
                var retained = hasPivot ? firstPivot : (low + high) / 2;
                hasPivot = false;
                var candidate = retained == 0 ? "…" : name[..boundaries[retained]] + "…";
                if (measureWidth(candidate) <= maxWidth + 0.01f)
                {
                    result = candidate;
                    low = retained + 1;
                }
                else
                {
                    high = retained - 1;
                }
            }
            return result;
        }

        var extensionStart = name.LastIndexOf('.');
        var extensionLength = 0;
        if (extensionStart > 0)
        {
            for (var i = boundaries.Length - 1; i >= 0 && boundaries[i] >= extensionStart; i--)
                extensionLength++;
        }

        var mLow = extensionLength;
        var mHigh = boundaries.Length - 1;
        var mFirstPivot = Math.Clamp((int)MathF.Round(boundaries.Length * initialRatio), mLow, mHigh);
        var mHasPivot = true;
        var mResult = MiddleCandidate(mLow);
        while (mLow <= mHigh)
        {
            var retained = mHasPivot ? mFirstPivot : (mLow + mHigh) / 2;
            mHasPivot = false;
            var candidate = MiddleCandidate(retained);
            if (measureWidth(candidate) <= maxWidth + 0.01f)
            {
                mResult = candidate;
                mLow = retained + 1;
            }
            else
            {
                mHigh = retained - 1;
            }
        }
        return mResult;

        string MiddleCandidate(int retained)
        {
            var prefix = Math.Min((retained + 1) / 2, retained - extensionLength);
            var suffix = retained - prefix;
            return name[..(prefix == 0 ? 0 : boundaries[prefix])] + "…"
                + (suffix == 0 ? string.Empty : name[boundaries[^suffix]..]);
        }
    }

    private List<ColumnData> SnapshotColumns()
    {
        var source = Columns;
        if (source == null || source.Count == 0)
            return [];

        var list = new List<ColumnData>(source.Count);
        for (var i = 0; i < source.Count; i++)
        {
            var st = source[i];
            list.Add(new ColumnData(
                i,
                st.DirectoryPath ?? string.Empty,
                st.Entries ?? [],
                st.ExpandedChildPath,
                st.IsLoading,
                st.HasError,
                st.ErrorMessage,
                st.IsRoot));
        }
        return list;
    }

    protected override Node Build()
    {
        EnsureDefaultWidthLoaded();
        SyncTruncationModeCache();

        var prevColumns = _lastColumns;
        var columns = SnapshotColumns();
        _lastColumns = columns;
        PruneColumnMaps(columns);
        SyncLoadingTrackers(columns);
        SyncRenameState(columns);

        var themed = ThemeStylesheet.IsThemedBackdrop;
        var bg = themed ? "transparent" : "var(--workspace-content-bg)";

        var container = new Div
        {
            Ref = _viewportRef,
            Style = $"position:relative;flex:1;display:flex;flex-direction:row;min-height:0;min-width:0;overflow:hidden;outline:none;background:{bg};",
            OnPointerMove = e =>
            {
                CheckViewportWidthChanged();
                if (_resizingTargetColumn >= 0)
                    UpdateResize(e, columns);
            },
            OnPointerUp = e =>
            {
                if (_resizingTargetColumn >= 0)
                    EndResize(e);
                ClearPendingDrag();
            },
            OnPointerCancel = e =>
            {
                if (_resizingTargetColumn >= 0)
                    EndResize(e);
                ClearPendingDrag();
            }
        };

        if (columns.Count == 0)
        {
            _animSlots.Clear();
            _exitingPanes.Clear();
            _detailWasVisible = false;
            _detailExiting = false;
            _detailExitingEntry = null;
            _lastDetailEntry = null;
            StopAnimationLoop();
            return container;
        }

        var detailVisible = IsInlineDetailVisible && SelectedEntry != null;
        var widths = new float[columns.Count];
        for (var i = 0; i < columns.Count; i++)
            widths[i] = GetWidthForColumn(columns[i].DirectoryPath);

        var viewportWidth = ResolveViewportWidth();
        var focusedPaneIndex = GetFocusedPaneIndex(columns.Count, detailVisible);
        var hasViewport = viewportWidth > 1f;
        var (paneX, detailWidth) = hasViewport
            ? ComputeStackedLayout(widths, detailVisible, viewportWidth, activePaneIndex: focusedPaneIndex)
            : (Array.Empty<float>(), MinDetailPaneWidth);

        if (hasViewport)
        {
            SyncAnimationTargets(
                prevColumns,
                columns,
                widths,
                detailVisible,
                viewportWidth,
                focusedPaneIndex,
                paneX,
                detailWidth);
        }
        else
        {
            _animSlots.Clear();
            _exitingPanes.Clear();
            _detailWasVisible = detailVisible;
            _detailExiting = false;
            _detailExitingEntry = null;
            if (detailVisible)
                _lastDetailEntry = SelectedEntry;
            StopAnimationLoop();
        }

        for (var i = 0; i < columns.Count; i++)
        {
            var colData = columns[i];
            var colWidth = widths[i];
            var hasTrailingStack = i < columns.Count - 1 || detailVisible;
            var trailingOverlap = hasTrailingStack ? StackOverlap : 0f;

            var dimOpacity = 0f;
            var interceptFoldClick = false;
            float? leftPos = null;
            if (hasViewport && i < _animSlots.Count)
            {
                var slot = _animSlots[i];
                leftPos = slot.CurrentX;
                var nextTargetX = i + 1 < paneX.Length ? paneX[i + 1] : paneX[i] + colWidth;
                var fold = ComputeFoldChrome(paneX[i], colWidth, nextTargetX, viewportWidth, isFocusedPane: i == focusedPaneIndex);
                dimOpacity = slot.CurrentDimOpacity;
                interceptFoldClick = fold.InterceptClick;
            }

            container.Children.Add(BuildColumn(
                i,
                colData,
                colWidth,
                columns,
                hasTrailingStack,
                trailingOverlap,
                leftPos,
                dimOpacity,
                interceptFoldClick));
        }

        if (hasViewport && _exitingPanes.Count > 0)
        {
            for (var i = 0; i < _exitingPanes.Count; i++)
            {
                var ex = _exitingPanes[i];
                var exitZ = Math.Max(columns.Count + i, ex.Snapshot.Index);
                container.Children.Add(BuildExitingColumn(ex, exitZ));
            }
        }

        var detailZIndex = columns.Count + _exitingPanes.Count + 1;
        if (!detailVisible && !(hasViewport && _detailExiting && _detailExitingEntry != null))
            ReleaseInlinePreviewPanel();
        if (detailVisible)
        {
            var detailDim = 0f;
            var detailIntercept = false;
            float? detailLeft = null;
            var renderDetailWidth = detailWidth;
            if (hasViewport)
            {
                detailLeft = _detailCurrentX;
                renderDetailWidth = _detailCurrentWidth > 0.5f ? _detailCurrentWidth : detailWidth;
                var detailFold = ComputeFoldChrome(
                    paneX[^1],
                    detailWidth,
                    paneX[^1] + detailWidth,
                    viewportWidth,
                    isFocusedPane: focusedPaneIndex == columns.Count);
                detailDim = _detailCurrentDim;
                detailIntercept = detailFold.InterceptClick;
            }

            container.Children.Add(BuildInlineDetailPane(
                SelectedEntry!,
                columns,
                hasViewport,
                detailLeft,
                renderDetailWidth,
                detailDim,
                detailIntercept,
                detailZIndex,
                isExiting: false));
        }
        else if (hasViewport && _detailExiting && _detailExitingEntry != null)
        {
            var renderDetailWidth = _detailCurrentWidth > 0.5f ? _detailCurrentWidth : MinDetailPaneWidth;
            container.Children.Add(BuildInlineDetailPane(
                _detailExitingEntry,
                columns,
                hasViewport: true,
                absoluteLeft: _detailCurrentX,
                detailWidth: renderDetailWidth,
                foldDimOpacity: 0f,
                interceptFoldClick: false,
                zIndex: detailZIndex,
                isExiting: true));
        }

        return container;
    }

    private Node BuildColumn(
        int colIndex,
        ColumnData colData,
        float width,
        List<ColumnData> columns,
        bool hasTrailingStack,
        float trailingOverlap,
        float? absoluteLeft,
        float foldDimOpacity,
        bool interceptFoldClick)
    {
        var dark = ThemeStylesheet.IsDark;
        var themed = ThemeStylesheet.IsThemedBackdrop;
        var isStacked = colIndex > 0;
        var wrapperPos = absoluteLeft.HasValue
            ? $"position:absolute;left:{absoluteLeft.Value:0.#}px;top:0;bottom:0;"
            : isStacked
                ? "position:relative;margin-left:-8px;"
                : "position:relative;";

        var wrapper = new Div
        {
            Key = $"miller-col-wrap:{colIndex}",
            Style = $"{wrapperPos}width:{width:0}px;min-width:{MinColumnWidth:0}px;max-width:{MaxColumnWidth:0}px;flex-shrink:0;z-index:{colIndex};display:flex;flex-direction:row;min-height:0;overflow:visible;"
        };

        var clipBg = isStacked
            ? "transparent"
            : (themed ? "transparent" : "var(--workspace-content-bg)");
        var clipBorder = isStacked
            ? "border-radius:var(--column-stack-radius);border:none;"
            : "border-radius:0;border:none;";

        var contentHost = new Div
        {
            Style = $"position:relative;z-index:1;flex:1;min-width:0;min-height:0;overflow:hidden;{clipBorder}background:{clipBg};display:flex;flex-direction:column;"
        };

        if (isStacked)
        {
            contentHost.Children.Add(new AwBackdropGlassSurface
            {
                Key = $"miller-glass:{colIndex}",
                CornerRadius = StackCornerRadius,
                LeftCornersOnly = true,
                ForceLiveBlur = true,
                BlurRadius = 18f,
                DrawRim = false,
                TintColor = dark
                    ? global::AwAUI.Color.FromRgba(27, 29, 33, 204)
                    : global::AwAUI.Color.FromRgba(255, 255, 255, 214),
                ExternalPaintVersion = _animFrameTick,
                InlineStyle = "position:absolute;inset:0;pointer-events:none;z-index:0;"
            });
        }

        var colRef = GetColumnRef(colIndex);
        var surface = new DrawingSurface
        {
            Key = $"miller-col:{colIndex}",
            Ref = colRef,
            Style = "position:relative;z-index:1;flex:1;width:100%;height:100%;min-width:0;min-height:0;outline:none;",
            ClipToBounds = true,
            TabIndex = 0,
            Role = Role.List,
            PaintVersion = _paintVersion,
            Draw = ctx => PaintColumn(ctx, colIndex, colData, trailingOverlap),
            OnWheel = e => HandleColumnWheel(e, colIndex, colData),
            OnPointerMove = e => HandleColumnPointerMove(e, colIndex, colData, trailingOverlap),
            OnPointerLeave = _ => HandleColumnPointerLeave(colIndex),
            OnPointerDown = e => HandleColumnPointerDown(e, colIndex, colData, trailingOverlap),
            OnPointerUp = e => HandleColumnPointerUp(e, colIndex, colData, trailingOverlap),
            OnPointerCancel = e => HandleColumnPointerCancel(e, colIndex),
            OnDoubleClick = e => HandleColumnDoubleClick(e, colIndex, colData, trailingOverlap),
            OnKeyDown = ke => HandleColumnKeyDown(ke, colIndex, colData),
            OnFocus = _ => HandleColumnFocus(colIndex),
            OnBlur = _ => HandleColumnBlur(colIndex),
            OnDragEnter = de => HandleColumnDragOver(de, colIndex, colData, trailingOverlap),
            OnDragOver = de => HandleColumnDragOver(de, colIndex, colData, trailingOverlap),
            OnDragLeave = _ => HandleColumnDragLeave(colIndex, colData),
            OnDrop = de => HandleColumnDrop(de, colIndex, colData, trailingOverlap)
        };
        if (_hoveredTooltipColumn == colIndex && !string.IsNullOrEmpty(_hoveredBadgeTooltip))
            surface.Attributes["title"] = _hoveredBadgeTooltip;
        contentHost.Children.Add(surface);

        // Inline rename overlay aligned to FastColumnList.NameEditorBounds
        if (_editingEntry != null && _editingColumnIndex == colIndex)
        {
            var editRowIdx = FindIndex(colData.Items, _editingEntry.FullPath);
            if (editRowIdx >= 0 && FastFileListView.IsSameRenameIdentity(_editingEntry, colData.Items[editRowIdx]))
            {
                var scrollY = GetScrollY(colData.DirectoryPath);
                var rowY = TopPadding + editRowIdx * RowHeight - scrollY;
                var hasMeasuredH = _columnViewportHeights.TryGetValue(colData.DirectoryPath, out var viewH) && viewH > 0f;
                if (!hasMeasuredH || (rowY + RowHeight > 0f && rowY < viewH))
                {
                    var editingEntry = _editingEntry;
                    var showChevron = IsExpandable(editingEntry);
                    var textX = OuterInsetX + InnerInsetX + IconSize + 6f;
                    var inputX = Math.Max(4f, textX - 5f);
                    var inputY = rowY + 2f;
                    var inputH = RowHeight - 4f;
                    var availW = Math.Max(60f, width - OuterInsetX - trailingOverlap - (showChevron ? ChevronSlotWidth : 4f) - 4f - inputX);
                    var maxViewportW = Math.Max(60f, width - trailingOverlap - inputX - 4f);
                    var liveTextW = MeasureRenameTextWidth(_editingDraft) + 20f;
                    var overflowsCol = liveTextW > availW;
                    var inputW = Math.Clamp(overflowsCol ? liveTextW : Math.Max(availW, liveTextW), 60f, maxViewportW);
                    var focusColorHex = dark ? "#8AB4FF" : "#2463D4";
                    var borderCss = overflowsCol ? $"border:1px solid {focusColorHex};" : "border:none;";
                    var editingPath = editingEntry.FullPath;
                    var extLen = (editingEntry.IsDirectory || FastFileListView.IsStrictVirtualFaceEntry(editingEntry))
                        ? 0
                        : Path.GetExtension(editingEntry.Name).Length;
                    var stemLen = Math.Max(0, editingEntry.Name.Length - extLen);

                    var renameInput = new Input
                    {
                        Key = $"miller-rename-input:{colIndex}:{editingPath}",
                        Ref = _renameInputRef,
                        Class = overflowsCol ? "bordered" : string.Empty,
                        Value = _editingDraft,
                        Style = $"position:absolute;left:{inputX:0.#}px;top:{inputY:0.#}px;width:{inputW:0.#}px;min-width:0;max-width:{inputW:0.#}px;height:{inputH:0.#}px;padding:0 5px;border-radius:4px;background:var(--surface-elevated);color:var(--text-primary);font-size:13px;line-height:{inputH:0.#}px;{borderCss}outline:none;box-shadow:var(--shadow-control);caret-color:var(--input-caret);z-index:20;box-sizing:border-box;",
                        OnPointerDown = e => e.StopPropagation(),
                        OnClick = e => e.StopPropagation(),
                        OnDoubleClick = e => e.StopPropagation(),
                        OnInput = e =>
                        {
                            if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                            _editingDraft = e.Value ?? string.Empty;
                            if (IsMounted) Invalidate();
                        },
                        OnSubmit = _ =>
                        {
                            if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                            if (_suppressNextEnter)
                            {
                                _suppressNextEnter = false;
                                return;
                            }
                            CommitInlineRename();
                        },
                        OnBlur = _ =>
                        {
                            if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                            if (_suppressBlurCommit || _finishingRename) return;
                            CommitInlineRename();
                        },
                        OnKeyDown = ke =>
                        {
                            if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                            if (ke.Key == "Enter")
                            {
                                ke.PreventDefault();
                                ke.StopPropagation();
                                _suppressNextEnter = true;
                                CommitInlineRename();
                                Avalonia.Threading.Dispatcher.UIThread.Post(() => _suppressNextEnter = false);
                            }
                            else if (ke.Key == "Escape")
                            {
                                ke.PreventDefault();
                                ke.StopPropagation();
                                _suppressBlurCommit = true;
                                CancelInlineRename();
                                Avalonia.Threading.Dispatcher.UIThread.Post(() => _suppressBlurCommit = false);
                            }
                            else if (FileDragService.IsSpaceKey(ke)
                                || ke.Key is "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown" or "Home" or "End" or "Backspace" or "Delete")
                            {
                                ke.StopPropagation();
                            }
                        }
                    };
                    renameInput.Attributes["size"] = "1";
                    contentHost.Children.Add(renameInput);

                    if (IsMounted && !string.Equals(_renameAutoFocusedPath, editingPath, StringComparison.Ordinal))
                    {
                        _renameAutoFocusedPath = editingPath;
                        ScheduleRenameInputFocus(editingEntry, editingPath, stemLen);
                    }
                }
            }
        }

        // Status overlay matching MillerColumnsView.UpdateColumnStatusOverlay
        if (!colData.IsLoading && (colData.HasError || colData.Items.Count == 0))
            contentHost.Children.Add(BuildStatusOverlay(colIndex, colData, trailingOverlap));

        if (foldDimOpacity > 0.0005f)
        {
            contentHost.Children.Add(new Div
            {
                Style = $"position:absolute;inset:0;background:rgba(0,0,0,{foldDimOpacity:0.####});pointer-events:none;z-index:94;"
            });
        }

        if (interceptFoldClick)
        {
            contentHost.Children.Add(new Div
            {
                Key = $"miller-fold:{colIndex}",
                Style = "position:absolute;inset:0;background:transparent;cursor:pointer;z-index:98;",
                OnPointerDown = e =>
                {
                    if (e.Button == PointerButtons.Left)
                    {
                        e.StopPropagation();
                        CancelPendingSlowRename();
                        if (_editingEntry != null)
                            CommitInlineRename();
                        OnFoldedColumnClick?.Invoke(colIndex);
                    }
                    else if (e.Button == PointerButtons.Right)
                    {
                        e.StopPropagation();
                        CancelPendingSlowRename();
                        OnContextMenu?.Invoke(colIndex, null, e.Position);
                    }
                }
            });
        }

        wrapper.Children.Add(contentHost);

        if (isStacked)
            wrapper.Children.Add(CreateLeftStackShadowLayer(dark));

        if (isStacked)
            wrapper.Children.Add(BuildResizeHandle($"left:{colIndex}", targetColIndex: colIndex - 1, isLeftSeam: true, columns));

        if (!hasTrailingStack)
            wrapper.Children.Add(BuildResizeHandle($"right:{colIndex}", targetColIndex: colIndex, isLeftSeam: false, columns));

        return wrapper;
    }

    private Node BuildStatusOverlay(int colIndex, ColumnData colData, float trailingOverlap)
    {
        if (colData.HasError)
        {
            var title = LocalizationText.Get("无法读取此位置");
            var overlay = new Div
            {
                Style = $"position:absolute;inset:0;right:{trailingOverlap:0.#}px;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;padding:16px;z-index:5;background:transparent;",
                OnPointerDown = e =>
                {
                    if (e.Button == PointerButtons.Right)
                    {
                        e.StopPropagation();
                        OnContextMenu?.Invoke(colIndex, null, e.Position);
                    }
                    else if (e.Button == PointerButtons.Left)
                    {
                        OnBlankClick?.Invoke(colIndex);
                    }
                }
            };
            overlay.Children.Add(new Div
            {
                Class = "miller-column-status",
                Style = "font-size:12px;color:var(--text-muted);text-align:center;line-height:18px;",
                Children = { new Span(title) }
            });
            if (!string.IsNullOrWhiteSpace(colData.ErrorMessage))
            {
                overlay.Children.Add(new Div
                {
                    Class = "miller-column-status",
                    Style = "font-size:12px;color:var(--text-muted);opacity:0.85;text-align:center;line-height:18px;word-break:break-word;",
                    Children = { new Span(colData.ErrorMessage!) }
                });
            }
            if (!colData.IsRoot)
            {
                var retryText = LocalizationText.Get("ui.093");
                if (string.IsNullOrWhiteSpace(retryText) || retryText == "ui.093")
                    retryText = "重试";
                overlay.Children.Add(new Div
                {
                    Class = "btn secondary compact",
                    Style = "margin-top:2px;cursor:pointer;",
                    Role = Role.Button,
                    TabIndex = 0,
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        OnRetryColumn?.Invoke(colIndex);
                    },
                    Children = { new Span(retryText) }
                });
            }
            return overlay;
        }

        var emptyText = LocalizationText.Get("此文件夹为空");
        return new Div
        {
            Style = $"position:absolute;inset:0;right:{trailingOverlap:0.#}px;display:flex;align-items:center;justify-content:center;padding:16px;pointer-events:none;z-index:5;",
            Children =
            {
                new Div
                {
                    Class = "miller-column-status",
                    Style = "font-size:12px;color:var(--text-muted);text-align:center;",
                    Children = { new Span(emptyText) }
                }
            }
        };
    }

    private Node BuildExitingColumn(ExitingColumnPane exiting, int zIndex)
    {
        var dark = ThemeStylesheet.IsDark;
        var themed = ThemeStylesheet.IsThemedBackdrop;
        var snap = exiting.Snapshot;
        var isStacked = snap.Index > 0;

        var wrapper = new Div
        {
            Key = $"miller-exit-col:{exiting.ExitId}",
            Style = $"position:absolute;left:{exiting.CurrentX:0.#}px;top:0;bottom:0;width:{exiting.Width:0}px;min-width:{MinColumnWidth:0}px;max-width:{MaxColumnWidth:0}px;flex-shrink:0;z-index:{zIndex};display:flex;flex-direction:row;min-height:0;overflow:visible;pointer-events:none;"
        };

        var clipBg = isStacked
            ? "transparent"
            : (themed ? "transparent" : "var(--workspace-content-bg)");
        var clipBorder = isStacked
            ? "border-radius:var(--column-stack-radius);border:none;"
            : "border-radius:0;border:none;";

        var contentHost = new Div
        {
            Style = $"position:relative;z-index:1;flex:1;min-width:0;min-height:0;overflow:hidden;{clipBorder}background:{clipBg};display:flex;flex-direction:column;pointer-events:none;"
        };

        if (isStacked)
        {
            contentHost.Children.Add(new AwBackdropGlassSurface
            {
                Key = $"miller-exit-glass:{exiting.ExitId}",
                CornerRadius = StackCornerRadius,
                LeftCornersOnly = true,
                ForceLiveBlur = true,
                BlurRadius = 18f,
                DrawRim = false,
                TintColor = dark
                    ? global::AwAUI.Color.FromRgba(27, 29, 33, 204)
                    : global::AwAUI.Color.FromRgba(255, 255, 255, 214),
                ExternalPaintVersion = _animFrameTick,
                InlineStyle = "position:absolute;inset:0;pointer-events:none;z-index:0;"
            });
        }

        contentHost.Children.Add(new DrawingSurface
        {
            Key = $"miller-exit-surface:{exiting.ExitId}",
            Style = "position:relative;z-index:1;flex:1;width:100%;height:100%;min-width:0;min-height:0;pointer-events:none;",
            ClipToBounds = true,
            PaintVersion = _paintVersion,
            Draw = ctx => PaintColumn(ctx, snap.Index, snap, trailingOverlap: 0f)
        });

        wrapper.Children.Add(contentHost);
        if (isStacked)
            wrapper.Children.Add(CreateLeftStackShadowLayer(dark));
        return wrapper;
    }

    private Node BuildInlineDetailPane(
        FileSystemEntry entry,
        List<ColumnData> columns,
        bool hasViewport,
        float? absoluteLeft,
        float detailWidth,
        float foldDimOpacity,
        bool interceptFoldClick,
        int zIndex,
        bool isExiting)
    {
        var dark = ThemeStylesheet.IsDark;
        var posStyle = absoluteLeft.HasValue
            ? $"position:absolute;left:{absoluteLeft.Value:0.#}px;top:0;bottom:0;width:{detailWidth:0.#}px;"
            : "position:relative;flex:1;margin-left:-8px;";
        var minWStyle = !hasViewport || detailWidth >= MinDetailPaneWidth - 0.5f
            ? "min-width:320px;"
            : "";
        var ptrStyle = isExiting ? "pointer-events:none;" : "";

        var infoHost = new Div
        {
            Key = "miller-detail-host",
            Ref = _detailHostRef,
            Style = $"{posStyle}{minWStyle}min-height:0;z-index:{zIndex};display:flex;flex-direction:column;overflow:visible;border:none;{ptrStyle}"
        };

        var detailClip = new Div
        {
            Style = "position:relative;z-index:1;flex:1;min-width:0;min-height:0;display:flex;flex-direction:column;overflow:hidden;border-radius:var(--column-stack-radius);border:none;background:transparent;"
        };

        detailClip.Children.Add(new AwBackdropGlassSurface
        {
            Key = "miller-detail-glass",
            CornerRadius = StackCornerRadius,
            LeftCornersOnly = true,
            ForceLiveBlur = true,
            BlurRadius = 18f,
            DrawRim = false,
            TintColor = dark
                ? global::AwAUI.Color.FromRgba(27, 29, 33, 204)
                : global::AwAUI.Color.FromRgba(255, 255, 255, 214),
            ExternalPaintVersion = _animFrameTick,
            InlineStyle = "position:absolute;inset:0;pointer-events:none;z-index:0;"
        });

        var infoNode = new InfoPanelView(entry, tags: TagService, metadata: MetadataService,
            embedded: true, onFindPreviewPlugin: OnFindPreviewPlugin)
        {
            Key = $"miller-info:{entry.FullPath}"
        };
        var live = InlinePreviewLiveEnabled && !isExiting;
        var occluded = InlinePreviewOccluded || isExiting;
        ApplyInlinePreviewVisibility(infoNode, live, occluded);
        if (_inlinePreviewPanel is { IsMounted: true } mounted &&
            string.Equals(_inlinePreviewPanelPath, entry.FullPath, StringComparison.Ordinal))
        {
            ApplyInlinePreviewVisibility(mounted, live, occluded);
        }
        else
        {
            ReleaseInlinePreviewPanel();
            _inlinePreviewPanel = infoNode;
            _inlinePreviewPanelPath = entry.FullPath;
        }
        var panelWrap = new Div
        {
            Style = "position:relative;z-index:1;flex:1;min-width:0;min-height:0;display:flex;flex-direction:column;overflow:hidden;border:none;",
            Children = { infoNode }
        };
        detailClip.Children.Add(panelWrap);

        if (!isExiting && foldDimOpacity > 0.0005f)
        {
            detailClip.Children.Add(new Div
            {
                Style = $"position:absolute;inset:0;background:rgba(0,0,0,{foldDimOpacity:0.####});pointer-events:none;z-index:94;"
            });
        }

        if (!isExiting && interceptFoldClick)
        {
            detailClip.Children.Add(new Div
            {
                Key = "miller-fold:detail",
                Style = "position:absolute;inset:0;background:transparent;cursor:pointer;z-index:98;",
                OnPointerDown = e =>
                {
                    if (e.Button == PointerButtons.Left)
                    {
                        e.StopPropagation();
                        CancelPendingSlowRename();
                        if (_editingEntry != null)
                            CommitInlineRename();
                        OnFoldedColumnClick?.Invoke(columns.Count);
                    }
                }
            });
        }

        infoHost.Children.Add(detailClip);
        infoHost.Children.Add(CreateLeftStackShadowLayer(dark));
        if (!isExiting)
            infoHost.Children.Add(BuildResizeHandle("detail-left", targetColIndex: columns.Count - 1, isLeftSeam: true, columns));
        return infoHost;
    }

    private Node BuildResizeHandle(string handleId, int targetColIndex, bool isLeftSeam, List<ColumnData> columns)
    {
        var isResizing = string.Equals(_resizingHandleId, handleId, StringComparison.Ordinal);
        var isHover = string.Equals(_hoveredHandleId, handleId, StringComparison.Ordinal);
        var sideStyle = isLeftSeam ? "left:-3px;" : "right:-3px;";

        var handle = new Div
        {
            Key = $"miller-resize:{handleId}",
            Style = $"position:absolute;top:0;{sideStyle}bottom:0;width:6px;cursor:col-resize;z-index:99;display:flex;align-items:stretch;justify-content:center;",
            OnPointerEnter = _ =>
            {
                _hoveredHandleId = handleId;
                Invalidate();
            },
            OnPointerLeave = _ =>
            {
                if (string.Equals(_hoveredHandleId, handleId, StringComparison.Ordinal) && !isResizing)
                {
                    _hoveredHandleId = null;
                    Invalidate();
                }
            },
            OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Left) return;
                if (targetColIndex < 0 || targetColIndex >= columns.Count) return;
                e.StopPropagation();

                var targetCol = columns[targetColIndex];
                var now = Environment.TickCount64;
                var isDoubleClick = e.ClickCount >= 2
                    || (string.Equals(_lastHandleClickId, handleId, StringComparison.Ordinal) && now - _lastHandleClickMs < 350);
                _lastHandleClickId = handleId;
                _lastHandleClickMs = now;

                if (isDoubleClick)
                {
                    var fitW = ComputeAutoFitWidth(targetCol);
                    if (e.Modifiers.HasFlag(KeyModifiers.Alt))
                    {
                        _customColumnWidths.Clear();
                        PersistColumnWidth(fitW);
                    }
                    else if (!string.IsNullOrEmpty(targetCol.DirectoryPath))
                    {
                        _customColumnWidths[targetCol.DirectoryPath] = fitW;
                    }
                    EndResize(e);
                    return;
                }

                _resizingTargetColumn = targetColIndex;
                _resizingTargetKey = targetCol.DirectoryPath;
                _resizingHandleId = handleId;
                _resizeStartX = e.Position.X;
                _resizeStartWidth = GetWidthForColumn(targetCol.DirectoryPath);
                _resizeSyncAll = e.Modifiers.HasFlag(KeyModifiers.Alt);
                _lastSyncedWidth = _resizeSyncAll ? _resizeStartWidth : 0f;
                _resizePointerId = e.PointerId;
                _resizeCaptureElement = e.CurrentTarget;
                e.CurrentTarget?.SetPointerCapture(e.PointerId);
                Invalidate();
            },
            OnPointerMove = e =>
            {
                if (!string.Equals(_resizingHandleId, handleId, StringComparison.Ordinal)) return;
                e.StopPropagation();
                UpdateResize(e, columns);
            },
            OnPointerUp = e =>
            {
                if (!string.Equals(_resizingHandleId, handleId, StringComparison.Ordinal)) return;
                e.StopPropagation();
                EndResize(e);
            },
            OnPointerCancel = e =>
            {
                if (!string.Equals(_resizingHandleId, handleId, StringComparison.Ordinal)) return;
                e.StopPropagation();
                EndResize(e);
            }
        };
        handle.Attributes["title"] = "拖动调整列宽（Alt 拖动等宽同步，双击自动适配）";

        if (isResizing || isHover)
        {
            handle.Children.Add(new Div
            {
                Style = isResizing
                    ? "width:2px;height:100%;background:#2463D4;opacity:0.85;"
                    : "width:2px;height:100%;background:#2463D4;opacity:0.4;"
            });
        }

        return handle;
    }

    private void UpdateResize(PointerEvent e, List<ColumnData> columns)
    {
        if (_resizingTargetColumn < 0) return;
        var delta = e.Position.X - _resizeStartX;
        var nextW = MathF.Round(Math.Clamp(_resizeStartWidth + delta, MinColumnWidth, MaxColumnWidth));
        var syncAll = _resizeSyncAll || e.Modifiers.HasFlag(KeyModifiers.Alt);
        if (syncAll)
        {
            _resizeSyncAll = true;
            _lastSyncedWidth = nextW;
            _defaultColumnWidth = nextW;
            _defaultWidthLoaded = true;
            _customColumnWidths.Clear();
        }
        else if (!string.IsNullOrEmpty(_resizingTargetKey))
        {
            _customColumnWidths[_resizingTargetKey] = nextW;
        }
        else if (_resizingTargetColumn >= 0 && _resizingTargetColumn < columns.Count)
        {
            var path = columns[_resizingTargetColumn].DirectoryPath;
            if (!string.IsNullOrEmpty(path))
                _customColumnWidths[path] = nextW;
        }
        Invalidate();
    }

    private void EndResize(PointerEvent? e)
    {
        if (_resizeSyncAll && _lastSyncedWidth >= MinColumnWidth)
            PersistColumnWidth(_lastSyncedWidth);
        ReleaseResizeCapture(e?.PointerId);
        _resizingTargetColumn = -1;
        _resizingTargetKey = string.Empty;
        _resizingHandleId = null;
        _resizeSyncAll = false;
        _lastSyncedWidth = 0f;
        if (IsMounted) Invalidate();
    }

    private void ReleaseResizeCapture(long? pointerId = null)
    {
        var el = _resizeCaptureElement;
        var id = pointerId ?? _resizePointerId;
        _resizeCaptureElement = null;
        _resizePointerId = -1;
        if (el != null && id >= 0 && el.HasPointerCapture(id))
            el.ReleasePointerCapture(id);
    }

    private void HandleColumnFocus(int colIndex)
    {
        if (_focusedColumnIndex == colIndex) return;
        var prev = _focusedColumnIndex;
        _focusedColumnIndex = colIndex;
        if (prev >= 0) RequestColumnRepaint(prev);
        RequestColumnRepaint(colIndex);
    }

    private void HandleColumnBlur(int colIndex)
    {
        if (_focusedColumnIndex != colIndex) return;
        _focusedColumnIndex = -1;
        _keyboardFocusVisible = false;
        RequestColumnRepaint(colIndex);
    }

    private void HandleColumnWheel(WheelEvent e, int colIndex, ColumnData colData)
    {
        var delta = e.DeltaY;
        if (Math.Abs(delta) < 0.01f) return;
        CancelPendingSlowRename();
        var cur = GetScrollY(colData.DirectoryPath);
        var viewH = GetViewportHeight(colData.DirectoryPath);
        var maxScroll = GetMaxScroll(colData.Items.Count, viewH);
        var next = Math.Clamp(cur + delta, 0f, maxScroll);
        if (Math.Abs(next - cur) > 0.25f)
        {
            _columnScrollY[colData.DirectoryPath] = next;
            if (_editingEntry != null && _editingColumnIndex == colIndex && IsMounted)
                Invalidate();
            else
                RequestColumnRepaint(colIndex);
        }
    }

    private AppScrollBarController GetColumnScrollBar(int colIndex)
    {
        if (!_columnScrollBars.TryGetValue(colIndex, out var sb))
        {
            var idx = colIndex;
            sb = new AppScrollBarController(() => RequestColumnRepaint(idx), horizontal: false);
            _columnScrollBars[colIndex] = sb;
        }
        return sb;
    }

    private (float Width, float Height, float ContentHeight, float ScrollY) GetColumnScrollArgs(int colIndex, ColumnData colData, Element? surfaceEl)
    {
        var r = surfaceEl?.GetBoundingClientRect() ?? default;
        var w = r.Width > 0f ? r.Width : (_columnViewportWidths.TryGetValue(colData.DirectoryPath, out var cw) ? cw : _defaultColumnWidth);
        var h = r.Height > 0f ? r.Height : (_columnViewportHeights.TryGetValue(colData.DirectoryPath, out var ch) ? ch : 400f);
        var contentH = colData.Items.Count * RowHeight + TopPadding * 2f;
        var maxScroll = MathF.Max(0f, contentH - h);
        var scrollY = Math.Clamp(GetScrollY(colData.DirectoryPath), 0f, maxScroll);
        return (w, h, contentH, scrollY);
    }

    private void SetColumnScrollFromBar(int colIndex, ColumnData colData, float nextY)
    {
        var maxScroll = GetMaxScroll(colData.Items.Count, _columnViewportHeights.TryGetValue(colData.DirectoryPath, out var ch) ? ch : 400f);
        var clamped = Math.Clamp(nextY, 0f, maxScroll);
        if (MathF.Abs(clamped - GetScrollY(colData.DirectoryPath)) > 0.1f)
        {
            _columnScrollY[colData.DirectoryPath] = clamped;
            RequestColumnRepaint(colIndex);
        }
    }

    private void HandleColumnPointerMove(PointerEvent e, int colIndex, ColumnData colData, float trailingOverlap)
    {
        CheckViewportWidthChanged();
        if (_resizingTargetColumn >= 0)
        {
            UpdateResize(e, _lastColumns);
            return;
        }

        var local = ToLocal(e);
        var (w, h, contentH, scrollY) = GetColumnScrollArgs(colIndex, colData, e.CurrentTarget);
        if (GetColumnScrollBar(colIndex).HandlePointerMove(
                e, local, w, h, 0f, trailingOverlap, scrollY, contentH,
                next => SetColumnScrollFromBar(colIndex, colData, next)))
        {
            if (_hoveredColumnIndex == colIndex && _hoveredRowIndex != -1)
            {
                _hoveredRowIndex = -1;
                RequestColumnRepaint(colIndex);
            }
            return;
        }

        if (_dragPending && _dragEntry != null && _dragColumnIndex == colIndex && _dragSourceElement != null)
        {
            var dx = e.Position.X - _dragStartWindowPos.X;
            var dy = e.Position.Y - _dragStartWindowPos.Y;
            if (MathF.Sqrt(dx * dx + dy * dy) >= FileDragService.DragStartThresholdPx)
            {
                CancelPendingSlowRename();
                var entry = _dragEntry;
                var sourceEl = _dragSourceElement;
                ClearPendingDrag();
                var icon = ResolveDragIcon(entry);
                FileDragService.BeginFileDrag(
                    sourceEl,
                    [entry.FullPath],
                    copyOnly: IsBrowseOnly,
                    primaryIcon: icon,
                    primaryIsDirectory: entry.IsDirectory && !entry.IsApplication);
                return;
            }
        }

        var rowIdx = HitTestRowIndex(colData, local, trailingOverlap);
        var hoveredItem = rowIdx >= 0 && rowIdx < colData.Items.Count ? colData.Items[rowIdx] : null;
        var nextTooltip = hoveredItem is { HasStatusBadge: true, HasGitBadge: false }
            && !string.IsNullOrWhiteSpace(hoveredItem.PluginBadgeTooltip)
            ? hoveredItem.PluginBadgeTooltip
            : null;
        var nextTooltipCol = nextTooltip != null ? colIndex : -1;
        var tooltipChanged = nextTooltipCol != _hoveredTooltipColumn
            || !string.Equals(nextTooltip, _hoveredBadgeTooltip, StringComparison.Ordinal);
        if (tooltipChanged)
        {
            _hoveredTooltipColumn = nextTooltipCol;
            _hoveredBadgeTooltip = nextTooltip;
        }
        if (_hoveredColumnIndex != colIndex || _hoveredRowIndex != rowIdx)
        {
            var prevCol = _hoveredColumnIndex;
            _hoveredColumnIndex = colIndex;
            _hoveredRowIndex = rowIdx;
            if (prevCol >= 0 && prevCol != colIndex)
                RequestColumnRepaint(prevCol);
            RequestColumnRepaint(colIndex);
        }
        if (tooltipChanged && IsMounted)
            Invalidate();
    }

    private void HandleColumnPointerLeave(int colIndex)
    {
        if (_columnScrollBars.TryGetValue(colIndex, out var sb))
            sb.HandlePointerLeave();
        var tooltipCleared = false;
        if (_hoveredTooltipColumn == colIndex)
        {
            _hoveredTooltipColumn = -1;
            _hoveredBadgeTooltip = null;
            tooltipCleared = true;
        }
        if (_hoveredColumnIndex == colIndex)
        {
            _hoveredColumnIndex = -1;
            _hoveredRowIndex = -1;
            RequestColumnRepaint(colIndex);
        }
        if (tooltipCleared && IsMounted)
            Invalidate();
    }

    private void HandleColumnPointerUp(PointerEvent e, int colIndex, ColumnData colData, float trailingOverlap)
    {
        var local = ToLocal(e);
        var (w, h, contentH, scrollY) = GetColumnScrollArgs(colIndex, colData, e.CurrentTarget);
        if (GetColumnScrollBar(colIndex).HandlePointerUp(e, local, w, h, 0f, trailingOverlap, scrollY, contentH))
            return;
        ClearPendingDrag();
    }

    private void HandleColumnPointerCancel(PointerEvent e, int colIndex)
    {
        if (_columnScrollBars.TryGetValue(colIndex, out var sb) && sb.HandlePointerCancel(e))
            return;
        ClearPendingDrag();
    }

    private void HandleColumnPointerDown(PointerEvent e, int colIndex, ColumnData colData, float trailingOverlap)
    {
        var local = ToLocal(e);

        if (e.Button == PointerButtons.Left && _editingEntry != null)
            CommitInlineRename();

        if (e.Button == PointerButtons.Left)
        {
            var (w, h, contentH, scrollY) = GetColumnScrollArgs(colIndex, colData, e.CurrentTarget);
            if (GetColumnScrollBar(colIndex).HandlePointerDown(
                    e, local, w, h, 0f, trailingOverlap, scrollY, contentH,
                    next => SetColumnScrollFromBar(colIndex, colData, next)))
            {
                CancelPendingSlowRename();
                e.CurrentTarget?.Focus();
                _focusedColumnIndex = colIndex;
                ClearPendingDrag();
                return;
            }
        }

        var rowIdx = HitTestRowIndex(colData, local, trailingOverlap);

        if (e.Button == PointerButtons.Right)
        {
            e.StopPropagation();
            CancelPendingSlowRename();
            ClearPendingDrag();
            var (w, h, contentH, scrollY) = GetColumnScrollArgs(colIndex, colData, e.CurrentTarget);
            if (GetColumnScrollBar(colIndex).IsPointInTrack(local, w, h, 0f, trailingOverlap, scrollY, contentH))
            {
                e.PreventDefault();
                return;
            }
            var target = rowIdx >= 0 && rowIdx < colData.Items.Count ? colData.Items[rowIdx] : null;
            OnContextMenu?.Invoke(colIndex, target, e.Position);
            return;
        }

        if (e.Button != PointerButtons.Left) return;

        // Match Avalonia FastColumnList `:focus-visible`: mouse clicks clear the keyboard focus ring
        // so selected rows render as a clean borderless blue pill (SelectionOutlineShadow = none).
        _keyboardFocusVisible = false;
        e.CurrentTarget?.Focus();
        _focusedColumnIndex = colIndex;

        if (rowIdx < 0 || rowIdx >= colData.Items.Count)
        {
            CancelPendingSlowRename();
            ClearPendingDrag();
            OnBlankClick?.Invoke(colIndex);
            RequestColumnRepaint(colIndex);
            return;
        }

        var clicked = colData.Items[rowIdx];
        var hasCommandModifier = e.Modifiers.HasFlag(KeyModifiers.Meta) || e.Modifiers.HasFlag(KeyModifiers.Control);
        var hasShiftModifier = e.Modifiers.HasFlag(KeyModifiers.Shift);
        var wasAlreadySingleSelected = !hasCommandModifier
            && !hasShiftModifier
            && IsSingleSelected(colIndex, clicked.FullPath);

        _keyboardFocusPath = clicked.FullPath;
        _dragPending = true;
        _dragColumnIndex = colIndex;
        _dragEntry = clicked;
        _dragStartWindowPos = e.Position;
        _dragSourceElement = e.CurrentTarget;

        OnSelectEntry?.Invoke(colIndex, clicked);
        if (_doubleClick.RegisterClick(clicked.FullPath, local, e.ClickCount))
        {
            CancelPendingSlowRename();
            OpenEntry(colIndex, clicked);
        }
        else if (wasAlreadySingleSelected
            && e.ClickCount < 2
            && CanSlowRenameEntry(clicked)
            && !IsSlowRenameSuppressed(clicked.FullPath))
        {
            ScheduleSlowRename(colIndex, clicked, colData.DirectoryPath);
        }
        else
        {
            CancelPendingSlowRename();
        }
        RequestColumnRepaint(colIndex);
    }

    private void HandleColumnDoubleClick(PointerEvent e, int colIndex, ColumnData colData, float trailingOverlap)
    {
        CancelPendingSlowRename();
        var local = ToLocal(e);
        var (w, h, contentH, scrollY) = GetColumnScrollArgs(colIndex, colData, e.CurrentTarget);
        if (GetColumnScrollBar(colIndex).IsPointInTrack(local, w, h, 0f, trailingOverlap, scrollY, contentH))
            return;
        var rowIdx = HitTestRowIndex(colData, local, trailingOverlap);
        if (rowIdx < 0 || rowIdx >= colData.Items.Count) return;
        var entry = colData.Items[rowIdx];
        if (_doubleClick.TryClaimOpenFromDoubleClick(entry.FullPath, local))
            OpenEntry(colIndex, entry);
    }

    private void HandleColumnKeyDown(KeyEvent ke, int colIndex, ColumnData colData)
    {
        if (_editingEntry != null)
        {
            if (ke.Key == "Escape")
            {
                ke.PreventDefault();
                ke.StopPropagation();
                CancelInlineRename();
            }
            return;
        }

        var items = colData.Items;

        if (ke.Key == "Escape")
        {
            CancelPendingSlowRename();
            FileDragService.CancelActiveDrag();
            _hoverOpen.Cancel();
            ClearDragOverlay();
            return;
        }

        if (FileDragService.IsSpaceKey(ke))
        {
            CancelPendingSlowRename();
            ke.PreventDefault();
            ke.StopPropagation();
            var target = ResolveActiveEntry(colIndex, colData);
            if (target != null)
                OnPreview?.Invoke(target);
            return;
        }

        if (string.Equals(ke.Key, "F2", StringComparison.OrdinalIgnoreCase))
        {
            CancelPendingSlowRename();
            var target = ResolveActiveEntry(colIndex, colData);
            if (CanRenameEntry(target))
            {
                ke.PreventDefault();
                ke.StopPropagation();
                TriggerRename(colIndex, target!);
            }
            return;
        }

        if (ke.Key is "ArrowDown" or "ArrowUp" or "Home" or "End" or "PageUp" or "PageDown")
        {
            CancelPendingSlowRename();
            ke.PreventDefault();
            if (items.Count == 0) return;
            var currentIdx = FindActiveRowIndex(colIndex, colData);
            var page = Math.Max(1, (int)(GetViewportHeight(colData.DirectoryPath) / RowHeight) - 1);
            var nextIdx = ke.Key switch
            {
                "ArrowUp" => currentIdx <= 0 ? 0 : currentIdx - 1,
                "ArrowDown" => currentIdx < 0 ? 0 : Math.Min(items.Count - 1, currentIdx + 1),
                "Home" => 0,
                "End" => items.Count - 1,
                "PageUp" => currentIdx < 0 ? 0 : Math.Max(0, currentIdx - page),
                "PageDown" => currentIdx < 0 ? 0 : Math.Min(items.Count - 1, currentIdx + page),
                _ => -1
            };
            if (nextIdx < 0) return;
            var nextItem = items[nextIdx];
            _keyboardFocusPath = nextItem.FullPath;
            _keyboardFocusVisible = true;
            EnsureRowVisible(colData.DirectoryPath, nextIdx, items.Count);
            if (OnSelectRowIndex != null)
                OnSelectRowIndex(colIndex, nextIdx, ke.Modifiers.HasFlag(KeyModifiers.Shift));
            else
                OnSelectEntry?.Invoke(colIndex, nextItem);
            RequestColumnRepaint(colIndex);
            return;
        }

        if (ke.Key == "ArrowRight")
        {
            CancelPendingSlowRename();
            ke.PreventDefault();
            _keyboardFocusVisible = true;
            if (OnMoveFocusRight != null)
                OnMoveFocusRight();
            else if (colIndex + 1 < _lastColumns.Count)
                FocusColumn(colIndex + 1);
            return;
        }

        if (ke.Key == "ArrowLeft")
        {
            CancelPendingSlowRename();
            ke.PreventDefault();
            _keyboardFocusVisible = true;
            if (OnMoveFocusLeft != null)
                OnMoveFocusLeft();
            else if (colIndex > 0)
                FocusColumn(colIndex - 1);
            return;
        }

        if (ke.Key == "Enter")
        {
            CancelPendingSlowRename();
            ke.PreventDefault();
            var target = ResolveActiveEntry(colIndex, colData);
            if (target == null) return;
            if (OperatingSystem.IsMacOS() && CanRenameEntry(target))
            {
                ke.StopPropagation();
                TriggerRename(colIndex, target);
            }
            else
            {
                OpenEntry(colIndex, target);
            }
        }
    }

    private void FocusColumn(int colIndex)
    {
        var prev = _focusedColumnIndex;
        _focusedColumnIndex = colIndex;
        if (_columnRefs.TryGetValue(colIndex, out var colRef) && colRef.Current is { } el)
            el.Focus();
        if (prev >= 0 && prev != colIndex) RequestColumnRepaint(prev);
        RequestColumnRepaint(colIndex);
    }

    private void HandleColumnDragOver(DragEvent de, int colIndex, ColumnData colData, float trailingOverlap)
    {
        if (IsBrowseOnly)
        {
            _hoverOpen.Cancel();
            de.Effect = DragDropEffects.None;
            ClearDragOverlay();
            return;
        }

        var local = ToLocal(de.CurrentTarget, de.Position);
        var rowIdx = HitTestRowIndex(colData, local, trailingOverlap);
        var rowEntry = rowIdx >= 0 && rowIdx < colData.Items.Count ? colData.Items[rowIdx] : null;
        var targetIsRowDir = rowEntry != null && IsExpandable(rowEntry);
        var targetDir = targetIsRowDir ? rowEntry!.FullPath : colData.DirectoryPath;

        var sources = FileDragService.ExtractPaths(de.Data);
        var crossVolume = HasCrossVolumeSource(sources, targetDir);
        var effect = FileDropPolicy.GetEffect(sources, targetDir, de.AllowedEffects, de.Modifiers, crossVolume);
        de.Effect = effect;

        var nextRowPath = effect != DragDropEffects.None && targetIsRowDir ? targetDir : null;
        var nextColPath = effect != DragDropEffects.None && !targetIsRowDir ? targetDir : null;
        var nextColIdx = effect != DragDropEffects.None ? colIndex : -1;
        var changed = !string.Equals(_dragOverPath, nextRowPath, StringComparison.Ordinal)
            || !string.Equals(_dragOverColumnPath, nextColPath, StringComparison.Ordinal)
            || _dragOverColumnIndex != nextColIdx;

        _dragOverPath = nextRowPath;
        _dragOverColumnPath = nextColPath;
        _dragOverColumnIndex = nextColIdx;

        if (effect != DragDropEffects.None)
        {
            de.PreventDefault();
            if (targetIsRowDir && rowEntry != null)
            {
                var capturedFolder = rowEntry;
                _hoverOpen.Schedule(capturedFolder.FullPath, () => SpringOpenFolder(colIndex, capturedFolder));
            }
            else
            {
                _hoverOpen.Cancel();
            }
        }
        else
        {
            _hoverOpen.Cancel();
        }

        if (changed) RequestFastRepaintAll();
    }

    private void SpringOpenFolder(int colIndex, FileSystemEntry folder)
    {
        if (!IsMounted) return;
        ClearDragOverlay();
        OnSpringLoad?.Invoke(colIndex, folder);
    }

    private void HandleColumnDragLeave(int colIndex, ColumnData colData)
    {
        _hoverOpen.Cancel();
        var colNorm = NormalizePath(colData.DirectoryPath);
        var cleared = false;
        if (_dragOverColumnPath != null && string.Equals(NormalizePath(_dragOverColumnPath), colNorm, StringComparison.Ordinal))
        {
            _dragOverColumnPath = null;
            cleared = true;
        }
        if (_dragOverColumnIndex == colIndex)
        {
            _dragOverColumnIndex = -1;
            cleared = true;
        }
        if (_dragOverPath != null)
        {
            _dragOverPath = null;
            cleared = true;
        }
        if (cleared) RequestColumnRepaint(colIndex);
    }

    private void HandleColumnDrop(DragEvent de, int colIndex, ColumnData colData, float trailingOverlap)
    {
        _hoverOpen.Cancel();
        if (IsBrowseOnly)
        {
            de.Effect = DragDropEffects.None;
            ClearDragOverlay();
            RequestColumnRepaint(colIndex);
            return;
        }

        var local = ToLocal(de.CurrentTarget, de.Position);
        var rowIdx = HitTestRowIndex(colData, local, trailingOverlap);
        var rowEntry = rowIdx >= 0 && rowIdx < colData.Items.Count ? colData.Items[rowIdx] : null;
        var targetIsRowDir = rowEntry != null && IsExpandable(rowEntry);
        var targetDir = targetIsRowDir ? rowEntry!.FullPath : colData.DirectoryPath;

        ClearDragOverlay();

        var sources = FileDragService.ExtractPaths(de.Data);
        var crossVolume = HasCrossVolumeSource(sources, targetDir);
        var effect = FileDropPolicy.GetEffect(sources, targetDir, de.AllowedEffects, de.Modifiers, crossVolume);
        de.Effect = effect;

        if (effect != DragDropEffects.None && sources.Count > 0)
        {
            de.PreventDefault();
            var forceCopy = effect == DragDropEffects.Copy;
            if (OnDropFiles != null)
                OnDropFiles(sources, targetDir, forceCopy);
            else
                FileDragService.DispatchFileDrop(sources, targetDir, forceCopy);
        }

        RequestColumnRepaint(colIndex);
    }

    private void ClearDragOverlay()
    {
        if (_dragOverPath == null && _dragOverColumnPath == null && _dragOverColumnIndex < 0) return;
        _dragOverPath = null;
        _dragOverColumnPath = null;
        _dragOverColumnIndex = -1;
        RequestFastRepaintAll();
    }

    private void ClearPendingDrag()
    {
        _dragPending = false;
        _dragColumnIndex = -1;
        _dragEntry = null;
        _dragSourceElement = null;
    }

    private static bool HasCrossVolumeSource(IReadOnlyList<string> sources, string targetDir)
    {
        for (var i = 0; i < sources.Count; i++)
        {
            if (!FileDropPolicy.AreSameVolume(sources[i], targetDir))
                return true;
        }
        return false;
    }

    private bool IsExpandable(FileSystemEntry entry)
        => CanExpandEntry?.Invoke(entry) ?? entry.IsFolder;

    private bool IsEntrySelectedInActiveColumn(FileSystemEntry item)
    {
        if (SelectedPaths != null)
            return SelectedPaths.Contains(item.FullPath);
        if (SelectedEntry != null)
            return PathsEqual(item.FullPath, SelectedEntry.FullPath);
        return item.IsSelected;
    }

    private int FindActiveRowIndex(int colIndex, ColumnData colData)
    {
        if (!string.IsNullOrEmpty(_keyboardFocusPath))
        {
            var kf = FindIndex(colData.Items, _keyboardFocusPath);
            if (kf >= 0) return kf;
        }
        if (colIndex == ActiveColumnIndex && SelectedEntry != null)
        {
            var sel = FindIndex(colData.Items, SelectedEntry.FullPath);
            if (sel >= 0) return sel;
        }
        if (!string.IsNullOrEmpty(colData.ExpandedChildPath))
        {
            var anc = FindIndex(colData.Items, colData.ExpandedChildPath);
            if (anc >= 0) return anc;
        }
        return -1;
    }

    private FileSystemEntry? ResolveActiveEntry(int colIndex, ColumnData colData)
    {
        var idx = FindActiveRowIndex(colIndex, colData);
        if (idx >= 0 && idx < colData.Items.Count)
            return colData.Items[idx];
        if (colIndex == ActiveColumnIndex && SelectedEntry != null)
            return SelectedEntry;
        return null;
    }

    private void OpenEntry(int colIndex, FileSystemEntry entry)
    {
        if (OnOpenEntry != null)
        {
            OnOpenEntry(colIndex, entry);
            return;
        }
        if (!entry.IsDirectory)
            OpenSelectedFile(entry);
    }

    private void OpenSelectedFile(FileSystemEntry entry)
    {
        var launcher = App.Services?.GetService<IApplicationLauncherService>();
        if (launcher != null)
        {
            var task = launcher.OpenFileAsync(entry.FullPath);
            GC.KeepAlive(task);
            return;
        }
        OnPreview?.Invoke(entry);
    }

    private int GetFocusedPaneIndex(int columnCount, bool detailActive)
    {
        var lastPane = columnCount - 1 + (detailActive ? 1 : 0);
        if (PeekingColumnIndex >= 0 && PeekingColumnIndex < columnCount && PeekingColumnIndex < lastPane)
            return PeekingColumnIndex;
        return Math.Max(0, lastPane);
    }

    private void PaintColumn(DrawingSurfacePaintContext ctx, int colIndex, ColumnData colData, float trailingOverlap)
        => PaintColumnCore(ctx.TextEngine, ctx.DrawingContext, ctx.ContentBox.Width, ctx.ContentBox.Height, colIndex, colData, trailingOverlap);

    internal void PaintColumnForTest(
        TextEngine engine,
        DrawingContext dc,
        float width,
        float height,
        int colIndex,
        float trailingOverlap = 0f)
    {
        if (colIndex < 0 || colIndex >= _lastColumns.Count)
            throw new ArgumentOutOfRangeException(nameof(colIndex));
        PaintColumnCore(engine, dc, width, height, colIndex, _lastColumns[colIndex], trailingOverlap);
    }

    private void PaintColumnCore(
        TextEngine engine,
        DrawingContext dc,
        float width,
        float height,
        int colIndex,
        ColumnData colData,
        float trailingOverlap)
    {
        ColumnSurfaceDrawCount++;
        _lastTextEngine = engine;
        _columnViewportHeights[colData.DirectoryPath] = height;
        _columnViewportWidths[colData.DirectoryPath] = width;

        var items = colData.Items;
        var maxScroll = GetMaxScroll(items.Count, height);
        var scrollY = Math.Clamp(GetScrollY(colData.DirectoryPath), 0f, maxScroll);
        _columnScrollY[colData.DirectoryPath] = scrollY;

        var dark = ThemeStylesheet.IsDark;
        var themed = ThemeStylesheet.IsThemedBackdrop;

        var textPrimary = dark ? global::AwAUI.Color.FromRgb(236, 238, 242) : global::AwAUI.Color.FromRgb(29, 29, 31);
        var textMuted = dark ? global::AwAUI.Color.FromRgb(164, 170, 181) : global::AwAUI.Color.FromRgb(89, 96, 107);
        var hoverBg = themed
            ? (dark ? global::AwAUI.Color.FromRgba(255, 255, 255, 26) : global::AwAUI.Color.FromRgba(15, 23, 42, 18))
            : (dark ? global::AwAUI.Color.FromRgb(43, 48, 56) : global::AwAUI.Color.FromRgb(236, 238, 242));
        var selectedBg = themed
            ? (dark ? global::AwAUI.Color.FromRgba(91, 155, 255, 76) : global::AwAUI.Color.FromRgba(36, 99, 212, 46))
            : (dark ? global::AwAUI.Color.FromRgb(40, 62, 97) : global::AwAUI.Color.FromRgb(229, 238, 252));
        var selectedHoverBg = themed
            ? (dark ? global::AwAUI.Color.FromRgba(91, 155, 255, 92) : global::AwAUI.Color.FromRgba(36, 99, 212, 62))
            : (dark ? global::AwAUI.Color.FromRgb(50, 76, 116) : global::AwAUI.Color.FromRgb(216, 230, 250));
        var inactiveSelectedBg = themed
            ? (dark ? global::AwAUI.Color.FromRgba(255, 255, 255, 22) : global::AwAUI.Color.FromRgba(15, 23, 42, 16))
            : (dark ? global::AwAUI.Color.FromRgb(36, 39, 45) : global::AwAUI.Color.FromRgb(243, 244, 246));
        var dragOverBg = themed
            ? (dark ? global::AwAUI.Color.FromRgba(91, 155, 255, 86) : global::AwAUI.Color.FromRgba(36, 99, 212, 56))
            : (dark ? global::AwAUI.Color.FromRgb(40, 62, 97) : global::AwAUI.Color.FromRgb(229, 238, 252));
        var focusRingColor = dark ? global::AwAUI.Color.FromRgb(138, 180, 255) : global::AwAUI.Color.FromRgb(36, 99, 212);
        var thumbShadowColor = dark ? global::AwAUI.Color.FromRgba(0, 0, 0, 112) : global::AwAUI.Color.FromRgba(0, 0, 0, 40);

        dc.Save();
        dc.ClipRect(new Rect(0f, 0f, width, height), true);

        if (colData.IsLoading)
        {
            if (_loadingStartTicks.TryGetValue(colData.DirectoryPath, out var startTs)
                && Stopwatch.GetElapsedTime(startTs).TotalMilliseconds >= SkeletonDelayMs)
            {
                RenderSkeleton(dc, width, height, trailingOverlap, textMuted);
            }
            dc.Restore();
            return;
        }

        var isActiveCol = colIndex == ActiveColumnIndex;
        var isColFocused = IsPaneFocused
            && (_focusedColumnIndex == colIndex || (_columnRefs.TryGetValue(colIndex, out var cr) && cr.Current?.IsFocused == true));
        var dragRowNorm = string.IsNullOrEmpty(_dragOverPath) ? null : NormalizePath(_dragOverPath);
        var isColDropTarget = _dragOverColumnIndex == colIndex
            && _dragOverColumnPath != null
            && PathsEqual(_dragOverColumnPath, colData.DirectoryPath);
        var middleMode = ResolveMiddleTruncationMode();

        if (items.Count > 0 && height > 0f)
        {
            var first = Math.Clamp((int)Math.Floor((scrollY - TopPadding) / RowHeight), 0, items.Count);
            var end = Math.Clamp((int)Math.Ceiling((scrollY + height - TopPadding) / RowHeight) + 1, first, items.Count);
            var rowWidth = Math.Max(0f, width - OuterInsetX * 2f);
            var fillRadius = RowCornerRadius - 0.5f;

            for (var i = first; i < end; i++)
            {
                var item = items[i];
                var rowY = TopPadding + i * RowHeight - scrollY;
                var rowRect = new Rect(OuterInsetX, rowY, rowWidth, RowHeight);
                var fillRect = Deflate(rowRect, 0.5f);
                var fillRr = new RoundRect(fillRect, fillRadius);

                var isSelected = isActiveCol && IsEntrySelectedInActiveColumn(item);
                var isAncestor = !isSelected
                    && !string.IsNullOrEmpty(colData.ExpandedChildPath)
                    && PathsEqual(item.FullPath, colData.ExpandedChildPath);
                var isHovered = _hoveredColumnIndex == colIndex && _hoveredRowIndex == i;
                var isDragRow = dragRowNorm != null
                    && IsExpandable(item)
                    && string.Equals(NormalizePath(item.FullPath), dragRowNorm, StringComparison.Ordinal);
                var hasFocusRing = isColFocused
                    && _keyboardFocusVisible
                    && !string.IsNullOrEmpty(_keyboardFocusPath)
                    && PathsEqual(item.FullPath, _keyboardFocusPath);

                if (isDragRow)
                {
                    dc.FillRoundRect(in fillRr, dragOverBg);
                    dc.StrokeRoundRect(in fillRr, focusRingColor, new Stroke(1.25f));
                }
                else if (isSelected)
                {
                    dc.FillRoundRect(in fillRr, isHovered ? selectedHoverBg : selectedBg);
                }
                else if (isAncestor)
                {
                    dc.FillRoundRect(in fillRr, isHovered ? hoverBg : inactiveSelectedBg);
                }
                else if (isHovered)
                {
                    dc.FillRoundRect(in fillRr, hoverBg);
                }

                if (hasFocusRing)
                {
                    // Single crisp inset focus ring matching Avalonia FocusOutlineShadow (inset 0 0 0 2 #2463D4 / #8AB4FF).
                    var ringRect = Deflate(rowRect, 1f);
                    var ringRr = new RoundRect(ringRect, MathF.Max(0f, RowCornerRadius - 1f));
                    dc.StrokeRoundRect(in ringRr, focusRingColor, new Stroke(1.5f));
                }

                var isCut = item.IsCut || CutPaths.Contains(item.FullPath);
                if (isCut)
                {
                    var layerOpts = new LayerOptions(0.45f, BlendMode.SrcOver, null);
                    dc.PushLayer(in layerOpts);
                }

                var iconX = rowRect.X + InnerInsetX;
                var iconY = rowRect.Y + (RowHeight - IconSize) * 0.5f;
                var iconRect = new Rect(iconX, iconY, IconSize, IconSize);
                var iconBmp = GetDisplayBitmap(item, 36, out var isPhotoThumb);
                if (iconBmp?.NativeBitmap is { } awBmp)
                    DrawBitmap(dc, awBmp, iconRect, isPhotoThumb, thumbShadowColor);
                if (item.IsCloudDownloading)
                {
                    CloudIconOverlay.DrawWaveOverlay(
                        dc,
                        iconRect,
                        _cloudWavePhase,
                        CloudIconOverlay.ResolveAccentColor(dark),
                        isCompact: true);
                }
                else if (item.IsCloudOnly)
                {
                    CloudIconOverlay.DrawCloudBadge(
                        dc,
                        iconRect,
                        isLarge: false,
                        isDark: dark,
                        avoidBottomRight: item.HasStatusBadge);
                }
                if (item.HasStatusBadge)
                {
                    FastFileListView.DrawStatusBadge(
                        engine,
                        dc,
                        item,
                        iconRect,
                        isGrid: false,
                        FastFileListView.ResolveStatusBadgeBorderColor(dark));
                }

                var showChevron = IsExpandable(item);
                var isEditing = _editingEntry != null
                    && _editingColumnIndex == colIndex
                    && FastFileListView.IsSameRenameIdentity(_editingEntry, item);
                if (!isEditing)
                {
                    var contentRight = rowRect.Right - trailingOverlap;
                    var nameX = iconRect.Right + 6f;
                    var rightEdge = contentRight - InnerInsetX - (showChevron ? ChevronSlotWidth : 2f);
                    var maxNameW = Math.Max(1f, rightEdge - nameX);
                    var displayName = string.IsNullOrEmpty(item.DisplayName) ? item.Name : item.DisplayName;
                    DrawText(engine, dc, displayName, 13f, textPrimary, MathF.Round(nameX), rowRect.Y + 6.5f, maxNameW, middleMode);
                }

                if (showChevron)
                {
                    var contentRight = rowRect.Right - trailingOverlap;
                    var cx = contentRight - InnerInsetX - 6f;
                    var cy = rowRect.Y + RowHeight * 0.5f;
                    FluentIcon.DrawChevron(
                        dc,
                        expanded: false,
                        cx,
                        cy,
                        FluentIcon.TreeChevronSize,
                        FluentIcon.ResolveTreeChevronColor(dark));
                }

                if (isCut)
                    dc.PopLayer();
            }
        }

        if (isColDropTarget)
        {
            var dropW = Math.Max(0f, width - trailingOverlap - 2f);
            var dropRect = new RoundRect(new Rect(1f, 1f, dropW, Math.Max(0f, height - 2f)), 4f);
            dc.StrokeRoundRect(in dropRect, focusRingColor, new Stroke(2f));
        }

        // Unified smooth animated scrollbar (4px faint idle -> 8px hover -> 9px pressed, offset left of overlap)
        var contentHeight = items.Count * RowHeight + TopPadding * 2f;
        GetColumnScrollBar(colIndex).Paint(dc, width, height, 0f, trailingOverlap, scrollY, contentHeight, dark);

        dc.Restore();
    }

    private static void RenderSkeleton(
        DrawingContext dc,
        float width,
        float height,
        float trailingOverlap,
        global::AwAUI.Color baseColor)
    {
        var layerOpts = new LayerOptions(0.16f, BlendMode.SrcOver, null);
        dc.PushLayer(in layerOpts);
        var count = Math.Min(18, (int)MathF.Ceiling(height / RowHeight));
        for (var i = 0; i < count; i++)
        {
            var y = TopPadding + i * RowHeight;
            var iconX = OuterInsetX + InnerInsetX;
            var iconRr = new RoundRect(new Rect(iconX, y + 5f, IconSize, IconSize), 4f);
            dc.FillRoundRect(in iconRr, baseColor);
            var barX = iconX + IconSize + 8f;
            var maxW = MathF.Max(20f, width - trailingOverlap - barX - 24f);
            var w = maxW * (0.45f + (i % 4) * 0.13f);
            var barRr = new RoundRect(new Rect(barX, y + 9f, w, 10f), 3f);
            dc.FillRoundRect(in barRr, baseColor);
        }
        dc.PopLayer();
    }

    private static Node CreateLeftStackShadowLayer(bool dark) => new DrawingSurface
    {
        Style = $"position:absolute;left:{-ShadowMarginLeft:0.#}px;top:0;bottom:0;width:{ShadowTotalWidth:0.#}px;pointer-events:none;z-index:2;",
        ClipToBounds = false,
        PaintVersion = dark ? 1 : 0,
        Draw = ctx => DrawLeftStackShadow(ctx, dark)
    };

    private static void DrawLeftStackShadow(DrawingSurfacePaintContext ctx, bool dark)
    {
        var strip = LeftShadowCache.GetOrAdd(dark, static d => BuildLeftShadowStrip(d));
        var w = ctx.ContentBox.Width;
        var h = ctx.ContentBox.Height;
        if (w <= 0.5f || h <= 0.5f) return;

        var cornerH = MathF.Min(strip.CornerHeight, h * 0.5f);
        var midH = MathF.Max(0f, h - cornerH * 2f);
        var dc = ctx.DrawingContext;
        dc.DrawImage(strip.Top, new Rect(0f, 0f, w, cornerH), ImageSampling.Linear, 1f);
        if (midH > 0.1f)
            dc.DrawImage(strip.Middle, new Rect(0f, cornerH, w, midH), ImageSampling.Linear, 1f);
        dc.DrawImage(strip.Bottom, new Rect(0f, h - cornerH, w, cornerH), ImageSampling.Linear, 1f);
    }

    internal static (byte PeakLeftAlpha, byte CardInteriorAlpha) MeasureLeftShadowStripForTesting(bool dark)
    {
        var strip = LeftShadowCache.GetOrAdd(dark, static d => BuildLeftShadowStrip(d));
        var mid = strip.Middle;
        var midRow = mid.GetRow(mid.Size.Height / 2);
        var boundaryPx = Math.Clamp((int)MathF.Round(ShadowMarginLeft * 2f), 1, mid.Size.Width - 2);
        byte peakLeft = 0;
        for (var x = 0; x < boundaryPx; x++)
        {
            var a = midRow[x * 4 + 3];
            if (a > peakLeft) peakLeft = a;
        }
        var interiorX = Math.Min(mid.Size.Width - 1, boundaryPx + 6);
        var interiorAlpha = midRow[interiorX * 4 + 3];
        return (peakLeft, interiorAlpha);
    }

    private static LeftShadowStrip BuildLeftShadowStrip(bool dark)
    {
        // Exact ThemeTokens.axaml ColumnStackShadow (borderless restrained left depth):
        // Light: -5 0 12 -2 #12000000, -1 0 3 0 #08000000
        // Dark:  -6 0 14 -2 #38000000, -1 0 0 0 #14FFFFFF
        (float OffsetX, float Blur, float Spread, SKColor Color)[] layers = dark
            ? [(-6f, 14f, -2f, new SKColor(0, 0, 0, 0x38)), (-1f, 0f, 0f, new SKColor(255, 255, 255, 0x14))]
            : [(-5f, 12f, -2f, new SKColor(0, 0, 0, 0x12)), (-1f, 3f, 0f, new SKColor(0, 0, 0, 0x08))];

        const int scale = 2;
        var totalW = ShadowTotalWidth;
        var cornerH = StackCornerRadius + 12f;
        const float midH = 12f;
        const float padY = 20f;
        var bodyH = cornerH * 2f + midH;
        var canvasH = bodyH + padY * 2f;
        var wPx = Math.Max(1, (int)MathF.Round(totalW * scale));
        var canvasHPx = Math.Max(1, (int)MathF.Round(canvasH * scale));
        var padYPx = Math.Max(0, (int)MathF.Round(padY * scale));
        var cPx = Math.Max(1, (int)MathF.Round(cornerH * scale));
        var mPx = Math.Max(1, (int)MathF.Round(midH * scale));

        var info = new SKImageInfo(wPx, canvasHPx, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var full = new SKBitmap(info);
        using (var canvas = new SKCanvas(full))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Scale(scale, scale);

            var cardBody = new SKRect(ShadowMarginLeft, padY, totalW + 40f, padY + bodyH);
            foreach (var layer in layers)
            {
                var casterRect = SKRect.Inflate(cardBody, layer.Spread, layer.Spread);
                var r = MathF.Max(0f, StackCornerRadius + layer.Spread);
                if (layer.Blur > 0.01f)
                {
                    var sigma = MathF.Max(0.25f, layer.Blur * 0.5f);
                    // Opaque Black source alpha so CreateDropShadowOnly applies layer.Color.Alpha once (not squared).
                    using var filter = SKImageFilter.CreateDropShadowOnly(layer.OffsetX, 0f, sigma, sigma, layer.Color);
                    using var paint = new SKPaint
                    {
                        IsAntialias = true,
                        Color = SKColors.Black,
                        ImageFilter = filter
                    };
                    canvas.DrawRoundRect(casterRect, r, r, paint);
                }
                else
                {
                    casterRect.Offset(layer.OffsetX, 0f);
                    using var paint = new SKPaint { IsAntialias = true, Color = layer.Color };
                    canvas.DrawRoundRect(casterRect, r, r, paint);
                }
            }

            // Erase card interior (+0.35px anti-alias cleanup) so zero shadow pixels ever touch or darken
            // the frosted glass surface when painted at z-index: 2.
            using var clearPaint = new SKPaint { IsAntialias = true, BlendMode = SKBlendMode.Clear };
            var clearRect = SKRect.Inflate(cardBody, 0.35f, 0.35f);
            var clearR = StackCornerRadius + 0.35f;
            canvas.DrawRoundRect(clearRect, clearR, clearR, clearPaint);
        }

        return new LeftShadowStrip
        {
            Width = totalW,
            CornerHeight = cornerH,
            Top = SliceToAwBitmap(full, 0, padYPx, wPx, cPx),
            Middle = SliceToAwBitmap(full, 0, padYPx + cPx, wPx, mPx),
            Bottom = SliceToAwBitmap(full, 0, padYPx + cPx + mPx, wPx, cPx)
        };
    }

    private static global::AwAUI.Graphics.Bitmap SliceToAwBitmap(SKBitmap src, int x, int y, int w, int h)
    {
        var aw = new global::AwAUI.Graphics.Bitmap(
            new PixelSize(w, h),
            global::AwAUI.Graphics.PixelFormat.Bgra8888);
        var srcBase = src.GetPixels();
        var srcStride = src.RowBytes;
        var rowBytes = w * 4;
        var copyBytes = Math.Min(rowBytes, aw.RowBytes);
        for (var row = 0; row < h; row++)
        {
            var dstSpan = aw.GetRow(row);
            var srcPtr = IntPtr.Add(srcBase, (y + row) * srcStride + x * 4);
            unsafe
            {
                Buffer.MemoryCopy(
                    (void*)srcPtr,
                    Unsafe.AsPointer(ref MemoryMarshal.GetReference(dstSpan)),
                    dstSpan.Length,
                    copyBytes);
            }
        }
        aw.Invalidate();
        return aw;
    }

    private static Rect Deflate(Rect r, float amount)
        => new(r.X + amount, r.Y + amount, Math.Max(0f, r.Width - amount * 2f), Math.Max(0f, r.Height - amount * 2f));

    private static void DrawBitmap(
        DrawingContext dc,
        global::AwAUI.Graphics.Bitmap bmp,
        Rect bounds,
        bool withShadow,
        global::AwAUI.Color shadowColor)
    {
        var imgW = (float)bmp.Size.Width;
        var imgH = (float)bmp.Size.Height;
        if (imgW <= 0f || imgH <= 0f) return;

        var scale = MathF.Min(bounds.Width / imgW, bounds.Height / imgH);
        var drawW = imgW * scale;
        var drawH = imgH * scale;
        var dest = new Rect(
            bounds.X + (bounds.Width - drawW) * 0.5f,
            bounds.Y + (bounds.Height - drawH) * 0.5f,
            drawW,
            drawH);

        if (withShadow)
        {
            var shadowRr = new RoundRect(dest, 0f);
            var shadow = new BoxShadow(0f, 0f, 3f, 0f, shadowColor, false);
            dc.DrawBoxShadow(in shadowRr, in shadow);
        }

        dc.DrawImage(bmp, dest, ImageSampling.Linear, 1f);
    }

    private void OnProvidedThumbnailDecoded()
    {
        if (!IsMounted && !_isMountedLifecycle)
        {
            _paintVersion++;
            return;
        }
        if (IsMounted)
            PostRepaintAllIfMounted();
        else
            RequestFastRepaintAll();
    }

    internal Avalonia.Media.Imaging.Bitmap? ResolveDragIconForTest(FileSystemEntry entry)
        => ResolveDragIcon(entry);

    internal Avalonia.Media.Imaging.Bitmap GetDisplayBitmapForTest(FileSystemEntry item, int size, out bool isPhotoThumb)
        => GetDisplayBitmap(item, size, out isPhotoThumb);

    internal void ObserveEntriesForTest() => ObserveCloudEntries();

    private Avalonia.Media.Imaging.Bitmap? ResolveDragIcon(FileSystemEntry entry)
    {
        var iconSource = entry.DetailsIconSource;
        if (iconSource.IsDirectory)
        {
            if (entry.IsVirtual || iconSource.IconKey.StartsWith("ai-", StringComparison.Ordinal))
            {
                if (FastFileListView.TryGetCachedProvidedThumbnail(entry, 96) is { } providedThumb)
                    return providedThumb;
            }
            if (iconSource.IconKey.StartsWith("ai-", StringComparison.Ordinal))
                return SvgIconCache.GetAiIcon(iconSource.IconKey, 96);
            var style = SvgIconCache.FolderStyle;
            if (style != FolderPhotoCoverStyle.Default)
            {
                foreach (var sz in new[] { 48, 96, 36 })
                {
                    if (SharedFolderCoverCache.TryGetValue($"{entry.FullPath}:{style}:{sz}", out var cover) && cover != null)
                        return cover;
                }
            }
            return SvgIconCache.GetFolderIcon(96, style);
        }
        if (entry.IsVirtual)
        {
            if (FastFileListView.TryGetCachedProvidedThumbnail(entry, 96) is { } providedThumb)
                return providedThumb;
            return SvgIconCache.GetFileIcon(iconSource.IconKey, iconSource.Extension, 96);
        }
        if (CanUseColumnThumbnail(entry))
        {
            foreach (var sz in new[] { 128, 96, 36 })
            {
                if (ThumbCache.TryGetValue($"{entry.FullPath}:{sz}", out var cached) && cached != null)
                    return cached;
            }
        }
        return SvgIconCache.GetFileIcon(iconSource.IconKey, iconSource.Extension, 96);
    }

    private Avalonia.Media.Imaging.Bitmap GetCachedTypeIcon(string iconKey, string extension, bool isDirectory, int size, FolderPhotoCoverStyle style)
    {
        var effectiveStyle = isDirectory && !iconKey.StartsWith("ai-", StringComparison.Ordinal)
            ? style
            : FolderPhotoCoverStyle.Default;
        var badge = isDirectory ? string.Empty : FileIconRenderer.GetBadgeExtension(iconKey, extension);
        var key = new ColumnTypeIconKey(iconKey, badge, isDirectory, size, effectiveStyle);
        if (_typeIconCache.TryGetValue(key, out var cached))
            return cached;

        var bmp = isDirectory
            ? (iconKey.StartsWith("ai-", StringComparison.Ordinal)
                ? SvgIconCache.GetAiIcon(iconKey, size)
                : SvgIconCache.GetFolderIcon(size, effectiveStyle))
            : SvgIconCache.GetFileIcon(iconKey, badge, size);

        if (_typeIconCache.Count >= 256)
            _typeIconCache.Clear();
        _typeIconCache[key] = bmp;
        return bmp;
    }

    private Avalonia.Media.Imaging.Bitmap GetDisplayBitmap(FileSystemEntry item, int size, out bool isPhotoThumb)
    {
        isPhotoThumb = false;
        var iconSource = item.DetailsIconSource;
        if (iconSource.IsDirectory)
        {
            if (item.IsVirtual || iconSource.IconKey.StartsWith("ai-", StringComparison.Ordinal))
            {
                if (FastFileListView.TryGetOrQueueProvidedThumbnail(item, size, OnProvidedThumbnailDecoded) is { } providedThumb)
                    return providedThumb;
            }
            return iconSource.IconKey.StartsWith("ai-", StringComparison.Ordinal)
                ? GetCachedTypeIcon(iconSource.IconKey, iconSource.Extension, true, size, FolderPhotoCoverStyle.Default)
                : ResolveFolderBitmap(item, size, SvgIconCache.FolderStyle);
        }

        if (item.IsVirtual)
        {
            if (FastFileListView.TryGetOrQueueProvidedThumbnail(item, size, OnProvidedThumbnailDecoded) is { } providedThumb)
            {
                isPhotoThumb = true;
                return providedThumb;
            }
            return GetCachedTypeIcon(iconSource.IconKey, iconSource.Extension, false, size, FolderPhotoCoverStyle.Default);
        }

        if (CanUseColumnThumbnail(item))
        {
            var key = $"{item.FullPath}:{size}";
            if (ThumbCache.TryGetValue(key, out var cached) && cached != null)
            {
                isPhotoThumb = true;
                return cached;
            }
            if (!_thumbFailedTicks.TryGetValue(key, out var failUntil)
                || unchecked(Environment.TickCount64 - failUntil) >= 0)
            {
                if (ThumbnailService != null && ThumbInflight.TryAdd(key, 1))
                    QueueThumbnailFetch(ThumbnailService, item.FullPath, size, key);
            }
        }

        return GetCachedTypeIcon(iconSource.IconKey, iconSource.Extension, false, size, FolderPhotoCoverStyle.Default);
    }

    internal void OnCloudVisualStateChanged()
    {
        if (!IsMounted) return;
        _thumbFailedTicks.Clear();
        ObserveCloudEntries();
        SyncCloudDownloadingPresence();
        PostRepaintAllIfMounted();
    }

    private void ObserveCloudEntries()
    {
        ClearObservedCloudEntries();
        var cols = Columns;
        if (cols != null)
        {
            for (var c = 0; c < cols.Count; c++)
            {
                var entries = cols[c].Entries;
                if (entries == null) continue;
                for (var i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    if (entry == null) continue;
                    entry.PropertyChanged += OnCloudEntryPropertyChanged;
                    _observedCloudEntries.Add(entry);
                }
            }
        }
        SyncCloudDownloadingPresence();
    }

    private void ClearObservedCloudEntries()
    {
        for (var i = 0; i < _observedCloudEntries.Count; i++)
            _observedCloudEntries[i].PropertyChanged -= OnCloudEntryPropertyChanged;
        _observedCloudEntries.Clear();
        _hasCloudDownloadingRows = false;
    }

    private void OnCloudEntryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(FileSystemEntry.IsCloudDownloading)
            or nameof(FileSystemEntry.IsCloudOnly)
            or nameof(FileSystemEntry.IconUrl)
            or nameof(FileSystemEntry.ThumbnailUrl)
            or nameof(FileSystemEntry.GitStatus)
            or nameof(FileSystemEntry.HasGitChanges)
            or nameof(FileSystemEntry.HasGitBadge)
            or nameof(FileSystemEntry.GitBadgeText)
            or nameof(FileSystemEntry.GitBadgeColor)
            or nameof(FileSystemEntry.HasStatusBadge)
            or nameof(FileSystemEntry.StatusBadgeText)
            or nameof(FileSystemEntry.StatusBadgeColor)
            or nameof(FileSystemEntry.PluginBadgeText)
            or nameof(FileSystemEntry.PluginBadgeColor)
            or nameof(FileSystemEntry.PluginBadgeTooltip)))
            return;

        if (e.PropertyName is nameof(FileSystemEntry.ThumbnailUrl) or nameof(FileSystemEntry.IconUrl))
        {
            if (sender is FileSystemEntry thumbEntry)
                FastFileListView.ClearProvidedThumbnailFailure(thumbEntry);
            if (!IsMounted && !_isMountedLifecycle)
            {
                _paintVersion++;
                return;
            }
            if (IsMounted)
            {
                PostRepaintAllIfMounted();
                return;
            }
            RequestFastRepaintAll();
            return;
        }

        if (e.PropertyName == nameof(FileSystemEntry.IsCloudOnly) && sender is FileSystemEntry entry && !string.IsNullOrEmpty(entry.FullPath))
        {
            ThumbCache.RemoveByPathPrefix(entry.FullPath);
            var prefix = entry.FullPath + ":";
            foreach (var key in ThumbInflight.Keys)
            {
                if (string.Equals(key, entry.FullPath, StringComparison.Ordinal) || key.StartsWith(prefix, StringComparison.Ordinal))
                    ThumbInflight.TryRemove(key, out _);
            }
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            if (e.PropertyName is nameof(FileSystemEntry.IsCloudDownloading) or nameof(FileSystemEntry.IsCloudOnly))
                SyncCloudDownloadingPresence();
            PostRepaintAllIfMounted();
        });
    }

    private void SyncCloudDownloadingPresence()
    {
        var hasDownloading = false;
        for (var i = 0; i < _observedCloudEntries.Count; i++)
        {
            if (_observedCloudEntries[i].IsCloudDownloading)
            {
                hasDownloading = true;
                break;
            }
        }
        _hasCloudDownloadingRows = hasDownloading;
        if (IsMounted && _hasCloudDownloadingRows)
        {
            lock (_cloudWaveTimerLock)
            {
                if (_cloudWaveTimer != null) return;
                _cloudWaveTimer = new Timer(_ =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsMounted || !_hasCloudDownloadingRows)
                        {
                            StopCloudWaveTimer();
                            return;
                        }
                        _cloudWavePhase += 0.033f;
                        PostRepaintAllIfMounted();
                    });
                }, null, 33, 33);
            }
        }
        else
        {
            StopCloudWaveTimer();
        }
    }

    private void StopCloudWaveTimer()
    {
        Timer? t;
        lock (_cloudWaveTimerLock)
        {
            t = _cloudWaveTimer;
            _cloudWaveTimer = null;
        }
        t?.Dispose();
    }

    private void QueueThumbnailFetch(IThumbnailService svc, string path, int size, string key)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                var bmp = await svc.GetThumbnailBitmapAsync(path, size).ConfigureAwait(false);
                if (bmp != null)
                {
                    _thumbFailedTicks.TryRemove(key, out _);
                    ThumbCache.Set(key, bmp);
                    PostRepaintAllIfMounted();
                }
                else
                {
                    if (_thumbFailedTicks.Count >= MaxThumbFailedEntries)
                        _thumbFailedTicks.Clear();
                    _thumbFailedTicks[key] = Environment.TickCount64 + ThumbFailureTtlMs;
                }
            }
            catch
            {
                if (_thumbFailedTicks.Count >= MaxThumbFailedEntries)
                    _thumbFailedTicks.Clear();
                _thumbFailedTicks[key] = Environment.TickCount64 + ThumbFailureTtlMs;
            }
            finally { ThumbInflight.TryRemove(key, out _); }
        });
        GC.KeepAlive(task);
    }

    private Avalonia.Media.Imaging.Bitmap ResolveFolderBitmap(FileSystemEntry item, int size, FolderPhotoCoverStyle style)
    {
        if (style != FolderPhotoCoverStyle.Default
            && !item.IsVirtual
            && item.IsReadable
            && !item.IsSymbolicLink
            && Path.IsPathFullyQualified(item.FullPath)
            && GetPhotoCoverService() is { } coverSvc)
        {
            const int coverPx = 48;
            var key = $"{item.FullPath}:{style}:{coverPx}";
            if (SharedFolderCoverCache.TryGetValue(key, out var cached))
            {
                if (cached != null) return cached;
            }
            else if (SharedFolderCoverInflight.TryAdd(key, 1))
            {
                var gen = Volatile.Read(ref _sharedFolderCoverGeneration);
                QueueFolderCoverFetch(coverSvc, item.FullPath, coverPx, style, key, gen);
            }
        }
        return GetCachedTypeIcon("folder", string.Empty, true, size, style);
    }

    private void QueueFolderCoverFetch(
        FolderPhotoCoverService coverSvc,
        string path,
        int size,
        FolderPhotoCoverStyle style,
        string key,
        int gen)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                var bmp = await coverSvc.CreateBitmapAsync(path, size, CancellationToken.None, style).ConfigureAwait(false);
                if (gen != Volatile.Read(ref _sharedFolderCoverGeneration))
                {
                    bmp?.Dispose();
                    return;
                }
                SharedFolderCoverCache.Set(key, bmp);
                if (bmp != null)
                    PostRepaintAllIfMounted();
            }
            catch
            {
                if (gen == Volatile.Read(ref _sharedFolderCoverGeneration))
                    SharedFolderCoverCache.Set(key, null);
            }
            finally { SharedFolderCoverInflight.TryRemove(key, out _); }
        });
        GC.KeepAlive(task);
    }

    private void DrawText(
        TextEngine engine,
        DrawingContext dc,
        string text,
        float fontSize,
        global::AwAUI.Color color,
        float x,
        float y,
        float maxWidth,
        bool middleMode)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (!ReferenceEquals(_textLayoutCacheEngine, engine))
        {
            _textLayoutCache.Clear();
            _textLayoutCacheEngine = engine;
        }
        var fontHalf = (int)MathF.Round(fontSize * 2f);
        var widthPx = (int)MathF.Round(Math.Max(10f, maxWidth));
        var key = new TextCacheKey(text, fontHalf, widthPx, middleMode);
        if (!_textLayoutCache.TryGetValue(key, out var cached))
        {
            var actualFont = fontHalf * 0.5f;
            var measureStyle = new ParagraphStyle
            {
                TextAlign = TextAlign.Left,
                MaxLines = 1,
                Ellipsis = null,
                TextStyle = new TextStyle
                {
                    FontSize = actualFont,
                    Color = global::AwAUI.Color.FromRgb(0, 0, 0)
                }
            };
            var fitted = FormatEntryName(
                text,
                widthPx,
                candidate => engine.CreateLayout(candidate, measureStyle, 100000f).Width,
                middleMode);
            var drawStyle = new ParagraphStyle
            {
                TextAlign = TextAlign.Left,
                MaxLines = 1,
                Ellipsis = middleMode ? null : "…",
                TextStyle = new TextStyle
                {
                    FontSize = actualFont,
                    Color = global::AwAUI.Color.FromRgb(0, 0, 0)
                }
            };
            var layout = engine.CreateLayout(fitted, drawStyle, middleMode ? widthPx + 4f : widthPx);
            cached = new CachedTextLayout(fitted, layout);
            _textLayoutCache.Set(key, cached);
        }
        _lastPaintedFittedText = cached.FittedText;
        cached.Layout.Paint(dc, new global::AwAUI.Point(x, y), color);
    }

    private float ComputeAutoFitWidth(ColumnData colData)
    {
        var items = colData.Items;
        if (items.Count == 0) return MinAutoFitWidth;

        var scrollY = GetScrollY(colData.DirectoryPath);
        var viewH = GetViewportHeight(colData.DirectoryPath);
        var first = Math.Clamp((int)Math.Floor((scrollY - TopPadding) / RowHeight), 0, items.Count);
        var end = Math.Clamp((int)Math.Ceiling((scrollY + viewH - TopPadding) / RowHeight) + 1, first, items.Count);
        var start = Math.Max(0, first - 10);
        var stop = Math.Min(items.Count, Math.Max(end + 10, start + 120));

        var maxTextW = 0f;
        for (var i = start; i < stop; i++)
        {
            var label = string.IsNullOrEmpty(items[i].DisplayName) ? items[i].Name : items[i].DisplayName;
            var w = EstimateTextWidth(label);
            if (w > maxTextW) maxTextW = w;
        }
        var chrome = OuterInsetX * 2f + InnerInsetX * 2f + IconSize + 6f + ChevronSlotWidth + 14f;
        return Math.Clamp(MathF.Ceiling(maxTextW + chrome), MinAutoFitWidth, MaxAutoFitWidth);
    }

    private static float EstimateTextWidth(string text)
    {
        var total = 0f;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch >= 0x2E80) total += 13.0f;
            else if (char.IsUpper(ch) || ch == 'm' || ch == 'w') total += 8.2f;
            else if (ch == 'i' || ch == 'l' || ch == 't' || ch == 'f' || ch == '.' || ch == ' ') total += 4.2f;
            else total += 6.9f;
        }
        return total;
    }

    private float GetScrollY(string colPath)
        => _columnScrollY.TryGetValue(colPath, out var y) ? y : 0f;

    private float GetViewportHeight(string colPath)
        => _columnViewportHeights.TryGetValue(colPath, out var h) && h > 0f ? h : 500f;

    private static float GetMaxScroll(int count, float viewportHeight)
        => Math.Max(0f, count * RowHeight + TopPadding * 2f - viewportHeight);

    private void EnsureRowVisible(string colPath, int rowIndex, int itemCount)
    {
        var viewH = GetViewportHeight(colPath);
        var maxScroll = GetMaxScroll(itemCount, viewH);
        var cur = Math.Clamp(GetScrollY(colPath), 0f, maxScroll);
        var top = TopPadding + rowIndex * RowHeight;
        var bottom = top + RowHeight;
        var next = cur;
        if (top < cur) next = Math.Max(0f, top - TopPadding);
        else if (bottom > cur + viewH) next = Math.Min(maxScroll, bottom - viewH + TopPadding);
        _columnScrollY[colPath] = next;
    }

    private int HitTestRowIndex(ColumnData colData, global::AwAUI.Point local, float trailingOverlap)
    {
        if (colData.IsLoading || colData.HasError || colData.Items.Count == 0 || local.Y < 0f || local.X < 0f)
            return -1;
        if (trailingOverlap > 0f && _columnRefs.TryGetValue(colData.Index, out var r) && r.Current is { } el)
        {
            var w = el.GetBoundingClientRect().Width;
            if (w > 0f && local.X > w - trailingOverlap)
                return -1;
        }
        var scrollY = GetScrollY(colData.DirectoryPath);
        var idx = (int)Math.Floor((local.Y + scrollY - TopPadding) / RowHeight);
        return idx >= 0 && idx < colData.Items.Count ? idx : -1;
    }

    private static global::AwAUI.Point ToLocal(PointerEvent e)
        => ToLocal(e.CurrentTarget, e.Position);

    private static global::AwAUI.Point ToLocal(Element? target, global::AwAUI.Point windowPos)
    {
        if (target != null)
        {
            var r = target.GetBoundingClientRect();
            if (r.Width > 0 || r.Height > 0 || r.X != 0 || r.Y != 0)
                return new global::AwAUI.Point(windowPos.X - r.X, windowPos.Y - r.Y);
        }
        return windowPos;
    }

    private void PruneColumnMaps(List<ColumnData> columns)
    {
        if (_columnScrollY.Count <= 64 && _columnViewportHeights.Count <= 64 && _columnRefs.Count <= 16)
            return;
        var activePaths = new HashSet<string>(columns.Select(c => c.DirectoryPath), StringComparer.Ordinal);
        foreach (var k in _columnScrollY.Keys.Where(k => !activePaths.Contains(k)).ToList())
            _columnScrollY.Remove(k);
        foreach (var k in _columnViewportHeights.Keys.Where(k => !activePaths.Contains(k)).ToList())
            _columnViewportHeights.Remove(k);
        foreach (var idx in _columnRefs.Keys.Where(idx => idx >= columns.Count).ToList())
            _columnRefs.Remove(idx);
    }

    private static int FindIndex(IReadOnlyList<FileSystemEntry> items, string? path)
    {
        if (string.IsNullOrEmpty(path)) return -1;
        var norm = NormalizePath(path);
        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(NormalizePath(items[i].FullPath), norm, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    internal float GetWidthForColumnForTest(string directoryPath)
        => GetWidthForColumn(directoryPath);

    private float GetWidthForColumn(string directoryPath)
    {
        if (!string.IsNullOrEmpty(directoryPath) && _customColumnWidths.TryGetValue(directoryPath, out var w))
            return Math.Clamp(w, MinColumnWidth, MaxColumnWidth);
        return Math.Clamp(_defaultColumnWidth, MinColumnWidth, MaxColumnWidth);
    }

    // Match FileListViewModel.GetColumnThumbnailAsync even if another view cached
    // a text preview for this path. At 18 DIP those previews look like blank pages.
    internal bool CanUseColumnThumbnail(FileSystemEntry entry)
        => !entry.IsDirectory && !entry.IsVirtual && !entry.IsCloudOnly && !entry.IsCloudDownloading
            && Path.IsPathRooted(entry.FullPath) && ThumbnailService?.IsImageFile(entry.Extension) == true;

    private static bool PathsEqual(string? a, string? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        return string.Equals(NormalizePath(a), NormalizePath(b), StringComparison.Ordinal);
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        var trimmed = path.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    /// <summary>
    /// Hit-tests an entry at a window-space coordinate for continuous right-click reopening.
    /// Searches columns right-to-left so overlapping stacked panes take priority.
    /// Returns false when the point lies outside all real columns, inside the inline detail pane,
    /// or inside a column scrollbar track.
    /// </summary>
    public bool HitTestEntryAtWindowPoint(global::AwAUI.Point windowPos, out int columnIndex, out FileSystemEntry? entry)
    {
        columnIndex = -1;
        entry = null;
        var rootEl = _viewportRef.Current;
        var rootRect = rootEl?.GetBoundingClientRect() ?? default;
        if (rootEl == null || rootRect.Width <= 0f || rootRect.Height <= 0f)
        {
            rootEl = null;
            foreach (var el in GetRootElements())
            {
                var r = el.GetBoundingClientRect();
                if (r.Width > 0f && r.Height > 0f)
                {
                    rootEl = el;
                    rootRect = r;
                    break;
                }
            }
        }
        if (rootEl == null || !rootRect.Contains(windowPos))
            return false;

        if (IsInlineDetailShowing && _detailHostRef.Current is { } detailEl)
        {
            var detailRect = detailEl.GetBoundingClientRect();
            if (detailRect.Width > 0f && detailRect.Height > 0f && detailRect.Contains(windowPos))
                return false;
        }

        var colCount = _lastColumns.Count;
        var detailVisible = IsInlineDetailShowing;
        for (var c = colCount - 1; c >= 0; c--)
        {
            if (!_columnRefs.TryGetValue(c, out var colRef) || colRef.Current is not { } surfaceEl)
                continue;
            var surfaceRect = surfaceEl.GetBoundingClientRect();
            if (surfaceRect.Width <= 0f || surfaceRect.Height <= 0f || !surfaceRect.Contains(windowPos))
                continue;
            var local = new global::AwAUI.Point(windowPos.X - surfaceRect.X, windowPos.Y - surfaceRect.Y);
            var colData = _lastColumns[c];
            var trailingOverlap = c < colCount - 1 || detailVisible ? StackOverlap : 0f;
            var contentH = colData.Items.Count * RowHeight + TopPadding * 2f;
            var scrollY = Math.Clamp(GetScrollY(colData.DirectoryPath), 0f, GetMaxScroll(colData.Items.Count, surfaceRect.Height));
            if (GetColumnScrollBar(c).IsPointInTrack(local, surfaceRect.Width, surfaceRect.Height, 0f, trailingOverlap, scrollY, contentH))
                return false;
            var rowIdx = HitTestRowIndex(colData, local, trailingOverlap);
            columnIndex = c;
            if (rowIdx >= 0 && rowIdx < colData.Items.Count)
                entry = colData.Items[rowIdx];
            return true;
        }
        return false;
    }

    public bool HitTestEntryAtWindowPoint(global::AwAUI.Point windowPos, out FileSystemEntry? entry)
        => HitTestEntryAtWindowPoint(windowPos, out _, out entry);

    public bool CanBeginBackgroundDragAtWindowPoint(global::AwAUI.Point windowPos)
    {
        if (!HitTestEntryAtWindowPoint(windowPos, out _, out var entry) || entry == null)
            return false;
        return !string.IsNullOrEmpty(entry.FullPath)
            && entry.FullPath.StartsWith('/')
            && !entry.FullPath.StartsWith("__", StringComparison.Ordinal);
    }
}
