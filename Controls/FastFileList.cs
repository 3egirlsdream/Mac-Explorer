using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Text;
using AwAUI.UI;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using AwBlendMode = global::AwAUI.Graphics.BlendMode;
using AwDragDropEffects = global::AwAUI.Platform.DragDropEffects;
using AwFontWeight = global::AwAUI.Graphics.Text.FontWeight;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;
using AwLayerOptions = global::AwAUI.Graphics.LayerOptions;
using AwPointerButtons = global::AwAUI.Platform.PointerButtons;
using AwRole = global::AwAUI.UI.Role;

namespace MacExplorer.AwAUI.Controls;

public enum GridLayoutMode
{
    Standard,
    CompactCard,
    Waterfall
}

public enum GridDensity
{
    UltraCompact,
    Compact,
    Comfortable
}

public readonly record struct FastFileListGroup(string Name, int Count, int? DisplayCount = null);

/// <summary>
/// High-performance self-drawn file surface backed by a single AwAUI DrawingSurface + DrawingContext.
/// Provides 1:1 parity with Avalonia FastFileList across List, Tree, Standard Grid, CompactCard,
/// and equal-height justified Waterfall layouts, including full interaction states, drag-and-drop,
/// double-click deduplication, Space preview, inline rename, marquee selection, type-ahead jump,
/// async image header aspect-ratio probing, PortfolioHoverMotion folder fan-out, group animations,
/// Slot Morph transitions, and directory enter transitions.
/// </summary>
public sealed class FastFileListView : global::AwAUI.UI.Component
{
    public const float RowHeight = 30f;
    private const float GroupMinHeight = 28f;
    private const float GroupHeaderHeight = GroupMinHeight + 6f; // 34px (1:1 FastFileListLayout.HeaderHeight)
    private const float Inset = FileListHeaderView.OuterInset; // 13px
    private const float TreeIndentStep = 16f;
    private const float TreeDisclosureSlotWidth = 16f;
    private const float ListIconSize = 18f;
    private const float ListIconOffsetX = 15f; // 13 + 2
    private const float ListNameOffsetX = FileListHeaderView.OuterInset + FileListHeaderView.NameTextInset + 2f; // 43px (13 + 22 + 8)
    private const float IconOffsetFromNameX = ListIconOffsetX - Inset; // 2px relative to Name column X
    private const float NameTextOffsetFromNameX = ListNameOffsetX - Inset; // 30px relative to Name column X
    private const float ListNameFontSize = 13f;
    private const float ListDetailFontSize = 12f;
    private const float HeaderLabelFontSize = 12f;
    private const double NameAutoFitPadding = NameTextOffsetFromNameX + FileListHeaderView.CellPadX + 8d; // 44px (30 icon/gap + 6 right pad + 8 buffer)
    private const double SizeAutoFitPadding = 20d;   // 12 right pad + 8 buffer (1:1 Controls/FastFileList.cs)
    private const double DetailAutoFitPadding = 16d; // 8 right pad + 8 buffer (1:1 Controls/FastFileList.cs)
    private const double HeaderFilterChromeWidth = 58d;
    private const double HeaderPlainChromeWidth = 34d;
    private const int AutoFitVisibleOverscan = 32;
    private const int SlowRenameCooldownMs = 700;
    private const float InlineEditorBaseHeight = 22f;
    // Exact 1:1 legacy Standard Grid geometry (Controls/FastFileList.cs & FastFileListLayout.cs)
    private const float StandardGridIconTop = 22f;
    private const float StandardGridNameOffset = 35f; // Icon bottom (22+IconSize) -> Name top (35+IconSize) = 13px gap
    private const float StandardGridCellExtraWidth = 64f;
    private const float StandardGridCellExtraHeight = 50f;
    private const float StandardGridNameExtraWidth = 36f;
    private const float StandardGridFontSize = 12f;
    private const float StandardGridTwoLineNameHeight = 29f;
    private const float StandardGridVirtualCountExtraHeight = 16f;
    private const float StandardGridVirtualCountTopGap = 6f;
    private const float RowCornerRadius = 8f; // InteractionCornerRadius
    private const float ListHighlightInset = 0.5f;
    private const float ListRowCornerRadius = 7.5f; // Max(0, RowCornerRadius - 0.5)
    internal const float ThumbnailCornerRadius = 0f;
    private const int TypeAheadResetMs = 800;
    private const float MarqueeThresholdPx = 4f;
    private const float CardSidePadding = 8f;
    private const float CardTopPadding = 4f;
    private const float DefaultPhotoRatio = 1.35f;
    private const float MinAspectRatio = 0.6f;
    private const float MaxAspectRatio = 2.4f;
    private const int WaterfallRatioBatchSize = 64;
    private const int WaterfallRatioCacheLimit = 4096;
    private const float RatioChangeEpsilon = 0.015f;
    private const int WaterfallReflowDebounceMs = 50;
    private const int MaxMorphSnapshotItems = 120;
    private const int AnimationFrameIntervalMs = 16;

    // Static gradient stops & card shadows matching FastFileList.CardGrid.cs
    private static readonly GradientStop[] CardNameGradientStops =
    [
        new(0f, Color.FromRgba(0, 0, 0, 0)),
        new(0.45f, Color.FromRgba(0, 0, 0, 115)),
        new(1f, Color.FromRgba(0, 0, 0, 196))
    ];
    private static readonly Paint CardNameGradientPaint26 = new(new LinearGradientBrush(
        new Point(0f, 0f), new Point(0f, 26f), (ReadOnlySpan<GradientStop>)CardNameGradientStops));
    private static readonly Paint CardNameGradientPaint34 = new(new LinearGradientBrush(
        new Point(0f, 0f), new Point(0f, 34f), (ReadOnlySpan<GradientStop>)CardNameGradientStops));
    private static readonly BoxShadow CardHoverShadowPrimary = new(0f, 3f, 10f, -2f, Color.FromRgba(15, 23, 42, 0x1F), false);
    private static readonly BoxShadow CardHoverShadowAmbient = new(0f, 1f, 3f, 0f, Color.FromRgba(15, 23, 42, 0x14), false);
    private static readonly BoxShadow CardSelectedShadowPrimary = new(0f, 3f, 12f, -2f, Color.FromRgba(36, 99, 212, 0x36), false);
    private static readonly BoxShadow CardSelectedShadowAmbient = new(0f, 1f, 4f, 0f, Color.FromRgba(36, 99, 212, 0x1E), false);
    private static readonly Color CardLightMatte = Color.FromRgb(242, 243, 246); // #F2F3F6
    private static readonly Color CardDarkMatte = Color.FromRgb(35, 37, 42);    // #23252A
    private static readonly Color CardTypeBadgeFill = Color.FromRgba(15, 18, 24, 164);
    private static readonly Color CardSelectedTint = Color.FromRgba(36, 99, 212, 24);
    private static readonly Color CardLightHairline = Color.FromRgba(15, 23, 42, 22);
    private static readonly Color CardDarkHairline = Color.FromRgba(255, 255, 255, 36);
    private static readonly Color CardHoverBorder = Color.FromRgba(36, 99, 212, 120);
    private static readonly Color CardSelectedOuterBorder = Color.FromRgb(36, 99, 212); // #2463D4
    private static readonly Color CardSelectedInnerBorder = Color.FromRgba(255, 255, 255, 148);
    private static readonly Color MarqueeFillColor = Color.FromRgba(59, 130, 246, 38); // #263B82F6

    private static int _nextSurfaceInstanceId;

    public IReadOnlyList<FileSystemEntry> Entries { get; set; } = [];
    public int EntriesVersion { get; set; }
    public ViewMode Mode { get; set; } = ViewMode.List;
    public GridLayoutMode GridLayout { get; set; } = GridLayoutMode.Standard;
    public global::MacExplorer.AwAUI.Controls.GridDensity Density { get; set; } = global::MacExplorer.AwAUI.Controls.GridDensity.Comfortable;

    /// <summary>Model enum bridge for <see cref="MacExplorer.Models.GridLayoutStyle"/>.</summary>
    public GridLayoutStyle GridLayoutStyle
    {
        get => GridLayout switch
        {
            GridLayoutMode.CompactCard => GridLayoutStyle.CompactGrid,
            GridLayoutMode.Waterfall => GridLayoutStyle.Waterfall,
            _ => GridLayoutStyle.Standard
        };
        set => GridLayout = value switch
        {
            GridLayoutStyle.CompactGrid => GridLayoutMode.CompactCard,
            GridLayoutStyle.Waterfall => GridLayoutMode.Waterfall,
            _ => GridLayoutMode.Standard
        };
    }

    /// <summary>Model enum bridge for <see cref="MacExplorer.Models.GridDensity"/>.</summary>
    public MacExplorer.Models.GridDensity GridDensity
    {
        get => Density switch
        {
            global::MacExplorer.AwAUI.Controls.GridDensity.UltraCompact => MacExplorer.Models.GridDensity.UltraCompact,
            global::MacExplorer.AwAUI.Controls.GridDensity.Compact => MacExplorer.Models.GridDensity.Compact,
            _ => MacExplorer.Models.GridDensity.Comfortable
        };
        set => Density = value switch
        {
            MacExplorer.Models.GridDensity.UltraCompact => global::MacExplorer.AwAUI.Controls.GridDensity.UltraCompact,
            MacExplorer.Models.GridDensity.Compact => global::MacExplorer.AwAUI.Controls.GridDensity.Compact,
            _ => global::MacExplorer.AwAUI.Controls.GridDensity.Comfortable
        };
    }

    private int _thumbnailZoomSize = 56;
    /// <summary>Grid thumbnail zoom size in logical pixels (default 56, clamped 32..280).</summary>
    public int ThumbnailZoomSize
    {
        get => _thumbnailZoomSize;
        set => _thumbnailZoomSize = Math.Clamp(value, 32, 280);
    }

    /// <summary>Shared column width map matching <see cref="FileListHeaderView.ColumnWidths"/>.</summary>
    public IReadOnlyDictionary<string, double>? ColumnWidths { get; set; }

    /// <summary>Shared column display order matching <see cref="FileListHeaderView.ColumnOrder"/>.</summary>
    public IReadOnlyList<string>? ColumnOrder { get; set; }

    /// <summary>Top inset reserved for overlaid frosted header (e.g. 38px when FileListHeaderView.FloatingOverlay = true).</summary>
    public float TopInset { get; set; }

    /// <summary>Built-in grouping field matching FileListViewModel.GroupField.</summary>
    public GroupField GroupField { get; set; } = GroupField.None;

    /// <summary>Sort priority matching SortFilterViewModel.SortPriority (affects folder group ordering).</summary>
    public SortPriority SortPriority { get; set; } = SortPriority.Files;

    /// <summary>Optional prebuilt groups matching Controls/FastFileListGroup (supports Tree DisplayCount).</summary>
    public IReadOnlyList<FastFileListGroup>? Groups { get; set; }

    public Func<FileSystemEntry, string>? GroupSelector { get; set; }
    public HashSet<string> HiddenColumns { get; set; } = new(FileListHeaderView.DefaultHiddenColumns, StringComparer.OrdinalIgnoreCase);
    public string? SelectedPath { get; set; }
    public HashSet<string> SelectedPaths { get; set; } = new(StringComparer.Ordinal);
    public string? SelectionAnchorPath
    {
        get => _selectionAnchorPath;
        set => _selectionAnchorPath = value;
    }
    public bool IsPaneFocused { get; set; } = true;
    public bool IsBrowseOnly { get; set; }
    public bool IsArchiveView { get; set; }
    public bool IsRenaming => _editingEntry != null;
    public HashSet<string> CutPaths { get; set; } = new(StringComparer.Ordinal);
    public string? KeyboardFocusPath { get; set; }
    public string? DragOverPath { get => _dragOverPath; set => _dragOverPath = value; }
    public string? CurrentDirectoryPath { get; set; }
    internal sealed record ScrollRestoreRequest(
        int Token,
        string? DirectoryPath,
        int EntriesVersion,
        bool RestoreSavedViewport,
        float? SavedScrollOffsetY,
        string? TargetEntryPath,
        string? TargetEntryName,
        float? PreferredViewportY);

    /// <summary>
    /// When true (e.g. during RestoreNavigation / PreservePosition / ScrollToSelected),
    /// directory entry changes preserve the current scroll offset so MainShellView's
    /// navigation restore loop owns the final scroll position instead of resetting to 0.
    /// </summary>
    public bool SuppressScrollResetOnDirChange { get; set; }
    internal ScrollRestoreRequest? PendingScrollRestore { get; set; }
    internal TabViewSnapshot? PendingTabSnapshot { get; set; }
    internal int TabSwitchToken { get; set; }
    internal Action<int>? OnTabSnapshotApplied { get; set; }
    private int _appliedTabSwitchToken = -1;
    public Action<IReadOnlyList<string>, string, bool>? OnDropFiles { get; set; }
    public bool ShowFocusRing { get; set; }

    /// <summary>Optional forced slot index rendered as hovered for deterministic smoke screenshots.</summary>
    public int? ForcedHoverIndex { get; set; }
    /// <summary>When true and a folder slot is hovered, renders it fully expanded (pose = 1.0) on the unclipped bleed surface.</summary>
    public bool ForceExpandHoveredFolder { get; set; }
    public IThumbnailService? ThumbnailService { get; set; }
    public ISettingsService? Settings { get; set; }
    public PortfolioHoverMotion? HoverMotion { get; set; }
    public Action<FileSystemEntry, bool>? OnSelect { get; set; }
    public Action<IReadOnlyList<FileSystemEntry>>? OnSelectionChanged { get; set; }
    internal Action<IReadOnlyList<FileSystemEntry>, string?>? OnSelectionChangedWithAnchor { get; set; }
    public Action<FileSystemEntry>? OnOpen { get; set; }
    public Action<FileSystemEntry?>? OnPreview { get; set; }
    public Action<FileSystemEntry?, Point>? OnContextMenu { get; set; }
    public Action<FileSystemEntry>? OnRename { get; set; }
    public Action<FileSystemEntry, string>? OnRenameCommitted { get; set; }
    public Action? OnRenameCancelled { get; set; }
    public string? PendingRenamePath { get; set; }
    public Func<string, Task<IReadOnlyList<FileSystemEntry>>>? OnLoadTreeChildren { get; set; }
    public bool HideDotFiles { get; set; } = true;
    public bool HideDotFolders { get; set; } = true;
    public bool HideSystemFiles { get; set; } = true;
    public Action<string, Exception>? OnAccessDenied { get; set; }
    public Action<FastFileListView?>? OnBind { get; set; }

    // Surface lifecycle & virtualization diagnostics
    public int BuildCount { get; private set; }
    public int MountCount { get; private set; }
    public int SurfaceInstanceId { get; private set; }

    // Morph public API
    public bool IsMorphActive => _morphStarts != null && _morphProgress < 1f;
    public float MorphProgress => _morphProgress;

    private readonly PortfolioHoverMotion _ownedMotion = new();
    private PortfolioHoverMotion Motion => HoverMotion ?? _ownedMotion;
    private readonly List<(FileSystemEntry Entry, Rect Dest, int IconPx, bool ForceExpanded)> _deferredLiveFolders = [];

    private readonly HashSet<string> _expandedTreePaths = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<FileSystemEntry>> _treeChildrenCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _treeHasChildrenCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _treeLoadingPaths = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _treeProbeQueue = new();
    private readonly ConcurrentDictionary<string, byte> _treeProbeInflight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _treeParentMap = new(StringComparer.Ordinal);
    private int _treeProbeWorkers;
    private int _treeProbeRepaintQueued;
    private int _treeCacheGeneration;
    private int _treeVersion;
    private int _layoutTreeVersion;

    private readonly List<LayoutSlot> _slots = [];
    private readonly FastFileListLayout _sectionLayout = new();
    private bool _useSectionLayout;
    private IReadOnlyList<FileSystemEntry> _sectionEntries = [];
    private FastFileListLayout.SectionSpec[]? _cachedSectionSpecs;

    private int SlotCount => _useSectionLayout ? _sectionLayout.TotalSlotCount : _slots.Count;

    private LayoutSlot GetSlot(int index)
    {
        if (!_useSectionLayout)
            return _slots[index];
        var si = _sectionLayout.SectionForSlot(index);
        var sec = _sectionLayout.GetSection(si);
        var hasHeader = sec.Name != null;
        if (hasHeader && index == sec.FirstSlotIndex)
        {
            return new LayoutSlot(
                _sectionLayout.HeaderBounds(si),
                true, sec.Name, sec.Name, sec.Count, false, -1, null, 0, false, 0, 0, sec.DisplayCount);
        }
        var local = index - sec.FirstSlotIndex - (hasHeader ? 1 : 0);
        var entryIdx = sec.First + local;
        var entry = _sectionEntries[entryIdx];
        return new LayoutSlot(
            _sectionLayout.ItemBounds(entryIdx),
            false, sec.Name, null, 0, false, entryIdx, entry, 0, false, local, sec.FirstGlobalRowIndex + local);
    }

    private IEnumerable<LayoutSlot> EnumerateEntrySlots()
    {
        var count = SlotCount;
        for (var i = 0; i < count; i++)
        {
            var slot = GetSlot(i);
            if (!slot.IsGroupHeader && slot.Entry != null)
                yield return slot;
        }
    }
    private float _maxSlotHeight = RowHeight;
    private float _contentHeight;
    private float _scrollY;
    private int _appliedScrollRestoreToken = -1;
    private float _lastWidth = 800f;
    private float _lastHeight = 500f;
    private int _hoveredSlotIndex = -1;
    private int _hoveredSubTarget;
    private string? _hoveredBadgeTooltip;
    private Point? _pointerLocal;
    private int _paintVersion;
    private Action<bool>? _themeChangedHandler;
    private readonly Ref<Element> _surfaceRef = new();
    private Element? _trackedSurfaceElement;
    private readonly Ref<Element> _renameInputRef = new();
    private string? _renameAutoFocusedPath;
    private bool _disposed;

    // Cached column layout to avoid recomputing column widths on every frame
    private FileListHeaderView.ColumnLayoutItem[]? _cachedColumns;
    private float _cachedColumnsWidth = -1f;
    private int _cachedColumnsVersion;
    private int _appliedColumnsVersion = -1;

    // Bounded TextLayout LRU cache keyed by quantized text metrics (color applied via override)
    private readonly record struct TextCacheKey(string Text, int FontSizeHalfPx, int WidthPx, TextAlign Align);
    private readonly BoundedLruDictionary<TextCacheKey, TextLayout> _textLayoutCache = new(1024);
    private TextEngine? _lastTextEngine;
    private TextEngine? _textLayoutCacheEngine;

    // Separate bounded cache for styled text (Medium / SemiBold / Bold badges & headers) so _textLayoutCache stays pure
    private readonly record struct StyledTextCacheKey(string Text, int FontSizeHalfPx, int WidthPx, TextAlign Align, AwFontWeight Weight, int MaxLines);
    private readonly BoundedLruDictionary<StyledTextCacheKey, TextLayout> _styledTextCache = new(512);
    private TextEngine? _styledTextCacheEngine;
    private TextEngine? _standardGridTwoLineEngine;
    private float _standardGridTwoLineH;

    // Dedicated bounded LRU cache for file name layouts (grapheme-safe middle/end truncation per file_name_truncation_mode)
    private readonly record struct FileNameCacheKey(
        string Text,
        int FontSizeHalfPx,
        int WidthPx,
        TextAlign Align,
        AwFontWeight Weight,
        int MaxLines,
        GalleryFileName.TruncationMode Mode);
    internal readonly record struct CachedFileNameLayout(string FittedText, TextLayout Layout);
    private readonly BoundedLruDictionary<FileNameCacheKey, CachedFileNameLayout> _fileNameLayoutCache = new(1024);
    private TextEngine? _fileNameLayoutCacheEngine;
    private ISettingsService? _subscribedSettings;
    private GalleryFileName.TruncationMode _appliedTruncationMode = GalleryFileName.TruncationMode.Middle;

    internal int FileNameCacheCountForTest => _fileNameLayoutCache.Count;
    internal int TextLayoutCacheCountForTest => _textLayoutCache.Count;
    internal int PaintVersionForTest => _paintVersion;
    internal GalleryFileName.TruncationMode AppliedTruncationModeForTest => _appliedTruncationMode;

    // Optional env-gated paint frame profiler (zero overhead when unset)
    private static readonly string? PaintTracePath = Environment.GetEnvironmentVariable("MACEXPLORER_PAINT_TRACE_FILE");
    private StringBuilder? _paintTraceBuffer;
    private int _paintTraceCount;

    // Inline rename overlay state
    private FileSystemEntry? _editingEntry;
    private string _editingDraft = string.Empty;
    private string? _lastPendingRenamePath;
    private string? _renameSelectionAppliedPath;
    private bool _finishingRename;
    private bool _suppressNextEnter;
    private bool _suppressBlurCommit;
    private CancellationTokenSource? _slowRenameCts;
    private string? _suppressSlowRenamePath;
    private long _suppressSlowRenameUntilMs;

    // Multi-selection anchor
    private string? _selectionAnchorPath;

    // Layout cache invalidation fingerprint
    private int _entriesDataVersion;
    private IReadOnlyList<FileSystemEntry>? _layoutEntries;
    private FileSystemEntry? _layoutFirstEntry;
    private FileSystemEntry? _layoutLastEntry;
    private int _layoutEntriesDataVersion = -1;
    private int _layoutCount = -1;
    private string? _layoutFirstPath;
    private string? _layoutLastPath;
    private ViewMode _layoutMode;
    private GridLayoutMode _layoutGridMode;
    private GridDensity _layoutDensity;
    private int _layoutZoomSize;
    private float _layoutTopInset;
    private float _layoutWidth = -1f;
    private bool _layoutHasGroups;
    private bool _layoutHasVirtualRows;
    private GroupField _layoutGroupField;
    private SortPriority _layoutSortPriority;
    private IReadOnlyList<FastFileListGroup>? _layoutGroups;
    private DateTime _layoutFilterDate;
    private Func<FileSystemEntry, string>? _layoutGroupSelector;
    private int _thumbAspectVersion;
    private int _layoutAspectVersion;
    private int _layoutColumnsVersion = -1;
    private float _layoutStandardTwoLineH;

    // Double-click tracker & open deduplication
    private readonly FileDragService.DoubleClickTracker _doubleClickTracker = new();

    // Drag-and-drop interaction state
    private bool _dragPending;
    private Point _dragStartLocal;
    private FileSystemEntry? _dragStartEntry;
    private long _dragPointerId;
    private bool _deferredDeselectOnPointerUp;
    private string? _dragOverPath;

    // Marquee rubber-band selection state (in content coordinates)
    private bool _isMarquee;
    private bool _marqueeActive;
    private bool _marqueeAdditive;
    private long _marqueePointerId;
    private Point _marqueeStart;
    private Point _marqueeCurrent;
    private HashSet<string> _marqueeBaseSelection = new(StringComparer.Ordinal);

    // Type-ahead jump state
    private string _typeAheadBuffer = string.Empty;
    private long _lastTypeAheadMs;

    // Zoom live-sizing guard (suppresses morph & shadows during slider drag)
    private bool _isSizing;

    // Waterfall aspect-ratio cache & async image header probe
    private readonly record struct AspectRatioKey(string Path, DateTime Modified, long Size);
    private readonly Dictionary<AspectRatioKey, float> _aspectRatios = [];
    private readonly Queue<AspectRatioKey> _aspectRatioOrder = new();
    private readonly HashSet<AspectRatioKey> _aspectRatioMisses = [];
    private CancellationTokenSource? _waterfallRatioRead;
    private Timer? _waterfallReflowTimer;
    private bool _waterfallReflowPending;
    private float[] _waterfallRatioPrefix = [];

    // Slot Morph animation state (1:1 ViewMotion.cs)
    private readonly record struct MorphStart(
        Rect Icon,
        Rect Name,
        Rect Row,
        Rect IconHighlight,
        Rect NameHighlight,
        float NameWidth,
        float NameHeight,
        bool FromGrid,
        bool FromCardGrid);

    private readonly record struct MorphDrawItem(
        int Index,
        FileSystemEntry Entry,
        Rect Row,
        Rect Icon,
        Rect IconHighlight,
        Rect NameHighlight,
        Point NamePos,
        float NameWidth,
        Rect StartNameRect,
        bool IsSelected,
        bool IsHovered,
        bool IsCut,
        bool IsDropTarget,
        bool HasFocusRing,
        bool DrawDisclosure,
        int TreeDepth,
        bool IsTreeExpanded,
        int GlobalRowIndex);

    private Dictionary<string, MorphStart>? _morphStarts;
    private bool _morphFromGrid;
    private bool _morphFromCardGrid;
    private float _morphProgress = 1f;
    private long _morphStartTimestamp;
    private readonly List<MorphDrawItem> _morphItems = new(64);
    private readonly List<(int Index, FileSystemEntry Entry, Rect Row, Rect Icon)> _morphAppearItems = new(64);
    private readonly List<int> _morphAppearCardIndices = new(32);

    // Unified smooth animated scrollbar (4px faint idle -> 8px hover -> 9px pressed, zero click-through)
    private AppScrollBarController? _vScrollBar;
    private AppScrollBarController VerticalScrollBar => _vScrollBar ??= new AppScrollBarController(RequestFastRepaint, horizontal: false);

    // Lightweight 160ms directory enter transition
    private bool _dirTransitionActive;
    private float _dirTransitionProgress = 1f;
    private long _dirTransitionStartTimestamp;

    // Shared 16ms animation timer pump (marshals to UIThread, stopped cleanly when settled / unmounted)
    private Timer? _animTimer;
    private readonly object _animTimerLock = new();

    // iCloud Drive water-wave animation & viewport-only entry observation (1:1 legacy Controls/FastFileList.cs)
    private readonly HashSet<FileSystemEntry> _observed = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<FileSystemEntry> _nextObserved = new(ReferenceEqualityComparer.Instance);
    private readonly List<FileSystemEntry> _staleObserved = [];
    private Timer? _cloudWaveTimer;
    private readonly object _cloudWaveTimerLock = new();
    private float _cloudWavePhase;
    private bool _hasCloudDownloadingRows;

    internal float CloudWavePhaseForTest => _cloudWavePhase;
    internal bool HasCloudDownloadingRowsForTest => _hasCloudDownloadingRows;
    internal int ObservedRowCountForTest => _observed.Count;
    internal bool IsDirectoryTransitionActiveForTest => _dirTransitionActive;
    internal bool IsSectionLayoutActiveForTest => _useSectionLayout;
    internal int RawSlotsCountForTest => _slots.Count;
    internal bool IsCloudWaveTimerActiveForTest
    {
        get { lock (_cloudWaveTimerLock) return _cloudWaveTimer != null; }
    }

    // Zero-GC viewport image manager, RowText LRU & scroll state machine
    private const int MaxRowTextEntries = 1024;
    private const int ScrollSettleDelayMs = 120;
    private const int ScrollVisibleThrottleMs = 100;

    private sealed class RowText
    {
        public required FileSystemEntry Entry;
        public required TextLayout Name;
        public required string NameText;
        public TextLayout? Modified;
        public TextLayout? Size;
        public TextLayout? Kind;
        public TextLayout? Created;
        public TextLayout? Extension;
        public TextLayout? CardBadge;
        public float CardBadgeW;
        public float CardBadgeH;
        public float NameWidth;
        public float NameFontSize;
        public float NameCeilW;
        public float NameCeilH;
        public bool IsGrid;
        public bool IsCardGrid;
        public int ColumnsVersion;
        public GalleryFileName.TruncationMode TruncationMode;
        public long? FolderSizeBytes;
        public FolderSizeState FolderSizeState;
        public DateTime LastModified;
        public long FileSize;
        public string? IconUrl;
        public string? ThumbnailUrl;
        public bool IsCloudOnly;
        public long LastTouchTick;

        public bool Matches(
            FileSystemEntry entry,
            string displayName,
            float nameWidth,
            float nameFontSize,
            bool isGrid,
            bool isCardGrid,
            int columnsVersion,
            GalleryFileName.TruncationMode mode)
            => ReferenceEquals(Entry, entry)
               && IsGrid == isGrid
               && IsCardGrid == isCardGrid
               && ColumnsVersion == columnsVersion
               && TruncationMode == mode
               && MathF.Abs(NameWidth - nameWidth) < 0.5f
               && MathF.Abs(NameFontSize - nameFontSize) < 0.05f
               && string.Equals(NameText, displayName, StringComparison.Ordinal)
               && LastModified == entry.LastModified
               && FileSize == entry.Size
               && FolderSizeBytes == entry.CachedFolderSizeBytes
               && FolderSizeState == entry.CachedFolderSizeState
               && string.Equals(IconUrl, entry.IconUrl, StringComparison.Ordinal)
               && string.Equals(ThumbnailUrl, entry.ThumbnailUrl, StringComparison.Ordinal)
               && IsCloudOnly == entry.IsCloudOnly;
    }

    private readonly Dictionary<string, LinkedListNode<RowText>> _rowTexts = new(StringComparer.Ordinal);
    private readonly LinkedList<RowText> _rowTextLru = new();
    private TextEngine? _rowTextEngine;
    private bool _inPaintCore;

    private FastFileListImages? _images;
    private readonly List<FileSystemEntry> _visibleRowsBuffer = new(128);
    private bool _isScrolling;
    private bool _visibleUpdateQueued;
    private bool _visibleUpdateDeferredByScroll;
    private long _lastScrollVisibleUpdateTimestamp;
    private Timer? _scrollSettleTimer;
    private readonly object _scrollTimerLock = new();
    private int _imageRepaintQueued;
    private bool _pendingTooltipSync;
    private long _currentFrameTick;

    private static readonly BoundedBitmapLruCache ThumbCache = BoundedBitmapLruCache.SharedThumbnails;
    private static readonly ConcurrentDictionary<string, byte> ThumbInflight = new(StringComparer.Ordinal);
    private const int MaxFailedProvidedThumbnails = 256;
    private static readonly int[] ProvidedThumbnailBuckets = [256, 128, 48, 36];
    private static readonly object ProvidedThumbGate = new();
    private static readonly Dictionary<string, LinkedListNode<string>> ProvidedThumbFailedMap = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> ProvidedThumbFailedLru = new();
    private static readonly Dictionary<string, List<Action>> ProvidedThumbInflight = new(StringComparer.Ordinal);

    private FolderPhotoCoverService? _ownedPhotoCoverService;
    private IThumbnailService? _ownedPhotoCoverThumbService;
    private readonly BoundedLruDictionary<string, Avalonia.Media.Imaging.Bitmap?> _folderCoverCache = new(512, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _folderCoverInflight = new(StringComparer.Ordinal);
    private int _folderCoverGeneration;

    private readonly record struct LayoutSlot(
        Rect Bounds,
        bool IsGroupHeader,
        string? GroupKey,
        string? GroupTitle,
        int GroupCount,
        bool IsCollapsed,
        int EntryIndex,
        FileSystemEntry? Entry,
        int TreeDepth = 0,
        bool IsTreeExpanded = false,
        int RowInGroup = 0,
        int GlobalRowIndex = 0,
        int GroupDisplayCount = -1);

    public bool IsTreeExpanded(string path)
        => !string.IsNullOrEmpty(path)
           && _expandedTreePaths.Contains(path)
           && !(_treeChildrenCache.TryGetValue(path, out var cached) && cached.Count == 0);

    internal bool CanDisplayTreeDisclosure(FileSystemEntry entry)
        => Mode == ViewMode.Tree && CanExpandTreeEntry(entry);

    internal static bool IsExpandableTreeCandidate(FileSystemEntry entry)
        => entry.IsFolder
           && !entry.IsSymbolicLink
           && !entry.IsVirtual
           && entry.IconKey != "app-bundle"
           && !string.IsNullOrEmpty(entry.FullPath)
           && Path.IsPathRooted(entry.FullPath);

    private bool CanExpandTreeEntry(FileSystemEntry entry)
    {
        if (!IsExpandableTreeCandidate(entry)) return false;
        if (_treeChildrenCache.TryGetValue(entry.FullPath, out var cachedChildren))
            return cachedChildren.Count > 0;
        if (_treeHasChildrenCache.TryGetValue(entry.FullPath, out var hasChildren))
            return hasChildren;
        if (OnLoadTreeChildren != null)
            return true;
        if (ShouldProbeTreeFolder(entry.FullPath))
        {
            QueueTreeHasChildrenProbe(entry.FullPath);
            return false;
        }
        return true;
    }

    private static bool ShouldProbeTreeFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return false;
        if (folderPath.StartsWith("/Volumes/", StringComparison.Ordinal)) return false;
        return Directory.Exists(folderPath);
    }

    private void QueueTreeHasChildrenProbe(string path)
    {
        if (!_treeProbeInflight.TryAdd(path, 1)) return;
        _treeProbeQueue.Enqueue(path);

        while (true)
        {
            var running = Volatile.Read(ref _treeProbeWorkers);
            if (running >= 2) return;
            if (Interlocked.CompareExchange(ref _treeProbeWorkers, running + 1, running) == running)
                break;
        }

        var generation = Volatile.Read(ref _treeCacheGeneration);
        var hideDotFiles = HideDotFiles;
        var hideDotFolders = HideDotFolders;
        var hideSystemFiles = HideSystemFiles;
        var task = Task.Run(() => DrainTreeProbeQueue(generation, hideDotFiles, hideDotFolders, hideSystemFiles));
        GC.KeepAlive(task);
    }

    private void DrainTreeProbeQueue(int generation, bool hideDotFiles, bool hideDotFolders, bool hideSystemFiles)
    {
        var anyChanged = false;
        try
        {
            while (_treeProbeQueue.TryDequeue(out var path))
            {
                if (generation != Volatile.Read(ref _treeCacheGeneration) || _disposed)
                    return;
                try
                {
                    if (_treeChildrenCache.TryGetValue(path, out var loaded))
                    {
                        _treeHasChildrenCache[path] = loaded.Count > 0;
                    }
                    else
                    {
                        var hasAny = HasAnyVisibleChild(path, hideDotFiles, hideDotFolders, hideSystemFiles);
                        if (generation == Volatile.Read(ref _treeCacheGeneration))
                        {
                            _treeHasChildrenCache[path] = hasAny;
                            if (hasAny) anyChanged = true;
                        }
                    }
                }
                finally
                {
                    _treeProbeInflight.TryRemove(path, out _);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _treeProbeWorkers);
            if (anyChanged && generation == Volatile.Read(ref _treeCacheGeneration) && !_disposed)
                ScheduleTreeProbeRepaint();
            if (!_treeProbeQueue.IsEmpty && generation == Volatile.Read(ref _treeCacheGeneration) && !_disposed)
            {
                var running = Volatile.Read(ref _treeProbeWorkers);
                if (running < 2 && Interlocked.CompareExchange(ref _treeProbeWorkers, running + 1, running) == running)
                {
                    var next = Task.Run(() => DrainTreeProbeQueue(generation, HideDotFiles, HideDotFolders, HideSystemFiles));
                    GC.KeepAlive(next);
                }
            }
        }
    }

    private void ScheduleTreeProbeRepaint()
    {
        if (Interlocked.CompareExchange(ref _treeProbeRepaintQueued, 1, 0) != 0)
            return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _treeProbeRepaintQueued, 0);
            if (_disposed) return;
            _treeVersion++;
            if (IsMounted) RequestFastRepaint();
        });
    }

    public void InvalidateTreeCache(string? directoryPath = null)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            Interlocked.Increment(ref _treeCacheGeneration);
            _treeHasChildrenCache.Clear();
            _treeChildrenCache.Clear();
            _treeProbeInflight.Clear();
            while (_treeProbeQueue.TryDequeue(out _)) { }
            if (Mode == ViewMode.Tree)
            {
                foreach (var expanded in _expandedTreePaths.ToArray())
                    LoadTreeChildrenAsync(expanded);
            }
        }
        else
        {
            var normalized = directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parent = Path.GetDirectoryName(normalized);
            InvalidateTreePathKey(normalized);
            if (!string.IsNullOrEmpty(parent))
                InvalidateTreePathKey(parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            var prefix = normalized + Path.DirectorySeparatorChar;
            foreach (var key in _treeHasChildrenCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                _treeHasChildrenCache.TryRemove(key, out _);
            foreach (var key in _treeChildrenCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                _treeChildrenCache.TryRemove(key, out _);
            foreach (var key in _treeProbeInflight.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                _treeProbeInflight.TryRemove(key, out _);
        }

        _treeVersion++;
        if (IsMounted) RequestFastRepaint();
    }

    private void InvalidateTreePathKey(string normalized)
    {
        foreach (var candidate in new[] { normalized, normalized + Path.DirectorySeparatorChar })
        {
            _treeHasChildrenCache.TryRemove(candidate, out _);
            _treeChildrenCache.TryRemove(candidate, out _);
            _treeProbeInflight.TryRemove(candidate, out _);
        }
        if (Mode == ViewMode.Tree)
        {
            foreach (var expanded in _expandedTreePaths.ToArray())
            {
                var expNorm = expanded.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(expNorm, normalized, StringComparison.Ordinal))
                    LoadTreeChildrenAsync(expanded);
            }
        }
    }

    public bool ToggleTreeExpand(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        bool nowExpanded;
        if (_expandedTreePaths.Contains(path))
        {
            _expandedTreePaths.Remove(path);
            nowExpanded = false;
        }
        else
        {
            if (_treeChildrenCache.TryGetValue(path, out var cached) && cached.Count == 0)
            {
                _treeHasChildrenCache[path] = false;
                return false;
            }
            if (OnLoadTreeChildren == null
                && _treeHasChildrenCache.TryGetValue(path, out var knownHasChildren)
                && !knownHasChildren)
                return false;

            _expandedTreePaths.Add(path);
            nowExpanded = true;
            if (!_treeChildrenCache.ContainsKey(path))
                LoadTreeChildrenAsync(path);
        }
        _treeVersion++;
        if (IsMounted) RequestFastRepaint();
        return nowExpanded;
    }

    private void LoadTreeChildrenAsync(string path)
    {
        if (!_treeLoadingPaths.TryAdd(path, 1)) return;
        var loader = OnLoadTreeChildren;
        var generation = Volatile.Read(ref _treeCacheGeneration);
        var hideDotFiles = HideDotFiles;
        var hideDotFolders = HideDotFolders;
        var hideSystemFiles = HideSystemFiles;
        var task = Task.Run(async () =>
        {
            try
            {
                List<FileSystemEntry> result;
                if (loader != null)
                {
                    var loaded = await loader(path).ConfigureAwait(false);
                    result = loaded is List<FileSystemEntry> list ? list : [.. loaded];
                }
                else
                {
                    result = EnumerateLocalTreeChildren(path, hideDotFiles, hideDotFolders, hideSystemFiles);
                }

                if (generation != Volatile.Read(ref _treeCacheGeneration))
                    return;

                _treeChildrenCache[path] = result;
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed && IsMounted) ObserveCloudEntries();
                });
                _treeHasChildrenCache[path] = result.Count > 0;
                if (result.Count == 0)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        _expandedTreePaths.Remove(path);
                        _treeVersion++;
                        if (IsMounted) RequestFastRepaint();
                    });
                }
                else
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        _treeVersion++;
                        if (IsMounted) RequestFastRepaint();
                    });
                }
            }
            catch (Exception ex) when (IsAccessDeniedException(ex))
            {
                var callback = OnAccessDenied;
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _expandedTreePaths.Remove(path);
                    _treeVersion++;
                    if (IsMounted) RequestFastRepaint();
                    callback?.Invoke(path, ex);
                });
            }
            catch
            {
                if (generation == Volatile.Read(ref _treeCacheGeneration))
                {
                    _treeChildrenCache[path] = [];
                    _treeHasChildrenCache[path] = false;
                }
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _expandedTreePaths.Remove(path);
                    _treeVersion++;
                    if (IsMounted) RequestFastRepaint();
                });
            }
            finally
            {
                _treeLoadingPaths.TryRemove(path, out _);
            }
        });
        GC.KeepAlive(task);
    }

    private static bool IsAccessDeniedException(Exception ex)
        => ex is UnauthorizedAccessException or System.ComponentModel.Win32Exception { NativeErrorCode: 1 or 13 };

    internal static bool HasAnyVisibleChild(
        string directoryPath,
        bool hideDotFiles,
        bool hideDotFolders,
        bool hideSystemFiles)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return false;
        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = hideSystemFiles ? FileAttributes.System : FileAttributes.None
            };
            foreach (var fullPath in Directory.EnumerateFileSystemEntries(directoryPath, "*", options))
            {
                var name = Path.GetFileName(fullPath);
                if (string.IsNullOrEmpty(name)) continue;
                var isDir = false;
                try
                {
                    var attrs = File.GetAttributes(fullPath);
                    if (hideSystemFiles && (attrs & FileAttributes.System) != 0)
                        continue;
                    isDir = (attrs & FileAttributes.Directory) != 0;
                }
                catch
                {
                    continue;
                }
                if (ShouldIncludeTreeEntry(name, isDir, hideDotFiles, hideDotFolders, hideSystemFiles))
                    return true;
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    internal static bool ShouldIncludeTreeEntry(
        string name,
        bool isDir,
        bool hideDotFiles,
        bool hideDotFolders,
        bool hideSystemFiles)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (hideSystemFiles && (name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase)
                                || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
                                || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (isDir)
            return !hideDotFolders || !name.StartsWith('.');
        return !hideDotFiles || !name.StartsWith('.');
    }

    private static List<FileSystemEntry> EnumerateLocalTreeChildren(
        string directoryPath,
        bool hideDotFiles = true,
        bool hideDotFolders = true,
        bool hideSystemFiles = true)
    {
        var items = new List<FileSystemEntry>();
        try
        {
            if (!Directory.Exists(directoryPath)) return items;
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = hideSystemFiles ? FileAttributes.System : FileAttributes.None
            };
            foreach (var fullPath in Directory.EnumerateFileSystemEntries(directoryPath, "*", options))
            {
                try
                {
                    var name = Path.GetFileName(fullPath);
                    if (string.IsNullOrEmpty(name)) continue;

                    var isDir = Directory.Exists(fullPath);
                    if (!ShouldIncludeTreeEntry(name, isDir, hideDotFiles, hideDotFolders, hideSystemFiles))
                        continue;

                    var info = isDir ? (FileSystemInfo)new DirectoryInfo(fullPath) : new FileInfo(fullPath);
                    if (hideSystemFiles && info.Exists && (info.Attributes & FileAttributes.System) != 0)
                        continue;
                    var ext = isDir ? string.Empty : Path.GetExtension(name);
                    var isApp = isDir && name.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
                    items.Add(new FileSystemEntry
                    {
                        Name = name,
                        FullPath = fullPath,
                        IsDirectory = isDir,
                        Size = !isDir && info is FileInfo fi ? fi.Length : 0,
                        LastModified = info.Exists ? info.LastWriteTime : default,
                        Created = info.Exists ? info.CreationTime : default,
                        Extension = ext,
                        IsHidden = name.StartsWith('.'),
                        IsSymbolicLink = info.LinkTarget != null,
                        IconKey = isApp ? "app-bundle" : isDir ? "folder" : FileIconResolver.ResolveIconKey(ext, name)
                    });
                }
                catch
                {
                    // Skip unreadable child entry
                }
            }

            items.Sort((a, b) =>
            {
                var dirCmp = b.IsDirectory.CompareTo(a.IsDirectory);
                return dirCmp != 0 ? dirCmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
        }
        catch (Exception ex) when (IsAccessDeniedException(ex))
        {
            throw;
        }
        catch
        {
            // Skip unreadable directory
        }
        return items;
    }

    // ------------------------------------------------------------------
    // Zoom preview / commit & Slot Morph public API
    // ------------------------------------------------------------------

    public void PreviewGridIconSize(int size)
    {
        var clamped = Math.Clamp(size, 32, 280);
        _isSizing = true;
        CancelMorph();
        CancelWaterfallRatioRead();
        if (_thumbnailZoomSize == clamped) return;
        _thumbnailZoomSize = clamped;
        RequestFastRepaint();
    }

    public void CommitGridIconSize()
    {
        if (!_isSizing) return;
        _isSizing = false;
        RequestFastRepaint();
    }

    public Rect? GetMorphInterpolatedBounds(string fullPath)
    {
        if (!IsMorphActive || _morphStarts == null || string.IsNullOrEmpty(fullPath))
            return null;
        if (!_morphStarts.TryGetValue(fullPath, out var start))
            return null;

        EnsureLayout(_lastWidth);
        for (var i = 0; i < SlotCount; i++)
        {
            var s = GetSlot(i);
            if (s.IsGroupHeader || s.Entry == null) continue;
            if (!string.Equals(s.Entry.FullPath, fullPath, StringComparison.Ordinal)) continue;
            var raw = new Rect(s.Bounds.X, s.Bounds.Top - _scrollY, s.Bounds.Width, s.Bounds.Height);
            var target = IsCardGrid ? DeflateRect(raw, 1f) : raw;
            var t = MotionHelpers.EaseOutCubic(_morphProgress);
            return MotionHelpers.LerpRect(start.Row, target, t);
        }
        return null;
    }

    public void StepMorphForTesting(double elapsedMs)
    {
        if (_morphStarts == null) return;
        var next = Math.Clamp((float)(elapsedMs / Math.Max(1.0, MotionHelpers.MorphDurationMs)), 0f, 1f);
        _morphProgress = next;
        if (_morphProgress >= 1f)
            FinishMorph();
        else
            RequestFastRepaint();
    }

    private bool IsCardGrid => Mode == ViewMode.Grid && GridLayout != GridLayoutMode.Standard;

    // ------------------------------------------------------------------
    // Component reconciliation lifecycle
    // ------------------------------------------------------------------

    protected override bool CanAdoptProps(global::AwAUI.UI.Component next)
        => next is FastFileListView;

    protected override bool PropsEqual(global::AwAUI.UI.Component next)
    {
        if (next is not FastFileListView o) return false;
        return EntriesVersion == o.EntriesVersion
            && EntriesEquivalentFast(Entries, o.Entries)
            && Mode == o.Mode
            && GridLayout == o.GridLayout
            && Density == o.Density
            && _thumbnailZoomSize == o._thumbnailZoomSize
            && Math.Abs(TopInset - o.TopInset) < 0.5f
            && GroupField == o.GroupField
            && SortPriority == o.SortPriority
            && GroupsEquivalent(Groups, o.Groups)
            && ReferenceEquals(GroupSelector, o.GroupSelector)
            && string.Equals(SelectedPath, o.SelectedPath, StringComparison.Ordinal)
            && SetEqualsOrdinal(SelectedPaths, o.SelectedPaths)
            && string.Equals(_selectionAnchorPath, o._selectionAnchorPath, StringComparison.Ordinal)
            && IsPaneFocused == o.IsPaneFocused
            && IsBrowseOnly == o.IsBrowseOnly
            && IsArchiveView == o.IsArchiveView
            && SetEqualsOrdinal(CutPaths, o.CutPaths)
            && string.Equals(KeyboardFocusPath, o.KeyboardFocusPath, StringComparison.Ordinal)
            && string.Equals(_dragOverPath, o._dragOverPath, StringComparison.Ordinal)
            && string.Equals(CurrentDirectoryPath, o.CurrentDirectoryPath, StringComparison.Ordinal)
            && SuppressScrollResetOnDirChange == o.SuppressScrollResetOnDirChange
            && Equals(PendingScrollRestore, o.PendingScrollRestore)
            && TabSwitchToken == o.TabSwitchToken
            && ShowFocusRing == o.ShowFocusRing
            && string.Equals(PendingRenamePath, o.PendingRenamePath, StringComparison.Ordinal)
            && ForcedHoverIndex == o.ForcedHoverIndex
            && ForceExpandHoveredFolder == o.ForceExpandHoveredFolder
            && SetEqualsIgnoreCase(HiddenColumns, o.HiddenColumns)
            && ColumnWidthsEqual(ColumnWidths, o.ColumnWidths)
            && ColumnOrderEqual(ColumnOrder, o.ColumnOrder)
            && ReferenceEquals(ThumbnailService, o.ThumbnailService)
            && ReferenceEquals(Settings, o.Settings)
            && ReferenceEquals(HoverMotion, o.HoverMotion);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component next)
    {
        if (next is not FastFileListView o) return;

        var prevCount = Entries.Count;
        var prevFirst = prevCount > 0 ? Entries[0].FullPath : null;
        var prevLast = prevCount > 0 ? Entries[^1].FullPath : null;
        var prevMode = Mode;
        var prevGridLayout = GridLayout;
        var prevDensity = Density;
        var prevZoom = _thumbnailZoomSize;
        var prevDir = CurrentDirectoryPath;

        var nextCount = o.Entries.Count;
        var nextFirst = nextCount > 0 ? o.Entries[0].FullPath : null;
        var nextLast = nextCount > 0 ? o.Entries[^1].FullPath : null;

        var dirChanged = prevCount != nextCount
            || !string.Equals(prevFirst, nextFirst, StringComparison.Ordinal)
            || !string.Equals(prevLast, nextLast, StringComparison.Ordinal)
            || (!string.IsNullOrEmpty(prevDir) && !string.IsNullOrEmpty(o.CurrentDirectoryPath)
                && !string.Equals(prevDir, o.CurrentDirectoryPath, StringComparison.Ordinal));

        var viewChanged = prevMode != o.Mode
            || prevGridLayout != o.GridLayout
            || prevDensity != o.Density
            || (o.Mode == ViewMode.Grid && prevZoom != o._thumbnailZoomSize && !_isSizing);

        // Capture morph snapshot BEFORE mutating layout mode/entries if switching view on same directory
        Dictionary<string, MorphStart>? morphSnapshot = null;
        var oldIsGrid = prevMode == ViewMode.Grid;
        var oldIsCardGrid = oldIsGrid && prevGridLayout != GridLayoutMode.Standard;
        if (viewChanged && !dirChanged && !_isSizing && !MotionHelpers.PrefersReducedMotion
            && prevCount > 0 && _lastWidth > 16f && _lastHeight > 16f)
        {
            if (SlotCount == 0) EnsureLayout(_lastWidth);
            if (SlotCount > 0)
                morphSnapshot = CaptureMorphSnapshot(oldIsGrid, oldIsCardGrid, prevZoom);
        }

        var prevColsChanged = !ColumnWidthsEqual(ColumnWidths, o.ColumnWidths)
            || !SetEqualsIgnoreCase(HiddenColumns, o.HiddenColumns)
            || !ColumnOrderEqual(ColumnOrder, o.ColumnOrder);
        var hideRulesChanged = HideDotFiles != o.HideDotFiles
            || HideDotFolders != o.HideDotFolders
            || HideSystemFiles != o.HideSystemFiles;
        var settingsChanged = !ReferenceEquals(Settings, o.Settings);
        var prevPendingRename = _lastPendingRenamePath;
        var entriesChanged = EntriesVersion != o.EntriesVersion || !EntriesEquivalentFast(Entries, o.Entries);
        if (entriesChanged)
        {
            if (!dirChanged && prevCount <= 2048 && nextCount <= 2048)
                EvictThumbnailsForCloudTransitions(Entries, o.Entries);
            _entriesDataVersion++;
        }

        Entries = o.Entries;
        EntriesVersion = o.EntriesVersion;
        Mode = o.Mode;
        GridLayout = o.GridLayout;
        Density = o.Density;
        _thumbnailZoomSize = o._thumbnailZoomSize;
        ColumnWidths = o.ColumnWidths;
        ColumnOrder = o.ColumnOrder;
        if (prevColsChanged) _cachedColumnsVersion++;
        TopInset = o.TopInset;
        GroupField = o.GroupField;
        SortPriority = o.SortPriority;
        Groups = o.Groups;
        GroupSelector = o.GroupSelector;
        HiddenColumns = o.HiddenColumns;
        SelectedPath = o.SelectedPath;
        SelectedPaths = o.SelectedPaths;
        _selectionAnchorPath = o._selectionAnchorPath;
        IsPaneFocused = o.IsPaneFocused;
        IsBrowseOnly = o.IsBrowseOnly;
        IsArchiveView = o.IsArchiveView;
        CutPaths = o.CutPaths;
        KeyboardFocusPath = o.KeyboardFocusPath;
        _dragOverPath = o._dragOverPath;
        CurrentDirectoryPath = o.CurrentDirectoryPath;
        SuppressScrollResetOnDirChange = o.SuppressScrollResetOnDirChange;
        PendingScrollRestore = o.PendingScrollRestore;
        var tabSwitched = o.TabSwitchToken != _appliedTabSwitchToken;
        if (tabSwitched)
            _appliedTabSwitchToken = o.TabSwitchToken;
        PendingTabSnapshot = o.PendingTabSnapshot;
        TabSwitchToken = o.TabSwitchToken;
        OnTabSnapshotApplied = o.OnTabSnapshotApplied;
        ShowFocusRing = o.ShowFocusRing;
        ForcedHoverIndex = o.ForcedHoverIndex;
        ForceExpandHoveredFolder = o.ForceExpandHoveredFolder;
        ThumbnailService = o.ThumbnailService;
        Settings = o.Settings;
        HoverMotion = o.HoverMotion;
        OnSelect = o.OnSelect;
        OnSelectionChanged = o.OnSelectionChanged;
        OnSelectionChangedWithAnchor = o.OnSelectionChangedWithAnchor;
        OnOpen = o.OnOpen;
        OnPreview = o.OnPreview;
        OnContextMenu = o.OnContextMenu;
        OnRename = o.OnRename;
        OnRenameCommitted = o.OnRenameCommitted;
        OnRenameCancelled = o.OnRenameCancelled;
        PendingRenamePath = o.PendingRenamePath;
        OnLoadTreeChildren = o.OnLoadTreeChildren;
        HideDotFiles = o.HideDotFiles;
        HideDotFolders = o.HideDotFolders;
        HideSystemFiles = o.HideSystemFiles;
        OnAccessDenied = o.OnAccessDenied;
        OnDropFiles = o.OnDropFiles;
        OnBind = o.OnBind;

        if (IsMounted)
        {
            if (settingsChanged)
                RebindSettingsSubscription();
            if (_images != null)
            {
                _images.ThumbnailService = ThumbnailService;
                _images.FolderStyle = SvgIconCache.FolderStyle;
            }
            OnBind?.Invoke(this);
        }
        if (_subscribedSettings == null)
            SyncTruncationModeCache();

        if (tabSwitched && o.PendingTabSnapshot is { } tabSnapshot)
        {
            CancelSlowRename();
            _doubleClickTracker.NotifyNavigation();
            if (_editingEntry != null)
            {
                _editingEntry = null;
                _editingDraft = string.Empty;
                _renameAutoFocusedPath = null;
                _renameSelectionAppliedPath = null;
                _lastPendingRenamePath = null;
                OnRenameCancelled?.Invoke();
            }
            CancelMorph();
            CancelWaterfallRatioRead();
            if (prevCount >= 4096 && nextCount < 1024)
                ClearRowTextCache();
            RestoreTabSnapshot(tabSnapshot);
            _dirTransitionActive = false;
            _dirTransitionProgress = 1f;
            _dragPending = false;
            _dragStartEntry = null;
            _deferredDeselectOnPointerUp = false;
            _dragOverPath = null;
            if (HasUnappliedScrollRestoreForCurrentDirectory())
            {
                SyncViewportMetricsFromLayout();
                if (_lastWidth > 1f && _lastHeight > 1f)
                    ApplyPendingScrollRestore(_lastWidth, _lastHeight);
            }
            if (IsMounted && nextCount > 0)
                ScheduleVisibleUpdate(forceDuringScroll: true);
            PendingTabSnapshot = null;
            OnTabSnapshotApplied?.Invoke(o.TabSwitchToken);
        }
        else if (dirChanged)
        {
            CancelSlowRename();
            _doubleClickTracker.NotifyNavigation();
            if (_editingEntry != null)
            {
                _editingEntry = null;
                _editingDraft = string.Empty;
                _renameAutoFocusedPath = null;
                _renameSelectionAppliedPath = null;
                _lastPendingRenamePath = null;
                OnRenameCancelled?.Invoke();
            }
            CancelMorph();
            CancelWaterfallRatioRead();
            // Match legacy Controls/FastFileList.cs: keep reusable LRU text layouts across normal
            // directories; only clear when leaving a large directory for a small one.
            if (prevCount >= 4096 && nextCount < 1024)
                ClearRowTextCache();
            Interlocked.Increment(ref _treeCacheGeneration);
            _expandedTreePaths.Clear();
            _treeChildrenCache.Clear();
            _treeHasChildrenCache.Clear();
            _treeProbeInflight.Clear();
            while (_treeProbeQueue.TryDequeue(out _)) { }
            _treeVersion++;
            if (HasUnappliedScrollRestoreForCurrentDirectory())
            {
                SyncViewportMetricsFromLayout();
                if (_lastWidth > 1f && _lastHeight > 1f)
                    ApplyPendingScrollRestore(_lastWidth, _lastHeight);
            }
            else if (!SuppressScrollResetOnDirChange)
            {
                _scrollY = 0f;
            }
            else
            {
                SyncViewportMetricsFromLayout();
                EnsureLayout(_lastWidth);
                var maxScroll = Math.Max(0f, _contentHeight - _lastHeight);
                if (_scrollY > maxScroll) _scrollY = maxScroll;
            }
            _hoveredSlotIndex = -1;
            _hoveredSubTarget = 0;
            _hoveredBadgeTooltip = null;
            _pointerLocal = null;
            _dragPending = false;
            _dragStartEntry = null;
            _deferredDeselectOnPointerUp = false;
            _dragOverPath = null;
            _ownedMotion.Reset();
            // No full-viewport 160ms PushLayer fade on directory enter: render crisp frame 1 like legacy.
            _dirTransitionActive = false;
            _dirTransitionProgress = 1f;
            if (IsMounted && nextCount > 0)
                ScheduleVisibleUpdate(forceDuringScroll: true);
        }
        else if (prevPendingRename != null && string.IsNullOrEmpty(o.PendingRenamePath) && _editingEntry != null)
        {
            CancelInlineRename();
        }
        else if (hideRulesChanged)
        {
            InvalidateTreeCache();
        }
        else if (viewChanged)
        {
            if (Mode != ViewMode.Grid || GridLayout != GridLayoutMode.Waterfall)
                CancelWaterfallRatioRead();

            _hoveredSlotIndex = -1;
            _hoveredSubTarget = 0;
            _hoveredBadgeTooltip = null;
            _pointerLocal = null;
            _ownedMotion.Reset();
            EnsureLayout(_lastWidth);
            var maxScroll = Math.Max(0f, _contentHeight - _lastHeight);
            if (_scrollY > maxScroll) _scrollY = maxScroll;

            if (morphSnapshot is { Count: > 0 })
                StartMorph(morphSnapshot, oldIsGrid, oldIsCardGrid);
            else
                CancelMorph();
        }

        SanitizeSelectionAnchor();
        if (HasUnappliedScrollRestoreForCurrentDirectory())
        {
            SyncViewportMetricsFromLayout();
            if (_lastWidth > 1f && _lastHeight > 1f)
                ApplyPendingScrollRestore(_lastWidth, _lastHeight);
        }
        _paintVersion++;
        if (IsMounted) Invalidate();
    }

    private static bool EntriesEquivalentFast(IReadOnlyList<FileSystemEntry> a, IReadOnlyList<FileSystemEntry> b)
    {
        if (ReferenceEquals(a, b)) return true;
        var count = a.Count;
        if (count != b.Count) return false;
        if (count == 0) return true;
        if (!ReferenceEquals(a[0], b[0]) || !ReferenceEquals(a[count - 1], b[count - 1]))
            return false;
        if (count > 256) return true;
        for (var i = 1; i < count - 1; i++)
        {
            if (!ReferenceEquals(a[i], b[i]))
                return false;
        }
        return true;
    }

    internal sealed record TabViewSnapshot(
        string? DirectoryPath,
        float ScrollY,
        string? SelectionAnchorPath,
        string[] ExpandedTreePaths,
        Dictionary<string, List<FileSystemEntry>> TreeChildrenCache,
        Dictionary<string, bool> TreeHasChildrenCache);

    internal TabViewSnapshot CaptureTabSnapshot() => new(
        CurrentDirectoryPath,
        _scrollY,
        _selectionAnchorPath,
        _expandedTreePaths.ToArray(),
        new Dictionary<string, List<FileSystemEntry>>(_treeChildrenCache, StringComparer.Ordinal),
        new Dictionary<string, bool>(_treeHasChildrenCache, StringComparer.Ordinal));

    internal void RestoreTabSnapshot(TabViewSnapshot? snapshot)
    {
        _expandedTreePaths.Clear();
        _treeChildrenCache.Clear();
        _treeHasChildrenCache.Clear();
        _treeProbeInflight.Clear();
        while (_treeProbeQueue.TryDequeue(out _)) { }
        Interlocked.Increment(ref _treeCacheGeneration);
        if (snapshot == null || !SnapshotMatchesCurrentDirectory(snapshot))
        {
            _scrollY = 0f;
            _selectionAnchorPath = null;
        }
        else
        {
            _scrollY = Math.Max(0f, snapshot.ScrollY);
            _selectionAnchorPath = snapshot.SelectionAnchorPath;
            foreach (var p in snapshot.ExpandedTreePaths) _expandedTreePaths.Add(p);
            foreach (var kv in snapshot.TreeChildrenCache) _treeChildrenCache[kv.Key] = kv.Value;
            foreach (var kv in snapshot.TreeHasChildrenCache) _treeHasChildrenCache[kv.Key] = kv.Value;
        }
        _treeVersion++;
        _hoveredSlotIndex = -1;
        _hoveredSubTarget = 0;
        _hoveredBadgeTooltip = null;
        _pointerLocal = null;
        _ownedMotion.Reset();
        if (IsMounted) RequestFastRepaint();
    }

    /// <summary>
    /// Legacy-style direct data push bypassing full parent shell Build() / PropsEqual().
    /// </summary>
    internal void ApplyDataSnapshot(
        string? directoryPath,
        IReadOnlyList<FileSystemEntry> entries,
        int entriesVersion,
        string? selectedPath,
        HashSet<string>? selectedPaths,
        string? selectionAnchorPath,
        string? keyboardFocusPath,
        bool suppressScrollReset,
        ScrollRestoreRequest? pendingScrollRestore = null)
    {
        var prevCount = Entries.Count;
        var prevDir = CurrentDirectoryPath;
        var nextCount = entries.Count;
        var dirChanged = !string.Equals(prevDir, directoryPath, StringComparison.Ordinal)
            || prevCount != nextCount
            || (nextCount > 0 && prevCount > 0 && !ReferenceEquals(Entries[0], entries[0]));

        if (!ReferenceEquals(Entries, entries) || EntriesVersion != entriesVersion)
        {
            if (!dirChanged && prevCount <= 2048 && nextCount <= 2048)
                EvictThumbnailsForCloudTransitions(Entries, entries);
            _entriesDataVersion++;
        }

        Entries = entries;
        EntriesVersion = entriesVersion;
        CurrentDirectoryPath = directoryPath;
        SelectedPath = selectedPath;
        if (selectedPaths != null) SelectedPaths = selectedPaths;
        _selectionAnchorPath = selectionAnchorPath;
        KeyboardFocusPath = keyboardFocusPath;
        SuppressScrollResetOnDirChange = suppressScrollReset;
        if (pendingScrollRestore != null)
            PendingScrollRestore = pendingScrollRestore;

        if (dirChanged)
        {
            CancelSlowRename();
            _doubleClickTracker.NotifyNavigation();
            CancelMorph();
            CancelWaterfallRatioRead();
            if (prevCount >= 4096 && nextCount < 1024)
                ClearRowTextCache();
            Interlocked.Increment(ref _treeCacheGeneration);
            _expandedTreePaths.Clear();
            _treeChildrenCache.Clear();
            _treeHasChildrenCache.Clear();
            _treeProbeInflight.Clear();
            while (_treeProbeQueue.TryDequeue(out _)) { }
            _treeVersion++;
            _dirTransitionActive = false;
            _dirTransitionProgress = 1f;
            if (HasUnappliedScrollRestoreForCurrentDirectory())
            {
                SyncViewportMetricsFromLayout();
                if (_lastWidth > 1f && _lastHeight > 1f)
                    ApplyPendingScrollRestore(_lastWidth, _lastHeight);
            }
            else if (!suppressScrollReset)
            {
                _scrollY = 0f;
            }
            _hoveredSlotIndex = -1;
            _hoveredSubTarget = 0;
            _hoveredBadgeTooltip = null;
            _pointerLocal = null;
            _ownedMotion.Reset();
            if (IsMounted && nextCount > 0)
                ScheduleVisibleUpdate(forceDuringScroll: true);
        }

        SanitizeSelectionAnchor();
        if (HasUnappliedScrollRestoreForCurrentDirectory())
        {
            SyncViewportMetricsFromLayout();
            if (_lastWidth > 1f && _lastHeight > 1f)
                ApplyPendingScrollRestore(_lastWidth, _lastHeight);
        }
        if (IsMounted) RequestFastRepaint();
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

    private void EvictThumbnailsForCloudTransitions(IReadOnlyList<FileSystemEntry> previous, IReadOnlyList<FileSystemEntry> next)
    {
        Dictionary<string, (bool CloudOnly, bool Downloading)>? prevCloud = null;
        for (var i = 0; i < previous.Count; i++)
        {
            var e = previous[i];
            if ((e.IsCloudOnly || e.IsCloudDownloading) && !string.IsNullOrEmpty(e.FullPath))
            {
                prevCloud ??= new Dictionary<string, (bool, bool)>(StringComparer.Ordinal);
                prevCloud[e.FullPath] = (e.IsCloudOnly, e.IsCloudDownloading);
            }
        }

        for (var i = 0; i < next.Count; i++)
        {
            var e = next[i];
            if (string.IsNullOrEmpty(e.FullPath)) continue;
            var changed = prevCloud != null && prevCloud.TryGetValue(e.FullPath, out var prevState)
                ? (prevState.CloudOnly != e.IsCloudOnly || prevState.Downloading != e.IsCloudDownloading)
                : (e.IsCloudOnly || e.IsCloudDownloading);
            if (changed)
            {
                ThumbCache.RemoveByPathPrefix(e.FullPath);
                RemoveInflightThumbnails(e.FullPath);
                _images?.EvictPath(e.FullPath);
            }
        }
    }

    private static bool GroupsEquivalent(IReadOnlyList<FastFileListGroup>? a, IReadOnlyList<FastFileListGroup>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private static bool SetEqualsOrdinal(HashSet<string> a, HashSet<string> b)
        => ReferenceEquals(a, b) || (a.Count == b.Count && a.SetEquals(b));

    private static bool SetEqualsIgnoreCase(HashSet<string> a, HashSet<string> b)
        => ReferenceEquals(a, b) || (a.Count == b.Count && a.SetEquals(b));

    private static bool ColumnWidthsEqual(IReadOnlyDictionary<string, double>? a, IReadOnlyDictionary<string, double>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Count != b.Count) return false;
        foreach (var kv in a)
        {
            if (!b.TryGetValue(kv.Key, out var ov) || Math.Abs(kv.Value - ov) > 0.25)
                return false;
        }
        return true;
    }

    private static bool ColumnOrderEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        var normA = FileListHeaderView.NormalizeColumnOrder(a);
        var normB = FileListHeaderView.NormalizeColumnOrder(b);
        return normA.SequenceEqual(normB, StringComparer.OrdinalIgnoreCase);
    }

    private FileListHeaderView.ColumnLayoutItem FindNameColumn(FileListHeaderView.ColumnLayoutItem[] columns)
        => FileListHeaderView.FindNameColumn(columns, Inset, Math.Max(120f, _lastWidth - Inset * 2f));

    protected override void OnMount()
    {
        base.OnMount();
        _disposed = false;
        MountCount++;
        RebindSettingsSubscription();
        var truncationMode = ResolveTruncationMode();
        if (truncationMode != _appliedTruncationMode)
        {
            _appliedTruncationMode = truncationMode;
            ClearFileNameLayoutCache();
            _paintVersion++;
        }
        SvgIconCache.FolderStyleChanged += OnFolderStyleChanged;
        EnsureImagesManager();
        _themeChangedHandler = _ =>
        {
            _textLayoutCache.Clear();
            _styledTextCache.Clear();
            ClearFileNameLayoutCache();
            RequestFastRepaint();
        };
        ThemeStylesheet.Changed += _themeChangedHandler;
        SyncSurfaceIdentity();
        ConsumePendingTabSnapshotOnMount();
        ObserveCloudEntries();
        OnBind?.Invoke(this);
    }

    private bool SnapshotMatchesCurrentDirectory(TabViewSnapshot snapshot)
        => string.Equals(snapshot.DirectoryPath, CurrentDirectoryPath, StringComparison.Ordinal);

    private void ConsumePendingTabSnapshotOnMount()
    {
        if (TabSwitchToken == _appliedTabSwitchToken)
            return;
        _appliedTabSwitchToken = TabSwitchToken;
        if (PendingTabSnapshot is not { } tabSnapshot)
            return;

        PendingTabSnapshot = null;
        RestoreTabSnapshot(tabSnapshot);
        if (HasUnappliedScrollRestoreForCurrentDirectory())
        {
            SyncViewportMetricsFromLayout();
            if (_lastWidth > 1f && _lastHeight > 1f)
                ApplyPendingScrollRestore(_lastWidth, _lastHeight);
        }
        if (Entries.Count > 0)
            ScheduleVisibleUpdate(forceDuringScroll: true);
        OnTabSnapshotApplied?.Invoke(TabSwitchToken);
    }

    protected override void OnUnmount()
    {
        _disposed = true;
        DetachSettingsSubscription();
        CancelSlowRename();
        StopAnimationTimer();
        StopCloudWaveTimer();
        StopScrollSettleTimer();
        ClearObservedCloudEntries();
        CancelWaterfallRatioRead();
        DisposeImagesManager();
        _vScrollBar?.Dispose();
        _vScrollBar = null;
        FlushPaintTrace();
        OnBind?.Invoke(null);
        SvgIconCache.FolderStyleChanged -= OnFolderStyleChanged;
        if (_themeChangedHandler != null)
            ThemeStylesheet.Changed -= _themeChangedHandler;
        _themeChangedHandler = null;
        _textLayoutCache.Clear();
        _lastTextEngine = null;
        _textLayoutCacheEngine = null;
        _styledTextCache.Clear();
        _styledTextCacheEngine = null;
        ClearFileNameLayoutCache();
        _fileNameLayoutCacheEngine = null;
        _rowTextEngine = null;
        _standardGridTwoLineEngine = null;
        _standardGridTwoLineH = 0f;
        _morphStarts = null;
        _morphProgress = 1f;
        _dirTransitionActive = false;
        _ownedPhotoCoverService?.ClearPortfolioCache();
        _ownedMotion.ClockProvider = null;
        _ownedMotion.Reset(clearCache: true);
        _trackedSurfaceElement = null;
        base.OnUnmount();
    }

    private void SyncSurfaceIdentity()
    {
        var cur = _surfaceRef.Current;
        if (cur != null && !ReferenceEquals(cur, _trackedSurfaceElement))
        {
            _trackedSurfaceElement = cur;
            SurfaceInstanceId = Interlocked.Increment(ref _nextSurfaceInstanceId);
        }
    }

    // ------------------------------------------------------------------
    // Inline rename API
    // ------------------------------------------------------------------

    internal static bool IsStrictVirtualFaceEntry(FileSystemEntry? entry)
    {
        if (entry == null || !entry.IsVirtual)
            return false;

        if (!string.Equals(entry.VirtualFolderType, "face", StringComparison.Ordinal))
            return false;

        var key = entry.VirtualFolderKey;
        if (string.IsNullOrEmpty(key)
            || !int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var clusterId)
            || !string.Equals(key, clusterId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(entry.FullPath, $"{VirtualPath.AiFacePrefix}{clusterId}", StringComparison.Ordinal);
    }

    internal static bool CanExplicitlyRenameEntry(FileSystemEntry? entry)
        => entry != null && (!entry.IsVirtual || IsStrictVirtualFaceEntry(entry));

    internal static bool IsSameRenameIdentity(FileSystemEntry? expected, FileSystemEntry? actual)
    {
        if (!CanExplicitlyRenameEntry(expected) || !CanExplicitlyRenameEntry(actual))
            return false;
        if (expected!.IsVirtual != actual!.IsVirtual)
            return false;
        if (!string.Equals(expected.FullPath, actual.FullPath, StringComparison.Ordinal))
            return false;
        if (!expected.IsVirtual)
            return true;
        return string.Equals(expected.VirtualFolderType, actual.VirtualFolderType, StringComparison.Ordinal)
            && string.Equals(expected.VirtualFolderKey, actual.VirtualFolderKey, StringComparison.Ordinal);
    }

    /// <summary>
    /// Opens an inline rename overlay positioned over the given entry.
    /// Pressing Enter or blurring invokes <see cref="OnRenameCommitted"/>; Escape cancels.
    /// </summary>
    public void BeginInlineRename(FileSystemEntry entry)
    {
        if (IsBrowseOnly || IsArchiveView || !CanExplicitlyRenameEntry(entry)) return;
        CancelSlowRename();
        _finishingRename = false;
        _suppressNextEnter = false;
        _suppressBlurCommit = false;
        _editingEntry = entry;
        _editingDraft = entry.Name;
        _renameAutoFocusedPath = null;
        _renameSelectionAppliedPath = null;
        EnsureLayout(_lastWidth);
        for (var i = 0; i < SlotCount; i++)
        {
            if (!GetSlot(i).IsGroupHeader
                && GetSlot(i).Entry is { } slotEntry
                && IsSameRenameIdentity(entry, slotEntry))
            {
                EnsureRectVisible(GetSlot(i).Bounds);
                break;
            }
        }
        RequestRepaint();
    }

    public void CancelInlineRename()
    {
        if (_finishingRename) return;
        CancelSlowRename();
        var wasEditing = _editingEntry != null || _lastPendingRenamePath != null;
        if (!wasEditing) return;

        _finishingRename = true;
        try
        {
            var prevPath = _editingEntry?.FullPath ?? _lastPendingRenamePath;
            if (!string.IsNullOrEmpty(prevPath))
                SuppressImmediateSlowRename(prevPath);
            _editingEntry = null;
            _editingDraft = string.Empty;
            _lastPendingRenamePath = null;
            _renameAutoFocusedPath = null;
            _renameSelectionAppliedPath = null;
            _suppressNextEnter = false;
            _suppressBlurCommit = false;
            OnRenameCancelled?.Invoke();
            FocusSurface();
            RequestRepaint();
        }
        finally
        {
            _finishingRename = false;
        }
    }

    private void CommitInlineRename()
    {
        if (_finishingRename) return;
        CancelSlowRename();
        var entry = _editingEntry;
        if (entry == null) return;

        _finishingRename = true;
        try
        {
            var next = _editingDraft.Trim();
            var current = FindEntryByPath(entry.FullPath);
            var validTarget = !IsBrowseOnly
                && !IsArchiveView
                && CanExplicitlyRenameEntry(entry)
                && current != null
                && IsSameRenameIdentity(entry, current);
            SuppressImmediateSlowRename(entry.FullPath);
            _editingEntry = null;
            _editingDraft = string.Empty;
            _lastPendingRenamePath = null;
            _renameAutoFocusedPath = null;
            _renameSelectionAppliedPath = null;
            _suppressNextEnter = false;
            _suppressBlurCommit = false;
            if (!validTarget || string.IsNullOrEmpty(next) || string.Equals(next, entry.Name, StringComparison.Ordinal))
                OnRenameCancelled?.Invoke();
            else
                OnRenameCommitted?.Invoke(entry, next);
            FocusSurface();
            RequestRepaint();
        }
        finally
        {
            _finishingRename = false;
        }
    }

    private void ScheduleSlowRename(FileSystemEntry entry)
    {
        CancelSlowRename();
        if (IsBrowseOnly || IsArchiveView || entry.IsVirtual || _editingEntry != null) return;
        var cts = new CancellationTokenSource();
        _slowRenameCts = cts;
        var delayMs = Math.Max(400, FileDragService.DoubleClickIntervalMs);
        var path = entry.FullPath;
        _ = RunSlowRenameAsync(entry, path, delayMs, cts);
    }

    private async Task RunSlowRenameAsync(FileSystemEntry entry, string path, int delayMs, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(delayMs, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !IsMounted || cts.IsCancellationRequested || !ReferenceEquals(_slowRenameCts, cts))
                return;
            _slowRenameCts = null;
            if (_dragPending || _isMarquee || _editingEntry != null || IsBrowseOnly || IsArchiveView || entry.IsVirtual)
                return;
            if (SelectedPaths.Count != 1 || !SelectedPaths.Contains(path))
                return;
            if (OnRename != null) OnRename(entry);
            else BeginInlineRename(entry);
        });
    }

    private void CancelSlowRename()
    {
        var cts = Interlocked.Exchange(ref _slowRenameCts, null);
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    private void SuppressImmediateSlowRename(string path)
    {
        _suppressSlowRenamePath = path;
        _suppressSlowRenameUntilMs = Environment.TickCount64 + SlowRenameCooldownMs;
    }

    private bool ConsumeImmediateSlowRenameSuppression(FileSystemEntry entry)
    {
        var suppressed = string.Equals(_suppressSlowRenamePath, entry.FullPath, StringComparison.Ordinal)
            && Environment.TickCount64 <= _suppressSlowRenameUntilMs;
        if (suppressed || Environment.TickCount64 > _suppressSlowRenameUntilMs)
        {
            _suppressSlowRenamePath = null;
            _suppressSlowRenameUntilMs = 0;
        }
        return suppressed;
    }

    private void ApplyRenameStemSelectionOnce(string editingPath, FileSystemEntry entry)
    {
        if (!ReferenceEquals(_editingEntry, entry) || !string.Equals(_editingEntry.FullPath, editingPath, StringComparison.Ordinal)) return;
        if (_renameInputRef.Current is not InputElement inpEl) return;
        if (string.Equals(_renameSelectionAppliedPath, editingPath, StringComparison.Ordinal)) return;
        _renameSelectionAppliedPath = editingPath;
        var extLen = (entry.IsDirectory || IsStrictVirtualFaceEntry(entry)) ? 0 : Path.GetExtension(entry.Name).Length;
        var stemLen = Math.Clamp(entry.Name.Length - extLen, 0, _editingDraft.Length);
        inpEl.SetSelectionRange(0, stemLen);
    }

    private void ScheduleRenameFocusAndStemSelection(string editingPath, FileSystemEntry entry, int attempt = 0)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || !ReferenceEquals(_editingEntry, entry) || !string.Equals(_editingEntry.FullPath, editingPath, StringComparison.Ordinal))
                return;
            if (_renameInputRef.Current is not InputElement inpEl)
            {
                if (attempt < 2)
                    ScheduleRenameFocusAndStemSelection(editingPath, entry, attempt + 1);
                return;
            }
            inpEl.Focus();
            ApplyRenameStemSelectionOnce(editingPath, entry);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private float MeasureRenameTextWidth(string text, float fontSize)
    {
        var live = text;
        if (_renameInputRef.Current is InputElement inpEl && !string.IsNullOrEmpty(inpEl.CompositionText))
            live = text + inpEl.CompositionText;
        if (string.IsNullOrEmpty(live)) return 0f;

        var engine = ResolveTextEngine();
        var style = engine != null ? CreateSingleLineMeasureStyle(fontSize, AwFontWeight.Normal) : null;
        return (float)MeasureSingleLineTextWidth(live, fontSize, AwFontWeight.Normal, engine, style);
    }

    private float MeasureRenameTextHeight(string text, float fontSize, float maxInnerWidth, float minHeight)
    {
        var live = text;
        if (_renameInputRef.Current is InputElement inpEl && !string.IsNullOrEmpty(inpEl.CompositionText))
            live = text + inpEl.CompositionText;
        var sample = string.IsNullOrEmpty(live) ? "A" : live;
        var safeInnerW = MathF.Max(16f, maxInnerWidth);

        if (_textLayoutCacheEngine != null)
        {
            try
            {
                var style = new ParagraphStyle
                {
                    TextAlign = TextAlign.Center,
                    WhiteSpace = WhiteSpace.PreWrap,
                    OverflowWrap = OverflowWrap.Anywhere,
                    WordBreak = WordBreak.BreakAll,
                    MaxLines = 6,
                    TextStyle = new TextStyle { FontSize = fontSize, Color = Color.FromRgb(0, 0, 0) }
                };
                var layout = _textLayoutCacheEngine.CreateLayout(sample, style, safeInnerW);
                if (layout.LineCount <= 1)
                    return minHeight;
                var lineBased = layout.LineCount * MathF.Ceiling(fontSize * 1.32f) + 8f;
                var measured = MathF.Max(MathF.Ceiling(layout.Height) + 8f, lineBased);
                return MathF.Max(minHeight, measured);
            }
            catch { }
        }

        // Fallback wrap measurement matching approximate glyph widths.
        var lineH = MathF.Ceiling(fontSize * 1.35f);
        var lineW = 0f;
        var lines = 1;
        foreach (var ch in sample)
        {
            if (ch == '\n') { lines++; lineW = 0f; continue; }
            var cw = ch >= '\u2E80' ? fontSize * 1.02f : (ch is 'W' or 'M' or '@' or '%' ? fontSize * 0.85f : (ch is 'i' or 'l' or 'I' or '.' or ' ' ? fontSize * 0.35f : fontSize * 0.58f));
            if (lineW + cw > safeInnerW && lineW > 0f)
            {
                lines++;
                lineW = cw;
            }
            else
            {
                lineW += cw;
            }
        }
        return lines <= 1 ? minHeight : MathF.Max(minHeight, lines * lineH + 8f);
    }

    private void OnFolderStyleChanged()
    {
        Interlocked.Increment(ref _folderCoverGeneration);
        _folderCoverCache.Clear();
        _folderCoverInflight.Clear();
        _ownedPhotoCoverService?.ClearPortfolioCache();
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_images != null)
            {
                _images.FolderStyle = SvgIconCache.FolderStyle;
                _images.InvalidateFolderCovers();
            }
            if (IsMounted)
            {
                ScheduleVisibleUpdate(forceDuringScroll: true);
                RequestFastRepaint();
            }
        });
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

    // ------------------------------------------------------------------
    // Build (single DrawingSurface, overlay Input only while renaming)
    // ------------------------------------------------------------------

    protected override Node Build()
    {
        BuildCount++;
        SanitizeSelectionAnchor();
        Motion.ThumbnailService = ThumbnailService;
        Motion.PhotoCoverService = GetPhotoCoverService();
        Motion.ClockProvider = () => Root?.Clock;

        if (IsBrowseOnly || IsArchiveView)
        {
            CancelSlowRename();
            _lastPendingRenamePath = null;
            if (_editingEntry != null)
            {
                _editingEntry = null;
                _editingDraft = string.Empty;
                _renameAutoFocusedPath = null;
                _renameSelectionAppliedPath = null;
            }
        }
        else if (string.IsNullOrEmpty(PendingRenamePath))
        {
            if (_lastPendingRenamePath != null)
            {
                _lastPendingRenamePath = null;
                if (_editingEntry != null)
                {
                    _editingEntry = null;
                    _editingDraft = string.Empty;
                    _renameAutoFocusedPath = null;
                    _renameSelectionAppliedPath = null;
                }
            }
        }
        else if (!string.Equals(PendingRenamePath, _lastPendingRenamePath, StringComparison.Ordinal))
        {
            _lastPendingRenamePath = PendingRenamePath;
            var match = FindEntryByPath(PendingRenamePath);
            if (CanExplicitlyRenameEntry(match))
            {
                _finishingRename = false;
                _suppressNextEnter = false;
                _suppressBlurCommit = false;
                _editingEntry = match!;
                _editingDraft = match!.Name;
                _renameAutoFocusedPath = null;
                _renameSelectionAppliedPath = null;
                EnsureLayout(_lastWidth);
                for (var i = 0; i < SlotCount; i++)
                {
                    if (!GetSlot(i).IsGroupHeader
                        && GetSlot(i).Entry is { } slotEntry
                        && IsSameRenameIdentity(match!, slotEntry))
                    {
                        EnsureRectVisible(GetSlot(i).Bounds);
                        break;
                    }
                }
            }
            else if (_editingEntry != null)
            {
                _editingEntry = null;
                _editingDraft = string.Empty;
                _renameAutoFocusedPath = null;
                _renameSelectionAppliedPath = null;
            }
        }

        var surface = new DrawingSurface
        {
            Key = "fast-file-list-surface",
            Ref = _surfaceRef,
            Style = "flex:1;width:100%;height:100%;min-height:120px;outline:none;",
            ClipToBounds = true,
            TabIndex = 0,
            Role = AwRole.List,
            PaintVersion = _paintVersion,
            Draw = Paint,
            OnWheel = HandleWheel,
            OnPointerMove = HandlePointerMove,
            OnPointerLeave = HandlePointerLeave,
            OnPointerDown = HandlePointerDown,
            OnPointerUp = HandlePointerUp,
            OnPointerCancel = HandlePointerCancel,
            OnDoubleClick = HandleDoubleClick,
            OnKeyDown = HandleKeyDown,
            OnDragEnter = HandleDragEnter,
            OnDragOver = HandleDragOver,
            OnDragLeave = HandleDragLeave,
            OnDrop = HandleDrop
        };
        if (!string.IsNullOrEmpty(_hoveredBadgeTooltip))
            surface.Attributes["title"] = _hoveredBadgeTooltip;

        if (_editingEntry == null)
            return surface;

        EnsureLayout(_lastWidth);
        Rect? editRect = null;
        var editTreeDepth = 0;
        for (var i = 0; i < SlotCount; i++)
        {
            if (!GetSlot(i).IsGroupHeader
                && GetSlot(i).Entry is { } slotEntry
                && IsSameRenameIdentity(_editingEntry, slotEntry))
            {
                var b = GetSlot(i).Bounds;
                editRect = new Rect(b.X, b.Y - _scrollY, b.Width, b.Height);
                editTreeDepth = GetSlot(i).TreeDepth;
                break;
            }
        }

        if (editRect is not { } r)
        {
            _editingEntry = null;
            _editingDraft = string.Empty;
            _renameAutoFocusedPath = null;
            _renameSelectionAppliedPath = null;
            return surface;
        }

        var host = new Div
        {
            Key = "fast-file-list-rename-host",
            Style = "position:relative;flex:1;width:100%;height:100%;min-height:120px;display:flex;"
        };
        host.Children.Add(surface);

        var cols = GetColumnLayoutCached(_lastWidth);
        var nameCol = FindNameColumn(cols);
        var treeRenameOffset = Mode == ViewMode.Tree ? (editTreeDepth * TreeIndentStep + TreeDisclosureSlotWidth) : 0f;
        var isGrid = Mode == ViewMode.Grid;
        var focusColorHex = ThemeStylesheet.IsDark ? "#8AB4FF" : "#2463D4";
        var editingEntry = _editingEntry;
        var editingPath = editingEntry.FullPath;

        float inputX, inputY, inputW, inputH;
        string borderCss;
        Input editor;

        if (isGrid)
        {
            var gridFontSize = IsCardGrid && Density == global::MacExplorer.AwAUI.Controls.GridDensity.UltraCompact ? 11f : StandardGridFontSize;
            inputX = r.X;
            inputW = MathF.Max(40f, r.Width);
            if (IsCardGrid)
            {
                var caption = CardCaptionBounds(DeflateRect(r, 1f));
                inputY = caption.Y;
            }
            else
            {
                inputY = r.Y + GetGridMetrics().IconSize + StandardGridNameOffset;
            }

            var innerW = MathF.Max(1f, inputW - 14f);
            var maxH = MathF.Max(InlineEditorBaseHeight, MathF.Min(InlineEditorBaseHeight * 5f, _lastHeight - 8f));
            inputH = MathF.Min(maxH, MeasureRenameTextHeight(_editingDraft, gridFontSize, innerW, InlineEditorBaseHeight));
            if (inputH > InlineEditorBaseHeight && inputY + inputH > _lastHeight - 8f)
                inputY = MathF.Max(TopInset + 4f, _lastHeight - inputH - 8f);

            borderCss = $"border:1px solid {focusColorHex};";
            editor = new TextArea
            {
                Key = $"fast-rename-input:{editingPath}",
                Ref = _renameInputRef,
                Value = _editingDraft,
                Class = "inline-rename-editor bordered",
                Style = $"position:absolute;left:{inputX:0.#}px;top:{inputY:0.#}px;width:{inputW:0.#}px;min-width:0;max-width:{inputW:0.#}px;height:{inputH:0.#}px;min-height:{inputH:0.#}px;max-height:{maxH:0.#}px;padding:2px 5px;border-radius:4px;background:var(--surface-elevated);color:var(--text-primary);font-size:{gridFontSize:0.#}px;line-height:1.32;text-align:center;white-space:pre-wrap;overflow-wrap:anywhere;word-break:break-all;resize:none;overflow:hidden;{borderCss}outline:none;box-shadow:var(--shadow-control);z-index:20;box-sizing:border-box;",
                OnFocus = _ =>
                {
                    if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                    ApplyRenameStemSelectionOnce(editingPath, editingEntry);
                },
                OnInput = e =>
                {
                    if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                    _editingDraft = e.Value ?? string.Empty;
                    if (IsMounted) Invalidate();
                },
                OnCompositionUpdate = _ => { if (ReferenceEquals(_editingEntry, editingEntry) && IsMounted) Invalidate(); },
                OnCompositionEnd = _ => { if (ReferenceEquals(_editingEntry, editingEntry) && IsMounted) Invalidate(); },
                OnBlur = _ =>
                {
                    if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                    if (!_suppressBlurCommit && !_finishingRename)
                        CommitInlineRename();
                },
                OnSubmit = _ =>
                {
                    if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                    if (_suppressNextEnter) { _suppressNextEnter = false; return; }
                    _suppressBlurCommit = true;
                    CommitInlineRename();
                },
                OnKeyDown = ke =>
                {
                    if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                    if (ke.Key == "Enter")
                    {
                        _suppressNextEnter = true;
                        _suppressBlurCommit = true;
                        ke.PreventDefault();
                        ke.StopPropagation();
                        CommitInlineRename();
                    }
                    else if (ke.Key == "Escape")
                    {
                        _suppressBlurCommit = true;
                        ke.PreventDefault();
                        ke.StopPropagation();
                        CancelInlineRename();
                    }
                    else if (FileDragService.IsSpaceKey(ke)
                        || ke.Key is "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown" or "Home" or "End" or "Backspace" or "Delete")
                    {
                        ke.StopPropagation();
                    }
                }
            };
        }
        else
        {
            const float listFontSize = 13f;
            const float padHorizontal = 10f;
            inputX = nameCol.X + NameTextOffsetFromNameX - 5f + treeRenameOffset;
            inputY = MathF.Max(2f, r.Y + MathF.Round((RowHeight - InlineEditorBaseHeight) * 0.5f));
            var availNameW = MathF.Max(40f, nameCol.X + nameCol.Width - inputX - 4f);
            var textWidth = MeasureRenameTextWidth(_editingDraft, listFontSize);
            var desiredWidth = MathF.Max(72f, textWidth + padHorizontal + 18f);
            var maxViewportW = MathF.Max(40f, _lastWidth - inputX - 8f);
            inputW = MathF.Min(desiredWidth, maxViewportW);
            inputH = InlineEditorBaseHeight;
            var overflowsColumn = inputW > availNameW + 1f;
            borderCss = overflowsColumn
                ? $"border:1px solid {focusColorHex};"
                : "border:none;";

            editor = new Input
            {
                Key = $"fast-rename-input:{editingPath}",
                Ref = _renameInputRef,
                Value = _editingDraft,
                Class = overflowsColumn ? "inline-rename-editor bordered" : "inline-rename-editor",
                Style = $"position:absolute;left:{inputX:0.#}px;top:{inputY:0.#}px;width:{inputW:0.#}px;min-width:0;max-width:{inputW:0.#}px;height:{inputH:0.#}px;padding:0 5px;border-radius:4px;background:var(--surface-elevated);color:var(--text-primary);font-size:{listFontSize:0.#}px;{borderCss}outline:none;box-shadow:var(--shadow-control);z-index:20;box-sizing:border-box;",
                OnFocus = _ =>
                {
                    if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                    ApplyRenameStemSelectionOnce(editingPath, editingEntry);
                },
                OnInput = e =>
                {
                    if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                    _editingDraft = e.Value ?? string.Empty;
                    if (IsMounted) Invalidate();
                },
                OnCompositionUpdate = _ => { if (ReferenceEquals(_editingEntry, editingEntry) && IsMounted) Invalidate(); },
                OnCompositionEnd = _ => { if (ReferenceEquals(_editingEntry, editingEntry) && IsMounted) Invalidate(); },
                OnBlur = _ =>
                {
                    if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                    if (!_suppressBlurCommit && !_finishingRename)
                        CommitInlineRename();
                },
                OnSubmit = _ =>
                {
                    if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                    if (_suppressNextEnter) { _suppressNextEnter = false; return; }
                    _suppressBlurCommit = true;
                    CommitInlineRename();
                },
                OnKeyDown = ke =>
                {
                    if (!ReferenceEquals(_editingEntry, editingEntry)) return;
                    if (ke.Key == "Enter")
                    {
                        _suppressNextEnter = true;
                        _suppressBlurCommit = true;
                        ke.PreventDefault();
                        ke.StopPropagation();
                        CommitInlineRename();
                    }
                    else if (ke.Key == "Escape")
                    {
                        _suppressBlurCommit = true;
                        ke.PreventDefault();
                        ke.StopPropagation();
                        CancelInlineRename();
                    }
                    else if (FileDragService.IsSpaceKey(ke)
                        || ke.Key is "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown" or "Home" or "End" or "Backspace" or "Delete")
                    {
                        ke.StopPropagation();
                    }
                }
            };
        }

        if (isGrid)
        {
            editor.Attributes["cols"] = "1";
        }
        else
        {
            editor.Attributes["size"] = "1";
        }
        host.Children.Add(editor);

        if (IsMounted && !string.Equals(_renameAutoFocusedPath, editingPath, StringComparison.Ordinal))
        {
            _renameAutoFocusedPath = editingPath;
            ScheduleRenameFocusAndStemSelection(editingPath, editingEntry);
        }

        return host;
    }

    private void RequestRepaint()
    {
        _paintVersion++;
        if (IsMounted) Invalidate();
    }

    /// <summary>
    /// Marks only the underlying DrawingSurface element as paint-dirty, bypassing
    /// Component Build() and tree diffing during scrolling and animations.
    /// </summary>
    private void RequestFastRepaint()
    {
        if (_surfaceRef.Current is { } surfaceEl && _editingEntry == null && string.IsNullOrEmpty(PendingRenamePath))
        {
            _paintVersion++;
            surfaceEl.MarkDirty(ElementDirtyFlags.Paint);
            return;
        }
        RequestRepaint();
    }

    // ------------------------------------------------------------------
    // Input handlers (pointer, wheel, drag/drop, keyboard)
    // ------------------------------------------------------------------

    private void HandleWheel(WheelEvent e)
    {
        EnsureLayout(_lastWidth);
        var maxScroll = Math.Max(0f, _contentHeight - _lastHeight);
        var delta = e.DeltaY;
        if (Math.Abs(delta) < 0.01f) return;
        var next = Math.Clamp(_scrollY + delta, 0f, maxScroll);
        if (Math.Abs(next - _scrollY) > 0.25f)
        {
            CancelSlowRename();
            _scrollY = next;
            MarkScrollActive();
            if (_pointerLocal is { } pt)
                UpdateHoverStateCore(pt, forceRepaint: false, deferDomTooltip: true);
            ScheduleVisibleUpdate(forceDuringScroll: false);
            RequestFastRepaint();
        }
    }

    private static Point ToLocal(PointerEvent e)
    {
        if (e.CurrentTarget != null)
        {
            var r = e.CurrentTarget.GetBoundingClientRect();
            if (r.Width > 0 || r.Height > 0 || r.X != 0 || r.Y != 0)
                return new Point(e.Position.X - r.X, e.Position.Y - r.Y);
        }
        return e.Position;
    }

    private static Point ToLocal(DragEvent e)
    {
        if (e.CurrentTarget != null)
        {
            var r = e.CurrentTarget.GetBoundingClientRect();
            if (r.Width > 0 || r.Height > 0 || r.X != 0 || r.Y != 0)
                return new Point(e.Position.X - r.X, e.Position.Y - r.Y);
        }
        return e.Position;
    }

    private void HandlePointerMove(PointerEvent e)
    {
        EnsureLayout(_lastWidth);
        var local = ToLocal(e);

        if (VerticalScrollBar.HandlePointerMove(
                e, local, _lastWidth, _lastHeight, TopInset, 0f, _scrollY, _contentHeight, SetScrollOffsetFromBar))
        {
            _pointerLocal = null;
            if (_hoveredSlotIndex != -1 || _hoveredSubTarget != 0)
            {
                _hoveredSlotIndex = -1;
                _hoveredSubTarget = 0;
                if (Motion.ActivePath != null)
                    Motion.Update(null, 64, SvgIconCache.FolderStyle, RequestFastRepaint);
                RequestFastRepaint();
            }
            return;
        }

        if (_dragPending && _dragStartEntry != null)
        {
            var dx = local.X - _dragStartLocal.X;
            var dy = local.Y - _dragStartLocal.Y;
            if (Math.Abs(dx) >= FileDragService.DragStartThresholdPx || Math.Abs(dy) >= FileDragService.DragStartThresholdPx)
            {
                CancelSlowRename();
                var dragEntry = _dragStartEntry;
                var dragPointer = _dragPointerId;
                _dragPending = false;
                _dragStartEntry = null;
                _deferredDeselectOnPointerUp = false;

                if (e.CurrentTarget is { } sourceEl)
                {
                    if (IsMounted && sourceEl.HasPointerCapture(dragPointer))
                        sourceEl.ReleasePointerCapture(dragPointer);

                    var dragPaths = BuildDragPaths(dragEntry);
                    var iconPx = Math.Max(96, Mode == ViewMode.Grid ? (int)GetGridMetrics().IconSize * 2 : 96);
                    var primaryIcon = TryGetCachedDisplayBitmap(dragEntry, iconPx);
                    FileDragService.BeginFileDrag(
                        sourceEl,
                        dragPaths,
                        copyOnly: IsBrowseOnly,
                        primaryIcon: primaryIcon,
                        primaryIsDirectory: dragEntry.IsDirectory && !dragEntry.IsApplication,
                        onCompleted: _ =>
                        {
                            if (_dragOverPath != null)
                            {
                                _dragOverPath = null;
                                if (IsMounted) RequestFastRepaint();
                            }
                        });
                }
            }
            return;
        }

        if (_isMarquee && e.PointerId == _marqueePointerId)
        {
            _marqueeCurrent = new Point(local.X, local.Y + _scrollY);
            if (!_marqueeActive && (Math.Abs(_marqueeCurrent.X - _marqueeStart.X) >= MarqueeThresholdPx
                                    || Math.Abs(_marqueeCurrent.Y - _marqueeStart.Y) >= MarqueeThresholdPx))
            {
                _marqueeActive = true;
            }
            if (_marqueeActive)
                ApplyMarqueeSelection();
            RequestFastRepaint();
            return;
        }

        _pointerLocal = local;
        UpdateHoverState(local, forceRepaint: true);
    }

    private Rect GetStandardGridIconTarget(Rect cellRect)
    {
        var m = GetGridMetrics();
        var iconX = cellRect.X + (cellRect.Width - m.IconSize) * 0.5f;
        var iconY = cellRect.Y + StandardGridIconTop;
        return InflateRect(new Rect(iconX, iconY, m.IconSize, m.IconSize), 8f);
    }

    private bool IsPointInStandardGridNameTarget(Rect cellRect, FileSystemEntry entry, Point local)
    {
        if (_editingEntry != null && string.Equals(_editingEntry.FullPath, entry.FullPath, StringComparison.Ordinal))
            return false;
        var m = GetGridMetrics();
        var textY = cellRect.Y + m.IconSize + StandardGridNameOffset;
        var nameMaxW = Math.Max(20f, m.IconSize + StandardGridNameExtraWidth);
        var displayName = ResolveEntryDisplayName(entry);
        float nameW;
        float nameH;
        var engine = _fileNameLayoutCacheEngine ?? _textLayoutCacheEngine;
        if (engine != null)
        {
            var layout = GetOrCreateFileNameLayout(engine, displayName, StandardGridFontSize, nameMaxW, TextAlign.Left, AwFontWeight.Normal, maxLines: 2);
            nameW = Math.Min(nameMaxW, MathF.Ceiling(layout.Width));
            nameH = MathF.Ceiling(layout.Height);
        }
        else
        {
            nameW = Math.Min(nameMaxW, MathF.Max(20f, MeasureRenameTextWidth(displayName, StandardGridFontSize)));
            nameH = MathF.Ceiling(StandardGridFontSize * 1.35f);
        }
        var nameTarget = new Rect(MathF.Round(cellRect.X + (cellRect.Width - nameW) * 0.5f) - 4f, textY - 1f, nameW + 8f, nameH + 2f);
        return nameTarget.Contains(local);
    }

    private void UpdateHoverState(Point local, bool forceRepaint)
        => UpdateHoverStateCore(local, forceRepaint, deferDomTooltip: false);

    private void UpdateHoverStateCore(Point local, bool forceRepaint, bool deferDomTooltip)
    {
        var slotIdx = HitTestSlot(local);
        var hoveredEntry = slotIdx >= 0 && slotIdx < SlotCount && !GetSlot(slotIdx).IsGroupHeader
            ? GetSlot(slotIdx).Entry
            : null;

        var subTarget = 0;
        var folderTarget = hoveredEntry is { IsDirectory: true, IsApplication: false, IsVirtual: false } ? hoveredEntry : null;
        if (hoveredEntry != null && Mode == ViewMode.Grid && !IsCardGrid)
        {
            var slot = GetSlot(slotIdx);
            var cellRect = new Rect(slot.Bounds.X, slot.Bounds.Y - _scrollY, slot.Bounds.Width, slot.Bounds.Height);
            if (GetStandardGridIconTarget(cellRect).Contains(local))
            {
                subTarget = 1;
            }
            else
            {
                folderTarget = null;
                subTarget = (deferDomTooltip && _isScrolling)
                    ? 0
                    : (IsPointInStandardGridNameTarget(cellRect, hoveredEntry, local) ? 2 : 0);
            }
        }

        var nextTooltip = ResolveEntryBadgeTooltip(hoveredEntry);
        var tooltipChanged = !string.Equals(nextTooltip, _hoveredBadgeTooltip, StringComparison.Ordinal);
        if (tooltipChanged)
            _hoveredBadgeTooltip = nextTooltip;

        if (slotIdx != _hoveredSlotIndex || subTarget != _hoveredSubTarget)
        {
            _hoveredSlotIndex = slotIdx;
            _hoveredSubTarget = subTarget;
            var iconPx = Mode == ViewMode.Grid ? Math.Max(64, (int)GetGridMetrics().IconSize * 2) : 48;
            Motion.Update(folderTarget, iconPx, SvgIconCache.FolderStyle, RequestFastRepaint);
            if (forceRepaint && (!tooltipChanged || deferDomTooltip)) RequestFastRepaint();
        }
        if (tooltipChanged && IsMounted)
        {
            if (deferDomTooltip)
                _pendingTooltipSync = true;
            else
                Invalidate();
        }
    }

    private static string? ResolveEntryBadgeTooltip(FileSystemEntry? entry)
        => entry is { HasStatusBadge: true, HasGitBadge: false } && !string.IsNullOrWhiteSpace(entry.PluginBadgeTooltip)
            ? entry.PluginBadgeTooltip
            : null;

    private void HandlePointerLeave(PointerEvent _)
    {
        VerticalScrollBar.HandlePointerLeave();
        _pointerLocal = null;
        var changed = false;
        var tooltipCleared = false;
        if (_hoveredBadgeTooltip != null)
        {
            _hoveredBadgeTooltip = null;
            tooltipCleared = true;
        }
        if (_hoveredSlotIndex != -1 || _hoveredSubTarget != 0)
        {
            _hoveredSlotIndex = -1;
            _hoveredSubTarget = 0;
            changed = true;
        }
        if (Motion.ActivePath != null)
        {
            Motion.Update(null, 64, SvgIconCache.FolderStyle, RequestFastRepaint);
            changed = true;
        }
        if (tooltipCleared && IsMounted) Invalidate();
        else if (changed) RequestFastRepaint();
    }

    private void HandlePointerDown(PointerEvent e)
    {
        EnsureLayout(_lastWidth);
        var local = ToLocal(e);

        if (_editingEntry != null)
            CommitInlineRename();

        // Intercept scrollbar clicks BEFORE hit-testing file rows so clicking/dragging
        // the scrollbar never falls through to select, open, or drag files underneath.
        if (e.Button == AwPointerButtons.Left
            && VerticalScrollBar.HandlePointerDown(
                e, local, _lastWidth, _lastHeight, TopInset, 0f, _scrollY, _contentHeight, SetScrollOffsetFromBar))
        {
            CancelSlowRename();
            e.CurrentTarget?.Focus();
            _dragPending = false;
            _dragStartEntry = null;
            _deferredDeselectOnPointerUp = false;
            _isMarquee = false;
            _marqueeActive = false;
            return;
        }

        var slotIdx = HitTestSlot(local);
        var hasSlot = slotIdx >= 0 && slotIdx < SlotCount;

        if (e.Button == AwPointerButtons.Right)
        {
            CancelSlowRename();
            e.StopPropagation();
            e.CurrentTarget?.Focus();
            FileSystemEntry? target = null;
            if (hasSlot && !GetSlot(slotIdx).IsGroupHeader && GetSlot(slotIdx).Entry is { } entry)
            {
                target = entry;
                if (!SelectedPaths.Contains(entry.FullPath))
                {
                    SelectedPath = entry.FullPath;
                    _selectionAnchorPath = entry.FullPath;
                    SelectedPaths.Clear();
                    SelectedPaths.Add(entry.FullPath);
                    OnSelect?.Invoke(entry, false);
                    NotifySelectionChanged();
                }
            }
            // Keep raw window coordinates so AwContextMenuView opens at the mouse cursor.
            OnContextMenu?.Invoke(target, e.Position);
            RequestFastRepaint();
            return;
        }

        if (e.Button != AwPointerButtons.Left) return;

        CancelSlowRename();
        e.CurrentTarget?.Focus();

        // Group headers are non-collapsible text lines matching Controls/FastFileList.cs.
        if (hasSlot && GetSlot(slotIdx).IsGroupHeader)
            return;

        if (hasSlot && GetSlot(slotIdx).Entry is { } clicked)
        {
            var slot = GetSlot(slotIdx);
            var nameCol = FindNameColumn(GetColumnLayoutCached(_lastWidth));
            if (Mode == ViewMode.Tree && CanExpandTreeEntry(clicked))
            {
                var hitMinX = nameCol.X + slot.TreeDepth * TreeIndentStep - 2f;
                var hitMaxX = nameCol.X + slot.TreeDepth * TreeIndentStep + TreeDisclosureSlotWidth;
                if (local.X >= hitMinX && local.X <= hitMaxX)
                {
                    _dragPending = false;
                    _dragStartEntry = null;
                    _deferredDeselectOnPointerUp = false;
                    ToggleTreeExpand(clicked.FullPath);
                    return;
                }
            }

            var shift = e.Modifiers.HasFlag(AwKeyModifiers.Shift);
            var multi = e.Modifiers.HasFlag(AwKeyModifiers.Meta)
                || e.Modifiers.HasFlag(AwKeyModifiers.Control);
            var wasAlreadySingleSelected = !shift && !multi
                && SelectedPaths.Count == 1
                && SelectedPaths.Contains(clicked.FullPath);
            var suppressSlowRename = wasAlreadySingleSelected && ConsumeImmediateSlowRenameSuppression(clicked);

            if (!shift && !multi && _doubleClickTracker.RegisterClick(clicked.FullPath, local, e.ClickCount))
            {
                CancelSlowRename();
                _dragPending = false;
                _dragStartEntry = null;
                _deferredDeselectOnPointerUp = false;
                SelectedPath = clicked.FullPath;
                _selectionAnchorPath = clicked.FullPath;
                SelectedPaths.Clear();
                SelectedPaths.Add(clicked.FullPath);
                OnSelect?.Invoke(clicked, false);
                NotifySelectionChanged();
                OnOpen?.Invoke(clicked);
                RequestFastRepaint();
                return;
            }

            _dragStartLocal = local;
            _dragStartEntry = clicked;
            _dragPointerId = e.PointerId;

            if (shift && !string.IsNullOrEmpty(_selectionAnchorPath))
            {
                var visible = EnumerateEntrySlots().ToList();
                var anchorIdx = visible.FindIndex(s => string.Equals(s.Entry!.FullPath, _selectionAnchorPath, StringComparison.Ordinal));
                var clickIdx = visible.FindIndex(s => string.Equals(s.Entry!.FullPath, clicked.FullPath, StringComparison.Ordinal));
                if (anchorIdx >= 0 && clickIdx >= 0)
                {
                    if (!multi) SelectedPaths.Clear();
                    var start = Math.Min(anchorIdx, clickIdx);
                    var end = Math.Max(anchorIdx, clickIdx);
                    for (var i = start; i <= end; i++)
                        SelectedPaths.Add(visible[i].Entry!.FullPath);
                    SelectedPath = clicked.FullPath;
                    _dragPending = true;
                    _deferredDeselectOnPointerUp = false;
                    OnSelect?.Invoke(clicked, true);
                    NotifySelectionChanged();
                    RequestFastRepaint();
                    return;
                }
            }

            if (!shift && !multi && SelectedPaths.Count > 1 && SelectedPaths.Contains(clicked.FullPath))
            {
                // Preserve multi-selection so dragging any selected item moves the entire group;
                // collapse to single-select on pointer-up if user clicked without dragging.
                _dragPending = true;
                _deferredDeselectOnPointerUp = true;
                return;
            }

            var isSelectedAfter = true;
            if (multi)
            {
                if (!SelectedPaths.Add(clicked.FullPath))
                {
                    SelectedPaths.Remove(clicked.FullPath);
                    isSelectedAfter = false;
                }
            }
            else
            {
                SelectedPaths.Clear();
                SelectedPaths.Add(clicked.FullPath);
            }
            if (isSelectedAfter)
            {
                SelectedPath = clicked.FullPath;
                _selectionAnchorPath = clicked.FullPath;
            }
            else if (SelectedPaths.Count == 0)
            {
                SelectedPath = null;
                _selectionAnchorPath = null;
            }
            else
            {
                SelectedPath = ResolvePrimarySelectedPath();
                _selectionAnchorPath = clicked.FullPath;
            }
            _dragPending = isSelectedAfter;
            _deferredDeselectOnPointerUp = false;
            OnSelect?.Invoke(clicked, multi);
            NotifySelectionChanged();
            if (!IsBrowseOnly && !IsArchiveView && wasAlreadySingleSelected && !suppressSlowRename && !clicked.IsVirtual)
            {
                var inNameArea = Mode == ViewMode.Grid
                    || (local.X >= nameCol.X && local.X <= nameCol.X + nameCol.Width);
                if (inNameArea)
                    ScheduleSlowRename(clicked);
            }
            RequestFastRepaint();
            return;
        }

        // Empty-space left drag begins marquee rubber-band selection
        var additive = e.Modifiers.HasFlag(AwKeyModifiers.Meta)
            || e.Modifiers.HasFlag(AwKeyModifiers.Control)
            || e.Modifiers.HasFlag(AwKeyModifiers.Shift);
        _dragPending = false;
        _dragStartEntry = null;
        _deferredDeselectOnPointerUp = false;
        _isMarquee = true;
        _marqueeActive = false;
        _marqueePointerId = e.PointerId;
        _marqueeAdditive = additive;
        _marqueeStart = new Point(local.X, local.Y + _scrollY);
        _marqueeCurrent = _marqueeStart;
        _marqueeBaseSelection = additive
            ? new HashSet<string>(SelectedPaths, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        if (IsMounted && e.CurrentTarget != null)
            e.CurrentTarget.SetPointerCapture(e.PointerId);
        if (!additive)
        {
            var hadAny = SelectedPaths.Count > 0 || SelectedPath != null || _selectionAnchorPath != null;
            SelectedPaths.Clear();
            SelectedPath = null;
            _selectionAnchorPath = null;
            if (hadAny) NotifySelectionChanged();
        }
        RequestFastRepaint();
    }

    private void HandlePointerUp(PointerEvent e)
    {
        var local = ToLocal(e);
        if (VerticalScrollBar.HandlePointerUp(e, local, _lastWidth, _lastHeight, TopInset, 0f, _scrollY, _contentHeight))
            return;

        if (IsMounted && e.CurrentTarget != null && e.CurrentTarget.HasPointerCapture(e.PointerId))
            e.CurrentTarget.ReleasePointerCapture(e.PointerId);

        var needsRepaint = false;
        if (_deferredDeselectOnPointerUp && _dragStartEntry is { } entry)
        {
            SelectedPath = entry.FullPath;
            _selectionAnchorPath = entry.FullPath;
            SelectedPaths.Clear();
            SelectedPaths.Add(entry.FullPath);
            OnSelect?.Invoke(entry, false);
            NotifySelectionChanged();
            needsRepaint = true;
        }

        _dragPending = false;
        _dragStartEntry = null;
        _deferredDeselectOnPointerUp = false;

        if (_isMarquee && e.PointerId == _marqueePointerId)
        {
            _isMarquee = false;
            _marqueeActive = false;
            _marqueeBaseSelection.Clear();
            needsRepaint = true;
        }

        if (needsRepaint)
            RequestFastRepaint();
    }

    private void HandlePointerCancel(PointerEvent e)
    {
        if (VerticalScrollBar.HandlePointerCancel(e))
            return;

        if (IsMounted && e.CurrentTarget != null && e.CurrentTarget.HasPointerCapture(e.PointerId))
            e.CurrentTarget.ReleasePointerCapture(e.PointerId);

        _dragPending = false;
        _dragStartEntry = null;
        _deferredDeselectOnPointerUp = false;
        if (_isMarquee && e.PointerId == _marqueePointerId)
        {
            _isMarquee = false;
            _marqueeActive = false;
            _marqueeBaseSelection.Clear();
            RequestFastRepaint();
        }
    }

    private void SetScrollOffsetFromBar(float nextScrollY)
    {
        var maxScroll = Math.Max(0f, _contentHeight - _lastHeight);
        var clamped = Math.Clamp(nextScrollY, 0f, maxScroll);
        if (Math.Abs(clamped - _scrollY) > 0.1f)
        {
            _scrollY = clamped;
            MarkScrollActive();
            ScheduleVisibleUpdate(forceDuringScroll: false);
            RequestFastRepaint();
        }
    }

    private void HandleDoubleClick(PointerEvent e)
    {
        CancelSlowRename();
        EnsureLayout(_lastWidth);
        var local = ToLocal(e);
        if (VerticalScrollBar.IsPointInTrack(local, _lastWidth, _lastHeight, TopInset, 0f, _scrollY, _contentHeight))
            return;
        var slotIdx = HitTestSlot(local);
        if (slotIdx < 0 || slotIdx >= SlotCount) return;
        var slot = GetSlot(slotIdx);
        if (slot.IsGroupHeader || slot.Entry is not { } entry) return;
        if (Mode == ViewMode.Tree && CanExpandTreeEntry(entry))
        {
            var nameCol = FindNameColumn(GetColumnLayoutCached(_lastWidth));
            var hitMinX = nameCol.X + slot.TreeDepth * TreeIndentStep - 2f;
            var hitMaxX = nameCol.X + slot.TreeDepth * TreeIndentStep + TreeDisclosureSlotWidth;
            if (local.X >= hitMinX && local.X <= hitMaxX) return;
        }
        InvokeOpenDebouncedFromDoubleClick(entry, local);
    }

    private void InvokeOpenDebounced(FileSystemEntry entry)
    {
        if (OnOpen == null) return;
        if (_doubleClickTracker.TryClaimOpen(entry.FullPath))
            OnOpen(entry);
    }

    private void InvokeOpenDebouncedFromDoubleClick(FileSystemEntry entry, Point local)
    {
        if (OnOpen == null) return;
        if (_doubleClickTracker.TryClaimOpenFromDoubleClick(entry.FullPath, local))
            OnOpen(entry);
    }

    private List<string> BuildDragPaths(FileSystemEntry primary)
    {
        if (SelectedPaths.Count <= 1 || !SelectedPaths.Contains(primary.FullPath))
            return [primary.FullPath];

        var result = new List<string>(SelectedPaths.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < SlotCount; i++)
        {
            var e = GetSlot(i).Entry;
            if (e != null && SelectedPaths.Contains(e.FullPath) && seen.Add(e.FullPath))
                result.Add(e.FullPath);
        }
        foreach (var p in SelectedPaths)
        {
            if (seen.Add(p)) result.Add(p);
        }
        return result;
    }

    private void HandleDragEnter(DragEvent e)
    {
        e.PreventDefault();
        e.StopPropagation();
        if (IsBrowseOnly)
        {
            RejectBrowseOnlyDrop(e);
            return;
        }
        UpdateDragOverState(e);
    }

    private void HandleDragOver(DragEvent e)
    {
        e.PreventDefault();
        e.StopPropagation();
        if (IsBrowseOnly)
        {
            RejectBrowseOnlyDrop(e);
            return;
        }
        UpdateDragOverState(e);
    }

    private void HandleDragLeave(DragEvent _)
    {
        if (_dragOverPath != null)
        {
            _dragOverPath = null;
            RequestFastRepaint();
        }
    }

    private void HandleDrop(DragEvent e)
    {
        e.PreventDefault();
        e.StopPropagation();
        if (IsBrowseOnly)
        {
            RejectBrowseOnlyDrop(e);
            return;
        }

        var (targetDir, _) = ResolveDropTarget(e);
        var effect = EvaluateDropEffect(e, targetDir, out var paths);
        var hadHighlight = _dragOverPath != null;
        _dragOverPath = null;

        if (effect != AwDragDropEffects.None && !string.IsNullOrWhiteSpace(targetDir) && paths.Count > 0)
        {
            var forceCopy = effect == AwDragDropEffects.Copy;
            e.Effect = effect;
            if (OnDropFiles != null)
                OnDropFiles(paths, targetDir, forceCopy);
            else
                FileDragService.DispatchFileDrop(paths, targetDir, forceCopy);
        }
        else
        {
            e.Effect = AwDragDropEffects.None;
        }

        if (hadHighlight)
            RequestFastRepaint();
    }

    private void RejectBrowseOnlyDrop(DragEvent e)
    {
        e.Effect = AwDragDropEffects.None;
        if (_dragOverPath != null)
        {
            _dragOverPath = null;
            RequestFastRepaint();
        }
    }

    private void UpdateDragOverState(DragEvent e)
    {
        var (targetDir, highlightPath) = ResolveDropTarget(e);
        var effect = EvaluateDropEffect(e, targetDir, out _);
        e.Effect = effect;
        var nextHighlight = effect != AwDragDropEffects.None ? highlightPath : null;
        if (!string.Equals(_dragOverPath, nextHighlight, StringComparison.Ordinal))
        {
            _dragOverPath = nextHighlight;
            RequestFastRepaint();
        }
    }

    private (string? TargetDir, string? HighlightPath) ResolveDropTarget(DragEvent e)
    {
        EnsureLayout(_lastWidth);
        var local = ToLocal(e);
        var slotIdx = HitTestSlot(local);
        if (slotIdx >= 0 && slotIdx < SlotCount && !GetSlot(slotIdx).IsGroupHeader
            && GetSlot(slotIdx).Entry is { IsDirectory: true, IsApplication: false } dirEntry)
        {
            return (dirEntry.FullPath, dirEntry.FullPath);
        }
        return (CurrentDirectoryPath, null);
    }

    private static AwDragDropEffects EvaluateDropEffect(
        DragEvent e,
        string? targetDir,
        out IReadOnlyList<string> paths)
    {
        paths = FileDragService.ExtractPaths(e.Data);
        if (paths.Count == 0 || string.IsNullOrWhiteSpace(targetDir))
            return AwDragDropEffects.None;

        var crossVolume = !FileDropPolicy.AreSameVolume(paths[0], targetDir);
        return FileDropPolicy.GetEffect(
            paths,
            targetDir,
            e.AllowedEffects,
            e.Modifiers,
            forceCopyCrossVolume: crossVolume);
    }

    private void ApplyMarqueeSelection()
    {
        var rect = GetNormalizedRect(_marqueeStart, _marqueeCurrent);
        var previousCount = SelectedPaths.Count;
        var previousSnapshot = (OnSelectionChanged != null || OnSelectionChangedWithAnchor != null)
            ? new HashSet<string>(SelectedPaths, StringComparer.Ordinal)
            : null;

        SelectedPaths.Clear();
        if (_marqueeAdditive)
        {
            foreach (var p in _marqueeBaseSelection)
                SelectedPaths.Add(p);
        }

        // In List/Tree mode, dragging wholly outside the content row right boundary selects nothing (matching Avalonia).
        var isGrid = Mode == ViewMode.Grid;
        var listRowRight = isGrid ? _lastWidth : ComputeListRowRight(_lastWidth, GetColumnLayoutCached(_lastWidth));
        var validX = isGrid || (rect.Right > 0f && rect.Left < listRowRight);

        FileSystemEntry? lastHit = null;
        if (validX)
        {
            for (var i = 0; i < SlotCount; i++)
            {
                var slot = GetSlot(i);
                if (slot.IsGroupHeader || slot.Entry == null) continue;
                var b = slot.Bounds;
                var centerX = b.X + b.Width * 0.5f;
                var centerY = b.Y + b.Height * 0.5f;
                var hit = centerY >= rect.Top && centerY <= rect.Bottom
                    && (!isGrid || (centerX >= rect.Left && centerX <= rect.Right));
                if (hit)
                {
                    SelectedPaths.Add(slot.Entry.FullPath);
                    lastHit = slot.Entry;
                }
            }
        }

        if (lastHit != null)
        {
            SelectedPath = lastHit.FullPath;
            _selectionAnchorPath ??= lastHit.FullPath;
            OnSelect?.Invoke(lastHit, true);
        }
        else if (SelectedPaths.Count == 0)
        {
            SelectedPath = null;
            _selectionAnchorPath = null;
        }

        if (previousSnapshot != null && (SelectedPaths.Count != previousCount || !previousSnapshot.SetEquals(SelectedPaths)))
            NotifySelectionChanged();
    }

    private void NotifySelectionChanged()
    {
        var withAnchor = OnSelectionChangedWithAnchor;
        var cb = OnSelectionChanged;
        if (withAnchor == null && cb == null) return;
        if (SelectedPaths.Count == 0)
        {
            if (withAnchor != null) withAnchor([], _selectionAnchorPath);
            else cb!([]);
            return;
        }

        var result = new List<FileSystemEntry>(SelectedPaths.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < SlotCount; i++)
        {
            var entry = GetSlot(i).Entry;
            if (entry != null && SelectedPaths.Contains(entry.FullPath) && seen.Add(entry.FullPath))
                result.Add(entry);
        }
        if (result.Count < SelectedPaths.Count)
        {
            for (var i = 0; i < Entries.Count; i++)
            {
                var entry = Entries[i];
                if (SelectedPaths.Contains(entry.FullPath) && seen.Add(entry.FullPath))
                    result.Add(entry);
            }
        }
        if (withAnchor != null) withAnchor(result, _selectionAnchorPath);
        else cb!(result);
    }

    internal FileSystemEntry? FindValidEntryByPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || Entries.Count == 0)
            return null;
        for (var i = 0; i < Entries.Count; i++)
        {
            if (string.Equals(Entries[i].FullPath, path, StringComparison.Ordinal))
                return Entries[i];
        }
        if (Mode == ViewMode.Tree && _expandedTreePaths.Count > 0)
        {
            foreach (var children in _treeChildrenCache.Values)
            {
                for (var i = 0; i < children.Count; i++)
                {
                    if (string.Equals(children[i].FullPath, path, StringComparison.Ordinal))
                        return children[i];
                }
            }
        }
        return null;
    }

    private void SanitizeSelectionAnchor()
    {
        if (Entries.Count == 0 || (SelectedPaths.Count == 0 && string.IsNullOrEmpty(SelectedPath)))
        {
            _selectionAnchorPath = null;
            return;
        }
        if (_selectionAnchorPath != null && FindValidEntryByPath(_selectionAnchorPath) == null)
            _selectionAnchorPath = null;
    }

    private string? ResolvePrimarySelectedPath()
    {
        if (SelectedPaths.Count == 0)
            return null;
        for (var i = SlotCount - 1; i >= 0; i--)
        {
            var entry = GetSlot(i).Entry;
            if (!GetSlot(i).IsGroupHeader && entry != null && SelectedPaths.Contains(entry.FullPath))
                return entry.FullPath;
        }
        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            if (SelectedPaths.Contains(Entries[i].FullPath))
                return Entries[i].FullPath;
        }
        return SelectedPaths.FirstOrDefault();
    }

    private FileSystemEntry? FindEntryByPath(string path)
    {
        for (var i = 0; i < Entries.Count; i++)
            if (string.Equals(Entries[i].FullPath, path, StringComparison.Ordinal))
                return Entries[i];
        for (var i = 0; i < SlotCount; i++)
            if (!GetSlot(i).IsGroupHeader && string.Equals(GetSlot(i).Entry?.FullPath, path, StringComparison.Ordinal))
                return GetSlot(i).Entry;
        return null;
    }

    private void HandleKeyDown(KeyEvent ke)
    {
        if (ke.Key == "Escape")
        {
            if (_editingEntry != null)
            {
                CancelInlineRename();
                ke.PreventDefault();
                ke.StopPropagation();
                return;
            }
            var hadState = _dragPending || _dragOverPath != null || _isMarquee || FileDragService.IsInternalDragActive;
            FileDragService.CancelActiveDrag();
            _dragPending = false;
            _dragStartEntry = null;
            _deferredDeselectOnPointerUp = false;
            _dragOverPath = null;
            _isMarquee = false;
            _marqueeActive = false;
            _marqueeBaseSelection.Clear();
            if (hadState)
            {
                ke.PreventDefault();
                ke.StopPropagation();
                RequestFastRepaint();
            }
            return;
        }

        // Never trigger Space/F2/type-ahead/navigation while inline rename is active.
        if (_editingEntry != null) return;
        CancelSlowRename();
        if (Entries.Count == 0) return;

        EnsureLayout(_lastWidth);

        var visibleSlots = EnumerateEntrySlots().ToList();
        if (ke.HasPrimaryModifier && string.Equals(ke.Key, "a", StringComparison.OrdinalIgnoreCase))
        {
            SelectedPaths.Clear();
            if (visibleSlots.Count > 0)
            {
                foreach (var s in visibleSlots) SelectedPaths.Add(s.Entry!.FullPath);
                if (SelectedPath == null) SelectedPath = visibleSlots[0].Entry!.FullPath;
            }
            else
            {
                foreach (var e in Entries) SelectedPaths.Add(e.FullPath);
                if (Entries.Count > 0 && SelectedPath == null) SelectedPath = Entries[0].FullPath;
            }
            _selectionAnchorPath ??= SelectedPath;
            NotifySelectionChanged();
            ke.PreventDefault();
            ke.StopPropagation();
            RequestFastRepaint();
            return;
        }

        if (visibleSlots.Count == 0) return;
        var curVisibleIdx = visibleSlots.FindIndex(s => string.Equals(s.Entry!.FullPath, SelectedPath, StringComparison.Ordinal));
        var curEntry = curVisibleIdx >= 0
            ? visibleSlots[curVisibleIdx].Entry
            : (SelectedPath != null ? FindEntryByPath(SelectedPath) : null);

        if (FileDragService.IsSpaceKey(ke))
        {
            if (curEntry != null)
            {
                OnPreview?.Invoke(curEntry);
                ke.PreventDefault();
                ke.StopPropagation();
            }
            return;
        }

        if (string.Equals(ke.Key, "F2", StringComparison.OrdinalIgnoreCase))
        {
            if (IsBrowseOnly || IsArchiveView)
            {
                ke.PreventDefault();
                ke.StopPropagation();
                return;
            }
            if (CanExplicitlyRenameEntry(curEntry))
            {
                if (OnRename != null) OnRename(curEntry!);
                else BeginInlineRename(curEntry!);
                ke.PreventDefault();
                ke.StopPropagation();
            }
            return;
        }

        if (IsBrowseOnly && (ke.Key is "Delete" or "Backspace"
            || (ke.HasPrimaryModifier && (string.Equals(ke.Key, "x", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ke.Key, "v", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ke.Key, "n", StringComparison.OrdinalIgnoreCase)))))
        {
            ke.PreventDefault();
            ke.StopPropagation();
            return;
        }

        if (Mode == ViewMode.Tree && curEntry != null && curVisibleIdx >= 0)
        {
            var curSlot = visibleSlots[curVisibleIdx];
            if (ke.Key == "ArrowRight")
            {
                if (CanExpandTreeEntry(curEntry))
                {
                    if (!curSlot.IsTreeExpanded)
                    {
                        ToggleTreeExpand(curEntry.FullPath);
                        ke.PreventDefault();
                        ke.StopPropagation();
                        return;
                    }
                    if (curVisibleIdx + 1 < visibleSlots.Count && visibleSlots[curVisibleIdx + 1].TreeDepth == curSlot.TreeDepth + 1)
                    {
                        var child = visibleSlots[curVisibleIdx + 1];
                        SelectSingle(child.Entry!, child.Bounds, fromKeyboard: true);
                        ke.PreventDefault();
                        ke.StopPropagation();
                        return;
                    }
                }
                return;
            }
            if (ke.Key == "ArrowLeft")
            {
                if (CanExpandTreeEntry(curEntry) && curSlot.IsTreeExpanded)
                {
                    ToggleTreeExpand(curEntry.FullPath);
                    ke.PreventDefault();
                    ke.StopPropagation();
                    return;
                }
                if (_treeParentMap.TryGetValue(curEntry.FullPath, out var parentPath))
                {
                    var parentIdx = visibleSlots.FindIndex(s => string.Equals(s.Entry!.FullPath, parentPath, StringComparison.Ordinal));
                    if (parentIdx >= 0)
                    {
                        var parent = visibleSlots[parentIdx];
                        SelectSingle(parent.Entry!, parent.Bounds, fromKeyboard: true);
                        ke.PreventDefault();
                        ke.StopPropagation();
                        return;
                    }
                }
                return;
            }
        }

        var step = 0;
        if (ke.Key == "ArrowDown") step = Mode == ViewMode.Grid ? GetGridColumnStep(curVisibleIdx, visibleSlots) : 1;
        else if (ke.Key == "ArrowUp") step = Mode == ViewMode.Grid ? -GetGridColumnStep(curVisibleIdx, visibleSlots) : -1;
        else if (ke.Key == "ArrowRight" && Mode == ViewMode.Grid) step = 1;
        else if (ke.Key == "ArrowLeft" && Mode == ViewMode.Grid) step = -1;
        else if (ke.Key == "Home") step = -visibleSlots.Count;
        else if (ke.Key == "End") step = visibleSlots.Count;
        else if (ke.Key == "Enter" && curEntry != null)
        {
            InvokeOpenDebounced(curEntry);
            ke.PreventDefault();
            ke.StopPropagation();
            return;
        }

        if (step != 0)
        {
            var nextIdx = curVisibleIdx < 0 ? 0 : Math.Clamp(curVisibleIdx + step, 0, visibleSlots.Count - 1);
            var targetSlot = visibleSlots[nextIdx];
            SelectSingle(targetSlot.Entry!, targetSlot.Bounds, fromKeyboard: true);
            ke.PreventDefault();
            ke.StopPropagation();
            return;
        }

        // Type-ahead alphanumeric jump with 800ms buffer reset
        if (!ke.HasPrimaryModifier && !ke.Modifiers.HasFlag(AwKeyModifiers.Alt))
        {
            var ch = ExtractTypeAheadChar(ke);
            if (ch != '\0')
            {
                var now = Environment.TickCount64;
                if (now - _lastTypeAheadMs > TypeAheadResetMs)
                    _typeAheadBuffer = string.Empty;
                _lastTypeAheadMs = now;
                _typeAheadBuffer += ch;

                var start = curVisibleIdx < 0 ? 0 : (curVisibleIdx + 1) % visibleSlots.Count;
                for (var offset = 0; offset < visibleSlots.Count; offset++)
                {
                    var idx = (start + offset) % visibleSlots.Count;
                    var candidate = visibleSlots[idx];
                    if (candidate.Entry!.Name.StartsWith(_typeAheadBuffer, StringComparison.OrdinalIgnoreCase))
                    {
                        SelectSingle(candidate.Entry, candidate.Bounds, fromKeyboard: true);
                        return;
                    }
                }
            }
        }
    }

    private int GetGridColumnStep(int curVisibleIdx, List<LayoutSlot> visibleSlots)
    {
        if (Mode == ViewMode.Grid && GridLayout == GridLayoutMode.Waterfall)
        {
            if (curVisibleIdx < 0 || curVisibleIdx >= visibleSlots.Count) return 1;
            var curRect = visibleSlots[curVisibleIdx].Bounds;
            var centerX = curRect.X + curRect.Width * 0.5f;
            var rowY = curRect.Top;
            var bestIdx = curVisibleIdx;
            var bestDist = float.MaxValue;
            // Find next slot below (positive step) or estimate average row width
            for (var i = curVisibleIdx + 1; i < visibleSlots.Count; i++)
            {
                var b = visibleSlots[i].Bounds;
                if (b.Top <= rowY + 1f) continue;
                var nextRowY = b.Top;
                for (var j = i; j < visibleSlots.Count && MathF.Abs(visibleSlots[j].Bounds.Top - nextRowY) < 1f; j++)
                {
                    var d = MathF.Abs((visibleSlots[j].Bounds.X + visibleSlots[j].Bounds.Width * 0.5f) - centerX);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        bestIdx = j;
                    }
                }
                return Math.Max(1, bestIdx - curVisibleIdx);
            }
            return 1;
        }

        var gap = GridLayout == GridLayoutMode.CompactCard ? GetCardGap(Density) : 0f;
        var m = GetGridMetrics();
        if (GridLayout == GridLayoutMode.CompactCard)
        {
            var innerW = Math.Max(1f, _lastWidth - CardSidePadding * 2f);
            var edge = Math.Min(innerW, Math.Max(24f, _thumbnailZoomSize));
            return Math.Max(1, (int)MathF.Floor((innerW + gap) / (edge + gap)));
        }
        return Math.Max(1, (int)MathF.Floor(MathF.Max(m.CellW, _lastWidth - 16f) / m.CellW));
    }

    private static char ExtractTypeAheadChar(KeyEvent ke)
    {
        if (!string.IsNullOrEmpty(ke.Text) && ke.Text.Length == 1)
        {
            var c = ke.Text[0];
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
                return c;
        }
        if (ke.Key.Length == 1)
        {
            var c = ke.Key[0];
            if (char.IsLetterOrDigit(c)) return c;
        }
        return '\0';
    }

    private void SelectSingle(FileSystemEntry entry, Rect slotBounds, bool fromKeyboard = false)
    {
        SelectedPath = entry.FullPath;
        _selectionAnchorPath = entry.FullPath;
        if (fromKeyboard)
            KeyboardFocusPath = entry.FullPath;
        SelectedPaths.Clear();
        SelectedPaths.Add(entry.FullPath);
        OnSelect?.Invoke(entry, false);
        NotifySelectionChanged();
        EnsureRectVisible(slotBounds);
        RequestFastRepaint();
    }

    private void EnsureRectVisible(Rect bounds)
    {
        var minY = _scrollY + TopInset;
        if (bounds.Top < minY)
            _scrollY = Math.Max(0f, bounds.Top - TopInset - 6f);
        else if (bounds.Bottom > _scrollY + _lastHeight)
            _scrollY = Math.Max(0f, bounds.Bottom - _lastHeight + 6f);
    }

    // ------------------------------------------------------------------
    // Scroll anchor API (1:1 FileListScrollAnchor)
    // ------------------------------------------------------------------

    internal float BenchScrollY => _scrollY;
    internal float BenchMaxScrollY { get { EnsureLayout(_lastWidth); return Math.Max(0f, _contentHeight - _lastHeight); } }
    internal float BenchViewportHeight => _lastHeight;
    internal int BenchSlotCount => SlotCount;

    internal void BenchSetScrollY(float y)
    {
        EnsureLayout(_lastWidth);
        var maxScroll = Math.Max(0f, _contentHeight - _lastHeight);
        _scrollY = Math.Clamp(y, 0f, maxScroll);
        MarkScrollActive();
        ScheduleVisibleUpdate(forceDuringScroll: false);
        RequestFastRepaint();
    }

    public (FileListScrollAnchor? Anchor, double Offset) CaptureScrollAnchor()
    {
        EnsureLayout(_lastWidth);
        var minVisibleY = _scrollY + TopInset;
        for (var i = 0; i < SlotCount; i++)
        {
            var slot = GetSlot(i);
            if (slot.IsGroupHeader || slot.Entry == null) continue;
            if (slot.Bounds.Bottom > minVisibleY)
            {
                var viewportY = slot.Bounds.Top - _scrollY;
                return (new FileListScrollAnchor(slot.Entry.FullPath, viewportY, _scrollY), _scrollY);
            }
        }
        return (null, _scrollY);
    }

    public void RestoreScrollAnchor(FileListScrollAnchor? anchor, double offset)
    {
        EnsureLayout(_lastWidth);
        var target = (float)(double.IsFinite(offset) ? offset : 0d);
        if (anchor != null && !string.IsNullOrEmpty(anchor.ItemPath))
        {
            var matched = false;
            for (var i = 0; i < SlotCount; i++)
            {
                var slot = GetSlot(i);
                if (slot.IsGroupHeader || slot.Entry == null) continue;
                if (string.Equals(slot.Entry.FullPath, anchor.ItemPath, StringComparison.Ordinal))
                {
                    target = (float)(slot.Bounds.Top - anchor.ItemViewportY);
                    matched = true;
                    break;
                }
            }
            if (!matched && double.IsFinite(anchor.AbsoluteOffsetFallback))
                target = (float)anchor.AbsoluteOffsetFallback;
        }
        _scrollY = _lastHeight > 0f
            ? Math.Clamp(target, 0f, Math.Max(0f, _contentHeight - _lastHeight))
            : Math.Max(0f, target);
        if (IsMounted) RequestFastRepaint();
    }

    // ------------------------------------------------------------------
    // Grouping (reuses SortFilterViewModel snapshot processor 1:1)
    // ------------------------------------------------------------------

    internal static List<(string Name, int Count, List<FileSystemEntry> Items)> BuildGroupSections(
        IReadOnlyList<FileSystemEntry> entries,
        GroupField groupField,
        SortPriority priority = SortPriority.Files,
        DateTime? filterDate = null)
    {
        if (groupField == GroupField.None || entries.Count == 0)
            return [];

        var query = new FileListQuery(
            SortField.Name,
            SortAscending: true,
            GroupField: groupField,
            HideSystemFiles: false,
            HideDotFiles: false,
            HideDotFolders: false)
        {
            SortPriority = priority,
            FilterDate = (filterDate ?? DateTime.Today).Date
        };
        var processor = SortFilterViewModel.CreateSnapshotProcessor(query);
        var snapshots = processor.BuildSnapshotGroups(entries);
        var result = new List<(string Name, int Count, List<FileSystemEntry> Items)>(snapshots.Count);
        for (var i = 0; i < snapshots.Count; i++)
        {
            var group = snapshots[i];
            var items = group.Entries is List<FileSystemEntry> list
                ? list
                : new List<FileSystemEntry>(group.Entries);
            result.Add((group.Name, items.Count, items));
        }
        return result;
    }

    // ------------------------------------------------------------------
    // Layout geometry (List / Tree / Standard Grid / CompactCard / Waterfall)
    // ------------------------------------------------------------------

    private static float GetCardGap(global::MacExplorer.AwAUI.Controls.GridDensity density) => density switch
    {
        global::MacExplorer.AwAUI.Controls.GridDensity.Compact => 4f,
        global::MacExplorer.AwAUI.Controls.GridDensity.Comfortable => 8f,
        _ => 0f
    };

    private float GetCardCornerRadius()
        => Density == global::MacExplorer.AwAUI.Controls.GridDensity.UltraCompact ? 5f : 8f;

    private float MeasureStandardGridTwoLineHeight()
    {
        var engine = _textLayoutCacheEngine ?? _styledTextCacheEngine;
        if (engine != null)
        {
            if (ReferenceEquals(_standardGridTwoLineEngine, engine) && _standardGridTwoLineH > 1f)
                return _standardGridTwoLineH;
            var style = new ParagraphStyle
            {
                TextAlign = TextAlign.Left,
                MaxLines = 2,
                WhiteSpace = WhiteSpace.PreWrap,
                TextStyle = new TextStyle
                {
                    FontSize = StandardGridFontSize,
                    FontWeight = AwFontWeight.Normal,
                    Color = Color.FromRgb(0, 0, 0)
                }
            };
            var layout = engine.CreateLayout("Ag\nAg", style, 200f);
            if (layout.Height > 1f)
            {
                _standardGridTwoLineEngine = engine;
                _standardGridTwoLineH = MathF.Ceiling(layout.Height);
                return _standardGridTwoLineH;
            }
        }
        return StandardGridTwoLineNameHeight;
    }

    private bool HasVirtualEntries()
    {
        var count = Entries.Count;
        if (count == 0) return false;
        if (Entries[0].IsVirtual) return true;
        if (count > 512) return false;
        for (var i = 1; i < count; i++)
        {
            if (Entries[i].IsVirtual) return true;
        }
        return false;
    }

    internal float StandardGridCellHeightForTest => GetGridMetrics().CellH;

    private (float CellW, float CellH, float IconSize, float Pad) GetGridMetrics()
    {
        var zoom = Math.Clamp(_thumbnailZoomSize, 32, 280);
        if (GridLayout == GridLayoutMode.CompactCard)
        {
            var gap = GetCardGap(Density);
            var innerW = Math.Max(1f, _lastWidth - CardSidePadding * 2f);
            var edge = Math.Min(innerW, Math.Max(24f, zoom));
            var cols = Math.Max(1, (int)MathF.Floor((innerW + gap) / (edge + gap)));
            var tileW = (innerW - gap * (cols - 1)) / cols;
            return (tileW, tileW, tileW, CardSidePadding);
        }

        // Exact 1:1 legacy Standard Grid (Controls/FastFileList.cs:637-640 & FastFileListLayout.cs:111):
        // CellWidth = GridIconSize + 64, CellHeight = GridIconSize + 50 + twoLineNameHeight (+ VirtualCountText line when virtual).
        var nameHeight = MeasureStandardGridTwoLineHeight();
        var virtualCountH = HasVirtualEntries() ? StandardGridVirtualCountExtraHeight : 0f;
        return (zoom + StandardGridCellExtraWidth, zoom + StandardGridCellExtraHeight + nameHeight + virtualCountH, zoom, 0f);
    }

    private void EnsureLayout(float width)
    {
        width = Math.Max(120f, width);
        var today = DateTime.Today;
        var hasGroups = Groups is { Count: > 0 } || GroupSelector != null || GroupField != GroupField.None;
        var hasVirtualRows = Mode == ViewMode.Grid && !IsCardGrid && HasVirtualEntries();
        var firstEntry = Entries.Count > 0 ? Entries[0] : null;
        var lastEntry = Entries.Count > 0 ? Entries[^1] : null;
        var firstPath = firstEntry?.FullPath;
        var lastPath = lastEntry?.FullPath;

        var standardTwoLineH = Mode == ViewMode.Grid && !IsCardGrid ? MeasureStandardGridTwoLineHeight() : 0f;

        if (ReferenceEquals(_layoutEntries, Entries)
            && _layoutEntriesDataVersion == _entriesDataVersion
            && ReferenceEquals(_layoutFirstEntry, firstEntry)
            && ReferenceEquals(_layoutLastEntry, lastEntry)
            && _layoutCount == Entries.Count
            && _layoutFirstPath == firstPath
            && _layoutLastPath == lastPath
            && _layoutMode == Mode
            && _layoutGridMode == GridLayout
            && _layoutDensity == Density
            && _layoutZoomSize == _thumbnailZoomSize
            && Math.Abs(_layoutTopInset - TopInset) < 0.5f
            && Math.Abs(_layoutWidth - width) < 0.5f
            && Math.Abs(_layoutStandardTwoLineH - standardTwoLineH) < 0.5f
            && _layoutHasGroups == hasGroups
            && _layoutHasVirtualRows == hasVirtualRows
            && _layoutGroupField == GroupField
            && _layoutSortPriority == SortPriority
            && _layoutFilterDate == today
            && GroupsEquivalent(_layoutGroups, Groups)
            && ReferenceEquals(_layoutGroupSelector, GroupSelector)
            && _layoutTreeVersion == _treeVersion
            && _layoutAspectVersion == _thumbAspectVersion
            && _layoutColumnsVersion == _cachedColumnsVersion)
        {
            return;
        }

        _layoutEntries = Entries;
        _layoutEntriesDataVersion = _entriesDataVersion;
        _layoutFirstEntry = firstEntry;
        _layoutLastEntry = lastEntry;
        _layoutCount = Entries.Count;
        _layoutFirstPath = firstPath;
        _layoutLastPath = lastPath;
        _layoutMode = Mode;
        _layoutGridMode = GridLayout;
        _layoutDensity = Density;
        _layoutZoomSize = _thumbnailZoomSize;
        _layoutTopInset = TopInset;
        _layoutWidth = width;
        _layoutStandardTwoLineH = standardTwoLineH;
        _layoutHasGroups = hasGroups;
        _layoutHasVirtualRows = hasVirtualRows;
        _layoutGroupField = GroupField;
        _layoutSortPriority = SortPriority;
        _layoutFilterDate = today;
        _layoutGroups = Groups;
        _layoutGroupSelector = GroupSelector;
        _layoutTreeVersion = _treeVersion;
        _layoutAspectVersion = _thumbAspectVersion;
        _layoutColumnsVersion = _cachedColumnsVersion;

        _slots.Clear();
        _treeParentMap.Clear();
        _maxSlotHeight = RowHeight;
        if (Entries.Count == 0)
        {
            _useSectionLayout = Mode != ViewMode.Tree;
            _sectionEntries = Entries;
            _cachedSectionSpecs = null;
            _sectionLayout.Build(0, null, Mode == ViewMode.Grid, GridLayout, Density, width, TopInset, width, 120f, RowHeight);
            _contentHeight = TopInset;
            return;
        }

        if (Mode != ViewMode.Tree)
        {
            _useSectionLayout = true;
            FastFileListLayout.SectionSpec[]? specs = null;
            if (hasGroups)
            {
                var groups = BuildGroups(today);
                specs = new FastFileListLayout.SectionSpec[groups.Count];
                var flattened = new List<FileSystemEntry>(Entries.Count);
                for (var gi = 0; gi < groups.Count; gi++)
                {
                    var g = groups[gi];
                    specs[gi] = new FastFileListLayout.SectionSpec(g.Key, g.Items.Count, g.DisplayCount);
                    for (var i = 0; i < g.Items.Count; i++)
                        flattened.Add(g.Items[i].Entry);
                }
                _sectionEntries = flattened;
            }
            else
            {
                // Zero-copy ungrouped fast path (exact mirror of legacy FastFileListLayout).
                _sectionEntries = Entries;
            }
            _cachedSectionSpecs = specs;

            var listRowW = Mode == ViewMode.Grid ? width : ComputeListRowRight(width, GetColumnLayoutCached(width));
            var isGrid = Mode == ViewMode.Grid;
            float cellW = 120f, itemH = RowHeight;
            if (isGrid)
            {
                if (GridLayout is GridLayoutMode.CompactCard or GridLayoutMode.Waterfall)
                {
                    var edge = Math.Min(Math.Max(1f, width - CardSidePadding * 2f), Math.Max(24f, _thumbnailZoomSize));
                    cellW = edge;
                    itemH = edge;
                }
                else
                {
                    var m = GetGridMetrics();
                    cellW = m.CellW;
                    itemH = m.CellH;
                }
            }

            _sectionLayout.Build(
                _sectionEntries.Count,
                specs,
                isGrid,
                GridLayout,
                Density,
                width,
                TopInset,
                listRowW,
                cellW,
                itemH,
                GroupHeaderHeight,
                GridLayout == GridLayoutMode.Waterfall ? idx => GetWaterfallAspectRatio(_sectionEntries[idx]) : null);

            _contentHeight = _sectionLayout.Height;
            _maxSlotHeight = _sectionLayout.MaxItemHeight;
            return;
        }

        _useSectionLayout = false;
        _sectionEntries = [];
        _cachedSectionSpecs = null;
        var treeGroups = BuildGroups(today);
        var y = TopInset;
        var globalRowIdx = 0;

        {
            var listRowWidth = ComputeListRowRight(width, GetColumnLayoutCached(width));
            foreach (var g in treeGroups)
            {
                if (g.Key != null)
                {
                    _slots.Add(new LayoutSlot(
                        new Rect(0f, y, width, GroupHeaderHeight),
                        true, g.Key, g.Key, g.Items.Count, false, -1, null, 0, false, 0, 0, g.DisplayCount));
                    y += GroupHeaderHeight;
                }

                var ancestors = new HashSet<string>(StringComparer.Ordinal);
                var rowInGroup = 0;
                for (var i = 0; i < g.Items.Count; i++)
                {
                    var (entryIdx, entry) = g.Items[i];
                    AppendTreeSlots(entry, entryIdx, g.Key, 0, ref y, listRowWidth, ancestors, ref rowInGroup, ref globalRowIdx);
                }
            }
            _contentHeight = y + 8f;
        }

        var maxH = RowHeight;
        for (var i = 0; i < _slots.Count; i++)
        {
            var h = _slots[i].Bounds.Height;
            if (h > maxH) maxH = h;
        }
        _maxSlotHeight = maxH;
    }

    private void AppendTreeSlots(
        FileSystemEntry entry,
        int entryIdx,
        string? groupKey,
        int depth,
        ref float y,
        float width,
        HashSet<string> ancestors,
        ref int rowInGroup,
        ref int globalRowIdx)
    {
        var expandable = CanExpandTreeEntry(entry);
        var isExpanded = expandable && _expandedTreePaths.Contains(entry.FullPath);
        _slots.Add(new LayoutSlot(
            new Rect(0f, y, width, RowHeight),
            false, groupKey, null, 0, false, entryIdx, entry, depth, isExpanded, rowInGroup++, globalRowIdx++));
        y += RowHeight;

        if (!isExpanded) return;
        if (!ancestors.Add(entry.FullPath)) return;
        try
        {
            if (_treeChildrenCache.TryGetValue(entry.FullPath, out var children))
            {
                for (var i = 0; i < children.Count; i++)
                {
                    var child = children[i];
                    _treeParentMap[child.FullPath] = entry.FullPath;
                    AppendTreeSlots(child, -1, groupKey, depth + 1, ref y, width, ancestors, ref rowInGroup, ref globalRowIdx);
                }
            }
        }
        finally
        {
            ancestors.Remove(entry.FullPath);
        }
    }

    /// <summary>
    /// Greedy equal-height justified waterfall row layout matching FastFileListLayout.BuildCardGrid.
    /// Final row is never stretched beyond target edge height; Bounds.Top is strictly non-decreasing.
    /// </summary>
    private float LayoutJustifiedWaterfall(
        List<(int Index, FileSystemEntry Entry)> items,
        string? groupKey,
        float innerWidth,
        float edge,
        float gap,
        float startY,
        bool isLastSection,
        ref int globalRowIdx)
    {
        var count = items.Count;
        if (count == 0) return startY;

        if (_waterfallRatioPrefix.Length < count + 1)
            _waterfallRatioPrefix = new float[count + 1];
        _waterfallRatioPrefix[0] = 0f;
        for (var i = 0; i < count; i++)
        {
            var ratio = GetWaterfallAspectRatio(items[i].Entry);
            _waterfallRatioPrefix[i + 1] = _waterfallRatioPrefix[i] + ratio;
        }

        var y = startY;
        var rowCount = 0;
        for (var i = 0; i < count;)
        {
            var rowItems = 1;
            var used = edge * (_waterfallRatioPrefix[i + 1] - _waterfallRatioPrefix[i]);
            while (i + rowItems < count && used < innerWidth)
            {
                var next = used + gap + edge * (_waterfallRatioPrefix[i + rowItems + 1] - _waterfallRatioPrefix[i + rowItems]);
                if (next > innerWidth && next - innerWidth > innerWidth - used) break;
                used = next;
                rowItems++;
            }

            var sumRatio = MathF.Max(0.001f, _waterfallRatioPrefix[i + rowItems] - _waterfallRatioPrefix[i]);
            var fitted = (innerWidth - (rowItems - 1) * gap) / sumRatio;
            var unitWidth = (i + rowItems == count) ? MathF.Min(edge, fitted) : fitted;

            for (var col = 0; col < rowItems; col++)
            {
                var idx = i + col;
                var x = CardSidePadding + (_waterfallRatioPrefix[idx] - _waterfallRatioPrefix[i]) * unitWidth + col * gap;
                var w = (_waterfallRatioPrefix[idx + 1] - _waterfallRatioPrefix[idx]) * unitWidth;
                var (entryIdx, entry) = items[idx];
                _slots.Add(new LayoutSlot(
                    new Rect(x, y, w, edge),
                    false, groupKey, null, 0, false, entryIdx, entry, 0, false, idx, globalRowIdx++));
            }

            y += edge + gap;
            i += rowItems;
            rowCount++;
        }

        var contentH = rowCount * edge + Math.Max(0, rowCount - 1) * gap;
        return startY + contentH + (isLastSection ? CardTopPadding : 8f);
    }

    private List<(string? Key, int DisplayCount, List<(int Index, FileSystemEntry Entry)> Items)> BuildGroups(
        DateTime filterDate)
    {
        if (Groups is { Count: > 0 } prebuilt)
        {
            var result = new List<(string?, int, List<(int, FileSystemEntry)>)>(prebuilt.Count);
            var cursor = 0;
            for (var gi = 0; gi < prebuilt.Count; gi++)
            {
                var group = prebuilt[gi];
                var take = Math.Clamp(group.Count, 0, Math.Max(0, Entries.Count - cursor));
                var items = new List<(int, FileSystemEntry)>(take);
                for (var i = 0; i < take; i++, cursor++)
                    items.Add((cursor, Entries[cursor]));
                result.Add((group.Name, group.DisplayCount ?? items.Count, items));
            }
            if (cursor < Entries.Count)
            {
                var trailing = new List<(int, FileSystemEntry)>(Entries.Count - cursor);
                for (; cursor < Entries.Count; cursor++)
                    trailing.Add((cursor, Entries[cursor]));
                result.Add(("其他", trailing.Count, trailing));
            }
            return result;
        }

        if (GroupSelector != null)
        {
            var order = new List<string>();
            var map = new Dictionary<string, List<(int, FileSystemEntry)>>(StringComparer.Ordinal);
            for (var i = 0; i < Entries.Count; i++)
            {
                var entry = Entries[i];
                var rawKey = GroupSelector(entry);
                var key = string.IsNullOrWhiteSpace(rawKey) ? "其他" : rawKey;
                if (!map.TryGetValue(key, out var list))
                {
                    list = [];
                    map[key] = list;
                    order.Add(key);
                }
                list.Add((i, entry));
            }
            var result = new List<(string?, int, List<(int, FileSystemEntry)>)>(order.Count);
            foreach (var k in order) result.Add((k, map[k].Count, map[k]));
            return result;
        }

        if (GroupField != GroupField.None)
        {
            var sections = BuildGroupSections(Entries, GroupField, SortPriority, filterDate);
            var indices = new Dictionary<FileSystemEntry, int>(Entries.Count, ReferenceEqualityComparer.Instance);
            for (var i = 0; i < Entries.Count; i++)
                indices.TryAdd(Entries[i], i);

            var result = new List<(string?, int, List<(int, FileSystemEntry)>)>(sections.Count);
            for (var si = 0; si < sections.Count; si++)
            {
                var section = sections[si];
                var items = new List<(int, FileSystemEntry)>(section.Items.Count);
                for (var i = 0; i < section.Items.Count; i++)
                {
                    var item = section.Items[i];
                    items.Add((indices.GetValueOrDefault(item, -1), item));
                }
                result.Add((section.Name, section.Count, items));
            }
            return result;
        }

        var all = new List<(int, FileSystemEntry)>(Entries.Count);
        for (var i = 0; i < Entries.Count; i++) all.Add((i, Entries[i]));
        return [(null, all.Count, all)];
    }

    // ------------------------------------------------------------------
    // Waterfall async image header probing & debounced anchor-preserving reflow
    // ------------------------------------------------------------------

    private static AspectRatioKey GetAspectRatioKey(FileSystemEntry entry)
        => new(entry.FullPath, entry.LastModified, entry.Size);

    private static bool IsHeaderReadableImage(FileSystemEntry entry)
    {
        if (entry.IsDirectory || entry.IsVirtual || !Path.IsPathFullyQualified(entry.FullPath))
            return false;
        var ext = (string.IsNullOrEmpty(entry.Extension) ? Path.GetExtension(entry.Name) : entry.Extension).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".ico" or ".tif" or ".tiff";
    }

    private static bool IsMediaRatioCandidate(FileSystemEntry entry)
    {
        if (entry.IsDirectory || entry.IsVirtual)
            return false;
        var ext = (string.IsNullOrEmpty(entry.Extension) ? Path.GetExtension(entry.Name) : entry.Extension).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".ico"
            or ".heic" or ".heif" or ".avif" or ".tif" or ".tiff" or ".psd" or ".svg"
            or ".cr2" or ".cr3" or ".nef" or ".arw" or ".orf" or ".rw2" or ".raf" or ".dng"
            or ".mp4" or ".mov" or ".m4v" or ".mkv" or ".avi" or ".webm";
    }

    private float GetWaterfallAspectRatio(FileSystemEntry entry)
    {
        var key = GetAspectRatioKey(entry);
        if (_aspectRatios.TryGetValue(key, out var ratio))
            return ratio;
        if (entry.IsDirectory || entry.IsVirtual || !IsMediaRatioCandidate(entry))
            return 1.0f;
        return DefaultPhotoRatio;
    }

    private void StoreAspectRatio(AspectRatioKey key, float ratio)
    {
        if (!_aspectRatios.ContainsKey(key))
        {
            _aspectRatioOrder.Enqueue(key);
            if (_aspectRatios.Count >= WaterfallRatioCacheLimit && _aspectRatioOrder.Count > 0)
                _aspectRatios.Remove(_aspectRatioOrder.Dequeue());
        }
        _aspectRatios[key] = ratio;
        _aspectRatioMisses.Remove(key);
    }

    private void CancelWaterfallRatioRead()
    {
        var cts = _waterfallRatioRead;
        _waterfallRatioRead = null;
        if (cts != null)
        {
            cts.Cancel();
            cts.Dispose();
        }
        var t = _waterfallReflowTimer;
        _waterfallReflowTimer = null;
        t?.Dispose();
        _waterfallReflowPending = false;
    }

    private void ScheduleWaterfallRatioScan(int firstSlotIdx, float viewBottomY)
    {
        if (Mode != ViewMode.Grid || GridLayout != GridLayoutMode.Waterfall || _isSizing || IsMorphActive || SlotCount == 0)
            return;
        if (_waterfallRatioRead != null || !IsMounted)
            return;

        List<FileSystemEntry>? batch = null;
        var scanLimit = viewBottomY + Math.Max(160f, _thumbnailZoomSize * 2f);
        for (var i = firstSlotIdx; i < SlotCount && (batch?.Count ?? 0) < WaterfallRatioBatchSize; i++)
        {
            var s = GetSlot(i);
            if (s.Bounds.Top > scanLimit) break;
            if (s.IsGroupHeader || s.Entry == null) continue;
            if (!IsHeaderReadableImage(s.Entry)) continue;
            var key = GetAspectRatioKey(s.Entry);
            if (_aspectRatios.ContainsKey(key) || _aspectRatioMisses.Contains(key)) continue;
            (batch ??= new List<FileSystemEntry>(WaterfallRatioBatchSize)).Add(s.Entry);
        }

        if (batch is not { Count: > 0 })
            return;

        var cts = new CancellationTokenSource();
        _waterfallRatioRead = cts;
        var task = ReadWaterfallRatioBatchAsync(batch, cts);
        GC.KeepAlive(task);
    }

    private async Task ReadWaterfallRatioBatchAsync(List<FileSystemEntry> batch, CancellationTokenSource request)
    {
        try
        {
            var token = request.Token;
            var results = await Task.Run(() =>
            {
                var ratios = new double?[batch.Count];
                Parallel.For(0, batch.Count, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 6),
                    CancellationToken = token
                }, i =>
                {
                    ratios[i] = ImageHeaderReader.TryReadDisplayRatio(batch[i].FullPath);
                });
                return ratios;
            }, token).ConfigureAwait(false);

            if (token.IsCancellationRequested)
                return;

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || !ReferenceEquals(_waterfallRatioRead, request))
                    return;

                _waterfallRatioRead = null;
                var changed = false;
                for (var i = 0; i < batch.Count; i++)
                {
                    var key = GetAspectRatioKey(batch[i]);
                    if (results[i] is { } rawRatio)
                    {
                        var clamped = Math.Clamp((float)rawRatio, MinAspectRatio, MaxAspectRatio);
                        if (!_aspectRatios.TryGetValue(key, out var prev) || MathF.Abs(prev - clamped) >= RatioChangeEpsilon)
                        {
                            StoreAspectRatio(key, clamped);
                            changed = true;
                        }
                    }
                    else
                    {
                        if (_aspectRatioMisses.Count >= WaterfallRatioCacheLimit)
                            _aspectRatioMisses.Clear();
                        _aspectRatioMisses.Add(key);
                    }
                }

                if (changed)
                    QueueWaterfallReflow();
                else if (IsMounted && Mode == ViewMode.Grid && GridLayout == GridLayoutMode.Waterfall)
                {
                    var start = FindFirstSlotAtOrAfterTop(_scrollY - _maxSlotHeight);
                    ScheduleWaterfallRatioScan(start, _scrollY + _lastHeight);
                }
            });
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_waterfallRatioRead, request))
                _waterfallRatioRead = null;
            request.Dispose();
        }
    }

    private void RecordEntryAspectRatio(FileSystemEntry entry, int pixelWidth, int pixelHeight)
    {
        if (entry.IsDirectory || pixelWidth <= 0 || pixelHeight <= 0) return;
        var ratio = Math.Clamp(pixelWidth / (float)pixelHeight, MinAspectRatio, MaxAspectRatio);
        var key = GetAspectRatioKey(entry);
        if (_aspectRatios.TryGetValue(key, out var existing) && MathF.Abs(existing - ratio) < RatioChangeEpsilon)
            return;
        StoreAspectRatio(key, ratio);
        if (Mode == ViewMode.Grid && GridLayout == GridLayoutMode.Waterfall)
            QueueWaterfallReflow();
    }

    private void QueueWaterfallReflow()
    {
        if (!IsMounted || Mode != ViewMode.Grid || GridLayout != GridLayoutMode.Waterfall || _isSizing || IsMorphActive)
            return;
        _waterfallReflowPending = true;
        if (_waterfallReflowTimer == null)
        {
            _waterfallReflowTimer = new Timer(_ =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || !_waterfallReflowPending || !IsMounted) return;
                    if (Mode != ViewMode.Grid || GridLayout != GridLayoutMode.Waterfall || _isSizing || IsMorphActive)
                    {
                        _waterfallReflowPending = false;
                        return;
                    }
                    _waterfallReflowPending = false;
                    ReflowPreservingAnchor();
                });
            }, null, WaterfallReflowDebounceMs, Timeout.Infinite);
        }
        else
        {
            _waterfallReflowTimer.Change(WaterfallReflowDebounceMs, Timeout.Infinite);
        }
    }

    private void ReflowPreservingAnchor()
    {
        if (SlotCount == 0) return;
        string? anchorPath = null;
        var anchorScreenY = 0f;
        var first = FindFirstSlotAtOrAfterTop(_scrollY - _maxSlotHeight);
        for (var i = first; i < SlotCount; i++)
        {
            var s = GetSlot(i);
            if (!s.IsGroupHeader && s.Entry != null && s.Bounds.Bottom >= _scrollY)
            {
                anchorPath = s.Entry.FullPath;
                anchorScreenY = s.Bounds.Top - _scrollY;
                break;
            }
        }

        _thumbAspectVersion++;
        EnsureLayout(_lastWidth);

        if (anchorPath != null)
        {
            for (var i = 0; i < SlotCount; i++)
            {
                var s = GetSlot(i);
                if (!s.IsGroupHeader && s.Entry != null && string.Equals(s.Entry.FullPath, anchorPath, StringComparison.Ordinal))
                {
                    var maxScroll = Math.Max(0f, _contentHeight - _lastHeight);
                    _scrollY = Math.Clamp(s.Bounds.Top - anchorScreenY, 0f, maxScroll);
                    break;
                }
            }
        }
        RequestFastRepaint();
    }

    // ------------------------------------------------------------------
    // Slot Morph & directory/group animation engine
    // ------------------------------------------------------------------

    private Dictionary<string, MorphStart> CaptureMorphSnapshot(bool oldIsGrid, bool oldIsCardGrid, int oldZoom)
    {
        var snapshot = new Dictionary<string, MorphStart>(StringComparer.Ordinal);
        var wasMorphing = IsMorphActive;
        var prevT = wasMorphing ? MotionHelpers.EaseOutCubic(_morphProgress) : 1f;

        var firstIdx = FindFirstSlotAtOrAfterTop(_scrollY - _maxSlotHeight);
        var from = Math.Max(0, firstIdx - 8);
        var captured = 0;
        var viewBottom = _scrollY + _lastHeight;

        for (var i = from; i < SlotCount && captured < MaxMorphSnapshotItems; i++)
        {
            var s = GetSlot(i);
            if (s.Bounds.Top > viewBottom + _maxSlotHeight * 2f && captured >= 24)
                break;
            if (s.IsGroupHeader || s.Entry == null)
                continue;

            var raw = new Rect(s.Bounds.X, s.Bounds.Top - _scrollY, s.Bounds.Width, s.Bounds.Height);
            Rect row = raw;
            Rect icon;
            Rect name;
            Rect iconHighlight;
            Rect nameHighlight;
            float nameW;
            float nameH;

            if (oldIsCardGrid)
            {
                var card = DeflateRect(raw, 1f);
                row = card;
                icon = card;
                name = CardCaptionBounds(card);
                iconHighlight = card;
                nameHighlight = card;
                nameW = name.Width;
                nameH = name.Height;
            }
            else if (oldIsGrid)
            {
                icon = new Rect(raw.X + (raw.Width - oldZoom) * 0.5f, raw.Y + StandardGridIconTop, oldZoom, oldZoom);
                nameW = Math.Max(20f, oldZoom + StandardGridNameExtraWidth);
                nameH = StandardGridTwoLineNameHeight;
                name = new Rect(raw.X + (raw.Width - nameW) * 0.5f, raw.Y + oldZoom + StandardGridNameOffset, nameW, nameH);
                iconHighlight = InflateRect(icon, 8f);
                nameHighlight = new Rect(name.X - 4f, name.Y - 1f, name.Width + 8f, name.Height + 2f);
            }
            else
            {
                var nameCol = FindNameColumn(GetColumnLayoutCached(_lastWidth));
                var treeIndent = Mode == ViewMode.Tree ? s.TreeDepth * TreeIndentStep + TreeDisclosureSlotWidth : 0f;
                icon = new Rect(nameCol.X + IconOffsetFromNameX + treeIndent, raw.Y + (RowHeight - ListIconSize) * 0.5f, ListIconSize, ListIconSize);
                nameW = Math.Max(40f, nameCol.Width - NameTextOffsetFromNameX - treeIndent - FileListHeaderView.CellPadX);
                nameH = 16f;
                name = new Rect(nameCol.X + NameTextOffsetFromNameX + treeIndent, raw.Y + 7f, nameW, nameH);
                iconHighlight = DeflateRect(raw, ListHighlightInset);
                nameHighlight = iconHighlight;
            }

            if (wasMorphing && _morphStarts != null && _morphStarts.TryGetValue(s.Entry.FullPath, out var existing))
            {
                icon = MotionHelpers.LerpRect(existing.Icon, icon, prevT);
                name = MotionHelpers.LerpRect(existing.Name, name, prevT);
                row = MotionHelpers.LerpRect(existing.Row, row, prevT);
                iconHighlight = MotionHelpers.LerpRect(existing.IconHighlight, iconHighlight, prevT);
                nameHighlight = MotionHelpers.LerpRect(existing.NameHighlight, nameHighlight, prevT);
            }

            snapshot[s.Entry.FullPath] = new MorphStart(icon, name, row, iconHighlight, nameHighlight, nameW, nameH, oldIsGrid, oldIsCardGrid);
            captured++;
        }
        return snapshot;
    }

    private void StartMorph(Dictionary<string, MorphStart> starts, bool fromGrid, bool fromCardGrid)
    {
        _morphStarts = starts;
        _morphFromGrid = fromGrid;
        _morphFromCardGrid = fromCardGrid;
        _morphProgress = 0f;
        _morphStartTimestamp = Stopwatch.GetTimestamp();
        if (IsMounted)
            EnsureAnimationPump();
    }

    private void FinishMorph()
    {
        _morphStarts = null;
        _morphProgress = 1f;
        RequestFastRepaint();
    }

    private void CancelMorph()
    {
        if (_morphStarts == null && _morphProgress >= 1f) return;
        _morphStarts = null;
        _morphProgress = 1f;
    }

    internal void OnCloudVisualStateChanged()
    {
        if (_disposed || !IsMounted) return;
        ObserveCloudEntries();
        SyncCloudDownloadingPresence();
        RequestFastRepaint();
    }

    private void ObserveCloudEntries()
    {
        if (IsMounted && _lastHeight > 1f)
        {
            EnsureLayout(_lastWidth);
            CollectVisibleEntries(_visibleRowsBuffer);
            ObserveRows(_visibleRowsBuffer);
            return;
        }
        // Unmounted fallback (e.g. unit tests calling ObserveEntriesForTest directly).
        _visibleRowsBuffer.Clear();
        var entries = Entries;
        if (entries != null)
        {
            var limit = Math.Min(entries.Count, 256);
            for (var i = 0; i < limit; i++)
                _visibleRowsBuffer.Add(entries[i]);
        }
        ObserveRows(_visibleRowsBuffer);
    }

    private void ObserveRows(IReadOnlyList<FileSystemEntry> visible)
    {
        _nextObserved.Clear();
        for (var i = 0; i < visible.Count; i++)
        {
            var entry = visible[i];
            if (entry != null) _nextObserved.Add(entry);
        }
        _staleObserved.Clear();
        foreach (var old in _observed)
        {
            if (!_nextObserved.Contains(old))
                _staleObserved.Add(old);
        }
        for (var i = 0; i < _staleObserved.Count; i++)
        {
            var old = _staleObserved[i];
            old.PropertyChanged -= OnCloudEntryPropertyChanged;
            _observed.Remove(old);
        }
        _staleObserved.Clear();
        for (var i = 0; i < visible.Count; i++)
        {
            var entry = visible[i];
            if (entry != null && _observed.Add(entry))
                entry.PropertyChanged += OnCloudEntryPropertyChanged;
        }
        _nextObserved.Clear();
        SyncCloudDownloadingPresence();
    }

    private void ClearObservedCloudEntries()
    {
        foreach (var entry in _observed)
            entry.PropertyChanged -= OnCloudEntryPropertyChanged;
        _observed.Clear();
        _nextObserved.Clear();
        _staleObserved.Clear();
        _hasCloudDownloadingRows = false;
    }

    private void CollectVisibleEntries(List<FileSystemEntry> buffer)
    {
        buffer.Clear();
        var top = _scrollY - _maxSlotHeight;
        var bottom = _scrollY + _lastHeight + _maxSlotHeight;
        if (_useSectionLayout)
        {
            var (first, end) = _sectionLayout.VisibleEntryRange(top, bottom);
            for (var i = first; i < end; i++)
                buffer.Add(_sectionEntries[i]);
            return;
        }
        var startIdx = FindFirstSlotAtOrAfterTop(top);
        for (var i = startIdx; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (slot.Bounds.Top > bottom) break;
            if (!slot.IsGroupHeader && slot.Entry != null)
                buffer.Add(slot.Entry);
        }
    }

    internal void ObserveEntriesForTest() => ObserveCloudEntries();

    private void OnCloudEntryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_disposed) return;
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

        var entry = sender as FileSystemEntry;
        if (e.PropertyName is nameof(FileSystemEntry.ThumbnailUrl) or nameof(FileSystemEntry.IconUrl))
        {
            if (entry != null)
                ClearProvidedThumbnailFailure(entry);
            if (!IsMounted)
            {
                _paintVersion++;
                return;
            }
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            {
                RequestFastRepaint();
                return;
            }
        }

        var path = entry?.FullPath;
        if (e.PropertyName == nameof(FileSystemEntry.IsCloudOnly) && !string.IsNullOrEmpty(path))
        {
            // Evict any cached or in-flight thumbnail entries so downloaded files immediately fetch fresh
            // real thumbnails, and evicted cloud-only files immediately revert to file type icons.
            ThumbCache.RemoveByPathPrefix(path);
            RemoveInflightThumbnails(path);
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !IsMounted) return;
            if (e.PropertyName is nameof(FileSystemEntry.IsCloudDownloading) or nameof(FileSystemEntry.IsCloudOnly))
                SyncCloudDownloadingPresence();
            RequestFastRepaint();
        });
    }

    private static void RemoveInflightThumbnails(string path)
    {
        ThumbInflight.TryRemove(path, out _);
        ThumbInflight.TryRemove($"{path}:48", out _);
        ThumbInflight.TryRemove($"{path}:128", out _);
        ThumbInflight.TryRemove($"{path}:256", out _);
    }

    private void SyncCloudDownloadingPresence()
    {
        var hasDownloading = false;
        foreach (var entry in _observed)
        {
            if (entry.IsCloudDownloading)
            {
                hasDownloading = true;
                break;
            }
        }
        _hasCloudDownloadingRows = hasDownloading;
        UpdateCloudWaveTimerState();
    }

    private void UpdateCloudWaveTimerState()
    {
        if (!_disposed && IsMounted && _hasCloudDownloadingRows)
        {
            lock (_cloudWaveTimerLock)
            {
                if (_cloudWaveTimer != null) return;
                _cloudWaveTimer = new Timer(_ =>
                {
                    if (_disposed) return;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (_disposed || !IsMounted || !_hasCloudDownloadingRows)
                        {
                            StopCloudWaveTimer();
                            return;
                        }
                        _cloudWavePhase += 0.033f;
                        RequestFastRepaint();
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

    private void DrawEntryCloudOverlay(DrawingContext dc, FileSystemEntry entry, Rect bounds, bool isGrid, bool isCard = false)
    {
        if (!entry.IsCloudDownloading && !entry.IsCloudOnly) return;
        var dark = ThemeStylesheet.IsDark;
        if (entry.IsCloudDownloading)
        {
            CloudIconOverlay.DrawWaveOverlay(
                dc,
                bounds,
                _cloudWavePhase,
                CloudIconOverlay.ResolveAccentColor(dark),
                isCompact: !isGrid || MathF.Min(bounds.Width, bounds.Height) < 28f);
        }
        else if (entry.IsCloudOnly)
        {
            CloudIconOverlay.DrawCloudBadge(
                dc,
                bounds,
                isLarge: isGrid && MathF.Min(bounds.Width, bounds.Height) >= 36f,
                isDark: dark,
                avoidBottomRight: !isCard && entry.HasStatusBadge,
                avoidTopRight: isCard && entry.HasStatusBadge);
        }
    }

    private readonly record struct BadgeGlyphCacheKey(string Text, int FontSizeHalfPx);
    private static readonly Color DefaultStatusBadgeColor = Color.FromRgb(0xE2, 0xB7, 0x14);
    private static readonly Dictionary<BadgeGlyphCacheKey, TextLayout> SharedBadgeGlyphs = new();
    private static TextEngine? _sharedBadgeGlyphEngine;

    internal static Color ParseStatusBadgeColor(string? colorKey)
    {
        if (string.IsNullOrWhiteSpace(colorKey))
            return DefaultStatusBadgeColor;

        var span = colorKey.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#')
            span = span[1..];

        if (span.Length == 6
            && byte.TryParse(span[..2], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var r6)
            && byte.TryParse(span.Slice(2, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var g6)
            && byte.TryParse(span.Slice(4, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var b6))
        {
            return Color.FromRgb(r6, g6, b6);
        }

        if (span.Length == 8
            && byte.TryParse(span[..2], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var a8)
            && byte.TryParse(span.Slice(2, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var r8)
            && byte.TryParse(span.Slice(4, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var g8)
            && byte.TryParse(span.Slice(6, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var b8))
        {
            return Color.FromRgba(r8, g8, b8, a8);
        }

        return DefaultStatusBadgeColor;
    }

    internal static Color ResolveStatusBadgeBorderColor(bool dark)
        => dark ? Color.FromRgb(32, 35, 41) : Color.FromRgb(255, 255, 255);

    internal static void DrawStatusBadge(
        TextEngine engine,
        DrawingContext dc,
        FileSystemEntry entry,
        Rect iconBounds,
        bool isGrid,
        Color borderColor)
    {
        if (!entry.HasStatusBadge) return;
        var badgeSize = isGrid ? 16f : 10f;
        var outset = isGrid ? 4f : 2f;
        var stroke = isGrid ? 1.5f : 1f;
        var badge = new Rect(
            iconBounds.Right - badgeSize + outset,
            iconBounds.Bottom - badgeSize + outset,
            badgeSize,
            badgeSize);
        DrawStatusBadgeRect(engine, dc, entry, badge, stroke, isGrid ? 9f : 6f, borderColor);
    }

    internal static void DrawStatusBadgeRect(
        TextEngine engine,
        DrawingContext dc,
        FileSystemEntry entry,
        Rect badgeRect,
        float stroke,
        float fontSize,
        Color borderColor)
    {
        if (!entry.HasStatusBadge) return;
        var deflated = DeflateRect(badgeRect, stroke * 0.5f);
        var radius = MathF.Max(0f, (MathF.Min(badgeRect.Width, badgeRect.Height) - stroke) * 0.5f);
        var rr = new RoundRect(deflated, radius);
        dc.FillRoundRect(in rr, ParseStatusBadgeColor(entry.StatusBadgeColor));
        dc.StrokeRoundRect(in rr, borderColor, new Stroke(stroke));

        var badgeText = entry.StatusBadgeText;
        if (string.IsNullOrEmpty(badgeText)) return;

        if (!ReferenceEquals(_sharedBadgeGlyphEngine, engine))
        {
            SharedBadgeGlyphs.Clear();
            _sharedBadgeGlyphEngine = engine;
        }
        var glyphKey = new BadgeGlyphCacheKey(badgeText, (int)MathF.Round(fontSize * 2f));
        if (!SharedBadgeGlyphs.TryGetValue(glyphKey, out var layout))
        {
            if (SharedBadgeGlyphs.Count >= 64)
                SharedBadgeGlyphs.Clear();
            layout = engine.CreateLayout(badgeText, new ParagraphStyle
            {
                TextAlign = TextAlign.Left,
                MaxLines = 1,
                TextStyle = new TextStyle
                {
                    FontSize = fontSize,
                    FontWeight = AwFontWeight.Bold,
                    Color = Color.FromRgb(255, 255, 255)
                }
            }, MathF.Max(24f, fontSize * 4f));
            SharedBadgeGlyphs[glyphKey] = layout;
        }
        var tx = MathF.Round(badgeRect.X + (badgeRect.Width - MathF.Ceiling(layout.Width)) * 0.5f);
        var ty = MathF.Round(badgeRect.Y + (badgeRect.Height - MathF.Ceiling(layout.Height)) * 0.5f);
        layout.Paint(dc, new Point(tx, ty), Color.FromRgb(255, 255, 255));
    }

    private void StartDirectoryEnterTransition()
    {
        _dirTransitionActive = true;
        _dirTransitionProgress = 0f;
        _dirTransitionStartTimestamp = Stopwatch.GetTimestamp();
        EnsureAnimationPump();
    }

    private void EnsureAnimationPump()
    {
        if (_disposed || !IsMounted) return;
        lock (_animTimerLock)
        {
            if (_animTimer != null) return;
            _animTimer = new Timer(_ =>
            {
                if (_disposed) return;
                Avalonia.Threading.Dispatcher.UIThread.Post(OnAnimationTick);
            }, null, AnimationFrameIntervalMs, AnimationFrameIntervalMs);
        }
    }

    private void StopAnimationTimer()
    {
        Timer? t;
        lock (_animTimerLock)
        {
            t = _animTimer;
            _animTimer = null;
        }
        t?.Dispose();
    }

    private void OnAnimationTick()
    {
        if (_disposed || !IsMounted)
        {
            StopAnimationTimer();
            return;
        }

        if (MotionHelpers.PrefersReducedMotion)
        {
            CancelMorph();
            _dirTransitionActive = false;
            _dirTransitionProgress = 1f;
            StopAnimationTimer();
            RequestFastRepaint();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var anyActive = false;
        var needRepaint = false;

        if (_morphStarts != null && _morphProgress < 1f)
        {
            var elapsed = Stopwatch.GetElapsedTime(_morphStartTimestamp, now).TotalMilliseconds;
            _morphProgress = Math.Clamp((float)(elapsed / MotionHelpers.MorphDurationMs), 0f, 1f);
            needRepaint = true;
            if (_morphProgress >= 1f)
                _morphStarts = null;
            else
                anyActive = true;
        }

        if (_dirTransitionActive)
        {
            var elapsed = Stopwatch.GetElapsedTime(_dirTransitionStartTimestamp, now).TotalMilliseconds;
            _dirTransitionProgress = Math.Clamp((float)(elapsed / MotionHelpers.FastDurationMs), 0f, 1f);
            needRepaint = true;
            if (_dirTransitionProgress >= 1f)
                _dirTransitionActive = false;
            else
                anyActive = true;
        }

        if (!anyActive)
            StopAnimationTimer();

        if (needRepaint)
            RequestFastRepaint();
    }

    // ------------------------------------------------------------------
    // Hit testing
    // ------------------------------------------------------------------

    /// <summary>
    /// Hit-tests an entry at a window-space coordinate for continuous right-click reopening.
    /// Returns true if the point lies inside this file list viewport (with entry set or null for blank space).
    /// </summary>
    public bool HitTestEntryAtWindowPoint(Point windowPos, out FileSystemEntry? entry)
    {
        entry = null;
        global::AwAUI.Rect bounds = default;
        var hasBounds = false;
        foreach (var el in GetRootElements())
        {
            var r = el.GetBoundingClientRect();
            if (r.Width > 0 && r.Height > 0)
            {
                bounds = r;
                hasBounds = true;
                break;
            }
        }
        if (!hasBounds || !bounds.Contains(windowPos))
            return false;

        EnsureLayout(_lastWidth > 0 ? _lastWidth : bounds.Width);
        var local = new Point(windowPos.X - bounds.X, windowPos.Y - bounds.Y);
        var viewW = _lastWidth > 0 ? _lastWidth : bounds.Width;
        var viewH = _lastHeight > 0 ? _lastHeight : bounds.Height;
        if (VerticalScrollBar.IsPointInTrack(local, viewW, viewH, TopInset, 0f, _scrollY, _contentHeight))
            return false;
        var slotIdx = HitTestSlot(local);
        if (slotIdx >= 0 && slotIdx < SlotCount && !GetSlot(slotIdx).IsGroupHeader)
            entry = GetSlot(slotIdx).Entry;
        return true;
    }

    /// <summary>
    /// Returns true when a mouse-down at <paramref name="windowPos"/> lands on a draggable local entry
    /// (excluding empty space, group headers, inline rename editor, and tree disclosure chevrons)
    /// so macOS delays window ordering and preserves background z-order during Finder drags.
    /// </summary>
    public bool CanBeginBackgroundDragAtWindowPoint(Point windowPos)
    {
        if (_editingEntry != null) return false;
        global::AwAUI.Rect bounds = default;
        var hasBounds = false;
        foreach (var el in GetRootElements())
        {
            var r = el.GetBoundingClientRect();
            if (r.Width > 0 && r.Height > 0)
            {
                bounds = r;
                hasBounds = true;
                break;
            }
        }
        if (!hasBounds || !bounds.Contains(windowPos))
            return false;

        EnsureLayout(_lastWidth > 0 ? _lastWidth : bounds.Width);
        var local = new Point(windowPos.X - bounds.X, windowPos.Y - bounds.Y);
        var viewW = _lastWidth > 0 ? _lastWidth : bounds.Width;
        var viewH = _lastHeight > 0 ? _lastHeight : bounds.Height;
        if (VerticalScrollBar.IsPointInTrack(local, viewW, viewH, TopInset, 0f, _scrollY, _contentHeight))
            return false;
        var slotIdx = HitTestSlot(local);
        if (slotIdx < 0 || slotIdx >= SlotCount) return false;
        var slot = GetSlot(slotIdx);
        if (slot.IsGroupHeader || slot.Entry is not { } entry) return false;
        if (Mode == ViewMode.Tree && CanExpandTreeEntry(entry))
        {
            var nameCol = FindNameColumn(GetColumnLayoutCached(viewW));
            var hitMinX = nameCol.X + slot.TreeDepth * TreeIndentStep - 2f;
            var hitMaxX = nameCol.X + slot.TreeDepth * TreeIndentStep + TreeDisclosureSlotWidth;
            if (local.X >= hitMinX && local.X <= hitMaxX)
                return false;
        }
        return !string.IsNullOrEmpty(entry.FullPath)
            && entry.FullPath.StartsWith('/')
            && !entry.FullPath.StartsWith("__", StringComparison.Ordinal);
    }

    /// <summary>
    /// Computes the window-space bounds of the visible slot matching <paramref name="fullPath"/>.
    /// Used by the opt-in real-machine test IPC bridge.
    /// </summary>
    public bool TryGetEntryWindowRect(string fullPath, out global::AwAUI.Rect rect)
    {
        rect = default;
        global::AwAUI.Rect bounds = default;
        var hasBounds = false;
        foreach (var el in GetRootElements())
        {
            var r = el.GetBoundingClientRect();
            if (r.Width > 0 && r.Height > 0)
            {
                bounds = r;
                hasBounds = true;
                break;
            }
        }
        if (!hasBounds) return false;
        EnsureLayout(_lastWidth > 0 ? _lastWidth : bounds.Width);
        for (var i = 0; i < SlotCount; i++)
        {
            var slot = GetSlot(i);
            if (slot.IsGroupHeader || slot.Entry == null) continue;
            if (!string.Equals(slot.Entry.FullPath, fullPath, StringComparison.Ordinal)) continue;
            var top = slot.Bounds.Top - _scrollY;
            var bottom = slot.Bounds.Bottom - _scrollY;
            if (bottom < 0 || top > bounds.Height) return false;
            rect = new global::AwAUI.Rect(bounds.X + slot.Bounds.Left, bounds.Y + top, slot.Bounds.Width, slot.Bounds.Height);
            return true;
        }
        return false;
    }

    public global::AwAUI.Rect GetViewportWindowRect()
    {
        foreach (var el in GetRootElements())
        {
            var r = el.GetBoundingClientRect();
            if (r.Width > 0 && r.Height > 0) return r;
        }
        return default;
    }

    public float ScrollOffsetY => _scrollY;

    public float ViewportHeight
    {
        get
        {
            SyncViewportMetricsFromLayout();
            return _lastHeight;
        }
    }

    internal bool HasAdoptedDirectory(string? directoryPath, int entriesVersion)
        => EntriesVersion >= entriesVersion
           && string.Equals(CurrentDirectoryPath, directoryPath, StringComparison.Ordinal);

    internal bool HasAppliedScrollRestore(int token)
        => _appliedScrollRestoreToken == token;

    internal void MarkScrollRestoreApplied(int token)
        => _appliedScrollRestoreToken = token;

    private bool HasUnappliedScrollRestoreForCurrentDirectory()
        => PendingScrollRestore is { } req
           && req.Token != _appliedScrollRestoreToken
           && HasAdoptedDirectory(req.DirectoryPath, req.EntriesVersion);

    private void ApplyPendingScrollRestore(float width, float height)
    {
        var req = PendingScrollRestore;
        if (req == null || req.Token == _appliedScrollRestoreToken) return;
        if (!HasAdoptedDirectory(req.DirectoryPath, req.EntriesVersion)) return;
        if (width <= 1f || height <= 1f) return;

        EnsureLayout(width);
        var maxScroll = Math.Max(0f, _contentHeight - height);
        var nextScroll = _scrollY;

        if (req.RestoreSavedViewport && req.SavedScrollOffsetY is { } savedOffset)
            nextScroll = Math.Clamp(savedOffset, 0f, maxScroll);

        var slotIndex = FindSlotIndexForRestore(req.TargetEntryPath, req.TargetEntryName);
        if (slotIndex >= 0)
        {
            var s = GetSlot(slotIndex);
            var top = s.Bounds.Top;
            var bottom = s.Bounds.Bottom;
            var minVisibleY = nextScroll + TopInset;
            var desired = req.PreferredViewportY.HasValue
                ? top - req.PreferredViewportY.Value
                : top < minVisibleY
                    ? Math.Max(0f, top - TopInset)
                    : bottom > nextScroll + height
                        ? bottom - height
                        : nextScroll;
            nextScroll = Math.Clamp(desired, 0f, maxScroll);
        }

        _scrollY = nextScroll;
        _appliedScrollRestoreToken = req.Token;
    }

    private int FindSlotIndexForRestore(string? fullPath, string? name)
    {
        if (!string.IsNullOrEmpty(fullPath))
        {
            for (var i = 0; i < SlotCount; i++)
            {
                var s = GetSlot(i);
                if (!s.IsGroupHeader && s.Entry != null
                    && string.Equals(s.Entry.FullPath, fullPath, StringComparison.Ordinal))
                    return i;
            }
        }
        if (!string.IsNullOrEmpty(name))
        {
            for (var i = 0; i < SlotCount; i++)
            {
                var s = GetSlot(i);
                if (!s.IsGroupHeader && s.Entry != null
                    && string.Equals(s.Entry.Name, name, StringComparison.Ordinal))
                    return i;
            }
        }
        return -1;
    }

    private void SyncViewportMetricsFromLayout()
    {
        if (!IsMounted) return;
        var rect = GetViewportWindowRect();
        if (rect.Width > 1f) _lastWidth = rect.Width;
        if (rect.Height > 1f) _lastHeight = rect.Height;
    }

    public void ScrollToOffset(float offsetY)
    {
        SyncViewportMetricsFromLayout();
        EnsureLayout(_lastWidth);
        var maxScroll = Math.Max(0f, _contentHeight - _lastHeight);
        var clamped = Math.Clamp(offsetY, 0f, maxScroll);
        if (Math.Abs(clamped - _scrollY) > 0.1f)
        {
            _scrollY = clamped;
            MarkScrollActive();
            ScheduleVisibleUpdate(forceDuringScroll: false);
            RequestFastRepaint();
        }
    }

    public bool TryGetEntryViewportY(string fullPath, out float viewportY)
    {
        viewportY = 0f;
        if (string.IsNullOrEmpty(fullPath)) return false;
        SyncViewportMetricsFromLayout();
        EnsureLayout(_lastWidth);
        for (var i = 0; i < SlotCount; i++)
        {
            var s = GetSlot(i);
            if (!s.IsGroupHeader && s.Entry != null
                && string.Equals(s.Entry.FullPath, fullPath, StringComparison.Ordinal))
            {
                viewportY = s.Bounds.Top - _scrollY;
                return true;
            }
        }
        return false;
    }

    public bool ScrollToEntry(string fullPath, float? preferredViewportY = null)
    {
        if (string.IsNullOrEmpty(fullPath)) return false;
        SyncViewportMetricsFromLayout();
        EnsureLayout(_lastWidth);
        for (var i = 0; i < SlotCount; i++)
        {
            var s = GetSlot(i);
            if (!s.IsGroupHeader && s.Entry != null
                && string.Equals(s.Entry.FullPath, fullPath, StringComparison.Ordinal))
            {
                var top = s.Bounds.Top;
                var bottom = s.Bounds.Bottom;
                var minVisibleY = _scrollY + TopInset;
                var target = preferredViewportY.HasValue
                    ? top - preferredViewportY.Value
                    : top < minVisibleY
                        ? Math.Max(0f, top - TopInset)
                        : bottom > _scrollY + _lastHeight
                            ? bottom - _lastHeight
                            : _scrollY;
                ScrollToOffset(target);
                return true;
            }
        }
        return false;
    }

    public void FocusSurface()
    {
        foreach (var el in GetRootElements())
        {
            if (el.Tag == "canvas" && el.IsFocusable)
            {
                el.Focus();
                return;
            }
            foreach (var ch in el.Children)
            {
                if (ch.Tag == "canvas" && ch.IsFocusable)
                {
                    ch.Focus();
                    return;
                }
            }
        }
    }

    private int FindFirstSlotAtOrAfterTop(float minTop)
    {
        if (_useSectionLayout)
            return _sectionLayout.FirstSlotAtOrAfterTop(minTop);
        var lo = 0;
        var hi = _slots.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_slots[mid].Bounds.Top < minTop)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    private FileListHeaderView.ColumnLayoutItem[] GetColumnLayoutCached(float width)
    {
        if (_cachedColumns != null
            && _appliedColumnsVersion == _cachedColumnsVersion
            && MathF.Abs(_cachedColumnsWidth - width) < 0.5f)
        {
            return _cachedColumns;
        }
        _cachedColumns = FileListHeaderView.ComputeColumnLayout(width, ColumnWidths, HiddenColumns, ColumnOrder);
        _cachedColumnsWidth = width;
        _appliedColumnsVersion = _cachedColumnsVersion;
        return _cachedColumns;
    }

    internal static string GetColumnDisplayName(FileListColumn column) => column switch
    {
        FileListColumn.Name => LocalizationText.Get("名称"),
        FileListColumn.Modified => LocalizationText.Get("修改日期"),
        FileListColumn.Size => LocalizationText.Get("大小"),
        FileListColumn.Type => LocalizationText.Get("种类"),
        FileListColumn.Created => LocalizationText.Get("创建日期"),
        FileListColumn.Extension => LocalizationText.Get("扩展名"),
        _ => column.ToString()
    };

    internal double MeasureHeaderMinWidth(FileListColumn column)
    {
        var label = GetColumnDisplayName(column);
        var hasFilter = column is FileListColumn.Name
            or FileListColumn.Modified
            or FileListColumn.Size
            or FileListColumn.Type;
        var engine = ResolveTextEngine();
        var style = engine != null ? CreateSingleLineMeasureStyle(HeaderLabelFontSize, AwFontWeight.SemiBold) : null;
        var labelWidth = MeasureSingleLineTextWidth(label, HeaderLabelFontSize, AwFontWeight.SemiBold, engine, style);
        var chrome = hasFilter ? HeaderFilterChromeWidth : HeaderPlainChromeWidth;
        if (column == FileListColumn.Name)
            chrome += FileListHeaderView.NameTextInset - FileListHeaderView.CellPadX;
        return labelWidth + chrome;
    }

    internal double MeasureAutoFitColumnWidth(FileListColumn column, double headerMinWidth, int maxSamples = 2000)
    {
        var target = double.IsFinite(headerMinWidth) ? Math.Max(0d, headerMinWidth) : 0d;
        if (maxSamples <= 0)
            return FileListColumnLayoutService.ClampWidth(column, target);

        EnsureLayout(_lastWidth);
        if (SlotCount == 0)
            return FileListColumnLayoutService.ClampWidth(column, target);

        var viewHeight = _lastHeight > 0f ? _lastHeight : 500f;
        var maxScroll = Math.Max(0f, _contentHeight - viewHeight);
        var clampedScroll = Math.Clamp(_scrollY, 0f, maxScroll);
        var viewTop = clampedScroll + TopInset;
        var viewBottom = Math.Max(viewTop, clampedScroll + viewHeight);

        List<int>? dataSlotIndices = null;
        int count;
        int visibleFirst;
        int visibleEnd;

        if (!_layoutHasGroups)
        {
            count = SlotCount;
            visibleFirst = 0;
            visibleEnd = 0;
            if (count > 0)
            {
                var scanStart = FindFirstSlotAtOrAfterTop(viewTop - _maxSlotHeight);
                var first = count;
                for (var i = scanStart; i < count; i++)
                {
                    if (GetSlot(i).Bounds.Bottom > viewTop)
                    {
                        first = i;
                        break;
                    }
                }
                var end = first;
                for (var i = first; i < count; i++)
                {
                    if (GetSlot(i).Bounds.Top >= viewBottom)
                        break;
                    end = i + 1;
                }
                visibleFirst = first < count ? first : 0;
                visibleEnd = end;
            }
        }
        else
        {
            dataSlotIndices = new List<int>(SlotCount);
            visibleFirst = -1;
            visibleEnd = 0;
            for (var i = 0; i < SlotCount; i++)
            {
                var slot = GetSlot(i);
                if (slot.IsGroupHeader || slot.Entry == null)
                    continue;
                var rowIndex = dataSlotIndices.Count;
                dataSlotIndices.Add(i);
                if (slot.Bounds.Bottom > viewTop && slot.Bounds.Top < viewBottom)
                {
                    if (visibleFirst < 0) visibleFirst = rowIndex;
                    visibleEnd = rowIndex + 1;
                }
            }
            count = dataSlotIndices.Count;
            if (visibleFirst < 0)
            {
                visibleFirst = 0;
                visibleEnd = 0;
            }
        }

        if (count > 0)
        {
            var isName = column == FileListColumn.Name;
            var isTree = Mode == ViewMode.Tree;
            var fontSize = isName ? ListNameFontSize : ListDetailFontSize;
            var engine = ResolveTextEngine();
            var measureStyle = engine != null ? CreateSingleLineMeasureStyle(fontSize, AwFontWeight.Normal) : null;
            var seenDetail = isName ? null : new HashSet<string>(StringComparer.Ordinal);
            var measuredNameWidths = isName ? new Dictionary<string, double>(StringComparer.Ordinal) : null;
            var maxContentWidth = 0d;

            void SampleRow(int rowIndex)
            {
                var slot = dataSlotIndices != null ? GetSlot(dataSlotIndices[rowIndex]) : GetSlot(rowIndex);
                if (slot.IsGroupHeader || slot.Entry is not { } entry)
                    return;

                var text = GetColumnCellText(entry, column);
                if (string.IsNullOrEmpty(text))
                    return;

                double width;
                if (isName)
                {
                    if (!measuredNameWidths!.TryGetValue(text, out width))
                    {
                        width = MeasureSingleLineTextWidth(text, fontSize, AwFontWeight.Normal, engine, measureStyle);
                        measuredNameWidths[text] = width;
                    }
                    if (isTree)
                        width += TreeDisclosureSlotWidth + slot.TreeDepth * TreeIndentStep;
                }
                else
                {
                    if (!seenDetail!.Add(text))
                        return;
                    width = MeasureSingleLineTextWidth(text, fontSize, AwFontWeight.Normal, engine, measureStyle);
                }

                if (width > maxContentWidth)
                    maxContentWidth = width;
            }

            if (count <= maxSamples)
            {
                for (var i = 0; i < count; i++)
                    SampleRow(i);
            }
            else
            {
                var sampled = 0;
                var visibleBudget = Math.Max(1, maxSamples / 2);
                var clampedFirst = Math.Clamp(visibleFirst, 0, count);
                var clampedEnd = Math.Clamp(visibleEnd, clampedFirst, count);

                // Always prioritize rows currently inside the viewport, then expand to +/- 32 overscan.
                for (var i = clampedFirst; i < clampedEnd && sampled < visibleBudget; i++, sampled++)
                    SampleRow(i);

                var overscanStart = Math.Max(0, clampedFirst - AutoFitVisibleOverscan);
                for (var i = overscanStart; i < clampedFirst && sampled < visibleBudget; i++, sampled++)
                    SampleRow(i);

                var overscanEnd = Math.Min(count, clampedEnd + AutoFitVisibleOverscan);
                for (var i = clampedEnd; i < overscanEnd && sampled < visibleBudget; i++, sampled++)
                    SampleRow(i);

                if (sampled < maxSamples)
                {
                    var remaining = maxSamples - sampled;
                    var step = Math.Max(1, (count + remaining - 1) / remaining);
                    for (var i = 0; i < count && sampled < maxSamples; i += step, sampled++)
                        SampleRow(i);
                }
            }

            if (maxContentWidth > 0d)
            {
                var padding = column switch
                {
                    FileListColumn.Name => NameAutoFitPadding,
                    FileListColumn.Size => SizeAutoFitPadding,
                    _ => DetailAutoFitPadding
                };
                target = Math.Max(target, maxContentWidth + padding);
            }
        }

        return FileListColumnLayoutService.ClampWidth(column, target);
    }

    private TextEngine? ResolveTextEngine()
        => _lastTextEngine
           ?? _textLayoutCacheEngine
           ?? _fileNameLayoutCacheEngine
           ?? _styledTextCacheEngine;

    internal static string ResolveListSizeCellText(FileSystemEntry entry)
        => entry.IsVirtual || !entry.IsDirectory || entry.CachedFolderSizeBytes.HasValue
            ? entry.FormattedSize
            : "--";

    private static string GetColumnCellText(FileSystemEntry entry, FileListColumn column) => column switch
    {
        FileListColumn.Name => ResolveEntryDisplayName(entry),
        FileListColumn.Modified => entry.ModifiedText,
        FileListColumn.Size => ResolveListSizeCellText(entry),
        FileListColumn.Type => entry.KindText,
        FileListColumn.Created => entry.CreatedText,
        FileListColumn.Extension => entry.ExtensionText,
        _ => string.Empty
    };

    private static ParagraphStyle CreateSingleLineMeasureStyle(float fontSize, AwFontWeight weight) => new()
    {
        TextAlign = TextAlign.Left,
        MaxLines = 1,
        Ellipsis = null,
        TextStyle = new TextStyle
        {
            FontSize = fontSize,
            FontWeight = weight,
            Color = Color.FromRgb(0, 0, 0)
        }
    };

    private static double MeasureSingleLineTextWidth(
        string text,
        float fontSize,
        AwFontWeight weight,
        TextEngine? engine,
        ParagraphStyle? style)
    {
        if (string.IsNullOrEmpty(text)) return 0d;
        if (engine != null && style != null)
        {
            try
            {
                var layout = engine.CreateLayout(text, style, 100000f);
                var width = layout.Width;
                if (float.IsFinite(width) && width > 0f)
                    return Math.Ceiling(width);
            }
            catch
            {
                // Fall back to deterministic character-width measurement if engine is unavailable.
            }
        }
        return EstimateSingleLineTextWidth(text, fontSize, weight);
    }

    private static double EstimateSingleLineTextWidth(
        string text,
        float fontSize,
        AwFontWeight weight)
    {
        if (string.IsNullOrEmpty(text)) return 0d;
        var w = 0f;
        foreach (var ch in text)
        {
            w += ch >= '\u2E80'
                ? fontSize * 1.02f
                : (ch is 'W' or 'M' or '@' or '%'
                    ? fontSize * 0.85f
                    : (ch is 'i' or 'l' or 'I' or '.' or ' ' ? fontSize * 0.35f : fontSize * 0.58f));
        }
        if (weight == AwFontWeight.SemiBold || weight == AwFontWeight.Bold)
            w *= 1.04f;
        return Math.Ceiling(w);
    }

    private int HitTestSlot(Point pos)
    {
        var cx = pos.X;
        var cy = pos.Y + _scrollY;
        var contentPt = new Point(cx, cy);
        if (_useSectionLayout)
        {
            var headerSi = _sectionLayout.HitTestHeader(contentPt);
            if (headerSi >= 0)
                return _sectionLayout.GetSection(headerSi).FirstSlotIndex;
            var entryIdx = _sectionLayout.HitTestEntry(contentPt);
            return entryIdx >= 0 ? _sectionLayout.SlotIndexForEntry(entryIdx) : -1;
        }
        var startIdx = FindFirstSlotAtOrAfterTop(cy - _maxSlotHeight);
        var hit = -1;
        for (var i = startIdx; i < _slots.Count; i++)
        {
            var bounds = _slots[i].Bounds;
            if (bounds.Top > cy) break;
            if (bounds.Contains(contentPt))
                hit = i;
        }
        return hit;
    }

    // ------------------------------------------------------------------
    // Palette tokens (Light / Dark / Background-Themed 1:1 ThemeTokens.axaml)
    // ------------------------------------------------------------------

    private readonly record struct ListPalette(
        bool Dark,
        Color Primary,
        Color Secondary,
        Color Muted,
        Color TreeChevron,
        Color Stripe,
        Color HoverBg,
        Color SelectedBg,
        Color SelectedHoverBg,
        Color SelectedUnfocusedBg,
        Color FocusRing,
        Color DropBg,
        Color Divider,
        Color ThumbShadow,
        Color ScrollThumb);

    private static ListPalette ResolvePalette()
    {
        var dark = ThemeStylesheet.IsDark;
        var themed = ThemeStylesheet.IsThemedBackdrop;

        var primary = dark ? Color.FromRgb(236, 238, 242) : Color.FromRgb(29, 29, 31);
        var secondary = dark ? Color.FromRgb(184, 190, 200) : Color.FromRgb(74, 80, 90);
        var muted = dark ? Color.FromRgb(164, 170, 181) : Color.FromRgb(89, 96, 107);
        var treeChevron = FluentIcon.ResolveTreeChevronColor(dark);

        var stripe = themed
            ? (dark ? Color.FromRgba(32, 35, 41, 24) : Color.FromRgba(255, 255, 255, 36))
            : (dark ? Color.FromRgb(32, 35, 41) : Color.FromRgb(247, 248, 250));

        var hoverBg = themed
            ? (dark ? Color.FromRgba(255, 255, 255, 40) : Color.FromRgba(255, 255, 255, 61))
            : (dark ? Color.FromRgb(43, 48, 56) : Color.FromRgb(236, 238, 242));

        var selectedBg = themed
            ? (dark ? Color.FromRgba(104, 154, 230, 64) : Color.FromRgba(147, 185, 244, 48))
            : (dark ? Color.FromRgb(40, 62, 97) : Color.FromRgb(229, 238, 252));

        var selectedHoverBg = themed
            ? (dark ? Color.FromRgba(104, 154, 230, 88) : Color.FromRgba(147, 185, 244, 80))
            : (dark ? Color.FromRgb(50, 76, 116) : Color.FromRgb(216, 230, 250));

        var selectedUnfocusedBg = themed
            ? (dark ? Color.FromRgba(27, 29, 33, 40) : Color.FromRgba(255, 255, 255, 40))
            : (dark ? Color.FromRgb(36, 39, 45) : Color.FromRgb(243, 244, 246));

        var focusRing = dark ? Color.FromRgb(138, 180, 255) : Color.FromRgb(36, 99, 212);
        var dropBg = dark ? Color.FromRgb(40, 62, 97) : Color.FromRgb(229, 238, 252);
        var divider = themed
            ? (dark ? Color.FromRgba(255, 255, 255, 36) : Color.FromRgba(0, 0, 0, 24))
            : (dark ? Color.FromRgb(52, 57, 66) : Color.FromRgb(225, 228, 233));
        var thumbShadow = dark ? Color.FromRgba(0, 0, 0, 112) : Color.FromRgba(0, 0, 0, 40);
        var scrollThumb = dark ? Color.FromRgba(139, 142, 148, 180) : Color.FromRgba(201, 201, 201, 200);

        return new ListPalette(
            dark, primary, secondary, muted, treeChevron, stripe,
            hoverBg, selectedBg, selectedHoverBg, selectedUnfocusedBg,
            focusRing, dropBg, divider, thumbShadow, scrollThumb);
    }

    private Color ResolveSelectionFill(in ListPalette pal, bool isSelected, bool isHovered)
    {
        if (!isSelected) return pal.HoverBg;
        if (!IsPaneFocused) return pal.SelectedUnfocusedBg;
        return isHovered ? pal.SelectedHoverBg : pal.SelectedBg;
    }

    private bool IsEntryCut(FileSystemEntry entry)
        => entry.IsCut || CutPaths.Contains(entry.FullPath);

    private bool HasEntryFocusRing(FileSystemEntry entry)
        => ShowFocusRing
           && !string.IsNullOrEmpty(KeyboardFocusPath)
           && string.Equals(entry.FullPath, KeyboardFocusPath, StringComparison.Ordinal);

    private bool IsDropTarget(FileSystemEntry entry)
        => !string.IsNullOrEmpty(_dragOverPath)
           && string.Equals(entry.FullPath, _dragOverPath, StringComparison.Ordinal);

    // ------------------------------------------------------------------
    // Paint pipeline
    // ------------------------------------------------------------------

    private void Paint(DrawingSurfacePaintContext ctx)
        => PaintCore(ctx.TextEngine, ctx.DrawingContext, ctx.ContentBox.Width, ctx.ContentBox.Height);

    internal void PaintCore(TextEngine textEngine, DrawingContext dc, float width, float height)
    {
        SyncSurfaceIdentity();
        var traceStart = PaintTracePath != null ? Stopwatch.GetTimestamp() : 0L;
        var drawnCount = 0;

        _lastWidth = width;
        _lastHeight = height;
        _currentFrameTick = Environment.TickCount64;
        if (textEngine != null)
        {
            _lastTextEngine = textEngine;
            if (_textLayoutCacheEngine == null)
                _textLayoutCacheEngine = textEngine;
        }
        if (_subscribedSettings == null)
            SyncTruncationModeCache();
        if (_images != null)
        {
            _images.ThumbnailService = ThumbnailService;
            _images.FolderStyle = SvgIconCache.FolderStyle;
            _images.BeginRenderTick();
        }
        _inPaintCore = true;

        EnsureLayout(width);
        ApplyPendingScrollRestore(width, height);
        var maxScroll = Math.Max(0f, _contentHeight - height);
        if (_scrollY > maxScroll) _scrollY = maxScroll;

        var pal = ResolvePalette();

        dc.Save();
        dc.ClipRect(new Rect(0, 0, width, height), true);

        if (Entries.Count == 0)
        {
            DrawText(textEngine, dc, "此文件夹为空", 13, pal.Muted, Math.Max(0, width / 2 - 42), Math.Max(TopInset, height / 2 - 10), 200);
            _inPaintCore = false;
            dc.Restore();
            RecordPaintTrace(traceStart, 0);
            return;
        }

        // Lightweight 160ms directory enter transition
        var pushedDirLayer = false;
        if (_dirTransitionActive && !IsMorphActive)
        {
            var eased = MotionHelpers.EaseOutCubic(_dirTransitionProgress);
            var alpha = 0.25f + 0.75f * eased;
            var opts = new AwLayerOptions(alpha, AwBlendMode.SrcOver, null);
            dc.PushLayer(in opts);
            pushedDirLayer = true;
        }

        try
        {
            var columns = GetColumnLayoutCached(width);
            var effectiveHovered = ForcedHoverIndex ?? _hoveredSlotIndex;
            _deferredLiveFolders.Clear();

            var startIdx = FindFirstSlotAtOrAfterTop(_scrollY - _maxSlotHeight);
            if (IsMorphActive && _morphStarts != null)
            {
                drawnCount = PaintMorph(textEngine, dc, startIdx, height, effectiveHovered, in pal, columns);
            }
            else
            {
                var allowShadow = !_isSizing;
                for (var i = startIdx; i < SlotCount; i++)
                {
                    var slot = GetSlot(i);
                    var drawY = slot.Bounds.Top - _scrollY;
                    if (drawY > height) break;
                    if (drawY + slot.Bounds.Height < 0) continue;

                    drawnCount++;
                    if (slot.IsGroupHeader)
                    {
                        PaintGroupHeader(textEngine, dc, slot, drawY, width, in pal, i == effectiveHovered);
                        continue;
                    }

                    var entry = slot.Entry!;
                    var isSelected = string.Equals(entry.FullPath, SelectedPath, StringComparison.Ordinal)
                        || SelectedPaths.Contains(entry.FullPath);
                    var isHovered = i == effectiveHovered;
                    var isCut = IsEntryCut(entry);
                    var isDrop = IsDropTarget(entry);
                    var hasFocus = HasEntryFocusRing(entry);
                    var rect = new Rect(slot.Bounds.X, drawY, slot.Bounds.Width, slot.Bounds.Height);
                    if (Mode == ViewMode.Grid)
                    {
                        if (IsCardGrid)
                            RenderCardGridEntryAt(textEngine, dc, entry, DeflateRect(rect, 1f), isSelected, isHovered, isCut, isDrop, hasFocus, in pal, allowShadow, chromeAlpha: 1f, drawText: true);
                        else
                            PaintStandardGridCell(textEngine, dc, entry, rect, isSelected, isHovered, isCut, isDrop, hasFocus, in pal, allowShadow);
                    }
                    else
                    {
                        PaintListRow(textEngine, dc, entry, slot, rect, slot.GlobalRowIndex, isSelected, isHovered, isCut, isDrop, hasFocus, in pal, columns, allowShadow);
                    }
                }

                // Paint deferred live/expanded 3D folder icons on top of neighboring cells
                DrawDeferredLiveFolders(textEngine, dc, in pal);

                if (Mode == ViewMode.Grid && GridLayout == GridLayoutMode.Waterfall)
                    ScheduleWaterfallRatioScan(startIdx, _scrollY + height);
                ScheduleVisibleUpdate(forceDuringScroll: false);
            }
        }
        finally
        {
            _inPaintCore = false;
            if (pushedDirLayer)
                dc.PopLayer();
        }

        // Marquee rubber-band selection overlay (rgba(59,130,246,38) + 1px FocusRing + r=2px)
        if (_isMarquee && _marqueeActive)
        {
            var mStart = new Point(_marqueeStart.X, _marqueeStart.Y - _scrollY);
            var mEnd = new Point(_marqueeCurrent.X, _marqueeCurrent.Y - _scrollY);
            var mr = GetNormalizedRect(mStart, mEnd);
            if (mr.Width > 1 || mr.Height > 1)
            {
                var mrr = new RoundRect(mr, 2f);
                dc.FillRoundRect(in mrr, MarqueeFillColor);
                dc.StrokeRoundRect(in mrr, pal.FocusRing, new Stroke(1f));
            }
        }

        // Unified smooth animated scrollbar (4px faint idle -> 8px hover -> 9px pressed, respects TopInset)
        VerticalScrollBar.Paint(dc, width, height, TopInset, 0f, _scrollY, _contentHeight, pal.Dark);

        dc.Restore();
        RecordPaintTrace(traceStart, drawnCount);
    }

    // ------------------------------------------------------------------
    // Slot Morph renderer (1:1 ViewMotion.cs / FastFileList.RenderMorphEntries)
    // ------------------------------------------------------------------

    private int PaintMorph(
        TextEngine textEngine,
        DrawingContext dc,
        int startIdx,
        float viewHeight,
        int effectiveHovered,
        in ListPalette pal,
        FileListHeaderView.ColumnLayoutItem[] columns)
    {
        var t = MotionHelpers.EaseOutCubic(_morphProgress);
        var drawn = 0;

        if (IsCardGrid)
        {
            var chromeAlpha = _morphFromCardGrid ? 1f : Math.Clamp((t - 0.15f) / 0.65f, 0f, 1f);
            var appearScale = 0.94f + 0.06f * t;
            var drawMorphedText = _morphFromCardGrid || chromeAlpha >= 0.7f;
            _morphAppearCardIndices.Clear();

            for (var i = startIdx; i < SlotCount; i++)
            {
                var slot = GetSlot(i);
                var drawY = slot.Bounds.Top - _scrollY;
                if (drawY > viewHeight) break;
                if (drawY + slot.Bounds.Height < 0) continue;
                drawn++;
                if (slot.IsGroupHeader)
                {
                    PaintGroupHeader(textEngine, dc, slot, drawY, _lastWidth, in pal, i == effectiveHovered);
                    continue;
                }

                var entry = slot.Entry!;
                var targetCard = DeflateRect(new Rect(slot.Bounds.X, drawY, slot.Bounds.Width, slot.Bounds.Height), 1f);
                if (_morphStarts!.TryGetValue(entry.FullPath, out var start))
                {
                    var lerpedCard = MotionHelpers.LerpRect(start.Icon, targetCard, t);
                    var isSelected = string.Equals(entry.FullPath, SelectedPath, StringComparison.Ordinal) || SelectedPaths.Contains(entry.FullPath);
                    RenderCardGridEntryAt(textEngine, dc, entry, lerpedCard, isSelected, i == effectiveHovered, IsEntryCut(entry), IsDropTarget(entry), HasEntryFocusRing(entry), in pal, drawShadow: false, chromeAlpha: chromeAlpha, drawText: drawMorphedText);
                }
                else if (t > 0.01f)
                {
                    _morphAppearCardIndices.Add(i);
                }
            }

            if (_morphAppearCardIndices.Count > 0)
            {
                var opts = new AwLayerOptions(Math.Clamp(t, 0.01f, 1f), AwBlendMode.SrcOver, null);
                dc.PushLayer(in opts);
                try
                {
                    for (var k = 0; k < _morphAppearCardIndices.Count; k++)
                    {
                        var slot = GetSlot(_morphAppearCardIndices[k]);
                        var entry = slot.Entry!;
                        var targetCard = DeflateRect(new Rect(slot.Bounds.X, slot.Bounds.Top - _scrollY, slot.Bounds.Width, slot.Bounds.Height), 1f);
                        var cx = targetCard.X + targetCard.Width * 0.5f;
                        var cy = targetCard.Y + targetCard.Height * 0.5f;
                        dc.Save();
                        dc.Translate(cx, cy);
                        var sc = Matrix3x2.CreateScale(appearScale);
                        dc.Transform(in sc);
                        dc.Translate(-cx, -cy);
                        var isSelected = string.Equals(entry.FullPath, SelectedPath, StringComparison.Ordinal) || SelectedPaths.Contains(entry.FullPath);
                        RenderCardGridEntryAt(textEngine, dc, entry, targetCard, isSelected, false, IsEntryCut(entry), IsDropTarget(entry), false, in pal, drawShadow: false, chromeAlpha: 1f, drawText: false);
                        dc.Restore();
                    }
                }
                finally
                {
                    dc.PopLayer();
                }
            }
            return drawn;
        }

        var isGrid = Mode == ViewMode.Grid;
        var modeSwitched = isGrid != _morphFromGrid || _morphFromCardGrid;
        var startNameAlpha = modeSwitched ? Math.Clamp(1f - t / 0.38f, 0f, 1f) : 1f;
        var targetNameAlpha = modeSwitched ? Math.Clamp((t - 0.38f) / 0.42f, 0f, 1f) : 0f;
        var detailAlpha = Math.Clamp((t - 0.38f) / 0.42f, 0f, 1f);
        var gridMetrics = isGrid ? GetGridMetrics() : default;
        var iconPx = isGrid ? Math.Max(96, (int)(gridMetrics.IconSize * 2)) : 48;

        _morphItems.Clear();
        _morphAppearItems.Clear();

        var nameCol = FindNameColumn(columns);
        for (var i = startIdx; i < SlotCount; i++)
        {
            var slot = GetSlot(i);
            var drawY = slot.Bounds.Top - _scrollY;
            if (drawY > viewHeight) break;
            if (drawY + slot.Bounds.Height < 0) continue;
            drawn++;

            if (slot.IsGroupHeader)
            {
                PaintGroupHeader(textEngine, dc, slot, drawY, _lastWidth, in pal, i == effectiveHovered);
                continue;
            }

            var entry = slot.Entry!;
            var targetRow = new Rect(slot.Bounds.X, drawY, slot.Bounds.Width, slot.Bounds.Height);
            var treeIndent = Mode == ViewMode.Tree ? slot.TreeDepth * TreeIndentStep + TreeDisclosureSlotWidth : 0f;
            var targetIcon = isGrid
                ? new Rect(targetRow.X + (targetRow.Width - gridMetrics.IconSize) * 0.5f, targetRow.Y + StandardGridIconTop, gridMetrics.IconSize, gridMetrics.IconSize)
                : new Rect(nameCol.X + IconOffsetFromNameX + treeIndent, targetRow.Y + (RowHeight - ListIconSize) * 0.5f, ListIconSize, ListIconSize);

            if (!_morphStarts!.TryGetValue(entry.FullPath, out var start))
            {
                _morphAppearItems.Add((i, entry, targetRow, targetIcon));
                continue;
            }

            var lerpedRow = MotionHelpers.LerpRect(start.Row, targetRow, t);
            var lerpedIcon = MotionHelpers.LerpRect(start.Icon, targetIcon, t);
            var targetNameX = nameCol.X + NameTextOffsetFromNameX + treeIndent;
            var targetNameW = isGrid ? Math.Max(20f, gridMetrics.IconSize + StandardGridNameExtraWidth) : Math.Max(40f, nameCol.X + nameCol.Width - targetNameX - FileListHeaderView.CellPadX);
            var targetNameRect = isGrid
                ? new Rect(targetRow.X + (targetRow.Width - targetNameW) * 0.5f, targetRow.Y + gridMetrics.IconSize + StandardGridNameOffset, targetNameW, StandardGridTwoLineNameHeight)
                : new Rect(targetNameX, targetRow.Y + 7f, targetNameW, 16f);
            var lerpedNamePos = new Point(
                MathF.Round(start.Name.X + (targetNameRect.X - start.Name.X) * t),
                MathF.Round(start.Name.Y + (targetNameRect.Y - start.Name.Y) * t));
            var iconHl = isGrid
                ? MotionHelpers.LerpRect(start.IconHighlight, InflateRect(targetIcon, 8f), t)
                : DeflateRect(lerpedRow, ListHighlightInset);
            var nameHl = isGrid
                ? MotionHelpers.LerpRect(start.NameHighlight, new Rect(targetNameRect.X - 4f, targetNameRect.Y - 1f, targetNameRect.Width + 8f, targetNameRect.Height + 2f), t)
                : default;

            var isSelected = string.Equals(entry.FullPath, SelectedPath, StringComparison.Ordinal) || SelectedPaths.Contains(entry.FullPath);
            _morphItems.Add(new MorphDrawItem(
                i, entry, lerpedRow, lerpedIcon, iconHl, nameHl,
                lerpedNamePos, targetNameW, start.Name,
                isSelected, i == effectiveHovered, IsEntryCut(entry), IsDropTarget(entry), HasEntryFocusRing(entry),
                Mode == ViewMode.Tree && CanExpandTreeEntry(entry) && detailAlpha > 0.01f,
                slot.TreeDepth, slot.IsTreeExpanded, slot.GlobalRowIndex));
        }

        // Pass 1: Backgrounds & highlights (zero shadows during morph)
        for (var i = 0; i < _morphItems.Count; i++)
        {
            var item = _morphItems[i];
            var pushedCut = false;
            if (item.IsCut)
            {
                var cOpts = new AwLayerOptions(0.45f, AwBlendMode.SrcOver, null);
                dc.PushLayer(in cOpts);
                pushedCut = true;
            }
            try
            {
                if (isGrid)
                {
                    if (item.IsDropTarget || item.IsSelected || item.IsHovered)
                    {
                        var rr = new RoundRect(item.IconHighlight, RowCornerRadius);
                        var fill = item.IsDropTarget ? pal.DropBg : ResolveSelectionFill(in pal, item.IsSelected, item.IsHovered);
                        dc.FillRoundRect(in rr, fill);
                    }
                    if (item.HasFocusRing)
                    {
                        var rr = new RoundRect(item.IconHighlight, RowCornerRadius);
                        dc.StrokeRoundRect(in rr, pal.FocusRing, new Stroke(2f));
                    }
                }
                else
                {
                    var rr = new RoundRect(item.IconHighlight, ListRowCornerRadius);
                    if (item.IsSelected || item.IsHovered)
                        dc.FillRoundRect(in rr, ResolveSelectionFill(in pal, item.IsSelected, item.IsHovered));
                    else if (item.GlobalRowIndex % 2 == 1)
                        dc.FillRoundRect(in rr, pal.Stripe);
                    if (item.HasFocusRing)
                        DrawListFocusRing(dc, item.Row, pal.FocusRing);
                }
            }
            finally
            {
                if (pushedCut) dc.PopLayer();
            }
        }

        // Pass 2: Icons (shadows suppressed during morph)
        for (var i = 0; i < _morphItems.Count; i++)
        {
            var item = _morphItems[i];
            var bmp = GetDisplayBitmap(item.Entry, iconPx, out _);
            if (bmp?.NativeBitmap is not { } awBmp) continue;
            var pushedCut = false;
            if (item.IsCut)
            {
                var cOpts = new AwLayerOptions(0.45f, AwBlendMode.SrcOver, null);
                dc.PushLayer(in cOpts);
                pushedCut = true;
            }
            try
            {
                DrawBitmap(dc, awBmp, item.Icon, withShadow: false, pal.ThumbShadow);
                var isGridIcon = MathF.Min(item.Icon.Width, item.Icon.Height) >= 28f;
                DrawEntryCloudOverlay(dc, item.Entry, item.Icon, isGrid: isGridIcon);
                DrawStatusBadge(textEngine, dc, item.Entry, item.Icon, isGridIcon, ResolveStatusBadgeBorderColor(pal.Dark));
            }
            finally
            {
                if (pushedCut) dc.PopLayer();
            }
        }

        // Pass 3A: Outgoing source labels fading out cleanly
        if (startNameAlpha > 0.01f)
        {
            var opts = new AwLayerOptions(startNameAlpha, AwBlendMode.SrcOver, null);
            var pushed = startNameAlpha < 0.999f;
            if (pushed) dc.PushLayer(in opts);
            try
            {
                for (var i = 0; i < _morphItems.Count; i++)
                {
                    var item = _morphItems[i];
                    if (_editingEntry != null && string.Equals(_editingEntry.FullPath, item.Entry.FullPath, StringComparison.Ordinal)) continue;
                    var alphaColor = item.IsCut ? WithAlpha(pal.Primary, 0.45f) : pal.Primary;
                    var fromStandardGrid = _morphFromGrid && !_morphFromCardGrid;
                    var align = fromStandardGrid ? TextAlign.Center : TextAlign.Left;
                    DrawFileNameText(textEngine, dc, ResolveEntryDisplayName(item.Entry), _morphFromGrid ? 12f : 13f, alphaColor, item.NamePos.X, item.NamePos.Y, Math.Max(20f, item.StartNameRect.Width), align, AwFontWeight.Normal, maxLines: fromStandardGrid ? 2 : 1);
                }
            }
            finally
            {
                if (pushed) dc.PopLayer();
            }
        }

        // Pass 3B: Incoming target labels + tree disclosures + list detail columns fading in cleanly
        if ((modeSwitched && targetNameAlpha > 0.01f) || (!isGrid && detailAlpha > 0.01f))
        {
            var inAlpha = modeSwitched ? targetNameAlpha : detailAlpha;
            if (inAlpha > 0.01f)
            {
                var opts = new AwLayerOptions(Math.Clamp(inAlpha, 0.01f, 1f), AwBlendMode.SrcOver, null);
                var pushed = inAlpha < 0.999f;
                if (pushed) dc.PushLayer(in opts);
                try
                {
                    for (var i = 0; i < _morphItems.Count; i++)
                    {
                        var item = _morphItems[i];
                        var nameColor = item.IsCut ? WithAlpha(pal.Primary, 0.45f) : pal.Primary;
                        var mutedColor = item.IsCut ? WithAlpha(pal.Muted, 0.45f) : pal.Muted;
                        if (modeSwitched && (_editingEntry == null || !string.Equals(_editingEntry.FullPath, item.Entry.FullPath, StringComparison.Ordinal)))
                        {
                            var align = isGrid ? TextAlign.Center : TextAlign.Left;
                            var fs = isGrid ? (Density == global::MacExplorer.AwAUI.Controls.GridDensity.UltraCompact ? 11f : 12f) : 13f;
                            DrawFileNameText(textEngine, dc, ResolveEntryDisplayName(item.Entry), fs, nameColor, item.NamePos.X, item.NamePos.Y, item.NameWidth, align, AwFontWeight.Normal, maxLines: isGrid ? 2 : 1);
                        }
                        if (item.DrawDisclosure)
                        {
                            var depthOffset = item.TreeDepth * TreeIndentStep;
                            var chevronColor = item.IsCut ? WithAlpha(pal.TreeChevron, 0.45f) : pal.TreeChevron;
                            FluentIcon.DrawChevron(
                                dc,
                                item.IsTreeExpanded,
                                nameCol.X + depthOffset + TreeDisclosureSlotWidth * 0.5f,
                                item.Row.Y + RowHeight * 0.5f,
                                FluentIcon.TreeChevronSize,
                                chevronColor);
                        }
                        if (!isGrid && detailAlpha > 0.01f)
                        {
                            for (var c = 0; c < columns.Length; c++)
                            {
                                var col = columns[c];
                                switch (col.Key)
                                {
                                    case "Modified":
                                    {
                                        var (cellX, cellW, align) = ComputeDetailCellTextBox(col);
                                        DrawText(textEngine, dc, item.Entry.ModifiedText, 12f, mutedColor, cellX, item.Row.Y + 8f, cellW, align);
                                        break;
                                    }
                                    case "Size":
                                    {
                                        var (cellX, cellW, align) = ComputeDetailCellTextBox(col);
                                        DrawText(textEngine, dc, ResolveListSizeCellText(item.Entry), 12f, mutedColor, cellX, item.Row.Y + 8f, cellW, align);
                                        break;
                                    }
                                    case "Type":
                                    {
                                        var (cellX, cellW, align) = ComputeDetailCellTextBox(col);
                                        DrawText(textEngine, dc, item.Entry.KindText, 12f, mutedColor, cellX, item.Row.Y + 8f, cellW, align);
                                        break;
                                    }
                                    case "Created":
                                    {
                                        var (cellX, cellW, align) = ComputeDetailCellTextBox(col);
                                        DrawText(textEngine, dc, item.Entry.CreatedText, 12f, mutedColor, cellX, item.Row.Y + 8f, cellW, align);
                                        break;
                                    }
                                    case "Extension":
                                    {
                                        var (cellX, cellW, align) = ComputeDetailCellTextBox(col);
                                        DrawText(textEngine, dc, item.Entry.ExtensionText, 12f, mutedColor, cellX, item.Row.Y + 8f, cellW, align);
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                finally
                {
                    if (pushed) dc.PopLayer();
                }
            }
        }

        // Pass 4: Newly appearing unmatched items batched in 1 shared opacity layer (scale 0.92 + 0.08*t)
        if (_morphAppearItems.Count > 0 && t > 0.01f)
        {
            var scale = 0.92f + 0.08f * t;
            var opts = new AwLayerOptions(Math.Clamp(t, 0.01f, 1f), AwBlendMode.SrcOver, null);
            dc.PushLayer(in opts);
            try
            {
                for (var i = 0; i < _morphAppearItems.Count; i++)
                {
                    var (_, entry, row, icon) = _morphAppearItems[i];
                    var cx = icon.X + icon.Width * 0.5f;
                    var cy = icon.Y + icon.Height * 0.5f;
                    dc.Save();
                    dc.Translate(cx, cy);
                    var sc = Matrix3x2.CreateScale(scale);
                    dc.Transform(in sc);
                    dc.Translate(-cx, -cy);
                    var bmp = GetDisplayBitmap(entry, iconPx, out _);
                    if (bmp?.NativeBitmap is { } awBmp)
                        DrawBitmap(dc, awBmp, icon, withShadow: false, pal.ThumbShadow);
                    dc.Restore();
                    if (isGrid)
                    {
                        var gw = Math.Max(20f, gridMetrics.IconSize + StandardGridNameExtraWidth);
                        DrawFileNameText(textEngine, dc, ResolveEntryDisplayName(entry), StandardGridFontSize, pal.Primary, row.X + (row.Width - gw) * 0.5f, row.Y + gridMetrics.IconSize + StandardGridNameOffset, gw, TextAlign.Center, AwFontWeight.Normal, maxLines: 2);
                    }
                    else
                        DrawFileNameText(textEngine, dc, ResolveEntryDisplayName(entry), 13f, pal.Primary, nameCol.X + NameTextOffsetFromNameX, row.Y + 7f, Math.Max(40f, nameCol.Width - NameTextOffsetFromNameX - FileListHeaderView.CellPadX));
                }
            }
            finally
            {
                dc.PopLayer();
            }
        }

        return drawn;
    }

    // ------------------------------------------------------------------
    // Element renderers
    // ------------------------------------------------------------------

    private void RecordPaintTrace(long startTimestamp, int drawnCount)
    {
        if (PaintTracePath == null || startTimestamp == 0) return;
        var ms = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
        var sb = _paintTraceBuffer ??= new StringBuilder(4096);
        sb.Append("{\"ms\":")
          .Append(ms.ToString("0.000", CultureInfo.InvariantCulture))
          .Append(",\"slots\":")
          .Append(SlotCount)
          .Append(",\"drawn\":")
          .Append(drawnCount)
          .Append(",\"mode\":\"")
          .Append(Mode)
          .Append("\"}\n");
        if (++_paintTraceCount >= 64)
            FlushPaintTrace();
    }

    private void FlushPaintTrace()
    {
        if (PaintTracePath == null || _paintTraceBuffer == null || _paintTraceBuffer.Length == 0) return;
        try
        {
            File.AppendAllText(PaintTracePath, _paintTraceBuffer.ToString());
        }
        catch { }
        _paintTraceBuffer.Clear();
        _paintTraceCount = 0;
    }

    private void PaintGroupHeader(
        TextEngine textEngine,
        DrawingContext dc,
        LayoutSlot slot,
        float drawY,
        float width,
        in ListPalette pal,
        bool isHovered)
    {
        _ = isHovered;
        var contentY = drawY + 6f;
        var rawTitle = slot.GroupTitle ?? string.Empty;
        var title = LocalizationText.Get(rawTitle);
        const float titleX = 14f;
        var maxHeaderW = Math.Max(1f, width - 28f);
        var titleLayout = GetOrCreateStyledLayout(textEngine, title, 12f, maxHeaderW, TextAlign.Left, AwFontWeight.SemiBold);
        var titleY = contentY + MathF.Round((GroupMinHeight - MathF.Ceiling(titleLayout.Height)) * 0.5f);
        titleLayout.Paint(dc, new Point(titleX, titleY), pal.Secondary);

        var displayedCount = slot.GroupDisplayCount >= 0 ? slot.GroupDisplayCount : slot.GroupCount;
        var countText = "· " + LocalizationText.Get("{0} 项", displayedCount);
        var countX = titleX + MathF.Ceiling(titleLayout.Width) + 6f;
        var countLayout = GetOrCreateStyledLayout(textEngine, countText, 11f, maxHeaderW, TextAlign.Left, AwFontWeight.Normal);
        var countY = contentY + MathF.Round((GroupMinHeight - MathF.Ceiling(countLayout.Height)) * 0.5f);
        countLayout.Paint(dc, new Point(countX, countY), pal.Muted);

        var lineX = countX + MathF.Ceiling(countLayout.Width) + 10f;
        if (lineX < width - 14f)
            dc.FillRect(new Rect(lineX, contentY + MathF.Round((GroupMinHeight - 1f) * 0.5f), width - 14f - lineX, 1f), pal.Divider);
    }

    /// <summary>
    /// Computes the right boundary of List/Tree rows matching legacy Controls/FastFileList.cs
    /// ContentRight (the right edge of the last visible column, preserving the 13px right inset /
    /// scrollbar breathing room).
    /// </summary>
    internal static float ComputeListRowRight(
        float viewportWidth,
        IReadOnlyList<FileListHeaderView.ColumnLayoutItem> columns)
    {
        if (columns.Count > 0)
        {
            var last = columns[^1];
            return MathF.Min(viewportWidth, MathF.Max(0f, last.X + last.Width));
        }
        return MathF.Max(0f, viewportWidth - Inset);
    }

    internal static Rect ComputeListRowHighlightRect(Rect rowRect)
        => DeflateRect(rowRect, ListHighlightInset);

    /// <summary>
    /// Computes List/Tree detail cell text origin, width, and alignment matching legacy
    /// Controls/FastFileListLayout.cs FastFileListDetailColumn (Left + 0, Width - 8 for left-aligned
    /// columns; right edge at Left + Width - 12 for Size).
    /// </summary>
    internal static (float X, float MaxWidth, TextAlign Align) ComputeDetailCellTextBox(
        FileListHeaderView.ColumnLayoutItem column)
    {
        var isSize = string.Equals(column.Key, "Size", StringComparison.OrdinalIgnoreCase);
        var rightPad = isSize ? 12f : 8f;
        return (column.X, MathF.Max(1f, column.Width - rightPad), isSize ? TextAlign.Right : TextAlign.Left);
    }

    /// <summary>
    /// Aspect-ratio-preserving destination rect centered within <paramref name="bounds"/>,
    /// matching legacy Controls/FastFileList.cs DrawIcon.
    /// </summary>
    internal static Rect ComputeUniformThumbnailRect(Rect bounds, float imageWidth, float imageHeight)
    {
        if (bounds.Width <= 0f || bounds.Height <= 0f || imageWidth <= 0f || imageHeight <= 0f)
            return bounds;
        var scale = MathF.Min(bounds.Width / imageWidth, bounds.Height / imageHeight);
        var w = imageWidth * scale;
        var h = imageHeight * scale;
        return new Rect(
            bounds.X + (bounds.Width - w) * 0.5f,
            bounds.Y + (bounds.Height - h) * 0.5f,
            w,
            h);
    }

    private static void DrawListFocusRing(DrawingContext dc, Rect rect, Color focusRing)
    {
        var outer = new RoundRect(ComputeListRowHighlightRect(rect), ListRowCornerRadius);
        dc.StrokeRoundRect(in outer, focusRing, new Stroke(1f));
        var inner = new RoundRect(DeflateRect(rect, 1f), RowCornerRadius);
        dc.StrokeRoundRect(in inner, focusRing, new Stroke(2f));
    }

    private void PaintListRow(
        TextEngine textEngine,
        DrawingContext dc,
        FileSystemEntry entry,
        LayoutSlot slot,
        Rect rect,
        int globalRowIndex,
        bool isSelected,
        bool isHovered,
        bool isCut,
        bool isDropTarget,
        bool hasFocusRing,
        in ListPalette pal,
        FileListHeaderView.ColumnLayoutItem[] columns,
        bool allowShadow)
    {
        var rowRect = ComputeListRowHighlightRect(rect);
        var rr = new RoundRect(rowRect, ListRowCornerRadius);
        if (isSelected || isHovered)
            dc.FillRoundRect(in rr, ResolveSelectionFill(in pal, isSelected, isHovered));
        else if (globalRowIndex % 2 == 1)
            dc.FillRoundRect(in rr, pal.Stripe);

        if (hasFocusRing)
            DrawListFocusRing(dc, rect, pal.FocusRing);

        var pushedCut = false;
        if (isCut)
        {
            var opts = new AwLayerOptions(0.45f, AwBlendMode.SrcOver, null);
            dc.PushLayer(in opts);
            pushedCut = true;
        }

        try
        {
            var nameCol = FindNameColumn(columns);
            var treeIndent = 0f;
            if (Mode == ViewMode.Tree)
            {
                var depthOffset = slot.TreeDepth * TreeIndentStep;
                if (CanExpandTreeEntry(entry))
                {
                    FluentIcon.DrawChevron(
                        dc,
                        slot.IsTreeExpanded,
                        nameCol.X + depthOffset + TreeDisclosureSlotWidth * 0.5f,
                        rect.Y + RowHeight * 0.5f,
                        FluentIcon.TreeChevronSize,
                        pal.TreeChevron);
                }
                treeIndent = depthOffset + TreeDisclosureSlotWidth;
            }

            var iconDest = new Rect(nameCol.X + IconOffsetFromNameX + treeIndent, rect.Y + (RowHeight - ListIconSize) * 0.5f, ListIconSize, ListIconSize);
            var isEditing = _editingEntry != null && string.Equals(_editingEntry.FullPath, entry.FullPath, StringComparison.Ordinal);

            // Exact DropBrush fill over icon + name + detail content bounds in List/Tree
            if (isDropTarget)
            {
                dc.FillRect(new Rect(iconDest.X - 2f, rect.Y + 4f, iconDest.Width + 4f, 22f), pal.DropBg);
                for (var c = 0; c < columns.Length; c++)
                {
                    var col = columns[c];
                    if (col.Key == "Name" && !isEditing)
                    {
                        var tx = col.X + NameTextOffsetFromNameX + treeIndent;
                        var maxW = Math.Max(20f, col.X + col.Width - tx - FileListHeaderView.CellPadX);
                        var layout = GetOrCreateFileNameLayout(textEngine, ResolveEntryDisplayName(entry), 13f, maxW, TextAlign.Left);
                        dc.FillRect(new Rect(tx - 2f, rect.Y + 4f, Math.Min(maxW, MathF.Ceiling(layout.Width)) + 4f, 22f), pal.DropBg);
                    }
                    else if (col.Key is "Modified" or "Size" or "Type" or "Created" or "Extension")
                    {
                        var cellText = col.Key switch
                        {
                            "Modified" => entry.ModifiedText,
                            "Size" => ResolveListSizeCellText(entry),
                            "Type" => entry.KindText,
                            "Created" => entry.CreatedText,
                            "Extension" => entry.ExtensionText,
                            _ => string.Empty
                        };
                        if (!string.IsNullOrEmpty(cellText))
                        {
                            var (cellX, maxW, align) = ComputeDetailCellTextBox(col);
                            var layout = GetOrCreateCachedLayout(textEngine, cellText, 12f, maxW, align);
                            var cellW = Math.Min(maxW, MathF.Ceiling(layout.Width));
                            var dx = align == TextAlign.Right
                                ? cellX + maxW - cellW
                                : cellX;
                            dc.FillRect(new Rect(dx - 2f, rect.Y + 4f, cellW + 4f, 22f), pal.DropBg);
                        }
                    }
                }
            }

            var textX = nameCol.X + NameTextOffsetFromNameX + treeIndent;
            var textW = Math.Max(40f, nameCol.X + nameCol.Width - textX - FileListHeaderView.CellPadX);
            var rowText = GetOrCreateRowText(textEngine, entry, textW, 13f, columns, isGrid: false, isCardGrid: false, maxLines: 1, AwFontWeight.Normal);

            if (!TryDeferLiveFolder(entry, isHovered, iconDest, 48))
            {
                var icon = GetDisplayBitmapCached(rowText, entry, 48, out var isPhotoThumb);
                if (icon?.NativeBitmap is { } awBmp)
                    DrawBitmap(dc, awBmp, iconDest, allowShadow && isPhotoThumb, pal.ThumbShadow);
                else
                    DrawIconFallback(dc, entry, iconDest, in pal);
                DrawEntryCloudOverlay(dc, entry, iconDest, isGrid: false);
                DrawStatusBadge(textEngine, dc, entry, iconDest, isGrid: false, ResolveStatusBadgeBorderColor(pal.Dark));
            }
            for (var c = 0; c < columns.Length; c++)
            {
                var col = columns[c];
                switch (col.Key)
                {
                    case "Name":
                        if (!isEditing)
                            rowText.Name.Paint(dc, new Point(textX, rect.Y + 7f), pal.Primary);
                        break;
                    case "Modified":
                        if (rowText.Modified is { } modLayout)
                        {
                            var (cellX, _, _) = ComputeDetailCellTextBox(col);
                            modLayout.Paint(dc, new Point(cellX, rect.Y + 8f), pal.Muted);
                        }
                        break;
                    case "Size":
                        if (rowText.Size is { } sizeLayout)
                        {
                            var (cellX, _, _) = ComputeDetailCellTextBox(col);
                            sizeLayout.Paint(dc, new Point(cellX, rect.Y + 8f), pal.Muted);
                        }
                        break;
                    case "Type":
                        if (rowText.Kind is { } kindLayout)
                        {
                            var (cellX, _, _) = ComputeDetailCellTextBox(col);
                            kindLayout.Paint(dc, new Point(cellX, rect.Y + 8f), pal.Muted);
                        }
                        break;
                    case "Created":
                        if (rowText.Created is { } createdLayout)
                        {
                            var (cellX, _, _) = ComputeDetailCellTextBox(col);
                            createdLayout.Paint(dc, new Point(cellX, rect.Y + 8f), pal.Muted);
                        }
                        break;
                    case "Extension":
                        if (rowText.Extension is { } extLayout)
                        {
                            var (cellX, _, _) = ComputeDetailCellTextBox(col);
                            extLayout.Paint(dc, new Point(cellX, rect.Y + 8f), pal.Muted);
                        }
                        break;
                }
            }
        }
        finally
        {
            if (pushedCut) dc.PopLayer();
        }
    }

    internal static bool ShouldRenderStandardGridVirtualCount(FileSystemEntry entry, bool isEditing)
        => entry.IsVirtual
           && !string.IsNullOrEmpty(entry.VirtualCountText)
           && (!isEditing || IsStrictVirtualFaceEntry(entry));

    internal static float ComputeStandardGridVirtualCountY(float textY, float nameHeight)
        => textY + nameHeight + StandardGridVirtualCountTopGap;

    private void PaintStandardGridCell(
        TextEngine textEngine,
        DrawingContext dc,
        FileSystemEntry entry,
        Rect rect,
        bool isSelected,
        bool isHovered,
        bool isCut,
        bool isDropTarget,
        bool hasFocusRing,
        in ListPalette pal,
        bool allowShadow)
    {
        var m = GetGridMetrics();
        var iconX = rect.X + (rect.Width - m.IconSize) * 0.5f;
        var iconY = rect.Y + StandardGridIconTop;
        var dest = new Rect(iconX, iconY, m.IconSize, m.IconSize);
        var iconTarget = InflateRect(dest, 8f);
        var textY = rect.Y + m.IconSize + StandardGridNameOffset;
        var nameMaxW = Math.Max(20f, m.IconSize + StandardGridNameExtraWidth);
        var rowText = GetOrCreateRowText(textEngine, entry, nameMaxW, StandardGridFontSize, [], isGrid: true, isCardGrid: false, maxLines: 2, AwFontWeight.Normal);
        var nameLayout = rowText.Name;
        var nameW = Math.Min(nameMaxW, rowText.NameCeilW);
        var nameH = rowText.NameCeilH;
        var nameX = MathF.Round(rect.X + (rect.Width - nameW) * 0.5f);
        var nameTarget = new Rect(nameX - 4f, textY - 1f, nameW + 8f, nameH + 2f);
        var isEditing = _editingEntry != null && IsSameRenameIdentity(_editingEntry, entry);

        var pushedCut = false;
        if (isCut)
        {
            var opts = new AwLayerOptions(0.45f, AwBlendMode.SrcOver, null);
            dc.PushLayer(in opts);
            pushedCut = true;
        }

        try
        {
            // Separate icon & name targets (1:1 legacy Controls/FastFileList.cs RenderGridEntry):
            // Hovering the icon ONLY highlights the icon box (never the filename below);
            // selection and drop highlights cover both icon and name.
            var iconHovered = ForcedHoverIndex.HasValue
                ? isHovered
                : (_pointerLocal is { } ptI && iconTarget.Contains(ptI));
            var nameHovered = !ForcedHoverIndex.HasValue
                && !isEditing
                && _pointerLocal is { } ptN
                && nameTarget.Contains(ptN);

            if (isDropTarget || isSelected || iconHovered)
            {
                var iconFill = isDropTarget ? pal.DropBg : ResolveSelectionFill(in pal, isSelected, iconHovered);
                var iconRr = new RoundRect(iconTarget, RowCornerRadius);
                dc.FillRoundRect(in iconRr, iconFill);
            }
            if (!isEditing && (isDropTarget || isSelected || nameHovered))
            {
                var nameFill = isDropTarget ? pal.DropBg : ResolveSelectionFill(in pal, isSelected, nameHovered);
                var nameRr = new RoundRect(nameTarget, 4f);
                dc.FillRoundRect(in nameRr, nameFill);
            }

            if (hasFocusRing)
            {
                var iconRr = new RoundRect(iconTarget, RowCornerRadius);
                dc.StrokeRoundRect(in iconRr, pal.FocusRing, new Stroke(2f));
                if (!isEditing)
                {
                    var nameRr = new RoundRect(nameTarget, 4f);
                    dc.StrokeRoundRect(in nameRr, pal.FocusRing, new Stroke(2f));
                }
            }

            var iconPx = Math.Max(96, (int)(m.IconSize * 2));
            if (!TryDeferLiveFolder(entry, isHovered, dest, iconPx))
            {
                var bmp = GetDisplayBitmapCached(rowText, entry, iconPx, out var isPhotoThumb);
                if (bmp?.NativeBitmap is { } awBmp)
                    DrawBitmap(dc, awBmp, dest, allowShadow && isPhotoThumb, pal.ThumbShadow);
                else
                    DrawIconFallback(dc, entry, dest, in pal);
                DrawEntryCloudOverlay(dc, entry, dest, isGrid: true);
                DrawStatusBadge(textEngine, dc, entry, dest, isGrid: true, ResolveStatusBadgeBorderColor(pal.Dark));
            }

            if (!isEditing)
                nameLayout.Paint(dc, new Point(nameX, textY), pal.Primary);

            if (ShouldRenderStandardGridVirtualCount(entry, isEditing))
            {
                var countMaxW = nameMaxW + 8f;
                var countX = MathF.Round(rect.X + (rect.Width - countMaxW) * 0.5f);
                var countY = ComputeStandardGridVirtualCountY(textY, nameH);
                DrawText(textEngine, dc, entry.VirtualCountText, 10f, pal.Muted, countX, countY, countMaxW, TextAlign.Center);
            }
        }
        finally
        {
            if (pushedCut) dc.PopLayer();
        }
    }

    // ------------------------------------------------------------------
    // CardGrid & Equal-Height Waterfall card renderer (1:1 FastFileList.CardGrid.cs)
    // ------------------------------------------------------------------

    private static Rect CardCaptionBounds(Rect card)
    {
        var bandH = Math.Min(card.Height, card.Height <= 96f ? 22f : 26f);
        return new Rect(card.X, card.Bottom - bandH, card.Width, bandH);
    }

    private static Rect CardIconBounds(Rect card, bool showCaption)
    {
        var captionReserve = showCaption ? (card.Height <= 96f ? 18f : 22f) : 0f;
        var areaH = Math.Max(16f, card.Height - captionReserve);
        var edge = Math.Clamp(Math.Min(card.Width, areaH) * 0.64f, 18f, 128f);
        return new Rect(
            card.X + (card.Width - edge) * 0.5f,
            card.Y + (areaH - edge) * 0.5f,
            edge,
            edge);
    }

    private static string ResolveCardFormatBadge(FileSystemEntry entry)
    {
        if (entry.IsDirectory || entry.IsVirtual) return string.Empty;
        var ext = string.IsNullOrEmpty(entry.Extension) ? Path.GetExtension(entry.Name) : entry.Extension;
        if (string.IsNullOrEmpty(ext)) return string.Empty;
        var trimmed = ext.TrimStart('.').ToUpperInvariant();
        if (trimmed.Length == 0 || trimmed.Length > 5) return string.Empty;
        return trimmed == "JPG" ? "JPEG" : trimmed;
    }

    private void RenderCardGridEntryAt(
        TextEngine textEngine,
        DrawingContext dc,
        FileSystemEntry entry,
        Rect card,
        bool isSelected,
        bool isHovered,
        bool isCut,
        bool isDropTarget,
        bool hasFocusRing,
        in ListPalette pal,
        bool drawShadow,
        float chromeAlpha,
        bool drawText)
    {
        if (card.Width <= 1f || card.Height <= 1f) return;

        var radius = GetCardCornerRadius();
        var shape = new RoundRect(card, radius);
        var matte = pal.Dark ? CardDarkMatte : CardLightMatte;

        var pushedCut = false;
        if (isCut)
        {
            var opts = new AwLayerOptions(0.45f, AwBlendMode.SrcOver, null);
            dc.PushLayer(in opts);
            pushedCut = true;
        }

        try
        {
            // Shadows (suppressed during morph & sizing)
            if (drawShadow)
            {
                if (isSelected)
                {
                    dc.DrawBoxShadow(in shape, in CardSelectedShadowPrimary);
                    dc.DrawBoxShadow(in shape, in CardSelectedShadowAmbient);
                }
                else if (isHovered)
                {
                    dc.DrawBoxShadow(in shape, in CardHoverShadowPrimary);
                    dc.DrawBoxShadow(in shape, in CardHoverShadowAmbient);
                }
            }

            // Matte background
            if (chromeAlpha >= 0.999f)
            {
                dc.FillRoundRect(in shape, matte);
            }
            else if (chromeAlpha > 0.01f)
            {
                var mOpts = new AwLayerOptions(chromeAlpha, AwBlendMode.SrcOver, null);
                dc.PushLayer(in mOpts);
                try { dc.FillRoundRect(in shape, matte); }
                finally { dc.PopLayer(); }
            }

            var reqPx = Math.Clamp((int)(Math.Max(card.Width, card.Height) * 1.5f), 96, 256);
            var isEditing = _editingEntry != null && string.Equals(_editingEntry.FullPath, entry.FullPath, StringComparison.Ordinal);
            var showCaption = drawText && card.Height >= 42f && !isEditing;

            // Fetch display bitmap (thumbnail vs icon) via RowText cache
            var fontSize = card.Height <= 96f ? 10.5f : card.Height <= 140f ? 11.5f : 12.5f;
            var padX = card.Width <= 64f ? 4f : 8f;
            var textMaxW = Math.Max(1f, card.Width - padX * 2f);
            var cardRowText = GetOrCreateRowText(textEngine, entry, textMaxW, fontSize, [], isGrid: true, isCardGrid: true, maxLines: 1, AwFontWeight.Medium);

            var isDir = entry.IsDirectory && !entry.IsApplication;
            Avalonia.Media.Imaging.Bitmap? bmp = null;
            var isFullBleedThumb = false;
            var iconRect = CardIconBounds(card, card.Height >= 42f && !isEditing);
            var deferredFolder = !isDir ? false : TryDeferLiveFolder(entry, isHovered, iconRect, reqPx);
            if (!deferredFolder)
            {
                bmp = GetDisplayBitmapCached(cardRowText, entry, reqPx, out var isPhotoThumb);
                isFullBleedThumb = bmp != null && isPhotoThumb && !isDir;
            }

            // Clip inside rounded card for full-bleed photo, selected tint, drop fill, badge & caption
            dc.Save();
            dc.ClipRoundRect(in shape, true);
            try
            {
                if (isFullBleedThumb && bmp?.NativeBitmap is { } thumbBmp)
                {
                    DrawCardFilledImage(dc, thumbBmp, card);
                }
                else if (!deferredFolder && bmp?.NativeBitmap is { } iconBmp && iconBmp.Width > 0 && iconBmp.Height > 0)
                {
                    var scale = Math.Min(iconRect.Width / iconBmp.Width, iconRect.Height / iconBmp.Height);
                    var dw = iconBmp.Width * scale;
                    var dh = iconBmp.Height * scale;
                    var dst = new Rect(
                        iconRect.X + (iconRect.Width - dw) * 0.5f,
                        iconRect.Y + (iconRect.Height - dh) * 0.5f,
                        dw,
                        dh);
                    dc.DrawImage(iconBmp, dst, ImageSampling.Linear, 1f);
                }

                if (entry.IsCloudDownloading)
                {
                    var waveBounds = isFullBleedThumb ? card : iconRect;
                    CloudIconOverlay.DrawWaveOverlay(
                        dc,
                        waveBounds,
                        _cloudWavePhase,
                        CloudIconOverlay.ResolveAccentColor(ThemeStylesheet.IsDark),
                        isCompact: MathF.Min(waveBounds.Width, waveBounds.Height) < 28f);
                }
                else if (entry.IsCloudOnly && card.Width >= 28f && card.Height >= 28f)
                {
                    var badgeBounds = isFullBleedThumb ? DeflateRect(card, 6f) : iconRect;
                    CloudIconOverlay.DrawCloudBadge(
                        dc,
                        badgeBounds,
                        isLarge: MathF.Min(badgeBounds.Width, badgeBounds.Height) >= 36f,
                        isDark: ThemeStylesheet.IsDark,
                        avoidTopRight: entry.HasStatusBadge);
                }

                if (isSelected)
                    dc.FillRect(card, CardSelectedTint);
                if (isDropTarget)
                    dc.FillRect(card, pal.DropBg);

                if (drawText && chromeAlpha > 0.01f)
                {
                    var pushedChrome = false;
                    if (chromeAlpha < 0.999f)
                    {
                        var chOpts = new AwLayerOptions(chromeAlpha, AwBlendMode.SrcOver, null);
                        dc.PushLayer(in chOpts);
                        pushedChrome = true;
                    }
                    try
                    {
                        // Top-left format badge for cards >= 56x56 (cached on RowText)
                        if (card.Width >= 56f && card.Height >= 56f && cardRowText.CardBadge is { } badgeLayout)
                        {
                            var maxBadgeW = Math.Max(0f, card.Width - (entry.HasStatusBadge ? 34f : 14f));
                            if (maxBadgeW >= 24f)
                            {
                                var badgeW = Math.Min(maxBadgeW, cardRowText.CardBadgeW + 10f);
                                var badgeRect = new Rect(card.X + 6f, card.Y + 6f, badgeW, 16f);
                                var badgeRr = new RoundRect(badgeRect, 4f);
                                dc.FillRoundRect(in badgeRr, CardTypeBadgeFill);
                                badgeLayout.Paint(dc, new Point(badgeRect.X + 5f, badgeRect.Y + (badgeRect.Height - cardRowText.CardBadgeH) * 0.5f), Color.FromRgb(255, 255, 255));
                            }
                        }

                        // Bottom caption: gradient + white ink on photo thumbnails; centered theme ink on icon cards
                        if (showCaption && card.Width >= 28f)
                        {
                            var captionLayout = cardRowText.Name;
                            if (isFullBleedThumb)
                            {
                                var useSmallGrad = card.Height <= 96f;
                                var gradH = Math.Min(card.Height, useSmallGrad ? 26f : 34f);
                                var bandY = card.Bottom - gradH;
                                dc.Save();
                                dc.Translate(card.X, bandY);
                                dc.FillRect(new Rect(0f, 0f, card.Width, gradH), useSmallGrad ? CardNameGradientPaint26 : CardNameGradientPaint34);
                                dc.Restore();
                                var bottomPad = useSmallGrad ? 4f : 5f;
                                captionLayout.Paint(dc, new Point(card.X + padX, card.Bottom - cardRowText.NameCeilH - bottomPad), Color.FromRgb(255, 255, 255));
                            }
                            else
                            {
                                var bottomPad = card.Height <= 96f ? 4f : 6f;
                                var tx = card.X + Math.Max(padX, MathF.Round((card.Width - Math.Min(textMaxW, cardRowText.NameCeilW)) * 0.5f));
                                captionLayout.Paint(dc, new Point(tx, card.Bottom - cardRowText.NameCeilH - bottomPad), pal.Primary);
                            }
                        }

                        // Top-right status badge (Git or plugin decoration) inside card.
                        if (entry.HasStatusBadge && card.Width >= 40f && card.Height >= 40f)
                        {
                            const float badgeSize = 16f;
                            var badgeRect = new Rect(card.Right - badgeSize - 6f, card.Y + 6f, badgeSize, badgeSize);
                            DrawStatusBadgeRect(textEngine, dc, entry, badgeRect, stroke: 1.5f, fontSize: 9f, ResolveStatusBadgeBorderColor(pal.Dark));
                        }
                    }
                    finally
                    {
                        if (pushedChrome) dc.PopLayer();
                    }
                }
            }
            finally
            {
                dc.Restore();
            }

            // Outer borders & selection/focus ring
            if (isSelected)
            {
                var outerRr = new RoundRect(DeflateRect(card, 1f), radius);
                dc.StrokeRoundRect(in outerRr, CardSelectedOuterBorder, new Stroke(2f));
                var innerRr = new RoundRect(DeflateRect(card, 2.5f), Math.Max(0f, radius - 2f));
                dc.StrokeRoundRect(in innerRr, CardSelectedInnerBorder, new Stroke(1f));
            }
            else if (chromeAlpha > 0.01f && (isHovered || Density != global::MacExplorer.AwAUI.Controls.GridDensity.UltraCompact))
            {
                var borderRr = new RoundRect(DeflateRect(card, 0.5f), radius);
                var strokeColor = isHovered ? CardHoverBorder : (pal.Dark ? CardDarkHairline : CardLightHairline);
                var strokeW = isHovered ? 1.5f : 1f;
                if (chromeAlpha >= 0.999f)
                {
                    dc.StrokeRoundRect(in borderRr, strokeColor, new Stroke(strokeW));
                }
                else
                {
                    var bOpts = new AwLayerOptions(chromeAlpha, AwBlendMode.SrcOver, null);
                    dc.PushLayer(in bOpts);
                    try { dc.StrokeRoundRect(in borderRr, strokeColor, new Stroke(strokeW)); }
                    finally { dc.PopLayer(); }
                }
            }

            if (drawShadow && hasFocusRing)
            {
                var fRr = new RoundRect(DeflateRect(card, 0.5f), radius);
                dc.StrokeRoundRect(in fRr, pal.FocusRing, new Stroke(2f));
            }
        }
        finally
        {
            if (pushedCut) dc.PopLayer();
        }
    }

    private static void DrawCardFilledImage(DrawingContext dc, global::AwAUI.Graphics.Bitmap image, Rect frame)
    {
        float w = image.Width;
        float h = image.Height;
        if (frame.Width <= 0f || frame.Height <= 0f || w <= 0f || h <= 0f) return;
        var scale = Math.Max(frame.Width / w, frame.Height / h);
        var srcW = frame.Width / scale;
        var srcH = frame.Height / scale;
        var srcX = (w - srcW) * 0.5f;
        var srcY = (h - srcH) * 0.5f;
        dc.DrawImage(image, new Rect(srcX, srcY, srcW, srcH), frame, ImageSampling.Linear, 1f);
    }

    internal static void DrawBitmap(
        DrawingContext dc,
        global::AwAUI.Graphics.Bitmap bmp,
        Rect dest,
        bool withShadow,
        Color shadowColor,
        bool fitUniform = true)
    {
        var destination = fitUniform
            ? ComputeUniformThumbnailRect(dest, bmp.Width, bmp.Height)
            : dest;
        if (withShadow)
        {
            var shadowRr = new RoundRect(destination, ThumbnailCornerRadius);
            var shadow = new BoxShadow(0f, 0f, 3f, 0f, shadowColor, false);
            dc.DrawBoxShadow(in shadowRr, in shadow);
        }
        dc.DrawImage(bmp, destination, ImageSampling.Linear, 1f);
    }

    // ------------------------------------------------------------------
    // Portfolio live folder icons & async thumbnail/cover loading
    // ------------------------------------------------------------------

    private bool TryDeferLiveFolder(FileSystemEntry entry, bool isHovered, Rect dest, int iconPx)
    {
        if (!entry.IsDirectory || entry.IsApplication || entry.IsVirtual) return false;
        var style = SvgIconCache.FolderStyle;
        var forceExpand = ForceExpandHoveredFolder && isHovered;
        var isLive = FolderPhotoCoverStyles.IsPortfolio(style) && Motion.IsLive(entry);
        if (!forceExpand && !isLive) return false;
        _deferredLiveFolders.Add((entry, dest, iconPx, forceExpand));
        return true;
    }

    private void DrawDeferredLiveFolders(TextEngine engine, DrawingContext dc, in ListPalette pal)
    {
        if (_deferredLiveFolders.Count == 0) return;

        var style = SvgIconCache.FolderStyle;
        var activePath = Motion.ActivePath;
        var badgeBorder = ResolveStatusBadgeBorderColor(pal.Dark);
        var isGrid = Mode == ViewMode.Grid;

        // Paint closing neighbor folders first, then the currently active hovered folder on top.
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < _deferredLiveFolders.Count; i++)
            {
                var (entry, dest, iconPx, forceExpand) = _deferredLiveFolders[i];
                var isActivePass = activePath != null && string.Equals(entry.FullPath, activePath, StringComparison.Ordinal);
                if ((pass == 0 && isActivePass) || (pass == 1 && !isActivePass))
                    continue;

                Avalonia.Media.Imaging.Bitmap? liveBmp = null;
                if (FolderPhotoCoverStyles.IsPortfolio(style) && Motion.IsLive(entry))
                    liveBmp = Motion.GetFrameBitmap(entry, iconPx, style);
                if (liveBmp == null && forceExpand)
                    liveBmp = Motion.GetExpandedPreviewBitmap(entry, iconPx, style);

                if (liveBmp?.NativeBitmap is { } liveAwBmp)
                {
                    var liveRect = new Rect(
                        dest.X - dest.Width * FrostedFolderRenderer.LiveBleedLeft,
                        dest.Y - dest.Height * FrostedFolderRenderer.LiveBleedTop,
                        dest.Width * (1f + FrostedFolderRenderer.LiveBleedLeft + FrostedFolderRenderer.LiveBleedRight),
                        dest.Height * (1f + FrostedFolderRenderer.LiveBleedTop + FrostedFolderRenderer.LiveBleedBottom));
                    DrawBitmap(dc, liveAwBmp, liveRect, withShadow: false, pal.ThumbShadow, fitUniform: false);
                    DrawStatusBadge(engine, dc, entry, dest, isGrid, badgeBorder);
                    continue;
                }

                var resting = GetDisplayBitmap(entry, iconPx, out var isPhotoThumb);
                if (resting?.NativeBitmap is { } restAwBmp)
                    DrawBitmap(dc, restAwBmp, dest, isPhotoThumb, pal.ThumbShadow);
                DrawStatusBadge(engine, dc, entry, dest, isGrid, badgeBorder);
            }
        }

        _deferredLiveFolders.Clear();
    }

    private static bool CanRequestThumbnail(FileSystemEntry entry, IThumbnailService? thumbnailService)
    {
        if (thumbnailService == null || entry.IsDirectory || entry.IsVirtual || entry.IsCloudOnly || entry.IsCloudDownloading)
            return false;
        if (!Path.IsPathRooted(entry.FullPath) && entry.ArchiveThumbnailVersion == null)
            return false;
        var ext = string.IsNullOrEmpty(entry.Extension) ? Path.GetExtension(entry.Name) : entry.Extension;
        return MacThumbnailService.SupportsThumbnailExtension(ext) || thumbnailService.IsImageFile(ext);
    }

    internal static int NormalizeProvidedThumbnailBucket(int size)
        => size >= 192 ? 256 : size >= 96 ? 128 : size >= 48 ? 48 : 36;

    internal static string? ResolveSafeProvidedThumbnailSource(FileSystemEntry entry)
    {
        var raw = !string.IsNullOrWhiteSpace(entry.ThumbnailUrl)
            ? entry.ThumbnailUrl
            : entry.IconUrl;
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var source = raw.Trim();
        if (source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = source.IndexOf(',');
            if (comma <= 4 || comma >= source.Length - 1)
                return null;
            var header = source.AsSpan(0, comma);
            if (!header.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                || header.IndexOf(";base64", StringComparison.OrdinalIgnoreCase) < 0)
                return null;
            return source;
        }

        if (source.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                var localPath = uri.LocalPath;
                if (Path.IsPathFullyQualified(localPath)
                    && (!entry.IsVirtual || !string.Equals(localPath, entry.FullPath, StringComparison.Ordinal)))
                    return localPath;
            }
            return null;
        }

        if (Path.IsPathFullyQualified(source)
            && (!entry.IsVirtual || !string.Equals(source, entry.FullPath, StringComparison.Ordinal)))
            return source;

        return null;
    }

    internal static string BuildProvidedThumbnailCacheKey(string source, int cachePx)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        return $"__provided_thumb__:{cachePx}:{hash}";
    }

    internal static Avalonia.Media.Imaging.Bitmap? TryGetCachedProvidedThumbnail(FileSystemEntry entry, int preferredSize)
    {
        var source = ResolveSafeProvidedThumbnailSource(entry);
        if (source == null) return null;

        var preferredBucket = NormalizeProvidedThumbnailBucket(preferredSize);
        if (ThumbCache.TryGetValue(BuildProvidedThumbnailCacheKey(source, preferredBucket), out var exact) && exact != null)
            return exact;

        for (var i = 0; i < ProvidedThumbnailBuckets.Length; i++)
        {
            var bucket = ProvidedThumbnailBuckets[i];
            if (bucket == preferredBucket) continue;
            if (ThumbCache.TryGetValue(BuildProvidedThumbnailCacheKey(source, bucket), out var cached) && cached != null)
                return cached;
        }
        return null;
    }

    internal static Avalonia.Media.Imaging.Bitmap? TryGetOrQueueProvidedThumbnail(
        FileSystemEntry entry,
        int size,
        Action onDecoded)
    {
        var source = ResolveSafeProvidedThumbnailSource(entry);
        if (source == null) return null;

        var cachePx = NormalizeProvidedThumbnailBucket(size);
        var key = BuildProvidedThumbnailCacheKey(source, cachePx);
        if (ThumbCache.TryGetValue(key, out var cached) && cached != null)
            return cached;

        var shouldStart = false;
        var isFailed = false;
        lock (ProvidedThumbGate)
        {
            if (ThumbCache.TryGetValue(key, out cached) && cached != null)
                return cached;

            if (ProvidedThumbFailedMap.ContainsKey(key))
            {
                isFailed = true;
            }
            else if (ProvidedThumbInflight.TryGetValue(key, out var waiters))
            {
                if (waiters.Count < 16 && !waiters.Contains(onDecoded))
                    waiters.Add(onDecoded);
            }
            else
            {
                ProvidedThumbInflight[key] = [onDecoded];
                shouldStart = true;
            }
        }

        if (shouldStart)
        {
            var capturedSource = source;
            var capturedPx = cachePx;
            var capturedKey = key;
            var task = Task.Run(() =>
            {
                Avalonia.Media.Imaging.Bitmap? decoded = null;
                try
                {
                    decoded = BoundedImageDecoder.DecodeSource(capturedSource, capturedPx, CancellationToken.None);
                }
                catch
                {
                    decoded = null;
                }

                List<Action>? callbacks = null;
                lock (ProvidedThumbGate)
                {
                    if (decoded != null)
                        ThumbCache.Set(capturedKey, decoded);
                    else
                        MarkProvidedThumbnailFailedLocked(capturedKey);

                    if (ProvidedThumbInflight.Remove(capturedKey, out var list))
                        callbacks = list;
                }

                if (decoded != null && callbacks != null)
                {
                    for (var i = 0; i < callbacks.Count; i++)
                    {
                        try { callbacks[i](); } catch { }
                    }
                }
            });
            GC.KeepAlive(task);
        }

        if (!isFailed)
        {
            for (var i = 0; i < ProvidedThumbnailBuckets.Length; i++)
            {
                var bucket = ProvidedThumbnailBuckets[i];
                if (bucket <= cachePx) break;
                if (ThumbCache.TryGetValue(BuildProvidedThumbnailCacheKey(source, bucket), out var larger) && larger != null)
                    return larger;
            }
        }

        return null;
    }

    internal static void ClearProvidedThumbnailFailure(FileSystemEntry entry)
    {
        var source = ResolveSafeProvidedThumbnailSource(entry);
        if (source == null) return;
        ClearProvidedThumbnailFailureForSource(source);
    }

    internal static void ClearProvidedThumbnailFailureForSource(string source)
    {
        lock (ProvidedThumbGate)
        {
            for (var i = 0; i < ProvidedThumbnailBuckets.Length; i++)
            {
                var key = BuildProvidedThumbnailCacheKey(source, ProvidedThumbnailBuckets[i]);
                if (ProvidedThumbFailedMap.Remove(key, out var node))
                    ProvidedThumbFailedLru.Remove(node);
            }
        }
    }

    private static void MarkProvidedThumbnailFailedLocked(string key)
    {
        if (ProvidedThumbFailedMap.TryGetValue(key, out var existing))
        {
            ProvidedThumbFailedLru.Remove(existing);
            ProvidedThumbFailedLru.AddFirst(existing);
            return;
        }
        var node = ProvidedThumbFailedLru.AddFirst(key);
        ProvidedThumbFailedMap[key] = node;
        while (ProvidedThumbFailedMap.Count > MaxFailedProvidedThumbnails && ProvidedThumbFailedLru.Last is { } oldest)
        {
            ProvidedThumbFailedLru.RemoveLast();
            ProvidedThumbFailedMap.Remove(oldest.Value);
        }
    }

    private void OnProvidedThumbnailDecoded()
    {
        if (_disposed) return;
        if (!IsMounted)
        {
            _paintVersion++;
            return;
        }
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && IsMounted)
                RequestFastRepaint();
        });
    }

    internal Avalonia.Media.Imaging.Bitmap? TryGetCachedDisplayBitmapForTest(FileSystemEntry entry, int size)
        => TryGetCachedDisplayBitmap(entry, size);

    internal Avalonia.Media.Imaging.Bitmap GetDisplayBitmapForTest(FileSystemEntry entry, int size, out bool isPhotoThumb)
        => GetDisplayBitmap(entry, size, out isPhotoThumb);

    private Avalonia.Media.Imaging.Bitmap? TryGetCachedDisplayBitmap(FileSystemEntry entry, int size)
    {
        var iconSource = entry.DetailsIconSource;
        var resolvedSize = Math.Max(96, size);
        if (iconSource.IsDirectory)
        {
            if (entry.IsVirtual || iconSource.IconKey.StartsWith("ai-", StringComparison.Ordinal))
            {
                if (TryGetCachedProvidedThumbnail(entry, resolvedSize) is { } providedThumb)
                    return providedThumb;
            }
            if (iconSource.IconKey.StartsWith("ai-", StringComparison.Ordinal))
                return SvgIconCache.GetAiIcon(iconSource.IconKey, resolvedSize);
            var style = SvgIconCache.FolderStyle;
            if (style != FolderPhotoCoverStyle.Default && !entry.IsVirtual && entry.IsReadable
                && !entry.IsSymbolicLink && Path.IsPathFullyQualified(entry.FullPath))
            {
                var coverPx = size >= 192 ? 256 : size >= 96 ? 128 : size >= 64 ? 96 : 48;
                foreach (var candidatePx in new[] { coverPx, 128, 96, 48 })
                {
                    var key = $"{entry.FullPath}:{style}:{candidatePx}";
                    if (_folderCoverCache.TryGetValue(key, out var cachedCover) && cachedCover != null)
                        return cachedCover;
                }
            }
            return SvgIconCache.GetFolderIcon(resolvedSize, style);
        }

        if (entry.IsVirtual)
        {
            if (TryGetCachedProvidedThumbnail(entry, resolvedSize) is { } providedThumb)
                return providedThumb;
            return SvgIconCache.GetFileIcon(iconSource.IconKey, iconSource.Extension, resolvedSize);
        }

        if (CanRequestThumbnail(entry, ThumbnailService))
        {
            var cachePx = size >= 192 ? 256 : size >= 96 ? 128 : 48;
            foreach (var candidatePx in new[] { cachePx, 256, 128, 48 })
            {
                var key = $"{entry.FullPath}:{candidatePx}";
                if (ThumbCache.TryGetValue(key, out var cached) && cached != null)
                    return cached;
            }
        }

        return SvgIconCache.GetFileIcon(iconSource.IconKey, iconSource.Extension, resolvedSize);
    }

    private Avalonia.Media.Imaging.Bitmap GetDisplayBitmap(FileSystemEntry entry, int size, out bool isPhotoThumb)
    {
        isPhotoThumb = false;
        var iconSource = entry.DetailsIconSource;
        if (iconSource.IsDirectory)
        {
            if (entry.IsVirtual || iconSource.IconKey.StartsWith("ai-", StringComparison.Ordinal))
            {
                if (TryGetOrQueueProvidedThumbnail(entry, size, OnProvidedThumbnailDecoded) is { } providedThumb)
                    return providedThumb;
            }
            if (iconSource.IconKey.StartsWith("ai-", StringComparison.Ordinal))
                return SvgIconCache.GetAiIcon(iconSource.IconKey, size);
            var style = SvgIconCache.FolderStyle;
            if (style != FolderPhotoCoverStyle.Default && !entry.IsVirtual && entry.IsReadable
                && !entry.IsSymbolicLink && Path.IsPathFullyQualified(entry.FullPath)
                && GetPhotoCoverService() is { } coverSvc)
            {
                var coverPx = size >= 192 ? 256 : size >= 96 ? 128 : size >= 64 ? 96 : 48;
                var key = $"{entry.FullPath}:{style}:{coverPx}";
                if (_folderCoverCache.TryGetValue(key, out var cachedCover))
                {
                    if (cachedCover != null) return cachedCover;
                }
                else if (_folderCoverInflight.TryAdd(key, 1))
                {
                    var gen = Volatile.Read(ref _folderCoverGeneration);
                    var path = entry.FullPath;
                    var task = Task.Run(async () =>
                    {
                        try
                        {
                            var bmp = await coverSvc.CreateBitmapAsync(path, coverPx, CancellationToken.None, style).ConfigureAwait(false);
                            if (gen != Volatile.Read(ref _folderCoverGeneration))
                            {
                                bmp?.Dispose();
                                return;
                            }
                            _folderCoverCache.Set(key, bmp);
                            if (bmp != null)
                                Avalonia.Threading.Dispatcher.UIThread.Post(RequestFastRepaint);
                        }
                        catch
                        {
                            if (gen == Volatile.Read(ref _folderCoverGeneration))
                                _folderCoverCache.Set(key, null);
                        }
                        finally
                        {
                            _folderCoverInflight.TryRemove(key, out _);
                        }
                    });
                    GC.KeepAlive(task);
                }
            }
            return SvgIconCache.GetFolderIcon(size, style);
        }

        if (entry.IsVirtual)
        {
            if (TryGetOrQueueProvidedThumbnail(entry, size, OnProvidedThumbnailDecoded) is { } providedThumb)
            {
                isPhotoThumb = true;
                return providedThumb;
            }
            return SvgIconCache.GetFileIcon(iconSource.IconKey, iconSource.Extension, size);
        }

        if (CanRequestThumbnail(entry, ThumbnailService))
        {
            var cachePx = size >= 192 ? 256 : size >= 96 ? 128 : 48;
            var key = $"{entry.FullPath}:{cachePx}";
            if (ThumbCache.TryGetValue(key, out var cached) && cached != null)
            {
                isPhotoThumb = true;
                return cached;
            }
            if (ThumbInflight.TryAdd(key, 1))
            {
                var svc = ThumbnailService!;
                var capturedEntry = entry;
                var path = entry.FullPath;
                var task = Task.Run(async () =>
                {
                    try
                    {
                        var bmp = await svc.GetThumbnailBitmapAsync(path, cachePx).ConfigureAwait(false);
                        if (bmp != null)
                        {
                            ThumbCache.Set(key, bmp);
                            var pw = bmp.PixelSize.Width;
                            var ph = bmp.PixelSize.Height;
                            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            {
                                if (_disposed) return;
                                if (pw > 0 && ph > 0)
                                    RecordEntryAspectRatio(capturedEntry, pw, ph);
                                if (IsMounted) RequestFastRepaint();
                            });
                        }
                    }
                    catch { }
                    finally { ThumbInflight.TryRemove(key, out _); }
                });
                GC.KeepAlive(task);
            }
        }

        return SvgIconCache.GetFileIcon(iconSource.IconKey, iconSource.Extension, size);
    }

    // ------------------------------------------------------------------
    // Geometry & text helpers
    // ------------------------------------------------------------------

    private static Rect GetNormalizedRect(Point a, Point b)
    {
        var x = Math.Min(a.X, b.X);
        var y = Math.Min(a.Y, b.Y);
        var w = Math.Abs(b.X - a.X);
        var h = Math.Abs(b.Y - a.Y);
        return new Rect(x, y, w, h);
    }

    private static Rect DeflateRect(Rect r, float amount)
        => new(r.X + amount, r.Y + amount, Math.Max(0f, r.Width - amount * 2f), Math.Max(0f, r.Height - amount * 2f));

    private static Rect InflateRect(Rect r, float amount)
        => new(r.X - amount, r.Y - amount, r.Width + amount * 2f, r.Height + amount * 2f);

    private static Color WithAlpha(Color c, float opacity)
        => new(c.R, c.G, c.B, Math.Clamp(c.A * opacity, 0f, 1f));

    private static string ResolveEntryDisplayName(FileSystemEntry entry)
        => string.IsNullOrEmpty(entry.DisplayName) ? entry.Name : entry.DisplayName;

    private ISettingsService? ResolveSettings()
        => Settings ?? App.Services?.GetService<ISettingsService>();

    internal GalleryFileName.TruncationMode ResolveTruncationMode()
        => GalleryFileName.ParseTruncationMode(ResolveSettings()?.Get(GalleryFileName.TruncationSettingKey));

    private void RebindSettingsSubscription()
    {
        DetachSettingsSubscription();
        var settings = ResolveSettings();
        if (settings == null) return;
        _subscribedSettings = settings;
        settings.SettingChanged += OnSettingChanged;
    }

    private void DetachSettingsSubscription()
    {
        if (_subscribedSettings == null) return;
        _subscribedSettings.SettingChanged -= OnSettingChanged;
        _subscribedSettings = null;
    }

    private void EnsureImagesManager()
    {
        if (_images != null)
        {
            _images.ThumbnailService = ThumbnailService;
            _images.FolderStyle = SvgIconCache.FolderStyle;
            _images.SetWorkspaceVisible(true);
            return;
        }
        var mgr = new FastFileListImages
        {
            ThumbnailService = ThumbnailService,
            FolderStyle = SvgIconCache.FolderStyle,
            FolderBitmapProvider = LoadFolderCoverBitmapAsync
        };
        mgr.Changed += OnImagesChanged;
        mgr.ThumbnailDecoded += OnImageThumbnailDecoded;
        _images = mgr;
    }

    private void DisposeImagesManager()
    {
        var mgr = _images;
        _images = null;
        if (mgr == null) return;
        mgr.Changed -= OnImagesChanged;
        mgr.ThumbnailDecoded -= OnImageThumbnailDecoded;
        mgr.Dispose();
    }

    private void OnImagesChanged()
    {
        // Do NOT increment global _imagesGeneration here: FastFileListImages.Get is an O(1)
        // allocation-free value-type lookup, so bumping a global generation would needlessly
        // wipe cached state for every unrelated visible row on every single icon arrival.
        if (_disposed || !IsMounted) return;
        if (Interlocked.CompareExchange(ref _imageRepaintQueued, 1, 0) != 0)
            return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _imageRepaintQueued, 0);
            if (!_disposed && IsMounted)
                RequestFastRepaint();
        });
    }

    private void OnImageThumbnailDecoded(FileSystemEntry entry, int pw, int ph)
    {
        if (_disposed || pw <= 0 || ph <= 0) return;
        RecordEntryAspectRatio(entry, pw, ph);
    }

    private Task<Avalonia.Media.Imaging.Bitmap?> LoadFolderCoverBitmapAsync(FileSystemEntry entry, int pixels, CancellationToken ct)
    {
        var style = SvgIconCache.FolderStyle;
        if (style == FolderPhotoCoverStyle.Default || GetPhotoCoverService() is not { } coverSvc)
            return Task.FromResult<Avalonia.Media.Imaging.Bitmap?>(null);
        return coverSvc.CreateBitmapAsync(entry.FullPath, pixels, ct, style);
    }

    private void MarkScrollActive()
    {
        _isScrolling = true;
        lock (_scrollTimerLock)
        {
            if (_scrollSettleTimer == null)
            {
                _scrollSettleTimer = new Timer(static state => ((FastFileListView)state!).OnScrollSettled(),
                    this, ScrollSettleDelayMs, Timeout.Infinite);
            }
            else
            {
                _scrollSettleTimer.Change(ScrollSettleDelayMs, Timeout.Infinite);
            }
        }
    }

    private void StopScrollSettleTimer()
    {
        Timer? t;
        lock (_scrollTimerLock)
        {
            t = _scrollSettleTimer;
            _scrollSettleTimer = null;
        }
        t?.Dispose();
        _isScrolling = false;
        _visibleUpdateDeferredByScroll = false;
    }

    private void OnScrollSettled()
    {
        if (_disposed) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !IsMounted) return;
            _isScrolling = false;
            if (_visibleUpdateDeferredByScroll)
            {
                _visibleUpdateDeferredByScroll = false;
                ScheduleVisibleUpdate(forceDuringScroll: true);
            }
            if (_pendingTooltipSync)
            {
                _pendingTooltipSync = false;
                Invalidate();
            }
        });
    }

    private void ScheduleVisibleUpdate(bool forceDuringScroll)
    {
        if (_disposed || !IsMounted || _images == null || _visibleUpdateQueued) return;
        if (IsMorphActive || _isSizing) return;

        var throttleImages = _isScrolling && !forceDuringScroll && _lastScrollVisibleUpdateTimestamp != 0
            && Stopwatch.GetElapsedTime(_lastScrollVisibleUpdateTimestamp).TotalMilliseconds < ScrollVisibleThrottleMs;
        if (throttleImages)
        {
            _visibleUpdateDeferredByScroll = true;
            return;
        }
        _visibleUpdateDeferredByScroll = false;
        _visibleUpdateQueued = true;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _visibleUpdateQueued = false;
            if (_disposed || !IsMounted || _images == null || _isSizing || IsMorphActive) return;

            var deferImages = _isScrolling && !forceDuringScroll && _lastScrollVisibleUpdateTimestamp != 0
                && Stopwatch.GetElapsedTime(_lastScrollVisibleUpdateTimestamp).TotalMilliseconds < ScrollVisibleThrottleMs;
            if (deferImages)
            {
                _visibleUpdateDeferredByScroll = true;
                return;
            }
            _visibleUpdateDeferredByScroll = false;
            if (_isScrolling)
                _lastScrollVisibleUpdateTimestamp = Stopwatch.GetTimestamp();

            EnsureLayout(_lastWidth);
            CollectVisibleEntries(_visibleRowsBuffer);
            ObserveRows(_visibleRowsBuffer);

            var iconPx = Mode == ViewMode.Grid
                ? (IsCardGrid ? Math.Clamp((int)(GetGridMetrics().IconSize * 1.5f), 96, 256) : Math.Max(96, (int)(GetGridMetrics().IconSize * 2)))
                : 48;
            var typePx = Mode == ViewMode.Grid ? Math.Clamp(iconPx, 96, 256) : 48;
            var folderCovers = SvgIconCache.FolderStyle != FolderPhotoCoverStyle.Default;
            _images.UpdateVisible(
                _visibleRowsBuffer,
                iconPx,
                typePx,
                folderCoversEnabled: folderCovers,
                reuseSizes: true,
                thumbnailDelayMs: _isScrolling ? 50 : 0);
        });
    }

    private Avalonia.Media.Imaging.Bitmap? GetDisplayBitmapFast(FileSystemEntry entry, int size, out bool isPhotoThumb)
    {
        isPhotoThumb = false;
        if (entry.IsVirtual)
        {
            if (TryGetOrQueueProvidedThumbnail(entry, size, OnProvidedThumbnailDecoded) is { } providedThumb)
            {
                isPhotoThumb = !entry.DetailsIconSource.IsDirectory;
                return providedThumb;
            }
        }
        if (_images != null)
        {
            var folderCovers = SvgIconCache.FolderStyle != FolderPhotoCoverStyle.Default;
            return _images.Get(entry, folderCovers, out isPhotoThumb);
        }
        return GetDisplayBitmap(entry, size, out isPhotoThumb);
    }

    private void ClearRowTextCache()
    {
        _rowTexts.Clear();
        _rowTextLru.Clear();
    }

    private Avalonia.Media.Imaging.Bitmap? GetDisplayBitmapCached(
        RowText rowText,
        FileSystemEntry entry,
        int size,
        out bool isPhotoThumb)
    {
        _ = rowText;
        return GetDisplayBitmapFast(entry, size, out isPhotoThumb);
    }

    private static void DrawIconFallback(DrawingContext dc, FileSystemEntry entry, Rect dest, in ListPalette pal)
    {
        var pad = MathF.Max(1f, dest.Width * 0.1f);
        var box = DeflateRect(dest, pad);
        var r = Math.Clamp(box.Width * 0.18f, 2f, 5f);
        if (entry.IsDirectory)
        {
            var tabH = MathF.Max(2f, box.Height * 0.22f);
            var tabRr = new RoundRect(new Rect(box.X, box.Y + box.Height * 0.08f, box.Width * 0.45f, tabH + 2f), r * 0.6f);
            dc.FillRoundRect(in tabRr, WithAlpha(pal.Secondary, 0.22f));
            var bodyRr = new RoundRect(new Rect(box.X, box.Y + tabH, box.Width, MathF.Max(2f, box.Height - tabH)), r);
            dc.FillRoundRect(in bodyRr, WithAlpha(pal.Secondary, 0.18f));
        }
        else
        {
            var pageRr = new RoundRect(new Rect(box.X + box.Width * 0.1f, box.Y, box.Width * 0.8f, box.Height), r);
            dc.FillRoundRect(in pageRr, WithAlpha(pal.Muted, 0.16f));
        }
    }

    private RowText GetOrCreateRowText(
        TextEngine engine,
        FileSystemEntry entry,
        float nameWidth,
        float fontSize,
        FileListHeaderView.ColumnLayoutItem[] columns,
        bool isGrid,
        bool isCardGrid,
        int maxLines,
        AwFontWeight nameWeight)
    {
        if (!ReferenceEquals(_rowTextEngine, engine))
        {
            ClearRowTextCache();
            _rowTextEngine = engine;
        }

        var mode = _appliedTruncationMode;
        var displayName = ResolveEntryDisplayName(entry);
        if (_rowTexts.TryGetValue(entry.FullPath, out var existingNode))
        {
            var rt = existingNode.Value;
            if (rt.Matches(entry, displayName, nameWidth, fontSize, isGrid, isCardGrid, _cachedColumnsVersion, mode))
            {
                if (unchecked(_currentFrameTick - rt.LastTouchTick) >= 1000)
                {
                    rt.LastTouchTick = _currentFrameTick;
                    if (!ReferenceEquals(_rowTextLru.First, existingNode))
                    {
                        _rowTextLru.Remove(existingNode);
                        _rowTextLru.AddFirst(existingNode);
                    }
                }
                return rt;
            }
            _rowTexts.Remove(entry.FullPath);
            _rowTextLru.Remove(existingNode);
        }

        var nameLayout = GetOrCreateFileNameLayout(engine, displayName, fontSize, nameWidth, TextAlign.Left, nameWeight, maxLines);
        TextLayout? modified = null, size = null, kind = null, created = null, extension = null, cardBadge = null;
        var badgeW = 0f;
        var badgeH = 0f;
        if (isCardGrid)
        {
            var badgeText = ResolveCardFormatBadge(entry);
            if (badgeText.Length > 0)
            {
                cardBadge = GetOrCreateStyledLayout(engine, badgeText, 10f, 64f, TextAlign.Left, AwFontWeight.SemiBold);
                badgeW = MathF.Ceiling(cardBadge.Width);
                badgeH = cardBadge.Height;
            }
        }
        else if (!isGrid)
        {
            for (var c = 0; c < columns.Length; c++)
            {
                var col = columns[c];
                switch (col.Key)
                {
                    case "Modified":
                    {
                        var text = entry.ModifiedText;
                        if (!string.IsNullOrEmpty(text))
                        {
                            var (_, cellW, align) = ComputeDetailCellTextBox(col);
                            modified = GetOrCreateCachedLayout(engine, text, 12f, cellW, align);
                        }
                        break;
                    }
                    case "Size":
                    {
                        var text = ResolveListSizeCellText(entry);
                        if (!string.IsNullOrEmpty(text))
                        {
                            var (_, cellW, align) = ComputeDetailCellTextBox(col);
                            size = GetOrCreateCachedLayout(engine, text, 12f, cellW, align);
                        }
                        break;
                    }
                    case "Type":
                    {
                        var text = entry.KindText;
                        if (!string.IsNullOrEmpty(text))
                        {
                            var (_, cellW, align) = ComputeDetailCellTextBox(col);
                            kind = GetOrCreateCachedLayout(engine, text, 12f, cellW, align);
                        }
                        break;
                    }
                    case "Created":
                    {
                        var text = entry.CreatedText;
                        if (!string.IsNullOrEmpty(text))
                        {
                            var (_, cellW, align) = ComputeDetailCellTextBox(col);
                            created = GetOrCreateCachedLayout(engine, text, 12f, cellW, align);
                        }
                        break;
                    }
                    case "Extension":
                    {
                        var text = entry.ExtensionText;
                        if (!string.IsNullOrEmpty(text))
                        {
                            var (_, cellW, align) = ComputeDetailCellTextBox(col);
                            extension = GetOrCreateCachedLayout(engine, text, 12f, cellW, align);
                        }
                        break;
                    }
                }
            }
        }

        var createdRow = new RowText
        {
            Entry = entry,
            Name = nameLayout,
            NameText = displayName,
            Modified = modified,
            Size = size,
            Kind = kind,
            Created = created,
            Extension = extension,
            CardBadge = cardBadge,
            CardBadgeW = badgeW,
            CardBadgeH = badgeH,
            NameWidth = nameWidth,
            NameFontSize = fontSize,
            NameCeilW = MathF.Ceiling(nameLayout.Width),
            NameCeilH = MathF.Ceiling(nameLayout.Height),
            IsGrid = isGrid,
            IsCardGrid = isCardGrid,
            ColumnsVersion = _cachedColumnsVersion,
            TruncationMode = mode,
            FolderSizeBytes = entry.CachedFolderSizeBytes,
            FolderSizeState = entry.CachedFolderSizeState,
            LastModified = entry.LastModified,
            FileSize = entry.Size,
            IconUrl = entry.IconUrl,
            ThumbnailUrl = entry.ThumbnailUrl,
            IsCloudOnly = entry.IsCloudOnly,
            LastTouchTick = _currentFrameTick
        };
        _rowTexts[entry.FullPath] = _rowTextLru.AddFirst(createdRow);
        if (_rowTexts.Count > MaxRowTextEntries && _rowTextLru.Last is { } oldest)
        {
            _rowTexts.Remove(oldest.Value.Entry.FullPath);
            _rowTextLru.RemoveLast();
        }
        return createdRow;
    }

    private void ClearFileNameLayoutCache()
    {
        _fileNameLayoutCache.Clear();
        ClearRowTextCache();
    }

    private GalleryFileName.TruncationMode SyncTruncationModeCache()
    {
        var mode = ResolveTruncationMode();
        if (mode != _appliedTruncationMode)
        {
            _appliedTruncationMode = mode;
            ClearFileNameLayoutCache();
        }
        return mode;
    }

    private void OnSettingChanged(string key)
    {
        if (!string.Equals(key, GalleryFileName.TruncationSettingKey, StringComparison.OrdinalIgnoreCase))
            return;
        var nextMode = ResolveTruncationMode();
        if (nextMode == _appliedTruncationMode)
            return;
        _appliedTruncationMode = nextMode;
        ClearFileNameLayoutCache();
        if (!IsMounted)
        {
            _paintVersion++;
            return;
        }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            RequestFastRepaint();
        }
        else
        {
            _paintVersion++;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && IsMounted)
                    RequestFastRepaint();
            });
        }
    }

    internal bool TryGetCachedFileNameForTest(
        string text,
        float fontSize,
        float maxWidth,
        TextAlign align,
        AwFontWeight weight,
        int maxLines,
        GalleryFileName.TruncationMode mode,
        out CachedFileNameLayout entry)
    {
        var fontHalf = Math.Max(2, (int)MathF.Round(fontSize * 2f));
        var widthPx = Math.Max(1, (int)MathF.Floor(maxWidth));
        var key = new FileNameCacheKey(text, fontHalf, widthPx, align, weight, Math.Max(1, maxLines), mode);
        return _fileNameLayoutCache.TryGetValue(key, out entry);
    }

    internal CachedFileNameLayout GetOrCreateFileNameLayoutEntry(
        TextEngine engine,
        string text,
        float fontSize,
        float maxWidth,
        TextAlign align = TextAlign.Left,
        AwFontWeight? weight = null,
        int maxLines = 1,
        GalleryFileName.TruncationMode? modeOverride = null)
    {
        if (!ReferenceEquals(_fileNameLayoutCacheEngine, engine))
        {
            _fileNameLayoutCache.Clear();
            _fileNameLayoutCacheEngine = engine;
        }

        var mode = modeOverride ?? (_inPaintCore ? _appliedTruncationMode : SyncTruncationModeCache());
        var fontHalf = Math.Max(2, (int)MathF.Round(fontSize * 2f));
        var actualFont = fontHalf * 0.5f;
        var widthPx = Math.Max(1, (int)MathF.Floor(maxWidth));
        var clampedLines = Math.Max(1, maxLines);
        var effectiveWeight = weight ?? AwFontWeight.Normal;
        var key = new FileNameCacheKey(text, fontHalf, widthPx, align, effectiveWeight, clampedLines, mode);

        if (_fileNameLayoutCache.TryGetValue(key, out var cached))
            return cached;

        cached = CreateFileNameLayoutEntry(engine, text, actualFont, widthPx, align, effectiveWeight, clampedLines, mode);
        _fileNameLayoutCache.Set(key, cached);
        return cached;
    }

    private readonly record struct FileNameStyleKey(
        int FontHalfPx,
        TextAlign Align,
        AwFontWeight Weight,
        int MaxLines,
        bool HasEllipsis,
        bool BreakWord);

    private static readonly ConcurrentDictionary<FileNameStyleKey, ParagraphStyle> SharedFileNameStyles = new();

    private static ParagraphStyle GetSharedFileNameStyle(
        float actualFont,
        TextAlign align,
        AwFontWeight weight,
        int maxLines,
        bool hasEllipsis,
        bool breakWord)
    {
        var key = new FileNameStyleKey((int)MathF.Round(actualFont * 2f), align, weight, maxLines, hasEllipsis, breakWord);
        return SharedFileNameStyles.GetOrAdd(key, static k => new ParagraphStyle
        {
            TextAlign = k.Align,
            MaxLines = k.MaxLines,
            OverflowWrap = k.BreakWord ? OverflowWrap.BreakWord : OverflowWrap.Normal,
            Ellipsis = k.HasEllipsis ? "…" : null,
            TextStyle = new TextStyle
            {
                FontSize = k.FontHalfPx * 0.5f,
                FontWeight = k.Weight,
                Color = Color.FromRgb(0, 0, 0)
            }
        });
    }

    private static CachedFileNameLayout CreateFileNameLayoutEntry(
        TextEngine engine,
        string text,
        float actualFont,
        int widthPx,
        TextAlign align,
        AwFontWeight weight,
        int maxLines,
        GalleryFileName.TruncationMode mode)
    {
        if (maxLines == 1)
        {
            if (mode == GalleryFileName.TruncationMode.End)
            {
                // Single-pass native ellipsis shaping for End truncation (zero 100000f measure + zero binary search).
                var endStyle = GetSharedFileNameStyle(actualFont, align, weight, 1, hasEllipsis: true, breakWord: false);
                return new CachedFileNameLayout(text, engine.CreateLayout(text, endStyle, widthPx));
            }

            var measureStyle = GetSharedFileNameStyle(actualFont, TextAlign.Left, weight, 1, hasEllipsis: false, breakWord: false);
            var fullLayout = engine.CreateLayout(text, measureStyle, 100000f);
            var fullWidth = fullLayout.Width;
            string fitted;
            TextLayout fittedLeftLayout;
            if (fullWidth <= widthPx + 0.01f)
            {
                fitted = text;
                fittedLeftLayout = fullLayout;
            }
            else
            {
                // Reuse the last measured candidate layout to eliminate the redundant final CreateLayout call.
                string? lastCandidate = null;
                TextLayout? lastLayout = null;
                fitted = GalleryFileName.FitText(
                    text,
                    widthPx,
                    candidate =>
                    {
                        if (ReferenceEquals(candidate, text))
                            return fullWidth;
                        var candidateLayout = engine.CreateLayout(candidate, measureStyle, 100000f);
                        lastCandidate = candidate;
                        lastLayout = candidateLayout;
                        return candidateLayout.Width;
                    },
                    mode);
                fittedLeftLayout = lastLayout != null && string.Equals(lastCandidate, fitted, StringComparison.Ordinal)
                    ? lastLayout
                    : engine.CreateLayout(fitted, measureStyle, 100000f);
            }

            if (fittedLeftLayout.Width > widthPx + 0.01f)
            {
                var fallbackStyle = GetSharedFileNameStyle(actualFont, align, weight, 1, hasEllipsis: true, breakWord: false);
                return new CachedFileNameLayout(fitted, engine.CreateLayout(fitted, fallbackStyle, widthPx));
            }

            if (align == TextAlign.Left)
                return new CachedFileNameLayout(fitted, fittedLeftLayout);

            var alignedStyle = GetSharedFileNameStyle(actualFont, align, weight, 1, hasEllipsis: false, breakWord: false);
            return new CachedFileNameLayout(fitted, engine.CreateLayout(fitted, alignedStyle, MathF.Max(widthPx, MathF.Ceiling(fittedLeftLayout.Width))));
        }

        var probeStyle = GetSharedFileNameStyle(actualFont, align, weight, maxLines + 1, hasEllipsis: false, breakWord: true);
        var fullProbe = engine.CreateLayout(text, probeStyle, widthPx);
        if (fullProbe.LineCount <= maxLines && fullProbe.Width <= widthPx + 0.01f)
            return new CachedFileNameLayout(text, fullProbe);

        var singleLineStyle = GetSharedFileNameStyle(actualFont, TextAlign.Left, weight, 1, hasEllipsis: false, breakWord: false);
        var singleLineWidth = engine.CreateLayout(text, singleLineStyle, 100000f).Width;
        var overflowEstimate = MathF.Max(widthPx * 1.1f, singleLineWidth / maxLines);

        string? bestFittedText = null;
        TextLayout? bestFittedLayout = null;
        var multiFitted = GalleryFileName.FitText(
            text,
            widthPx,
            candidate =>
            {
                if (ReferenceEquals(candidate, text))
                    return overflowEstimate;
                var candidateLayout = engine.CreateLayout(candidate, probeStyle, widthPx);
                if (candidateLayout.LineCount <= maxLines && candidateLayout.Width <= widthPx + 0.01f)
                {
                    bestFittedText = candidate;
                    bestFittedLayout = candidateLayout;
                    return MathF.Min(widthPx, candidateLayout.Width);
                }
                return widthPx + 100f;
            },
            mode);

        if (bestFittedLayout != null && string.Equals(bestFittedText, multiFitted, StringComparison.Ordinal))
            return new CachedFileNameLayout(multiFitted, bestFittedLayout);

        var multiLayout = engine.CreateLayout(multiFitted, probeStyle, widthPx);
        if (multiLayout.LineCount <= maxLines && multiLayout.Width <= widthPx + 0.01f)
            return new CachedFileNameLayout(multiFitted, multiLayout);

        var multiFallbackStyle = GetSharedFileNameStyle(actualFont, align, weight, maxLines, hasEllipsis: true, breakWord: true);
        return new CachedFileNameLayout(multiFitted, engine.CreateLayout(multiFitted, multiFallbackStyle, widthPx));
    }

    private TextLayout GetOrCreateFileNameLayout(
        TextEngine engine,
        string text,
        float fontSize,
        float maxWidth,
        TextAlign align = TextAlign.Left,
        AwFontWeight? weight = null,
        int maxLines = 1)
        => GetOrCreateFileNameLayoutEntry(engine, text, fontSize, maxWidth, align, weight, maxLines).Layout;

    private void DrawFileNameText(
        TextEngine engine,
        DrawingContext dc,
        string text,
        float fontSize,
        Color color,
        float x,
        float y,
        float maxWidth,
        TextAlign align = TextAlign.Left,
        AwFontWeight? weight = null,
        int maxLines = 1)
    {
        if (string.IsNullOrEmpty(text)) return;
        var layout = GetOrCreateFileNameLayout(engine, text, fontSize, maxWidth, align, weight, maxLines);
        layout.Paint(dc, new Point(x, y), color);
    }

    private TextLayout GetOrCreateCachedLayout(
        TextEngine engine,
        string text,
        float fontSize,
        float maxWidth,
        TextAlign align)
    {
        if (!ReferenceEquals(_textLayoutCacheEngine, engine))
        {
            _textLayoutCache.Clear();
            _textLayoutCacheEngine = engine;
        }
        var fontHalf = (int)MathF.Round(fontSize * 2f);
        var widthPx = (int)MathF.Round(Math.Max(10f, maxWidth));
        var key = new TextCacheKey(text, fontHalf, widthPx, align);
        if (!_textLayoutCache.TryGetValue(key, out var layout))
        {
            var style = new ParagraphStyle
            {
                TextAlign = align,
                MaxLines = 1,
                Ellipsis = "…",
                TextStyle = new TextStyle
                {
                    FontSize = fontHalf * 0.5f,
                    Color = Color.FromRgb(0, 0, 0)
                }
            };
            layout = engine.CreateLayout(text, style, widthPx);
            _textLayoutCache.Set(key, layout);
        }
        return layout;
    }

    private TextLayout GetOrCreateStyledLayout(
        TextEngine engine,
        string text,
        float fontSize,
        float maxWidth,
        TextAlign align,
        AwFontWeight weight,
        int maxLines = 1)
    {
        if (!ReferenceEquals(_styledTextCacheEngine, engine))
        {
            _styledTextCache.Clear();
            _styledTextCacheEngine = engine;
        }
        var fontHalf = (int)MathF.Round(fontSize * 2f);
        var widthPx = (int)MathF.Round(Math.Max(10f, maxWidth));
        var key = new StyledTextCacheKey(text, fontHalf, widthPx, align, weight, maxLines);
        if (!_styledTextCache.TryGetValue(key, out var layout))
        {
            var style = new ParagraphStyle
            {
                TextAlign = align,
                MaxLines = maxLines,
                OverflowWrap = maxLines > 1 ? OverflowWrap.BreakWord : OverflowWrap.Normal,
                Ellipsis = "…",
                TextStyle = new TextStyle
                {
                    FontSize = fontHalf * 0.5f,
                    FontWeight = weight,
                    Color = Color.FromRgb(0, 0, 0)
                }
            };
            layout = engine.CreateLayout(text, style, widthPx);
            _styledTextCache.Set(key, layout);
        }
        return layout;
    }

    // Exact 9-parameter signature preserved for FileOperationsAndListUiTests reflection.
    private void DrawText(
        TextEngine engine,
        DrawingContext dc,
        string text,
        float fontSize,
        Color color,
        float x,
        float y,
        float maxWidth,
        TextAlign align = TextAlign.Left)
    {
        if (string.IsNullOrEmpty(text)) return;
        var layout = GetOrCreateCachedLayout(engine, text, fontSize, maxWidth, align);
        layout.Paint(dc, new Point(x, y), color);
    }

    private void DrawTextStyled(
        TextEngine engine,
        DrawingContext dc,
        string text,
        float fontSize,
        Color color,
        float x,
        float y,
        float maxWidth,
        TextAlign align,
        AwFontWeight weight,
        int maxLines = 1)
    {
        if (string.IsNullOrEmpty(text)) return;
        var layout = GetOrCreateStyledLayout(engine, text, fontSize, maxWidth, align, weight, maxLines);
        layout.Paint(dc, new Point(x, y), color);
    }
}
