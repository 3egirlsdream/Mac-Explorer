using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
#if !WINDOWS
using MacExplorer.AwAUI.Platform.MacOS;
#endif
using MacExplorer.AwAUI.Services;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// 1:1 AwAUI migration of Views/FileDeliveryWindow.axaml(.cs).
/// Compact frameless √2:1 popover panel with fixed "暂存" tab, custom folder/collection tabs,
/// minimal navigation row (Back / Forward / Up / Breadcrumb / ViewMode), shared browse-only
/// file list (Grid / List / Tree / Column), and footer row (StatusText + conditional ClearStaging).
/// Adding/removing tabs or clearing staging never deletes or alters original files on disk.
/// </summary>
public sealed class FileDeliveryView : global::AwAUI.UI.Component, IDisposable
{
    public const double DefaultWidth = 620;
    public static double HeightForWidth(double width) => width / Math.Sqrt(2);

    private readonly FileDeliveryService? _delivery;
    private readonly IFileTagService? _tags;
    private readonly FileListViewModel? _files;
    private readonly IQuickLookService? _preview;
    private readonly Func<Task<IReadOnlyList<string>>>? _pickFoldersAsync;
    private readonly Action<string>? _compatOnNavigate;
    private readonly IServiceScope? _ownedScope;
    private readonly bool _ownsPreview;
    private readonly bool _ownsFiles;
    private readonly List<string> _localItems = [];
    private string _localSelectedTabId = FileDeliveryService.StagingId;

    private IThumbnailService? _thumbnails;
    private ISettingsService? _settings;
    private IMetadataService? _metadata;
    private ILocalizationService? _localization;

    private readonly Dictionary<string, string[]> _selections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _columnWidths = FileListHeaderView.CreateDefaultWidthMap();
    private readonly HashSet<string> _hiddenColumns = new(FileListHeaderView.DefaultHiddenColumns, StringComparer.OrdinalIgnoreCase);
    private string[] _columnOrder = FileListHeaderView.OrderedColumnKeys.ToArray();
    private readonly Dictionary<string, HashSet<string>> _columnFilters = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _navigationGate = new(1, 1);

    private readonly Ref<Element> _addBtnRef = new();
    private readonly Ref<Element> _viewModeBtnRef = new();
    private readonly Ref<Element> _breadcrumbHostRef = new();

    private FastFileListView? _mountedList;
    private MillerColumnsView? _mountedMiller;
    private UIRoot? _attachedRoot;

    private string? _entryId;
    private bool _navigating;
    private bool _disposed;
    private string? _statusError;

    // Popup menu states
    private bool _isAddMenuOpen;
    private bool _isFavoritesSubmenuOpen;
    private float _addMenuTop = 44f;
    private float _addMenuRight = 8f;
    private int _favoritesLoadSeq;
    private bool _favoritesLoading;
    private string? _favoritesError;
    private IReadOnlyList<FileTag> _favoriteTags = [];

    private bool _isViewModeMenuOpen;
    private float _viewModeMenuTop = 80f;
    private float _viewModeMenuRight = 8f;

    private AwContextMenuView? _entryContextMenu;

    private readonly EventHandler _entriesChangedHandler;
    private readonly EventHandler _stagingChangedHandler;
    private readonly PropertyChangedEventHandler _filePropertyChangedHandler;
    private readonly NotifyCollectionChangedEventHandler _entriesCollectionChangedHandler;
    private readonly Action _languageChangedHandler;
    private readonly Action<bool> _themeChangedHandler;
    private Action? _millerColumnsChangedHandler;

    public bool IsChoosingFolder { get; private set; }
    public bool HasOpenPopup => _isAddMenuOpen || _isViewModeMenuOpen || _entryContextMenu != null;
    public event Action? DismissRequested;

    /// <summary>Optional hook retained for MainShellView drawer compatibility.</summary>
    public Action<string, bool>? OnOpenItem { get; set; }

    /// <summary>Current staged file paths (read-only snapshot).</summary>
    public IReadOnlyList<string> StagingPaths => _delivery != null ? _delivery.StagedPaths : _localItems.AsReadOnly();

    /// <summary>Primary 1:1 constructor matching FileDeliveryWindow.</summary>
    public FileDeliveryView(
        FileDeliveryService delivery,
        IFileTagService tags,
        FileListViewModel files,
        IQuickLookService? preview = null,
        Func<Task<IReadOnlyList<string>>>? pickFoldersAsync = null)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(files);
        if (!files.IsBrowseOnly)
            throw new InvalidOperationException("File delivery requires browse-only mode.");

        _delivery = delivery;
        _tags = tags;
        _files = files;
        _preview = preview;
        _pickFoldersAsync = pickFoldersAsync;
        _files.ConfigureDeliveryStaging(delivery);

        _thumbnails = App.Services?.GetService<IThumbnailService>();
        _settings = App.Services?.GetService<ISettingsService>();
        _metadata = App.Services?.GetService<IMetadataService>();

        _entriesChangedHandler = OnEntriesChanged;
        _stagingChangedHandler = OnStagingChanged;
        _filePropertyChangedHandler = OnFilePropertyChanged;
        _entriesCollectionChangedHandler = (_, _) => PostInvalidateIfMounted();
        _languageChangedHandler = OnLanguageChanged;
        _themeChangedHandler = _ => PostInvalidateIfMounted();
    }

    /// <summary>
    /// Compatibility constructor retained for MainShellView drawer and existing unit tests.
    /// When DI services are available, creates an isolated browse-only FileListViewModel;
    /// otherwise operates in lightweight local staging mode with identical chrome.
    /// </summary>
    public FileDeliveryView(
        FileDeliveryService? deliveryService = null,
        IApplicationLauncherService? launcher = null,
        Action<string>? onNavigate = null,
        Action? onClose = null,
        IEnumerable<string>? initialItems = null)
    {
        _ = launcher;
        _compatOnNavigate = onNavigate;
        _delivery = deliveryService;
        if (onClose != null)
            DismissRequested += onClose;

        if (deliveryService != null && App.Services is { } rootServices)
        {
#if !WINDOWS
            try
            {
                var created = AwFileDeliveryController.CreateBrowseScope(rootServices, deliveryService);
                _ownedScope = created.Scope;
                _tags = created.Tags;
                _files = created.Files;
                _preview = created.Preview;
                _ownsFiles = true;
                _ownsPreview = created.OwnsPreview;
                _thumbnails = created.Scope.ServiceProvider.GetService<IThumbnailService>();
                _settings = created.Settings;
                _metadata = created.Scope.ServiceProvider.GetService<IMetadataService>();
            }
            catch
            {
                // Fall back to lightweight staging view if host container is partial.
            }
#endif
        }

        if (initialItems != null)
        {
            foreach (var p in initialItems)
            {
                if (!string.IsNullOrWhiteSpace(p) && !_localItems.Contains(p, StringComparer.Ordinal))
                    _localItems.Add(p);
            }
        }

        _entriesChangedHandler = OnEntriesChanged;
        _stagingChangedHandler = OnStagingChanged;
        _filePropertyChangedHandler = OnFilePropertyChanged;
        _entriesCollectionChangedHandler = (_, _) => PostInvalidateIfMounted();
        _languageChangedHandler = OnLanguageChanged;
        _themeChangedHandler = _ => PostInvalidateIfMounted();
    }

    internal void ConfigureHostServices(IThumbnailService? thumbnails, ISettingsService? settings, IMetadataService? metadata)
    {
        _thumbnails = thumbnails;
        _settings = settings;
        _metadata = metadata;
    }

    /// <summary>Adds file or folder paths to the fixed Staging tab without copying or moving them.</summary>
    public int AddFilesToStaging(IEnumerable<string> paths)
    {
        if (paths == null) return 0;
        var added = 0;
        if (_delivery != null)
        {
            try
            {
                added = _delivery.StagePaths(paths);
            }
            catch (Exception ex)
            {
                _statusError = FormatDeliveryError(ex, _files?.CurrentPath);
                PostInvalidateIfMounted();
                return 0;
            }
        }
        else
        {
            foreach (var p in paths)
            {
                if (!string.IsNullOrWhiteSpace(p) && !_localItems.Contains(p, StringComparer.Ordinal))
                {
                    _localItems.Add(p);
                    added++;
                }
            }
        }
        if (added > 0) PostInvalidateIfMounted();
        return added;
    }

    /// <summary>Clears staged path references without deleting or modifying original files on disk.</summary>
    public void ClearStaging()
    {
        _localItems.Clear();
        _delivery?.ClearStaging();
        PostInvalidateIfMounted();
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is FileDeliveryView;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not FileDeliveryView next) return false;
        return ReferenceEquals(_delivery, next._delivery)
            && ReferenceEquals(_files, next._files)
            && ReferenceEquals(_tags, next._tags)
            && ReferenceEquals(_preview, next._preview)
            && _localItems.Count == next._localItems.Count;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not FileDeliveryView next) return;
        OnOpenItem = next.OnOpenItem;
    }

    protected override void OnMount()
    {
        base.OnMount();
        if (Root != null)
        {
            _attachedRoot = Root;
            _attachedRoot.Input.PreviewPointerDown += OnRootPreviewPointerDown;
        }
        if (_delivery != null)
        {
            _delivery.EntriesChanged += _entriesChangedHandler;
            _delivery.StagingChanged += _stagingChangedHandler;
        }
        if (_files != null)
        {
            _files.PropertyChanged += _filePropertyChangedHandler;
            _files.Entries.CollectionChanged += _entriesCollectionChangedHandler;
            _millerColumnsChangedHandler ??= PostInvalidateIfMounted;
            _files.MillerColumnsChanged += _millerColumnsChangedHandler;
        }
        _localization = LocalizationService.Current;
        if (_localization != null)
            _localization.LanguageChanged += _languageChangedHandler;
        ThemeStylesheet.Changed += _themeChangedHandler;
    }

    protected override void OnUnmount()
    {
        if (_attachedRoot != null)
        {
            _attachedRoot.Input.PreviewPointerDown -= OnRootPreviewPointerDown;
            _attachedRoot = null;
        }
        if (_delivery != null)
        {
            _delivery.EntriesChanged -= _entriesChangedHandler;
            _delivery.StagingChanged -= _stagingChangedHandler;
        }
        if (_files != null)
        {
            _files.PropertyChanged -= _filePropertyChangedHandler;
            _files.Entries.CollectionChanged -= _entriesCollectionChangedHandler;
            if (_millerColumnsChangedHandler != null)
                _files.MillerColumnsChanged -= _millerColumnsChangedHandler;
        }
        if (_localization != null)
        {
            _localization.LanguageChanged -= _languageChangedHandler;
            _localization = null;
        }
        ThemeStylesheet.Changed -= _themeChangedHandler;
        CloseAllPopups();
        base.OnUnmount();
    }

    public async Task ResumeAsync()
    {
        if (_disposed || _delivery == null || _files == null) return;
        _statusError = null;
        _files.SetDirectoryNotificationsPaused(false);
        var entry = _delivery.AllEntries.FirstOrDefault(e => e.Id == (_entryId ?? _delivery.Preferences.SelectedId))
            ?? _delivery.StagingEntry;
        if (entry != null)
            await SelectEntryAsync(entry.Id, refresh: true).ConfigureAwait(false);
    }

    public void Suspend()
    {
        SavePosition();
        CloseAllPopups();
        _files?.SetDirectoryNotificationsPaused(true);
    }

    private void CloseAllPopups()
    {
        _isAddMenuOpen = false;
        _isFavoritesSubmenuOpen = false;
        _isViewModeMenuOpen = false;
        _entryContextMenu = null;
    }

    private void SavePosition()
    {
        if (_navigating || _entryId == null || _delivery == null || _files == null || string.IsNullOrEmpty(_files.CurrentPath))
            return;
        var entry = _delivery.AllEntries.FirstOrDefault(e => e.Id == _entryId);
        if (entry == null || (TagPathHelper.IsTagPath(_files.CurrentPath) && _files.CurrentPath != entry.Location))
            return;

        var (anchor, offset) = CaptureScrollState();
        _delivery.SavePosition(_entryId, _files.CurrentPath, anchor, offset);
        _selections[_entryId] = _files.SelectedEntries.Select(e => e.FullPath).ToArray();
    }

    private (FileListScrollAnchor? Anchor, double Offset) CaptureScrollState()
    {
        if (_mountedList == null) return (null, 0);
        try
        {
            return _mountedList.CaptureScrollAnchor();
        }
        catch
        {
            return (null, 0);
        }
    }

    private void RestoreScrollState(FileListScrollAnchor? anchor, double offset)
    {
        if (_mountedList == null) return;
        try
        {
            _mountedList.RestoreScrollAnchor(anchor, offset);
        }
        catch { }
    }

    private async Task SelectEntryAsync(string id, bool refresh = false)
    {
        if (_delivery == null || _files == null) return;
        await _navigationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            await Dispatcher.UIThread.InvokeAsync(SavePosition).GetTask().ConfigureAwait(false);
            var entry = _delivery.AllEntries.FirstOrDefault(e => e.Id == id);
            if (entry == null) return;
            var switchingEntry = _entryId != id;
            _entryId = id;
            _statusError = null;
            _delivery.SelectEntry(id);
            _navigating = true;
            PostInvalidateIfMounted();

            var path = FileDeliveryService.ResolveLocation(entry);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (_disposed) return;
                if (_files.CurrentPath == path && refresh)
                    await _files.RefreshAsync();
                else
                    await _files.NavigateToAsync(path);

                if (_disposed) return;
                if (switchingEntry)
                    _files.ResetBrowseHistory();
                if (_selections.TryGetValue(id, out var paths))
                    _files.SetSelection(_files.Entries.Where(e => paths.Contains(e.FullPath, StringComparer.Ordinal)).ToArray());
                RestoreScrollState(entry.ScrollAnchor, entry.ScrollOffset);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var targetPath = _entryId != null && _delivery != null
                ? _delivery.AllEntries.FirstOrDefault(e => e.Id == _entryId)?.Location
                : _files?.CurrentPath;
            _statusError = FormatDeliveryError(ex, targetPath, "无法访问：{0}，请重试。");
        }
        finally
        {
            _navigating = false;
            _navigationGate.Release();
            PostInvalidateIfMounted();
        }
    }

    private async Task NavigateInPanelAsync(string path)
    {
        if (_disposed || _files == null || string.IsNullOrEmpty(path)) return;
        try
        {
            _statusError = null;
            await _files.NavigateToAsync(path).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _statusError = FormatDeliveryError(ex, path, "无法访问：{0}，请重试。");
            PostInvalidateIfMounted();
        }
    }

    private async Task PreviewFileAsync(string path)
    {
        if (_disposed || string.IsNullOrEmpty(path)) return;
        if (_preview != null)
        {
            await _preview.PreviewFileAsync(path).ConfigureAwait(false);
            return;
        }
        OnOpenItem?.Invoke(path, false);
    }

    private void OnRootPreviewPointerDown(PointerEvent e)
    {
        if (e.DefaultPrevented || e.IsPropagationStopped || _files == null || IsChoosingFolder) return;
        var isBack = e.Button == global::AwAUI.Platform.PointerButtons.X1
            || (e.Button == global::AwAUI.Platform.PointerButtons.None
                && e.Buttons.HasFlag(global::AwAUI.Platform.PointerButtons.X1));
        var isForward = !isBack && (e.Button == global::AwAUI.Platform.PointerButtons.X2
            || (e.Button == global::AwAUI.Platform.PointerButtons.None
                && e.Buttons.HasFlag(global::AwAUI.Platform.PointerButtons.X2)));
        if (!isBack && !isForward) return;
        if (!TryHandleSideButtonAtWindowPoint(e.Position, isBack)) return;
        e.PreventDefault();
        e.StopPropagation();
    }

    internal bool TryHandleSideButtonAtWindowPoint(global::AwAUI.Point windowPos, bool isBack)
    {
        if (_files == null || IsChoosingFolder) return false;
        var inside = false;
        foreach (var el in GetRootElements())
        {
            var r = el.GetBoundingClientRect();
            if (r.Width > 0 && r.Height > 0 && r.Contains(windowPos))
            {
                inside = true;
                break;
            }
        }
        if (!inside) return false;
        if (isBack)
        {
            if (_files.CanGoBack) RunSafe(_files.NavigateBackAsync);
        }
        else if (_files.CanGoForward)
        {
            RunSafe(_files.NavigateForwardAsync);
        }
        return true;
    }

    private void OnEntriesChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed || _delivery == null) return;
        foreach (var id in _selections.Keys.Where(id => !_delivery.AllEntries.Any(entry => entry.Id == id)).ToArray())
            _selections.Remove(id);

        if (_files != null)
        {
            var entry = _delivery.AllEntries.FirstOrDefault(item => item.Id == _entryId);
            if (entry == null)
            {
                _entryId = null;
                _files.StopDirectoryWork();
                _files.Entries.Clear();
                if (IsMounted)
                    RunSafe(ResumeAsync);
            }
            else if (IsMounted && TagPathHelper.IsTagPath(_files.CurrentPath) && entry.Location != _files.CurrentPath)
            {
                RunSafe(() => SelectEntryAsync(entry.Id));
            }
        }
        InvalidateIfMounted();
    });

    private void OnStagingChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed) return;
        if (IsMounted && _files?.IsDeliveryStaging == true)
            RunSafe(() => _files.RefreshAsync());
        InvalidateIfMounted();
    });

    private void OnLanguageChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed) return;
        if (IsMounted && _files?.IsDeliveryStaging == true)
            RunSafe(() => _files.RefreshAsync());
        InvalidateIfMounted();
    });

    private void OnFilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FileListViewModel.SidebarTags)
            or nameof(FileListViewModel.CurrentPath)
            or nameof(FileListViewModel.StatusText)
            or nameof(FileListViewModel.CanGoBack)
            or nameof(FileListViewModel.CanGoForward)
            or nameof(FileListViewModel.ViewMode)
            or nameof(FileListViewModel.SortField)
            or nameof(FileListViewModel.SortAscending)
            or nameof(FileListViewModel.GroupField)
            or nameof(FileListViewModel.SelectedEntries))
        {
            PostInvalidateIfMounted();
        }
    }

    private void PostInvalidateIfMounted()
    {
        if (Dispatcher.UIThread.CheckAccess())
            InvalidateIfMounted();
        else
            Dispatcher.UIThread.Post(InvalidateIfMounted);
    }

    private void InvalidateIfMounted()
    {
        if (!_disposed && IsMounted)
            Invalidate();
    }

    private void RunSafe(Func<Task> action)
    {
        var task = ExecuteSafeAsync(action);
        GC.KeepAlive(task);
    }

    private async Task ExecuteSafeAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _statusError = FormatDeliveryError(ex, _files?.CurrentPath);
            PostInvalidateIfMounted();
        }
    }

    private string FormatDeliveryError(Exception ex, string? path = null, string? fallbackTemplate = null)
    {
        if (DirectoryPermissionCoordinator.IsAccessDenied(ex))
            return DirectoryPermissionCoordinator.FormatAccessError(ex, path ?? _files?.CurrentPath);
        return fallbackTemplate != null
            ? LocalizationText.Get(fallbackTemplate, ex.Message)
            : DirectoryPermissionCoordinator.SanitizeStatusText(ex.Message, path ?? _files?.CurrentPath);
    }

    private void ToggleAddMenu()
    {
        if (_isAddMenuOpen)
        {
            _isAddMenuOpen = false;
            _isFavoritesSubmenuOpen = false;
            Invalidate();
            return;
        }
        _isViewModeMenuOpen = false;
        _entryContextMenu = null;
        var vpW = Root?.ViewportSize.Width ?? (float)DefaultWidth;
        if (_addBtnRef.Current is { } el)
        {
            var r = el.GetBoundingClientRect();
            if (r.Width > 0)
            {
                _addMenuTop = r.Y + r.Height + 2f;
                _addMenuRight = MathF.Max(8f, vpW - (r.X + r.Width));
            }
        }
        _isAddMenuOpen = true;
        _isFavoritesSubmenuOpen = false;
        Invalidate();
        StartLoadFavoriteTags();
    }

    private void StartLoadFavoriteTags()
    {
        var seq = Interlocked.Increment(ref _favoritesLoadSeq);
        _favoritesLoading = true;
        _favoritesError = null;
        _favoriteTags = [];
        RunSafe(() => LoadFavoriteTagsAsync(seq));
    }

    private async Task LoadFavoriteTagsAsync(int seq)
    {
        if (_tags == null)
        {
            if (seq == Volatile.Read(ref _favoritesLoadSeq))
            {
                _favoritesLoading = false;
                _favoriteTags = [];
                PostInvalidateIfMounted();
            }
            return;
        }
        try
        {
            var tags = await _tags.GetSidebarTagsAsync().ConfigureAwait(false);
            if (_disposed || seq != Volatile.Read(ref _favoritesLoadSeq) || !_isAddMenuOpen) return;
            _favoritesLoading = false;
            _favoritesError = null;
            _favoriteTags = tags;
            PostInvalidateIfMounted();
        }
        catch (Exception ex)
        {
            if (_disposed || seq != Volatile.Read(ref _favoritesLoadSeq) || !_isAddMenuOpen) return;
            _favoritesLoading = false;
            _favoritesError = LocalizationText.Get("无法读取收藏夹");
            _statusError = FormatDeliveryError(ex, _files?.CurrentPath);
            PostInvalidateIfMounted();
        }
    }

    private void HandleAddFolder()
    {
        _isAddMenuOpen = false;
        _isFavoritesSubmenuOpen = false;
        Invalidate();
        RunSafe(PickAndAddFoldersAsync);
    }

    private async Task PickAndAddFoldersAsync()
    {
        if (_delivery == null) return;
        IsChoosingFolder = true;
        try
        {
            IReadOnlyList<string> picked;
            if (_pickFoldersAsync != null)
            {
                picked = await _pickFoldersAsync().ConfigureAwait(false);
            }
            else if (AwHostBridge.StorageProvider is { } sp)
            {
                var adapter = new AwStorageProviderAdapter(sp);
                IStorageFolder? start = null;
                if (_files != null && Path.IsPathFullyQualified(_files.CurrentPath) && Directory.Exists(_files.CurrentPath))
                    start = await adapter.TryGetFolderFromPathAsync(new Uri(_files.CurrentPath)).ConfigureAwait(false);
                var folders = await adapter.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = LocalizationText.Get("添加文件速递入口"),
                    AllowMultiple = true,
                    SuggestedStartLocation = start
                }).ConfigureAwait(false);
                picked = folders.Select(f => f.Path.LocalPath).ToArray();
            }
            else
            {
                picked = [];
            }
            foreach (var folder in picked)
            {
                if (!string.IsNullOrWhiteSpace(folder))
                    _delivery.AddFolder(folder);
            }
            _statusError = null;
        }
        catch (Exception ex)
        {
            _statusError = FormatDeliveryError(ex, _files?.CurrentPath);
        }
        finally
        {
            IsChoosingFolder = false;
            PostInvalidateIfMounted();
        }
    }

    private void ToggleViewModeMenu()
    {
        if (_isViewModeMenuOpen)
        {
            _isViewModeMenuOpen = false;
            Invalidate();
            return;
        }
        _isAddMenuOpen = false;
        _isFavoritesSubmenuOpen = false;
        _entryContextMenu = null;
        var vpW = Root?.ViewportSize.Width ?? (float)DefaultWidth;
        if (_viewModeBtnRef.Current is { } el)
        {
            var r = el.GetBoundingClientRect();
            if (r.Width > 0)
            {
                _viewModeMenuTop = r.Y + r.Height + 2f;
                _viewModeMenuRight = MathF.Max(8f, vpW - (r.X + r.Width));
            }
        }
        _isViewModeMenuOpen = true;
        Invalidate();
    }

    private bool IsFocusInsideBreadcrumb()
    {
        if (_breadcrumbHostRef.Current is not { } host) return false;
        return HasFocusedDescendant(host);
    }

    private static bool HasFocusedDescendant(Element el)
    {
        if (el is InputElement { IsFocused: true }) return true;
        foreach (var child in el.Children)
        {
            if (HasFocusedDescendant(child)) return true;
        }
        return false;
    }

    private void HandlePanelKeyDown(KeyEvent ke)
    {
        if (!FeatureAccess.CanUse(PremiumFeature.FileDelivery)) return;
        if (ke.Key == "Escape")
        {
            if (_isAddMenuOpen)
            {
                ke.StopPropagation();
                ke.PreventDefault();
                _isAddMenuOpen = false;
                _isFavoritesSubmenuOpen = false;
                Invalidate();
            }
            else if (_isViewModeMenuOpen)
            {
                ke.StopPropagation();
                ke.PreventDefault();
                _isViewModeMenuOpen = false;
                Invalidate();
            }
            else if (IsFocusInsideBreadcrumb())
            {
                // Let focused breadcrumb input exit edit mode without dismissing the popover.
                return;
            }
            else if (_entryContextMenu != null)
            {
                ke.StopPropagation();
                ke.PreventDefault();
                _entryContextMenu = null;
                Invalidate();
            }
            else
            {
                ke.StopPropagation();
                ke.PreventDefault();
                DismissRequested?.Invoke();
            }
            return;
        }

        if (FileDragService.IsSpaceKey(ke) && !IsFocusInsideBreadcrumb() && _files?.SelectedEntries.Count > 0)
        {
            ke.StopPropagation();
            ke.PreventDefault();
            var first = _files.SelectedEntries[0];
            RunSafe(() => PreviewFileAsync(first.FullPath));
        }
    }

    private static string ViewModeIconData(ViewMode mode) => mode switch
    {
        ViewMode.Grid => AppIcons.Grid,
        ViewMode.Column => AppIcons.Columns,
        ViewMode.Gallery => AppIcons.Gallery,
        ViewMode.Tree => AppIcons.ListTree,
        _ => AppIcons.List
    };

    private string EntryDisplayName(FileDeliveryEntry entry)
    {
        if (entry.Id == FileDeliveryService.StagingId)
            return LocalizationText.Get("delivery.staging");
        if (_files != null && TagPathHelper.TryParse(entry.Location, out var tag))
            return _files.ResolveTag(tag).DisplayName;
        return entry.Name;
    }

    private string EntryIconData(FileDeliveryEntry entry)
    {
        if (_files != null)
            return _files.GetLocationIcon(entry.Location);
        return entry.Id == FileDeliveryService.StagingId ? AppIcons.Download : AppIcons.Folder;
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var root = new Div
        {
            Class = "delivery-panel",
            Style = "position:relative;width:100%;height:100%;display:flex;flex-direction:column;overflow:hidden;box-shadow:var(--shadow-window);box-sizing:border-box;",
            Attributes = { ["tabindex"] = "0" },
            OnKeyDown = HandlePanelKeyDown
        };

        // Row 0: Top Tab Row (margin: 12px 8px 0 8px; gap: 4px)
        root.Children.Add(BuildTabRow());

        // Row 1: Minimal Navigation Row (margin: 6px 8px; gap: 2px)
        root.Children.Add(BuildNavigationRow());

        // Row 2: Shared browse-only File List (or lightweight staging fallback when constructed without DI)
        root.Children.Add(_files != null ? BuildFileListArea(_files) : BuildFallbackListArea(dark));

        // Row 3: Footer Row (margin: 6px 14px; gap: 8px)
        root.Children.Add(BuildFooterRow());

        // Popups (fixed overlay layer inside window coordinates)
        if (_isAddMenuOpen)
            root.Children.Add(BuildAddMenuOverlay(dark));
        if (_isViewModeMenuOpen && _files != null)
            root.Children.Add(BuildViewModeMenuOverlay(dark, _files));
        if (_entryContextMenu != null)
            root.Children.Add(_entryContextMenu);

        return root;
    }

    private Node BuildTabRow()
    {
        var row = new Div
        {
            Style = "margin:12px 8px 0 8px;display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;"
        };
        var scroll = new Div
        {
            Style = "flex:1;min-width:0;display:flex;flex-direction:row;align-items:center;gap:4px;overflow-x:auto;overflow-y:hidden;"
        };

        if (_delivery != null)
        {
            var activeId = _entryId ?? _delivery.Preferences.SelectedId ?? FileDeliveryService.StagingId;
            foreach (var entry in _delivery.AllEntries)
            {
                var captured = entry;
                var displayName = EntryDisplayName(captured);
                var isSelected = string.Equals(captured.Id, activeId, StringComparison.Ordinal);
                var isStaging = captured.Id == FileDeliveryService.StagingId;

                var tab = new Div
                {
                    Class = isSelected ? "delivery-tab selected" : "delivery-tab",
                    Attributes =
                    {
                        ["title"] = isStaging ? displayName : captured.Location,
                        ["aria-label"] = displayName
                    },
                    OnClick = _ =>
                    {
                        CloseAllPopups();
                        RunSafe(() => SelectEntryAsync(captured.Id));
                    },
                    OnPointerDown = e =>
                    {
                        if (isStaging || e.Button != PointerButtons.Right) return;
                        e.StopPropagation();
                        _isAddMenuOpen = false;
                        _isFavoritesSubmenuOpen = false;
                        _isViewModeMenuOpen = false;
                        _entryContextMenu = new AwContextMenuView
                        {
                            X = e.Position.X,
                            Y = e.Position.Y,
                            Items =
                            [
                                new ContextMenuEntry(
                                    LocalizationText.Get("删除入口"),
                                    null,
                                    () =>
                                    {
                                        _entryContextMenu = null;
                                        try { _delivery.Remove(captured.Id); }
                                        catch (Exception ex) { _statusError = FormatDeliveryError(ex, captured.Location); }
                                        InvalidateIfMounted();
                                    })
                            ],
                            OnDismiss = () =>
                            {
                                _entryContextMenu = null;
                                InvalidateIfMounted();
                            }
                        };
                        Invalidate();
                    }
                };
                tab.Children.Add(FluentIcon.CreatePathIcon(EntryIconData(captured), 14, "currentColor"));
                tab.Children.Add(new Span(displayName) { Class = "delivery-tab-text" });
                scroll.Children.Add(tab);
            }
        }
        else
        {
            var stagingLabel = LocalizationText.Get("delivery.staging");
            var tab = new Div
            {
                Class = _localSelectedTabId == FileDeliveryService.StagingId ? "delivery-tab selected" : "delivery-tab",
                Attributes =
                {
                    ["title"] = stagingLabel,
                    ["aria-label"] = stagingLabel
                },
                OnClick = _ => { _localSelectedTabId = FileDeliveryService.StagingId; Invalidate(); }
            };
            tab.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Download, 14, "currentColor"));
            tab.Children.Add(new Span(stagingLabel) { Class = "delivery-tab-text" });
            scroll.Children.Add(tab);
        }

        row.Children.Add(scroll);

        var addTitle = LocalizationText.Get("ui.553");
        var addBtn = new Div
        {
            Class = "workspace-nav-button",
            Ref = _addBtnRef,
            Attributes = { ["title"] = addTitle, ["aria-label"] = addTitle },
            OnClick = _ => ToggleAddMenu()
        };
        addBtn.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Plus, 12, "currentColor"));
        row.Children.Add(addBtn);
        return row;
    }

    private Node BuildNavigationRow()
    {
        var row = new Div
        {
            Style = "margin:6px 8px;display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;"
        };

        var canBack = _files?.CanGoBack == true;
        var canForward = _files?.CanGoForward == true;
        var canUp = _files != null && !_files.IsDeliveryStaging;
        var currentMode = _files?.ViewMode ?? ViewMode.List;

        row.Children.Add(NavButton(AppIcons.Back, LocalizationText.Get("ui.543"), canBack, () =>
        {
            if (_files != null) RunSafe(_files.NavigateBackAsync);
        }));
        row.Children.Add(NavButton(AppIcons.Forward, LocalizationText.Get("ui.544"), canForward, () =>
        {
            if (_files != null) RunSafe(_files.NavigateForwardAsync);
        }));
        row.Children.Add(NavButton(AppIcons.Up, LocalizationText.Get("ui.554"), canUp, () =>
        {
            if (_files != null) RunSafe(_files.NavigateUpAsync);
        }));

        var breadcrumbHost = new Div
        {
            Ref = _breadcrumbHostRef,
            Style = "flex:1;min-width:0;display:flex;flex-direction:row;align-items:center;overflow:visible;"
        };
        if (_files != null)
        {
            breadcrumbHost.Children.Add(new BreadcrumbBarView(_files, path => RunSafe(() => NavigateInPanelAsync(path)))
            {
                Key = $"delivery-bc:{_files.GetHashCode()}"
            });
        }
        else
        {
            breadcrumbHost.Children.Add(new Div { Class = "breadcrumb-bar" });
        }
        row.Children.Add(breadcrumbHost);

        var viewModeTitle = LocalizationText.Get("ui.555");
        var viewModeBtn = new Div
        {
            Class = _files != null ? "workspace-nav-button" : "workspace-nav-button disabled",
            Ref = _viewModeBtnRef,
            Attributes = { ["title"] = viewModeTitle, ["aria-label"] = viewModeTitle },
            OnClick = _files != null ? _ => ToggleViewModeMenu() : null
        };
        viewModeBtn.Children.Add(FluentIcon.CreatePathIcon(ViewModeIconData(currentMode), 12, "currentColor"));
        row.Children.Add(viewModeBtn);
        return row;
    }

    private static Div NavButton(string iconData, string title, bool enabled, Action onClick)
    {
        var btn = new Div
        {
            Class = enabled ? "workspace-nav-button" : "workspace-nav-button disabled",
            Attributes = { ["title"] = title, ["aria-label"] = title },
            OnClick = enabled ? _ => onClick() : null
        };
        btn.Children.Add(FluentIcon.CreatePathIcon(iconData, 12, "currentColor"));
        return btn;
    }

    private Node BuildFileListArea(FileListViewModel files)
    {
        var entries = FileOperationsCoordinator.ApplyColumnFilters(files.Entries, _columnFilters);
        var host = new Div
        {
            Style = "flex:1;min-height:0;min-width:0;position:relative;display:flex;flex-direction:column;overflow:hidden;"
        };

        var selectedPaths = new HashSet<string>(files.SelectedEntries.Select(e => e.FullPath), StringComparer.Ordinal);
        var primarySelected = files.SelectedEntries.LastOrDefault();

        if (files.ViewMode == ViewMode.Column)
        {
            files.EnsureRootColumnInitialized();
            host.Children.Add(new MillerColumnsView
            {
                Key = $"delivery-miller:{files.GetHashCode()}",
                Columns = files.MillerColumns,
                ActiveColumnIndex = files.ActiveColumnIndex,
                PeekingColumnIndex = files.PeekingColumnIndex,
                SelectedEntry = primarySelected,
                SelectedPaths = selectedPaths,
                IsInlineDetailVisible = files.IsColumnInlinePreviewVisible,
                IsPaneFocused = true,
                IsBrowseOnly = true,
                CanExpandEntry = entry => files.CanExpandColumnEntry(entry),
                ThumbnailService = _thumbnails,
                Settings = _settings,
                TagService = _tags,
                MetadataService = _metadata,
                OnSelectEntry = (col, entry) =>
                {
                    files.SelectSingleColumnEntry(col, entry);
                    if (_entryId != null)
                        _selections[_entryId] = [entry.FullPath];
                    InvalidateIfMounted();
                },
                OnOpenEntry = (_, entry) =>
                {
                    if (files.CanExpandColumnEntry(entry))
                        RunSafe(() => files.PromoteColumnFolderAsRootAsync(entry));
                    else
                        HandleOpenEntry(entry);
                },
                OnBlankClick = col =>
                {
                    files.FocusColumn(col, trimRight: true, clearSelection: true);
                    InvalidateIfMounted();
                },
                OnRetryColumn = col => RunSafe(() => files.RetryColumnDirectoryAsync(col)),
                OnFoldedColumnClick = col =>
                {
                    files.FocusAndRevealColumn(col);
                    InvalidateIfMounted();
                },
                OnMoveFocusLeft = () =>
                {
                    files.MoveColumnFocusLeft();
                    InvalidateIfMounted();
                },
                OnMoveFocusRight = () =>
                {
                    files.MoveColumnFocusRight();
                    InvalidateIfMounted();
                },
                OnSelectRowIndex = (col, rowIdx, extend) =>
                {
                    var colEntries = files.GetEntriesForColumn(col);
                    if (rowIdx < 0 || rowIdx >= colEntries.Count) return;
                    var target = colEntries[rowIdx];
                    if (extend && files.ActiveColumnIndex == col && files.SelectedEntries.Count > 0)
                    {
                        var anchor = files.SelectedEntries[0];
                        var aIdx = -1;
                        for (var i = 0; i < colEntries.Count; i++)
                        {
                            if (string.Equals(colEntries[i].FullPath, anchor.FullPath, StringComparison.Ordinal))
                            {
                                aIdx = i;
                                break;
                            }
                        }
                        if (aIdx >= 0)
                        {
                            var start = Math.Min(aIdx, rowIdx);
                            var end = Math.Max(aIdx, rowIdx);
                            var range = new List<FileSystemEntry>(end - start + 1);
                            for (var i = start; i <= end; i++) range.Add(colEntries[i]);
                            files.SelectColumnEntries(col, range, target, debounceFolderExpand: false);
                            InvalidateIfMounted();
                            return;
                        }
                    }
                    files.SelectSingleColumnEntry(col, target, debounceFolderExpand: true);
                    InvalidateIfMounted();
                },
                OnPreview = entry => { if (entry != null) RunSafe(() => PreviewFileAsync(entry.FullPath)); },
                OnContextMenu = null,
                OnDropFiles = null,
                OnBind = v => _mountedMiller = v
            });
            return host;
        }

        var isListOrTree = files.ViewMode is ViewMode.List or ViewMode.Tree;
        if (isListOrTree)
        {
            host.Children.Add(new FileListHeaderView(files)
            {
                Entries = entries,
                SortField = files.SortField,
                SortAscending = files.SortAscending,
                ColumnWidths = _columnWidths,
                HiddenColumns = _hiddenColumns,
                ColumnOrder = _columnOrder,
                ActiveFilters = _columnFilters,
                FloatingOverlay = true,
                OnSortChanged = (field, asc) =>
                {
                    files.SetSort(field, asc);
                    InvalidateIfMounted();
                },
                OnColumnWidthsChanged = widths =>
                {
                    foreach (var kv in widths) _columnWidths[kv.Key] = kv.Value;
                    InvalidateIfMounted();
                },
                OnColumnOrderChanged = nextOrder =>
                {
                    _columnOrder = FileListHeaderView.NormalizeColumnOrder(nextOrder);
                    InvalidateIfMounted();
                },
                OnFilterChanged = (key, selected) =>
                {
                    if (selected.Count == 0) _columnFilters.Remove(key);
                    else _columnFilters[key] = selected;
                    InvalidateIfMounted();
                },
                OnHeaderContextMenu = null
            });
        }

        host.Children.Add(new FastFileListView
        {
            Key = $"delivery-fl:{files.GetHashCode()}",
            Entries = entries,
            Mode = files.ViewMode == ViewMode.Gallery ? ViewMode.List : files.ViewMode,
            CurrentDirectoryPath = files.CurrentPath,
            IsPaneFocused = true,
            IsBrowseOnly = true,
            HiddenColumns = _hiddenColumns,
            ColumnWidths = _columnWidths,
            ColumnOrder = _columnOrder,
            TopInset = isListOrTree ? FileListHeaderView.HeaderHeight : 0f,
            GroupField = files.GroupField,
            HideDotFiles = files.HideDotFiles,
            HideDotFolders = files.HideDotFolders,
            HideSystemFiles = files.HideSystemFiles,
            SelectedPath = primarySelected?.FullPath,
            SelectedPaths = selectedPaths,
            ThumbnailService = _thumbnails,
            OnSelect = (entry, multi) =>
            {
                if (!multi)
                    files.SetSelection([entry], entry);
                if (_entryId != null)
                    _selections[_entryId] = files.SelectedEntries.Select(e => e.FullPath).ToArray();
                InvalidateIfMounted();
            },
            OnSelectionChanged = list =>
            {
                files.SetSelection(list, list.LastOrDefault());
                if (_entryId != null)
                    _selections[_entryId] = list.Select(e => e.FullPath).ToArray();
                InvalidateIfMounted();
            },
            OnOpen = HandleOpenEntry,
            OnPreview = entry => { if (entry != null) RunSafe(() => PreviewFileAsync(entry.FullPath)); },
            OnContextMenu = null,
            OnRename = null,
            OnDropFiles = null,
            OnBind = v => _mountedList = v
        });
        return host;
    }

    private void HandleOpenEntry(FileSystemEntry entry)
    {
        if (entry.IsDirectory)
        {
            RunSafe(() => NavigateInPanelAsync(entry.FullPath));
            return;
        }
        // In browse-only mode, files and archives always preview rather than entering __archive:.
        RunSafe(() => PreviewFileAsync(entry.FullPath));
    }

    private Node BuildFallbackListArea(bool dark)
    {
        var items = StagingPaths;
        var host = new Div
        {
            Style = "flex:1;min-height:0;overflow-y:auto;padding:0 12px;display:flex;flex-direction:column;gap:2px;"
        };
        if (items.Count == 0)
        {
            host.Children.Add(new Div
            {
                Style = "flex:1;display:flex;align-items:center;justify-content:center;color:var(--text-secondary);font-size:12px;",
                Children = { new Span(LocalizationText.Get("ui.556")) }
            });
            return host;
        }

        foreach (var path in items)
        {
            var isDir = Directory.Exists(path);
            var name = Path.GetFileName(path);
            if (string.IsNullOrEmpty(name)) name = path;
            var row = new Div
            {
                Style = "height:30px;padding:0 8px;border-radius:var(--interaction-radius);display:flex;flex-direction:row;align-items:center;gap:8px;cursor:pointer;",
                OnClick = _ =>
                {
                    if (isDir && _compatOnNavigate != null) _compatOnNavigate(path);
                    else OnOpenItem?.Invoke(path, isDir);
                }
            };
            row.Children.Add(FluentIcon.CreatePathIcon(isDir ? AppIcons.Folder : AppIcons.File, 16, dark ? "#93C5FD" : "#2463D4"));
            row.Children.Add(new Span(name)
            {
                Style = "flex:1;min-width:0;font-size:13px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            });
            host.Children.Add(row);
        }
        return host;
    }

    private Node BuildFooterRow()
    {
        var row = new Div
        {
            Style = "margin:6px 14px;display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;"
        };

        var status = !string.IsNullOrEmpty(_statusError)
            ? DirectoryPermissionCoordinator.SanitizeStatusText(_statusError, _files?.CurrentPath)
            : !string.IsNullOrEmpty(_files?.StatusText)
                ? DirectoryPermissionCoordinator.SanitizeStatusText(_files!.StatusText, _files!.CurrentPath)
                : LocalizationText.Get("选择文件，拖到其他软件即可使用");

        row.Children.Add(new Span(status)
        {
            Style = "flex:1;min-width:0;font-size:var(--font-size-caption, 11px);color:var(--text-secondary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
        });

        var isStaging = _files != null ? _files.IsDeliveryStaging : _localSelectedTabId == FileDeliveryService.StagingId;
        if (isStaging)
        {
            row.Children.Add(GlobalControls.Button(
                LocalizationText.Get("delivery.clear"),
                ClearStaging,
                "secondary",
                compact: true,
                enabled: StagingPaths.Count > 0));
        }
        return row;
    }

    private Node BuildAddMenuOverlay(bool dark)
    {
        var backdrop = new Div
        {
            TabIndex = 0,
            Style = "position:fixed;inset:0;z-index:320;background:transparent;outline:none;",
            OnClick = _ =>
            {
                _isAddMenuOpen = false;
                _isFavoritesSubmenuOpen = false;
                Invalidate();
            },
            OnKeyDown = ke =>
            {
                if (ke.Key == "Escape")
                {
                    ke.StopPropagation();
                    _isAddMenuOpen = false;
                    _isFavoritesSubmenuOpen = false;
                    Invalidate();
                }
            }
        };

        var menuSurface = BuildPopupMenuSurface(dark, minWidth: 168f, children:
        [
            BuildPopupRow(LocalizationText.Get("添加文件夹"), null, hasSubmenu: false, isChecked: false, isEnabled: true, onClick: HandleAddFolder, onHover: () =>
            {
                if (_isFavoritesSubmenuOpen)
                {
                    _isFavoritesSubmenuOpen = false;
                    Invalidate();
                }
            }),
            BuildPopupRow(LocalizationText.Get("添加收藏夹"), null, hasSubmenu: true, isChecked: false, isEnabled: true,
                isSubmenuOpen: _isFavoritesSubmenuOpen,
                onClick: () =>
                {
                    _isFavoritesSubmenuOpen = !_isFavoritesSubmenuOpen;
                    Invalidate();
                },
                onHover: () =>
                {
                    if (!_isFavoritesSubmenuOpen)
                    {
                        _isFavoritesSubmenuOpen = true;
                        Invalidate();
                    }
                })
        ]);

        var anchor = new Div
        {
            Style = $"position:fixed;top:{_addMenuTop:0.#}px;right:{_addMenuRight:0.#}px;z-index:321;display:flex;flex-direction:row-reverse;align-items:flex-start;gap:4px;",
            OnClick = e => e.StopPropagation()
        };
        anchor.Children.Add(menuSurface);

        if (_isFavoritesSubmenuOpen)
        {
            var subRows = new List<Node>();
            if (_favoritesLoading)
            {
                subRows.Add(BuildPopupRow(LocalizationText.Get("正在读取…"), null, false, false, isEnabled: false, onClick: () => { }));
            }
            else if (!string.IsNullOrEmpty(_favoritesError))
            {
                subRows.Add(BuildPopupRow(_favoritesError, null, false, false, isEnabled: false, onClick: () => { }));
            }
            else if (_favoriteTags.Count == 0)
            {
                subRows.Add(BuildPopupRow(LocalizationText.Get("暂无收藏夹"), null, false, false, isEnabled: false, onClick: () => { }));
            }
            else
            {
                foreach (var tag in _favoriteTags)
                {
                    var captured = tag;
                    subRows.Add(BuildPopupRow(captured.DisplayName, null, false, false, isEnabled: true, onClick: () =>
                    {
                        _isAddMenuOpen = false;
                        _isFavoritesSubmenuOpen = false;
                        try
                        {
                            _delivery?.AddTag(captured);
                            _statusError = null;
                        }
                        catch (Exception ex)
                        {
                            _statusError = FormatDeliveryError(ex, _files?.CurrentPath);
                        }
                        InvalidateIfMounted();
                    }));
                }
            }
            anchor.Children.Add(BuildPopupMenuSurface(dark, minWidth: 168f, marginTop: 31f, children: subRows));
        }

        backdrop.Children.Add(anchor);
        return backdrop;
    }

    private Node BuildViewModeMenuOverlay(bool dark, FileListViewModel files)
    {
        var backdrop = new Div
        {
            TabIndex = 0,
            Style = "position:fixed;inset:0;z-index:320;background:transparent;outline:none;",
            OnClick = _ =>
            {
                _isViewModeMenuOpen = false;
                Invalidate();
            },
            OnKeyDown = ke =>
            {
                if (ke.Key == "Escape")
                {
                    ke.StopPropagation();
                    _isViewModeMenuOpen = false;
                    Invalidate();
                }
            }
        };

        (string Title, string Icon, ViewMode Mode)[] modes =
        [
            ("图标视图", AppIcons.Grid, ViewMode.Grid),
            ("列表视图", AppIcons.List, ViewMode.List),
            ("树形列表", AppIcons.ListTree, ViewMode.Tree),
            ("分栏视图", AppIcons.Columns, ViewMode.Column)
        ];

        var rows = new List<Node>();
        foreach (var (title, icon, mode) in modes)
        {
            var captured = mode;
            rows.Add(BuildPopupRow(
                LocalizationText.Get(title),
                icon,
                hasSubmenu: false,
                isChecked: files.ViewMode == mode,
                isEnabled: true,
                onClick: () =>
                {
                    _isViewModeMenuOpen = false;
                    files.SetViewMode(captured);
                    InvalidateIfMounted();
                },
                isRadio: true));
        }

        var anchor = new Div
        {
            Style = $"position:fixed;top:{_viewModeMenuTop:0.#}px;right:{_viewModeMenuRight:0.#}px;z-index:321;",
            OnClick = e => e.StopPropagation()
        };
        anchor.Children.Add(BuildPopupMenuSurface(dark, minWidth: 156f, children: rows));
        backdrop.Children.Add(anchor);
        return backdrop;
    }

    private static Node BuildPopupMenuSurface(bool dark, float minWidth, IReadOnlyList<Node> children, float marginTop = 0f)
    {
        var surface = new Div
        {
            Class = dark ? "ctx-menu-surface dark" : "ctx-menu-surface",
            Style = $"min-width:{minWidth:0.#}px;background:var(--overlay-panel-surface);border-radius:10px;padding:6px;display:flex;flex-direction:column;gap:1px;border:0.5px solid var(--window-border);box-shadow:var(--shadow-window);max-height:280px;overflow-y:auto;"
        };
        foreach (var child in children)
            surface.Children.Add(child);

        var wrap = new Div
        {
            Style = marginTop > 0f ? $"margin-top:{marginTop:0.#}px;" : null,
            Children = { surface }
        };
        return wrap;
    }

    private static Div BuildPopupRow(
        string label,
        string? iconData,
        bool hasSubmenu,
        bool isChecked,
        bool isEnabled,
        Action onClick,
        Action? onHover = null,
        bool isRadio = false,
        bool isSubmenuOpen = false)
    {
        var row = new Div
        {
            Class = isEnabled
                ? (isSubmenuOpen ? "ctx-menu-row active" : "ctx-menu-row")
                : "ctx-menu-row disabled",
            Style = isEnabled && isSubmenuOpen ? "background:var(--interaction-hover);" : null,
            OnClick = isEnabled ? _ => onClick() : null,
            OnPointerEnter = onHover != null ? _ => onHover() : null
        };
        if (isRadio)
        {
            var dotColor = isChecked ? "var(--accent)" : "transparent";
            row.Children.Add(new Div
            {
                Style = $"width:6px;height:6px;border-radius:999px;background:{dotColor};flex-shrink:0;"
            });
        }
        if (!string.IsNullOrEmpty(iconData))
        {
            row.Children.Add(new Div
            {
                Class = "ctx-menu-icon-slot",
                Children = { FluentIcon.CreatePathIcon(iconData, 14, "currentColor") }
            });
        }
        row.Children.Add(new Span(label)
        {
            Style = "flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });
        if (hasSubmenu)
        {
            row.Children.Add(FluentIcon.CreatePathIcon(AppIcons.ChevronRight, 10, "currentColor"));
        }
        return row;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseAllPopups();
        if (_delivery != null)
        {
            _delivery.EntriesChanged -= _entriesChangedHandler;
            _delivery.StagingChanged -= _stagingChangedHandler;
        }
        if (_files != null)
        {
            _files.PropertyChanged -= _filePropertyChangedHandler;
            _files.Entries.CollectionChanged -= _entriesCollectionChangedHandler;
            if (_millerColumnsChangedHandler != null)
                _files.MillerColumnsChanged -= _millerColumnsChangedHandler;
        }
        if (_localization != null)
        {
            _localization.LanguageChanged -= _languageChangedHandler;
            _localization = null;
        }
        ThemeStylesheet.Changed -= _themeChangedHandler;
        if (_ownsPreview && _preview is IDisposable disposablePreview)
            disposablePreview.Dispose();
        if (_ownsFiles)
            _files?.Dispose();
        _ownedScope?.Dispose();
        _navigationGate.Dispose();
    }
}
