using MacExplorer.Services.Subscriptions;
using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.Logging;

namespace MacExplorer.ViewModels;

public partial class AiViewModel : ObservableObject
{
    private readonly IAiTagService? _aiTagService;
    private readonly IThumbnailService? _thumbnailService;
    private readonly IFileService? _fileService;
    private readonly IImageAnalysisService? _imageAnalysisService;
    private readonly IBackgroundTaskManager? _taskManager;
    internal Guid? TaskOriginId { get; set; }
    private readonly ISettingsService? _settingsService;
    private readonly Microsoft.Extensions.Logging.ILogger<AiViewModel>? _logger;

    private readonly PdfAnalysisService? _pdfAnalysisService;
    private readonly bool _isAnalysisSupported;
    private readonly object _analysisLock = new();
    private CancellationTokenSource? _analysisCancellation;

    private const string SettingKeyAiEnabled = "ai_analysis_enabled";
    internal static bool IsSupportedOnCurrentPlatform => !OperatingSystem.IsWindows();

    private string? _currentTextSearchQuery;
    private int _textSearchGeneration;

    private static readonly HashSet<string> ImageExtensionsForAi = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tiff", ".tif",
        ".webp", ".heic", ".heif", ".dng", ".cr2", ".cr3", ".nef", ".arw"
    };

    [ObservableProperty]
    private bool _isAiView;

    [ObservableProperty]
    private AiViewMode _aiViewMode;

    [ObservableProperty]
    private int? _currentFaceClusterId;

    [ObservableProperty]
    private string? _currentAiContextLabel;

    [ObservableProperty]
    private bool _isAiAnalysisEnabled = IsSupportedOnCurrentPlatform;

    public ObservableCollection<FaceCluster> FaceClusters { get; } = [];
    public ObservableCollection<AiCategory> AiCategories { get; } = [];
    public ObservableCollection<AiCategory> TextTokens { get; } = [];

    public AiViewModel(
        IAiTagService? aiTagService = null,
        IThumbnailService? thumbnailService = null,
        IFileService? fileService = null,
        IImageAnalysisService? imageAnalysisService = null,
        IBackgroundTaskManager? taskManager = null,
        ISettingsService? settingsService = null,
        Microsoft.Extensions.Logging.ILogger<AiViewModel>? logger = null,
        PdfAnalysisService? pdfAnalysisService = null,
        bool? isAnalysisSupported = null)
    {
        _aiTagService = aiTagService;
        _thumbnailService = thumbnailService;
        _fileService = fileService;
        _imageAnalysisService = imageAnalysisService;
        _taskManager = taskManager;
        _settingsService = settingsService;
        _logger = logger;
        _pdfAnalysisService = pdfAnalysisService;
        _isAnalysisSupported = isAnalysisSupported ?? IsSupportedOnCurrentPlatform;

        // Load persisted AI analysis enabled state (disabled on unsupported platforms such as Windows)
        _isAiAnalysisEnabled = _isAnalysisSupported && (_settingsService?.Get(SettingKeyAiEnabled, true) ?? true);
    }

    partial void OnIsAiAnalysisEnabledChanged(bool value)
    {
        if (!_isAnalysisSupported)
        {
            if (value)
            {
                IsAiAnalysisEnabled = false;
                return;
            }
            lock (_analysisLock) _analysisCancellation?.Cancel();
            _pdfAnalysisService?.CancelPending();
            return;
        }
        _settingsService?.Set(SettingKeyAiEnabled, value);
        if (!value)
        {
            lock (_analysisLock) _analysisCancellation?.Cancel();
            _pdfAnalysisService?.CancelPending();
        }
    }

    [RelayCommand]
    public async Task NavigateToAiViewAsync(AiViewMode mode)
        => await NavigateToAsync(AiPathHelper.GetTopLevelPath(mode));

    [RelayCommand]
    public async Task NavigateToFaceClusterAsync(int clusterId)
        => await NavigateToAsync($"{VirtualPath.AiFacePrefix}{clusterId}");

    public async Task NavigateToAiCategoryAsync(string tagType, string tagValue)
        => await NavigateToAsync($"{VirtualPath.AiPrefix}{tagType}:{tagValue}");

    public async Task NavigateToAsync(string sentinelPath)
    {
        if (!FeatureAccess.TryUse(FeatureAccess.ForPath(sentinelPath))) return;
        FeatureAccess.Require(FeatureAccess.ForPath(sentinelPath));
        if (_aiTagService == null) return;
        var info = AiPathHelper.Parse(sentinelPath);

        // Clear saved text search query whenever navigating to an AI route
        Interlocked.Increment(ref _textSearchGeneration);
        SetCurrentTextSearchQuery(null);
        IsAiView = true;
        AiViewMode = info.Mode;

        try
        {
            if (info.IsTopLevel)
            {
                CurrentFaceClusterId = null;
                CurrentAiContextLabel = null;
                await LoadAiTopLevelAsync(info.Mode);
            }
            else if (info.IsFaceDetail)
            {
                // Ensure FaceClusters is populated (e.g. when navigating directly from search)
                if (FaceClusters.Count == 0 && _aiTagService != null)
                {
                    var clusters = await _aiTagService.GetAllFaceClustersAsync();
                    FaceClusters.Clear();
                    foreach (var c in clusters) FaceClusters.Add(c);
                }
                await LoadFaceClusterEntriesAsync(info.FaceClusterId!.Value);
            }
            else
            {
                CurrentFaceClusterId = null;
                CurrentAiContextLabel = info.TagValue;
                await LoadAiCategoryEntriesAsync(info.TagType!, info.TagValue!);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to navigate AI view");
            throw;
        }
    }

    private static Task RunOnUiThreadAsync(Action action)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private static void PostOnUiThread(Action action)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            action();
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(action);
    }

    public Task HandleAiNavigationAsync(
        string sentinelPath,
        Action<string> setCurrentPath,
        Action updateBreadcrumbs,
        Action<ObservableCollection<FileSystemEntry>> applyEntries,
        Action<string> setStatus,
        Action<bool> setLoading,
        Action? onEntriesUpdated = null)
        => HandleAiNavigationAsync(
            sentinelPath,
            setCurrentPath,
            updateBreadcrumbs,
            applyEntries,
            setStatus,
            setLoading,
            onEntriesUpdated,
            canCommit: null);

    internal async Task HandleAiNavigationAsync(
        string sentinelPath,
        Action<string> setCurrentPath,
        Action updateBreadcrumbs,
        Action<ObservableCollection<FileSystemEntry>> applyEntries,
        Action<string> setStatus,
        Action<bool> setLoading,
        Action? onEntriesUpdated,
        Func<bool>? canCommit)
    {
        FeatureAccess.Require(FeatureAccess.ForPath(sentinelPath));
        if (_aiTagService == null) return;
        bool CanCommit() => canCommit?.Invoke() ?? true;
        if (!CanCommit()) return;
        var info = AiPathHelper.Parse(sentinelPath);

        Interlocked.Increment(ref _textSearchGeneration);

        await RunOnUiThreadAsync(() =>
        {
            if (!CanCommit()) return;
            SetCurrentTextSearchQuery(null);
            setCurrentPath(sentinelPath);
            IsAiView = true;
            AiViewMode = info.Mode;
            setLoading(true);
        });
        if (!CanCommit()) return;

        try
        {
            if (info.IsTopLevel)
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (!CanCommit()) return;
                    CurrentFaceClusterId = null;
                    CurrentAiContextLabel = null;
                });
                if (!CanCommit()) return;
                await LoadAiTopLevelAsync(info.Mode, applyEntries, setStatus, onEntriesUpdated, canCommit);
            }
            else if (info.IsFaceDetail)
            {
                if (FaceClusters.Count == 0 && _aiTagService != null)
                {
                    var clusters = await _aiTagService.GetAllFaceClustersAsync();
                    if (!CanCommit()) return;
                    await RunOnUiThreadAsync(() =>
                    {
                        if (!CanCommit()) return;
                        FaceClusters.Clear();
                        foreach (var c in clusters) FaceClusters.Add(c);
                    });
                }
                if (!CanCommit()) return;
                await LoadFaceClusterEntriesAsync(info.FaceClusterId!.Value, applyEntries, setStatus);
            }
            else
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (!CanCommit()) return;
                    CurrentFaceClusterId = null;
                    CurrentAiContextLabel = info.TagValue;
                });
                if (!CanCommit()) return;
                await LoadAiCategoryEntriesAsync(info.TagType!, info.TagValue!, applyEntries, setStatus);
            }

            if (!CanCommit()) return;
            await RunOnUiThreadAsync(() =>
            {
                if (!CanCommit()) return;
                updateBreadcrumbs();
            });
        }
        catch (Exception ex)
        {
            if (!CanCommit()) return;
            await RunOnUiThreadAsync(() =>
            {
                if (!CanCommit()) return;
                setStatus($"加载 AI 视图失败: {ex.Message}");
            });
        }
        finally
        {
            if (CanCommit())
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (CanCommit()) setLoading(false);
                });
            }
        }
    }

    public Task LoadAiTopLevelAsync(
        AiViewMode mode,
        Action<ObservableCollection<FileSystemEntry>>? applyEntries = null,
        Action<string>? setStatus = null,
        Action? onEntriesUpdated = null)
        => LoadAiTopLevelAsync(mode, applyEntries, setStatus, onEntriesUpdated, canCommit: null);

    internal async Task LoadAiTopLevelAsync(
        AiViewMode mode,
        Action<ObservableCollection<FileSystemEntry>>? applyEntries,
        Action<string>? setStatus,
        Action? onEntriesUpdated,
        Func<bool>? canCommit)
    {
        bool CanCommit() => canCommit?.Invoke() ?? true;
        if (!CanCommit()) return;

        switch (mode)
        {
            case AiViewMode.People:
                if (_aiTagService == null) return;
                var clusters = await _aiTagService.GetAllFaceClustersAsync();
                if (!CanCommit()) return;
                var peopleEntries = clusters.Select(CreateVirtualEntry).ToList();
                await RunOnUiThreadAsync(() =>
                {
                    if (!CanCommit()) return;
                    FaceClusters.Clear();
                    foreach (var c in clusters) FaceClusters.Add(c);
                    applyEntries?.Invoke(new ObservableCollection<FileSystemEntry>(peopleEntries));
                    setStatus?.Invoke($"{clusters.Count} 个人物");
                });
                if (CanCommit())
                    _ = ResolveFaceThumbnailsAsync(clusters, peopleEntries, onEntriesUpdated);
                break;

            case AiViewMode.Categories:
                if (_aiTagService == null) return;
                var allCats = new List<AiCategory>();
                foreach (var type in new[] { "scene", "object", "animal" })
                {
                    if (!CanCommit()) return;
                    var cats = await _aiTagService.GetCategoriesByTypeAsync(type);
                    allCats.AddRange(cats);
                }
                if (!CanCommit()) return;
                var catEntries = allCats.Select(CreateVirtualEntry).ToList();
                await RunOnUiThreadAsync(() =>
                {
                    if (!CanCommit()) return;
                    AiCategories.Clear();
                    foreach (var c in allCats) AiCategories.Add(c);
                    applyEntries?.Invoke(new ObservableCollection<FileSystemEntry>(catEntries));
                    setStatus?.Invoke($"{allCats.Count} 个分类");
                });
                break;

            case AiViewMode.Locations:
                if (_aiTagService == null) return;
                var locations = await _aiTagService.GetCategoriesByTypeAsync("location");
                if (!CanCommit()) return;
                var locEntries = locations
                    .OrderByDescending(l => l.FileCount)
                    .Select(CreateVirtualEntry).ToList();
                await RunOnUiThreadAsync(() =>
                {
                    if (!CanCommit()) return;
                    AiCategories.Clear();
                    foreach (var l in locations) AiCategories.Add(l);
                    applyEntries?.Invoke(new ObservableCollection<FileSystemEntry>(locEntries));
                    setStatus?.Invoke($"{locations.Count} 个地点");
                });
                break;

            case AiViewMode.Dates:
                if (_aiTagService == null) return;
                var dates = await _aiTagService.GetCategoriesByTypeAsync("date");
                if (!CanCommit()) return;
                var dateEntries = dates
                    .OrderByDescending(d => d.TagValue)
                    .Select(CreateVirtualEntry).ToList();
                await RunOnUiThreadAsync(() =>
                {
                    if (!CanCommit()) return;
                    AiCategories.Clear();
                    foreach (var d in dates) AiCategories.Add(d);
                    applyEntries?.Invoke(new ObservableCollection<FileSystemEntry>(dateEntries));
                    setStatus?.Invoke($"{dates.Count} 个日期");
                });
                break;

            case AiViewMode.TextSearch:
                var topLevelGeneration = Interlocked.Increment(ref _textSearchGeneration);
                bool CanCommitTextTopLevel() =>
                    Volatile.Read(ref _textSearchGeneration) == topLevelGeneration
                    && CanCommit();
                if (!CanCommitTextTopLevel()) return;
                await RunOnUiThreadAsync(() =>
                {
                    if (!CanCommitTextTopLevel()) return;
                    SetCurrentTextSearchQuery(null);
                    CurrentAiContextLabel = null;
                });
                IReadOnlyList<AiCategory> tokens = _aiTagService != null
                    ? await _aiTagService.GetPopularTextTagsAsync()
                    : [];
                if (!CanCommitTextTopLevel()) return;
                await RunOnUiThreadAsync(() =>
                {
                    if (!CanCommitTextTopLevel()) return;
                    SetCurrentTextSearchQuery(null);
                    CurrentAiContextLabel = null;
                    applyEntries?.Invoke(new ObservableCollection<FileSystemEntry>());
                    TextTokens.Clear();
                    foreach (var t in tokens) TextTokens.Add(t);
                    setStatus?.Invoke(TextTokens.Count > 0 ? $"{TextTokens.Count} 个热门文字标签" : "");
                });
                break;
        }
    }

    private async Task<FileSystemEntry?> ResolveEntryAsync(string path)
    {
        if (_fileService == null) return null;
        try { return await _fileService.GetEntryAsync(path); }
        catch (UnauthorizedAccessException) { return null; }
    }

    public async Task LoadFaceClusterEntriesAsync(int clusterId, Action<ObservableCollection<FileSystemEntry>>? applyEntries = null, Action<string>? setStatus = null)
    {
        if (_aiTagService == null || _fileService == null) return;
        var filePaths = await _aiTagService.GetFilePathsForClusterAsync(clusterId);
        var entries = new List<FileSystemEntry>();
        foreach (var p in filePaths)
        {
            var entry = await ResolveEntryAsync(p);
            if (entry != null) entries.Add(entry);
        }

        await Task.Run(() => Platforms.MacCatalyst.Services.MacDirectoryPackages.ConfirmAll(entries));
        CurrentFaceClusterId = clusterId;
        var cluster = FaceClusters.FirstOrDefault(c => c.Id == clusterId);
        CurrentAiContextLabel = cluster?.DisplayName ?? "未命名";
        applyEntries?.Invoke(new ObservableCollection<FileSystemEntry>(entries));
        setStatus?.Invoke($"{entries.Count} 张照片");
    }

    public async Task LoadAiCategoryEntriesAsync(string tagType, string tagValue, Action<ObservableCollection<FileSystemEntry>>? applyEntries = null, Action<string>? setStatus = null)
    {
        if (_aiTagService == null || _fileService == null) return;
        var filePaths = await _aiTagService.GetFilePathsForCategoryAsync(tagType, tagValue);
        var entries = new List<FileSystemEntry>();
        foreach (var p in filePaths)
        {
            var entry = await ResolveEntryAsync(p);
            if (entry != null) entries.Add(entry);
        }

        await Task.Run(() => Platforms.MacCatalyst.Services.MacDirectoryPackages.ConfirmAll(entries));
        CurrentAiContextLabel = tagValue;
        applyEntries?.Invoke(new ObservableCollection<FileSystemEntry>(entries));
        setStatus?.Invoke($"找到 {entries.Count} 项");
    }

    public async Task RenameFaceClusterAsync(int clusterId, string name)
    {
        if (_aiTagService == null) return;
        try
        {
            await _aiTagService.SetClusterNameAsync(clusterId, name);

            // Update in-memory FaceClusters
            var cluster = FaceClusters.FirstOrDefault(c => c.Id == clusterId);
            if (cluster != null)
                cluster.DisplayName = name;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to rename face cluster {ClusterId}", clusterId);
            throw;
        }
    }

    public Task SearchAiTagsAsync(
        string query,
        Action<ObservableCollection<FileSystemEntry>> applyEntries,
        Action<string> setStatus)
        => SearchAiTagsAsync(query, applyEntries, setStatus, canCommit: null, cancellationToken: default);

    internal async Task SearchAiTagsAsync(
        string query,
        Action<ObservableCollection<FileSystemEntry>> applyEntries,
        Action<string> setStatus,
        Func<bool>? canCommit,
        CancellationToken cancellationToken = default)
    {
        if (!FeatureAccess.TryUse(PremiumFeature.ContentSearch)) return;
        if (_aiTagService == null || string.IsNullOrWhiteSpace(query)) return;

        var searchGeneration = Interlocked.Increment(ref _textSearchGeneration);
        bool CanCommit() =>
            !cancellationToken.IsCancellationRequested
            && Volatile.Read(ref _textSearchGeneration) == searchGeneration
            && (canCommit?.Invoke() ?? true);

        if (!CanCommit()) return;

        try
        {
            var paths = await _aiTagService.SearchByTagAsync(query);
            if (!CanCommit()) return;

            var entries = new List<FileSystemEntry>();
            foreach (var path in paths)
            {
                if (!CanCommit()) return;
                var entry = await ResolveEntryAsync(path);
                if (!CanCommit()) return;
                if (entry != null) entries.Add(entry);
            }

            await Task.Run(() => Platforms.MacCatalyst.Services.MacDirectoryPackages.ConfirmAll(entries), cancellationToken);
            if (!CanCommit()) return;

            await RunOnUiThreadAsync(() =>
            {
                if (!CanCommit()) return;
                SetCurrentTextSearchQuery(query);
                CurrentAiContextLabel = $"搜索: {query}";
                applyEntries(new ObservableCollection<FileSystemEntry>(entries));
                if (CanCommit())
                    setStatus($"AI 搜索 \"{query}\" — 找到 {entries.Count} 项");
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!CanCommit()) return;
            await RunOnUiThreadAsync(() =>
            {
                if (!CanCommit()) return;
                setStatus($"AI 搜索失败: {ex.Message}");
            });
        }
    }

    public string? CurrentTextSearchQuery => _currentTextSearchQuery;

    public void ClearTextSearchQuery()
    {
        Interlocked.Increment(ref _textSearchGeneration);
        SetCurrentTextSearchQuery(null);
        if (IsAiView && AiViewMode == AiViewMode.TextSearch)
            CurrentAiContextLabel = null;
    }

    private void SetCurrentTextSearchQuery(string? value)
        => SetProperty(ref _currentTextSearchQuery, value, nameof(CurrentTextSearchQuery));

    public Task TriggerImageAnalysisAsync(IReadOnlyList<FileSystemEntry> entries, string currentPath,
        CancellationToken cancellationToken = default)
    {
        if (!_isAnalysisSupported || !FeatureAccess.CanUse(PremiumFeature.AiClassification)) return Task.CompletedTask;
        return FeatureAccess.RunAcceptedAsync(PremiumFeature.AiClassification | PremiumFeature.ContentSearch, async () =>
            { await TriggerImageAnalysisCoreAsync(entries, currentPath, cancellationToken); return true; });
    }

    private async Task TriggerImageAnalysisCoreAsync(IReadOnlyList<FileSystemEntry> entries,
        string currentPath, CancellationToken cancellationToken)
    {
        if (_aiTagService == null || _taskManager == null || !AnalysisEnabled) return;
        if (!Path.IsPathRooted(currentPath)) return;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_analysisLock)
        {
            _analysisCancellation?.Cancel();
            _analysisCancellation = run;
        }
        var token = run.Token;
        try
        {
            var candidates = entries.Where(e => !e.IsDirectory && !e.IsVirtual
                && Path.IsPathRooted(e.FullPath)
                && (ImageExtensionsForAi.Contains(e.Extension) || IsPdf(e.FullPath))).ToList();
            var toAnalyze = await _aiTagService.GetUnanalyzedFilesAsync(
                candidates.Select(e => e.FullPath).ToList(),
                candidates.Select(e => e.LastModified.Ticks).ToList(), token);
            token.ThrowIfCancellationRequested();

            // Use all directory entries: filtered listings must not erase existing PDF tags.
            var currentPaths = new HashSet<string>(entries.Select(e => e.FullPath), StringComparer.Ordinal);
            var analyzedPaths = await _aiTagService.GetAnalyzedPathsInDirectoryAsync(currentPath, token);
            var deletedPaths = analyzedPaths.Where(p => !currentPaths.Contains(p) && !File.Exists(p)).ToList();
            token.ThrowIfCancellationRequested();
            if (deletedPaths.Count > 0)
                await _aiTagService.DeleteAnalysisForFilesAsync(deletedPaths);

            await Task.WhenAll(
                RunAnalysisBatchAsync(toAnalyze.Where(f => !IsPdf(f.Path)).ToList(), false, token),
                RunAnalysisBatchAsync(toAnalyze.Where(f => !UsesDocumentIndex && IsPdf(f.Path)).ToList(), true, token));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger?.LogError(ex, "AI analysis trigger failed"); }
        finally
        {
            lock (_analysisLock)
                if (ReferenceEquals(_analysisCancellation, run)) _analysisCancellation = null;
        }
    }

    private bool AnalysisEnabled => _isAnalysisSupported && IsAiAnalysisEnabled && (_settingsService?.Get(SettingKeyAiEnabled, true) ?? true);
    internal bool UsesDocumentIndex { get; set; }
    private static bool IsPdf(string path) => Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    private async Task RunAnalysisBatchAsync(List<(string Path, long ModifiedTicks)> files, bool pdf, CancellationToken ct)
    {
        if (files.Count == 0 || (pdf ? _pdfAnalysisService == null : _imageAnalysisService == null)) return;
        var title = pdf ? "PDF 文字分析" : "AI 图像分析";
        BackgroundTaskInfo task;
        using (FileTaskOrigin.Enter(TaskOriginId))
            task = _taskManager!.AddTask($"{title} 0/{files.Count}");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, task.Cts.Token);
        var token = linked.Token;
        var failures = new ConcurrentQueue<string>();
        const int failureSamples = 20;
        const int maxErrorCharacters = 2000;
        var failed = 0;
        var completed = 0;
        try
        {
            var queue = new ConcurrentQueue<(string Path, long ModifiedTicks)>(files);
            var workers = Enumerable.Range(0, pdf ? 1 : Math.Min(3, files.Count)).Select(_ => Task.Run(async () =>
            {
                while (queue.TryDequeue(out var file))
                {
                    token.ThrowIfCancellationRequested();
                    if (!AnalysisEnabled) throw new OperationCanceledException();
                    try
                    {
                        if (pdf)
                        {
                            var progress = new PdfTaskProgress(update =>
                            {
                                var label = $"PDF 文字分析 · {Path.GetFileName(file.Path)} · 第 {update.CompletedPages}/{update.TotalPages} 页";
                                _taskManager.UpdateProgress(task.Id,
                                    100.0 * (completed + (double)update.CompletedPages / update.TotalPages) / files.Count,
                                    file.Path, label);
                            });
                            await _pdfAnalysisService!.AnalyzeAsync(file.Path, file.ModifiedTicks, progress, token);
                        }
                        else
                        {
                            var result = await _imageAnalysisService!.AnalyzeImageAsync(file.Path, token);
                            token.ThrowIfCancellationRequested();
                            await _aiTagService!.SaveAnalysisResultAsync(file.Path, file.ModifiedTicks, result, token);
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested || !AnalysisEnabled) { throw; }
                    catch (Exception ex)
                    {
                        // Task history survives the batch. Keep a bounded diagnostic sample,
                        // rather than every file's potentially large parser error.
                        if (Interlocked.Increment(ref failed) <= failureSamples)
                        {
                            var message = ex.Message.Length > maxErrorCharacters
                                ? ex.Message[..maxErrorCharacters] + "…" : ex.Message;
                            failures.Enqueue($"{Path.GetFileName(file.Path)}：{message}");
                        }
                        _logger?.LogWarning(ex, "Analysis failed for {Path}", file.Path);
                    }
                    var count = Interlocked.Increment(ref completed);
                    _taskManager.UpdateProgress(task.Id, 100.0 * count / files.Count, file.Path, $"{title} {count}/{files.Count}");
                }
            }, token));
            await Task.WhenAll(workers);
            token.ThrowIfCancellationRequested();
            if (!pdf) await _aiTagService!.RunClusteringAsync();
            if (failed == 0) _taskManager.CompleteTask(task.Id);
            else
            {
                var detail = string.Join(Environment.NewLine, failures);
                if (failed > failureSamples)
                    detail += Environment.NewLine + LocalizationText.Get("analysis.more_failures", failed - failureSamples);
                _taskManager.FailTask(task.Id, $"{title}：{failed} 个文件失败", detail);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || !AnalysisEnabled)
        {
            var userCancelled = task.Cts.IsCancellationRequested;
            _taskManager.CancelTask(task.Id);
            // Directory refresh/navigation replaces automatic work without a user cancellation.
            if (!userCancelled) _taskManager.RemoveTask(task.Id);
        }
        catch (Exception ex) { _taskManager.FailTask(task.Id, ex.Message); }
    }

    // Reports inline, so delayed SynchronizationContext callbacks cannot overwrite a finished task.
    private sealed class PdfTaskProgress(Action<PdfAnalysisProgress> report) : IProgress<PdfAnalysisProgress>
    {
        public void Report(PdfAnalysisProgress value) => report(value);
    }

    private static FileSystemEntry CreateVirtualEntry(FaceCluster cluster) => new()
    {
        FullPath = $"{VirtualPath.AiFacePrefix}{cluster.Id}",
        Name = cluster.DisplayName ?? "未命名",
        IsDirectory = true,
        IconKey = "ai-face",
        ThumbnailUrl = cluster.FaceThumbnailUrl,
        Size = cluster.FaceCount,
        LastModified = cluster.UpdatedAt,
        Created = cluster.CreatedAt,
        IsVirtual = true,
        VirtualFolderType = "face",
        VirtualFolderKey = cluster.Id.ToString(),
        VirtualItemCount = cluster.FaceCount,
    };

    private static FileSystemEntry CreateVirtualEntry(AiCategory category) => new()
    {
        FullPath = $"{VirtualPath.AiPrefix}{category.TagType}:{category.TagValue}",
        Name = category.TagValue,
        IsDirectory = true,
        IconKey = $"ai-{category.TagType}",
        Size = category.FileCount,
        IsVirtual = true,
        VirtualFolderType = category.TagType,
        VirtualFolderKey = $"{category.TagType}:{category.TagValue}",
        VirtualItemCount = category.FileCount,
    };

    private static string GetAiTypeLabel(string virtualFolderType) => virtualFolderType switch
    {
        "face" => "人物",
        "scene" => "场景",
        "object" => "物品",
        "animal" => "动物",
        "location" => "地点",
        "date" => "日期",
        _ => virtualFolderType
    };

    public FileSystemEntry CreateVirtualEntryForRename(FaceCluster cluster, string newName) => new()
    {
        FullPath = $"{VirtualPath.AiFacePrefix}{cluster.Id}",
        Name = newName,
        IsDirectory = true,
        IconKey = "ai-face",
        ThumbnailUrl = cluster.FaceThumbnailUrl,
        Size = cluster.FaceCount,
        LastModified = cluster.UpdatedAt,
        Created = cluster.CreatedAt,
        IsVirtual = true,
        VirtualFolderType = "face",
        VirtualFolderKey = cluster.Id.ToString(),
        VirtualItemCount = cluster.FaceCount,
    };

    private async Task ResolveFaceThumbnailsAsync(IReadOnlyList<FaceCluster> clusters, IReadOnlyList<FileSystemEntry>? entries = null, Action? onUpdated = null)
    {
        if (_thumbnailService == null) return;
        foreach (var cluster in clusters)
        {
            if (string.IsNullOrEmpty(cluster.RepresentativeFacePath) || cluster.BoundingBoxW <= 0)
                continue;
            try
            {
                var bytes = await _thumbnailService.GetFaceCropAsync(
                    cluster.RepresentativeFacePath,
                    cluster.BoundingBoxX, cluster.BoundingBoxY,
                    cluster.BoundingBoxW, cluster.BoundingBoxH);
                if (bytes != null)
                {
                    var url = $"data:image/png;base64,{Convert.ToBase64String(bytes)}";
                    PostOnUiThread(() =>
                    {
                        cluster.FaceThumbnailUrl = url;
                        // Sync thumbnail back to the corresponding FileSystemEntry
                        var entry = entries?.FirstOrDefault(e => e.VirtualFolderKey == cluster.Id.ToString());
                        if (entry != null)
                        {
                            entry.ThumbnailUrl = url;
                            // Force binding re-evaluation so the converter returns the thumbnail
                            entry.RaiseIconBindingChanged();
                        }
                        onUpdated?.Invoke();
                    });
                }
            }
            catch (Exception ex) { _logger?.LogError(ex, "Failed to resolve face thumbnails"); }
        }
    }

    public void Reset()
    {
        Interlocked.Increment(ref _textSearchGeneration);
        SetCurrentTextSearchQuery(null);
        IsAiView = false;
        AiViewMode = AiViewMode.TextSearch;
        CurrentFaceClusterId = null;
        CurrentAiContextLabel = null;
        FaceClusters.Clear();
        AiCategories.Clear();
        TextTokens.Clear();
    }
}
