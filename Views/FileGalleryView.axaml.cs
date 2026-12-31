using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Platform;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Services;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Gallery view matching FileGalleryView.axaml, GalleryStyles.axaml, GalleryImageCanvas.cs, and PreviewActionBar.axaml:
/// symmetrically inset rounded stage with outer shadow, clipped rounded image frame with rotation, zoom and
/// transparency checkerboard, 2×2 folder photo collage card with item summary, video play card, placeholder card,
/// floating liquid-glass bottom action bar, glass step chevrons, crisp 1px resizable splitter (84–168px, default 108px),
/// and horizontal thumbnail filmstrip with mouse-wheel horizontal scrolling, auto-reveal, and edge fade overlays.
/// </summary>
public sealed class FileGalleryView : global::AwAUI.UI.Component
{
    private const float DefaultFilmstripHeight = 108f;
    private const float MinFilmstripHeight = 84f;
    private const float MaxFilmstripHeight = 168f;
    private const string FilmstripHeightSettingKey = "gallery_strip_height";
    private const int MaxFilmstripItems = 200;
    private const int FolderCoverCacheCapacity = 256;
    private const int MaxFolderScanForCount = 1000;

    private readonly record struct CollagePhoto(string Path, long LastWriteTicks);
    private readonly record struct CollageScanResult(
        DateTime WriteUtc,
        List<CollagePhoto> Photos,
        int ItemCount,
        bool CountTruncated);

    public readonly record struct FilmstripMetrics(
        int StripHeight,
        int FrameHeight,
        int FrameWidth,
        int CellContentWidth,
        int OptionWidth,
        int ImageSize,
        int OptionGap,
        int StripPaddingHorizontal,
        int StripPaddingTop,
        int StripPaddingBottom,
        int OptionPaddingTop,
        int OptionPaddingRight,
        int OptionPaddingBottom,
        int OptionPaddingLeft)
    {
        public int Stride => OptionWidth + OptionGap;
    }

    public static FilmstripMetrics CalculateFilmstripMetrics(float filmstripHeight)
    {
        var stripH = (int)Math.Round(Math.Clamp(filmstripHeight, MinFilmstripHeight, MaxFilmstripHeight));
        var frameH = (int)Math.Clamp(Math.Round(stripH - 48f), 36f, 120f);
        var frameW = (int)Math.Round(frameH * 1.28f);
        var cellW = frameW + 8;
        var imgSize = Math.Max(26, frameH - 12);
        // Matches Views/FileListView.Gallery.cs (GalleryStripMetrics) & Assets/GalleryStyles.axaml:
        // ListBox.gallery-strip Padding="12,4,12,6" + ListBoxItem Margin="3,0" Padding="2,4,2,2"
        // => horizontal inset 15px, gap 6px, option width CellWidth + 4, stride CellWidth + 10.
        return new FilmstripMetrics(
            StripHeight: stripH,
            FrameHeight: frameH,
            FrameWidth: frameW,
            CellContentWidth: cellW,
            OptionWidth: cellW + 4,
            ImageSize: imgSize,
            OptionGap: 6,
            StripPaddingHorizontal: 15,
            StripPaddingTop: 4,
            StripPaddingBottom: 6,
            OptionPaddingTop: 4,
            OptionPaddingRight: 2,
            OptionPaddingBottom: 2,
            OptionPaddingLeft: 2);
    }

    public IReadOnlyList<FileSystemEntry> Entries { get; set; } = [];
    public int EntriesVersion { get; set; }
    public string? CurrentDirectoryPath { get; set; }
    public bool IsDirectoryLoading { get; set; }
    public FileSystemEntry? SelectedEntry { get; set; }
    public IReadOnlyList<FileSystemEntry>? SelectedEntries { get; set; }
    public string? SelectionAnchorPath { get; set; }
    public HashSet<string> CutPaths { get; set; } = new(StringComparer.Ordinal);
    public IThumbnailService? ThumbnailService { get; set; }
    public ISettingsService? Settings { get; set; }
    public ITypographyService? Typography { get; set; }
    public IClipboardService? ClipboardService { get; set; }
    public IApplicationLauncherService? LauncherService { get; set; }
    public IFileTagService? FileTagService { get; set; }
    public IMetadataService? MetadataService { get; set; }
    public FolderPhotoCoverStyle? FolderStyleOverride { get; set; }
    public bool IsSidebarOpen { get; set; } = true;
    public bool IsInfoPanelOpen { get; set; }
    public Action<FileSystemEntry>? OnSelect { get; set; }
    public Action<FileSystemEntry>? OnSyncSelection { get; set; }
    public Action<FileSystemEntry>? OnOpen { get; set; }
    public Action<FileSystemEntry?>? OnPreview { get; set; }
    public Action<string>? OnCopyText { get; set; }
    public Action<FileSystemEntry>? OnCopyImage { get; set; }
    public Action<FileSystemEntry>? OnTag { get; set; }
    public Action? OnToggleInfoPanel { get; set; }
    public Action<FileSystemEntry>? OnReveal { get; set; }
    public Action<FileSystemEntry>? OnCopyPath { get; set; }
    public Action<FileSystemEntry>? OnDelete { get; set; }
    public Action<FileSystemEntry>? OnExtract { get; set; }
    public Action<FileSystemEntry>? OnPlayVideo { get; set; }
    public Action<IReadOnlyList<string>, string, bool>? OnDropFiles { get; set; }
    public Action? OnRequestExit { get; set; }
    public Action<FileGalleryView?>? OnBind { get; set; }

    private bool _zoomed;
    private int _rotationDegrees;
    private bool _showCheckerboard = true;
    private string? _lastActivePath;

    private readonly record struct ResolvedSelection(
        int ActiveIndex,
        FileSystemEntry? ActiveEntry,
        bool PreserveMultiSelection,
        bool NeedsSync);

    private readonly record struct SelectionSyncToken(
        string? DirectoryPath,
        int EntriesVersion,
        int EntriesCount,
        string? FirstEntryPath,
        string TargetPath);

    private bool _hasTrackedDirectoryPath;
    private string? _galleryPath;
    private int _galleryIndex;
    private FileSystemEntry? _galleryEntry;
    private bool _selectionSyncQueued;
    private int _selectionSyncGeneration;
    private SelectionSyncToken? _lastDispatchedSync;
    private bool _isLifecycleActiveForTests;

    internal Action<Action>? SyncSelectionSchedulerForTests { get; set; }
    internal bool? IsWindowsPlatformOverrideForTests { get; set; }
    internal int ActiveIndexForTests => ResolveSelection().ActiveIndex;
    internal FileSystemEntry? ActiveEntryForTests => ResolveSelection().ActiveEntry;
    internal bool IsMultiSelectionPreservedForTests => ResolveSelection().PreserveMultiSelection;
    internal bool HasFilmstripThumbnailMissForTests(string fullPath)
        => _thumbMissCache.TryGetValue($"{fullPath}:128", out _);
    internal GalleryImagePixelSize? ActiveImagePixelSizeForTests
    {
        get
        {
            lock (_imagePixelSizeGate)
                return _activeImagePixelSize;
        }
    }
    internal (double Width, double Height) CurrentStageViewportForTests => ResolveStageViewport();
    internal void SetStageViewportForTests(float width, float height)
    {
        if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 1f || height <= 1f)
        {
            _stageViewportWidth = 0f;
            _stageViewportHeight = 0f;
            return;
        }
        _stageViewportWidth = width;
        _stageViewportHeight = height;
    }
    internal void ObserveStageViewportSizeForTests(float width, float height)
        => ObserveStageViewportSize(width, height);
    private bool IsSyncActive => IsMounted || _isLifecycleActiveForTests;

    private float _stageViewportWidth;
    private float _stageViewportHeight;
    private bool _activeIsImage;
    private int _stageViewportInvalidateScheduled;
    private readonly object _imagePixelSizeGate = new();
    private readonly BoundedLruDictionary<string, GalleryImagePixelSize?> _imagePixelSizeCache = new(256, StringComparer.Ordinal);
    private string? _imageSizeActiveCacheKey;
    private int _imageSizeRequestGeneration;
    private CancellationTokenSource? _imageSizeCts;
    private GalleryImagePixelSize? _activeImagePixelSize;

    private readonly GalleryDocumentPreview _docPreview = new();
    private readonly ScrollController _textPreviewScroll = new()
    {
        ScrollbarWidth = ScrollbarWidth.Thin,
        ScrollbarTrackColor = global::AwAUI.Color.FromRgba(0, 0, 0, 0)
    };

    private string? _tagsLoadedPath;
    private IReadOnlyList<FileTag> _activeTags = [];
    private IReadOnlyList<FileTag> _sidebarTags = [];
    private bool _tagPopupOpen;
    private CancellationTokenSource? _tagLoadCts;
    private IFileTagService? _subscribedTagService;
    private bool _prevZoneHovered;
    private bool _nextZoneHovered;
    private string? _hoveredActionId;

    private float _filmstripHeight = DefaultFilmstripHeight;
    private bool _resizingFilmstrip;
    private bool _filmstripDividerHovered;
    private float _filmstripResizeStartY;
    private float _filmstripResizeStartHeight;
    private long _resizePointerId = -1;
    private Element? _resizeCaptureElement;

    private bool _showLeftFade;
    private bool _showRightFade;
    private float _wheelTargetX;
    private long _lastWheelTickMs;
    private int _scrollReqSeq;
    private string? _lastAutoScrolledPath;
    private bool _lastAutoScrollPreferCenter;

    private int _invalidateScheduled;
    private Action<bool>? _themeChangedHandler;

    private string? _dragOverPath;
    private bool _dragPending;
    private FileSystemEntry? _dragEntry;
    private global::AwAUI.Point _dragStartPos;
    private Element? _dragSourceElement;

    private readonly Ref<Element> _rootRef = new();
    private readonly Ref<Element> _heroCanvasRef = new();
    private readonly Ref<Element> _filmstripRef = new();
    private readonly Ref<Element> _selectedTileRef = new();
    private readonly ScrollController _filmstripScroll = new()
    {
        ScrollbarWidth = ScrollbarWidth.Thin,
        ScrollbarTrackColor = global::AwAUI.Color.FromRgba(0, 0, 0, 0)
    };
    private readonly FileDragService.DoubleClickTracker _doubleClick = new();

    private static readonly BoundedBitmapLruCache ThumbCache = BoundedBitmapLruCache.SharedThumbnails;
    private static readonly ConcurrentDictionary<string, byte> ThumbInflight = new(StringComparer.Ordinal);
    private static readonly BoundedLruDictionary<string, CollageScanResult> CollageCache = new(64, StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> CollageInflight = new(StringComparer.Ordinal);
    private static readonly BoundedLruDictionary<string, ImageSource> FileSourceCache = new(128, StringComparer.Ordinal);
    private static readonly ConditionalWeakTable<global::AwAUI.Graphics.Bitmap, ImageSource> BitmapSourceCache = new();

    private readonly record struct GalleryTypeIconKey(string Icon, string Extension, bool IsDirectory, int Size, FolderPhotoCoverStyle Style);
    private static readonly ConcurrentDictionary<GalleryTypeIconKey, Avalonia.Media.Imaging.Bitmap> TypeIconCache = new();
    private readonly BoundedLruDictionary<string, byte> _thumbMissCache = new(512, StringComparer.Ordinal);
    private readonly List<FileSystemEntry> _observedCloudEntries = [];
    private FolderPhotoCoverService? _ownedPhotoCoverService;
    private IThumbnailService? _ownedPhotoCoverThumbService;
    // Strictly larger than MaxFilmstripItems so folders in the filmstrip never thrash/evict in a flicker loop.
    private readonly BoundedLruDictionary<string, Avalonia.Media.Imaging.Bitmap?> _folderCoverCache = new(FolderCoverCacheCapacity, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _folderCoverInflight = new(StringComparer.Ordinal);
    private int _folderCoverGeneration;
    private int _folderCoverFetchCount;

    public int FolderCoverFetchCount => Volatile.Read(ref _folderCoverFetchCount);

    public Node RenderNodeTree() => Build();

    public void SelectFilmstripEntry(FileSystemEntry entry, bool notifyIfUnchanged = true)
    {
        if (entry == null) return;
        var currentActive = ResolveSelection().ActiveEntry;
        var hasMultiSelection = SelectedEntries is { Count: > 1 };
        var changed = !string.Equals(currentActive?.FullPath, entry.FullPath, StringComparison.Ordinal)
            || !string.Equals(SelectedEntry?.FullPath, entry.FullPath, StringComparison.Ordinal)
            || hasMultiSelection;
        var idx = IndexOfEntryPath(Entries, entry.FullPath);
        if (idx >= 0)
            RememberGalleryPosition(idx, Entries[idx]);
        CancelPendingSelectionSync();
        _lastDispatchedSync = null;

        if (changed)
        {
            _zoomed = false;
            _rotationDegrees = 0;
            _tagPopupOpen = false;
            CancelImagePixelSizeLoad();
            SelectedEntry = entry;
            if (SelectedEntries != null)
                SelectedEntries = [entry];
            SelectionAnchorPath = entry.FullPath;
            _lastAutoScrollPreferCenter = false;
            OnSelect?.Invoke(entry);
            if (IsMounted) Invalidate();
        }
        else if (notifyIfUnchanged)
        {
            OnSelect?.Invoke(entry);
        }
    }

    public bool CanBeginBackgroundDragAtWindowPoint(global::AwAUI.Point windowPos)
    {
        if (Entries.Count == 0) return false;
        var active = ResolveSelection().ActiveEntry ?? Entries[0];
        if (!string.IsNullOrEmpty(active.FullPath)
            && active.FullPath.StartsWith('/')
            && !active.FullPath.StartsWith("__", StringComparison.Ordinal)
            && _heroCanvasRef.Current is { } heroEl
            && heroEl.GetBoundingClientRect().Contains(windowPos))
            return true;

        if (_filmstripRef.Current is { } stripEl && stripEl.GetBoundingClientRect().Contains(windowPos))
        {
            var limit = Math.Min(Entries.Count, stripEl.Children.Count);
            for (var i = 0; i < limit; i++)
            {
                if (!stripEl.Children[i].GetBoundingClientRect().Contains(windowPos)) continue;
                var entry = Entries[i];
                return !string.IsNullOrEmpty(entry.FullPath)
                    && entry.FullPath.StartsWith('/')
                    && !entry.FullPath.StartsWith("__", StringComparison.Ordinal);
            }
        }
        return false;
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component next)
        => next is FileGalleryView;

    protected override bool PropsEqual(global::AwAUI.UI.Component next)
    {
        if (next is not FileGalleryView o) return false;
        return EntriesVersion == o.EntriesVersion
            && EntriesEquivalent(Entries, o.Entries)
            && string.Equals(CurrentDirectoryPath, o.CurrentDirectoryPath, StringComparison.Ordinal)
            && IsDirectoryLoading == o.IsDirectoryLoading
            && string.Equals(SelectedEntry?.FullPath, o.SelectedEntry?.FullPath, StringComparison.Ordinal)
            && string.Equals(SelectionAnchorPath, o.SelectionAnchorPath, StringComparison.Ordinal)
            && SelectedEntriesEquivalent(SelectedEntries, o.SelectedEntries)
            && SetEqualsOrdinal(CutPaths, o.CutPaths)
            && ReferenceEquals(ThumbnailService, o.ThumbnailService)
            && ReferenceEquals(Settings, o.Settings)
            && ReferenceEquals(Typography, o.Typography)
            && ReferenceEquals(ClipboardService, o.ClipboardService)
            && ReferenceEquals(LauncherService, o.LauncherService)
            && ReferenceEquals(FileTagService, o.FileTagService)
            && ReferenceEquals(MetadataService, o.MetadataService)
            && FolderStyleOverride == o.FolderStyleOverride
            && IsSidebarOpen == o.IsSidebarOpen
            && IsInfoPanelOpen == o.IsInfoPanelOpen;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component next)
    {
        if (next is not FileGalleryView o) return;
        SyncTrackedDirectoryState();
        var thumbChanged = !ReferenceEquals(ThumbnailService, o.ThumbnailService);
        var tagServiceChanged = !ReferenceEquals(FileTagService, o.FileTagService);
        var metadataServiceChanged = !ReferenceEquals(MetadataService, o.MetadataService);
        var layoutInsetChanged = IsSidebarOpen != o.IsSidebarOpen || IsInfoPanelOpen != o.IsInfoPanelOpen;
        var prevActivePath = ResolveSelection().ActiveEntry?.FullPath;
        var entriesChanged = EntriesVersion != o.EntriesVersion || !EntriesEquivalent(Entries, o.Entries);
        var dirChanged = !string.Equals(CurrentDirectoryPath, o.CurrentDirectoryPath, StringComparison.Ordinal);
        var loadingChanged = IsDirectoryLoading != o.IsDirectoryLoading;
        var selectionPropsChanged = !string.Equals(SelectedEntry?.FullPath, o.SelectedEntry?.FullPath, StringComparison.Ordinal)
            || !string.Equals(SelectionAnchorPath, o.SelectionAnchorPath, StringComparison.Ordinal)
            || !SelectedEntriesEquivalent(SelectedEntries, o.SelectedEntries);
        var syncCallbackAdded = OnSyncSelection == null && o.OnSyncSelection != null;

        Entries = o.Entries;
        EntriesVersion = o.EntriesVersion;
        CurrentDirectoryPath = o.CurrentDirectoryPath;
        IsDirectoryLoading = o.IsDirectoryLoading;
        SelectedEntry = o.SelectedEntry;
        SelectedEntries = o.SelectedEntries;
        SelectionAnchorPath = o.SelectionAnchorPath;
        CutPaths = o.CutPaths;
        ThumbnailService = o.ThumbnailService;
        Settings = o.Settings;
        Typography = o.Typography;
        ClipboardService = o.ClipboardService;
        LauncherService = o.LauncherService;
        FileTagService = o.FileTagService;
        MetadataService = o.MetadataService;
        FolderStyleOverride = o.FolderStyleOverride;
        IsSidebarOpen = o.IsSidebarOpen;
        IsInfoPanelOpen = o.IsInfoPanelOpen;
        OnSelect = o.OnSelect;
        OnSyncSelection = o.OnSyncSelection;
        if (o.SyncSelectionSchedulerForTests != null)
            SyncSelectionSchedulerForTests = o.SyncSelectionSchedulerForTests;
        if (o.IsWindowsPlatformOverrideForTests.HasValue)
            IsWindowsPlatformOverrideForTests = o.IsWindowsPlatformOverrideForTests;
        OnOpen = o.OnOpen;
        OnPreview = o.OnPreview;
        OnCopyText = o.OnCopyText;
        OnCopyImage = o.OnCopyImage;
        OnTag = o.OnTag;
        OnToggleInfoPanel = o.OnToggleInfoPanel;
        OnReveal = o.OnReveal;
        OnCopyPath = o.OnCopyPath;
        OnDelete = o.OnDelete;
        OnExtract = o.OnExtract;
        OnPlayVideo = o.OnPlayVideo;
        OnDropFiles = o.OnDropFiles;
        OnRequestExit = o.OnRequestExit;
        OnBind = o.OnBind;

        SyncTrackedDirectoryState();
        var nextActivePath = ResolveSelection().ActiveEntry?.FullPath;
        var activeSelectionChanged = !string.Equals(prevActivePath, nextActivePath, StringComparison.Ordinal);

        if (thumbChanged)
        {
            _thumbMissCache.Clear();
            Interlocked.Increment(ref _folderCoverGeneration);
            _folderCoverCache.Clear();
            _ownedPhotoCoverService?.ClearPortfolioCache();
        }
        if (tagServiceChanged)
        {
            SyncTagServiceSubscription();
            _tagsLoadedPath = null;
            _activeTags = [];
            _sidebarTags = [];
        }
        if (metadataServiceChanged)
        {
            ClearImagePixelSizeCache();
            CancelImagePixelSizeLoad();
        }
        if (activeSelectionChanged)
        {
            _lastAutoScrollPreferCenter = false;
            _tagPopupOpen = false;
            _textPreviewScroll.JumpTo(0, 0);
            CancelImagePixelSizeLoad();
        }

        if (IsMounted)
        {
            ObserveCloudEntries();
            if (layoutInsetChanged)
                ScheduleStageViewportMeasure();
            Invalidate();
        }
        if (IsSyncActive && (dirChanged || loadingChanged || entriesChanged || selectionPropsChanged || syncCallbackAdded))
        {
            ScheduleSelectionSyncIfNeeded();
        }
    }

    private static bool SelectedEntriesEquivalent(IReadOnlyList<FileSystemEntry>? a, IReadOnlyList<FileSystemEntry>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return false;
        var count = a.Count;
        if (count != b.Count) return false;
        for (var i = 0; i < count; i++)
        {
            if (!string.Equals(a[i]?.FullPath, b[i]?.FullPath, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool SetEqualsOrdinal(HashSet<string> a, HashSet<string> b)
        => ReferenceEquals(a, b) || (a.Count == b.Count && a.SetEquals(b));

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
        RestoreFilmstripHeight();
        ObserveCloudEntries();
        OnBind?.Invoke(this);
        SyncTagServiceSubscription();
        SvgIconCache.FolderStyleChanged += OnFolderStyleChanged;
        _themeChangedHandler = _ =>
        {
            if (IsMounted)
        {
            ObserveCloudEntries();
            Invalidate();
        }
        };
        ThemeStylesheet.Changed += _themeChangedHandler;
        _filmstripScroll.Scrolled += OnFilmstripScrolled;
        _filmstripScroll.ScrollEnd += OnFilmstripScrollEnd;

        ScheduleSelectionSyncIfNeeded();
        ScheduleStageViewportMeasure();

        if (_lastAutoScrolledPath != null)
            ScheduleScrollSelectedIntoView(preferCenter: true);
        else
            ScheduleEdgeFadeSync();
    }

    protected override void OnUnmount()
    {
        CancelPendingSelectionSync();
        _lastDispatchedSync = null;
        OnBind?.Invoke(null);
        UnsubscribeTagService();
        CancelTagLoad();
        CancelImagePixelSizeLoad();
        _tagPopupOpen = false;
        _prevZoneHovered = false;
        _nextZoneHovered = false;
        _hoveredActionId = null;
        _docPreview.Dispose();
        _textPreviewScroll.Stop();
        ClearObservedCloudEntries();
        SvgIconCache.FolderStyleChanged -= OnFolderStyleChanged;
        if (_themeChangedHandler != null)
        {
            ThemeStylesheet.Changed -= _themeChangedHandler;
            _themeChangedHandler = null;
        }
        _filmstripScroll.Scrolled -= OnFilmstripScrolled;
        _filmstripScroll.ScrollEnd -= OnFilmstripScrollEnd;
        _filmstripScroll.Stop();
        ReleaseResizeCapture();
        Interlocked.Exchange(ref _invalidateScheduled, 0);
        Interlocked.Exchange(ref _stageViewportInvalidateScheduled, 0);
        _stageViewportWidth = 0f;
        _stageViewportHeight = 0f;
        _activeIsImage = false;
        Interlocked.Increment(ref _scrollReqSeq);
        _ownedPhotoCoverService?.ClearPortfolioCache();
        base.OnUnmount();
    }

    private void RestoreFilmstripHeight()
    {
        var saved = (Settings ?? App.Services?.GetService<ISettingsService>())?.Get(FilmstripHeightSettingKey, (double)DefaultFilmstripHeight)
            ?? DefaultFilmstripHeight;
        _filmstripHeight = Math.Clamp(MathF.Round((float)saved), MinFilmstripHeight, MaxFilmstripHeight);
    }

    private void PersistFilmstripHeight()
        => (Settings ?? App.Services?.GetService<ISettingsService>())?.Set(FilmstripHeightSettingKey, Math.Round(_filmstripHeight));

    private void OnFolderStyleChanged()
    {
        Interlocked.Increment(ref _folderCoverGeneration);
        _folderCoverCache.Clear();
        _folderCoverInflight.Clear();
        _ownedPhotoCoverService?.ClearPortfolioCache();
        Avalonia.Threading.Dispatcher.UIThread.Post(PostInvalidateIfMounted);
    }

    internal void OnCloudVisualStateChanged()
    {
        if (!IsMounted) return;
        ObserveCloudEntries();
        _thumbMissCache.Clear();
        Invalidate();
    }

    private void ObserveCloudEntries()
    {
        ClearObservedCloudEntries();
        if (Entries != null)
        {
            for (var i = 0; i < Entries.Count; i++)
            {
                var entry = Entries[i];
                if (entry == null) continue;
                entry.PropertyChanged += OnCloudEntryPropertyChanged;
                _observedCloudEntries.Add(entry);
            }
        }
    }

    private void ClearObservedCloudEntries()
    {
        for (var i = 0; i < _observedCloudEntries.Count; i++)
            _observedCloudEntries[i].PropertyChanged -= OnCloudEntryPropertyChanged;
        _observedCloudEntries.Clear();
    }

    private void OnCloudEntryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FileSystemEntry.IconUrl) or nameof(FileSystemEntry.DetailsIconSource))
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (IsMounted) Invalidate();
            });
            return;
        }

        if (e.PropertyName is not (nameof(FileSystemEntry.IsCloudOnly) or nameof(FileSystemEntry.IsCloudDownloading)))
            return;

        if (sender is FileSystemEntry entry && !string.IsNullOrEmpty(entry.FullPath))
        {
            ThumbCache.RemoveByPathPrefix(entry.FullPath);
            _thumbMissCache.Clear();
            FileSourceCache.Clear();
            _docPreview.InvalidatePath(entry.FullPath);
            ClearImagePixelSizeCache();
            CancelImagePixelSizeLoad();
            var prefix = entry.FullPath + ":";
            foreach (var key in ThumbInflight.Keys)
            {
                if (string.Equals(key, entry.FullPath, StringComparison.Ordinal) || key.StartsWith(prefix, StringComparison.Ordinal))
                    ThumbInflight.TryRemove(key, out _);
            }
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (IsMounted) Invalidate();
        });
    }

    private void PostInvalidateIfMounted()
    {
        if (IsMounted)
        {
            ObserveCloudEntries();
            Invalidate();
        }
    }

    /// <summary>
    /// Coalesces bursts of background thumbnail, collage, and folder cover completions into a single rebuild.
    /// </summary>
    private void RequestCoalescedInvalidate()
    {
        if (!IsMounted) return;
        if (Interlocked.Exchange(ref _invalidateScheduled, 1) != 0) return;
        var task = Task.Run(async () =>
        {
            await Task.Delay(32).ConfigureAwait(false);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _invalidateScheduled, 0);
                if (IsMounted)
        {
            ObserveCloudEntries();
            Invalidate();
        }
            });
        });
        GC.KeepAlive(task);
    }

    private void OnFilmstripScrolled(ScrollEvent e)
    {
        var maxX = GetFilmstripMaxScrollX();
        UpdateEdgeFades((float)e.Offset.X, maxX);
    }

    private void OnFilmstripScrollEnd() => SyncEdgeFadesFromController();

    private float GetFilmstripMaxScrollX()
        => MathF.Max(_filmstripScroll.MaxOffset.X, _filmstripScroll.ContentSize.Width - _filmstripScroll.ViewportSize.Width);

    private void SyncEdgeFadesFromController()
        => UpdateEdgeFades((float)_filmstripScroll.OffsetX, GetFilmstripMaxScrollX());

    private void UpdateEdgeFades(float offsetX, float maxX)
    {
        var nextLeft = maxX > 2f && offsetX > 2f;
        var nextRight = maxX > 2f && offsetX < maxX - 2f;
        if (nextLeft == _showLeftFade && nextRight == _showRightFade) return;
        _showLeftFade = nextLeft;
        _showRightFade = nextRight;
        if (IsMounted)
        {
            ObserveCloudEntries();
            Invalidate();
        }
    }

    private void ScheduleEdgeFadeSync()
    {
        var seq = Interlocked.Increment(ref _scrollReqSeq);
        var task = Task.Run(async () =>
        {
            await Task.Delay(24).ConfigureAwait(false);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || seq != Volatile.Read(ref _scrollReqSeq)) return;
                SyncEdgeFadesFromController();
            });
        });
        GC.KeepAlive(task);
    }

    private void ScheduleScrollSelectedIntoView(bool preferCenter)
    {
        var seq = Interlocked.Increment(ref _scrollReqSeq);
        var task = Task.Run(async () =>
        {
            await Task.Delay(24).ConfigureAwait(false);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || seq != Volatile.Read(ref _scrollReqSeq)) return;
                SyncEdgeFadesFromController();
                if (_selectedTileRef.Current is not { } selEl || _filmstripRef.Current is not { } stripEl) return;
                var stripRect = stripEl.GetBoundingClientRect();
                var tileRect = selEl.GetBoundingClientRect();
                if (stripRect.Width <= 1f || tileRect.Width <= 1f) return;
                const float fadePad = 28f;
                var visible = tileRect.X >= stripRect.X + fadePad
                    && tileRect.X + tileRect.Width <= stripRect.X + stripRect.Width - fadePad;
                if (!visible)
                    _ = _filmstripScroll.ScrollIntoView(selEl, preferCenter ? ScrollAlignment.Center : ScrollAlignment.Nearest);
            });
        });
        GC.KeepAlive(task);
    }

    private void HandleFilmstripWheel(WheelEvent e)
    {
        var maxX = GetFilmstripMaxScrollX();
        if (maxX <= 0.5f) return;

        var dx = e.DeltaX;
        var dy = e.DeltaY;
        var scale = e.DeltaMode switch
        {
            WheelDeltaMode.Line => 40f,
            WheelDeltaMode.Page => MathF.Max(120f, _filmstripScroll.ViewportSize.Width * 0.85f),
            _ => 1f
        };

        // Route vertical wheel motion horizontally across the filmstrip while honoring horizontal trackpad deltas.
        var deltaX = MathF.Abs(dy) > MathF.Abs(dx) ? dy * scale : dx * scale;
        if (MathF.Abs(deltaX) < 0.01f) return;

        e.PreventDefault();
        e.StopPropagation();

        var curX = (float)_filmstripScroll.OffsetX;
        var now = Environment.TickCount64;
        var useSmooth = !e.IsPrecise && !MotionHelpers.PrefersReducedMotion;
        var baseX = useSmooth && now - _lastWheelTickMs < 180 ? _wheelTargetX : curX;
        var nextX = Math.Clamp(baseX + deltaX, 0f, maxX);
        _wheelTargetX = nextX;
        _lastWheelTickMs = now;

        if (!useSmooth && MathF.Abs(nextX - curX) <= 0.1f) return;

        if (useSmooth)
            _ = _filmstripScroll.ScrollTo(nextX, 0, new ScrollAnimation(TimeSpan.FromMilliseconds(110), ScrollEasing.EaseOut));
        else
            _filmstripScroll.JumpTo(nextX, 0);

        UpdateEdgeFades(nextX, maxX);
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

    private void FocusRoot() => _rootRef.Current?.Focus();

    private static ImageSource GetCachedBitmapSource(global::AwAUI.Graphics.Bitmap bitmap)
        => BitmapSourceCache.GetValue(bitmap, static bmp => ImageSource.FromBitmap(bmp));

    private static ImageSource GetCachedFileImageSource(string fullPath, long lastWriteTicks, long size)
    {
        var cacheKey = $"{fullPath}|{lastWriteTicks}|{size}";
        if (FileSourceCache.TryGetValue(cacheKey, out var cached))
            return cached;
        var src = ImageSource.FromFile(fullPath);
        FileSourceCache.Set(cacheKey, src);
        return src;
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        SyncTrackedDirectoryState();
        var resolvedSelection = ResolveSelection();
        var activeIndex = resolvedSelection.ActiveIndex;
        var active = resolvedSelection.ActiveEntry;
        if (!IsDirectoryLoading && active != null)
            RememberGalleryPosition(activeIndex, active);
        if (!string.Equals(_lastActivePath, active?.FullPath, StringComparison.Ordinal))
        {
            _lastActivePath = active?.FullPath;
            _zoomed = false;
            _rotationDegrees = 0;
            _showCheckerboard = true;
            _tagPopupOpen = false;
            _hoveredActionId = null;
            _textPreviewScroll.JumpTo(0, 0);
            _docPreview.CancelActiveTextLoad();
            CancelImagePixelSizeLoad();
            QueueTagDotsLoad(active);
        }
        if (activeIndex <= 0) _prevZoneHovered = false;
        if (activeIndex < 0 || activeIndex >= Entries.Count - 1) _nextZoneHovered = false;
        else if (active != null && !active.IsVirtual
            && !string.Equals(_tagsLoadedPath, active.FullPath, StringComparison.Ordinal)
            && ResolveTagService() != null)
        {
            QueueTagDotsLoad(active);
        }

        var previewKind = active != null ? GalleryDocumentPreview.Classify(active) : GalleryPreviewKind.Placeholder;
        _activeIsImage = active != null && previewKind == GalleryPreviewKind.Image;
        GalleryImagePixelSize? activeImagePixelSize = null;
        if (_activeIsImage && GalleryDocumentPreview.CanLoadLocalPreview(active))
            activeImagePixelSize = GetOrQueueActiveImagePixelSize(active!);
        else
            CancelImagePixelSizeLoad();

        var loadedText = active != null && previewKind == GalleryPreviewKind.Text
            ? _docPreview.GetReadyText(active)
            : null;
        if (active != null && !string.Equals(_lastAutoScrolledPath, active.FullPath, StringComparison.Ordinal))
        {
            _lastAutoScrolledPath = active.FullPath;
            if (IsMounted)
                ScheduleScrollSelectedIntoView(_lastAutoScrollPreferCenter);
        }

        var thumbShadow = dark
            ? "0 2px 10px rgba(0, 0, 0, 0.55)"
            : "0 2px 8px rgba(0, 0, 0, 0.16)";

        var root = new Div
        {
            Ref = _rootRef,
            TabIndex = 0,
            Role = Role.Region,
            Style = "flex:1;display:flex;flex-direction:column;min-height:0;min-width:0;overflow:hidden;outline:none;",
            OnPointerMove = e =>
            {
                if (_resizingFilmstrip)
                {
                    UpdateFilmstripResize(e);
                    return;
                }
                TryStartPendingDrag(e);
            },
            OnPointerUp = e =>
            {
                if (_resizingFilmstrip)
                    EndFilmstripResize(e);
                ClearPendingDrag();
            },
            OnPointerCancel = e =>
            {
                if (_resizingFilmstrip)
                    EndFilmstripResize(e);
                ClearPendingDrag();
            },
            OnKeyDown = ke => HandleKeyInput(
                ke.Key,
                ke.Modifiers,
                FileDragService.IsSpaceKey(ke),
                () => ke.PreventDefault(),
                () => ke.StopPropagation())
        };

        // ── Row 0: Symmetrically inset rounded gallery stage (matches Views/FileListView.Gallery.cs:148 & GalleryStyles.axaml) ──
        var stageLeft = IsSidebarOpen ? 4 : 8;
        var stageRight = IsInfoPanelOpen ? 6 : 4;
        var stageHost = new Div
        {
            Key = "gallery-stage-host",
            Style = $"position:relative;flex:1;min-height:0;min-width:0;margin:4px {stageRight}px 0px {stageLeft}px;border-radius:10px;overflow:visible;display:flex;flex-direction:column;"
        };
        var stageRim = dark
            ? "border:0.5px solid rgba(255,255,255,0.06);box-sizing:border-box;"
            : "border:none;";
        var stageBody = new Div
        {
            Key = "gallery-stage-body",
            Style = $"position:relative;z-index:1;flex:1;min-height:0;min-width:0;border-radius:10px;background:var(--gallery-stage-bg);{stageRim}overflow:hidden;display:flex;flex-direction:column;"
        };

        var hero = new Div
        {
            Key = "gallery-hero",
            Style = "position:relative;flex:1;min-height:0;display:flex;flex-direction:column;align-items:center;justify-content:center;"
        };
        hero.Children.Add(new DrawingSurface
        {
            Key = "gallery-stage-viewport-observer",
            Style = "position:absolute;left:16px;top:14px;right:16px;bottom:68px;pointer-events:none;z-index:0;",
            ClipToBounds = false,
            AlwaysRepaint = false,
            Draw = ctx => ObserveStageViewportSize(ctx.ContentBox.Width, ctx.ContentBox.Height)
        });

        if (active != null)
        {
            var isImage = previewKind == GalleryPreviewKind.Image;
            var isText = previewKind == GalleryPreviewKind.Text;
            var isHeroCut = CutPaths.Contains(active.FullPath);
            var isHeroDragOver = active.IsDirectory && _dragOverPath != null
                && string.Equals(active.FullPath, _dragOverPath, StringComparison.Ordinal);
            var heroDropStyle = isHeroDragOver
                ? "border-radius:14px;background:rgba(36,99,212,0.10);box-shadow:inset 0 0 0 2px #2463D4;"
                : "";
            var heroCutStyle = isHeroCut ? "opacity:0.45;" : "";

            var heroKey = $"hero:{active.FullPath}";
            var stageLayoutStyle = isText
                ? $"position:relative;z-index:1;flex:1;width:100%;min-height:0;padding:14px 16px 68px 16px;overflow:hidden;display:flex;align-items:stretch;justify-content:flex-start;cursor:default;box-sizing:border-box;{heroDropStyle}{heroCutStyle}"
                : _zoomed && isImage
                    ? $"position:relative;z-index:1;flex:1;width:100%;min-height:0;padding:14px 16px 68px 16px;overflow:auto;display:flex;align-items:flex-start;justify-content:flex-start;cursor:zoom-out;box-sizing:border-box;{heroDropStyle}{heroCutStyle}"
                    : $"position:relative;z-index:1;flex:1;width:100%;min-height:0;padding:14px 16px 68px 16px;overflow:hidden;display:flex;align-items:center;justify-content:center;cursor:{(isImage ? "zoom-in" : "default")};box-sizing:border-box;{heroDropStyle}{heroCutStyle}";
            var canvasWrap = new Div
            {
                Key = heroKey,
                Ref = _heroCanvasRef,
                Style = stageLayoutStyle,
                OnPointerDown = e =>
                {
                    FocusRoot();
                    if (_tagPopupOpen)
                    {
                        _tagPopupOpen = false;
                        Invalidate();
                    }
                    if (e.Button != PointerButtons.Left) return;
                    BeginPendingDrag(e, active);
                    if (_doubleClick.RegisterClick(heroKey, e.Position, e.ClickCount))
                        ActivateHeroDoubleClick(active, isImage);
                },
                OnDoubleClick = e =>
                {
                    if (_doubleClick.TryClaimOpenFromDoubleClick(heroKey, e.Position))
                        ActivateHeroDoubleClick(active, isImage);
                },
                OnDragEnter = active.IsDirectory ? de => HandleDirectoryDragOver(de, active.FullPath) : null,
                OnDragOver = active.IsDirectory ? de => HandleDirectoryDragOver(de, active.FullPath) : null,
                OnDragLeave = active.IsDirectory ? _ => HandleDirectoryDragLeave(active.FullPath) : null,
                OnDrop = active.IsDirectory ? de => HandleDirectoryDrop(de, active.FullPath) : null
            };
            canvasWrap.Children.Add(BuildHeroVisual(active, previewKind, _zoomed, _rotationDegrees, _showCheckerboard, thumbShadow, dark, activeImagePixelSize));
            hero.Children.Add(canvasWrap);

            // Hover-only glass Left / Right navigation zones (matches Views/FileGalleryView.axaml & ButtonStyles.axaml)
            if (Entries.Count > 1)
            {
                if (activeIndex > 0)
                {
                    hero.Children.Add(BuildNavChevron(leftSide: true, hovered: _prevZoneHovered, dark, () =>
                    {
                        FocusRoot();
                        StepSelection(activeIndex, -1, preferCenter: true);
                    }));
                }
                if (activeIndex >= 0 && activeIndex < Entries.Count - 1)
                {
                    hero.Children.Add(BuildNavChevron(leftSide: false, hovered: _nextZoneHovered, dark, () =>
                    {
                        FocusRoot();
                        StepSelection(activeIndex, 1, preferCenter: true);
                    }));
                }
            }

            if (_tagPopupOpen && !active.IsVirtual)
                hero.Children.Add(BuildTagPopup(active, dark));

            // Re-check loaded text in case BuildHeroVisual resolved it synchronously from cache.
            loadedText ??= previewKind == GalleryPreviewKind.Text ? _docPreview.GetReadyText(active) : null;

            // Floating bottom liquid-glass action & metadata pill (1:1 with PreviewActionBar.axaml)
            hero.Children.Add(BuildFloatingActionBar(active, activeIndex, Entries.Count, previewKind, loadedText, activeImagePixelSize, dark));
        }
        else
        {
            hero.Children.Add(new Span("此文件夹为空")
            {
                Style = "font-size:13px;color:var(--text-muted);"
            });
        }

        stageBody.Children.Add(hero);
        stageHost.Children.Add(stageBody);
        stageHost.Children.Add(OuterShadowSurface.CreateLayer(ShadowPreset.SettingsSurface, 10f, isDarkOverride: dark, zIndex: 2));
        root.Children.Add(stageHost);

        // ── Row 1: Transparent draggable resize splitter with centered 36×3 handle (84–168px) ──
        var dividerActive = _resizingFilmstrip || _filmstripDividerHovered;
        var divider = new Div
        {
            Key = "gallery-splitter",
            Style = "position:relative;height:12px;min-height:12px;display:flex;align-items:center;justify-content:center;cursor:row-resize;flex-shrink:0;z-index:6;",
            OnPointerEnter = _ =>
            {
                if (!_filmstripDividerHovered)
                {
                    _filmstripDividerHovered = true;
                    Invalidate();
                }
            },
            OnPointerLeave = _ =>
            {
                if (_filmstripDividerHovered && !_resizingFilmstrip)
                {
                    _filmstripDividerHovered = false;
                    Invalidate();
                }
            },
            OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Left) return;
                e.StopPropagation();
                _resizingFilmstrip = true;
                _filmstripResizeStartY = e.Position.Y;
                _filmstripResizeStartHeight = _filmstripHeight;
                _resizePointerId = e.PointerId;
                _resizeCaptureElement = e.CurrentTarget;
                e.CurrentTarget?.SetPointerCapture(e.PointerId);
                Invalidate();
            },
            OnPointerMove = e =>
            {
                if (!_resizingFilmstrip) return;
                e.StopPropagation();
                UpdateFilmstripResize(e);
            },
            OnPointerUp = e =>
            {
                if (!_resizingFilmstrip) return;
                e.StopPropagation();
                EndFilmstripResize(e);
            },
            OnPointerCancel = e =>
            {
                if (!_resizingFilmstrip) return;
                e.StopPropagation();
                EndFilmstripResize(e);
            },
            OnDoubleClick = e =>
            {
                e.StopPropagation();
                _filmstripHeight = DefaultFilmstripHeight;
                PersistFilmstripHeight();
                ScheduleEdgeFadeSync();
                ScheduleStageViewportMeasure();
                Invalidate();
            }
        };
        divider.Attributes["title"] = "上下拖动调整胶片条高度，双击恢复默认";
        divider.Children.Add(new Div
        {
            Key = "gallery-splitter-pill",
            Style = dividerActive
                ? "width:36px;height:3px;border-radius:999px;background:var(--gallery-splitter-hover);z-index:1;"
                : "width:36px;height:3px;border-radius:999px;background:var(--gallery-splitter-handle);z-index:1;"
        });
        root.Children.Add(divider);

        // ── Row 2: Bottom horizontal thumbnail filmstrip with edge fade masks (matches FileListView.Gallery.cs GalleryStripMetrics) ──
        var metrics = CalculateFilmstripMetrics(_filmstripHeight);
        var stripH = metrics.StripHeight;
        var frameH = metrics.FrameHeight;
        var frameW = metrics.FrameWidth;
        var cellW = metrics.CellContentWidth;
        var imgSize = metrics.ImageSize;
        var selectedRingColor = dark ? "#74A8FF" : "#2463D4";
        var folderStyle = FolderStyleOverride ?? SvgIconCache.FolderStyle;

        var stripHost = new Div
        {
            Key = "gallery-strip-host",
            Style = $"position:relative;height:{stripH}px;min-height:{stripH}px;background:var(--gallery-filmstrip-bg);flex-shrink:0;overflow:hidden;"
        };

        var strip = new Div
        {
            Key = "gallery-strip",
            Ref = _filmstripRef,
            ScrollController = _filmstripScroll,
            OnWheel = HandleFilmstripWheel,
            Style = $"width:100%;height:100%;display:flex;flex-direction:row;align-items:center;gap:{metrics.OptionGap}px;padding:{metrics.StripPaddingTop}px {metrics.StripPaddingHorizontal}px {metrics.StripPaddingBottom}px {metrics.StripPaddingHorizontal}px;overflow-x:auto;overflow-y:hidden;box-sizing:border-box;"
        };

        HashSet<string>? multiSelectedPaths = null;
        if (resolvedSelection.PreserveMultiSelection && SelectedEntries is { Count: > 1 } multiEntries)
        {
            multiSelectedPaths = new HashSet<string>(StringComparer.Ordinal);
            for (var m = 0; m < multiEntries.Count; m++)
            {
                var mp = multiEntries[m]?.FullPath;
                if (!string.IsNullOrEmpty(mp))
                    multiSelectedPaths.Add(mp);
            }
        }

        var limit = Math.Min(Entries.Count, MaxFilmstripItems);
        for (var i = 0; i < limit; i++)
        {
            var entry = Entries[i];
            var isActive = active != null && string.Equals(entry.FullPath, active.FullPath, StringComparison.Ordinal);
            var isSel = isActive || (multiSelectedPaths != null && multiSelectedPaths.Contains(entry.FullPath));
            var isCut = CutPaths.Contains(entry.FullPath);
            var isDragOver = entry.IsDirectory && _dragOverPath != null
                && string.Equals(entry.FullPath, _dragOverPath, StringComparison.Ordinal);
            var opacityCss = isCut ? "opacity:0.45;" : "";
            var frameBorder = isDragOver
                ? "border:2px solid #2463D4;background:rgba(36,99,212,0.14);box-shadow:0 0 0 2px rgba(36,99,212,0.22);padding:4px;"
                : isSel
                    ? $"border:2px solid {selectedRingColor};background:var(--gallery-tile-surface);box-shadow:var(--gallery-selected-shadow);transform:translateY(-2px) scale(1.04);padding:4px;"
                    : "border:1px solid var(--gallery-tile-border);background:var(--gallery-tile-surface);padding:5px;";

            var cell = new Div
            {
                Key = $"gallery-tile:{entry.FullPath}",
                Ref = isActive ? _selectedTileRef : null,
                TabIndex = 0,
                Role = Role.Option,
                Style = $"width:{metrics.OptionWidth}px;padding:{metrics.OptionPaddingTop}px {metrics.OptionPaddingRight}px {metrics.OptionPaddingBottom}px {metrics.OptionPaddingLeft}px;border-radius:8px;box-sizing:border-box;flex-shrink:0;display:flex;flex-direction:column;align-items:center;gap:4px;cursor:pointer;{opacityCss}",
                OnPointerDown = e =>
                {
                    FocusRoot();
                    if (e.Button != PointerButtons.Left) return;
                    BeginPendingDrag(e, entry);
                    SelectFilmstripEntry(entry, notifyIfUnchanged: true);
                    if (_doubleClick.RegisterClick(entry.FullPath, e.Position, e.ClickCount))
                        OpenEntry(entry);
                },
                OnClick = _ =>
                {
                    FocusRoot();
                    SelectFilmstripEntry(entry, notifyIfUnchanged: false);
                },
                OnDoubleClick = e =>
                {
                    if (_doubleClick.TryClaimOpenFromDoubleClick(entry.FullPath, e.Position))
                        OpenEntry(entry);
                },
                OnDragEnter = entry.IsDirectory ? de => HandleDirectoryDragOver(de, entry.FullPath) : null,
                OnDragOver = entry.IsDirectory ? de => HandleDirectoryDragOver(de, entry.FullPath) : null,
                OnDragLeave = entry.IsDirectory ? _ => HandleDirectoryDragLeave(entry.FullPath) : null,
                OnDrop = entry.IsDirectory ? de => HandleDirectoryDrop(de, entry.FullPath) : null
            };
            cell.Attributes["title"] = entry.DisplayName;
            cell.Attributes["aria-label"] = entry.DisplayName;
            cell.Attributes["aria-selected"] = isSel ? "true" : "false";

            var thumbFrame = new Div
            {
                Key = $"gallery-tile-frame:{entry.FullPath}",
                Style = $"position:relative;width:{frameW}px;height:{frameH}px;border-radius:8px;display:flex;align-items:center;justify-content:center;box-sizing:border-box;overflow:hidden;transition:transform 140ms ease;{frameBorder}"
            };
            thumbFrame.Children.Add(BuildFilmstripVisual(entry, imgSize, dark, folderStyle));
            if (entry.IsCloudOnly || entry.IsCloudDownloading)
            {
                thumbFrame.Children.Add(new CloudOverlaySurface
                {
                    Key = $"gallery-tile-cloud:{entry.FullPath}",
                    Entry = entry,
                    Width = imgSize,
                    Height = imgSize
                });
            }
            if (!entry.IsDirectory && IsVideoExtension(entry.Extension))
                thumbFrame.Children.Add(BuildFilmstripVideoBadge());

            var labelBg = isSel ? "background:var(--interaction-selected);" : "background:transparent;";
            var labelTextColor = isSel
                ? (dark ? global::AwAUI.Color.FromRgb(138, 180, 255) : global::AwAUI.Color.FromRgb(36, 99, 212))
                : (dark ? global::AwAUI.Color.FromRgb(184, 190, 200) : global::AwAUI.Color.FromRgb(74, 80, 90));
            var labelPill = new Div
            {
                Style = $"width:100%;max-width:100%;padding:1px 4px;border-radius:4px;{labelBg}box-sizing:border-box;",
                Children =
                {
                    new GalleryFileName
                    {
                        Key = $"gallery-tile-name:{entry.FullPath}",
                        Text = entry.DisplayName,
                        FontSize = 10.5f,
                        LineHeight = 14f,
                        FontWeight = isSel ? global::AwAUI.Graphics.Text.FontWeight.Medium : global::AwAUI.Graphics.Text.FontWeight.Normal,
                        Color = labelTextColor,
                        TextAlign = global::AwAUI.Text.TextAlign.Center,
                        MaxWidth = MathF.Max(16f, cellW - 8f),
                        StretchWidth = true,
                        Settings = Settings,
                        Typography = Typography
                    }
                }
            };

            cell.Children.Add(thumbFrame);
            cell.Children.Add(labelPill);
            strip.Children.Add(cell);
        }

        stripHost.Children.Add(AppScrollArea.Wrap(
            strip,
            hostStyle: "position:relative;width:100%;height:100%;overflow:hidden;",
            vertical: false,
            horizontal: true,
            controller: _filmstripScroll,
            key: "gallery-strip-scroll"));

        // Edge fade masks (matching ThemeTokens.axaml GalleryEdgeFadeLeftBrush / GalleryEdgeFadeRightBrush)
        var edgeColor = dark ? "#1B1D21" : "#FFFFFF";
        var edgeTransparent = dark ? "rgba(27,29,33,0)" : "rgba(255,255,255,0)";
        if (_showLeftFade)
        {
            stripHost.Children.Add(new Div
            {
                Key = "gallery-edge-fade-left",
                Style = $"position:absolute;left:0;top:0;bottom:0;width:28px;background:linear-gradient(90deg,{edgeColor} 0%,{edgeTransparent} 100%);pointer-events:none;z-index:4;"
            });
        }
        if (_showRightFade)
        {
            stripHost.Children.Add(new Div
            {
                Key = "gallery-edge-fade-right",
                Style = $"position:absolute;right:0;top:0;bottom:0;width:28px;background:linear-gradient(90deg,{edgeTransparent} 0%,{edgeColor} 100%);pointer-events:none;z-index:4;"
            });
        }

        root.Children.Add(stripHost);
        return root;
    }

    private Node BuildFloatingActionBar(
        FileSystemEntry entry,
        int index,
        int total,
        GalleryPreviewKind previewKind,
        string? loadedText,
        GalleryImagePixelSize? activeImagePixelSize,
        bool dark)
    {
        var isImage = previewKind == GalleryPreviewKind.Image;
        var isVideo = previewKind == GalleryPreviewKind.Video;
        var isAudio = previewKind == GalleryPreviewKind.Audio;
        var isLocal = !entry.IsVirtual && Path.IsPathFullyQualified(entry.FullPath);
        var ext = GalleryDocumentPreview.GetNormalizedExtension(entry);
        var isArchive = !entry.IsDirectory && GalleryDocumentPreview.IsArchiveExtension(ext);
        var clipboardAvailable = ResolveClipboardService() != null;
        var launcherAvailable = ResolveLauncherService() != null;
        var tagAvailable = OnTag != null || ResolveTagService() != null;

        var bar = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;padding:4px 5px 4px 10px;max-width:92vw;box-sizing:border-box;"
        };

        if (total > 0)
        {
            bar.Children.Add(new Div
            {
                Key = "gallery-bar-counter",
                Style = "display:flex;align-items:center;justify-content:center;padding:2px 8px;border-radius:999px;background:var(--gallery-counter-pill);font-size:10px;line-height:1.2;flex-shrink:0;box-sizing:border-box;",
                Children =
                {
                    new Span($"{index + 1} / {total}")
                    {
                        Style = "font-size:10px;line-height:1.2;font-weight:500;color:var(--text-secondary);white-space:nowrap;display:block;"
                    }
                }
            });
        }

        if (!IsInfoPanelOpen)
        {
            bar.Children.Add(new GalleryFileName
            {
                Key = "gallery-bar-name",
                Text = entry.DisplayName,
                FontSize = 11f,
                FontWeight = global::AwAUI.Graphics.Text.FontWeight.Medium,
                Color = dark ? global::AwAUI.Color.FromRgb(236, 238, 242) : global::AwAUI.Color.FromRgb(29, 29, 31),
                TextAlign = global::AwAUI.Text.TextAlign.Left,
                MaxWidth = 190f,
                StretchWidth = false,
                Settings = Settings,
                Typography = Typography
            });

            var meta = BuildEntryMetaText(entry, isImage, activeImagePixelSize);
            if (!string.IsNullOrWhiteSpace(meta))
            {
                bar.Children.Add(new Span(meta)
                {
                    Key = "gallery-bar-meta",
                    Style = "font-size:10px;line-height:1.35;color:var(--text-muted);max-width:220px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                });
            }
        }

        if (_activeTags.Count > 0 && string.Equals(_tagsLoadedPath, entry.FullPath, StringComparison.Ordinal))
        {
            var dots = new Div
            {
                Key = "gallery-bar-tags",
                Style = "display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;"
            };
            var names = new List<string>(Math.Min(5, _activeTags.Count));
            var dotLimit = Math.Min(5, _activeTags.Count);
            for (var i = 0; i < dotLimit; i++)
            {
                var tag = _activeTags[i];
                names.Add(tag.DisplayName);
                var hex = string.IsNullOrWhiteSpace(tag.ColorHex) ? "#8E8E93" : tag.ColorHex;
                dots.Children.Add(new Div
                {
                    Style = $"width:7px;height:7px;border-radius:999px;background:{hex};flex-shrink:0;"
                });
            }
            dots.Attributes["title"] = string.Join(" · ", names);
            bar.Children.Add(dots);
        }

        var actions = new Div
        {
            Key = "gallery-bar-actions",
            Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;"
        };

        if (isVideo)
        {
            actions.Children.Add(BuildIconToolButton(
                "play-video", AppIcons.Play, "播放视频",
                flipX: false, active: false, dark, () =>
                {
                    FocusRoot();
                    HandlePlayVideo(entry);
                }));
        }

        if (isImage)
        {
            actions.Children.Add(BuildIconToolButton(
                "zoom", AppIcons.Resize, _zoomed ? "适应窗口 (Z)" : "放大查看 (Z)",
                flipX: false, active: _zoomed, dark, () =>
                {
                    FocusRoot();
                    _zoomed = !_zoomed;
                    Invalidate();
                }));
            actions.Children.Add(BuildIconToolButton(
                "rotate", AppIcons.RotateClockwise, "向右旋转 90° (R)",
                flipX: false, active: false, dark, () =>
                {
                    FocusRoot();
                    _rotationDegrees = (_rotationDegrees + 90) % 360;
                    Invalidate();
                }));
            actions.Children.Add(BuildIconToolButton(
                "checkerboard", AppIcons.Checkerboard, "切换透明背景格 (C)",
                flipX: false, active: _showCheckerboard, dark, () =>
                {
                    FocusRoot();
                    _showCheckerboard = !_showCheckerboard;
                    Invalidate();
                }));
            if (OnCopyImage != null || clipboardAvailable)
            {
                actions.Children.Add(BuildIconToolButton(
                    "copy-image", AppIcons.Copy, "复制图片",
                    flipX: false, active: false, dark, () =>
                    {
                        FocusRoot();
                        HandleCopyImage(entry);
                    }));
            }
        }

        if (loadedText != null && (OnCopyText != null || clipboardAvailable))
        {
            var textToCopy = loadedText;
            actions.Children.Add(BuildIconToolButton(
                "copy-text", AppIcons.Copy, "复制文本",
                flipX: false, active: false, dark, () =>
                {
                    FocusRoot();
                    HandleCopyText(textToCopy);
                }));
        }

        if (isArchive && isLocal && OnExtract != null)
        {
            actions.Children.Add(BuildIconToolButton(
                "extract", AppIcons.Extract, "解压到文件夹",
                flipX: false, active: false, dark, () =>
                {
                    FocusRoot();
                    OnExtract(entry);
                }));
        }

        if (!entry.IsVirtual && tagAvailable)
        {
            actions.Children.Add(BuildIconToolButton(
                "tag", AppIcons.Tag, "标签 (T)",
                flipX: false, active: _tagPopupOpen, dark, () =>
                {
                    FocusRoot();
                    HandleTagAction(entry);
                }));
        }

        if (!entry.IsVirtual)
        {
            actions.Children.Add(BuildIconToolButton(
                "open",
                isAudio ? AppIcons.Play : AppIcons.Open,
                entry.IsDirectory ? "打开文件夹" : (isAudio ? "播放" : "打开"),
                flipX: false, active: false, dark, () =>
                {
                    FocusRoot();
                    OpenEntry(entry);
                }));
        }

        if (!entry.IsVirtual && !entry.IsDirectory && OnPreview != null)
        {
            actions.Children.Add(BuildIconToolButton(
                "quick-look", AppIcons.ExpandPreview, "快速预览 (空格)",
                flipX: false, active: false, dark, () =>
                {
                    FocusRoot();
                    OnPreview(entry);
                }));
        }

        actions.Children.Add(BuildIconToolButton(
            "info", AppIcons.Info, "显示信息 (I)",
            flipX: false, active: IsInfoPanelOpen, dark, () =>
            {
                FocusRoot();
                OnToggleInfoPanel?.Invoke();
            }));

        if (isLocal && (OnReveal != null || launcherAvailable))
        {
            actions.Children.Add(BuildIconToolButton(
                "reveal", AppIcons.Location, "在访达中显示",
                flipX: false, active: false, dark, () =>
                {
                    FocusRoot();
                    HandleReveal(entry);
                }));
        }

        if (!entry.IsVirtual && (OnCopyPath != null || clipboardAvailable))
        {
            actions.Children.Add(BuildIconToolButton(
                "copy-path", AppIcons.CopyPath, "复制路径",
                flipX: false, active: false, dark, () =>
                {
                    FocusRoot();
                    HandleCopyPath(entry);
                }));
        }

        if (!entry.IsVirtual && entry.IsWritable)
        {
            actions.Children.Add(BuildIconToolButton(
                "delete", AppIcons.Delete, "移到废纸篓",
                flipX: false, active: false, dark, () =>
                {
                    FocusRoot();
                    HandleDelete(entry);
                }, danger: true));
        }

        if (actions.Children.Count > 0)
        {
            bar.Children.Add(new Div { Style = "width:1px;height:16px;background:var(--workspace-divider);margin:0 4px;flex-shrink:0;" });
            bar.Children.Add(actions);
        }

        var pillWrap = new Div
        {
            Style = "pointer-events:auto;max-width:96%;overflow:visible;",
            OnPointerDown = e => e.StopPropagation(),
            Children =
            {
                new AwBackdropGlassSurface
                {
                    Key = "gallery-action-bar-glass",
                    CornerRadius = 19f,
                    IsPopupGlass = true,
                    ForceLiveBlur = true,
                    BlurRadius = dark ? 24f : 18f,
                    OuterShadow = ShadowPreset.WorkspacePanelCard,
                    RimThickness = 0.5f,
                    Child = bar
                }
            }
        };

        return new Div
        {
            Key = "gallery-action-bar",
            Style = "position:absolute;left:14px;right:14px;bottom:14px;display:flex;justify-content:center;pointer-events:none;z-index:8;",
            Children = { pillWrap }
        };
    }

    private Node BuildTagPopup(FileSystemEntry entry, bool dark)
    {
        var appliedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _activeTags.Count; i++)
            appliedNames.Add(_activeTags[i].Name);

        var list = new Div
        {
            Style = "display:flex;flex-direction:column;gap:2px;padding:6px;min-width:176px;max-width:240px;max-height:220px;overflow-y:auto;box-sizing:border-box;"
        };

        if (_sidebarTags.Count == 0)
        {
            list.Children.Add(new Span("暂无可用标签")
            {
                Style = "font-size:12px;color:var(--text-muted);padding:6px 10px;"
            });
        }
        else
        {
            for (var i = 0; i < _sidebarTags.Count; i++)
            {
                var tag = _sidebarTags[i];
                var applied = appliedNames.Contains(tag.Name);
                var hex = string.IsNullOrWhiteSpace(tag.ColorHex) ? "#8E8E93" : tag.ColorHex;
                var row = new Div
                {
                    Key = $"gallery-tag-option:{tag.Name}",
                    Class = applied ? "gallery-tag-option active" : "gallery-tag-option",
                    Style = $"display:flex;flex-direction:row;align-items:center;gap:8px;padding:6px 10px;border-radius:6px;cursor:pointer;background:{(applied ? "var(--interaction-selected)" : "transparent")};",
                    OnClick = _ => ToggleTagMembership(entry, tag, applied),
                    Children =
                    {
                        new Div { Style = $"width:8px;height:8px;border-radius:999px;background:{hex};flex-shrink:0;" },
                        new Span(tag.DisplayName)
                        {
                            Style = "flex:1;font-size:12px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                        },
                        new Span(applied ? "✓" : "")
                        {
                            Style = "font-size:11px;font-weight:600;color:var(--accent);width:12px;text-align:right;flex-shrink:0;"
                        }
                    }
                };
                row.Attributes["data-tag-name"] = tag.Name;
                row.Attributes["data-tag-applied"] = applied ? "true" : "false";
                list.Children.Add(row);
            }
        }

        var popup = new Div
        {
            Key = "gallery-tag-popup",
            Style = "position:absolute;left:50%;bottom:58px;transform:translateX(-50%);pointer-events:auto;z-index:9;overflow:visible;",
            OnPointerDown = e => e.StopPropagation(),
            Children =
            {
                new AwBackdropGlassSurface
                {
                    CornerRadius = 12f,
                    IsPopupGlass = true,
                    ForceLiveBlur = true,
                    BlurRadius = dark ? 24f : 18f,
                    OuterShadow = ShadowPreset.PopupGlass,
                    RimThickness = 0.5f,
                    Child = list
                }
            }
        };
        popup.Attributes["data-gallery-popup"] = "tag";
        return popup;
    }

    private string BuildEntryMetaText(FileSystemEntry entry, bool isImage, GalleryImagePixelSize? activeImagePixelSize)
    {
        if (entry.IsDirectory && !entry.IsApplication && CollageCache.TryGetValue(entry.FullPath, out var cached))
        {
            var countLabel = FormatFolderItemCount(cached.ItemCount, cached.CountTruncated);
            return string.IsNullOrWhiteSpace(entry.ModifiedText)
                ? countLabel
                : $"{countLabel} · {entry.ModifiedText}";
        }

        if (isImage)
        {
            return GalleryImageFitLayout.BuildImageMetaText(
                activeImagePixelSize,
                entry.IsDirectory ? null : entry.FormattedSize,
                _rotationDegrees,
                entry.KindText,
                entry.ModifiedText);
        }

        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(entry.KindText)) parts.Add(entry.KindText);
        if (!entry.IsDirectory && !string.IsNullOrWhiteSpace(entry.FormattedSize)) parts.Add(entry.FormattedSize);
        if (parts.Count == 0 && !string.IsNullOrWhiteSpace(entry.ModifiedText)) parts.Add(entry.ModifiedText);
        return string.Join(" · ", parts);
    }

    private static string FormatFolderItemCount(int count, bool truncated)
    {
        if (count <= 0) return "空文件夹";
        return truncated ? $"{count}+ 项" : $"{count} 项";
    }

    private void ActivateHeroDoubleClick(FileSystemEntry active, bool isImage)
    {
        if (isImage)
        {
            _zoomed = !_zoomed;
            Invalidate();
            return;
        }
        OpenEntry(active);
    }

    private void UpdateFilmstripResize(PointerEvent e)
    {
        var delta = _filmstripResizeStartY - e.Position.Y;
        _filmstripHeight = Math.Clamp(_filmstripResizeStartHeight + delta, MinFilmstripHeight, MaxFilmstripHeight);
        Invalidate();
    }

    private void EndFilmstripResize(PointerEvent? e)
    {
        ReleaseResizeCapture(e?.PointerId);
        _resizingFilmstrip = false;
        PersistFilmstripHeight();
        ScheduleEdgeFadeSync();
        ScheduleStageViewportMeasure();
        if (IsMounted)
        {
            ObserveCloudEntries();
            Invalidate();
        }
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

    private void BeginPendingDrag(PointerEvent e, FileSystemEntry entry)
    {
        _dragPending = true;
        _dragEntry = entry;
        _dragStartPos = e.Position;
        _dragSourceElement = e.CurrentTarget;
    }

    private void TryStartPendingDrag(PointerEvent e)
    {
        if (!_dragPending || _dragEntry == null || _dragSourceElement == null) return;
        var dx = e.Position.X - _dragStartPos.X;
        var dy = e.Position.Y - _dragStartPos.Y;
        if (MathF.Sqrt(dx * dx + dy * dy) < FileDragService.DragStartThresholdPx) return;
        var entry = _dragEntry;
        var sourceEl = _dragSourceElement;
        ClearPendingDrag();
        var icon = ResolveDragIcon(entry);
        FileDragService.BeginFileDrag(
            sourceEl,
            [entry.FullPath],
            primaryIcon: icon,
            primaryIsDirectory: entry.IsDirectory && !entry.IsApplication);
    }

    private void ClearPendingDrag()
    {
        _dragPending = false;
        _dragEntry = null;
        _dragSourceElement = null;
    }

    private static Avalonia.Media.Imaging.Bitmap GetCachedTypeIcon(string iconKey, string extension, bool isDirectory, int size, FolderPhotoCoverStyle style)
    {
        var effectiveStyle = isDirectory ? style : FolderPhotoCoverStyle.Default;
        var badge = isDirectory ? string.Empty : FileIconRenderer.GetBadgeExtension(iconKey, extension);
        var key = new GalleryTypeIconKey(iconKey, badge, isDirectory, size, effectiveStyle);
        if (TypeIconCache.TryGetValue(key, out var cached))
            return cached;

        var bmp = isDirectory
            ? SvgIconCache.GetFolderIcon(size, effectiveStyle)
            : SvgIconCache.GetFileIcon(iconKey, badge, size);

        if (TypeIconCache.Count >= 256)
            TypeIconCache.Clear();
        TypeIconCache[key] = bmp;
        return bmp;
    }

    private Avalonia.Media.Imaging.Bitmap? ResolveDragIcon(FileSystemEntry entry)
    {
        if (entry.IsDirectory && !entry.IsApplication)
            return GetCachedTypeIcon("folder", string.Empty, true, 96, SvgIconCache.FolderStyle);
        if (IsImageExtension(entry.Extension) && ThumbCache.TryGetValue($"{entry.FullPath}:128", out var cached) && cached != null)
            return cached;
        return GetCachedTypeIcon(entry.IconKey, entry.Extension, false, 96, FolderPhotoCoverStyle.Default);
    }

    private void HandleDirectoryDragOver(DragEvent de, string targetDir)
    {
        var sources = FileDragService.ExtractPaths(de.Data);
        var crossVolume = HasCrossVolumeSource(sources, targetDir);
        var effect = FileDropPolicy.GetEffect(sources, targetDir, de.AllowedEffects, de.Modifiers, crossVolume);
        de.Effect = effect;

        var nextOver = effect != DragDropEffects.None ? targetDir : null;
        if (effect != DragDropEffects.None)
            de.PreventDefault();

        if (!string.Equals(_dragOverPath, nextOver, StringComparison.Ordinal))
        {
            _dragOverPath = nextOver;
            Invalidate();
        }
    }

    private void HandleDirectoryDragLeave(string targetDir)
    {
        if (string.Equals(_dragOverPath, targetDir, StringComparison.Ordinal))
        {
            _dragOverPath = null;
            Invalidate();
        }
    }

    private void HandleDirectoryDrop(DragEvent de, string targetDir)
    {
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
    }

    private void ClearDragOverlay()
    {
        if (_dragOverPath == null) return;
        _dragOverPath = null;
        Invalidate();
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

    private (double Width, double Height) ResolveStageViewport()
    {
        var w = _stageViewportWidth;
        var h = _stageViewportHeight;
        if (_heroCanvasRef.Current is { } canvasEl)
        {
            var rect = canvasEl.GetBoundingClientRect();
            var contentW = rect.Width - (GalleryImageFitLayout.StagePaddingLeft + GalleryImageFitLayout.StagePaddingRight);
            var contentH = rect.Height - (GalleryImageFitLayout.StagePaddingTop + GalleryImageFitLayout.StagePaddingBottom);
            if (float.IsFinite(contentW) && float.IsFinite(contentH) && contentW > 1f && contentH > 1f)
            {
                w = contentW;
                h = contentH;
                _stageViewportWidth = contentW;
                _stageViewportHeight = contentH;
            }
        }
        return (w, h);
    }

    private void ObserveStageViewportSize(float width, float height)
    {
        if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 1f || height <= 1f)
            return;
        if (MathF.Abs(width - _stageViewportWidth) <= 0.5f && MathF.Abs(height - _stageViewportHeight) <= 0.5f)
            return;
        _stageViewportWidth = width;
        _stageViewportHeight = height;
        if (IsMounted && _activeIsImage)
            ScheduleStageViewportInvalidate();
    }

    private void ScheduleStageViewportMeasure()
    {
        if (!IsMounted) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || _heroCanvasRef.Current is not { } canvasEl) return;
            var rect = canvasEl.GetBoundingClientRect();
            var contentW = rect.Width - (GalleryImageFitLayout.StagePaddingLeft + GalleryImageFitLayout.StagePaddingRight);
            var contentH = rect.Height - (GalleryImageFitLayout.StagePaddingTop + GalleryImageFitLayout.StagePaddingBottom);
            ObserveStageViewportSize(contentW, contentH);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void ScheduleStageViewportInvalidate()
    {
        if (!IsMounted) return;
        if (Interlocked.CompareExchange(ref _stageViewportInvalidateScheduled, 1, 0) != 0)
            return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _stageViewportInvalidateScheduled, 0);
            if (IsMounted && _activeIsImage)
                Invalidate();
        });
    }

    private void ClearImagePixelSizeCache()
    {
        lock (_imagePixelSizeGate)
            _imagePixelSizeCache.Clear();
    }

    private void CancelImagePixelSizeLoad()
    {
        CancellationTokenSource? prev;
        lock (_imagePixelSizeGate)
        {
            _imageSizeRequestGeneration++;
            _imageSizeActiveCacheKey = null;
            _activeImagePixelSize = null;
            prev = _imageSizeCts;
            _imageSizeCts = null;
        }
        if (prev == null) return;
        try { prev.Cancel(); } catch { }
        prev.Dispose();
    }

    private GalleryImagePixelSize? GetOrQueueActiveImagePixelSize(FileSystemEntry entry)
    {
        var cacheKey = GalleryDocumentPreview.BuildCacheKey(entry);
        CancellationTokenSource? prevCts = null;
        CancellationTokenSource? nextCts = null;
        int requestGeneration = 0;

        lock (_imagePixelSizeGate)
        {
            if (_imagePixelSizeCache.TryGetValue(cacheKey, out var cached))
            {
                if (!string.Equals(_imageSizeActiveCacheKey, cacheKey, StringComparison.Ordinal))
                {
                    _imageSizeRequestGeneration++;
                    prevCts = _imageSizeCts;
                    _imageSizeCts = null;
                    _imageSizeActiveCacheKey = cacheKey;
                }
                _activeImagePixelSize = cached;
            }
            else if (string.Equals(_imageSizeActiveCacheKey, cacheKey, StringComparison.Ordinal))
            {
                return _activeImagePixelSize;
            }
            else
            {
                requestGeneration = ++_imageSizeRequestGeneration;
                prevCts = _imageSizeCts;
                nextCts = new CancellationTokenSource();
                _imageSizeCts = nextCts;
                _imageSizeActiveCacheKey = cacheKey;
                _activeImagePixelSize = null;
            }
        }

        if (prevCts != null)
        {
            try { prevCts.Cancel(); } catch { }
            prevCts.Dispose();
        }

        if (nextCts == null)
        {
            lock (_imagePixelSizeGate)
                return _activeImagePixelSize;
        }

        var path = entry.FullPath;
        var explicitMetadata = MetadataService;
        var fallbackMetadata = explicitMetadata == null ? App.Services?.GetService<IMetadataService>() : null;
        var token = nextCts.Token;
        var gen = requestGeneration;
        var cts = nextCts;

        var task = Task.Run(async () =>
        {
            GalleryImagePixelSize? resolved = null;
            try
            {
                resolved = await ResolveOriginalImagePixelSizeAsync(path, explicitMetadata, fallbackMetadata, token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                resolved = null;
            }

            if (token.IsCancellationRequested)
                return;

            var accepted = false;
            var disposeCts = false;
            lock (_imagePixelSizeGate)
            {
                if (!token.IsCancellationRequested
                    && gen == _imageSizeRequestGeneration
                    && string.Equals(_imageSizeActiveCacheKey, cacheKey, StringComparison.Ordinal))
                {
                    _imagePixelSizeCache.Set(cacheKey, resolved);
                    _activeImagePixelSize = resolved;
                    if (ReferenceEquals(_imageSizeCts, cts))
                    {
                        _imageSizeCts = null;
                        disposeCts = true;
                    }
                    accepted = true;
                }
            }

            if (disposeCts)
                cts.Dispose();

            if (accepted)
                RequestCoalescedInvalidate();
        });
        GC.KeepAlive(task);
        return null;
    }

    private static async Task<GalleryImagePixelSize?> ResolveOriginalImagePixelSizeAsync(
        string path,
        IMetadataService? explicitMetadataService,
        IMetadataService? fallbackMetadataService,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (explicitMetadataService != null)
        {
            var fromExplicit = await TryReadMetadataPixelSizeAsync(explicitMetadataService, path, token)
                .ConfigureAwait(false);
            if (fromExplicit is { IsValid: true })
                return fromExplicit;
            token.ThrowIfCancellationRequested();
            return GalleryImageFitLayout.TryReadHeaderPixelSize(path);
        }

        var fromHeader = GalleryImageFitLayout.TryReadHeaderPixelSize(path);
        if (fromHeader is { IsValid: true })
            return fromHeader;

        token.ThrowIfCancellationRequested();
        if (fallbackMetadataService != null)
        {
            return await TryReadMetadataPixelSizeAsync(fallbackMetadataService, path, token)
                .ConfigureAwait(false);
        }

        return null;
    }

    private static async Task<GalleryImagePixelSize?> TryReadMetadataPixelSizeAsync(
        IMetadataService metadataService,
        string path,
        CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var metadata = await metadataService.GetMetadataAsync(path).ConfigureAwait(false);
            if (token.IsCancellationRequested)
                return null;
            if (metadata?.ImageInfo is { PixelWidth: > 0, PixelHeight: > 0 } info)
                return new GalleryImagePixelSize(info.PixelWidth, info.PixelHeight);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private Node BuildHeroVisual(
        FileSystemEntry entry,
        GalleryPreviewKind previewKind,
        bool zoomed,
        int rotationDegrees,
        bool showCheckerboard,
        string thumbShadow,
        bool dark,
        GalleryImagePixelSize? activeImagePixelSize)
    {
        var ext = GalleryDocumentPreview.GetNormalizedExtension(entry);

        if (previewKind == GalleryPreviewKind.Image && GalleryDocumentPreview.CanLoadLocalPreview(entry))
        {
            var normalizedRot = GalleryImageFitLayout.NormalizeRotation(rotationDegrees);
            var rotateCss = normalizedRot != 0
                ? $"transform:rotate({normalizedRot}deg);transition:transform 160ms ease;"
                : "transition:transform 160ms ease;";
            var checkerboard = showCheckerboard && SupportsTransparency(ext);
            var (stageW, stageH) = ResolveStageViewport();

            if (GalleryDocumentPreview.IsDirectImageExtension(ext))
            {
                var src = GetCachedFileImageSource(entry.FullPath, entry.LastModified.Ticks, entry.Size);
                var fit = activeImagePixelSize is { IsValid: true } px
                    ? GalleryImageFitLayout.Calculate(px.Width, px.Height, stageW, stageH, normalizedRot, zoomed)
                    : null;
                return BuildHeroImageFrame(
                    entry.FullPath,
                    src,
                    zoomed,
                    checkerboard,
                    rotateCss,
                    dark,
                    isBitmapFallback: false,
                    bitmapW: 0,
                    bitmapH: 0,
                    fit,
                    activeImagePixelSize);
            }

            var key = $"{entry.FullPath}:512";
            if (ThumbCache.TryGetValue(key, out var cached) && cached?.NativeBitmap is { } awHero)
            {
                var fitSourceSize = activeImagePixelSize is { IsValid: true } origPx
                    ? origPx
                    : (awHero.Width > 0 && awHero.Height > 0
                        ? new GalleryImagePixelSize(awHero.Width, awHero.Height)
                        : (GalleryImagePixelSize?)null);
                var fit = fitSourceSize is { IsValid: true } px
                    ? GalleryImageFitLayout.Calculate(px.Width, px.Height, stageW, stageH, normalizedRot, zoomed)
                    : null;
                return BuildHeroImageFrame(
                    entry.FullPath,
                    GetCachedBitmapSource(awHero),
                    zoomed,
                    checkerboard,
                    rotateCss,
                    dark,
                    isBitmapFallback: true,
                    bitmapW: awHero.Width,
                    bitmapH: awHero.Height,
                    fit,
                    activeImagePixelSize);
            }

            QueueThumbnail(entry.FullPath, 512, key);
        }

        if (previewKind == GalleryPreviewKind.Video)
            return BuildVideoHeroCard(entry, ext, thumbShadow, dark);

        if (previewKind == GalleryPreviewKind.Audio)
        {
            ImageSource? artworkSource = null;
            var artKey = $"{entry.FullPath}:512";
            if (ThumbCache.TryGetValue(artKey, out var cachedArt) && cachedArt?.NativeBitmap is { } awArt)
                artworkSource = GetCachedBitmapSource(awArt);
            else if (ThumbnailService != null)
                QueueThumbnail(entry.FullPath, 512, artKey);
            return GalleryDocumentPreview.BuildAudioHeroCard(entry, artworkSource, dark, Settings, Typography, () => OpenEntry(entry));
        }

        if (previewKind == GalleryPreviewKind.Text)
        {
            var result = _docPreview.GetOrQueueText(entry, RequestCoalescedInvalidate);
            if (result is not { Status: GalleryTextLoadStatus.Unreadable })
                return GalleryDocumentPreview.BuildTextPreviewNode(entry, result, _textPreviewScroll, dark, FocusRoot);
        }

        if (previewKind == GalleryPreviewKind.Document)
        {
            var hiKey = $"{entry.FullPath}:1024";
            if (ThumbCache.TryGetValue(hiKey, out var hiCached) && hiCached?.NativeBitmap is { } awDoc)
                return GalleryDocumentPreview.BuildDocumentPreviewNode(entry, GetCachedBitmapSource(awDoc), dark);

            if (ThumbnailService != null)
                QueueThumbnail(entry.FullPath, 1024, hiKey, invalidateOnMiss: true);

            var stripKey = $"{entry.FullPath}:128";
            if (ThumbCache.TryGetValue(stripKey, out var loCached) && loCached?.NativeBitmap is { } awLo)
                return GalleryDocumentPreview.BuildDocumentPreviewNode(entry, GetCachedBitmapSource(awLo), dark);
        }

        if (previewKind == GalleryPreviewKind.Folder)
            return BuildFolderCollageCard(entry, dark);

        return BuildPlaceholderCard(entry, dark);
    }

    private static Node BuildHeroImageFrame(
        string fullPath,
        ImageSource source,
        bool zoomed,
        bool checkerboard,
        string rotateCss,
        bool dark,
        bool isBitmapFallback,
        int bitmapW,
        int bitmapH,
        GalleryImageFitResult? fit,
        GalleryImagePixelSize? originalPixelSize)
    {
        if (fit is { } f)
        {
            var fitModeAttr = zoomed ? "zoom" : "fit";
            var radiusCss = $"{GalleryImageFitLayout.FormatPx(f.CornerRadius)}px";
            var bitmapSizeCss = $"width:{GalleryImageFitLayout.FormatPx(f.BitmapWidth)}px;height:{GalleryImageFitLayout.FormatPx(f.BitmapHeight)}px;flex-shrink:0;box-sizing:border-box;";
            var slotSizeCss = $"width:{GalleryImageFitLayout.FormatPx(f.DisplayWidth)}px;height:{GalleryImageFitLayout.FormatPx(f.DisplayHeight)}px;flex-shrink:0;";
            var zoomMarginCss = zoomed ? "margin:auto;" : "";

            Node visual;
            if (!checkerboard)
            {
                var img = new Image
                {
                    Key = $"hero-img:{fullPath}",
                    Source = source,
                    Style = $"{bitmapSizeCss}object-fit:contain;display:block;border-radius:{radiusCss};border:1px solid var(--gallery-frame-border);box-shadow:var(--gallery-stage-shadow);{rotateCss}"
                };
                img.Attributes["data-gallery-preview"] = "image";
                img.Attributes["data-fit-mode"] = fitModeAttr;
                visual = img;
            }
            else
            {
                var innerImg = new Image
                {
                    Key = $"hero-img:{fullPath}",
                    Source = source,
                    Style = "width:100%;height:100%;object-fit:contain;display:block;"
                };
                innerImg.Attributes["data-gallery-preview"] = "image";
                innerImg.Attributes["data-fit-mode"] = fitModeAttr;

                // Clipped rounded frame with edge-to-edge transparency checkerboard (matching GalleryImageCanvas.cs)
                var frame = new Div
                {
                    Key = $"hero-img-frame:{fullPath}",
                    Style = $"{bitmapSizeCss}display:flex;align-items:center;justify-content:center;padding:0;border-radius:{radiusCss};overflow:hidden;border:1px solid var(--gallery-frame-border);box-shadow:var(--gallery-stage-shadow);{BuildCheckerboardCss(dark)}{rotateCss}",
                    Children = { innerImg }
                };
                frame.Attributes["data-gallery-preview"] = "image";
                frame.Attributes["data-fit-mode"] = fitModeAttr;
                visual = frame;
            }

            var slot = new Div
            {
                Key = $"hero-img-slot:{fullPath}",
                Style = $"{slotSizeCss}{zoomMarginCss}display:flex;align-items:center;justify-content:center;overflow:visible;",
                Children = { visual }
            };
            slot.Attributes["data-gallery-preview"] = "image";
            slot.Attributes["data-fit-mode"] = fitModeAttr;
            if (originalPixelSize is { IsValid: true } px)
            {
                slot.Attributes["data-pixel-width"] = px.Width.ToString(CultureInfo.InvariantCulture);
                slot.Attributes["data-pixel-height"] = px.Height.ToString(CultureInfo.InvariantCulture);
            }
            return slot;
        }

        var fallbackModeAttr = zoomed ? "zoom-fallback" : "fallback";
        var frameSizeStyle = zoomed
            ? (originalPixelSize is { IsValid: true } origPx
                ? $"width:{GalleryImageFitLayout.FormatPx(origPx.Width * 1.5)}px;height:{GalleryImageFitLayout.FormatPx(origPx.Height * 1.5)}px;flex-shrink:0;"
                : isBitmapFallback && bitmapW > 0 && bitmapH > 0
                    ? $"width:{GalleryImageFitLayout.FormatPx(bitmapW * 1.5)}px;height:{GalleryImageFitLayout.FormatPx(bitmapH * 1.5)}px;flex-shrink:0;"
                    : "max-width:none;max-height:none;width:160%;flex-shrink:0;")
            : "max-width:100%;max-height:100%;object-fit:contain;";
        var fallbackZoomMargin = zoomed ? "margin:auto;" : "";

        if (!checkerboard)
        {
            var img = new Image
            {
                Key = $"hero-img:{fullPath}",
                Source = source,
                Style = $"{frameSizeStyle}{fallbackZoomMargin}border-radius:8px;border:1px solid var(--gallery-frame-border);box-shadow:var(--gallery-stage-shadow);{rotateCss}"
            };
            img.Attributes["data-gallery-preview"] = "image";
            img.Attributes["data-fit-mode"] = fallbackModeAttr;
            return img;
        }

        // Clipped rounded frame with edge-to-edge transparency checkerboard (matching GalleryImageCanvas.cs)
        var fallbackInner = new Image
        {
            Key = $"hero-img:{fullPath}",
            Source = source,
            Style = $"{frameSizeStyle}display:block;"
        };
        fallbackInner.Attributes["data-gallery-preview"] = "image";
        fallbackInner.Attributes["data-fit-mode"] = fallbackModeAttr;

        var fallbackFrame = new Div
        {
            Key = $"hero-img-frame:{fullPath}",
            Style = $"max-width:100%;max-height:100%;{fallbackZoomMargin}display:flex;align-items:center;justify-content:center;padding:0;border-radius:8px;overflow:hidden;border:1px solid var(--gallery-frame-border);box-shadow:var(--gallery-stage-shadow);{BuildCheckerboardCss(dark)}{rotateCss}",
            Children = { fallbackInner }
        };
        fallbackFrame.Attributes["data-gallery-preview"] = "image";
        fallbackFrame.Attributes["data-fit-mode"] = fallbackModeAttr;
        return fallbackFrame;
    }

    private Node BuildVideoHeroCard(FileSystemEntry entry, string ext, string thumbShadow, bool dark)
    {
        var key = $"{entry.FullPath}:512";
        global::AwAUI.Graphics.Bitmap? thumbBmp = null;
        if (ThumbCache.TryGetValue(key, out var cached) && cached?.NativeBitmap is { } awBmp)
            thumbBmp = awBmp;
        else if (ThumbnailService != null)
            QueueThumbnail(entry.FullPath, 512, key);

        var bg = dark ? "#16181D" : "#1F2430";
        var card = new Div
        {
            Key = $"hero-video:{entry.FullPath}",
            Style = $"position:relative;width:360px;max-width:90%;height:220px;max-height:85%;border-radius:12px;background:{bg};box-shadow:{thumbShadow};display:flex;align-items:center;justify-content:center;overflow:hidden;cursor:pointer;",
            OnPointerDown = e =>
            {
                e.StopPropagation();
                FocusRoot();
            },
            OnClick = e =>
            {
                e.StopPropagation();
                FocusRoot();
                if (_doubleClick.TryClaimOpen(entry.FullPath))
                    HandlePlayVideo(entry);
            }
        };
        card.Attributes["title"] = "点击播放视频";

        if (thumbBmp != null)
        {
            card.Children.Add(new Image
            {
                Key = $"hero-video-img:{entry.FullPath}",
                Source = GetCachedBitmapSource(thumbBmp),
                Style = "width:100%;height:100%;object-fit:cover;opacity:0.86;"
            });
        }
        else
        {
            card.Children.Add(FluentIcon.Create(AppIcons.FileVideo, 56, "rgba(255,255,255,0.28)"));
        }

        var badgeLabel = ext.TrimStart('.').ToUpperInvariant();
        card.Children.Add(new Div
        {
            Style = "position:absolute;top:12px;left:12px;padding:2px 8px;border-radius:6px;background:rgba(0,0,0,0.58);backdrop-filter:blur(8px);display:flex;flex-direction:row;align-items:center;gap:4px;",
            Children =
            {
                FluentIcon.Create(AppIcons.FileVideo, 12, "#FFFFFF"),
                new Span(string.IsNullOrEmpty(badgeLabel) ? "VIDEO" : badgeLabel)
                {
                    Style = "font-size:10.5px;font-weight:600;color:#FFFFFF;letter-spacing:0.4px;"
                }
            }
        });

        card.Children.Add(new Div
        {
            Style = "position:absolute;left:50%;top:50%;margin-left:-26px;margin-top:-26px;width:52px;height:52px;border-radius:999px;background:rgba(255,255,255,0.92);box-shadow:0 6px 20px rgba(0,0,0,0.35);display:flex;align-items:center;justify-content:center;padding-left:3px;",
            Children = { FluentIcon.Create(AppIcons.Play, 22, "#111827") }
        });

        return card;
    }

    private Node BuildFolderCollageCard(FileSystemEntry entry, bool dark)
    {
        var scan = GetOrQueueFolderCollage(entry);
        var hasPhotos = scan is { Photos.Count: > 0 };

        var tray = new Div
        {
            Key = $"hero-folder-tray:{entry.FullPath}",
            Style = "width:240px;height:164px;padding:8px;border-radius:12px;background:var(--gallery-tile-surface);display:flex;flex-direction:column;gap:6px;box-sizing:border-box;flex-shrink:0;"
        };

        if (hasPhotos && scan is { } ready)
        {
            var photos = ready.Photos;
            if (photos.Count == 1)
            {
                tray.Children.Add(BuildCollageSlot(entry.FullPath, 0, photos[0], "flex:1;width:100%;height:100%;border-radius:8px;overflow:hidden;"));
            }
            else if (photos.Count == 2)
            {
                var row = new Div { Style = "flex:1;display:flex;flex-direction:row;gap:6px;min-height:0;" };
                row.Children.Add(BuildCollageSlot(entry.FullPath, 0, photos[0], "flex:1;min-width:0;border-radius:8px;overflow:hidden;"));
                row.Children.Add(BuildCollageSlot(entry.FullPath, 1, photos[1], "flex:1;min-width:0;border-radius:8px;overflow:hidden;"));
                tray.Children.Add(row);
            }
            else
            {
                var topRow = new Div { Style = "flex:1;display:flex;flex-direction:row;gap:6px;min-height:0;" };
                topRow.Children.Add(BuildCollageSlot(entry.FullPath, 0, photos[0], "flex:1;min-width:0;border-radius:8px;overflow:hidden;"));
                topRow.Children.Add(BuildCollageSlot(entry.FullPath, 1, photos[1], "flex:1;min-width:0;border-radius:8px;overflow:hidden;"));
                tray.Children.Add(topRow);

                var botRow = new Div { Style = "flex:1;display:flex;flex-direction:row;gap:6px;min-height:0;" };
                botRow.Children.Add(BuildCollageSlot(entry.FullPath, 2, photos[2], "flex:1;min-width:0;border-radius:8px;overflow:hidden;"));
                if (photos.Count >= 4)
                    botRow.Children.Add(BuildCollageSlot(entry.FullPath, 3, photos[3], "flex:1;min-width:0;border-radius:8px;overflow:hidden;"));
                else
                    botRow.Children.Add(new Div { Style = "flex:1;min-width:0;border-radius:8px;background:var(--gallery-card-surface);" });
                tray.Children.Add(botRow);
            }
        }
        else
        {
            var folderStyle = SvgIconCache.FolderStyle;
            var folderBmp = ResolveFolderBitmap(entry, 192, folderStyle);
            var centerWrap = new Div { Style = "flex:1;display:flex;align-items:center;justify-content:center;" };
            if (folderBmp.NativeBitmap is { } awFolder)
            {
                centerWrap.Children.Add(new Image
                {
                    Key = $"hero-folder-icon:{entry.FullPath}",
                    Source = GetCachedBitmapSource(awFolder),
                    Width = 96,
                    Height = 96,
                    Style = "width:96px;height:96px;object-fit:contain;"
                });
            }
            tray.Children.Add(centerWrap);
        }

        var metaText = scan is { } s
            ? (string.IsNullOrWhiteSpace(entry.ModifiedText)
                ? FormatFolderItemCount(s.ItemCount, s.CountTruncated)
                : $"{FormatFolderItemCount(s.ItemCount, s.CountTruncated)} · {entry.ModifiedText}")
            : (string.IsNullOrWhiteSpace(entry.ModifiedText)
                ? entry.KindText
                : $"{entry.KindText} · {entry.ModifiedText}");

        var cardBody = new Div
        {
            Style = "position:relative;z-index:1;display:flex;flex-direction:column;align-items:center;gap:12px;padding:20px 20px 18px 20px;min-width:280px;max-width:420px;border-radius:16px;background:var(--gallery-card-surface);box-sizing:border-box;",
            Children =
            {
                tray,
                new Div
                {
                    Style = "display:flex;flex-direction:column;align-items:center;gap:4px;max-width:100%;",
                    Children =
                    {
                        new GalleryFileName
                        {
                            Key = "gallery-folder-name",
                            Text = entry.DisplayName,
                            FontSize = 18f,
                            LineHeight = 26f,
                            FontWeight = global::AwAUI.Graphics.Text.FontWeight.SemiBold,
                            Color = dark ? global::AwAUI.Color.FromRgb(236, 238, 242) : global::AwAUI.Color.FromRgb(29, 29, 31),
                            TextAlign = global::AwAUI.Text.TextAlign.Center,
                            MaxWidth = 360f,
                            StretchWidth = false,
                            Settings = Settings,
                            Typography = Typography
                        },
                        new Span(metaText)
                        {
                            Style = "font-size:12px;color:var(--text-muted);text-align:center;max-width:360px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                        }
                    }
                },
                new Div
                {
                    OnPointerDown = e => e.StopPropagation(),
                    Children =
                    {
                        GlobalControls.Button("打开文件夹", () => OpenEntry(entry), "secondary", compact: true, iconPath: AppIcons.Open, iconSize: 14)
                    }
                }
            }
        };

        return new Div
        {
            Key = $"hero-folder:{entry.FullPath}",
            Style = "position:relative;overflow:visible;border-radius:16px;",
            Children =
            {
                cardBody,
                OuterShadowSurface.CreateLayer(ShadowPreset.SurfaceCard, 16f, isDarkOverride: dark, zIndex: 2)
            }
        };
    }

    private Node BuildPlaceholderCard(FileSystemEntry entry, bool dark)
    {
        var iconBmp = SvgIconCache.GetFileIcon(entry.IconKey, entry.Extension, 192);
        var kindLine = !string.IsNullOrWhiteSpace(entry.FormattedSize)
            ? $"{entry.KindText} · {entry.FormattedSize}"
            : entry.KindText;

        var placeholderIconHost = new Div
        {
            Style = "position:relative;width:112px;height:112px;display:flex;align-items:center;justify-content:center;"
        };
        if (iconBmp.NativeBitmap is { } awIcon)
        {
            placeholderIconHost.Children.Add(new Image
            {
                Key = $"hero-placeholder-icon:{entry.FullPath}",
                Source = GetCachedBitmapSource(awIcon),
                Width = 112,
                Height = 112,
                Style = "width:112px;height:112px;object-fit:contain;"
            });
        }
        if (entry.IsCloudOnly || entry.IsCloudDownloading)
        {
            placeholderIconHost.Children.Add(new CloudOverlaySurface
            {
                Key = $"hero-placeholder-cloud:{entry.FullPath}",
                Entry = entry,
                Width = 112f,
                Height = 112f
            });
        }

        var cardBody = new Div
        {
            Style = "position:relative;z-index:1;display:flex;flex-direction:column;align-items:center;gap:10px;padding:26px 24px;min-width:260px;max-width:420px;border-radius:16px;background:var(--gallery-card-surface);box-sizing:border-box;",
            Children =
            {
                placeholderIconHost,
                new Div
                {
                    Style = "display:flex;flex-direction:column;align-items:center;gap:3px;max-width:100%;",
                    Children =
                    {
                        new GalleryFileName
                        {
                            Key = "gallery-placeholder-name",
                            Text = entry.DisplayName,
                            FontSize = 18f,
                            LineHeight = 26f,
                            FontWeight = global::AwAUI.Graphics.Text.FontWeight.SemiBold,
                            Color = dark ? global::AwAUI.Color.FromRgb(236, 238, 242) : global::AwAUI.Color.FromRgb(29, 29, 31),
                            TextAlign = global::AwAUI.Text.TextAlign.Center,
                            MaxWidth = 360f,
                            StretchWidth = false,
                            Settings = Settings,
                            Typography = Typography
                        },
                        new Span(kindLine)
                        {
                            Style = "font-size:12px;color:var(--text-muted);text-align:center;max-width:360px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                        }
                    }
                }
            }
        };

        var wrap = new Div
        {
            Key = $"hero-placeholder:{entry.FullPath}",
            Style = "position:relative;overflow:visible;border-radius:16px;",
            Children =
            {
                cardBody,
                OuterShadowSurface.CreateLayer(ShadowPreset.SurfaceCard, 16f, isDarkOverride: dark, zIndex: 2)
            }
        };
        wrap.Attributes["data-gallery-preview"] = "placeholder";
        return wrap;
    }

    private Node BuildCollageSlot(string dirPath, int slotIndex, CollagePhoto photo, string containerStyle)
    {
        var ext = Path.GetExtension(photo.Path).ToLowerInvariant();
        var key = $"{photo.Path}:256";
        Node content;

        if (ThumbCache.TryGetValue(key, out var cached) && cached?.NativeBitmap is { } awBmp)
        {
            content = new Image
            {
                Key = $"collage-img:{dirPath}:{slotIndex}:{photo.Path}",
                Source = GetCachedBitmapSource(awBmp),
                Style = "width:100%;height:100%;object-fit:cover;display:block;"
            };
        }
        else if (ext is ".svg" || (ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp"
                 && (ThumbnailService == null || _thumbMissCache.TryGetValue(key, out _))))
        {
            content = new Image
            {
                Key = $"collage-img:{dirPath}:{slotIndex}:{photo.Path}",
                Source = GetCachedFileImageSource(photo.Path, photo.LastWriteTicks, 0),
                Style = "width:100%;height:100%;object-fit:cover;display:block;"
            };
        }
        else
        {
            if (ThumbnailService != null)
                QueueThumbnail(photo.Path, 256, key, invalidateOnMiss: ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp");
            content = new Div { Style = "width:100%;height:100%;" };
        }

        return new Div
        {
            Key = $"collage-slot:{dirPath}:{slotIndex}:{photo.Path}",
            Style = $"background:var(--gallery-card-surface);padding:2px;box-sizing:border-box;{containerStyle}",
            Children =
            {
                new Div
                {
                    Style = "width:100%;height:100%;border-radius:6px;overflow:hidden;background:var(--gallery-tile-surface);",
                    Children = { content }
                }
            }
        };
    }

    private CollageScanResult? GetOrQueueFolderCollage(FileSystemEntry entry)
    {
        if (entry.IsVirtual || !Path.IsPathFullyQualified(entry.FullPath)) return null;
        if (CollageCache.TryGetValue(entry.FullPath, out var cached))
        {
            if (cached.WriteUtc == entry.LastModified)
                return cached;
            if (CollageInflight.TryAdd(entry.FullPath, 1))
                QueueFolderCollageScan(entry.FullPath, entry.LastModified);
            return cached;
        }

        if (CollageInflight.TryAdd(entry.FullPath, 1))
            QueueFolderCollageScan(entry.FullPath, entry.LastModified);
        return null;
    }

    private void QueueFolderCollageScan(string dirPath, DateTime writeUtc)
    {
        var task = Task.Run(() =>
        {
            try
            {
                var found = new List<CollagePhoto>(4);
                var count = 0;
                var truncated = false;
                var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };

                foreach (var info in new DirectoryInfo(dirPath).EnumerateFileSystemInfos("*", options))
                {
                    if (info.Name.StartsWith('.')) continue;
                    count++;
                    if (count > MaxFolderScanForCount)
                    {
                        count = MaxFolderScanForCount;
                        truncated = true;
                        break;
                    }
                    if ((info.Attributes & FileAttributes.Directory) != 0) continue;
                    if (!IsImageExtension(info.Extension)) continue;
                    InsertSortedCollagePhoto(found, new CollagePhoto(info.FullName, info.LastWriteTimeUtc.Ticks));
                }

                CollageCache.Set(dirPath, new CollageScanResult(writeUtc, found, count, truncated));
                if (string.Equals(_lastActivePath, dirPath, StringComparison.Ordinal))
                    RequestCoalescedInvalidate();
            }
            catch
            {
                CollageCache.Set(dirPath, new CollageScanResult(writeUtc, [], 0, false));
            }
            finally
            {
                CollageInflight.TryRemove(dirPath, out _);
            }
        });
        GC.KeepAlive(task);
    }

    private static void InsertSortedCollagePhoto(List<CollagePhoto> top, CollagePhoto candidate)
    {
        var candName = Path.GetFileName(candidate.Path);
        var idx = top.FindIndex(existing =>
        {
            var existingName = Path.GetFileName(existing.Path);
            var cmp = StringComparer.OrdinalIgnoreCase.Compare(candName, existingName);
            return (cmp != 0 ? cmp : StringComparer.Ordinal.Compare(candName, existingName)) < 0;
        });
        if (idx < 0) idx = top.Count;
        if (idx >= 4) return;
        top.Insert(idx, candidate);
        if (top.Count > 4) top.RemoveAt(4);
    }

    internal static bool ShouldUseFilmstripTextSnippetFallback(bool isTextEntry, bool isWindows)
        => isTextEntry && !isWindows;

    internal static bool ShouldUseFilmstripTextSnippetFallback(FileSystemEntry entry, bool isWindows)
        => ShouldUseFilmstripTextSnippetFallback(
            GalleryDocumentPreview.CanLoadLocalPreview(entry) && GalleryDocumentPreview.IsTextEntry(entry),
            isWindows);

    private Node BuildFilmstripVisual(
        FileSystemEntry entry,
        int iconSize,
        bool dark,
        FolderPhotoCoverStyle folderStyle,
        bool? isWindowsOverride = null)
    {
        var imgKey = $"gallery-tile-img:{entry.FullPath}";

        // Matches Views/FileListView.Gallery.cs (CreateGalleryImage -> Controls/HomeFileImage.cs):
        // Directories, applications, and known project packages never request folder photo covers or list thumbnails;
        // they render DetailsIconSource (native app icon / package icon / uniform empty folder icon).
        if (entry.IsApplication)
            return BuildFilmstripIconNode(entry, imgKey, iconSize, "app-bundle", GetEntryExtension(entry), preferNativeIcon: true);

        if (entry.IsDirectory)
        {
            if (!entry.DetailsIconSource.IsDirectory)
            {
                var ext = GetEntryExtension(entry);
                var packageKey = FileKindNames.GetPackageIconKey(ext.ToLowerInvariant()) ?? entry.IconKey;
                return BuildFilmstripIconNode(entry, imgKey, iconSize, packageKey, ext, preferNativeIcon: true);
            }

            var folderBmp = SvgIconCache.GetFolderIcon(96, folderStyle);
            if (folderBmp.NativeBitmap is { } awFolder)
            {
                var folderImg = new Image
                {
                    Key = imgKey,
                    Source = GetCachedBitmapSource(awFolder),
                    Width = iconSize,
                    Height = iconSize,
                    Style = $"width:{iconSize}px;height:{iconSize}px;object-fit:contain;"
                };
                folderImg.Attributes["data-thumb-kind"] = "folder";
                folderImg.Attributes["data-icon-key"] = "folder";
                folderImg.Attributes["data-icon-source"] = "svg";
                return folderImg;
            }
            return new Div { Style = $"width:{iconSize}px;height:{iconSize}px;" };
        }

        if (GalleryDocumentPreview.CanLoadLocalPreview(entry))
        {
            var ext = GalleryDocumentPreview.GetNormalizedExtension(entry);
            var isImage = IsImageExtension(ext);
            var isText = GalleryDocumentPreview.IsTextEntry(entry);
            var isWindows = isWindowsOverride ?? IsWindowsPlatformOverrideForTests ?? OperatingSystem.IsWindows();
            var allowTextSnippetFallback = ShouldUseFilmstripTextSnippetFallback(isText, isWindows);
            var key = $"{entry.FullPath}:128";
            var thumbShadow = dark
                ? "0 0 3px rgba(0,0,0,0.5)"
                : "0 0 3px rgba(0,0,0,0.22)";

            if (ThumbCache.TryGetValue(key, out var cached) && cached?.NativeBitmap is { } awThumb)
            {
                var scale = Math.Min((float)iconSize / Math.Max(1, awThumb.Width), (float)iconSize / Math.Max(1, awThumb.Height));
                var drawW = Math.Max(1, (int)Math.Round(awThumb.Width * scale));
                var drawH = Math.Max(1, (int)Math.Round(awThumb.Height * scale));
                var thumbImg = new Image
                {
                    Key = imgKey,
                    Source = GetCachedBitmapSource(awThumb),
                    Width = drawW,
                    Height = drawH,
                    Style = $"width:{drawW}px;height:{drawH}px;object-fit:contain;box-shadow:{thumbShadow};"
                };
                thumbImg.Attributes["data-thumb-kind"] = "bitmap";
                return thumbImg;
            }

            if (ThumbnailService != null && GalleryDocumentPreview.ShouldRequestFilmstripThumbnail(entry))
            {
                QueueThumbnail(
                    entry.FullPath,
                    128,
                    key,
                    invalidateOnMiss: allowTextSnippetFallback || GalleryDocumentPreview.IsDirectImageExtension(ext));
            }

            if (isImage && GalleryDocumentPreview.IsDirectImageExtension(ext)
                && (ThumbnailService == null || _thumbMissCache.TryGetValue(key, out _)))
            {
                var fileImg = new Image
                {
                    Key = imgKey,
                    Source = GetCachedFileImageSource(entry.FullPath, entry.LastModified.Ticks, entry.Size),
                    Style = $"max-width:{iconSize}px;max-height:{iconSize}px;object-fit:contain;display:block;box-shadow:{thumbShadow};"
                };
                fileImg.Attributes["data-thumb-kind"] = "file-image";
                return fileImg;
            }

            if (allowTextSnippetFallback && (ThumbnailService == null || _thumbMissCache.TryGetValue(key, out _)))
            {
                var snippet = _docPreview.GetOrQueueFilmstripSnippet(entry, RequestCoalescedInvalidate);
                if (!string.IsNullOrEmpty(snippet))
                    return GalleryDocumentPreview.BuildFilmstripTextThumbnail(entry.FullPath, snippet, iconSize, dark);
            }
        }

        var fileExt = GetEntryExtension(entry);
        var resolvedIconKey = entry.IconKey is "file" or "file-generic"
            ? FileIconResolver.ResolveIconKey(fileExt, entry.Name)
            : entry.IconKey;
        return BuildFilmstripIconNode(entry, imgKey, iconSize, resolvedIconKey, fileExt, preferNativeIcon: true);
    }

    private static string GetEntryExtension(FileSystemEntry entry)
        => entry.Extension.Length == 0 ? Path.GetExtension(entry.Name) : entry.Extension;

    private static ImageSource? TryGetEntryNativeIconSource(FileSystemEntry entry)
    {
        var iconUrl = entry.IconUrl;
        if (string.IsNullOrWhiteSpace(iconUrl))
            return null;
        try
        {
            var info = new FileInfo(iconUrl);
            if (!info.Exists || info.Length <= 0)
                return null;
            return GetCachedFileImageSource(info.FullName, info.LastWriteTimeUtc.Ticks, info.Length);
        }
        catch
        {
            return null;
        }
    }

    private static Node BuildFilmstripIconNode(
        FileSystemEntry entry,
        string imgKey,
        int iconSize,
        string iconKey,
        string extension,
        bool preferNativeIcon)
    {
        if (preferNativeIcon && TryGetEntryNativeIconSource(entry) is { } nativeSrc)
        {
            var nativeImg = new Image
            {
                Key = imgKey,
                Source = nativeSrc,
                Width = iconSize,
                Height = iconSize,
                Style = $"width:{iconSize}px;height:{iconSize}px;object-fit:contain;"
            };
            nativeImg.Attributes["data-thumb-kind"] = "icon";
            nativeImg.Attributes["data-icon-key"] = iconKey;
            nativeImg.Attributes["data-icon-source"] = "native";
            return nativeImg;
        }

        var iconBmp = GetCachedTypeIcon(iconKey, extension, false, 96, FolderPhotoCoverStyle.Default);
        if (iconBmp.NativeBitmap is { } awIcon)
        {
            var iconImg = new Image
            {
                Key = imgKey,
                Source = GetCachedBitmapSource(awIcon),
                Width = iconSize,
                Height = iconSize,
                Style = $"width:{iconSize}px;height:{iconSize}px;object-fit:contain;"
            };
            iconImg.Attributes["data-thumb-kind"] = "icon";
            iconImg.Attributes["data-icon-key"] = iconKey;
            iconImg.Attributes["data-icon-source"] = "svg";
            return iconImg;
        }

        return new Div { Style = $"width:{iconSize}px;height:{iconSize}px;" };
    }

    private static Node BuildFilmstripVideoBadge()
        => new Div
        {
            Style = "position:absolute;top:3px;right:3px;width:16px;height:16px;border-radius:999px;background:var(--gallery-media-badge);display:flex;align-items:center;justify-content:center;padding-left:1px;pointer-events:none;",
            Children = { FluentIcon.Create(AppIcons.Play, 8, "#FFFFFF") }
        };

    private Avalonia.Media.Imaging.Bitmap ResolveFolderBitmap(FileSystemEntry entry, int size, FolderPhotoCoverStyle style)
    {
        if (style != FolderPhotoCoverStyle.Default && GetPhotoCoverService() is { } coverSvc)
        {
            var key = $"{entry.FullPath}:{style}:{size}";
            if (_folderCoverCache.TryGetValue(key, out var cached))
            {
                if (cached != null) return cached;
            }
            else if (_folderCoverInflight.TryAdd(key, 1))
            {
                var gen = Volatile.Read(ref _folderCoverGeneration);
                QueueFolderCoverFetch(coverSvc, entry.FullPath, size, style, key, gen);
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
        Interlocked.Increment(ref _folderCoverFetchCount);
        var task = Task.Run(async () =>
        {
            try
            {
                var bmp = await coverSvc.CreateBitmapAsync(path, size, CancellationToken.None, style).ConfigureAwait(false);
                if (gen != Volatile.Read(ref _folderCoverGeneration))
                {
                    bmp?.Dispose();
                    return;
                }
                _folderCoverCache.Set(key, bmp);
                if (bmp != null)
                    RequestCoalescedInvalidate();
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

    private void QueueThumbnail(string path, int pixelSize, string key, bool invalidateOnMiss = false)
    {
        if (ThumbnailService == null) return;
        if (_thumbMissCache.TryGetValue(key, out _)) return;
        if (!ThumbInflight.TryAdd(key, 1)) return;
        var svc = ThumbnailService;
        var task = Task.Run(async () =>
        {
            try
            {
                var bmp = await svc.GetThumbnailBitmapAsync(path, pixelSize).ConfigureAwait(false);
                if (bmp != null)
                {
                    ThumbCache.Set(key, bmp);
                    RequestCoalescedInvalidate();
                }
                else
                {
                    _thumbMissCache.Set(key, 1);
                    if (invalidateOnMiss)
                        RequestCoalescedInvalidate();
                }
            }
            catch
            {
                _thumbMissCache.Set(key, 1);
                if (invalidateOnMiss)
                    RequestCoalescedInvalidate();
            }
            finally
            {
                ThumbInflight.TryRemove(key, out _);
            }
        });
        GC.KeepAlive(task);
    }

    private IClipboardService? ResolveClipboardService()
        => ClipboardService ?? App.Services?.GetService<IClipboardService>();

    private IApplicationLauncherService? ResolveLauncherService()
        => LauncherService ?? App.Services?.GetService<IApplicationLauncherService>();

    private IFileTagService? ResolveTagService()
        => FileTagService ?? App.Services?.GetService<IFileTagService>();

    private void SyncTagServiceSubscription()
    {
        var svc = ResolveTagService();
        if (ReferenceEquals(_subscribedTagService, svc)) return;
        UnsubscribeTagService();
        _subscribedTagService = svc;
        if (_subscribedTagService != null)
            _subscribedTagService.TagsChanged += OnTagsChanged;
    }

    private void UnsubscribeTagService()
    {
        if (_subscribedTagService == null) return;
        _subscribedTagService.TagsChanged -= OnTagsChanged;
        _subscribedTagService = null;
    }

    private void OnTagsChanged(object? sender, EventArgs e)
    {
        var active = FindActiveIndex() is var idx && idx >= 0 ? Entries[idx] : null;
        QueueTagDotsLoad(active);
    }

    private void CancelTagLoad()
    {
        var prev = Interlocked.Exchange(ref _tagLoadCts, null);
        if (prev == null) return;
        try { prev.Cancel(); } catch { }
        prev.Dispose();
    }

    private void QueueTagDotsLoad(FileSystemEntry? entry)
    {
        CancelTagLoad();
        if (entry == null || entry.IsVirtual)
        {
            _tagsLoadedPath = entry?.FullPath;
            _activeTags = [];
            return;
        }

        var tagService = ResolveTagService();
        if (tagService == null)
        {
            _tagsLoadedPath = entry.FullPath;
            _activeTags = [];
            return;
        }

        var path = entry.FullPath;
        _tagsLoadedPath = path;
        var cts = new CancellationTokenSource();
        _tagLoadCts = cts;
        var token = cts.Token;

        var task = Task.Run(async () =>
        {
            try
            {
                var tags = await tagService.GetFileTagsAsync(path, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || !string.Equals(_tagsLoadedPath, path, StringComparison.Ordinal))
                    return;
                _activeTags = tags ?? [];
                RequestCoalescedInvalidate();
            }
            catch (OperationCanceledException) { }
            catch { }
        });
        GC.KeepAlive(task);
    }

    private void HandleTagAction(FileSystemEntry entry)
    {
        if (entry.IsVirtual) return;
        if (OnTag != null)
        {
            OnTag(entry);
            return;
        }

        var tagService = ResolveTagService();
        if (tagService == null) return;

        _tagPopupOpen = !_tagPopupOpen;
        Invalidate();

        if (!_tagPopupOpen) return;
        var path = entry.FullPath;
        var task = Task.Run(async () =>
        {
            try
            {
                var sidebar = await tagService.GetSidebarTagsAsync(CancellationToken.None).ConfigureAwait(false);
                var current = await tagService.GetFileTagsAsync(path, CancellationToken.None).ConfigureAwait(false);
                _sidebarTags = sidebar ?? [];
                if (string.Equals(_tagsLoadedPath, path, StringComparison.Ordinal))
                    _activeTags = current ?? [];
                RequestCoalescedInvalidate();
            }
            catch { }
        });
        GC.KeepAlive(task);
    }

    private void ToggleTagMembership(FileSystemEntry entry, FileTag tag, bool currentlyApplied)
    {
        var tagService = ResolveTagService();
        if (tagService == null || entry.IsVirtual) return;
        var path = entry.FullPath;
        var task = Task.Run(async () =>
        {
            try
            {
                await tagService.SetTagAsync([path], tag, !currentlyApplied, CancellationToken.None).ConfigureAwait(false);
                var updated = await tagService.GetFileTagsAsync(path, CancellationToken.None).ConfigureAwait(false);
                if (string.Equals(_tagsLoadedPath, path, StringComparison.Ordinal))
                    _activeTags = updated ?? [];
                RequestCoalescedInvalidate();
            }
            catch { }
        });
        GC.KeepAlive(task);
    }

    private void HandleCopyText(string text)
    {
        if (OnCopyText != null)
        {
            OnCopyText(text);
            return;
        }
        var clipboard = ResolveClipboardService();
        if (clipboard != null)
        {
            var task = clipboard.CopyTextAsync(text);
            GC.KeepAlive(task);
        }
    }

    private void HandleCopyImage(FileSystemEntry entry)
    {
        if (OnCopyImage != null)
        {
            OnCopyImage(entry);
            return;
        }
        if (!GalleryDocumentPreview.CanLoadLocalPreview(entry)) return;
        var clipboard = ResolveClipboardService();
        if (clipboard == null) return;

        var path = entry.FullPath;
        var task = Task.Run(async () =>
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 0 || info.Length > 32L * 1024 * 1024)
                    return;
                var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
                await clipboard.CopyImageAsync(bytes).ConfigureAwait(false);
            }
            catch { }
        });
        GC.KeepAlive(task);
    }

    private void HandleCopyPath(FileSystemEntry entry)
    {
        if (entry.IsVirtual) return;
        if (OnCopyPath != null)
        {
            OnCopyPath(entry);
            return;
        }
        var clipboard = ResolveClipboardService();
        if (clipboard == null)
        {
            ToastManager.Show("复制失败：无法访问系统剪贴板", "error");
            return;
        }
        _ = CopyPathWithFeedbackAsync(clipboard, entry.FullPath);
    }

    private static async Task CopyPathWithFeedbackAsync(IClipboardService clipboard, string path)
    {
        try
        {
            await clipboard.CopyTextAsync(path).ConfigureAwait(false);
            ToastManager.Show("已复制路径", "success", 1800);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"复制失败：{ex.Message}", "error");
        }
    }

    private void HandleReveal(FileSystemEntry entry)
    {
        if (entry.IsVirtual || !Path.IsPathFullyQualified(entry.FullPath)) return;
        if (OnReveal != null)
        {
            OnReveal(entry);
            return;
        }
        var launcher = ResolveLauncherService();
        if (launcher != null)
        {
            var task = launcher.RevealInFinderAsync(entry.FullPath);
            GC.KeepAlive(task);
        }
    }

    private void HandleDelete(FileSystemEntry entry)
    {
        if (entry.IsVirtual || !entry.IsWritable) return;
        OnDelete?.Invoke(entry);
    }

    private void HandlePlayVideo(FileSystemEntry entry)
    {
        if (OnPlayVideo != null)
        {
            OnPlayVideo(entry);
            return;
        }
        OpenEntry(entry);
    }

    private void OpenEntry(FileSystemEntry entry)
    {
        if (OnOpen != null)
        {
            OnOpen(entry);
            return;
        }
        if (!entry.IsDirectory && !entry.IsVirtual)
        {
            var launcher = ResolveLauncherService();
            if (launcher != null) LaunchFile(launcher, entry.FullPath);
        }
    }

    private static void LaunchFile(IApplicationLauncherService launcher, string path)
    {
        var task = launcher.OpenFileAsync(path);
        GC.KeepAlive(task);
    }

    private Node BuildIconToolButton(
        string actionId,
        string iconPath,
        string title,
        bool flipX,
        bool active,
        bool dark,
        Action onClick,
        bool danger = false)
    {
        var isHovered = string.Equals(_hoveredActionId, actionId, StringComparison.Ordinal);
        // Matches Assets/ButtonStyles.axaml: danger-action stays primary black at rest and turns DangerBrush only on hover.
        var iconColor = danger && isHovered
            ? (dark ? "#F87171" : "#BF3B43")
            : active
                ? (dark ? "#8AB4FF" : "#2463D4")
                : (dark ? "#E5E7EB" : "#1D1D1F");
        var bg = active
            ? "var(--interaction-selected)"
            : isHovered
                ? "var(--interaction-hover)"
                : "transparent";
        var icon = FluentIcon.Create(iconPath, 16, iconColor);
        Node inner = flipX
            ? new Div { Style = "display:flex;align-items:center;justify-content:center;transform:scaleX(-1);", Children = { icon } }
            : icon;
        var btn = new Div
        {
            Key = $"gallery-action-{actionId}",
            Class = active
                ? "gallery-bar-btn active"
                : danger
                    ? "gallery-bar-btn danger-action"
                    : "gallery-bar-btn",
            Style = $"width:30px;height:30px;border-radius:999px;background:{bg};display:flex;align-items:center;justify-content:center;cursor:pointer;flex-shrink:0;",
            OnPointerEnter = _ =>
            {
                if (!string.Equals(_hoveredActionId, actionId, StringComparison.Ordinal))
                {
                    _hoveredActionId = actionId;
                    if (IsMounted) Invalidate();
                }
            },
            OnPointerLeave = _ =>
            {
                if (string.Equals(_hoveredActionId, actionId, StringComparison.Ordinal))
                {
                    _hoveredActionId = null;
                    if (IsMounted) Invalidate();
                }
            },
            OnClick = _ => onClick(),
            Children = { inner }
        };
        btn.Attributes["title"] = title;
        btn.Attributes["data-action"] = actionId;
        btn.Attributes["data-icon-color"] = iconColor;
        btn.Attributes["aria-label"] = title;
        return btn;
    }

    private Node BuildNavChevron(bool leftSide, bool hovered, bool dark, Action onClick)
    {
        var side = leftSide ? "left:8px;" : "right:8px;";
        var zone = new Div
        {
            Key = leftSide ? "gallery-prev" : "gallery-next",
            Class = "preview-step-zone",
            Style = $"position:absolute;{side}top:50%;margin-top:-93px;width:76px;height:144px;display:flex;align-items:center;justify-content:center;background:transparent;overflow:visible;z-index:7;",
            OnPointerEnter = _ =>
            {
                if (leftSide)
                {
                    if (!_prevZoneHovered)
                    {
                        _prevZoneHovered = true;
                        if (IsMounted) Invalidate();
                    }
                }
                else if (!_nextZoneHovered)
                {
                    _nextZoneHovered = true;
                    if (IsMounted) Invalidate();
                }
            },
            OnPointerLeave = _ =>
            {
                if (leftSide)
                {
                    if (_prevZoneHovered)
                    {
                        _prevZoneHovered = false;
                        if (IsMounted) Invalidate();
                    }
                }
                else if (_nextZoneHovered)
                {
                    _nextZoneHovered = false;
                    if (IsMounted) Invalidate();
                }
            }
        };
        zone.Attributes["data-step-visible"] = hovered ? "true" : "false";

        if (hovered)
        {
            var iconColor = dark ? "#F3F4F6" : "#1D1D1F";
            var icon = FluentIcon.Create(AppIcons.ChevronRight, 24, iconColor);
            Node inner = leftSide
                ? new Div { Style = "display:flex;align-items:center;justify-content:center;transform:scaleX(-1);", Children = { icon } }
                : icon;

            var innerBtn = new Div
            {
                Style = "position:relative;z-index:1;width:100%;height:100%;border-radius:10px;display:flex;align-items:center;justify-content:center;",
                Children = { inner }
            };

            var glassBtn = new Div
            {
                Key = leftSide ? "gallery-prev-glass" : "gallery-next-glass",
                Class = "preview-step-button",
                Style = "width:48px;height:64px;border-radius:10px;overflow:visible;cursor:pointer;",
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    onClick();
                },
                Children =
                {
                    new AwBackdropGlassSurface
                    {
                        CornerRadius = 10f,
                        IsPopupGlass = true,
                        ForceLiveBlur = true,
                        BlurRadius = dark ? 24f : 18f,
                        OuterShadow = ShadowPreset.WorkspacePanelCard,
                        RimThickness = 0.5f,
                        InlineStyle = "width:100%;height:100%;",
                        Child = innerBtn
                    }
                }
            };
            glassBtn.Attributes["title"] = leftSide ? "上一个 (←)" : "下一个 (→)";
            zone.Children.Add(glassBtn);
        }

        return zone;
    }

    private static string BuildCheckerboardCss(bool dark)
    {
        var baseColor = dark ? "#23272E" : "#FFFFFF";
        var tileColor = dark ? "#2D323B" : "#E9EBEF";
        return $"background-color:{baseColor};background-image:linear-gradient(45deg,{tileColor} 25%,transparent 25%),linear-gradient(-45deg,{tileColor} 25%,transparent 25%),linear-gradient(45deg,transparent 75%,{tileColor} 75%),linear-gradient(-45deg,transparent 75%,{tileColor} 75%);background-size:16px 16px;background-position:0 0,0 8px,8px -8px,-8px 0;";
    }

    private int FindActiveIndex()
        => ResolveSelection().ActiveIndex;

    internal void SimulateMountForTests()
    {
        _isLifecycleActiveForTests = true;
        ScheduleSelectionSyncIfNeeded();
    }

    internal bool SimulateUpdatePropsForTests(FileGalleryView next)
    {
        if (!CanAdoptProps(next) || PropsEqual(next))
            return false;
        AdoptProps(next);
        return true;
    }

    internal void SimulateUnmountForTests()
    {
        _isLifecycleActiveForTests = false;
        CancelPendingSelectionSync();
        _lastDispatchedSync = null;
    }

    private void SyncTrackedDirectoryState()
    {
        if (!_hasTrackedDirectoryPath)
        {
            _hasTrackedDirectoryPath = true;
            _galleryPath = CurrentDirectoryPath;
            return;
        }
        if (!string.Equals(_galleryPath, CurrentDirectoryPath, StringComparison.Ordinal))
        {
            _galleryPath = CurrentDirectoryPath;
            _galleryIndex = 0;
            _galleryEntry = null;
            _lastDispatchedSync = null;
            CancelPendingSelectionSync();
        }
    }

    private void RememberGalleryPosition(int index, FileSystemEntry entry)
    {
        _galleryIndex = index;
        _galleryEntry = entry;
    }

    private ResolvedSelection ResolveSelection()
    {
        if (Entries == null || Entries.Count == 0)
            return new ResolvedSelection(-1, null, PreserveMultiSelection: false, NeedsSync: false);

        var selection = GetEffectiveSelectionList();
        var preferred = FindPreferredSelectedEntry(selection, SelectionAnchorPath);
        var index = preferred == null ? -1 : IndexOfEntryPath(Entries, preferred.FullPath);

        if (index >= 0)
        {
            if (selection.Count == 1)
                return new ResolvedSelection(index, Entries[index], PreserveMultiSelection: false, NeedsSync: false);

            var validSelectedCount = CountPresentEntries(selection, Entries);
            if (validSelectedCount > 1)
                return new ResolvedSelection(index, Entries[index], PreserveMultiSelection: true, NeedsSync: false);

            return new ResolvedSelection(index, Entries[index], PreserveMultiSelection: false, NeedsSync: true);
        }

        if (_galleryEntry != null)
            index = IndexOfEntryPath(Entries, _galleryEntry.FullPath);
        if (index < 0)
            index = Math.Clamp(_galleryIndex, 0, Entries.Count - 1);

        return new ResolvedSelection(index, Entries[index], PreserveMultiSelection: false, NeedsSync: true);
    }

    private IReadOnlyList<FileSystemEntry> GetEffectiveSelectionList()
    {
        if (SelectedEntries != null)
            return SelectedEntries;
        return SelectedEntry != null ? [SelectedEntry] : [];
    }

    private static FileSystemEntry? FindPreferredSelectedEntry(
        IReadOnlyList<FileSystemEntry> selection,
        string? anchorPath)
    {
        if (selection.Count == 0)
            return null;
        if (!string.IsNullOrEmpty(anchorPath))
        {
            for (var i = 0; i < selection.Count; i++)
            {
                var entry = selection[i];
                if (entry != null && string.Equals(entry.FullPath, anchorPath, StringComparison.Ordinal))
                    return entry;
            }
        }
        for (var i = selection.Count - 1; i >= 0; i--)
        {
            if (selection[i] != null)
                return selection[i];
        }
        return null;
    }

    private static int IndexOfEntryPath(IReadOnlyList<FileSystemEntry> entries, string? fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
            return -1;
        for (var i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].FullPath, fullPath, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static int CountPresentEntries(
        IReadOnlyList<FileSystemEntry> selection,
        IReadOnlyList<FileSystemEntry> entries)
    {
        var count = 0;
        for (var i = 0; i < selection.Count; i++)
        {
            var entry = selection[i];
            if (entry != null && IndexOfEntryPath(entries, entry.FullPath) >= 0)
                count++;
        }
        return count;
    }

    private SelectionSyncToken CreateSyncToken(string targetPath)
        => new(
            CurrentDirectoryPath,
            EntriesVersion,
            Entries.Count,
            Entries.Count > 0 ? Entries[0].FullPath : null,
            targetPath);

    private void CancelPendingSelectionSync()
    {
        _selectionSyncGeneration++;
        _selectionSyncQueued = false;
    }

    private void PostSelectionSync(Action action)
    {
        if (SyncSelectionSchedulerForTests != null)
        {
            SyncSelectionSchedulerForTests(action);
            return;
        }
        Avalonia.Threading.Dispatcher.UIThread.Post(action, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void ScheduleSelectionSyncIfNeeded()
    {
        if (!IsSyncActive)
            return;

        SyncTrackedDirectoryState();

        if (IsDirectoryLoading || Entries.Count == 0)
        {
            CancelPendingSelectionSync();
            _lastDispatchedSync = null;
            return;
        }

        var resolved = ResolveSelection();
        if (resolved.ActiveEntry == null)
        {
            CancelPendingSelectionSync();
            _lastDispatchedSync = null;
            return;
        }

        RememberGalleryPosition(resolved.ActiveIndex, resolved.ActiveEntry);

        if (!resolved.NeedsSync)
        {
            CancelPendingSelectionSync();
            _lastDispatchedSync = null;
            return;
        }

        if (OnSyncSelection == null)
            return;

        var token = CreateSyncToken(resolved.ActiveEntry.FullPath);
        if (_lastDispatchedSync == token)
            return;

        if (_selectionSyncQueued)
            return;

        _selectionSyncQueued = true;
        var gen = ++_selectionSyncGeneration;
        PostSelectionSync(() => RunQueuedSelectionSync(gen));
    }

    private void RunQueuedSelectionSync(int expectedGeneration)
    {
        if (expectedGeneration != _selectionSyncGeneration)
            return;

        _selectionSyncQueued = false;
        if (!IsSyncActive)
            return;

        SyncTrackedDirectoryState();

        if (IsDirectoryLoading || Entries.Count == 0)
        {
            _lastDispatchedSync = null;
            return;
        }

        var resolved = ResolveSelection();
        if (resolved.ActiveEntry == null)
        {
            _lastDispatchedSync = null;
            return;
        }

        RememberGalleryPosition(resolved.ActiveIndex, resolved.ActiveEntry);

        if (!resolved.NeedsSync)
        {
            _lastDispatchedSync = null;
            return;
        }

        var callback = OnSyncSelection;
        if (callback == null)
            return;

        var token = CreateSyncToken(resolved.ActiveEntry.FullPath);
        if (_lastDispatchedSync == token)
            return;

        _lastDispatchedSync = token;
        callback(resolved.ActiveEntry);
    }

    private void StepSelection(int currentIndex, int delta, bool preferCenter)
    {
        if (Entries.Count == 0) return;
        var next = Math.Clamp((currentIndex < 0 ? 0 : currentIndex) + delta, 0, Entries.Count - 1);
        SelectAt(next, preferCenter);
    }

    public bool DispatchKey(string key, KeyModifiers modifiers = default)
    {
        var isSpace = key == " " || string.Equals(key, "Space", StringComparison.OrdinalIgnoreCase);
        return HandleKeyInput(key, modifiers, isSpace);
    }

    private bool HandleKeyInput(
        string? key,
        KeyModifiers modifiers,
        bool isSpaceKey,
        Action? preventDefault = null,
        Action? stopPropagation = null)
    {
        if (key == "Escape")
        {
            if (modifiers != default) return false;
            if (_tagPopupOpen)
            {
                preventDefault?.Invoke();
                stopPropagation?.Invoke();
                _tagPopupOpen = false;
                if (IsMounted) Invalidate();
                return true;
            }
            if (_zoomed)
            {
                preventDefault?.Invoke();
                stopPropagation?.Invoke();
                _zoomed = false;
                if (IsMounted) Invalidate();
                return true;
            }
            if (_dragOverPath != null || _dragPending)
            {
                preventDefault?.Invoke();
                stopPropagation?.Invoke();
                FileDragService.CancelActiveDrag();
                ClearPendingDrag();
                ClearDragOverlay();
                return true;
            }
            FileDragService.CancelActiveDrag();
            if (OnRequestExit != null)
            {
                preventDefault?.Invoke();
                stopPropagation?.Invoke();
                OnRequestExit.Invoke();
                return true;
            }
            return false;
        }

        var activeIndex = FindActiveIndex();
        var active = activeIndex >= 0 ? Entries[activeIndex] : null;

        if (modifiers == default && isSpaceKey)
        {
            preventDefault?.Invoke();
            stopPropagation?.Invoke();
            if (active != null)
                OnPreview?.Invoke(active);
            return true;
        }

        if (Entries.Count == 0) return false;

        var previewKind = active != null ? GalleryDocumentPreview.Classify(active) : GalleryPreviewKind.Placeholder;

        if (modifiers == KeyModifiers.Shift)
        {
            if (active != null && previewKind == GalleryPreviewKind.Image
                && string.Equals(key, "r", StringComparison.OrdinalIgnoreCase))
            {
                preventDefault?.Invoke();
                stopPropagation?.Invoke();
                _rotationDegrees = (_rotationDegrees + 270) % 360;
                if (IsMounted) Invalidate();
                return true;
            }
            return false;
        }

        if (modifiers != default) return false;

        if (key == "ArrowLeft")
        {
            preventDefault?.Invoke();
            stopPropagation?.Invoke();
            StepSelection(activeIndex, -1, preferCenter: true);
            return true;
        }
        if (key == "ArrowRight")
        {
            preventDefault?.Invoke();
            stopPropagation?.Invoke();
            StepSelection(activeIndex, 1, preferCenter: true);
            return true;
        }
        if (key == "Home")
        {
            preventDefault?.Invoke();
            stopPropagation?.Invoke();
            SelectAt(0, preferCenter: true);
            return true;
        }
        if (key == "End")
        {
            preventDefault?.Invoke();
            stopPropagation?.Invoke();
            SelectAt(Entries.Count - 1, preferCenter: true);
            return true;
        }
        if (key == "Enter" && active != null)
        {
            preventDefault?.Invoke();
            stopPropagation?.Invoke();
            OpenEntry(active);
            return true;
        }
        if (string.Equals(key, "i", StringComparison.OrdinalIgnoreCase))
        {
            preventDefault?.Invoke();
            stopPropagation?.Invoke();
            OnToggleInfoPanel?.Invoke();
            return true;
        }
        if (string.Equals(key, "t", StringComparison.OrdinalIgnoreCase)
            && active != null && !active.IsVirtual
            && (OnTag != null || ResolveTagService() != null))
        {
            preventDefault?.Invoke();
            stopPropagation?.Invoke();
            HandleTagAction(active);
            return true;
        }
        if (active != null && previewKind == GalleryPreviewKind.Image)
        {
            if (string.Equals(key, "z", StringComparison.OrdinalIgnoreCase))
            {
                preventDefault?.Invoke();
                stopPropagation?.Invoke();
                _zoomed = !_zoomed;
                if (IsMounted) Invalidate();
                return true;
            }
            if (string.Equals(key, "r", StringComparison.OrdinalIgnoreCase))
            {
                preventDefault?.Invoke();
                stopPropagation?.Invoke();
                _rotationDegrees = (_rotationDegrees + 90) % 360;
                if (IsMounted) Invalidate();
                return true;
            }
            if (string.Equals(key, "c", StringComparison.OrdinalIgnoreCase))
            {
                preventDefault?.Invoke();
                stopPropagation?.Invoke();
                _showCheckerboard = !_showCheckerboard;
                if (IsMounted) Invalidate();
                return true;
            }
        }

        return false;
    }

    private void SelectAt(int index, bool preferCenter)
    {
        if (index < 0 || index >= Entries.Count) return;
        var next = Entries[index];
        RememberGalleryPosition(index, next);
        CancelPendingSelectionSync();
        _lastDispatchedSync = null;
        _zoomed = false;
        _rotationDegrees = 0;
        _tagPopupOpen = false;
        CancelImagePixelSizeLoad();
        if (!string.Equals(SelectedEntry?.FullPath, next.FullPath, StringComparison.Ordinal))
            SelectedEntry = next;
        if (SelectedEntries != null)
            SelectedEntries = [next];
        SelectionAnchorPath = next.FullPath;
        _lastAutoScrollPreferCenter = preferCenter;
        OnSelect?.Invoke(next);
        if (IsMounted) Invalidate();
    }

    private static bool IsImageExtension(string ext)
        => GalleryDocumentPreview.IsImageExtension(ext);

    private static bool SupportsTransparency(string ext)
        => GalleryDocumentPreview.SupportsTransparency(ext);

    private static bool IsVideoExtension(string ext)
        => GalleryDocumentPreview.IsVideoExtension(ext);
}
