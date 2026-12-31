using MacExplorer.Controls;
using MacExplorer.Platforms.Abstractions;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class FileListView : UserControl
{
    private static readonly ByteLruCache MenuIconCache = new(4L * 1024 * 1024);
    private static readonly WeakBitmapCache EntryImageCache = new(32L * 1024 * 1024);

    // Icon bindings re-evaluate on any entry property change, so converters must never
    // touch the disk; they only serve cache hits populated by the async loader below.
    internal static Bitmap? TryGetCachedEntryImage(string source)
        => EntryImageCache.TryGet(source, out var bitmap) ? bitmap : null;
    private static readonly SemaphoreSlim EntryImageLoadGate = new(4);
    private FileListColumnWidths? _lastAppliedColumnWidths;
    private FileListColumn[]? _lastAppliedColumnOrder;
    private bool _anyCutApplied;

    internal sealed class ByteLruCache : IIdleMemoryCache
    {
        private readonly long _maxBytes;
        private readonly object _sync = new();
        private readonly Dictionary<string, LinkedListNode<(string Key, byte[] Bytes)>> _entries = new(StringComparer.Ordinal);
        private readonly LinkedList<(string Key, byte[] Bytes)> _lru = new();
        private long _bytes;
        private DateTime _lastUsed = DateTime.UtcNow;

        public ByteLruCache(long maxBytes)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
            _maxBytes = maxBytes;
            MemoryCacheMaintenance.Register(this);
        }

        public byte[] GetOrAdd(string key, Func<byte[]> valueFactory)
        {
            lock (_sync)
            {
                _lastUsed = DateTime.UtcNow;
                if (_entries.TryGetValue(key, out var cached))
                {
                    _lru.Remove(cached);
                    _lru.AddFirst(cached);
                    return cached.Value.Bytes;
                }
            }

            var created = valueFactory();
            lock (_sync)
            {
                _lastUsed = DateTime.UtcNow;
                if (_entries.TryGetValue(key, out var cached))
                {
                    _lru.Remove(cached);
                    _lru.AddFirst(cached);
                    return cached.Value.Bytes;
                }

                var node = _lru.AddFirst((key, created));
                _entries[key] = node;
                _bytes += created.LongLength;
                while (_bytes > _maxBytes && _lru.Last is { } last)
                {
                    _lru.RemoveLast();
                    _entries.Remove(last.Value.Key);
                    _bytes -= last.Value.Bytes.LongLength;
                }
                return created;
            }
        }

        internal int Count
        {
            get { lock (_sync) return _entries.Count; }
        }

        public void TrimMemory(DateTime unusedBefore)
        {
            lock (_sync)
            {
                if (_lastUsed >= unusedBefore) return;
                _entries.Clear(); _lru.Clear(); _bytes = 0;
            }
        }

        internal long ByteCount
        {
            get { lock (_sync) return _bytes; }
        }
    }

    private FileListViewModel? _subscribedViewModel;
    private ObservableCollection<FileSystemEntry>? _subscribedEntries;
    private ContextMenu? _openMenu;
    private readonly List<Bitmap> _menuOwnedBitmaps = [];
    private int _menuRequestVersion;
    private readonly Dictionary<MenuItem, CancellationTokenSource> _menuLoads = new();
    private readonly HashSet<MenuItem> _asyncSubmenus = [];
    private TextBox? _renameEditor;
    private TextPresenter? _renameTextPresenter;
    private bool _finishingRename;
    private string? _activeRenamePath;
    private string? _suppressSlowRenamePath;
    private DateTime _suppressSlowRenameUntilUtc;
    private Point? _dragStartPoint;
    private FileSystemEntry? _dragStartEntry;
    private PointerPressedEventArgs? _dragPointerEvent;
    private Task<IReadOnlyList<IStorageItem>>? _dragStorageItemsTask;
    private Bitmap? _dragStartPreviewBitmap;
    private Control? _dragCaptureControl;
    private bool _dragStarted;
    private FileListColumn? _resizingColumn;
    private double _resizeStartX;
    private double _resizeStartWidth;
    private double _resizeWidth;
    private readonly TranslateTransform _headerScrollTransform = new();
    private readonly Grid[] _columnHeaders;
    private readonly Border[] _columnResizeHandles;
    private FileListColumnLayoutService? _columnLayoutService;
    private FileListColumnWidths _effectiveColumnWidths = FileListColumnLayoutService.Defaults with { Created = 0, Extension = 0 };
    private bool _columnLayoutSubscribed;
    private CancellationTokenSource? _renameDelayCts;
    private bool _collapseSelectionOnRelease;
    private FileSystemEntry? _pressedEntry;
    private FileSystemEntry? _dragOverTargetEntry;
    private FileSystemEntry? _rightPressedEntry;
    private Control? _rightPressedAnchor;
    private bool _selectionSyncQueued;
    private bool _entriesVisualRefreshQueued;
    private bool _sizeRefreshQueued;
    private int _scrollRestoreVersion;
    private bool _restoringNavigationSelection;
    private bool _restoringNavigationSelectionToTop;
    private Point? _marqueeStart;
    private IPointer? _marqueePointer;
    private bool _marqueeActive;
    private KeyModifiers _marqueeModifiers;
    private FileSystemEntry? _marqueeClickEntry;
    private HashSet<FileSystemEntry> _marqueeBaseSelection = [];
    private readonly DispatcherTimer _marqueeScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private Point _marqueeCurrentViewportPoint;
    private ScrollViewer? _marqueeScrollViewer;

    public FileListView()
    {
        InitializeComponent();
        _columnHeaders = [NameHeaderCell, ModifiedHeaderCell, SizeHeaderCell, TypeHeaderCell, CreatedHeaderCell, ExtensionHeaderCell];
        _columnResizeHandles = [NameResizeHandle, ModifiedResizeHandle, SizeResizeHandle, TypeResizeHandle, CreatedResizeHandle, ExtensionResizeHandle];
        ListHeaderGrid.RenderTransform = _headerScrollTransform;
        InitializeColumnHeaderInteractions();
        FastList.ViewportChanged += () => _headerScrollTransform.X = -FastList.Offset.X;
        ListHeaderViewport.SizeChanged += (_, _) => ApplyListColumnWidths();
        InitializeSnapshotAnchoring();
        InitializeFastFileList();
        InitializeGallery();
        InitializeColumnsView();
        SizeChanged += (_, _) =>
        {
            if (_sizeRefreshQueued) return;
            _sizeRefreshQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _sizeRefreshQueued = false;
                ApplyListColumnWidths();
            }, DispatcherPriority.Render);
        };
        AddHandler(PointerPressedEvent, OnDismissClick, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnGlobalPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(Control.RequestBringIntoViewEvent, OnRequestBringIntoView, RoutingStrategies.Bubble, handledEventsToo: true);
        // Track the complete gesture at the view root. On macOS, pointer capture can
        // reroute subsequent moves above the file surface; root
        // tunnel handlers keep the press -> move -> release chain intact.
        AddHandler(PointerPressedEvent, OnEmptyAreaPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnMarqueePointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnMarqueePointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        _marqueeScrollTimer.Tick += (_, _) => OnMarqueeScrollTick();
    }

    private FileListViewModel? ViewModel => DataContext as FileListViewModel;
    internal FastFileList BenchFastList => FastList;
    internal System.Threading.Tasks.Task BenchOpenContextMenuAsync(FileSystemEntry? entry) => ShowMenuAsync(FastList, entry);
    internal void BenchCloseContextMenu() => CloseCurrentMenu();
    private bool _workspaceVisible = true;

    private bool _sidebarOpen = true;
    private bool _infoPanelOpen;

    internal void SetCardMargins(bool sidebarOpen, bool infoPanelOpen)
    {
        if (_sidebarOpen == sidebarOpen && _infoPanelOpen == infoPanelOpen) return;
        _sidebarOpen = sidebarOpen;
        _infoPanelOpen = infoPanelOpen;
        SyncCardChrome();
        UpdateGalleryStageMargins();
    }

    private void SyncCardChrome()
    {
        var isGallery = ViewModel is { IsHomePage: false, IsGalleryMode: true };
        if (isGallery)
        {
            FileListCardShadow.IsVisible = false;
            FileListCardHost.Margin = default;
            FileListCardContent.CornerRadius = new CornerRadius(0);
            FileListCardContent.Background = Brushes.Transparent;
            return;
        }
        FileListCardShadow.IsVisible = true;
        FileListCardHost.Margin = new Thickness(_sidebarOpen ? 4 : 8, 4, _infoPanelOpen ? 6 : 4, 0);
        var radius = this.TryFindResource("RadiusLg", ActualThemeVariant, out var value) && value is CornerRadius corner
            ? corner
            : new CornerRadius(10);
        FileListCardContent.CornerRadius = radius;
        FileListCardContent.ClearValue(Border.BackgroundProperty);
    }

    internal void SetWorkspaceVisible(bool visible)
    {
        _workspaceVisible = visible;
        FastList.SetWorkspaceVisible(visible);
        _columnsView?.SetWorkspaceVisible(visible);
        if (visible) ScheduleFolderSizes();
        else _snapshotOwner?.ReleaseFolderSizeViewport();
    }

    internal void ReleaseHiddenCaches()
    {
        if (_workspaceVisible) return;
        FastList.TrimMemory(DateTime.MaxValue);
        FastList.Images.TrimMemory(DateTime.MaxValue);
        _columnsView?.Images.TrimMemory(DateTime.MaxValue);
    }

    internal int EvictDirectoryCache(string directoryPath)
    {
        var evicted = FastList.EvictDirectory(directoryPath);
        if (_columnsView != null)
            evicted += _columnsView.Images.EvictDirectory(directoryPath);
        return evicted;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        _typeAhead.Reset();
        _fastFocusedPath = null;
        FastList.KeyboardFocusPath = null;
        FastList.ResetViewportOffset();
        ReleaseGalleryContent();
        GalleryHost.IsVisible = false;
        GalleryHost.Content = null;
        _galleryEntry = null;
        var nextViewModel = DataContext as FileListViewModel;
        var nextIsColumns = nextViewModel is { IsHomePage: false, ViewMode: ViewMode.Column };
        if (nextViewModel == null)
        {
            ReleaseColumnsViewContent();
            ColumnHost.IsVisible = false;
            ColumnHost.Content = null;
        }
        else if (nextIsColumns)
        {
            _columnTypeAhead.Reset();
            _columnsView?.BeginTabSwitchSnap();
        }
        else
        {
            _columnTypeAhead.Reset();
            _columnsView?.SuspendForTabSwitch();
            ColumnHost.IsVisible = false;
            ColumnHost.Content = null;
        }
        CancelActiveRename();
        ResetDragState();
        CloseHeaderPopups();
        UnsubscribeColumnLayoutService();
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribedViewModel.SelectedEntries.CollectionChanged -= OnSelectedEntriesChanged;
            _subscribedViewModel.RenameRequested -= OnRenameRequested;
            _subscribedViewModel.ScrollToSelectionRequested -= OnScrollToSelectionRequested;
            _subscribedViewModel.CaptureNavigationAnchorRequested -= OnCaptureNavigationAnchorRequested;
            _subscribedViewModel.FolderCoversRefreshRequested -= OnFolderCoversRefreshRequested;
            _subscribedViewModel.MillerColumnsChanged -= OnMillerColumnsChanged;
            _subscribedViewModel.MillerColumnFocusRequested -= OnMillerColumnFocusRequested;
            _subscribedViewModel.TransientInteractionStarted -= OnTransientInteractionStarted;
        }
        SubscribeEntriesCollection(null);

        base.OnDataContextChanged(e);
        _subscribedViewModel = ViewModel;
        FastList.ThumbnailProvider = _subscribedViewModel == null ? null : _subscribedViewModel.GetListThumbnailAsync;
        FastList.ThumbnailPathProvider = _subscribedViewModel == null ? null : _subscribedViewModel.GetListThumbnailCachePathAsync;
        FastList.ShowArchiveThumbnails = _subscribedViewModel?.ShowArchiveThumbnails ?? true;
        FastList.FolderBitmapProvider = _subscribedViewModel == null ? null : _subscribedViewModel.GetFolderPhotoBitmapAsync;
        FastList.PortfolioCardsProvider = _subscribedViewModel == null ? null : _subscribedViewModel.GetPortfolioCardsAsync;
        if (_columnsView != null)
        {
            _columnsView.SetImageProviders(
                _subscribedViewModel == null ? null : _subscribedViewModel.GetColumnThumbnailAsync,
                _subscribedViewModel == null ? null : _subscribedViewModel.GetFolderPhotoBitmapAsync,
                _subscribedViewModel == null ? null : _subscribedViewModel.GetPortfolioCardsAsync,
                _subscribedViewModel == null ? null : _subscribedViewModel.GetColumnThumbnailCachePathAsync);
        }
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
            _subscribedViewModel.SelectedEntries.CollectionChanged += OnSelectedEntriesChanged;
            _subscribedViewModel.RenameRequested += OnRenameRequested;
            _subscribedViewModel.ScrollToSelectionRequested += OnScrollToSelectionRequested;
            _subscribedViewModel.CaptureNavigationAnchorRequested += OnCaptureNavigationAnchorRequested;
            _subscribedViewModel.FolderCoversRefreshRequested += OnFolderCoversRefreshRequested;
            _subscribedViewModel.MillerColumnsChanged += OnMillerColumnsChanged;
            _subscribedViewModel.MillerColumnFocusRequested += OnMillerColumnFocusRequested;
            _subscribedViewModel.TransientInteractionStarted += OnTransientInteractionStarted;
            SubscribeEntriesCollection(_subscribedViewModel.Entries);
            _columnLayoutService = _subscribedViewModel.ColumnLayoutService;
            SubscribeColumnLayoutService();
        }

        UpdateViewMode();
        UpdateEmptyState();
        SyncFastListRows();
        QueueSelectionSynchronization();
        UpdateCutStates();
        _lastAppliedColumnWidths = null;
        _lastAppliedColumnOrder = null;
        ApplyListColumnWidths();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Shortcuts.Changed += RefreshOpenMenuShortcuts;
        _columnLayoutService ??= ViewModel?.ColumnLayoutService;
        SubscribeColumnLayoutService();
        Dispatcher.UIThread.Post(() =>
        {
            UpdateSortHeaders();
            ApplyListColumnWidths();
        }, DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Shortcuts.Changed -= RefreshOpenMenuShortcuts;
        CancelSlowRename();
        ResetDragState();
        CloseHeaderPopups();
        UnsubscribeColumnLayoutService();
        base.OnDetachedFromVisualTree(e);
    }

    private void SubscribeColumnLayoutService()
    {
        if (_columnLayoutSubscribed || _columnLayoutService == null)
            return;

        _columnLayoutService.LayoutChanged += OnColumnLayoutChanged;
        _columnLayoutSubscribed = true;
    }

    private void UnsubscribeColumnLayoutService()
    {
        if (_columnLayoutSubscribed && _columnLayoutService != null)
            _columnLayoutService.LayoutChanged -= OnColumnLayoutChanged;

        _columnLayoutSubscribed = false;
        _columnLayoutService = null;
        _resizingColumn = null;
    }

    private void OnColumnLayoutChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
            ApplyListColumnWidths();
        else
            Dispatcher.UIThread.Post(ApplyListColumnWidths);
    }

    private void OnTransientInteractionStarted() => CancelSlowRename();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FileListViewModel.CurrentPath) or nameof(FileListViewModel.ViewMode))
        {
            _typeAhead.Reset();
            if (_resizingColumn != null)
            {
                _resizingColumn = null;
                ApplyListColumnWidths();
            }
        }
        if (e.PropertyName is nameof(FileListViewModel.GridThumbnailSize)
            or nameof(FileListViewModel.ThumbnailZoomLevel)
            or nameof(FileListViewModel.GridLayoutStyle)
            or nameof(FileListViewModel.GridDensity))
            ApplyThumbnailZoom();
        if (e.PropertyName == nameof(FileListViewModel.IsContextMenuVisible) && ViewModel?.IsContextMenuVisible == false)
            DismissContextMenu();

        if (e.PropertyName == nameof(FileListViewModel.ViewMode))
        {
            UpdateViewMode();
            Dispatcher.UIThread.Post(() =>
            {
                ApplyListColumnWidths();
                QueueSelectionSynchronization();
            });
        }

        if (e.PropertyName is nameof(FileListViewModel.ShowFolderPhotoCovers) or nameof(FileListViewModel.PhotoCoverStyle))
        {
            FastList.InvalidateFolderCovers();
            if (_columnsView != null)
                _columnsView.FolderIconStyle = ViewModel?.PhotoCoverStyle ?? Models.FolderPhotoCoverStyle.Default;
            UpdateViewMode();
        }

        if (e.PropertyName == nameof(FileListViewModel.ShowArchiveThumbnails) && ViewModel is { } archiveVm)
        {
            FastList.ShowArchiveThumbnails = archiveVm.ShowArchiveThumbnails;
            if (archiveVm.IsArchiveView && IsGalleryVisible)
            {
                GalleryStrip.ItemsSource = null;
                _galleryThumbnails?.Dispose();
                _galleryThumbnails = null;
                QueueGalleryRefresh();
            }
        }

        if (e.PropertyName is nameof(FileListViewModel.GroupField)
            or nameof(FileListViewModel.Groups)
            or nameof(FileListViewModel.IsHomePage)
            or nameof(FileListViewModel.CurrentPath)
            or nameof(FileListViewModel.IsRemoteView)
            or nameof(FileListViewModel.IsArchiveView)
            or nameof(FileListViewModel.IsAiView)
            or nameof(FileListViewModel.IsTagView))
        {
            UpdateViewMode();
            QueueEntriesVisualRefresh();
        }

        if (e.PropertyName is nameof(FileListViewModel.SortField)
            or nameof(FileListViewModel.SortAscending)
            or nameof(FileListViewModel.ColumnFilters))
        {
            UpdateSortHeaders();
            UpdateEmptyState();
            RefreshColumnFilterOptions();
        }
        if (e.PropertyName == nameof(FileListViewModel.CurrentPath))
            ColumnFilterPopup.IsOpen = false;

        if (e.PropertyName == nameof(FileListViewModel.Entries))
        {
            RefreshColumnFilterOptions();
            if (ReferenceEquals(_subscribedEntries, ViewModel?.Entries))
            {
                UpdateEmptyState();
                UpdateCutStates();
                SyncColumnsView();
                QueueGalleryRefresh();
                return;
            }

            SubscribeEntriesCollection(ViewModel?.Entries);
            var scrollMode = ViewModel?.ScrollBehaviorAfterLoad ?? FileListViewModel.ScrollMode.ResetToTop;
            var preservedOffset = GetActiveScrollViewer()?.Offset ?? default;
            UpdateEmptyState();
            SyncFastListRows();
            SyncColumnsView();
            QueueGalleryRefresh();
            Dispatcher.UIThread.Post(() =>
            {
                ApplyListColumnWidths();
                SynchronizeSelectionControls();
                ApplyScrollBehavior(scrollMode, preservedOffset);
                UpdateCutStates();
            }, DispatcherPriority.Loaded);
        }

        if (e.PropertyName == nameof(FileListViewModel.TreeRows))
        {
            // When switching from Grid -> Tree, TreeRows fires just before ViewMode;
            // wait for UpdateViewMode() to flip IsGrid so the layout morph captures the grid positions first.
            if (ViewModel?.ViewMode == ViewMode.Tree && FastList.IsGrid) return;
            SyncFastListRows();
        }

        if (e.PropertyName is nameof(FileListViewModel.IsLoading)
            or nameof(FileListViewModel.IsHibernated)
            or nameof(FileListViewModel.IsWakingFromHibernation)
            or nameof(FileListViewModel.ReadErrorMessage)
            or nameof(FileListViewModel.SearchQuery) or nameof(FileListViewModel.SearchScopePath) or nameof(FileListViewModel.IsSearchMode) or nameof(FileListViewModel.StatusText))
        {
            if (Dispatcher.UIThread.CheckAccess()) UpdateEmptyState();
            else Dispatcher.UIThread.Post(UpdateEmptyState);
        }

        if (e.PropertyName is nameof(FileListViewModel.IsLoading) or nameof(FileListViewModel.IsDirectoryLoading))
        {
            UpdateFastListLoading();
            SyncColumnsView();
            QueueGalleryRefresh();
        }
        if (e.PropertyName == nameof(FileListViewModel.IsColumnInlinePreviewVisible))
            SyncColumnsView();

        if (e.PropertyName == nameof(FileListViewModel.CutPaths))
            Dispatcher.UIThread.Post(UpdateCutStates);
    }

    private void OnFolderCoversRefreshRequested()
    {
        void Refresh()
        {
            FastList.InvalidateFolderCovers();
            _columnsView?.InvalidateColumnIcons();
        }
        if (Dispatcher.UIThread.CheckAccess()) Refresh();
        else Dispatcher.UIThread.Post(Refresh);
    }

    private void SubscribeEntriesCollection(ObservableCollection<FileSystemEntry>? entries)
    {
        if (ReferenceEquals(_subscribedEntries, entries)) return;
        if (_subscribedEntries != null)
            _subscribedEntries.CollectionChanged -= OnEntriesCollectionChanged;
        _subscribedEntries = entries;
        if (_subscribedEntries != null)
            _subscribedEntries.CollectionChanged += OnEntriesCollectionChanged;
    }

    private void OnEntriesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (FastListActive) SyncFastListRows(force: true);
        SyncColumnsView();
        QueueGalleryRefresh();
        UpdateEmptyState();
        QueueEntriesVisualRefresh();
    }

    private void QueueEntriesVisualRefresh()
    {
        if (_entriesVisualRefreshQueued) return;
        _entriesVisualRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _entriesVisualRefreshQueued = false;
            SyncFastListRows();
            ApplyListColumnWidths();
            UpdateCutStates();
            QueueSelectionSynchronization();
        }, DispatcherPriority.Background);
    }

    private void UpdateCutStates()
    {
        if (ViewModel == null) return;
        // Re-runs on every batched load; skip the full walk while nothing is cut.
        if (ViewModel.CutPaths.Count == 0 && !_anyCutApplied) return;
        _anyCutApplied = false;
        foreach (var entry in ViewModel.Entries)
        {
            var isCut = ViewModel.CutPaths.Contains(entry.FullPath);
            entry.IsCut = isCut;
            if (isCut) _anyCutApplied = true;
        }
    }

    internal static async System.Threading.Tasks.Task<Bitmap?> GetEntryBitmapAsync(
        string source,
        CancellationToken cancellationToken = default)
    {
        if (EntryImageCache.TryGet(source, out var cachedBitmap)) return cachedBitmap;

        await EntryImageLoadGate.WaitAsync(cancellationToken);
        try
        {
            if (EntryImageCache.TryGet(source, out cachedBitmap)) return cachedBitmap;

            Bitmap? bitmap;
            try { bitmap = await BoundedImageDecoder.DecodeSourceAsync(source, 256, cancellationToken); }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
            if (cancellationToken.IsCancellationRequested)
            {
                bitmap?.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (bitmap != null)
                EntryImageCache.Add(source, bitmap);
            return bitmap;
        }
        finally
        {
            EntryImageLoadGate.Release();
        }
    }

    private static FileListColumn ParseResizeColumn(Border handle)
        => handle.Tag is string raw && Enum.TryParse<FileListColumn>(raw, out var column)
            ? column
            : FileListColumn.Name;

    private void OnColumnResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border handle || _columnLayoutService == null
            || !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed)
            return;

        var column = ParseResizeColumn(handle);
        _resizingColumn = column;
        _resizeStartX = e.GetPosition(InteractionSurface).X;
        _resizeWidth = _resizeStartWidth = _effectiveColumnWidths[column];
        e.Pointer.Capture(handle);
        e.Handled = true;
    }

    private void OnColumnResizeMoved(object? sender, PointerEventArgs e)
    {
        if (_resizingColumn is not { } column || e.Pointer.Captured != sender)
            return;

        var delta = e.GetPosition(InteractionSurface).X - _resizeStartX;
        var width = FileListColumnLayoutService.ClampWidth(column, _resizeStartWidth + delta);
        if (width != _resizeWidth)
        {
            _resizeWidth = width;
            ApplyListColumnWidths();
        }
        e.Handled = true;
    }

    private void OnColumnResizeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_resizingColumn is not { } column)
            return;
        if (e.Pointer.Captured == sender)
            e.Pointer.Capture(null);
        CommitActiveColumnResize(column);
        e.Handled = true;
    }

    private void OnColumnResizeCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_resizingColumn is not { } column) return;
        CommitActiveColumnResize(column);
    }

    private void CommitActiveColumnResize(FileListColumn column)
    {
        _resizingColumn = null;
        if (_resizeWidth != _resizeStartWidth && _columnLayoutService is { } service)
        {
            service.Preview(column, _resizeWidth);
            service.Commit(column);
        }
        ApplyListColumnWidths();
    }

    private void OnColumnResizeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Border handle) return;
        _resizingColumn = null;
        AutoFitColumn(ParseResizeColumn(handle));
        e.Handled = true;
    }

    private bool HasOpenHeaderPopup => ColumnFilterPopup.IsOpen;

    private void CloseHeaderPopups()
    {
        ColumnFilterPopup.IsOpen = false;
    }

    private void ApplyListColumnWidths()
    {
        var service = _columnLayoutService;
        var preferred = service?.PreferredWidths ?? FileListColumnLayoutService.Defaults;
        var resized = service?.ResizedColumns ?? FileListColumns.None;
        var order = service?.ColumnOrder ?? FileListColumnLayoutService.DefaultOrder;
        if (_resizingColumn is { } resizedColumn && _resizeWidth != _resizeStartWidth)
        {
            preferred = preferred.With(resizedColumn, _resizeWidth);
            resized |= FileListColumnLayoutService.Mask(resizedColumn);
        }

        var headerWidth = ListHeaderPanel.IsVisible && ListHeaderViewport.Bounds.Width > 0
            ? ListHeaderViewport.Bounds.Width
            : Bounds.Width - FastFileList.Inset * 2;
        var available = headerWidth - FastFileList.IconSlot;
        var effective = FileListColumnLayoutService.CalculateEffective(preferred, available,
            service?.HiddenColumns ?? FileListColumns.DefaultHidden, resized);
        var overflow = available > 0 ? Math.Max(0, effective.Total - available) : 0;
        FastList.SetFileColumns(effective, overflow, order);
        PositionFastRenameEditor();

        var orderUnchanged = _lastAppliedColumnOrder != null && _lastAppliedColumnOrder.SequenceEqual(order);
        if (_lastAppliedColumnWidths == effective && orderUnchanged)
            return;
        _lastAppliedColumnWidths = effective;
        _lastAppliedColumnOrder = order as FileListColumn[] ?? order.ToArray();
        _effectiveColumnWidths = effective;
        ListHeaderGrid.Width = FastFileList.IconSlot + effective.Total;
        for (var slot = 0; slot < order.Count; slot++)
        {
            var column = order[slot];
            var index = (int)column;
            var width = effective[column];
            var gridWidth = width > 0 && column == FileListColumn.Name ? width + FastFileList.IconSlot : width;
            ListHeaderGrid.ColumnDefinitions[slot].Width = new GridLength(gridWidth);
            Grid.SetColumn(_columnHeaders[index], slot);
            Grid.SetColumn(_columnResizeHandles[index], slot);
            _columnHeaders[index].IsVisible = width > 0;
            _columnResizeHandles[index].IsVisible = width > 0;
        }
    }

    private void ApplyScrollBehavior(FileListViewModel.ScrollMode mode, Vector preservedOffset)
    {
        var scroll = GetActiveScrollViewer();
        if (scroll == null) return;
        switch (mode)
        {
            case FileListViewModel.ScrollMode.PreservePosition:
                var maxOffset = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
                scroll.Offset = new Vector(preservedOffset.X, Math.Min(preservedOffset.Y, maxOffset));
                break;
            case FileListViewModel.ScrollMode.RestoreNavigation:
            case FileListViewModel.ScrollMode.ScrollToSelected:
                QueueBringSelectedEntryIntoView(mode == FileListViewModel.ScrollMode.RestoreNavigation);
                break;
            default:
                scroll.Offset = new Vector(0, 0);
                break;
        }
    }

    private ScrollViewer? GetActiveScrollViewer() => FastListActive ? FastListHost : null;

    private void QueueBringSelectedEntryIntoView(bool restoreSavedViewport)
    {
        var version = ++_scrollRestoreVersion;
        _restoringNavigationSelection = true;
        _restoringNavigationSelectionToTop = restoreSavedViewport;
        _ = RestoreSelectedEntryPositionAsync(version, restoreSavedViewport);
    }

    private async Task RestoreSelectedEntryPositionAsync(int version, bool restoreSavedViewport)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var result = await Dispatcher.UIThread.InvokeAsync(
                () => TryRestoreSelectedEntryPosition(version, restoreSavedViewport),
                DispatcherPriority.Background);

            if (result == ScrollRestoreResult.Cancelled)
            {
                if (version == _scrollRestoreVersion)
                {
                    _restoringNavigationSelection = false;
                    _restoringNavigationSelectionToTop = false;
                }
                return;
            }

            if (result == ScrollRestoreResult.NoAnchor)
            {
                CompleteScrollRestore(version);
                return;
            }

            if (result == ScrollRestoreResult.Aligned)
            {
                CompleteScrollRestore(version);
                return;
            }

            await Task.Delay(16);
        }

        await Dispatcher.UIThread.InvokeAsync(
            () => CompleteRestoreWithBestEffort(version, restoreSavedViewport),
            DispatcherPriority.Background);
    }

    private enum ScrollRestoreResult
    {
        Pending,
        Aligned,
        NoAnchor,
        Cancelled
    }

    private ScrollRestoreResult TryRestoreSelectedEntryPosition(int version, bool restoreSavedViewport)
    {
        if (version != _scrollRestoreVersion || ViewModel == null) return ScrollRestoreResult.Cancelled;
        if (!FastListActive || FastList.Viewport.Height <= 0) return ScrollRestoreResult.Pending;
        if (restoreSavedViewport && ViewModel.RestoredNavigationScrollOffsetY is { } saved)
            FastList.ScrollToOffset(saved);
        var selected = ViewModel.SelectedEntries.FirstOrDefault();
        if (selected == null) return ScrollRestoreResult.NoAnchor;
        if (!restoreSavedViewport && ViewModel.SelectedEntries.Count > 1)
            selected = ViewModel.SelectedEntries.FirstOrDefault(entry => entry.FullPath == ViewModel.SelectionAnchorPath) ?? selected;
        var y = restoreSavedViewport ? ViewModel.RestoredNavigationAnchorViewportY : null;
        return FastList.ScrollToEntry(selected, y.HasValue ? y.Value - 4 : null)
            ? ScrollRestoreResult.Aligned : ScrollRestoreResult.NoAnchor;
    }

    private void CompleteRestoreWithBestEffort(int version, bool restoreSavedViewport)
    {
        if (version != _scrollRestoreVersion || ViewModel == null) return;
        TryRestoreSelectedEntryPosition(version, restoreSavedViewport);
        CompleteScrollRestore(version);
    }

    private void CompleteScrollRestore(int version)
    {
        if (version != _scrollRestoreVersion || ViewModel == null)
            return;

        ViewModel.ScrollBehaviorAfterLoad = FileListViewModel.ScrollMode.PreservePosition;
        _restoringNavigationSelection = false;
        _restoringNavigationSelectionToTop = false;
    }

    private void OnRequestBringIntoView(object? sender, RequestBringIntoViewEventArgs e)
    {
        if (!IsRestoringNavigationSelectionToTop())
            return;

        if (e.Source is Visual visual && !IsWithinVisual(visual, FileScroll))
            return;

        // Selection and container realization can request their own scrolling.
        // The restore loop owns the saved offset and anchor, so suppress those
        // competing requests instead of scheduling another position write.
        e.Handled = true;
    }

    private bool IsRestoringNavigationSelectionToTop()
        => _restoringNavigationSelectionToTop
           || ViewModel?.ScrollBehaviorAfterLoad == FileListViewModel.ScrollMode.RestoreNavigation;

    private bool BringSelectedEntryIntoView()
    {
        var version = ++_scrollRestoreVersion;
        var restoreSavedViewport = ViewModel?.ScrollBehaviorAfterLoad == FileListViewModel.ScrollMode.RestoreNavigation;
        _restoringNavigationSelection = true;
        _restoringNavigationSelectionToTop = restoreSavedViewport;
        var result = TryRestoreSelectedEntryPosition(version, restoreSavedViewport);
        if (result == ScrollRestoreResult.Pending)
        {
            _ = RestoreSelectedEntryPositionAsync(version, restoreSavedViewport);
        }
        else if (result == ScrollRestoreResult.NoAnchor || result == ScrollRestoreResult.Aligned)
        {
            CompleteScrollRestore(version);
        }
        return result != ScrollRestoreResult.Pending && result != ScrollRestoreResult.Cancelled;
    }

    private void OnCaptureNavigationAnchorRequested()
    {
        if (!IsEffectivelyVisible || VisualRoot == null) return;
        var (viewportY, scrollOffsetY) = CaptureSelectedEntryNavigationAnchor();
        ViewModel?.SaveCurrentNavigationAnchor(viewportY, scrollOffsetY);
    }

    private (double? ViewportY, double? ScrollOffsetY) CaptureSelectedEntryNavigationAnchor()
    {
        if (ViewModel?.SelectedEntries.FirstOrDefault() is not { } selected)
            return (null, GetActiveScrollViewer()?.Offset.Y);
        var index = FastList.IndexOf(selected);
        return (index < 0 ? null : FastList.RowBounds(index).Y + 4, FastList.Offset.Y);
    }

    private void OnSelectedEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        QueueSelectionSynchronization();
        QueueGalleryRefresh();
    }

    private void OnScrollToSelectionRequested()
    {
        var owner = ViewModel;
        if (owner?.SelectedEntries.FirstOrDefault() is not { } first) return;
        _snapshotAnchorVersion++;
        _snapshotAnchor = null;
        void ApplyScroll(int remainingRetries)
        {
            if (!ReferenceEquals(owner, ViewModel) || !PlatformPath.PathsEqual(owner.SelectionAnchorPath ?? string.Empty, first.FullPath))
                return;
            _fastFocusedPath = FastList.KeyboardFocusPath = first.FullPath;
            if (IsGalleryVisible)
            {
                RefreshGallery();
                FocusSelectionIfNotTyping();
                return;
            }
            if (remainingRetries > 0 && FastListActive && (FastList.Bounds.Height <= 1 || FastList.Viewport.Height <= 0))
            {
                var nextPriority = remainingRetries > 1 ? DispatcherPriority.Loaded : DispatcherPriority.Background;
                Dispatcher.UIThread.Post(() => ApplyScroll(remainingRetries - 1), nextPriority);
                return;
            }
            BringSelectedEntryIntoView();
            FocusSelectionIfNotTyping();
            Dispatcher.UIThread.Post(SynchronizeSelectionControls, DispatcherPriority.Background);
        }
        Dispatcher.UIThread.Post(() => ApplyScroll(remainingRetries: 2), DispatcherPriority.Background);
    }

    private void FocusSelectionIfNotTyping()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (IsTextInputSource(focused)) return;
        RequestFileListFocus();
    }

    private void OnRenameRequested(FileSystemEntry entry)
    {
        if (ViewModel?.IsBrowseOnly == true) return;
        if (IsColumnViewVisible)
        {
            CancelActiveRename();
            BeginColumnRename(entry);
            return;
        }
        if (!FastListActive && !IsGalleryVisible) return;
        TryExitGallery();
        CancelActiveRename();
        BeginFastRename(entry);
    }

    private void BindRenameEditor(TextBox editor, FileSystemEntry entry)
    {
        editor.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await FinishRenameAsync(entry, commit: true);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                await FinishRenameAsync(entry, commit: false);
            }
        };
        editor.LostFocus += async (_, _) => await FinishRenameAsync(entry, commit: true);

        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_renameEditor, editor)) return;
            editor.Focus();
            var extensionLength = entry.IsDirectory ? 0 : Path.GetExtension(entry.Name).Length;
            editor.SelectionStart = 0;
            editor.SelectionEnd = Math.Max(0, entry.Name.Length - extensionLength);
        });
    }

    private async System.Threading.Tasks.Task FinishRenameAsync(FileSystemEntry entry, bool commit)
    {
        if (_finishingRename || _renameEditor == null) return;
        _finishingRename = true;

        var renamePath = _activeRenamePath ?? entry.FullPath;
        var newName = _renameEditor.Text?.Trim() ?? string.Empty;
        SuppressImmediateSlowRename(renamePath);
        try
        {
            if (commit && newName.Length > 0 && !string.Equals(newName, entry.Name, StringComparison.Ordinal))
                await ViewModel!.RenameEntryAsync(entry, newName);
        }
        finally
        {
            // Keep the editor (and the submitted name) visible while the file
            // operation runs, then let the list draw the updated entry name.
            RemoveRenameEditor();
            _finishingRename = false;
        }
    }

    private void CancelActiveRename()
    {
        if (_renameEditor == null) return;
        _finishingRename = true;
        if (!string.IsNullOrWhiteSpace(_activeRenamePath))
            SuppressImmediateSlowRename(_activeRenamePath);
        RemoveRenameEditor();
        _finishingRename = false;
    }

    private void RemoveRenameEditor()
    {
        var editor = _renameEditor;
        _renameEditor = null;
        _renameTextPresenter = null;
        _activeRenamePath = null;
        if (_columnRenameHost != null)
        {
            ClearColumnRenameState(editor);
            return;
        }
        if (editor != null) FastRenameOverlay.Children.Remove(editor);
        FastList.EditingPath = null;
        FastList.InvalidateVisual();
        if (FastListActive) FastList.Focus();
    }

    private void SuppressImmediateSlowRename(string path)
    {
        _suppressSlowRenamePath = path;
        _suppressSlowRenameUntilUtc = DateTime.UtcNow.AddMilliseconds(700);
    }

    private bool ConsumeImmediateSlowRenameSuppression(FileSystemEntry entry)
    {
        if (string.IsNullOrWhiteSpace(_suppressSlowRenamePath))
            return false;

        var suppress = DateTime.UtcNow <= _suppressSlowRenameUntilUtc
                       && string.Equals(_suppressSlowRenamePath, entry.FullPath, StringComparison.Ordinal);
        if (suppress || DateTime.UtcNow > _suppressSlowRenameUntilUtc)
        {
            _suppressSlowRenamePath = null;
            _suppressSlowRenameUntilUtc = default;
        }

        return suppress;
    }

    private void FillMenu(
        ItemsControl menu,
        System.Collections.Generic.IList<ContextMenuAction> actions,
        int requestVersion,
        FileSystemEntry? textEntry = null)
    {
        if (menu is ContextMenu) { CancelMenuLoads(); _asyncSubmenus.Clear(); }
        menu.Items.Clear();

        // Quick actions bar — vertical icon+text buttons at top, evenly distributed
        var quickActions = actions.Where(a => a.IsQuickAction).ToList();
        var editAction = menu is ContextMenu ? CreateTextEditAction(textEntry) : null;
        if (editAction != null) quickActions.Insert(0, editAction);
        var fitQuickActions = editAction != null || ViewModel?.IsArchiveView == true;
        if (fitQuickActions && quickActions.Count > 0)
        {
            // Preserve the existing 44x44 button surfaces; grow the menu instead of squeezing them.
            menu.Width = double.NaN;
            menu.MaxWidth = double.PositiveInfinity;
            menu.MinWidth = Math.Max(menu.MinWidth, quickActions.Count * 44 + 8);
        }
        if (quickActions.Count > 0)
        {
            var quickGrid = new Grid
            {
                MinWidth = fitQuickActions ? quickActions.Count * 44 : 0,
                HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch
            };
            for (int i = 0; i < quickActions.Count; i++)
                quickGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            for (int i = 0; i < quickActions.Count; i++)
            {
                var qa = quickActions[i];
                var btnContent = new StackPanel
                {
                    Orientation = global::Avalonia.Layout.Orientation.Vertical,
                    Spacing = 2,
                    HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center
                };
                if (!string.IsNullOrEmpty(qa.IconSvg))
                {
                    try
                    {
                        var icon = CreateMenuActionIcon(qa.IconSvg, qa.IconColor, isQuickAction: true);
                        icon.HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center;
                        btnContent.Children.Add(icon);
                    }
                    catch { btnContent.Children.Add(AppTypography.BindFontSize(new TextBlock { Text = qa.Label, HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center }, AppTypography.Caption)); }
                }
                btnContent.Children.Add(AppTypography.BindFontSize(new TextBlock
                {
                    Text = qa.Label,
                    Classes = { "menu-quick-label" },
                    HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center
                }, AppTypography.Meta));

                var btn = new AppButton
                {
                    Content = btnContent,
                    Classes = { "ghost", "menu-quick-action" },
                    IsEnabled = qa.IsEnabled,
                    HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
                    VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Stretch,
                    HorizontalContentAlignment = global::Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalContentAlignment = global::Avalonia.Layout.VerticalAlignment.Center
                };

                var buttonSurface = new Border
                {
                    Width = 44,
                    Height = 44,
                    CornerRadius = new CornerRadius(6),
                    HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center,
                    Child = btn
                };
                buttonSurface.Classes.Add("menu-quick-surface");
                Avalonia.Automation.AutomationProperties.SetName(btn, qa.Label);
                ToolTip.SetTip(btn, string.IsNullOrEmpty(qa.ShortcutText) ? qa.Label : $"{qa.Label} {qa.ShortcutText}");
                btn.Tag = qa;
                if (qa.Execute != null)
                {
                    btn.Click += async (_, _) =>
                    {
                        if (btn.Tag is ContextMenuAction current) await ExecuteMenuActionAsync(current);
                    };
                }
                Grid.SetColumn(buttonSurface, i);
                quickGrid.Children.Add(buttonSurface);
            }
            var quickActionsHost = new MenuItem
            {
                Focusable = false,
                HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
                Template = new FuncControlTemplate<MenuItem>((_, _) => new Border
                {
                    Padding = new Thickness(4, 8, 4, 4),
                    HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
                    Child = quickGrid
                })
            };
            menu.Items.Add(quickActionsHost);
            menu.Items.Add(new Separator());
        }

        // Standard menu items — strip consecutive / leading / trailing separators
        var standardActions = actions.Where(a => !a.IsQuickAction).ToList();
        var cleaned = new List<ContextMenuAction>();
        foreach (var action in standardActions)
        {
            if (action.IsSeparator && (cleaned.Count == 0 || cleaned[^1].IsSeparator))
                continue;
            cleaned.Add(action);
        }
        if (cleaned.Count > 0 && cleaned[^1].IsSeparator)
            cleaned.RemoveAt(cleaned.Count - 1);

        foreach (var action in cleaned)
            menu.Items.Add(CreateMenuEntry(action, menu, requestVersion));
    }

    private Control CreateMenuEntry(ContextMenuAction action, ItemsControl menu, int requestVersion)
    {
        if (action.IsSeparator) return new Separator();
        var item = new MenuItem { Header = action.Label, IsEnabled = action.IsEnabled, Tag = action };
        ContextMenuPopupStyler.Attach(item);
        if (!string.IsNullOrEmpty(action.ToolTip)) ToolTip.SetTip(item, action.ToolTip);
        if (action.IsCheckable)
        {
            item.ToggleType = MenuItemToggleType.CheckBox;
            item.IsChecked = action.IsChecked;
            if (action.IsIndeterminate)
                item.Header = action.Label + MacExplorer.Services.Impl.LocalizationText.Get("（部分文件）");
        }
        if (action.ShortcutId != null)
            item.InputGesture = Shortcuts.GetBindings(action.ShortcutId).FirstOrDefault()?.Gesture;
        else if (!string.IsNullOrEmpty(action.ShortcutText))
            item.InputGesture = ParseShortcut(action.ShortcutText);
        if (action.IconImage != null)
            item.Icon = new Image { Source = action.IconImage, Width = 18, Height = 18 };
        else if (!string.IsNullOrEmpty(action.IconSvg))
        {
            try
            {
                item.Icon = CreateMenuActionIcon(action.IconSvg, action.IconColor, isQuickAction: false);
            }
            catch { }
        }
        item.Icon ??= new Border { Width = 16, Height = 16 };
        if (!string.IsNullOrWhiteSpace(action.IconBase64))
            _ = LoadMenuIconAsync(item, action.IconBase64, 16, requestVersion);
        else if (action.LoadIconBase64Async != null)
            _ = LoadMenuIconAsync(item, action.LoadIconBase64Async, 16, requestVersion);
        else if (action.LoadIconGroupAsync != null)
            _ = LoadMenuIconGroupAsync(item, action.LoadIconGroupAsync, requestVersion);
        if (action.ReloadParentSubmenu && menu is MenuItem parent)
        {
            item.StaysOpenOnClick = true;
            item.Click += (_, _) => ReloadSubmenu(parent, requestVersion);
        }
        else if (action.Execute != null)
        {
            item.Click += async (_, _) =>
            {
                if (item.Tag is ContextMenuAction current) await ExecuteMenuActionAsync(current);
            };
        }
        if (action.TagTreePaths != null && ViewModel != null)
        {
            _asyncSubmenus.Add(item);
            MacExplorer.Controls.CollectionAssignmentMenu.Attach(item, ViewModel, action.TagTreePaths, this, DismissContextMenu);
            return item;
        }
        if (action.SubItems is { Count: > 0 })
        {
            FillMenu(item, action.SubItems.ToList(), requestVersion);
        }
        if (action.LoadSubItemsAsync != null)
        {
            _asyncSubmenus.Add(item);
            FillMenu(item, [new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("正在搜索…"), IsEnabled = false }], requestVersion);
            item.PropertyChanged += (_, e) =>
            {
                if (e.Property != MenuItem.IsSubMenuOpenProperty) return;
                if (item.IsSubMenuOpen) ReloadSubmenu(item, requestVersion);
                else if (_menuLoads.Remove(item, out var cancellation)) { cancellation.Cancel(); cancellation.Dispose(); }
            };
        }
        return item;
    }

    private void ReloadSubmenu(MenuItem item, int requestVersion,
        Func<CancellationToken, Action<IReadOnlyList<ContextMenuAction>>, Task<IReadOnlyList<ContextMenuAction>>>? loader = null)
    {
        loader ??= (item.Tag as ContextMenuAction)?.LoadSubItemsAsync;
        if (loader == null) return;
        if (_menuLoads.Remove(item, out var previous)) { previous.Cancel(); previous.Dispose(); }
        var cancellation = new CancellationTokenSource();
        _menuLoads[item] = cancellation;
        FillMenu(item, [new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("正在搜索…"), IsEnabled = false }], requestVersion);
        _ = LoadSubmenuAsync(item, loader, requestVersion, cancellation);
    }

    private async Task LoadSubmenuAsync(MenuItem item,
        Func<CancellationToken, Action<IReadOnlyList<ContextMenuAction>>, Task<IReadOnlyList<ContextMenuAction>>> loader,
        int requestVersion, CancellationTokenSource cancellation)
    {
        bool IsCurrent() => !cancellation.IsCancellationRequested && requestVersion == _menuRequestVersion
            && _openMenu != null && item.IsSubMenuOpen && _menuLoads.TryGetValue(item, out var current)
            && ReferenceEquals(current, cancellation);
        try
        {
            var actions = await loader(cancellation.Token, snapshot => Dispatcher.UIThread.Post(() =>
            {
                if (IsCurrent()) UpdateSubmenu(item, snapshot, requestVersion);
            }));
            if (!IsCurrent()) return;
            UpdateSubmenu(item, actions, requestVersion);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrent()) UpdateSubmenu(item,
                [new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("搜索已停止"), IsEnabled = false },
                 new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("刷新"), IconSvg = Icons.Refresh, ReloadParentSubmenu = true }], requestVersion);
        }
        catch (Exception ex)
        {
            if (!IsCurrent()) return;
            UpdateSubmenu(item, [new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("搜索失败：") + ex.Message, IsEnabled = false },
                new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("刷新"), IconSvg = Icons.Refresh, ReloadParentSubmenu = true }], requestVersion);
        }
        finally
        {
            if (_menuLoads.TryGetValue(item, out var current) && ReferenceEquals(current, cancellation))
                _menuLoads.Remove(item);
            cancellation.Dispose();
        }
    }

    private void UpdateSubmenu(MenuItem parent, IReadOnlyList<ContextMenuAction> actions, int requestVersion)
    {
        var existing = parent.Items.OfType<MenuItem>()
            .Where(item => item.Tag is ContextMenuAction { Tag: { Length: > 0 } })
            .ToDictionary(item => ((ContextMenuAction)item.Tag!).Tag!, item => item, StringComparer.Ordinal);
        var separators = new Queue<Separator>(parent.Items.OfType<Separator>());
        var desired = new List<Control>(actions.Count);
        foreach (var action in actions)
        {
            if (action.IsSeparator)
            {
                desired.Add(separators.Count > 0 ? separators.Dequeue() : new Separator());
                continue;
            }
            if (action.Tag is { Length: > 0 } key && existing.TryGetValue(key, out var old)
                && old.Tag is ContextMenuAction previous
                && previous.IconSvg == action.IconSvg && ReferenceEquals(previous.IconImage, action.IconImage)
                && previous.IconColor == action.IconColor && previous.ShortcutText == action.ShortcutText
                && previous.IconBase64 == action.IconBase64
                && ReferenceEquals(previous.LoadIconBase64Async, action.LoadIconBase64Async)
                && ReferenceEquals(previous.LoadIconGroupAsync, action.LoadIconGroupAsync)
                && previous.IsCheckable == action.IsCheckable
                && previous.IsChecked == action.IsChecked && previous.IsIndeterminate == action.IsIndeterminate
                && (previous.Execute is null) == (action.Execute is null)
                && previous.ReloadParentSubmenu == action.ReloadParentSubmenu
                && previous.SubItems == null && action.SubItems == null
                && previous.LoadSubItemsAsync == null && action.LoadSubItemsAsync == null)
            {
                old.Header = action.Label;
                old.IsEnabled = action.IsEnabled;
                ToolTip.SetTip(old, action.ToolTip);
                old.Tag = action;
                desired.Add(old);
            }
            else desired.Add(CreateMenuEntry(action, parent, requestVersion));
        }
        for (var index = 0; index < desired.Count; index++)
        {
            if (index < parent.Items.Count && ReferenceEquals(parent.Items[index], desired[index])) continue;
            var oldIndex = parent.Items.IndexOf(desired[index]);
            if (oldIndex >= 0) parent.Items.RemoveAt(oldIndex);
            parent.Items.Insert(index, desired[index]);
        }
        while (parent.Items.Count > desired.Count) parent.Items.RemoveAt(parent.Items.Count - 1);
    }

    private void CancelMenuLoads()
    {
        foreach (var cancellation in _menuLoads.Values) { cancellation.Cancel(); cancellation.Dispose(); }
        _menuLoads.Clear();
    }

    private async Task<Image?> LoadMenuIconImageAsync(string iconBase64, double size, int requestVersion)
    {
        Bitmap? bitmap = null;
        try
        {
            bitmap = await System.Threading.Tasks.Task.Run(() =>
            {
                var comma = iconBase64.IndexOf(',');
                var payload = iconBase64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0
                    ? iconBase64[(comma + 1)..]
                    : iconBase64;
                if (payload.Length > BoundedImageDecoder.MaxEncodedBytes / 3 * 4) return null;
                var bytes = MenuIconCache.GetOrAdd(payload, () => Convert.FromBase64String(payload));
                return BoundedImageDecoder.Decode(bytes, 128);
            });

            if (bitmap == null) return null;
            if (requestVersion != _menuRequestVersion)
            {
                bitmap.Dispose();
                return null;
            }

            var ownedBitmap = bitmap;
            _menuOwnedBitmaps.Add(ownedBitmap);
            bitmap = null;
            return new Image
            {
                Source = ownedBitmap,
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform
            };
        }
        catch
        {
            bitmap?.Dispose();
            return null;
        }
    }

    private async Task LoadMenuIconAsync(MenuItem item, string iconBase64, double size, int requestVersion)
    {
        var image = await LoadMenuIconImageAsync(iconBase64, size, requestVersion);
        if (image != null && requestVersion == _menuRequestVersion)
            item.Icon = image;
    }

    private async System.Threading.Tasks.Task LoadMenuIconAsync(
        MenuItem item,
        Func<System.Threading.Tasks.Task<string?>> loadIconBase64Async,
        double size,
        int requestVersion)
    {
        try
        {
            var iconBase64 = await loadIconBase64Async();
            if (requestVersion != _menuRequestVersion || string.IsNullOrWhiteSpace(iconBase64)) return;
            await LoadMenuIconAsync(item, iconBase64, size, requestVersion);
        }
        catch
        {
            // Keep the SVG fallback when the system icon cannot be loaded.
        }
    }

    private async Task LoadMenuIconGroupAsync(
        MenuItem item, Func<Task<ContextMenuIconGroup>> loadIconsAsync, int requestVersion)
    {
        try
        {
            var group = await loadIconsAsync();
            if (requestVersion != _menuRequestVersion) return;
            var images = (await Task.WhenAll(group.Icons.Select(icon => LoadMenuIconImageAsync(icon, 16, requestVersion))))
                .OfType<Image>().ToArray();
            if (requestVersion != _menuRequestVersion || images.Length == 0) return;
            if (images.Length == 1 && !group.HasMore)
            {
                item.Icon = images[0];
                return;
            }

            var icons = new StackPanel
            {
                Orientation = global::Avalonia.Layout.Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center
            };
            icons.Children.AddRange(images);
            if (group.HasMore)
                icons.Children.Add(new PathIcon
                {
                    Data = Geometry.Parse(Assets.Icons.MoreHorizontal), Width = 12, Height = 12,
                    VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center
                });
            item.Icon = icons;
        }
        catch
        {
            // Keep the SVG fallback when the system icons cannot be loaded.
        }
    }

    private static KeyGesture? ParseShortcut(string text)
    {
        var parsed = text.Replace("⌘", "Cmd+").Replace("⇧", "Shift+")
            .Replace("⌥", "Alt+").Replace("⌃", "Ctrl+")
            .Replace("⌫", "Back").Replace("⌦", "Delete")
            .Replace("↩", "Enter").Replace("⇥", "Tab").Replace("⎋", "Escape");
        try { return KeyGesture.Parse(parsed); }
        catch { return null; }
    }

    private async System.Threading.Tasks.Task ShowMenuAsync(Control anchor, FileSystemEntry? entry)
    {
        if (ViewModel == null || ViewModel.IsBrowseOnly) return;

        var requestVersion = ++_menuRequestVersion;
        CloseCurrentMenu();
        if (entry != null)
            await ViewModel.ShowFileContextMenuAsync(entry, 0, 0);
        else
            await ViewModel.ShowBackgroundContextMenuAsync(0, 0);

        if (requestVersion != _menuRequestVersion || ViewModel == null)
            return;

        var menu = new ContextMenu();
        FillMenu(menu, ViewModel.ContextMenuActions, requestVersion, entry);
        menu.AddHandler(KeyDownEvent, OnContextMenuKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        menu.Closing += OnContextMenuClosing;
        _openMenu = menu;
        menu.Open(anchor);

        if (entry == null || entry.IsVirtual || ViewModel.IsArchiveView)
            return;

        _ = LoadCompleteMenuAsync(menu, entry, requestVersion);
    }

    private async System.Threading.Tasks.Task LoadCompleteMenuAsync(
        ContextMenu menu,
        FileSystemEntry? entry,
        int requestVersion)
    {
        try
        {
            var viewModel = ViewModel;
            if (viewModel == null || requestVersion != _menuRequestVersion || !ReferenceEquals(_openMenu, menu)) return;

            var completeActions = entry == null
                ? await viewModel.LoadCompleteBackgroundContextMenuAsync()
                : await viewModel.LoadCompleteFileContextMenuAsync(entry, preserveGitMenu: true);
            if (requestVersion != _menuRequestVersion || !ReferenceEquals(_openMenu, menu) || ViewModel == null)
                return;

            // Rebuilding the entire menu while a nested list is open would cancel its
            // discovery and replace the item underneath the pointer or keyboard focus.
            while (_asyncSubmenus.Any(item => item.IsSubMenuOpen))
            {
                await Task.Delay(150);
                if (requestVersion != _menuRequestVersion || !ReferenceEquals(_openMenu, menu)) return;
            }

            // Keep the quick actions and unchanged menu trees (including loaded icons
            // and keyboard focus). Only dynamic groups need new controls.
            MergeCompleteMenu(menu, completeActions, requestVersion);
            viewModel.ContextMenuActions = new ObservableCollection<ContextMenuAction>(completeActions);
        }
        catch
        {
            // Keep the already-open lightweight menu if dynamic menu loading fails.
        }
    }

    private void MergeCompleteMenu(ContextMenu menu, IReadOnlyList<ContextMenuAction> actions, int requestVersion)
    {
        var existing = menu.Items.OfType<MenuItem>().Where(item => item.Tag is ContextMenuAction).ToList();
        var prefixCount = menu.Items.FirstOrDefault() is MenuItem { Tag: null } ? 2 : 0;
        var separators = new Queue<Separator>(menu.Items.Skip(prefixCount).OfType<Separator>());
        var desired = menu.Items.Cast<Control>().Take(prefixCount).ToList();
        if (prefixCount > 0)
            foreach (var button in desired[0].GetVisualDescendants().OfType<Button>())
                if (button.Tag is ContextMenuAction previous
                    && actions.FirstOrDefault(next => next.IsQuickAction && next.Label == previous.Label) is { } next)
                {
                    button.Tag = next;
                    button.IsEnabled = next.IsEnabled;
                }
        foreach (var action in actions.Where(action => !action.IsQuickAction))
        {
            if (action.IsSeparator)
            {
                if (desired.Count > prefixCount && desired[^1] is not Separator)
                    desired.Add(separators.Count > 0 ? separators.Dequeue() : new Separator());
                continue;
            }
            var old = existing.FirstOrDefault(item => item.Tag is ContextMenuAction previous && SameMenuPresentation(previous, action));
            if (old != null)
            {
                existing.Remove(old);
                RefreshMenuActions(old, action);
                desired.Add(old);
            }
            else desired.Add(CreateMenuEntry(action, menu, requestVersion));
        }
        if (desired.Count > prefixCount && desired[^1] is Separator) desired.RemoveAt(desired.Count - 1);
        foreach (var item in menu.Items.OfType<Control>().Where(item => !desired.Contains(item)).ToArray())
        {
            foreach (var submenu in item.GetLogicalDescendants().OfType<MenuItem>().Concat(item is MenuItem parent ? [parent] : []))
            {
                _asyncSubmenus.Remove(submenu);
                if (_menuLoads.Remove(submenu, out var cancellation)) { cancellation.Cancel(); cancellation.Dispose(); }
            }
            menu.Items.Remove(item);
        }
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < menu.Items.Count && ReferenceEquals(menu.Items[i], desired[i])) continue;
            menu.Items.Remove(desired[i]);
            menu.Items.Insert(i, desired[i]);
        }
    }

    private static void RefreshMenuActions(MenuItem item, ContextMenuAction action)
    {
        item.Tag = action;
        if (action.SubItems == null || action.LoadSubItemsAsync != null || action.TagTreePaths != null) return;
        foreach (var child in item.Items.OfType<MenuItem>())
            if (child.Tag is ContextMenuAction previous
                && action.SubItems.FirstOrDefault(next => SameMenuPresentation(previous, next)) is { } next)
                RefreshMenuActions(child, next);
    }

    private static Control CreateMenuActionIcon(string iconSvg, string? iconColor, bool isQuickAction)
    {
        if (iconColor == null && Assets.MenuTwoToneIcons.TryGet(iconSvg, out var twoTone))
        {
            var size = isQuickAction ? 17 : 16;
            var fluent = new FluentIcon
            {
                Data = twoTone.Primary,
                AccentData = twoTone.Accent,
                Width = size,
                Height = size,
                [!FluentIcon.AccentForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("MenuIconAccentBrush")
            };
            return fluent;
        }

        var icon = new PathIcon
        {
            Data = Geometry.Parse(iconSvg),
            Width = 14,
            Height = 14,
            Margin = isQuickAction ? default : new Thickness(1)
        };
        if (iconColor != null)
            icon.Foreground = Brush.Parse(iconColor);
        return icon;
    }

    private static bool SameMenuPresentation(ContextMenuAction a, ContextMenuAction b)
        => a.Label == b.Label && a.Tag == b.Tag && a.IsSeparator == b.IsSeparator
            && a.IsEnabled == b.IsEnabled && a.ToolTip == b.ToolTip
            && a.IconSvg == b.IconSvg && a.IconColor == b.IconColor && ReferenceEquals(a.IconImage, b.IconImage)
            && a.IconBase64 == b.IconBase64 && (a.LoadIconBase64Async == null) == (b.LoadIconBase64Async == null)
            && (a.LoadIconGroupAsync == null) == (b.LoadIconGroupAsync == null)
            && a.ShortcutId == b.ShortcutId && a.ShortcutText == b.ShortcutText && a.IsCheckable == b.IsCheckable
            && a.IsChecked == b.IsChecked && a.IsIndeterminate == b.IsIndeterminate
            && (a.Execute == null) == (b.Execute == null) && a.ReloadParentSubmenu == b.ReloadParentSubmenu
            && (a.LoadSubItemsAsync == null) == (b.LoadSubItemsAsync == null)
            && (a.TagTreePaths ?? []).SequenceEqual(b.TagTreePaths ?? [])
            && (a.SubItems?.Count ?? 0) == (b.SubItems?.Count ?? 0)
            && (a.SubItems == null || a.SubItems.Zip(b.SubItems ?? []).All(pair => SameMenuPresentation(pair.First, pair.Second)));

    private async System.Threading.Tasks.Task ExecuteMenuActionAsync(ContextMenuAction action)
    {
        try
        {
            if (action.Execute != null)
                await action.Execute();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (TopLevel.GetTopLevel(this) is Window window)
                AppToast.ShowError(window, FileOperationErrors.FormatUserMessage(ex));
        }
        finally
        {
            DismissContextMenu();
        }
    }

    private void OnContextMenuKeyDown(object? sender, KeyEventArgs e)
    {
        TryHandleFileShortcut(e);
    }

    public void DismissContextMenu()
    {
        _menuRequestVersion++;
        var hadMenu = _openMenu != null;
        CloseCurrentMenu();
        ViewModel?.CloseContextMenu();
        _rightPressedEntry = null;
        _rightPressedAnchor = null;
        if (hadMenu) RequestFileListFocus();
    }

    public bool TryDismissContextMenu()
    {
        if (_openMenu == null && ViewModel?.IsContextMenuVisible != true)
            return false;
        DismissContextMenu();
        return true;
    }

    private void CloseCurrentMenu()
    {
        CancelMenuLoads();
        _asyncSubmenus.Clear();
        var menu = _openMenu;
        _openMenu = null;
        if (menu != null)
        {
            menu.Closing -= OnContextMenuClosing;
            menu.Close();
        }
        DisposeOwnedMenuBitmaps();
    }

    private void OnContextMenuClosing(object? sender, CancelEventArgs e)
    {
        if (sender is not ContextMenu menu || !ReferenceEquals(menu, _openMenu)) return;
        _menuRequestVersion++;
        CancelMenuLoads();
        _asyncSubmenus.Clear();
        _openMenu = null;
        menu.Closing -= OnContextMenuClosing;
        DisposeOwnedMenuBitmaps();
        ViewModel?.CloseContextMenu();
        _rightPressedEntry = null;
        RequestFileListFocus();
    }

    private void DisposeOwnedMenuBitmaps()
    {
        foreach (var bitmap in _menuOwnedBitmaps)
            bitmap.Dispose();
        _menuOwnedBitmaps.Clear();
    }

    private void OnDismissClick(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsLeftButtonPressed)
        {
            _rightPressedEntry = null;
            _rightPressedAnchor = null;
            DismissContextMenu();
            return;
        }

        if (!point.Properties.IsRightButtonPressed || ViewModel == null)
            return;

        ViewModel.NotifyTransientInteractionStarted();
        var sourceVisual = e.Source as Visual;
        if (IsColumnViewVisible)
        {
            if (IsWithinVisual(sourceVisual, ColumnHost))
            {
                DismissContextMenu();
                return;
            }
            if (e.Source?.GetType().FullName == "Avalonia.Controls.Primitives.LightDismissOverlayLayer"
                && _columnsView?.HitTestColumn(e) is { ColumnIndex: >= 0 } hit)
            {
                DismissContextMenu();
                _rightPressedEntry = hit.Entry;
                _rightPressedAnchor = hit.List;
                if (hit.Entry != null)
                {
                    if (!ViewModel.IsEntrySelected(hit.Entry) || ViewModel.ActiveColumnIndex != hit.ColumnIndex)
                        ViewModel.SelectSingleColumnEntry(hit.ColumnIndex, hit.Entry);
                }
                else
                {
                    ViewModel.FocusColumn(hit.ColumnIndex, trimRight: false, clearSelection: true);
                }
                _columnsView.RefreshVisuals();
                e.Handled = true;
                return;
            }
            return;
        }
        var entry = IsGalleryVisible ? GalleryItemFromSource(e.Source) : EntryAtPointer(e);
        if (IsGalleryVisible && entry == null) return;
        if (FastListActive && entry != null) _fastFocusedPath = entry.FullPath;
        if (entry == null && !IsWithinVisual(sourceVisual, FileScroll))
            return;
        DismissContextMenu();
        _rightPressedEntry = entry;
        _rightPressedAnchor = IsGalleryVisible ? GalleryStrip : entry == null ? FileScroll : FastList;
        if (entry != null && !ViewModel.IsEntrySelected(entry))
        {
            ViewModel.SelectEntryForContextMenu(entry);
            QueueSelectionSynchronization();
        }
        if (entry == null)
        {
            ViewModel.ClearSelection();
        }

        e.Handled = true;
    }

    private static bool IsWithinVisual(Visual? visual, Visual ancestor)
    {
        for (; visual != null; visual = visual.GetVisualParent())
            if (ReferenceEquals(visual, ancestor))
                return true;
        return false;
    }

    private void HandleEntryPointerPressed(Control control, FileSystemEntry entry, PointerPressedEventArgs e)
    {
        if (ViewModel == null) return;

        FastList.Focus();
        var point = e.GetCurrentPoint(control);

        if (point.Properties.IsRightButtonPressed)
        {
            CancelSlowRename();
            DismissContextMenu();
            ViewModel.NotifyTransientInteractionStarted();
            _rightPressedEntry = entry;
            _rightPressedAnchor = control;
            if (!ViewModel.IsEntrySelected(entry))
                ViewModel.SelectEntryForContextMenu(entry);
            QueueSelectionSynchronization();
            e.Handled = true;
            return;
        }

        if (point.Properties.IsLeftButtonPressed)
        {
            _rightPressedEntry = null;
            _rightPressedAnchor = null;
            CancelSlowRename();
            DismissContextMenu();
            var modifiers = e.KeyModifiers;
            var hasCommandModifier = modifiers.HasFlag(KeyModifiers.Meta) || modifiers.HasFlag(KeyModifiers.Control);
            var hasShiftModifier = modifiers.HasFlag(KeyModifiers.Shift);
            var wasAlreadySingleSelected = !hasCommandModifier && !hasShiftModifier
                                           && ViewModel.SelectedEntries.Count == 1
                                           && ViewModel.IsEntrySelected(entry);
            var suppressSlowRename = wasAlreadySingleSelected && ConsumeImmediateSlowRenameSuppression(entry);
            var preserveMultiSelectionForDrag = !hasCommandModifier && !hasShiftModifier
                                                && ViewModel.SelectedEntries.Count > 1
                                                && ViewModel.IsEntrySelected(entry);
            if (!preserveMultiSelectionForDrag)
                ViewModel.SelectEntry(entry, hasCommandModifier, hasShiftModifier);
            QueueSelectionSynchronization();
            ResetDragState();
            _dragStartPoint = e.GetPosition(this);
            _dragStartEntry = entry;
            _dragPointerEvent = e;
            _dragStartPreviewBitmap = GetVisibleEntryBitmap(control, entry);
            _dragStorageItemsTask = null;
            _dragStarted = false;
            _collapseSelectionOnRelease = preserveMultiSelectionForDrag;
            _pressedEntry = entry;
            _dragCaptureControl = control;
            control.PointerCaptureLost += OnItemPointerCaptureLost;
            e.Pointer.Capture(control);
            if (!ViewModel.IsBrowseOnly && wasAlreadySingleSelected && !suppressSlowRename && !entry.IsVirtual && !ViewModel.IsArchiveView)
                _ = ScheduleSlowRenameAsync(entry);
            e.Handled = true;
        }
    }

    private async System.Threading.Tasks.Task ScheduleSlowRenameAsync(FileSystemEntry entry)
    {
        var cts = new CancellationTokenSource();
        _renameDelayCts = cts;
        try
        {
            await System.Threading.Tasks.Task.Delay(400, cts.Token);
            if (!cts.IsCancellationRequested && !_dragStarted && ViewModel?.SelectedEntries.Count == 1
                && ViewModel.IsEntrySelected(entry))
                ViewModel.RequestRename(entry);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_renameDelayCts, cts))
                _renameDelayCts = null;
            cts.Dispose();
        }
    }

    private void CancelSlowRename()
    {
        _renameDelayCts?.Cancel();
        _renameDelayCts = null;
    }

    private async void OnItemPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragStarted || _dragStartPoint == null || _dragStartEntry == null
            || _dragPointerEvent == null || ViewModel == null)
            return;
        // Capture owns this press until release/capture loss. Captured macOS moves
        // can omit the button mask, just like the marquee gesture below.
        var current = e.GetPosition(this);
        var start = _dragStartPoint.Value;
        if (Math.Abs(current.X - start.X) < 5 && Math.Abs(current.Y - start.Y) < 5)
            return;

        // A drag gesture must cancel slow rename even while fallback data is pending.
        CancelSlowRename();
        _collapseSelectionOnRelease = false;
        var representativeEntry = _dragStartEntry;
        var dragPaths = GetLocalDragPaths(ViewModel.SelectedEntries.Count > 0
            ? ViewModel.SelectedEntries : [representativeEntry]);
        if (dragPaths.Length == 0)
        {
            ResetDragState();
            return;
        }

        try
        {
            // AppKit only needs file URLs. Do not resolve storage items or touch the
            // file system before handing it the current mouse-drag event.
            if (_dragStorageItemsTask == null && OperatingSystem.IsMacOS()
                && TopLevel.GetTopLevel(this) is { } topLevel)
            {
                using var nativePreview = CreateDragPreviewBitmap(representativeEntry, dragPaths.Length, _dragStartPreviewBitmap);
                _dragStarted = true;
                // Release Avalonia capture before AppKit takes ownership of the gesture.
                e.Pointer.Capture(null);
                if (MacExplorer.Platforms.MacOS.MacNativeFileDrag.TryBeginFileDrag(
                    topLevel, e.GetPosition(topLevel), dragPaths, nativePreview,
                    AllowedDragEffects, OnNativeDragSession))
                {
                    ResetDragState();
                    return;
                }
                _dragStarted = false;
                e.Pointer.Capture(_dragCaptureControl);
            }
#if WINDOWS
            if (_dragStorageItemsTask == null && OperatingSystem.IsWindows()
                && TopLevel.GetTopLevel(this) is { } winTopLevel)
            {
                var dragEntries = ViewModel.SelectedEntries.Count > 0
                    ? ViewModel.SelectedEntries : (IReadOnlyList<FileSystemEntry>)[representativeEntry];
                var previewItems = CollectDragPreviewItems(_dragCaptureControl, representativeEntry, dragEntries, _dragStartPreviewBitmap);
                var isDark = ActualThemeVariant == ThemeVariant.Dark;
                using var nativePreview = CreateWindowsDragPreviewBitmap(
                    representativeEntry, dragPaths.Length, previewItems, winTopLevel.RenderScaling, isDark);
                _dragStarted = true;
                // Release Avalonia capture before Win32 DoDragDrop takes ownership of the gesture.
                e.Pointer.Capture(null);
                if (MacExplorer.Platforms.Windows.Native.WindowsNativeFileDrag.TryBeginFileDrag(
                    winTopLevel, dragPaths, nativePreview, AllowedDragEffects, OnNativeDragSession))
                {
                    ResetDragState();
                    return;
                }
                _dragStarted = false;
                e.Pointer.Capture(_dragCaptureControl);
            }
#endif

            var storageItemsTask = _dragStorageItemsTask ??= StartDragStorageItemsResolution();
            if (storageItemsTask == null)
            {
                ResetDragState();
                return;
            }
            // The portable fallback must also start inside a pointer callback.
            // Capture keeps delivering movement outside the original item bounds.
            if (!storageItemsTask.IsCompleted) return;
            var storageItems = storageItemsTask.GetAwaiter().GetResult();
            if (storageItems.Count == 0)
            {
                ResetDragState();
                return;
            }

            _dragStarted = true;
            using var preview = CreateDragPreviewBitmap(representativeEntry, storageItems.Count, _dragStartPreviewBitmap);
            using var data = CreateDragData(storageItems, preview);
            _dragStorageItemsTask = null; // DataTransfer now owns the storage items.
            var fallbackEffect = DragDropEffects.None;
            DragSessionChanged?.Invoke(new(FileDragPhase.Started, default, DragDropEffects.None));
            try
            {
                fallbackEffect = await DragDrop.DoDragDropAsync(_dragPointerEvent, data, AllowedDragEffects);
            }
            finally
            {
                DragSessionChanged?.Invoke(new(FileDragPhase.Ended, default, fallbackEffect));
                ResetDragState();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"File drag failed: {ex}");
            if (ViewModel != null) ViewModel.StatusText = MacExplorer.Services.Impl.LocalizationText.Get("拖动失败: {0}", ex.Message);
            ResetDragState();
        }
    }

    internal bool CanBeginBackgroundFileDragAt(Control hitControl, Point localPoint)
    {
        if (ViewModel == null || _renameEditor != null || HasOpenHeaderPopup || _openMenu?.IsOpen == true)
            return false;

        if (ReferenceEquals(hitControl, FastList))
        {
            if (!FastListActive)
                return false;
            if (ViewModel.ViewMode == ViewMode.Tree && FastList.TreeDisclosureIndexAt(localPoint) >= 0)
                return false;
            return FastList.EntryAt(localPoint, contentOnly: FastList.IsGrid) is { } entry
                && CanDragEntryLocally(entry);
        }

        if (hitControl is MacExplorer.Controls.FastColumnList columnList && IsColumnViewVisible)
        {
            return columnList.EntryAt(localPoint) is { } entry
                && CanDragEntryLocally(entry);
        }

        return false;
    }

    private bool CanDragEntryLocally(FileSystemEntry entry)
    {
        if (ViewModel == null)
            return false;
        if (GetLocalDragPaths([entry]).Length > 0)
            return true;
        return ViewModel.SelectedEntries.Count > 1
            && ViewModel.IsEntrySelected(entry)
            && GetLocalDragPaths(ViewModel.SelectedEntries).Length > 0;
    }

    internal static string[] GetLocalDragPaths(IEnumerable<FileSystemEntry> entries)
        => entries.Where(entry => !entry.IsVirtual && Path.IsPathFullyQualified(entry.FullPath)
                                  && !VirtualPath.IsRemotePath(entry.FullPath))
            .Select(entry => entry.IsDirectory && !Path.EndsInDirectorySeparator(entry.FullPath)
                ? entry.FullPath + Path.DirectorySeparatorChar : entry.FullPath)
            .Distinct(StringComparer.Ordinal).ToArray();

    private void OnItemPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_dragStarted) return;
        CancelSlowRename();
        ResetDragState();
    }

    private Task<IReadOnlyList<IStorageItem>>? StartDragStorageItemsResolution()
    {
        if (ViewModel == null || _dragStartEntry == null)
            return null;

        var paths = ViewModel.SelectedEntries.Count > 0
            ? ViewModel.SelectedEntries.Select(selected => selected.FullPath).ToArray()
            : [_dragStartEntry.FullPath];
        var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
        return storageProvider == null
            ? null
            : ResolveStorageItemsAsync(storageProvider, paths);
    }

    private static DataTransfer CreateDragData(IReadOnlyList<IStorageItem> storageItems, Bitmap? preview)
    {
        var data = new DataTransfer();
        for (var index = 0; index < storageItems.Count; index++)
        {
            var item = new DataTransferItem();
            item.SetFile(storageItems[index]);
            if (index == 0 && preview != null && !OperatingSystem.IsWindows()) item.SetBitmap(preview);
            data.Add(item);
        }
        return data;
    }

    private static Bitmap? GetVisibleEntryBitmap(Control? control, FileSystemEntry entry) => control switch
    {
        MacExplorer.Controls.FastFileList fast => fast.GetEntryBitmap(entry),
        MacExplorer.Controls.FastColumnList col => col.GetEntryBitmap(entry),
        _ => null
    };

    private static (FileSystemEntry Entry, Bitmap? Icon)[] CollectDragPreviewItems(
        Control? control,
        FileSystemEntry representativeEntry,
        IReadOnlyList<FileSystemEntry> entries,
        Bitmap? representativeBitmap)
    {
        var items = new List<(FileSystemEntry Entry, Bitmap? Icon)>(3)
        {
            (representativeEntry, representativeBitmap ?? GetVisibleEntryBitmap(control, representativeEntry))
        };
        for (var i = 0; i < entries.Count && items.Count < 3; i++)
        {
            var candidate = entries[i];
            if (ReferenceEquals(candidate, representativeEntry)
                || string.Equals(candidate.FullPath, representativeEntry.FullPath, StringComparison.OrdinalIgnoreCase))
                continue;
            items.Add((candidate, GetVisibleEntryBitmap(control, candidate)));
        }
        return items.ToArray();
    }

    internal static void PrepareFileDrag()
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            // Exercise drawing, badge text and the native pixel bridge after the
            // window is visible, before the first pointer gesture needs them.
            using var preview = CreateDragPreviewBitmap(new FileSystemEntry { IsDirectory = true }, 2, null);
            MacExplorer.Platforms.MacOS.MacNativeFileDrag.Prepare(preview);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"File drag preparation failed: {ex.Message}");
        }
    }

    internal static Bitmap CreateDragPreviewBitmap(FileSystemEntry entry, int itemCount, Bitmap? sourceIcon)
    {
        // Render cached pixels directly. No image decoding, PNG encoding or temp files.
        var preview = new RenderTargetBitmap(new PixelSize(96, 96), new Vector(96, 96));
        try
        {
            using var drawing = preview.CreateDrawingContext();
            if (sourceIcon != null)
            {
                var size = sourceIcon.PixelSize.ToSize(1);
                var scale = Math.Min(68 / size.Width, 68 / size.Height);
                var destination = new Rect(48 - size.Width * scale / 2, 44 - size.Height * scale / 2,
                    size.Width * scale, size.Height * scale);
                drawing.DrawImage(sourceIcon, new Rect(size), destination);
            }
            else
            {
                // The existing Fluent geometry is available even before thumbnails load.
                var geometry = Geometry.Parse(entry.IsDirectory ? Assets.Icons.Folder : Assets.Icons.File);
                using var transform = drawing.PushTransform(Matrix.CreateScale(68d / 24, 68d / 24)
                    * Matrix.CreateTranslation(14, 10));
                drawing.DrawGeometry(Brushes.DodgerBlue, null, geometry);
            }
            if (itemCount > 1)
            {
                var badge = new Rect(56, 54, 32, 28);
                drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(0, 122, 255)), null, badge, 14, 14);
                var label = itemCount > 99 ? "99+" : itemCount.ToString();
                var text = new FormattedText(label, System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, new Typeface((FontFamily)Application.Current!.FindResource("FontFamilyUi")!, FontStyle.Normal, FontWeight.Bold),
                    label.Length > 2 ? 12 : 15, Brushes.White);
                drawing.DrawText(text, new Point(badge.Center.X - text.Width / 2, badge.Center.Y - text.Height / 2));
            }
            return preview;
        }
        catch
        {
            preview.Dispose();
            throw;
        }
    }

    internal static Bitmap CreateWindowsDragPreviewBitmap(
        FileSystemEntry entry,
        int itemCount,
        IReadOnlyList<(FileSystemEntry Entry, Bitmap? Icon)> sourceItems,
        double renderScaling = 1.0,
        bool isDarkTheme = false)
    {
        var scale = Math.Clamp(double.IsFinite(renderScaling) && renderScaling > 0 ? renderScaling : 1.0, 1.0, 3.0);
        const double logicalSize = 112.0;
        var pixelDim = Math.Max(64, (int)Math.Round(logicalSize * scale));
        var dpi = 96.0 * scale;
        var preview = new RenderTargetBitmap(new PixelSize(pixelDim, pixelDim), new Vector(dpi, dpi));
        try
        {
            using var drawing = preview.CreateDrawingContext();
            var cardRect = new Rect(22, 24, 68, 68);
            var cardFill = isDarkTheme
                ? new SolidColorBrush(Color.FromArgb(220, 44, 46, 52))
                : new SolidColorBrush(Color.FromArgb(232, 252, 253, 255));
            var cardStroke = isDarkTheme
                ? new Pen(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 1.0)
                : new Pen(new SolidColorBrush(Color.FromArgb(56, 15, 23, 42)), 1.0);
            var shadowFill = new SolidColorBrush(Color.FromArgb(isDarkTheme ? (byte)64 : (byte)36, 0, 0, 0));

            void DrawLayer(FileSystemEntry layerEntry, Bitmap? icon, double offsetX, double offsetY, double angleDeg, double opacity, bool drawCardBacking)
            {
                using var op = drawing.PushOpacity(opacity);
                var center = new Point(cardRect.Center.X + offsetX, cardRect.Center.Y + offsetY);
                var radians = angleDeg * Math.PI / 180.0;
                var matrix = Matrix.CreateTranslation(-cardRect.Center.X, -cardRect.Center.Y)
                    * Matrix.CreateRotation(radians)
                    * Matrix.CreateTranslation(center.X, center.Y);
                using var xform = drawing.PushTransform(matrix);

                if (drawCardBacking)
                {
                    drawing.DrawRectangle(shadowFill, null, cardRect.Translate(new Vector(0, 3)).Inflate(1), 15, 15);
                    drawing.DrawRectangle(cardFill, cardStroke, cardRect, 14, 14);
                }

                if (icon != null)
                {
                    var srcSize = icon.PixelSize.ToSize(1);
                    if (srcSize.Width > 0 && srcSize.Height > 0)
                    {
                        var maxDim = drawCardBacking ? 52.0 : 64.0;
                        var fit = Math.Min(maxDim / srcSize.Width, maxDim / srcSize.Height);
                        var w = srcSize.Width * fit;
                        var h = srcSize.Height * fit;
                        var dest = new Rect(cardRect.Center.X - w / 2, cardRect.Center.Y - h / 2, w, h);
                        if (!drawCardBacking)
                            drawing.DrawRectangle(shadowFill, null, dest.Translate(new Vector(0, 2.5)).Deflate(4), 10, 10);
                        drawing.DrawImage(icon, new Rect(srcSize), dest);
                    }
                }
                else
                {
                    var geometry = Geometry.Parse(layerEntry.IsDirectory ? Assets.Icons.Folder : Assets.Icons.File);
                    var iconSize = drawCardBacking ? 46.0 : 58.0;
                    var geoMatrix = Matrix.CreateScale(iconSize / 24.0, iconSize / 24.0)
                        * Matrix.CreateTranslation(cardRect.Center.X - iconSize / 2, cardRect.Center.Y - iconSize / 2);
                    using var geoXform = drawing.PushTransform(geoMatrix);
                    drawing.DrawGeometry(
                        layerEntry.IsDirectory ? new SolidColorBrush(Color.FromRgb(245, 194, 66)) : Brushes.DodgerBlue,
                        null, geometry);
                }
            }

            if (itemCount >= 3)
            {
                var back = sourceItems.Count > 2 ? sourceItems[2] : (entry, null);
                DrawLayer(back.Entry, back.Icon, -9, -5, -9.0, 0.78, drawCardBacking: true);
            }
            if (itemCount >= 2)
            {
                var mid = sourceItems.Count > 1 ? sourceItems[1] : (entry, null);
                DrawLayer(mid.Entry, mid.Icon, 9, -4, 8.0, 0.90, drawCardBacking: true);
            }

            var front = sourceItems.Count > 0 ? sourceItems[0] : (entry, null);
            DrawLayer(front.Entry, front.Icon, 0, 0, 0, 1.0, drawCardBacking: itemCount > 1);

            if (itemCount > 1)
            {
                var label = itemCount > 99 ? "99+" : itemCount.ToString();
                var fontFamily = Application.Current?.TryFindResource("FontFamilyUi", out var fontRes) == true
                    && fontRes is FontFamily ff ? ff : FontFamily.Default;
                var text = new FormattedText(label, System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, new Typeface(fontFamily, FontStyle.Normal, FontWeight.Bold),
                    label.Length > 2 ? 11.5 : 13.0, Brushes.White);
                var pillW = Math.Max(26.0, text.Width + 14.0);
                const double pillH = 24.0;
                var badge = new Rect(cardRect.Right - pillW * 0.52, cardRect.Top - pillH * 0.45, pillW, pillH);
                var badgeShadow = new SolidColorBrush(Color.FromArgb(52, 0, 0, 0));
                drawing.DrawRectangle(badgeShadow, null, badge.Translate(new Vector(0, 1.5)), pillH / 2, pillH / 2);
                drawing.DrawRectangle(
                    new SolidColorBrush(Color.FromRgb(0, 122, 255)),
                    new Pen(Brushes.White, 1.8),
                    badge, pillH / 2, pillH / 2);
                drawing.DrawText(text, new Point(badge.Center.X - text.Width / 2, badge.Center.Y - text.Height / 2));
            }

            return preview;
        }
        catch
        {
            preview.Dispose();
            throw;
        }
    }

    private static async Task<IReadOnlyList<IStorageItem>> ResolveStorageItemsAsync(
        IStorageProvider storageProvider,
        IEnumerable<string> paths)
    {
        var result = new List<IStorageItem>();
        foreach (var path in paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.Ordinal))
        {
            try
            {
                var uri = new Uri(path, UriKind.Absolute);
                IStorageItem? storageItem = Directory.Exists(path)
                    ? await storageProvider.TryGetFolderFromPathAsync(uri)
                    : await storageProvider.TryGetFileFromPathAsync(uri);
                if (storageItem != null)
                    result.Add(storageItem);
            }
            catch
            {
            }
        }
        return result;
    }

    private static async Task DisposeStorageItemsWhenReadyAsync(Task<IReadOnlyList<IStorageItem>> task)
    {
        try
        {
            foreach (var storageItem in await task)
                storageItem.Dispose();
        }
        catch
        {
        }
    }

    private void OnItemPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // The native drag session receives the same mouse-up event. Keep its source data
        // alive until DoDragDropAsync completes instead of resetting it here.
        if (_dragStarted)
            return;

        if (_collapseSelectionOnRelease && !_dragStarted && _pressedEntry != null && ViewModel != null)
        {
            ViewModel.SelectEntry(_pressedEntry);
            QueueSelectionSynchronization();
        }
        ResetDragState();
    }

    private async void OnGlobalPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_rightPressedAnchor == null)
            return;

        var contextAnchor = _rightPressedAnchor;
        var entry = _rightPressedEntry;
        _rightPressedAnchor = null;
        _rightPressedEntry = null;
        e.Handled = true;
        ResetDragState();
        await ShowMenuAsync(contextAnchor, entry);
    }

    private void ResetDragState()
    {
        var pendingStorageItems = _dragStorageItemsTask;
        var pointer = _dragPointerEvent?.Pointer;
        var capturedControl = _dragCaptureControl;
        _dragCaptureControl = null;
        _dragStartPoint = null;
        _dragStartEntry = null;
        _dragPointerEvent = null;
        _dragStorageItemsTask = null;
        _dragStartPreviewBitmap = null;
        _dragStarted = false;
        _collapseSelectionOnRelease = false;
        _pressedEntry = null;
        if (capturedControl != null)
        {
            capturedControl.PointerCaptureLost -= OnItemPointerCaptureLost;
            if (ReferenceEquals(pointer?.Captured, capturedControl)) pointer.Capture(null);
        }
        if (pendingStorageItems != null)
            _ = DisposeStorageItemsWhenReadyAsync(pendingStorageItems);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (ViewModel?.IsBrowseOnly == true) { e.DragEffects = DragDropEffects.None; e.Handled = true; return; }
        var incomingContent = Platforms.MacOS.MacNativeFileDrop.HasIncomingContent;
        var paths = !incomingContent || ViewModel?.IsArchiveView == true ? GetDroppedPaths(e.DataTransfer) : [];
        if ((!incomingContent && paths.Length == 0) || ViewModel == null || ViewModel.IsHomePage)
        {
            ClearDragOverVisual();
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var (columnFolderTarget, columnTargetDir) = IsColumnViewVisible ? ResolveColumnDropTarget(e) : (null, null);
        var target = IsColumnViewVisible ? columnFolderTarget : FindDropTarget(e);
        if (ViewModel.IsArchiveView)
        {
            var canAdd = paths.Length > 0 && paths.All(Path.IsPathFullyQualified)
                && ViewModel.TryGetZipDestination(target, out _, out _)
                && (!FastListActive || !FastList.IsLoading);
            e.DragEffects = canAdd ? e.DragEffects & DragDropEffects.Copy : DragDropEffects.None;
            if (e.DragEffects != DragDropEffects.None && FastListActive) FastList.DropTargetPath = target?.FullPath;
            else ClearDragOverVisual();
            e.Handled = true;
            return;
        }
        if (target == null && ViewModel?.IsTagView == true)
        {
            _dragOverTargetEntry = null;
            ClearDragOverVisual();
            e.DragEffects = !incomingContent && paths.All(Services.Impl.FileTagService.IsSupportedPath) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            return;
        }
        _dragOverTargetEntry = target;
        var targetDirectory = target?.FullPath ?? (IsColumnViewVisible ? columnTargetDir : ViewModel?.CurrentPath);
        var effect = string.IsNullOrWhiteSpace(targetDirectory)
            || ViewModel?.IsDirectoryLoading == true || FastListActive && FastList.IsLoading
            || ViewModel?.IsRemoteLocationDisconnected == true
            || target?.IsWritable == false
            // Keep drag-over free of file-system I/O (network mounts can block).
            // Existence is checked once, at the final drop position.
            || !VirtualPath.IsRemotePath(targetDirectory) && !Path.IsPathFullyQualified(targetDirectory)
            ? DragDropEffects.None : incomingContent
                ? GetIncomingContentEffect(targetDirectory, e.DragEffects) : FileDropPolicy.GetEffect(paths, targetDirectory, e.DragEffects);
        if (effect == DragDropEffects.None)
        {
            ClearDragOverVisual();
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (IsColumnViewVisible) UpdateColumnDropVisual(target);
        else if (FastListActive) FastList.DropTargetPath = target?.FullPath;

        e.DragEffects = effect;
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        _dragOverTargetEntry = null;
        ClearDragOverVisual();
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel?.IsBrowseOnly == true) { e.DragEffects = DragDropEffects.None; e.Handled = true; return; }
        var allowedEffects = e.DragEffects;
        // Re-hit-test the release position. A previously hovered folder must not
        // receive files after the pointer has moved onto blank space or another tab.
        var (columnFolderTarget, columnTargetDir) = IsColumnViewVisible ? ResolveColumnDropTarget(e) : (null, null);
        var target = IsColumnViewVisible ? columnFolderTarget : FindDropTarget(e);
        var fallbackDirectory = IsColumnViewVisible ? (columnTargetDir ?? ViewModel?.ActiveOperationDirectory) : ViewModel?.CurrentPath;
        _dragOverTargetEntry = null;
        ClearDragOverVisual();
        var viewModel = ViewModel;
        if (viewModel == null) return;
        e.Handled = true;
        e.DragEffects = DragDropEffects.None;
        if (viewModel.IsHomePage || viewModel.IsRemoteLocationDisconnected) return;
        try
        {
            if (viewModel.IsArchiveView)
            {
                if ((allowedEffects & DragDropEffects.Copy) == 0 || FastListActive && FastList.IsLoading
                    || !viewModel.TryGetZipDestination(target, out var path, out var directory)) return;
                using var access = Platforms.MacOS.MacNativeFileDrop.AcquireAccess();
                var dropped = GetDroppedPaths(e.DataTransfer);
                if (dropped.Length == 0 || !dropped.All(Path.IsPathFullyQualified)) return;
                e.DragEffects = DragDropEffects.Copy;
                await viewModel.AddFilesToZipAsync(path, directory, dropped);
                return;
            }
            // File promises must be called in synchronously while AppKit's drop
            // pasteboard is current, before any await or file lookup.
            if (Platforms.MacOS.MacNativeFileDrop.HasIncomingContent)
            {
                var directory = target?.FullPath ?? fallbackDirectory ?? viewModel.CurrentPath;
                if (target == null && viewModel.IsTagView
                    || viewModel.IsDirectoryLoading || FastListActive && FastList.IsLoading
                    || target?.IsWritable == false || GetIncomingContentEffect(directory, allowedEffects) == DragDropEffects.None
                    || !Directory.Exists(directory)) return;
                if (TopLevel.GetTopLevel(this) is Window window
                    && Platforms.MacOS.MacNativeFileDrop.Receive(window, directory))
                    e.DragEffects = DragDropEffects.Copy;
                return;
            }
            using var sourceAccess = Platforms.MacOS.MacNativeFileDrop.AcquireAccess();
            var paths = GetDroppedPaths(e.DataTransfer);
            if (paths.Length == 0) return;

            if (target == null && viewModel.CurrentTag is { } tag)
            {
                if (!paths.All(Services.Impl.FileTagService.IsSupportedPath)) return;
                e.DragEffects = DragDropEffects.Copy;
                await viewModel.SetFileTagAsync(paths, tag, true);
                return;
            }
            if (viewModel.IsDirectoryLoading || FastListActive && FastList.IsLoading) return;
            var targetDirectory = target?.FullPath ?? fallbackDirectory ?? viewModel.CurrentPath;
            if (target?.IsWritable == false || !VirtualPath.IsRemotePath(targetDirectory) && !Directory.Exists(targetDirectory)) return;
            var effect = FileDropPolicy.GetEffect(paths, targetDirectory, allowedEffects);
            if (effect == DragDropEffects.None) return;
            if (effect == DragDropEffects.Move)
                paths = paths.Where(path => !FileDropPolicy.IsSameDestination(path, targetDirectory)).ToArray();

            var authorization = Platforms.MacOS.MacNativeFileDrop.AuthorizeSourcesAsync(TopLevel.GetTopLevel(this) as Window, paths);
            if (!authorization.IsCompleted) e.DragEffects = allowedEffects & DragDropEffects.Copy;
            if (!await authorization) { e.DragEffects = DragDropEffects.None; return; }
            e.DragEffects = effect;
            if (effect == DragDropEffects.Copy)
            {
                var bridge = App.Services.GetRequiredService<IDragDropService>();
                var copied = await bridge.DropFilesAsync(
                    paths,
                    targetDirectory,
                    forceCopy: true,
                    forceMove: false);
                if (!copied) e.DragEffects = DragDropEffects.None;
                return;
            }

            var fileService = App.Services.GetRequiredService<IFileService>();
            var lookedUp = await Task.WhenAll(
                paths.Distinct(StringComparer.Ordinal).Select(fileService.GetEntryAsync));
            var sourceEntries = lookedUp.OfType<FileSystemEntry>().ToList();
            if (sourceEntries.Count == 0) return;

            var targetEntry = target ?? await fileService.GetEntryAsync(targetDirectory)
                ?? new FileSystemEntry
                {
                    FullPath = targetDirectory,
                    Name = Path.GetFileName(targetDirectory),
                    IsDirectory = true
                };

            await viewModel.MoveEntriesAsync(sourceEntries, targetEntry);
        }
        catch (Exception ex)
        {
            e.DragEffects = DragDropEffects.None;
            viewModel.StatusText = MacExplorer.Services.Impl.LocalizationText.Get("拖放失败: {0}", ex.Message);
        }
    }

    internal static DragDropEffects GetIncomingContentEffect(string directory, DragDropEffects allowedEffects)
        => Path.IsPathFullyQualified(directory) && !VirtualPath.IsRemotePath(directory)
            ? allowedEffects & DragDropEffects.Copy : DragDropEffects.None;

    private FileSystemEntry? FindDropTarget(DragEventArgs e)
    {
        var entry = IsGalleryVisible ? GalleryItemFromSource(e.Source) : FastList.EntryAt(e.GetPosition(FastList));
        return entry?.IsDirectory == true ? entry : null;
    }

    private void ClearDragOverVisual()
    {
        FastList.DropTargetPath = null;
        ClearColumnDropVisual();
    }

    internal static string[] GetDroppedPaths(IDataTransfer data)
    {
        var paths = data.TryGetFiles()?
            .Select(item => Path.TrimEndingDirectorySeparator(item.Path.LocalPath))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray() ?? [];
        return paths.Length > 0 ? paths : Platforms.MacOS.MacNativeFileDrop.GetIncomingPaths();
    }

    private void OnEmptyAreaPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel == null || IsGalleryVisible || IsColumnViewVisible || IsTextInputSource(e.Source)) return;
        var wasRenaming = _renameEditor != null;
        CancelSlowRename();

        var sourceVisual = e.Source as Visual;
        if (!IsWithinVisual(sourceVisual, FileScroll))
            return;
        // Scrollbar presses must reach the thumb/track before this tunnel handler
        // captures the pointer for a canvas marquee.
        if (sourceVisual is ScrollBar || sourceVisual?.FindAncestorOfType<ScrollBar>() != null)
            return;
        // Empty-state buttons (retry, clear filters, etc.) are controls, not canvas.
        if (sourceVisual is Button || sourceVisual?.FindAncestorOfType<Button>() != null)
            return;
        // List rows end at the Kind column's right edge; the remainder is
        // marquee/background canvas. Inside that extent — including the gaps
        // between cells — a secondary click is the row's context target:
        // let OnDismissClick keep the existing multi-selection instead of
        // letting this canvas handler turn it into a blank background click.
        if (e.GetCurrentPoint(FileScroll).Properties.IsRightButtonPressed
            && EntryAtPointer(e) != null)
            return;
        // List/tree rows start item gestures up to the last column; grid gaps still start a marquee.
        if (FastListActive && IsWithinVisual(sourceVisual, FastList)
            && FastList.EntryAt(e.GetPosition(FastList), contentOnly: FastList.IsGrid) != null)
            return;

        _typeAhead.Reset();
        if (FastListActive) FastList.Focus();
        else Focus();
        var point = e.GetCurrentPoint(FileScroll);
        var rowEntry = ViewModel.ViewMode is ViewMode.List or ViewMode.Tree
            ? EntryAtPointer(e)
            : null;
        if (point.Properties.IsLeftButtonPressed
            && e.ClickCount == 2
            && rowEntry is { } doubleClickedEntry)
        {
            OpenEntryFromGesture(doubleClickedEntry);
            e.Handled = true;
            return;
        }

        if (point.Properties.IsLeftButtonPressed && e.ClickCount == 2
            && e.KeyModifiers == KeyModifiers.None && EntryAtPointer(e) == null
            && !IsGroupHeaderAtPointer(e)
            && ViewModel.DoubleClickEmptyAreaGoUp && !ViewModel.IsHomePage
            && !ViewModel.IsDirectoryLoading && !(FastListActive && FastList.IsLoading)
            && !wasRenaming && !_dragStarted && !_marqueeActive)
        {
            EndMarquee(e.Pointer);
            DismissContextMenu();
            _ = ViewModel.NavigateUpAsync();
            e.Handled = true;
            return;
        }

        if (point.Properties.IsLeftButtonPressed)
        {
            _rightPressedEntry = null;
            _rightPressedAnchor = null;
            _marqueeScrollViewer = GetActiveScrollViewer();
            _marqueeCurrentViewportPoint = e.GetPosition(FileScroll);
            _marqueeStart = ViewportToContent(_marqueeCurrentViewportPoint);
            _marqueeModifiers = e.KeyModifiers;
            _marqueeClickEntry = rowEntry;
            _marqueeBaseSelection = ViewModel.SelectedEntries.ToHashSet();
            // Row whitespace can still become a click. Keep the previous selection
            // until release replaces it or movement produces the marquee selection.
            if (rowEntry == null && !HasAdditiveSelectionModifier(_marqueeModifiers))
            {
                _fastFocusedPath = FastList.KeyboardFocusPath = null;
                ViewModel.ClearSelection();
            }
            DismissContextMenu();
            // Keep the fast list under the pointer while waiting to distinguish
            // a row-whitespace click from a marquee, so its hover does not flash off.
            _marqueePointer = e.Pointer;
            e.Pointer.Capture(FastList);
            e.Handled = true;
        }
        else if (point.Properties.IsRightButtonPressed)
        {
            _marqueeClickEntry = null;
            _rightPressedEntry = null;
            _rightPressedAnchor = FileScroll;
            ViewModel.ClearSelection();
            e.Handled = true;
        }
    }

    private bool IsGroupHeaderAtPointer(PointerEventArgs e)
        => IsWithinVisual(e.Source as Visual, FastList) && FastList.IsGroupHeaderAt(e.GetPosition(FastList));

    private void OnMarqueePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_marqueeStart == null || ViewModel == null) return;
        if (FastListActive) FastList.UpdatePointerPosition(e.GetPosition(FastList));

        // The file surface captures the pointer from the left-button press.
        // On macOS, subsequent captured PointerMoved events can legitimately
        // arrive without IsLeftButtonPressed set (the native event's button mask
        // is not repeated after capture). Treating that as a release makes a
        // drag started in the Name-column whitespace look like a click. The
        // matching PointerReleased handler is the authoritative end of capture.

        _marqueeCurrentViewportPoint = e.GetPosition(FileScroll);
        var clampedViewport = ClampToFileArea(_marqueeCurrentViewportPoint);
        var current = ViewportToContent(clampedViewport);
        var start = _marqueeStart.Value;
        if (!_marqueeActive && Math.Abs(current.X - start.X) < 4 && Math.Abs(current.Y - start.Y) < 4)
            return;

        _marqueeActive = true;
        UpdateMarqueeSelection(current);
        UpdateMarqueeScrollTimer();
        e.Handled = true;
    }

    private void OnMarqueePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_marqueeStart == null) return;
        var clickEntry = !_marqueeActive ? _marqueeClickEntry : null;
        var modifiers = _marqueeModifiers;
        EndMarquee(e.Pointer);
        if (clickEntry != null && ViewModel != null)
        {
            if (FastListActive) _fastFocusedPath = clickEntry.FullPath;
            var hasCommandModifier = modifiers.HasFlag(KeyModifiers.Meta)
                                     || modifiers.HasFlag(KeyModifiers.Control);
            ViewModel.SelectEntry(clickEntry, hasCommandModifier, modifiers.HasFlag(KeyModifiers.Shift));
            QueueSelectionSynchronization();
        }
        e.Handled = true;
    }

    private void EndMarquee(IPointer pointer)
    {
        _marqueePointer = null;
        pointer.Capture(null);
        _marqueeStart = null;
        _marqueeActive = false;
        _marqueeClickEntry = null;
        _marqueeBaseSelection.Clear();
        _marqueeScrollViewer = null;
        _marqueeScrollTimer.Stop();
        SelectionMarquee.IsVisible = false;
    }

    private static bool HasAdditiveSelectionModifier(KeyModifiers modifiers) =>
        modifiers.HasFlag(KeyModifiers.Meta) || modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Shift);

    private Point ClampToFileArea(Point point) => new(
        Math.Clamp(point.X, 0, Math.Max(0, FileScroll.Bounds.Width)),
        Math.Clamp(point.Y, 0, Math.Max(0, FileScroll.Bounds.Height)));

    private static Rect RectFromPoints(Point first, Point second) => new(
        Math.Min(first.X, second.X), Math.Min(first.Y, second.Y),
        Math.Abs(second.X - first.X), Math.Abs(second.Y - first.Y));

    private Point ViewportToContent(Point point)
    {
        var offset = _marqueeScrollViewer?.Offset ?? default;
        return new Point(point.X + offset.X, point.Y + offset.Y);
    }

    private void UpdateMarqueeSelection(Point currentContentPoint)
    {
        if (_marqueeStart == null || ViewModel == null) return;
        var rectangle = RectFromPoints(_marqueeStart.Value, currentContentPoint);
        var offset = _marqueeScrollViewer?.Offset ?? default;
        var visibleContent = new Rect(offset.X, offset.Y, FileScroll.Bounds.Width, FileScroll.Bounds.Height);
        var visibleRectangle = IntersectRects(rectangle, visibleContent);
        if (visibleRectangle.Width > 0 && visibleRectangle.Height > 0)
        {
            SelectionMarquee.Margin = new Thickness(
                visibleRectangle.X - offset.X,
                visibleRectangle.Y - offset.Y,
                0, 0);
            SelectionMarquee.Width = visibleRectangle.Width;
            SelectionMarquee.Height = visibleRectangle.Height;
            SelectionMarquee.IsVisible = true;
        }
        else
        {
            SelectionMarquee.IsVisible = false;
        }

        // List/tree marquee starts outside a row and selects rows by vertical
        // centers. Icon view uses the center of a visible card.
        var fastOrigin = FastList.TranslatePoint(default, FileScroll) ?? default;
        var hits = FastList.EntriesInRectangle(rectangle.Translate(new Vector(-fastOrigin.X, -fastOrigin.Y))).ToHashSet();
        IEnumerable<FileSystemEntry> selection;
        var command = _marqueeModifiers.HasFlag(KeyModifiers.Meta) || _marqueeModifiers.HasFlag(KeyModifiers.Control);
        if (command)
            selection = _marqueeBaseSelection.Where(entry => !hits.Contains(entry))
                .Concat(hits.Where(entry => !_marqueeBaseSelection.Contains(entry)));
        else if (_marqueeModifiers.HasFlag(KeyModifiers.Shift))
            selection = _marqueeBaseSelection.Concat(hits);
        else
            selection = hits;
        ViewModel.SetSelection(selection);
        QueueSelectionSynchronization();
    }

    private static Rect IntersectRects(Rect first, Rect second)
    {
        var left = Math.Max(first.Left, second.Left);
        var top = Math.Max(first.Top, second.Top);
        var right = Math.Min(first.Right, second.Right);
        var bottom = Math.Min(first.Bottom, second.Bottom);
        return right > left && bottom > top ? new Rect(left, top, right - left, bottom - top) : default;
    }

    private void UpdateMarqueeScrollTimer()
    {
        const double edge = 36;
        var shouldScroll = _marqueeCurrentViewportPoint.Y < edge
                           || _marqueeCurrentViewportPoint.Y > FileScroll.Bounds.Height - edge;
        if (shouldScroll && _marqueeActive)
            _marqueeScrollTimer.Start();
        else
            _marqueeScrollTimer.Stop();
    }

    private void OnMarqueeScrollTick()
    {
        if (!_marqueeActive || _marqueeStart == null || _marqueeScrollViewer == null)
        {
            _marqueeScrollTimer.Stop();
            return;
        }

        const double edge = 36;
        var distance = _marqueeCurrentViewportPoint.Y < edge
            ? _marqueeCurrentViewportPoint.Y - edge
            : _marqueeCurrentViewportPoint.Y > FileScroll.Bounds.Height - edge
                ? _marqueeCurrentViewportPoint.Y - (FileScroll.Bounds.Height - edge)
                : 0;
        if (distance == 0)
        {
            _marqueeScrollTimer.Stop();
            return;
        }

        var speed = Math.Clamp(Math.Abs(distance) * 0.35, 4, 28) * Math.Sign(distance);
        var maxOffset = Math.Max(0, _marqueeScrollViewer.Extent.Height - _marqueeScrollViewer.Viewport.Height);
        var nextY = Math.Clamp(_marqueeScrollViewer.Offset.Y + speed, 0, maxOffset);
        if (Math.Abs(nextY - _marqueeScrollViewer.Offset.Y) < 0.01)
        {
            _marqueeScrollTimer.Stop();
            return;
        }

        _marqueeScrollViewer.Offset = new Vector(_marqueeScrollViewer.Offset.X, nextY);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_marqueeActive) return;
            var current = ViewportToContent(ClampToFileArea(_marqueeCurrentViewportPoint));
            UpdateMarqueeSelection(current);
        }, DispatcherPriority.Render);
    }

    private void SynchronizeSelectionControls()
    {
        FastList.InvalidateVisual();
        _columnsView?.RefreshVisuals();
    }

    private void QueueSelectionSynchronization()
    {
        if (_selectionSyncQueued)
            return;

        _selectionSyncQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _selectionSyncQueued = false;
            if (_restoringNavigationSelection
                || ViewModel?.ScrollBehaviorAfterLoad == FileListViewModel.ScrollMode.RestoreNavigation)
                return;

            SynchronizeSelectionControls();
        }, DispatcherPriority.Background);
    }

    private void UpdateViewMode()
    {
        var visible = ViewModel is { IsHomePage: false };
        var isColumns = visible && ViewModel?.ViewMode == ViewMode.Column;
        var isGallery = visible && ViewModel?.IsGalleryMode == true;
        var showFastList = visible && !isColumns && !isGallery;
        if (showFastList != FastListActive) CancelActiveRename();
        FastList.IsVisible = showFastList;
        var nextIsGrid = ViewModel?.ViewMode == ViewMode.Grid;
        if (showFastList && !nextIsGrid) ApplyListColumnWidths();
        var headerWillBeVisible = showFastList && !nextIsGrid;
        FastListHost.Classes.Set("under-frosted-header", headerWillBeVisible);
        FastList.PendingMorphStartOffsetY = 0;
        var nextFolderCoversEnabled = showFastList && nextIsGrid
            && (ViewModel?.ShowFolderPhotoCovers == true
                || (ViewModel != null && Services.Impl.FolderPhotoCoverStyles.IsPortfolio(ViewModel.PhotoCoverStyle)))
            && ViewModel.IsRemoteView == false && ViewModel.IsArchiveView == false;
        FastList.ApplyViewSettings(
            nextIsGrid,
            headerWillBeVisible ? 44 : 0,
            ViewModel?.GridLayoutStyle ?? Models.GridLayoutStyle.Standard,
            ViewModel?.GridDensity ?? Models.GridDensity.UltraCompact,
            ViewModel?.GridThumbnailSize ?? FileThumbnailSizing.DefaultGridSize,
            ViewModel?.PhotoCoverStyle ?? Models.FolderPhotoCoverStyle.Default,
            nextFolderCoversEnabled);
        SyncFastListRows();
        UpdateColumnsViewPresentation();
        ApplyThumbnailZoom();
        ListHeaderPanel.IsVisible = headerWillBeVisible;
        SyncCardChrome();
        UpdateSortHeaders();
        UpdateEmptyState();
    }

    private async void ClearEmptySearch(object? sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
            await ViewModel.ExitSearchAsync();
    }

    private void UpdateEmptyState()
    {
        if (ViewModel == null) return;
        var suppressForColumns = IsColumnViewVisible
            && string.IsNullOrWhiteSpace(ViewModel.ReadErrorMessage)
            && !ViewModel.HasFileListFilters
            && !ViewModel.IsSearchMode;
        EmptyState.IsVisible = !suppressForColumns
            && !ViewModel.IsLoading
            && !ViewModel.IsHibernated
            && !ViewModel.IsWakingFromHibernation
            && ViewModel.Entries.Count == 0;
        var readFailed = !string.IsNullOrWhiteSpace(ViewModel.ReadErrorMessage) && !ViewModel.IsSearchMode;
        var searchFailed = ViewModel.IsSearchMode && ViewModel.StatusText.StartsWith(MacExplorer.Services.Impl.LocalizationText.Get("搜索失败:"), StringComparison.Ordinal);
        var disconnected = ViewModel.IsRemoteView && ViewModel.StatusText == MacExplorer.Services.Impl.LocalizationText.Get("服务器未连接");
        EmptyStateText.Text = readFailed ? MacExplorer.Services.Impl.LocalizationText.Get("无法读取此位置")
            : searchFailed ? MacExplorer.Services.Impl.LocalizationText.Get("无法完成搜索")
            : disconnected ? MacExplorer.Services.Impl.LocalizationText.Get("未连接")
            : ViewModel.HasFileListFilters || ViewModel.IsSearchMode ? MacExplorer.Services.Impl.LocalizationText.Get("未找到匹配的文件")
            : ViewModel.IsTagView ? MacExplorer.Services.Impl.LocalizationText.Get("此标签下暂无文件") : MacExplorer.Services.Impl.LocalizationText.Get("此文件夹为空");
        EmptyStateHint.Text = readFailed ? ViewModel.ReadErrorMessage
            : searchFailed ? ViewModel.StatusText
            : disconnected ? MacExplorer.Services.Impl.LocalizationText.Get("请从侧栏或“连接远程服务器”入口连接")
            : ViewModel.HasFileListFilters ? MacExplorer.Services.Impl.LocalizationText.Get("试试减少筛选条件，或清除筛选查看全部文件。")
            : ViewModel.IsSearchMode ? $"“{ViewModel.SearchQuery}”\n{ViewModel.SearchScopeSummary}"
            : ViewModel.IsTagView && !ViewModel.IsBrowseOnly ? MacExplorer.Services.Impl.LocalizationText.Get("拖入或粘贴文件以添加标签，原文件位置保持不变。")
            : string.Empty;
        EmptyStateHint.IsVisible = !string.IsNullOrEmpty(EmptyStateHint.Text);
        ClearEmptyFiltersButton.IsVisible = ViewModel.HasFileListFilters && !readFailed && !searchFailed && !disconnected;
        ClearEmptySearchButton.IsVisible = ViewModel.IsSearchMode;
        RetryReadButton.IsVisible = readFailed;
    }

    private void OpenEntryFromGesture(FileSystemEntry entry, bool doubleClick = true)
    {
        if (ViewModel == null) return;
        CancelSlowRename();
        if (ViewModel.SelectedEntries.Count > 1 && ViewModel.IsEntrySelected(entry))
        {
            _ = ViewModel.OpenEntriesAsync(ViewModel.SelectedEntries.ToList());
            return;
        }
        if (doubleClick && ViewModel.TryExtractOnArchiveDoubleClick(entry)) return;
        if (entry.IsDirectory) ViewModel.SetSelection([entry], entry);
        if (entry.IsFolder) _ = ViewModel.NavigateToAsync(entry.FullPath);
        else _ = ViewModel.OpenEntryAsync(entry);
    }

    private void OnFileListKeyDown(object? sender, KeyEventArgs e)
    {
        if (HasOpenHeaderPopup) return;
        if (TryHandleGalleryKey(e)) return;
        TryHandleFileShortcut(e);
        if (TryHandleColumnKeyDown(e)) return;
        HandleFastListNavigation(e);
    }

    public bool TryHandleFileShortcut(KeyEventArgs e)
    {
        if (HasOpenHeaderPopup) return false;
        if (e.Key == Key.Escape && CancelColumnReorder())
        {
            e.Handled = true;
            return true;
        }
        if (ViewModel?.IsBrowseOnly == true) return TryHandleBrowseShortcut(e);
        if (ViewModel == null) return false;
        if (e.Handled || IsTextInputSource(e.Source)) return false;
        if (TryHandleConfiguredFileShortcut(e)) return true;
        if (Shortcuts.IsRecording) return false;
        if (ViewModel.IsDirectoryLoading || FastListActive && FastList.IsLoading)
        {
            e.Handled = true;
            return true;
        }
        if (e.KeyModifiers != KeyModifiers.None) return false;

        if (e.Key == Key.Escape)
        {
            DismissContextMenu();
            e.Handled = true;
            return true;
        }

        // Preserve opening archive entries with Enter when users remap Rename/Open freely.
        if (e.Key == Key.Enter && ViewModel.IsArchiveView && ViewModel.SelectedEntries.Count >= 1)
        {
            var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
            if (ReferenceEquals(focused, FastList) || focused?.GetVisualAncestors().Contains(FastList) == true)
            {
                DismissContextMenu();
                _ = ViewModel.OpenEntriesAsync(ViewModel.SelectedEntries.ToList());
                e.Handled = true;
                return true;
            }
        }

        return false;
    }

    internal static bool IsTextInputSource(object? source)
    {
        for (var visual = source as Visual; visual != null; visual = visual.GetVisualParent())
            if (visual is TextBox or ComboBox or NumericUpDown or AvaloniaEdit.TextEditor) return true;
        return false;
    }
}
