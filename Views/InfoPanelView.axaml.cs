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
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Preview;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class InfoPanelView : UserControl, IWorkspaceTabChangeAware
{
    public static readonly StyledProperty<bool> IsLivePreviewEnabledProperty =
        AvaloniaProperty.Register<InfoPanelView, bool>(nameof(IsLivePreviewEnabled));

    private static readonly HashSet<string> TextPreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".log", ".csv", ".tsv", ".json", ".jsonl", ".xml", ".yaml", ".yml",
        ".ini", ".conf", ".config", ".toml", ".properties", ".sh", ".zsh", ".bash", ".fish", ".ps1",
        ".cs", ".fs", ".vb", ".js", ".jsx", ".ts", ".tsx", ".html", ".htm", ".css", ".scss", ".less",
        ".py", ".rb", ".php", ".java", ".kt", ".kts", ".swift", ".m", ".mm", ".h", ".hpp", ".c", ".cpp",
        ".go", ".rs", ".sql", ".graphql", ".gql", "Dockerfile", ".gitignore", ".editorconfig"
    };
    private static readonly HashSet<string> DocumentPreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".pages", ".numbers", ".key", ".rtf", ".odt", ".ods", ".odp"
    };
    private const long MaxTextPreviewBytes = 2L * 1024 * 1024;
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
    private byte[]? _ocrPreviewBytes;
    private CancellationTokenSource? _ocrCts;
    private CancellationTokenSource? _panelUpdateDebounceCts;
    private Task? _previewLoadTask;
    private MindMapPreviewView? _mindMapPreview;
    private PreviewSelectionIdentity? _currentPreviewSelection;
    private bool _deferInitialUpdateForTabSwitch;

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
        _directorySizeLoader = directorySizeLoader ?? DirectorySizeCalculator.CalculateAsync;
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
        PreviewImageArea.IsVisible = !gallery;
        ExpandPreviewBtn.IsVisible = !gallery;
        if (gallery) ResetPreviewContent("选择文件以预览");
        if (viewModel == null || !IsPanelActive || viewModel.SelectedEntries.Count != 1)
        {
            ClearPanel();
            return;
        }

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
                        ApplyPreviewResult(result);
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
        var previewExtension = Path.GetExtension(entry.Name).ToLowerInvariant();
        var requestedPixels = isPreviewExpanded ? 1800 : 900;
        if ((MindMapReader.Supports(previewExtension) || previewExtension == ".emmx")
            && await BuildMindMapPreviewResultAsync(entry, viewModel, previewExtension, requestedPixels, cancellationToken)
                .ConfigureAwait(false) is { } mindMap)
            return mindMap;

        if (!await FileExistsAsync(entry.FullPath, cancellationToken).ConfigureAwait(false))
            return null;

        var extension = Path.GetExtension(entry.FullPath);
        var fileName = Path.GetFileName(entry.FullPath);
        if (TextPreviewExtensions.Contains(extension) || TextPreviewExtensions.Contains(fileName))
        {
            try
            {
                var fileLength = await GetFileLengthAsync(entry.FullPath, cancellationToken).ConfigureAwait(false);
                if (fileLength > MaxTextPreviewBytes)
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

        try
        {
            var thumbnailUrl = entry.ThumbnailUrl;
            var bytes = await TryGetPreviewBytesAsync(
                viewModel.GetPreviewThumbnailAsync(entry, requestedPixels, cancellationToken))
                .ConfigureAwait(false);
            bytes ??= await BuildFallbackPreviewBytesAsync(entry, thumbnailUrl, cancellationToken)
                .ConfigureAwait(false);
            if (bytes == null)
            {
                var isKnownFormat = DocumentPreviewExtensions.Contains(extension)
                    || (App.Services?.GetService<IThumbnailService>()?.IsImageFile(extension) ?? false);
                if (OperatingSystem.IsWindows()
                    && (DocumentPreviewExtensions.Contains(extension)
                        || FileIconResolver.ResolveIconKey(extension, fileName) == "file-video")
                    && (App.Services?.GetService<IQuickLookService>()?.IsAvailable ?? false))
                {
                    return PreviewLoadResult.ForPlaceholder(
                        LocalizationText.Get("preview.info.quicklook_hint"),
                        canRetry: false);
                }
                return PreviewLoadResult.ForPlaceholder(
                    isKnownFormat ? "系统无法为此文件生成预览" : "暂不支持此格式的预览",
                    canRetry: isKnownFormat);
            }

            var bitmap = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return BoundedImageDecoder.Decode(bytes, requestedPixels, cancellationToken)
                    ?? throw new InvalidDataException("Image exceeds preview decode limits or is unsupported.");
            }, cancellationToken).ConfigureAwait(false);

            string? badge = null;
            if (DocumentPreviewExtensions.Contains(extension))
                badge = extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                    ? "PDF 首页"
                    : $"{extension.TrimStart('.').ToUpperInvariant()} 预览";
            return PreviewLoadResult.ForImage(bitmap, bytes, badge);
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

    private static async Task<byte[]?> TryGetPreviewBytesAsync(Task<byte[]?> task)
    {
        try
        {
            return await task.ConfigureAwait(false);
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

    private void ApplyPreviewResult(PreviewLoadResult result)
    {
        if (!string.IsNullOrEmpty(result.Placeholder))
        {
            ShowFileIcon(result.Placeholder, result.CanRetry);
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
            PreviewImage.IsVisible = true;
            PreviewPlaceholder.IsVisible = false;
            _ocrPreviewBytes = result.OcrBytes;
            CopyImageTextBtn.IsVisible = _imageAnalysisService != null;
            if (!string.IsNullOrEmpty(result.Badge))
                ShowPreviewBadge(result.Badge);
        }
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
        ClearMindMapPreview();
        _ocrCts?.Cancel();
        _ocrCts?.Dispose();
        _ocrCts = null;
        _ocrPreviewBytes = null;
        CopyImageTextBtn.IsVisible = false;
        CopyImageTextBtn.IsEnabled = true;
        SetLocalized(CopyImageTextBtn, Button.ContentProperty, "复制图片文字");
        var imageToDispose = PreviewImage.Source as IDisposable;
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
        SetLocalized(PreviewPlaceholder, TextBlock.TextProperty, placeholder);
        PreviewPlaceholder.IsVisible = true;
    }

    private void ShowFileIcon(string reason, bool canRetry = false)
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

    private static async Task<byte[]?> BuildFallbackPreviewBytesAsync(
        FileSystemEntry entry,
        string? thumbnailUrl,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(thumbnailUrl))
        {
            var thumbnailBytes = await LoadThumbnailUrlBytesAsync(thumbnailUrl, cancellationToken)
                .ConfigureAwait(false);
            if (thumbnailBytes != null)
                return thumbnailBytes;
        }

        return await TryReadSmallOriginalImageAsync(entry, cancellationToken).ConfigureAwait(false);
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
        public byte[]? OcrBytes { get; private init; }

        public static PreviewLoadResult ForPlaceholder(string placeholder, bool canRetry = false)
            => new() { Placeholder = placeholder, CanRetry = canRetry };

        public static PreviewLoadResult ForText(string text, string badge)
            => new() { Text = text, Badge = badge };

        public static PreviewLoadResult ForMindMap(MindMapDocument document)
            => new() { MindMap = document };

        public static PreviewLoadResult ForImage(
            global::Avalonia.Media.Imaging.Bitmap bitmap,
            byte[] ocrBytes,
            string? badge)
            => new() { Bitmap = bitmap, OcrBytes = ocrBytes, Badge = badge };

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

    private static Task<byte[]?> LoadThumbnailUrlBytesAsync(
        string thumbnailUrl,
        CancellationToken cancellationToken)
    {
        return Task.Run(() => BoundedImageDecoder.ReadSourceAsync(thumbnailUrl, cancellationToken), cancellationToken);
    }

    private static async Task<byte[]?> TryReadSmallOriginalImageAsync(
        FileSystemEntry entry,
        CancellationToken cancellationToken)
    {
        const long maxInlinePreviewBytes = 8L * 1024 * 1024;
        if (entry.IconKey != "file-image" || SvgThumbnailRenderer.Supports(entry.Extension.ToLowerInvariant()))
            return null;

        try
        {
            var canRead = await Task.Run(() =>
            {
                if (!File.Exists(entry.FullPath))
                    return false;

                var info = new FileInfo(entry.FullPath);
                return info.Length <= maxInlinePreviewBytes;
            }, cancellationToken);

            if (!canRead) return null;

            return await File.ReadAllBytesAsync(entry.FullPath, cancellationToken);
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
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _memoryLifetime?.SetState(DiagnosticObjectState.Detached);
        CancelQueuedPanelUpdate();
        CancelPanelLoad();
        ClearMindMapPreview();
        CloseTagSuggestions();
        if (_language != null) _language.LanguageChanged -= RefreshLocalizedDetails;
        SvgIconCache.FolderStyleChanged -= OnFolderIconStyleChanged;
        _language = null;
        if (_fileTagService != null) _fileTagService.TagsChanged -= OnFileTagsChanged;
        _tagReadGeneration++;
        base.OnDetachedFromVisualTree(e);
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

    private async void CopyImageText(object? sender, RoutedEventArgs e)
    {
        if (_imageAnalysisService == null || _ocrPreviewBytes == null || _ocrPreviewBytes.Length == 0)
            return;

        _ocrCts?.Cancel();
        _ocrCts?.Dispose();
        _ocrCts = new CancellationTokenSource();
        var token = _ocrCts.Token;
        var generation = _previewRequestGeneration;
        var tempPath = Path.Combine(Path.GetTempPath(), $"macexplorer-ocr-{Guid.NewGuid():N}.png");
        CopyImageTextBtn.IsEnabled = false;
        SetLocalized(CopyImageTextBtn, Button.ContentProperty, "正在识别…");

        try
        {
            await File.WriteAllBytesAsync(tempPath, _ocrPreviewBytes, token);
            var result = await _imageAnalysisService.AnalyzeImageAsync(tempPath, token);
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
            try { File.Delete(tempPath); }
            catch { }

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
        PreviewImageArea.MaxHeight = expanded ? double.PositiveInfinity : 220;
        PreviewImageArea.MinHeight = expanded ? Math.Max(360, Bounds.Height - 76) : 160;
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
    }
}
