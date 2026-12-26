using MacExplorer.Controls;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using MacExplorer.Services.Impl;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Preview;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class InfoPanelView : UserControl, IWorkspaceTabChangeAware
{
    public static readonly StyledProperty<bool> IsLivePreviewEnabledProperty =
        AvaloniaProperty.Register<InfoPanelView, bool>(nameof(IsLivePreviewEnabled));

    private readonly PreviewSessionCoordinator _previewCoordinator = new();
    private INativeEmbeddedPreviewView? _nativePreviewView;
    private PluginPagedPreviewView? _pluginPreview;
    private PluginSurfaceView? _pluginSurfacePreview;
    private string? _missingPreviewExtension;
    private MainWindow? _hostMainWindow;
    private AppWindow? _hostAppWindow;
    private DialogHost? _hostDialogHost;
    private SubscriptionService? _hostSubscription;
    private FileListViewModel? _subscribedViewModel;
    private long _previewRequestGeneration;
    private long _activationGeneration;
    private int _tagReadGeneration;
    private readonly IImageAnalysisService? _imageAnalysisService;
    private readonly IClipboardService? _clipboardService;
    private readonly IDirectoryChangeNotifier? _directoryChangeNotifier;
    private readonly IFileTagService? _fileTagService;
    private CancellationTokenSource? _panelLoadCts;
    private string? _currentFilePath;
    private string? _renderedTagPath;
    private readonly HashSet<string> _selectedSystemTags = new(StringComparer.OrdinalIgnoreCase);
    private const int PreviewSelectionDebounceMs = 120;
    private readonly MemoryDiagnosticLifetime? _memoryLifetime;
    internal void ReleaseDiagnosticLifetime() => _memoryLifetime?.SetState(DiagnosticObjectState.Released);
    private bool _isPreviewExpanded;
    private ILocalizationService? _language;
    private ImageMetadata? _displayedImageMetadata;
    private string? _ocrPreviewPath;
    private CancellationTokenSource? _ocrCts;
    private CancellationTokenSource? _panelUpdateDebounceCts;
    private Task? _previewLoadTask;
    private MindMapPreviewView? _mindMapPreview;
    private PreviewSelectionIdentity? _currentPreviewSelection;
    private bool _deferInitialUpdateForTabSwitch;
    private bool _pendingNativePreviewOnAttach;

    public event EventHandler<bool>? PreviewExpandedChanged;

    public bool IsLivePreviewEnabled
    {
        get => GetValue(IsLivePreviewEnabledProperty);
        private set => SetValue(IsLivePreviewEnabledProperty, value);
    }

    public bool IsEmbeddedInColumnView { get; private set; }

    private bool IsPanelActive => IsEmbeddedInColumnView
        ? ViewModel is { ViewMode: ViewMode.Column, IsColumnInlinePreviewVisible: true }
        : ViewModel?.IsInfoPanelVisible == true;

    public void ConfigureForColumnView()
    {
        if (IsEmbeddedInColumnView) return;
        IsEmbeddedInColumnView = true;
        InfoPanelCardHost.Margin = default;
        InfoPanelShadow.IsVisible = false;
        InfoPanelRoot.Classes.Add("embedded");
        InfoPanelRoot.Classes.Remove("expanded");
        InfoPanelShadow.Classes.Remove("expanded");
        InfoPanelRoot.BorderThickness = new Thickness(0);
        InfoPanelHeader.IsVisible = false;
        PreviewImageArea.Margin = new Thickness(16, 14, 16, 0);
        PreviewImageArea.MaxHeight = 280;
        IsLivePreviewEnabled = true;
    }

    internal long PreviewRequestGeneration => _previewRequestGeneration;

    // macOS Finder tag names as shown in the user's Finder sidebar.
    private static readonly (string Name, string Color)[] FinderTagColors =
    [
        ("红色", "#FF3B30"), ("橙色", "#FF9500"), ("黄色", "#FFCC00"),
        ("绿色", "#34C759"), ("蓝色", "#007AFF"), ("紫色", "#AF52DE"),
        ("灰色", "#8E8E93")
    ];



    public InfoPanelView() : this(null) { }

    internal InfoPanelView(IFileTagService? fileTagService,
        Func<string, CancellationToken, Task<DirectorySizeResult>>? directorySizeLoader = null)
    {
        _memoryLifetime = MemoryDiagnostics.Track(this, DiagnosticObjectKind.InfoPanel);
        InitializeComponent();
        _directorySizeLoader = directorySizeLoader ?? ResolveDefaultDirectorySizeLoader();
        _imageAnalysisService = App.Services?.GetService<IImageAnalysisService>();
        _clipboardService = App.Services?.GetService<IClipboardService>();
        _directoryChangeNotifier = App.Services?.GetService<IDirectoryChangeNotifier>();
        _fileTagService = fileTagService ?? App.Services?.GetService<IFileTagService>();
        RenderOptions.SetBitmapInterpolationMode(
            PreviewImage,
            global::Avalonia.Media.Imaging.BitmapInterpolationMode.MediumQuality);
        BuildSystemTags();
    }

    private FileListViewModel? ViewModel => DataContext as FileListViewModel;

    public async Task SetLivePreviewStateAsync(bool enabled, long activationGeneration)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            throw new InvalidOperationException("Live preview state must be changed on the UI thread.");

        _activationGeneration = activationGeneration;
        IsLivePreviewEnabled = enabled;
        if (!enabled)
        {
            await CancelAndReleaseLivePreviewAsync();
            if (IsPanelActive)
                ResetPreviewContent("激活窗格以加载预览");
            return;
        }

        await ReloadLivePreviewAsync(activationGeneration);
    }

    public async Task ReloadLivePreviewAsync(long activationGeneration)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            throw new InvalidOperationException("Live preview reload must run on the UI thread.");
        if (!IsLivePreviewEnabled || activationGeneration != _activationGeneration)
            return;

        CancelQueuedPanelUpdate();
        await UpdatePanelAsync();
    }

    public async Task CancelAndReleaseLivePreviewAsync()
    {
        CancelQueuedPanelUpdate();
        CancelPanelLoad();
        var loadTask = _previewLoadTask;
        if (loadTask != null)
        {
            try
            {
                await loadTask;
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                // Teardown must continue even if a preview producer failed.
            }
        }

        _previewLoadTask = null;
        _currentPreviewSelection = null;
        ResetPreviewContent(IsPanelActive
            ? "激活窗格以加载预览"
            : "选择文件以预览");
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        var deferForTabSwitch = _deferInitialUpdateForTabSwitch;
        _deferInitialUpdateForTabSwitch = false;
        CloseTagSuggestions();
        CancelQueuedPanelUpdate();
        CancelPanelLoad();
        ClearMindMapPreview();
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.SelectedEntries.CollectionChanged -= OnSelectionChanged;
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribedViewModel.TransientInteractionStarted -= OnTransientInteractionStarted;
        }

        base.OnDataContextChanged(e);
        _memoryLifetime?.Link(ViewModel?.DiagnosticId ?? 0);
        _subscribedViewModel = ViewModel;
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.SelectedEntries.CollectionChanged += OnSelectionChanged;
            _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
            _subscribedViewModel.TransientInteractionStarted += OnTransientInteractionStarted;
            if (deferForTabSwitch && IsLivePreviewEnabled && !IsEmbeddedInColumnView && _subscribedViewModel.SelectedEntries.Count == 1)
                QueuePanelUpdate();
            else
                _ = UpdatePanelAsync();
        }
    }

    void IWorkspaceTabChangeAware.OnTabChanging(ExplorerTabViewModel? oldTab, ExplorerTabViewModel? newTab)
    {
        if (ReferenceEquals(oldTab, newTab)) return;
        _deferInitialUpdateForTabSwitch = newTab != null;
        CancelPanelLoad();
        ClearMindMapPreview();
        _currentPreviewSelection = null;
        ClearPanel();
    }

    private void OnTransientInteractionStarted()
    {
        CloseTagSuggestions();
        CancelQueuedPanelUpdate();
        CancelPanelLoad();
    }

    private void OnSelectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        CloseTagSuggestions();
        TagInput.Text = "";
        if (ViewModel?.IsSelectionPreviewSuppressed == true)
        {
            CancelQueuedPanelUpdate();
            CancelPanelLoad();
            return;
        }

        if (IsPanelActive)
            QueuePanelUpdate();
        else
        {
            CancelQueuedPanelUpdate();
            CancelPanelLoad();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileListViewModel.CurrentMetadata))
            ApplyCurrentMetadata();
        else if (e.PropertyName == nameof(FileListViewModel.SidebarTags))
            UpdateSystemTagNames(ViewModel?.SidebarTags);
        else if (e.PropertyName is nameof(FileListViewModel.IsInfoPanelVisible)
            or nameof(FileListViewModel.IsGalleryMode)
            or nameof(FileListViewModel.IsColumnInlinePreviewVisible)
            or nameof(FileListViewModel.ViewMode))
        {
            if (IsPanelActive)
            {
                CancelQueuedPanelUpdate();
                _ = UpdatePanelAsync();
            }
            else
            {
                CancelQueuedPanelUpdate();
                CancelPanelLoad();
                ClearPanel();
            }
        }
    }

    private void QueuePanelUpdate()
    {
        CancelPanelLoad();
        CancelQueuedPanelUpdate();

        _panelUpdateDebounceCts = new CancellationTokenSource();
        var token = _panelUpdateDebounceCts.Token;
        _ = DebouncedUpdatePanelAsync(token);
    }

    private async Task DebouncedUpdatePanelAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(PreviewSelectionDebounceMs, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
                return;

            await UpdatePanelAsync();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task UpdatePanelAsync()
    {
        CancelPanelLoad();
        var viewModel = ViewModel;
        var gallery = viewModel?.IsGalleryMode == true;
        PreviewPinnedContainer.IsVisible = !gallery;
        PreviewImageArea.IsVisible = !gallery;
        ExpandPreviewBtn.IsVisible = !gallery;
        if (gallery)
        {
            _previewCoordinator.SetHostActive(false);
            ResetPreviewContent("选择文件以预览");
        }
        if (viewModel == null || !IsPanelActive || viewModel.SelectedEntries.Count != 1)
        {
            ClearPanel();
            return;
        }
        if (!gallery) _previewCoordinator.SetHostActive(true);

        var entry = viewModel.SelectedEntries[0];
        MemoryDiagnostics.Operation(DiagnosticAction.PreviewSelection, _memoryLifetime?.Id ?? 0, viewModel.DiagnosticId, count: 1);
        if (_currentFilePath != entry.FullPath)
        {
            CloseTagSuggestions();
            TagInput.Text = "";
        }
        _currentFilePath = entry.FullPath;

        DetailsPanel.IsVisible = gallery || !_isPreviewExpanded;
        SelectedFileName.Text = entry.DisplayName;
        ToolTip.SetTip(SelectedFileName, entry.DisplayName);
        SelectedFileSummary.Text = $"{entry.KindText} · {entry.FormattedSize}";

        // Basic info
        InfoPath.Text = entry.FullPath;
        ToolTip.SetTip(InfoPath, InfoPath.Text);
        InfoSize.Text = entry.FormattedSize;
        InfoType.Text = entry.KindText;
        InfoModified.Text = ToDisplayLocal(entry.LastModified).ToString("g", LocalizationService.Current?.Culture ?? System.Globalization.CultureInfo.CurrentCulture);
        InfoCreated.Text = ToDisplayLocal(entry.Created).ToString("g", LocalizationService.Current?.Culture ?? System.Globalization.CultureInfo.CurrentCulture);
        InfoAccessed.Text = "—";
        ResetHash();
        UpdateExifSection(null);
        UpdateTagsFromMetadata(entry.FullPath, []);

        // Folder metadata invokes several native probes (owner, type, xattrs and tags).
        // The list already contains all information needed by this panel, so avoid
        // starting that work — especially while a large directory is still arriving in batches.
        if (entry.IsDirectory)
        {
            ShowFileIcon(entry.KindText);
            UpdateExifSection(null);
            UpdateTagsFromMetadata(entry.FullPath, []);
            var sizePath = entry.IsApplication ? entry.Package?.ApplicationPath ?? (!entry.IsSymbolicLink ? entry.FullPath : null)
                : !entry.IsSymbolicLink ? entry.FullPath : null;
            if (!entry.IsVirtual && sizePath != null && Path.IsPathFullyQualified(sizePath)
                && !(entry.IsApplication && entry.Size > 0))
                BeginDirectorySizeLoad(entry, sizePath);
            return;
        }

        PrepareHash(entry);
        ApplyCurrentMetadata();
        if (gallery) return;
        if (!IsLivePreviewEnabled)
        {
            ResetPreviewContent("激活窗格以加载预览");
            return;
        }

        _panelLoadCts = new CancellationTokenSource();
        var cancellationToken = _panelLoadCts.Token;
        var requestGeneration = ++_previewRequestGeneration;
        var activationGeneration = _activationGeneration;
        var selectionIdentity = PreviewSelectionIdentity.From(entry);
        _currentPreviewSelection = selectionIdentity;
        ResetPreviewContent("正在生成预览…");
        StartPreviewLoad(
            entry,
            viewModel,
            _isPreviewExpanded,
            activationGeneration,
            requestGeneration,
            selectionIdentity,
            cancellationToken);
    }

    private void ApplyCurrentMetadata()
    {
        if (!IsPanelActive || ViewModel == null || ViewModel.SelectedEntries.Count != 1)
            return;

        var entry = ViewModel.SelectedEntries[0];
        var metadata = ViewModel.CurrentMetadata;
        if (metadata?.FullPath != entry.FullPath)
            return;

        InfoAccessed.Text = metadata.LastAccessed.ToString("g", LocalizationService.Current?.Culture ?? System.Globalization.CultureInfo.CurrentCulture);
        UpdateExifSection(metadata.ImageInfo);
        UpdateTagsFromMetadata(entry.FullPath, metadata.Tags);
    }

    private void StartPreviewLoad(
        FileSystemEntry entry,
        FileListViewModel viewModel,
        bool isPreviewExpanded,
        long activationGeneration,
        long requestGeneration,
        PreviewSelectionIdentity selectionIdentity,
        CancellationToken cancellationToken)
    {
        _previewLoadTask = Task.Factory.StartNew(async () =>
        {
            PreviewLoadResult? result = null;
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                result = await BuildPreviewResultAsync(entry, viewModel, isPreviewExpanded, cancellationToken)
                    .ConfigureAwait(false);
                // Avalonia properties and the selected collection belong to the UI
                // thread. Validate them only inside the dispatcher callback below.
                if (cancellationToken.IsCancellationRequested)
                {
                    result?.Dispose();
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsPreviewRequestCurrent(
                            activationGeneration,
                            requestGeneration,
                            selectionIdentity,
                            cancellationToken))
                    {
                        result?.Dispose();
                        return;
                    }

                    if (result == null)
                        ShowFileIcon("暂时无法预览此文件：无法读取此文件", canRetry: true);
                    else
                        ApplyPreviewResult(result, entry, viewModel, activationGeneration, requestGeneration, selectionIdentity, cancellationToken);
                }, DispatcherPriority.Background);
            }
            catch (OperationCanceledException)
            {
                result?.Dispose();
            }
            catch
            {
                result?.Dispose();
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsPreviewRequestCurrent(
                            activationGeneration,
                            requestGeneration,
                            selectionIdentity,
                            cancellationToken))
                        ShowFileIcon("暂时无法预览此文件", canRetry: true);
                }, DispatcherPriority.Background);
            }
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    private bool IsPreviewRequestCurrent(
        long activationGeneration,
        long requestGeneration,
        PreviewSelectionIdentity selectionIdentity,
        CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (cancellationToken.IsCancellationRequested
            || !IsLivePreviewEnabled
            || activationGeneration != _activationGeneration
            || requestGeneration != _previewRequestGeneration
            || _currentPreviewSelection != selectionIdentity)
            return false;

        var selected = ViewModel?.SelectedEntries;
        return selected?.Count == 1
               && PreviewSelectionIdentity.From(selected[0]) == selectionIdentity;
    }

    private async Task<PreviewLoadResult?> BuildPreviewResultAsync(
        FileSystemEntry entry,
        FileListViewModel viewModel,
        bool isPreviewExpanded,
        CancellationToken cancellationToken)
    {
        if (entry.IsDirectory) return null;
        var previewExtension = PreviewFileClassifier.GetExtension(entry);
        var requestedPixels = isPreviewExpanded ? 1800 : 900;
        if ((PreviewFileClassifier.IsMindMap(previewExtension) || PreviewFileClassifier.IsEmbeddedMindMapThumb(previewExtension))
            && await BuildMindMapPreviewResultAsync(entry, viewModel, previewExtension, requestedPixels, cancellationToken)
                .ConfigureAwait(false) is { } mindMap)
            return mindMap;

        if (!await FileExistsAsync(entry.FullPath, cancellationToken).ConfigureAwait(false))
            return null;

        var extension = PreviewExtensionHelper.NormalizeFromFileName(entry.FullPath);
        if (PreviewFileClassifier.IsMarkdown(entry) || PreviewFileClassifier.IsDiff(entry) || PreviewFileClassifier.IsText(entry))
        {
            try
            {
                var fileLength = await GetFileLengthAsync(entry.FullPath, cancellationToken).ConfigureAwait(false);
                if (fileLength > PreviewLimits.MaxTextPreviewBytes)
                    return PreviewLoadResult.ForPlaceholder("文本文件过大（仅支持 2 MB 以内）");

                var bytes = await File.ReadAllBytesAsync(entry.FullPath, cancellationToken).ConfigureAwait(false);
                var textPreview = await Task.Run(() => BuildTextPreview(bytes, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
                if (textPreview.IsBinary)
                    return PreviewLoadResult.ForPlaceholder("该文件包含二进制内容，无法作为文本预览");

                var label = extension.TrimStart('.').ToUpperInvariant() is { Length: > 0 } textLabel
                    ? textLabel
                    : "TEXT";
                return PreviewLoadResult.ForText(textPreview.Text, label);
            }
            catch
            {
                return PreviewLoadResult.ForPlaceholder("暂时无法预览此文件：无法读取文本内容", canRetry: true);
            }
        }

        var nativeService = App.Services?.GetService<INativeEmbeddedPreviewService>();
        var hostKind = IsEmbeddedInColumnView ? PreviewHostKind.ColumnInline : PreviewHostKind.InfoPanel;
        if (nativeService?.CanPreview(entry.FullPath, previewExtension, hostKind) == true)
            return PreviewLoadResult.ForNativeCandidate(entry.FullPath, previewExtension, hostKind);

        var pluginRegistry = App.Services?.GetService<PreviewPluginProviderRegistry>();
        if (pluginRegistry?.Match(entry) is { Count: > 0 })
            return PreviewLoadResult.ForNativeCandidate(entry.FullPath, previewExtension, hostKind);

        return await BuildThumbnailFallbackResultAsync(entry, viewModel, previewExtension, requestedPixels, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<PreviewLoadResult> BuildThumbnailFallbackResultAsync(
        FileSystemEntry entry,
        FileListViewModel viewModel,
        string extension,
        int requestedPixels,
        CancellationToken cancellationToken)
    {
        try
        {
            var thumbnailUrl = entry.ThumbnailUrl;
            global::Avalonia.Media.Imaging.Bitmap? bitmap = null;
            string? ocrPath = null;

            bitmap = await Task.Run(() => BoundedImageDecoder.LoadThumbnailAsync(
                async () => ocrPath = await TryGetPreviewValueAsync(() =>
                    viewModel.GetPreviewThumbnailCachePathAsync(entry, requestedPixels, cancellationToken)).ConfigureAwait(false),
                () => TryGetPreviewValueAsync(() =>
                    viewModel.GetPreviewThumbnailAsync(entry, requestedPixels, cancellationToken)),
                requestedPixels, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(ocrPath)) ocrPath = null;

            if (bitmap == null && !string.IsNullOrEmpty(thumbnailUrl))
            {
                ocrPath = thumbnailUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? null : thumbnailUrl;
                bitmap = await BoundedImageDecoder.DecodeSourceAsync(thumbnailUrl, requestedPixels, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (bitmap == null)
            {
                var smallOriginalPath = await TryResolveSmallOriginalImagePathAsync(entry, cancellationToken)
                    .ConfigureAwait(false);
                if (smallOriginalPath != null)
                {
                        ocrPath = smallOriginalPath;
                    bitmap = await Task.Run(() =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return BoundedImageDecoder.DecodeBitmapFromFile(smallOriginalPath, requestedPixels, cancellationToken);
                    }, cancellationToken).ConfigureAwait(false);
                }
            }

            if (bitmap == null)
            {
                var isKnownFormat = PreviewFileClassifier.IsDocument(extension)
                    || PreviewFileClassifier.IsImage(entry)
                    || (App.Services?.GetService<IThumbnailService>()?.IsImageFile(extension) ?? false);
                return PreviewLoadResult.ForPlaceholder(
                    isKnownFormat ? "系统无法为此文件生成预览" : "暂不支持此格式的预览",
                    canRetry: isKnownFormat);
            }

            string? badge = null;
            if (PreviewFileClassifier.IsDocument(extension))
                badge = PreviewFileClassifier.IsPdf(extension)
                    ? "PDF 首页"
                    : $"{extension.TrimStart('.').ToUpperInvariant()} 预览";
            return PreviewLoadResult.ForImage(bitmap, badge, ocrPath);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return PreviewLoadResult.ForPlaceholder("暂时无法预览此文件", canRetry: true);
        }
    }

    private static async Task<T?> TryGetPreviewValueAsync<T>(Func<Task<T?>> load) where T : class
    {
        try
        {
            return await load().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static void SetLocalized(AvaloniaObject target, AvaloniaProperty property, string text, params object?[] arguments)
    {
        var language = LocalizationService.Current;
        if (language == null) { target.SetValue(property, LocalizationText.Get(text, arguments)); return; }
        target.Bind(property, LocExtension.ObserveCulture(language,
            new FuncValueConverter<System.Globalization.CultureInfo, string>(_ => LocalizationText.Get(text, arguments))));
    }

    private void RefreshLocalizedDetails()
    {
        SetPreviewExpanded(_isPreviewExpanded, notify: false);
        if (ViewModel?.SelectedEntries is { Count: 1 } selected)
        {
            var entry = selected[0];
            SelectedFileSummary.Text = $"{entry.KindText} · {entry.FormattedSize}";
            InfoSize.Text = entry.FormattedSize;
            RefreshDirectorySizeText(entry);
            InfoType.Text = entry.KindText;
            var culture = LocalizationService.Current?.Culture ?? System.Globalization.CultureInfo.CurrentCulture;
            InfoModified.Text = ToDisplayLocal(entry.LastModified).ToString("g", culture);
            InfoCreated.Text = ToDisplayLocal(entry.Created).ToString("g", culture);
            if (ViewModel.CurrentMetadata is { } metadata && metadata.FullPath == entry.FullPath)
                InfoAccessed.Text = ToDisplayLocal(metadata.LastAccessed).ToString("g", culture);
        }
        UpdateExifSection(_displayedImageMetadata);
        UpdateSystemTagNames();
    }

    private static DateTime ToDisplayLocal(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;

    private void UpdateSystemTagNames(IReadOnlyList<FileTag>? definitions = null)
    {
        foreach (var button in SystemTagsPanel.Children.OfType<Button>())
        {
            if (button.Tag is not string name || !FileTagCatalog.TryGetFinderColor(name, out var tag)) continue;
            tag = definitions?.FirstOrDefault(t => t.Name == name) ?? ViewModel?.ResolveTag(tag) ?? tag;
            ToolTip.SetTip(button, tag.DisplayName);
            SetLocalized(button, global::Avalonia.Automation.AutomationProperties.NameProperty, "切换{0}标签", tag.DisplayName);
        }
    }

    private void ApplyPreviewResult(
        PreviewLoadResult result,
        FileSystemEntry entry,
        FileListViewModel viewModel,
        long activationGeneration,
        long requestGeneration,
        PreviewSelectionIdentity selectionIdentity,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(result.Placeholder))
        {
            ShowFileIcon(result.Placeholder, result.CanRetry, offerPluginSearchForExtension: PreviewFileClassifier.GetExtension(entry));
            return;
        }

        if (result.NativePath != null && result.NativeExtension != null && result.NativeHostKind.HasValue)
        {
            _ = AttachNativePreviewAsync(
                entry,
                viewModel,
                result.NativePath,
                result.NativeExtension,
                result.NativeHostKind.Value,
                activationGeneration,
                requestGeneration,
                selectionIdentity,
                cancellationToken);
            return;
        }

        if (result.MindMap != null)
        {
            _mindMapPreview = new MindMapPreviewView();
            _mindMapPreview.SetDocument(result.MindMap);
            PreviewSurface.Children.Add(_mindMapPreview);
            PreviewPlaceholder.IsVisible = false;
            return;
        }

        if (result.Text != null)
        {
            PreviewText.Text = result.Text;
            PreviewText.IsVisible = true;
            PreviewPlaceholder.IsVisible = false;
            if (!string.IsNullOrEmpty(result.Badge))
                ShowPreviewBadge(result.Badge);
            return;
        }

        if (result.Bitmap != null)
        {
            var bitmap = result.Bitmap;
            result.Bitmap = null;
            PreviewImage.Source = bitmap;
            _previewCoordinator.TrackBitmapBytes((long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4L);
            PreviewImage.IsVisible = true;
            PreviewPlaceholder.IsVisible = false;
            _ocrPreviewPath = result.OcrPath;
            CopyImageTextBtn.IsVisible = _imageAnalysisService != null;
            if (!string.IsNullOrEmpty(result.Badge))
                ShowPreviewBadge(result.Badge);
        }
    }

    private PreviewRequest BuildNativePreviewRequest(FileSystemEntry entry, string path, string extension, PreviewHostKind hostKind)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        var scaling = topLevel?.RenderScaling ?? 1.0;
        var wDip = PreviewImageArea.Bounds.Width > 0 ? PreviewImageArea.Bounds.Width : Math.Max(240, Bounds.Width - 28);
        var hDip = PreviewImageArea.Bounds.Height > 0 ? PreviewImageArea.Bounds.Height : (_isPreviewExpanded ? Math.Max(320, Bounds.Height - 76) : 180);
        return new PreviewRequest(
            entry,
            path,
            extension,
            hostKind,
            NavigationKeysEnabled: false,
            _isPreviewExpanded ? 1800 : 900,
            ActualThemeVariant == ThemeVariant.Dark,
            scaling,
            Math.Max(1, (int)Math.Ceiling(wDip * scaling)),
            Math.Max(1, (int)Math.Ceiling(hDip * scaling)),
            topLevel,
            SquareCorners: false);
    }

    private async Task AttachNativePreviewAsync(
        FileSystemEntry entry,
        FileListViewModel viewModel,
        string path,
        string extension,
        PreviewHostKind hostKind,
        long activationGeneration,
        long requestGeneration,
        PreviewSelectionIdentity selectionIdentity,
        CancellationToken cancellationToken)
    {
        var service = App.Services?.GetService<INativeEmbeddedPreviewService>();
        if (service == null)
        {
            await FallbackInfoPanelAfterNativeFailureAsync(entry, viewModel, path, extension, hostKind, activationGeneration, requestGeneration, selectionIdentity, cancellationToken);
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            _pendingNativePreviewOnAttach = true;
            return;
        }

        INativeEmbeddedPreviewView? view = null;
        try
        {
            var req = BuildNativePreviewRequest(entry, path, extension, hostKind);
            view = await service.TryCreateAsync(req, cancellationToken);
            if (!IsPreviewRequestCurrent(activationGeneration, requestGeneration, selectionIdentity, cancellationToken))
            {
                view?.Dispose();
                return;
            }
            if (view == null)
            {
                await FallbackInfoPanelAfterNativeFailureAsync(entry, viewModel, path, extension, hostKind, activationGeneration, requestGeneration, selectionIdentity, cancellationToken);
                return;
            }
            if (view.InitialOutcome is { Kind: PreviewOutcomeKind.BuiltInTerminalError } terminal)
            {
                view.Dispose();
                ShowFileIcon(LocalizationService.Current?.Get(terminal.MessageKey ?? "ui.preview-document-unreadable")
                    ?? terminal.FallbackMessage ?? "无法读取此文档", canRetry: false);
                return;
            }

            ClearNativePreview();
            _nativePreviewView = view;
            var capturedView = view;
            view.StateChanged += outcome => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_nativePreviewView, capturedView)
                    || !IsPreviewRequestCurrent(activationGeneration, requestGeneration, selectionIdentity, cancellationToken))
                    return;
                if (outcome.Kind == PreviewOutcomeKind.Ready)
                {
                    PreviewPlaceholder.IsVisible = false;
                    UpdateNativePreviewOcclusion();
                }
                else if (outcome.Kind is PreviewOutcomeKind.Failed or PreviewOutcomeKind.Unsupported)
                {
                    ClearNativePreview();
                    _ = FallbackInfoPanelAfterNativeFailureAsync(entry, viewModel, path, extension, hostKind, activationGeneration, requestGeneration, selectionIdentity, cancellationToken);
                }
            });
            PreviewSurface.Children.Add(view.View);
            PreviewPlaceholder.IsVisible = false;
            PreviewFileIcon.IsVisible = false;
            PreviewImage.IsVisible = false;
            PreviewText.IsVisible = false;
            UpdateNativePreviewOcclusion();
        }
        catch (OperationCanceledException)
        {
            view?.Dispose();
        }
        catch
        {
            view?.Dispose();
            if (IsPreviewRequestCurrent(activationGeneration, requestGeneration, selectionIdentity, cancellationToken))
                await FallbackInfoPanelAfterNativeFailureAsync(entry, viewModel, path, extension, hostKind, activationGeneration, requestGeneration, selectionIdentity, cancellationToken);
        }
    }

    private async Task FallbackInfoPanelAfterNativeFailureAsync(
        FileSystemEntry entry,
        FileListViewModel viewModel,
        string path,
        string extension,
        PreviewHostKind hostKind,
        long activationGeneration,
        long requestGeneration,
        PreviewSelectionIdentity selectionIdentity,
        CancellationToken cancellationToken)
    {
        if (!IsPreviewRequestCurrent(activationGeneration, requestGeneration, selectionIdentity, cancellationToken))
            return;

        var requestedPixels = _isPreviewExpanded ? 1800 : 900;
        if (await TryAttachPluginPreviewAsync(entry, path, extension, activationGeneration, requestGeneration, selectionIdentity, cancellationToken))
            return;

        var fallback = await BuildThumbnailFallbackResultAsync(entry, viewModel, extension, requestedPixels, cancellationToken);
        if (!IsPreviewRequestCurrent(activationGeneration, requestGeneration, selectionIdentity, cancellationToken))
        {
            fallback.Dispose();
            return;
        }
        if (!string.IsNullOrEmpty(fallback.Placeholder))
        {
            ShowFileIcon(fallback.Placeholder, fallback.CanRetry, offerPluginSearchForExtension: extension);
            fallback.Dispose();
            return;
        }
        ApplyPreviewResult(fallback, entry, viewModel, activationGeneration, requestGeneration, selectionIdentity, cancellationToken);
    }

    private async Task<bool> TryAttachPluginPreviewAsync(
        FileSystemEntry entry,
        string path,
        string extension,
        long activationGeneration,
        long requestGeneration,
        PreviewSelectionIdentity selectionIdentity,
        CancellationToken cancellationToken)
    {
        var registry = App.Services?.GetService<PreviewPluginProviderRegistry>();
        var pluginManager = App.Services?.GetService<PluginManager>();
        if (registry == null || pluginManager == null) return false;
        var providers = registry.Match(entry);
        if (providers.Count == 0) return false;

        FileInfo fileInfo;
        try { fileInfo = new FileInfo(path); }
        catch { return false; }
        if (!fileInfo.Exists) return false;

        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var vpW = Math.Max(1, (int)Math.Ceiling(Math.Max(PreviewImageArea.Bounds.Width, 240) * scaling));
        var vpH = Math.Max(1, (int)Math.Ceiling(Math.Max(PreviewImageArea.Bounds.Height, 160) * scaling));
        var culture = LocalizationService.Current?.Culture.Name ?? "zh-CN";

        foreach (var provider in providers)
        {
            if (!IsPreviewRequestCurrent(activationGeneration, requestGeneration, selectionIdentity, cancellationToken))
                return true;
            if (PreviewSessionCoordinator.IsFileTooLargeForPreview(entry, path, provider.MaxFileBytes))
            {
                ShowFileIcon(LocalizationText.Get("preview.plugin.too_large", provider.MaxFileBytes / (1024 * 1024)), canRetry: false);
                return true;
            }

            // Use interactive compact/full surface when declared (compact in InfoPanel rail, full when expanded).
            if (provider.SupportsSurface && (_isPreviewExpanded || provider.SupportsCompactSurface))
            {
                var mode = _isPreviewExpanded ? "full" : "compact";
                var isDark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
                PluginSurfaceView? surfaceView;
                try
                {
                    surfaceView = await PreviewPluginProviderRegistry.TryOpenInteractiveSurfaceAsync(
                        provider,
                        pluginManager,
                        path,
                        Guid.NewGuid().ToString("N"),
                        mode,
                        isDark,
                        vpW,
                        vpH,
                        scaling,
                        culture,
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return true;
                }
                if (!IsPreviewRequestCurrent(activationGeneration, requestGeneration, selectionIdentity, cancellationToken))
                {
                    surfaceView?.Dispose();
                    return true;
                }
                if (surfaceView != null)
                {
                    ClearNativePreview();
                    _pluginSurfacePreview = surfaceView;
                    PreviewSurface.Children.Add(surfaceView);
                    PreviewPlaceholder.IsVisible = false;
                    PreviewFileIcon.IsVisible = false;
                    PreviewImage.IsVisible = false;
                    PreviewText.IsVisible = false;
                    PreviewFeedback.IsVisible = false;
                    FindPreviewPluginButton.IsVisible = false;
                    return true;
                }
                if (!provider.SupportsImage)
                    continue;
            }

            if (!provider.SupportsImage)
                continue;

            var docKey = PreviewDiskCache.ComputeDocumentKey(
                provider.PluginId,
                provider.PluginVersion,
                path,
                fileInfo.Length,
                fileInfo.LastWriteTimeUtc.Ticks);
            var sessionId = Guid.NewGuid().ToString("N");

            MacExplorer.PluginSdk.PluginPreviewOpenResult? openResult = null;
            if (!pluginManager.PreviewCache.TryGetMetadata(
                    provider.PluginId,
                    docKey,
                    path,
                    MacExplorer.PluginSdk.PluginJsonContext.Default.PluginPreviewOpenResult,
                    out openResult))
            {
                try
                {
                    openResult = await pluginManager.PreviewPool.RunAsync(provider.PluginId, async (backend, _) =>
                    {
                        var file = backend.StageInput(sessionId, path, provider.MaxFileBytes);
                        var req = new MacExplorer.PluginSdk.PluginPreviewOpenRequest(
                            sessionId, provider.ProviderId, file, vpW, vpH, scaling, culture);
                        return await backend.OpenAsync(req, PreviewLimits.PluginOpenTimeout, CancellationToken.None)
                            .ConfigureAwait(false);
                    }, cancellationToken);
                    if (openResult.PageCount > 0)
                    {
                        pluginManager.PreviewCache.PutMetadata(
                            provider.PluginId,
                            docKey,
                            path,
                            openResult,
                            MacExplorer.PluginSdk.PluginJsonContext.Default.PluginPreviewOpenResult);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return true;
                }
                catch
                {
                    continue;
                }
            }

            if (openResult == null || openResult.PageCount <= 0)
                continue;
            if (!IsPreviewRequestCurrent(activationGeneration, requestGeneration, selectionIdentity, cancellationToken))
                return true;

            ClearNativePreview();
            var view = new PluginPagedPreviewView(
                provider,
                pluginManager.PreviewPool,
                pluginManager.PreviewCache,
                entry,
                path,
                fileInfo.Length,
                fileInfo.LastWriteTimeUtc.Ticks,
                sessionId,
                openResult,
                _previewCoordinator,
                compact: !_isPreviewExpanded);
            _pluginPreview = view;
            PreviewSurface.Children.Add(view);
            PreviewPlaceholder.IsVisible = false;
            PreviewFileIcon.IsVisible = false;
            PreviewImage.IsVisible = false;
            PreviewText.IsVisible = false;
            PreviewFeedback.IsVisible = false;
            FindPreviewPluginButton.IsVisible = false;
            return true;
        }
        return false;
    }

    private void ClearNativePreview()
    {
        if (_pluginSurfacePreview != null)
        {
            var sv = _pluginSurfacePreview;
            _pluginSurfacePreview = null;
            PreviewSurface.Children.Remove(sv);
            sv.Dispose();
        }
        if (_pluginPreview != null)
        {
            var pv = _pluginPreview;
            _pluginPreview = null;
            PreviewSurface.Children.Remove(pv);
            pv.Dispose();
        }
        if (_nativePreviewView != null)
        {
            var view = _nativePreviewView;
            _nativePreviewView = null;
            view.Dispose();
            PreviewSurface.Children.Remove(view.View);
        }
        _previewCoordinator.DeleteTrackedTemporaryFiles();
    }

    private void CancelPanelLoad()
    {
        _panelLoadCts?.Cancel();
        _panelLoadCts?.Dispose();
        _panelLoadCts = null;
        _previewRequestGeneration++;
        _currentPreviewSelection = null;
        CancelHashLoad();
        CancelDirectorySizeLoad();
        CancelFileIconLoad();
    }

    private void CancelQueuedPanelUpdate()
    {
        _panelUpdateDebounceCts?.Cancel();
        _panelUpdateDebounceCts?.Dispose();
        _panelUpdateDebounceCts = null;
    }

    private void ResetPreviewContent(string placeholder)
    {
        ClearNativePreview();
        ClearMindMapPreview();
        _ocrCts?.Cancel();
        _ocrCts?.Dispose();
        _ocrCts = null;
        _ocrPreviewPath = null;
        CopyImageTextBtn.IsVisible = false;
        CopyImageTextBtn.IsEnabled = true;
        SetLocalized(CopyImageTextBtn, Button.ContentProperty, "复制图片文字");
        var imageToDispose = PreviewImage.Source as IDisposable;
        if (PreviewImage.Source is global::Avalonia.Media.Imaging.Bitmap previousBitmap)
            _previewCoordinator.TrackBitmapBytes(-((long)previousBitmap.PixelSize.Width * previousBitmap.PixelSize.Height * 4L));
        PreviewImage.Source = null;
        if (imageToDispose != null)
        {
            if (VisualRoot != null)
                Dispatcher.UIThread.Post(imageToDispose.Dispose, DispatcherPriority.Background);
            else
                imageToDispose.Dispose();
        }
        PreviewImage.IsVisible = false;
        PreviewText.Text = string.Empty;
        PreviewText.IsVisible = false;
        PreviewFileIcon.Source = null;
        PreviewFileIcon.IsVisible = false;
        PreviewKindBadge.IsVisible = false;
        PreviewFeedback.IsVisible = false;
        FindPreviewPluginButton.IsVisible = false;
        _missingPreviewExtension = null;
        SetLocalized(PreviewPlaceholder, TextBlock.TextProperty, placeholder);
        PreviewPlaceholder.IsVisible = true;
    }

    private void ShowFileIcon(string reason, bool canRetry = false, string? offerPluginSearchForExtension = null)
    {
        ResetPreviewContent(reason);
        if (ViewModel?.SelectedEntries is not { Count: 1 } selected) return;
        var entry = selected[0];
        // This separate Image borrows cached artwork; ResetPreviewContent must
        // never dispose the shared bitmap used by file-list icons.
        PreviewFileIcon.Source = new MacExplorer.Converters.FileEntryToIconConverter()
            .Convert(entry.DetailsIconSource, typeof(IImage), 128,
                System.Globalization.CultureInfo.InvariantCulture) as IImage;
        PreviewFileIcon.IsVisible = true;
        if (entry.IsApplication) ObserveFileIcon(entry);
        PreviewPlaceholder.IsVisible = false;
        SetLocalized(PreviewFileIcon, ToolTip.TipProperty, reason);
        PreviewFeedback.IsVisible = !entry.IsDirectory;
        SetLocalized(PreviewFeedbackText, TextBlock.TextProperty, reason);
        RetryPreviewButton.IsVisible = canRetry && IsLivePreviewEnabled;
        var keyword = string.IsNullOrWhiteSpace(offerPluginSearchForExtension)
            ? ""
            : PreviewExtensionHelper.ToSearchKeyword(offerPluginSearchForExtension);
        _missingPreviewExtension = !entry.IsDirectory && !DistributionChannel.IsAppStore && keyword.Length > 0 ? keyword : null;
        FindPreviewPluginButton.IsVisible = _missingPreviewExtension != null;
    }

    private void OnFindPreviewPluginClick(object? sender, RoutedEventArgs e)
    {
        var keyword = _missingPreviewExtension;
        if (string.IsNullOrWhiteSpace(keyword) || DistributionChannel.IsAppStore) return;
        if (TopLevel.GetTopLevel(this) is MainWindow mainWindow)
            _ = mainWindow.OpenSettingsAsync(targetPageKey: "plugins", pluginSubTab: "discover", marketKeyword: keyword);
    }

    private void OnFolderIconStyleChanged()
    {
        if (!PreviewFileIcon.IsVisible || ViewModel?.SelectedEntries is not { Count: 1 } selected
            || !selected[0].DetailsIconSource.IsDirectory) return;
        PreviewFileIcon.Source = new MacExplorer.Converters.FileEntryToIconConverter()
            .Convert(selected[0].DetailsIconSource, typeof(IImage), 128,
                System.Globalization.CultureInfo.InvariantCulture) as IImage;
    }

    private void ShowPreviewBadge(string text)
    {
        if (text.EndsWith(" 预览", StringComparison.Ordinal))
            SetLocalized(PreviewKindText, TextBlock.TextProperty, "{0} 预览", text[..^3]);
        else SetLocalized(PreviewKindText, TextBlock.TextProperty, text);
        PreviewKindBadge.IsVisible = true;
    }

    private static bool HasUnicodeBom(byte[] bytes) => bytes.Length >= 2 &&
        ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF));

    private static TextPreviewResult BuildTextPreview(byte[] bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scanLength = Math.Min(bytes.Length, 4096);
        for (var i = 0; i < scanLength; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bytes[i] == 0 && !HasUnicodeBom(bytes))
                return new TextPreviewResult(true, string.Empty);
        }

        return new TextPreviewResult(false, DecodeText(bytes));
    }

    private static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        return new UTF8Encoding(false, false).GetString(bytes);
    }

    private readonly record struct TextPreviewResult(bool IsBinary, string Text);

    private readonly record struct PreviewSelectionIdentity(
        string FullPath,
        long Size,
        DateTime LastModified,
        bool IsDirectory)
    {
        public static PreviewSelectionIdentity From(FileSystemEntry entry)
            => new(entry.FullPath, entry.Size, entry.LastModified, entry.IsDirectory);
    }

    private sealed class PreviewLoadResult : IDisposable
    {
        private PreviewLoadResult()
        {
        }

        public string? Placeholder { get; private init; }
        public bool CanRetry { get; private init; }
        public string? Text { get; private init; }
        public string? Badge { get; private init; }
        public MindMapDocument? MindMap { get; private init; }
        public global::Avalonia.Media.Imaging.Bitmap? Bitmap { get; set; }
        public string? OcrPath { get; private init; }
        public string? NativePath { get; private init; }
        public string? NativeExtension { get; private init; }
        public PreviewHostKind? NativeHostKind { get; private init; }

        public static PreviewLoadResult ForPlaceholder(string placeholder, bool canRetry = false)
            => new() { Placeholder = placeholder, CanRetry = canRetry };

        public static PreviewLoadResult ForText(string text, string badge)
            => new() { Text = text, Badge = badge };

        public static PreviewLoadResult ForMindMap(MindMapDocument document)
            => new() { MindMap = document };

        public static PreviewLoadResult ForNativeCandidate(string path, string extension, PreviewHostKind hostKind)
            => new() { NativePath = path, NativeExtension = extension, NativeHostKind = hostKind };

        public static PreviewLoadResult ForImage(
            global::Avalonia.Media.Imaging.Bitmap bitmap,
            string? badge,
            string? ocrPath = null)
            => new() { Bitmap = bitmap, OcrPath = ocrPath, Badge = badge };

        public void Dispose()
        {
            Bitmap?.Dispose();
            Bitmap = null;
        }
    }

    private static Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken)
        => Task.Run(() => File.Exists(path), cancellationToken);

    private static Task<long> GetFileLengthAsync(string path, CancellationToken cancellationToken)
        => Task.Run(() => new FileInfo(path).Length, cancellationToken);

    private static async Task<string?> TryResolveSmallOriginalImagePathAsync(
        FileSystemEntry entry,
        CancellationToken cancellationToken)
    {
        const long maxInlinePreviewBytes = 8L * 1024 * 1024;
        if (entry.IconKey != "file-image" || SvgThumbnailRenderer.Supports(PreviewFileClassifier.GetExtension(entry)))
            return null;

        try
        {
            var canRead = await Task.Run(() =>
            {
                if (!File.Exists(entry.FullPath))
                    return false;

                var info = new FileInfo(entry.FullPath);
                return info.Length > 0 && info.Length <= maxInlinePreviewBytes;
            }, cancellationToken);

            return canRead ? entry.FullPath : null;
        }
        catch
        {
            return null;
        }
    }

    private void ClearPanel()
    {
        CloseTagSuggestions();
        TagInput.Text = "";
        CancelQueuedPanelUpdate();
        _currentFilePath = null;
        _renderedTagPath = null;
        DetailsPanel.IsVisible = false;
        SelectedFileName.Text = string.Empty;
        SelectedFileSummary.Text = string.Empty;
        _selectedSystemTags.Clear();
        InfoPath.Text = "—";
        InfoSize.Text = "—";
        InfoType.Text = "—";
        InfoModified.Text = "—";
        InfoCreated.Text = "—";
        InfoAccessed.Text = "—";
        ResetHash();
        UpdateExifSection(null);
        ResetPreviewContent("选择文件以预览");
        CustomTagsPanel.Children.Clear();
        UpdateSystemTagCheckmarks();
    }

    // ── EXIF ──

    private void UpdateExifSection(ImageMetadata? image)
    {
        _displayedImageMetadata = image;
        ExifFieldsPanel.Children.Clear();
        if (image == null)
        {
            ExifNoDataLabel.IsVisible = true;
            return;
        }

        ExifNoDataLabel.IsVisible = false;
        var fields = new List<(string Label, string Value, string? SourceKey)>
        {
            ("尺寸", image.PixelWidth > 0 && image.PixelHeight > 0 ? $"{image.PixelWidth} × {image.PixelHeight}" : "", null),
            ("色彩空间", image.ColorSpace, nameof(ImageMetadata.ColorSpace)),
            ("制造商", image.CameraMake, nameof(ImageMetadata.CameraMake)),
            ("相机", image.CameraModel, nameof(ImageMetadata.CameraModel)),
            ("镜头", image.LensModel, nameof(ImageMetadata.LensModel)),
            ("焦距", image.FocalLength, nameof(ImageMetadata.FocalLength)),
            ("光圈", image.Aperture, nameof(ImageMetadata.Aperture)),
            ("曝光", image.ExposureTime, nameof(ImageMetadata.ExposureTime)),
            ("ISO", image.IsoSpeed, nameof(ImageMetadata.IsoSpeed)),
            ("白平衡", image.WhiteBalance, nameof(ImageMetadata.WhiteBalance)),
            ("闪光灯", image.Flash, nameof(ImageMetadata.Flash)),
            ("曝光程序", image.ExposureProgram, nameof(ImageMetadata.ExposureProgram)),
            ("测光模式", image.MeteringMode, nameof(ImageMetadata.MeteringMode)),
            ("拍摄日期", image.PhotoTakenDate?.ToString("yyyy-MM-dd HH:mm:ss") ?? "", nameof(ImageMetadata.PhotoTakenDate)),
        };

        if (image.Latitude != 0 || image.Longitude != 0)
        {
            fields.Add(("纬度", image.Latitude.ToString("F6", LocalizationService.Current?.Culture ?? System.Globalization.CultureInfo.CurrentCulture), nameof(ImageMetadata.Latitude)));
            fields.Add(("经度", image.Longitude.ToString("F6", LocalizationService.Current?.Culture ?? System.Globalization.CultureInfo.CurrentCulture), nameof(ImageMetadata.Longitude)));
            if (!string.IsNullOrEmpty(image.Altitude))
                fields.Add(("海拔", image.Altitude, nameof(ImageMetadata.Altitude)));
        }

        foreach (var (label, value, sourceKey) in fields)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var isXmpOnly = sourceKey != null && image.IsXmpOnly(sourceKey);
            var valueText = new TextBlock
            {
                [Grid.ColumnProperty] = 1,
                Classes = { "info-field-value" },
                Text = value,
                TextWrapping = TextWrapping.Wrap
            };
            ToolTip.SetTip(valueText, value);
            var rowGrid = new Grid
            {
                ColumnDefinitions = isXmpOnly
                    ? new ColumnDefinitions("72,*,Auto")
                    : new ColumnDefinitions("72,*"),
                Children =
                {
                    new TextBlock { Classes = { "info-field-label" }, Text = LocalizationText.Get(label) },
                    valueText
                }
            };
            if (isXmpOnly)
            {
                var xmpTip = LocalizationText.Get("仅存在于 XMP 元数据，标准 EXIF 中不含此字段");
                var badge = new Border
                {
                    [Grid.ColumnProperty] = 2,
                    Classes = { "info-source-badge" },
                    Child = new TextBlock
                    {
                        Classes = { "info-source-badge-text" },
                        Text = "XMP"
                    }
                };
                ToolTip.SetTip(badge, xmpTip);
                Avalonia.Automation.AutomationProperties.SetName(badge, xmpTip);
                rowGrid.Children.Add(badge);
            }
            ExifFieldsPanel.Children.Add(new Border
            {
                Classes = { "info-field-row" },
                Child = rowGrid
            });
        }
        ExifNoDataLabel.IsVisible = ExifFieldsPanel.Children.Count == 0;
    }

    // ── Tags (Apple Finder style) ──

    private void BuildSystemTags()
    {
        foreach (var (name, color) in FinderTagColors)
        {
            var tagBrush = Brush.Parse(color);
            var tagBtn = new AppButton
            {
                Classes = { "ghost", "system-tag-dot" },
                Tag = name
            };
            SetLocalized(tagBtn, ToolTip.TipProperty, name);

            // Checkmark overlay (hidden by default)
            var checkmark = AppTypography.BindFontSize(new TextBlock
            {
                Text = "✓",
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
                IsVisible = false,
                Tag = "check"
            }, AppTypography.IconGlyph);
            SetLocalized(tagBtn, global::Avalonia.Automation.AutomationProperties.NameProperty, "切换{0}标签", FileTagCatalog.FinderColors.First(tag => tag.Name == name).DisplayName);
            tagBtn.Content = new Border
            {
                Width = 14, Height = 14, Background = tagBrush, CornerRadius = new CornerRadius(7),
                Child = checkmark
            };
            tagBtn.Click += OnSystemTagClick;
            SystemTagsPanel.Children.Add(tagBtn);
        }
    }

    private void UpdateSystemTagSelection(IReadOnlyList<string> selectedTags)
    {
        _selectedSystemTags.Clear();
        foreach (var tag in selectedTags)
        {
            if (FileTagCatalog.TryGetFinderColor(tag, out var colorTag))
                _selectedSystemTags.Add(colorTag.Name);
        }
        UpdateSystemTagCheckmarks();
    }

    private void UpdateSystemTagCheckmarks()
    {
        foreach (var child in SystemTagsPanel.Children)
        {
            if (child is Button btn && btn.Tag is string name && btn.Content is Border { Child: TextBlock check })
            {
                check.IsVisible = _selectedSystemTags.Contains(name);
                SetLocalized(btn, global::Avalonia.Automation.AutomationProperties.ItemStatusProperty, check.IsVisible ? "已选中" : "未选中");
            }
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _memoryLifetime?.SetState(DiagnosticObjectState.Attached);
        base.OnAttachedToVisualTree(e);
        _language = LocalizationService.Current;
        SvgIconCache.FolderStyleChanged += OnFolderIconStyleChanged;
        if (_language != null) _language.LanguageChanged += RefreshLocalizedDetails;
        RefreshLocalizedDetails();
        if (_fileTagService != null) _fileTagService.TagsChanged += OnFileTagsChanged;

        _hostMainWindow = TopLevel.GetTopLevel(this) as MainWindow;
        _hostAppWindow = TopLevel.GetTopLevel(this) as AppWindow;
        _hostDialogHost = _hostAppWindow?.GetVisualDescendants().OfType<DialogHost>().FirstOrDefault();
        _hostSubscription = SubscriptionAccess.Current;
        if (_hostMainWindow != null) _hostMainWindow.InfoPanelPreviewOcclusionChanged += UpdateNativePreviewOcclusion;
        if (_hostAppWindow != null) _hostAppWindow.PropertyChanged += OnHostWindowPropertyChanged;
        if (_hostDialogHost != null) _hostDialogHost.PropertyChanged += OnHostWindowPropertyChanged;
        if (_hostSubscription != null) _hostSubscription.Changed += UpdateNativePreviewOcclusion;
        TagSuggestionsPopup.Opened += OnTagPopupOcclusionChanged;
        TagSuggestionsPopup.Closed += OnTagPopupOcclusionChanged;
        ActualThemeVariantChanged += OnInfoPanelThemeChanged;
        SizeChanged += OnInfoPanelSizeChanged;
        PropertyChanged += OnInfoPanelVisibilityChanged;
        UpdateCollapsedPreviewMaxHeight();
        UpdateNativePreviewOcclusion();
        if (_pendingNativePreviewOnAttach
            || (IsPanelActive
                && IsLivePreviewEnabled
                && ViewModel?.SelectedEntries is { Count: 1 } attachedSelection
                && !attachedSelection[0].IsDirectory
                && _nativePreviewView == null
                && _pluginPreview == null
                && _mindMapPreview == null
                && !PreviewImage.IsVisible
                && !PreviewText.IsVisible))
        {
            _pendingNativePreviewOnAttach = false;
            QueuePanelUpdate();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _memoryLifetime?.SetState(DiagnosticObjectState.Detached);
        if (_hostMainWindow != null) _hostMainWindow.InfoPanelPreviewOcclusionChanged -= UpdateNativePreviewOcclusion;
        if (_hostAppWindow != null) _hostAppWindow.PropertyChanged -= OnHostWindowPropertyChanged;
        if (_hostDialogHost != null) _hostDialogHost.PropertyChanged -= OnHostWindowPropertyChanged;
        if (_hostSubscription != null) _hostSubscription.Changed -= UpdateNativePreviewOcclusion;
        TagSuggestionsPopup.Opened -= OnTagPopupOcclusionChanged;
        TagSuggestionsPopup.Closed -= OnTagPopupOcclusionChanged;
        ActualThemeVariantChanged -= OnInfoPanelThemeChanged;
        SizeChanged -= OnInfoPanelSizeChanged;
        PropertyChanged -= OnInfoPanelVisibilityChanged;
        _hostMainWindow = null;
        _hostAppWindow = null;
        _hostDialogHost = null;
        _hostSubscription = null;
        CancelQueuedPanelUpdate();
        CancelPanelLoad();
        ClearNativePreview();
        ClearMindMapPreview();
        _previewCoordinator.NotifyPreviewClosed();
        CloseTagSuggestions();
        if (_language != null) _language.LanguageChanged -= RefreshLocalizedDetails;
        SvgIconCache.FolderStyleChanged -= OnFolderIconStyleChanged;
        _language = null;
        if (_fileTagService != null) _fileTagService.TagsChanged -= OnFileTagsChanged;
        _tagReadGeneration++;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnHostWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == AppWindow.IsModalInteractionBlockedProperty
            || e.Property == AppWindow.IsUpgradeOpenProperty
            || e.Property == IsVisibleProperty
            || e.Property == Window.WindowStateProperty)
            UpdateNativePreviewOcclusion();
    }

    private void OnTagPopupOcclusionChanged(object? sender, EventArgs e) => UpdateNativePreviewOcclusion();

    private void OnInfoPanelVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) UpdateNativePreviewOcclusion();
    }

    private void OnInfoPanelThemeChanged(object? sender, EventArgs e)
        => _nativePreviewView?.UpdateAppearance(ActualThemeVariant == ThemeVariant.Dark, cornerRadius: 8);

    private void OnInfoPanelSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!_isPreviewExpanded) UpdateCollapsedPreviewMaxHeight();
        if (_nativePreviewView != null)
            _nativePreviewView.UpdateViewport(
                PreviewImageArea.Bounds.Width,
                PreviewImageArea.Bounds.Height,
                TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0);
    }

    private void UpdateCollapsedPreviewMaxHeight()
    {
        if (_isPreviewExpanded) return;
        var cap = IsEmbeddedInColumnView ? 280.0 : 220.0;
        var target = Bounds.Height > 0 ? Math.Clamp(Bounds.Height * 0.42, 120.0, cap) : cap;
        PreviewImageArea.MaxHeight = target;
        PreviewImageArea.MinHeight = Math.Min(160.0, target);
    }

    private void UpdateNativePreviewOcclusion()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateNativePreviewOcclusion);
            return;
        }
        var occluded = _hostMainWindow?.IsInfoPanelPreviewOccluded == true
            || _hostAppWindow?.IsModalInteractionBlocked == true
            || _hostAppWindow?.IsUpgradeOpen == true
            || _hostAppWindow?.WindowState == WindowState.Minimized
            || _hostDialogHost?.IsVisible == true
            || TagSuggestionsPopup.IsOpen
            || ViewModel?.IsGalleryMode == true
            || !IsPanelActive
            || !IsVisible;
        _nativePreviewView?.SetOccluded(occluded);
    }

    private void OnFileTagsChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_currentFilePath != null && IsPanelActive)
        {
            _ = RefreshTagsAsync(_currentFilePath);
            _ = RefreshTagSuggestionsAsync();
        }
    });

    private void UpdateTagsFromMetadata(string filePath, IReadOnlyList<string> finderTags)
    {
        if (_fileTagService != null) _ = RefreshTagsAsync(filePath);
        else RenderTags(filePath, finderTags.Select(FileTagCatalog.NormalizeName).ToArray());
    }

    private async Task RefreshTagsAsync(string path)
    {
        if (_fileTagService == null) return;
        var generation = ++_tagReadGeneration;
        try
        {
            var tags = await _fileTagService.GetFileTagsAsync(path);
            // The service shares a versioned definitions snapshot with file reads.
            var definitions = await _fileTagService.GetSidebarTagsAsync();
            if (generation == _tagReadGeneration && path == _currentFilePath)
            {
                UpdateSystemTagNames(definitions);
                RenderTags(path, tags.Select(t => t.Name).ToArray());
            }
        }
        catch (Exception ex) { Debug.WriteLine($"Unable to refresh tags: {ex.Message}"); }
    }

    private void RenderTags(string filePath, IReadOnlyList<string> tags)
    {
        var customTags = tags.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(tag => !FileTagCatalog.TryGetFinderColor(tag, out _)).ToArray();
        var displayed = GetDisplayedFinderTags().Where(tag => !FileTagCatalog.TryGetFinderColor(tag, out _));
        // Metadata can refresh between pointer press and release; preserve unchanged buttons and focus.
        if (_renderedTagPath != filePath || !customTags.SequenceEqual(displayed, StringComparer.Ordinal))
        {
            CustomTagsPanel.Children.Clear();
            foreach (var tag in customTags) CustomTagsPanel.Children.Add(CreateTagChip(tag, filePath));
            _renderedTagPath = filePath;
        }
        UpdateSystemTagSelection(tags);
        _ = RefreshTagSuggestionsAsync();
    }

    private async Task ApplyTagChangeAsync(string path, string name, bool applied)
    {
        if (_fileTagService == null) return;
        try
        {
            var tag = (await _fileTagService.GetSidebarTagsAsync()).FirstOrDefault(t =>
                string.Equals(t.Name, FileTagCatalog.NormalizeName(name), StringComparison.OrdinalIgnoreCase))
                ?? new FileTag(name, FileTagCatalog.CustomTagColor, FileTagKind.Custom);
            var result = await _fileTagService.SetTagAsync([path], tag, applied);
            if (result.PendingFiles > 0 && ViewModel != null) ViewModel.StatusText = LocalizationText.Get("标签已保存，等待同步 Finder");
            await RefreshTagsAsync(path);
        }
        catch (Exception ex)
        {
            if (ViewModel != null) ViewModel.StatusText = LocalizationText.Get("标签操作失败：{0}", ex.Message);
        }
    }

    private Border CreateTagChip(string tag, string filePath)
    {
        var removeBtn = new AppButton
        {
            Content = new PathIcon
            {
                Data = Geometry.Parse(MacExplorer.Assets.Icons.Close),
                Width = 10, Height = 10
            },
            Classes = { "icon-action", "small" },
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        removeBtn.Classes.Add("ghost");
        SetLocalized(removeBtn, ToolTip.TipProperty, "移除标签“{0}”", tag);
        SetLocalized(removeBtn, global::Avalonia.Automation.AutomationProperties.NameProperty, "移除标签“{0}”", tag);

        var chip = new Border
        {
            Classes = { "info-tag-chip" },
            Child = new StackPanel
            {
                Orientation = global::Avalonia.Layout.Orientation.Horizontal,
                Spacing = 2,
                Children =
                {
                    AppTypography.BindFontSize(new TextBlock
                    {
                        Text = tag,
                        MaxWidth = 200,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
                        [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextSecondaryBrush")
                    }, AppTypography.Label),
                    removeBtn
                }
            }
        };
        ToolTip.SetTip(chip, tag);

        removeBtn.Click += (_, _) =>
        {
            CustomTagsPanel.Children.Remove(chip);
            _ = ApplyTagChangeAsync(filePath, tag, false);
        };

        return chip;
    }

    private void OnSystemTagClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tagName || ViewModel == null) return;
        if (ViewModel.SelectedEntries.Count != 1) return;
        var filePath = ViewModel.SelectedEntries[0].FullPath;

        // Toggle locally first for instant UI feedback
        if (_selectedSystemTags.Contains(tagName))
            _selectedSystemTags.Remove(tagName);
        else
            _selectedSystemTags.Add(tagName);

        UpdateSystemTagCheckmarks();

        _ = ApplyTagChangeAsync(filePath, tagName, _selectedSystemTags.Contains(tagName));
    }

    private void AddTag(string? name = null)
    {
        var text = FileTagCatalog.NormalizeName(name ?? TagInput.Text);
        if (string.IsNullOrEmpty(text) || ViewModel == null) return;
        if (ViewModel.SelectedEntries.Count != 1) return;

        var filePath = ViewModel.SelectedEntries[0].FullPath;
        if (filePath != _currentFilePath) return;
        CloseTagSuggestions();
        if (GetDisplayedFinderTags().Contains(text, StringComparer.OrdinalIgnoreCase))
        {
            TagInput.Text = "";
            return;
        }

        TagInput.Text = "";

        // Add to UI immediately
        if (FileTagCatalog.TryGetFinderColor(text, out _))
        {
            _selectedSystemTags.Add(text);
            UpdateSystemTagCheckmarks();
        }
        else CustomTagsPanel.Children.Add(CreateTagChip(text, filePath));
        _ = ApplyTagChangeAsync(filePath, text, true);
    }

    // ── Finder Tag Sync (via xattr) ──

    private List<string> GetDisplayedFinderTags()
    {
        var tags = new List<string>(_selectedSystemTags);
        foreach (var child in CustomTagsPanel.Children)
        {
            if (child is Border { Child: StackPanel panel }
                && panel.Children.FirstOrDefault() is TextBlock { Text: { } text }
                && !string.IsNullOrWhiteSpace(text))
            {
                tags.Add(text);
            }
        }

        return tags.Select(FileTagCatalog.NormalizeName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async void RetryPreview(object? sender, RoutedEventArgs e)
    {
        if (!IsLivePreviewEnabled || ViewModel?.SelectedEntries is not { Count: 1 } selected)
            return;
        App.Services?.GetService<IThumbnailService>()?.EvictFromCache(selected[0].FullPath);
        await ReloadLivePreviewAsync(_activationGeneration);
    }

    // ── Quick Actions ──

    private async void CopyPath(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedEntries.Count != 1) return;
        var clipboardService = App.Services.GetService<IClipboardService>();
        if (clipboardService != null)
            await clipboardService.CopyTextAsync(ViewModel.SelectedEntries[0].FullPath);
    }

    private void OpenInTerminal(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedEntries.Count != 1) return;
        var entry = ViewModel.SelectedEntries[0];
        var dir = entry.IsDirectory ? entry.FullPath : Path.GetDirectoryName(entry.FullPath);
        if (dir == null) return;
        try
        {
            Process.Start(new ProcessStartInfo("open", $"-a Terminal \"{dir}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void CompressFile(object? sender, RoutedEventArgs e)
    {
        ViewModel?.ShowCompressDialog();
    }

    internal static async Task SaveOcrSnapshotAsync(global::Avalonia.Media.Imaging.Bitmap preview,
        string path, CancellationToken token)
    {
        var size = preview.PixelSize;
        var format = preview.Format == global::Avalonia.Platform.PixelFormat.Rgba8888
            ? SkiaSharp.SKColorType.Rgba8888 : SkiaSharp.SKColorType.Bgra8888;
        using var pixels = new SkiaSharp.SKBitmap(size.Width, size.Height, format, SkiaSharp.SKAlphaType.Premul);
        preview.CopyPixels(new PixelRect(size), pixels.GetPixels(), pixels.ByteCount, pixels.RowBytes);
        await Task.Run(() =>
        {
            using var encoded = pixels.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90) ?? throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            encoded.SaveTo(output);
        }, token).ConfigureAwait(false);
    }

    private async void CopyImageText(object? sender, RoutedEventArgs e)
    {
        var previewPath = _ocrPreviewPath;
        if (_imageAnalysisService == null || PreviewImage.Source is not global::Avalonia.Media.Imaging.Bitmap preview)
            return;

        var generation = _previewRequestGeneration;
        _ocrCts?.Cancel();
        _ocrCts?.Dispose();
        _ocrCts = new CancellationTokenSource();
        var token = _ocrCts.Token;
        string? tempPath = null;
        CopyImageTextBtn.IsEnabled = false;
        SetLocalized(CopyImageTextBtn, Button.ContentProperty, "正在识别…");

        try
        {
            var targetPath = previewPath;
            if (string.IsNullOrEmpty(targetPath) || !await Task.Run(() => File.Exists(targetPath), token))
            {
                if (generation != _previewRequestGeneration || !IsLivePreviewEnabled ||
                    !ReferenceEquals(PreviewImage.Source, preview)) return;
                token.ThrowIfCancellationRequested();
                // The cache may have been evicted. Snapshot the displayed pixels before the UI can dispose them.
                tempPath = Path.Combine(Path.GetTempPath(), $"macexplorer-ocr-{Guid.NewGuid():N}.png");
                await SaveOcrSnapshotAsync(preview, tempPath, token);
                targetPath = tempPath;
            }
            if (generation != _previewRequestGeneration || token.IsCancellationRequested || !IsLivePreviewEnabled) return;
            var result = await _imageAnalysisService.AnalyzeImageAsync(targetPath, token);
            if (generation != _previewRequestGeneration || token.IsCancellationRequested || !IsLivePreviewEnabled) return;

            var text = string.Join(Environment.NewLine,
                result.RecognizedTexts
                    .Select(item => item.Text.Trim())
                    .Where(item => !string.IsNullOrWhiteSpace(item)));
            if (string.IsNullOrWhiteSpace(text))
            {
                SetLocalized(CopyImageTextBtn, Button.ContentProperty, "未识别到文字");
                return;
            }

            if (_clipboardService == null)
            {
                SetLocalized(CopyImageTextBtn, Button.ContentProperty, "无法访问剪贴板");
                return;
            }

            await _clipboardService.CopyTextAsync(text);
            SetLocalized(CopyImageTextBtn, Button.ContentProperty, "已复制 {0} 行", result.RecognizedTexts.Count);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            if (generation == _previewRequestGeneration)
                SetLocalized(CopyImageTextBtn, Button.ContentProperty, "识别失败");
        }
        finally
        {
            if (tempPath != null)
            {
                try { File.Delete(tempPath); }
                catch { }
            }

            if (generation == _previewRequestGeneration && !token.IsCancellationRequested)
            {
                await Task.Delay(1600);
                if (generation == _previewRequestGeneration)
                {
                    CopyImageTextBtn.IsEnabled = true;
                    SetLocalized(CopyImageTextBtn, Button.ContentProperty, "复制图片文字");
                }
            }
        }
    }

    private void TogglePreviewExpanded(object? sender, RoutedEventArgs e)
    {
        SetPreviewExpanded(!_isPreviewExpanded, notify: true);
    }

    public void RestorePreviewExpanded(bool expanded)
        => SetPreviewExpanded(expanded, notify: false);

    private void SetPreviewExpanded(bool expanded, bool notify)
    {
        _isPreviewExpanded = expanded;
        DetailsPanel.IsVisible = !expanded && ViewModel?.SelectedEntries.Count == 1;
        SetLocalized(PanelTitle, TextBlock.TextProperty, _isPreviewExpanded ? "文件预览" : "信息");
        SetLocalized(ExpandPreviewBtn, ToolTip.TipProperty, _isPreviewExpanded ? "收起预览" : "展开预览");
        SetLocalized(ExpandPreviewBtn, global::Avalonia.Automation.AutomationProperties.NameProperty, _isPreviewExpanded ? "收起预览" : "展开预览");
        ExpandPreviewIcon.Data = Geometry.Parse(_isPreviewExpanded
            ? MacExplorer.Assets.Icons.CollapsePreview
            : MacExplorer.Assets.Icons.ExpandPreview);
        if (expanded)
        {
            InfoPanelLayoutGrid.RowDefinitions[1].Height = new GridLength(1, GridUnitType.Star);
            InfoPanelLayoutGrid.RowDefinitions[2].Height = new GridLength(0);
            MetadataScrollViewer.IsVisible = false;
            PreviewPinnedContainer.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            PreviewImageArea.MaxHeight = double.PositiveInfinity;
            PreviewImageArea.MinHeight = 160;
        }
        else
        {
            InfoPanelLayoutGrid.RowDefinitions[1].Height = GridLength.Auto;
            InfoPanelLayoutGrid.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
            MetadataScrollViewer.IsVisible = true;
            PreviewPinnedContainer.RowDefinitions[0].Height = GridLength.Auto;
            UpdateCollapsedPreviewMaxHeight();
        }
        if (notify)
            PreviewExpandedChanged?.Invoke(this, _isPreviewExpanded);
    }

    public void CompletePreviewTransition(bool expanded)
    {
        if (_isPreviewExpanded != expanded) return;
        DetailsPanel.IsVisible = !expanded && ViewModel?.SelectedEntries.Count == 1;
    }

    public void SetExpandedChrome(bool expanded)
    {
        if (IsEmbeddedInColumnView)
        {
            InfoPanelRoot.Classes.Add("embedded");
            InfoPanelRoot.Classes.Remove("expanded");
            return;
        }
        InfoPanelRoot.Classes.Set("expanded", expanded);
        InfoPanelShadow.Classes.Set("expanded", expanded);
    }

    // ── Close ──

    private void ClosePanel(object? sender, RoutedEventArgs e)
    {
        if (_isPreviewExpanded)
            SetPreviewExpanded(false, notify: true);
        if (ViewModel != null)
            ViewModel.IsInfoPanelVisible = false;
        ClearPanel();
        _previewCoordinator.NotifyPreviewClosed();
    }
}
