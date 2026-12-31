using Bitmap = Avalonia.Media.Imaging.Bitmap;
using FsEnum = System.IO.Enumeration;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Platforms.MacCatalyst.Services;

public class MacThumbnailService : IThumbnailService, IIdleMemoryCache, IMemoryDiagnosticSource
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".png", ".apng", ".gif", ".bmp", ".dib", ".tiff", ".tif", ".webp",
        ".heic", ".heif", ".heics", ".heifs", ".avif", ".avifs", ".jxl", ".jp2", ".j2k", ".jpf", ".jpx",
        ".ppm", ".pgm", ".pbm", ".pnm", ".pam", ".tga", ".dds", ".ico", ".icns", ".svg", ".svgz"
    };
    private static readonly HashSet<string> RawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".3fr", ".arw", ".bay", ".cr2", ".cr3", ".crw", ".dcr", ".dng",
        ".erf", ".fff", ".gpr", ".iiq", ".k25", ".kdc", ".mef", ".mos", ".mrw",
        ".nef", ".nrw", ".orf", ".pef", ".raf", ".raw", ".rw2", ".rwl",
        ".sr2", ".srf", ".srw", ".x3f"
    };
    private static readonly HashSet<string> AudioArtworkExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".m4b", ".aac", ".caf", ".aiff", ".aif", ".aifc", ".wav", ".wave", ".bwf", ".flac"
    };
    private static readonly HashSet<string> QuickLookExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Office, iWork and common publication formats. Availability still follows
        // the Quick Look generators installed on the user's Mac.
        ".pdf", ".doc", ".docx", ".docm", ".dot", ".dotx", ".xls", ".xlsx", ".xlsm", ".xlt", ".xltx",
        ".ppt", ".pptx", ".pptm", ".pps", ".ppsx", ".pot", ".potx", ".pages", ".numbers", ".key",
        ".rtf", ".odt", ".ott", ".ods", ".ots", ".odp", ".otp", ".epub", ".ibooks", ".pub", ".vsd", ".vsdx", ".one", ".onepkg",
        ".psd", ".psb",
        // Text, markup, subtitles, configuration and source files can use a
        // Quick Look text generator when one is available.
        ".txt", ".text", ".md", ".markdown", ".csv", ".tsv", ".log", ".json", ".jsonl", ".xml",
        ".yaml", ".yml", ".toml", ".ini", ".conf", ".config", ".properties", ".env", ".html", ".htm",
        ".mht", ".mhtml", ".webarchive", ".css", ".scss", ".less", ".rst", ".tex", ".adoc", ".asciidoc",
        ".org", ".nfo", ".srt", ".vtt", ".ass", ".ssa", ".lrc", ".cue", ".js", ".jsx", ".ts", ".tsx",
        ".swift", ".c", ".h", ".cpp", ".hpp", ".cs", ".fs", ".vb", ".java", ".kt", ".kts", ".py", ".rb",
        ".php", ".sh", ".zsh", ".bash", ".fish", ".ps1", ".sql", ".go", ".rs", ".lua", ".r", ".scala",
        ".groovy", ".dart", ".ex", ".exs", ".erl", ".pl", ".pm", ".vim", ".asm", ".s", ".f", ".f90", ".pas",
        ".d", ".zig", ".sol", ".vue", ".svelte", ".astro", ".ipynb", ".graphql", ".gql",
        // Audio/video thumbnails are delegated to macOS Quick Look. A missing
        // generator simply falls back to the existing generic file presentation.
        ".ogg", ".oga", ".opus", ".wma", ".amr",
        ".mp4", ".mov", ".m4v", ".avi", ".mkv", ".webm", ".wmv", ".flv",
        ".3gp", ".3g2", ".mpeg", ".mpg", ".mpe", ".mts", ".m2ts", ".m2t", ".mxf", ".mpv", ".ogv", ".dv", ".asf", ".rm", ".rmvb",
        ".vob", ".ts", ".m1v", ".m2v", ".dmg", ".iso"
    };

    MemoryDiagnosticState IMemoryDiagnosticSource.GetMemoryState()
    {
        if (!Monitor.TryEnter(_memorySync)) return new("thumbnail-bytes", 0, Owners: 0, Skipped: 1);
        try { return new("thumbnail-bytes", _memoryCache.Count, _memoryBytes); }
        finally { Monitor.Exit(_memorySync); }
    }

    private static readonly HashSet<string> SkiaFastImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".png", ".gif", ".bmp", ".dib", ".webp", ".ico"
    };
    private static readonly HashSet<string> TextAndCodeQuickLookExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".text", ".md", ".markdown", ".csv", ".tsv", ".log", ".json", ".jsonl", ".xml",
        ".yaml", ".yml", ".toml", ".ini", ".conf", ".config", ".properties", ".env", ".html", ".htm",
        ".css", ".scss", ".less", ".rst", ".tex", ".adoc", ".asciidoc",
        ".org", ".nfo", ".srt", ".vtt", ".ass", ".ssa", ".lrc", ".cue", ".js", ".jsx", ".ts", ".tsx",
        ".swift", ".c", ".h", ".cpp", ".hpp", ".cs", ".fs", ".vb", ".java", ".kt", ".kts", ".py", ".rb",
        ".php", ".sh", ".zsh", ".bash", ".fish", ".ps1", ".sql", ".go", ".rs", ".lua", ".r", ".scala",
        ".groovy", ".dart", ".ex", ".exs", ".erl", ".pl", ".pm", ".vim", ".asm", ".s", ".f", ".f90", ".pas",
        ".d", ".zig", ".sol", ".vue", ".svelte", ".astro", ".ipynb", ".graphql", ".gql"
    };
    private const int MaxFailedEntries = 4096;
    private const int QuickLookExtensionMissThreshold = 3;
    private static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan NoThumbnailFailureTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan QuickLookExtensionCooldown = TimeSpan.FromMinutes(15);
    private const int MaxMemoryEntries = 300;
    private const long MaxMemoryBytes = 32L * 1024 * 1024;
    private const long DefaultMaxDiskBytes = 256L * 1024 * 1024;
    private const double DefaultDiskTargetRatio = 0.8;
    private static readonly TimeSpan GenerationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NativeImageTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RawDecodeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(5);
    private static readonly SemaphoreSlim RawDecodeGate = new(1, 1);
    internal event Action? RawDecodeQueued;
    private readonly ConcurrentDictionary<string, byte[]> _memoryCache = new();
    private readonly LinkedList<string> _cacheOrder = new();
    private readonly Dictionary<string, LinkedListNode<string>> _cacheNodes = new(StringComparer.Ordinal);
    internal int CacheOrderCount { get { lock (_memorySync) return _cacheOrder.Count; } }
    private readonly ConcurrentDictionary<string, DateTime> _failedThumbnails = new();
    private readonly ConcurrentDictionary<string, (int ConsecutiveMisses, long CooldownUntilTick)> _quickLookExtensionMisses = new(StringComparer.OrdinalIgnoreCase);
    // Bound native process work independently from cache publication/maintenance.
    private readonly SemaphoreSlim _generationGate;
    private readonly SemaphoreSlim _cacheWriteGate = new(1, 1);
    // Fixed stripes avoid retaining one semaphore for every file ever visited.
    // A collision only serializes unrelated keys; identical keys always share a gate.
    private readonly SemaphoreSlim[] _requestGates = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly string _diskCacheDirectory;
    private readonly string _stagingDirectory;
    private readonly long _maxDiskBytes;
    private readonly long _targetDiskBytes;
    private long _diskBytes = -1;
    private long _lastKnownDirWriteTicks;
    private long _memoryBytes;
    private readonly object _memorySync = new();
    private long _lastMemoryAccess = DateTime.UtcNow.Ticks;

    public MacThumbnailService() : this(
        Path.Combine(
            RuntimePaths.CacheDirectory, "thumbnail-cache"),
        DefaultMaxDiskBytes,
        DefaultDiskTargetRatio)
    {
    }

    internal MacThumbnailService(string diskCacheDirectory, long maxDiskBytes, double targetRatio)
        : this(diskCacheDirectory, maxDiskBytes, targetRatio,
            Math.Clamp(Environment.ProcessorCount / 2, 1, 4))
    {
    }

    internal MacThumbnailService(string diskCacheDirectory, long maxDiskBytes, double targetRatio,
        int maxConcurrentGenerations)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(diskCacheDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDiskBytes);
        if (targetRatio is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(targetRatio));

        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentGenerations, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxConcurrentGenerations, 4);
        _generationGate = new SemaphoreSlim(maxConcurrentGenerations, maxConcurrentGenerations);
        _diskCacheDirectory = diskCacheDirectory;
        _maxDiskBytes = maxDiskBytes;
        _targetDiskBytes = Math.Max(1, (long)(maxDiskBytes * targetRatio));
        // Keep private writes off the published directory's mtime. Otherwise
        // every cache miss invalidates the incremental size counter.
        _stagingDirectory = Path.Combine(_diskCacheDirectory, ".staging");
        Directory.CreateDirectory(_stagingDirectory);
        MemoryCacheMaintenance.Register(this);
        MemoryDiagnostics.Register(this);
    }

    public bool IsImageFile(string extension) =>
        !string.IsNullOrWhiteSpace(extension) && (ImageExtensions.Contains(extension) || RawExtensions.Contains(extension));

    internal static bool SupportsThumbnailExtension(string extension) =>
        !string.IsNullOrWhiteSpace(extension)
        && (ImageExtensions.Contains(extension) || RawExtensions.Contains(extension)
            || AudioArtworkExtensions.Contains(extension) || QuickLookExtensions.Contains(extension)
            || EmbeddedThumbnailReader.Supports(extension.ToLowerInvariant()));

    public async Task<byte[]?> GetThumbnailAsync(
        string filePath,
        int maxPixelSize,
        CancellationToken ct = default)
        => (await GetThumbnailResultAsync(filePath, maxPixelSize, ct))?.Bytes;

    public Task<string?> GetThumbnailCachePathAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        => GetCachePathAsync(filePath, maxPixelSize, ct, null);

    private async Task<string?> GetCachePathAsync(string filePath, int maxPixelSize, CancellationToken ct,
        Action<Bitmap>? receiveBitmap)
    {
        ct.ThrowIfCancellationRequested();
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(filePath) || !SupportsThumbnailExtension(extension) || !DirectoryAccess.Current.CanAccess(filePath))
            return null;
        var source = new FileInfo(filePath);
        if (!source.Exists || source.Length <= 0 || MacOS.MacSandboxNative.IsDataless(filePath))
            return null;

        var isImage = IsImageFile(extension);
        if (!isImage && IsQuickLookExtensionOnCooldown(extension))
            return null;
        var hasGenerationGate = !isImage || SvgThumbnailRenderer.Supports(extension);
        var cacheKey = $"{GetThumbnailCachePrefix(extension, isImage)}{filePath}:{source.LastWriteTimeUtc.Ticks}:{maxPixelSize}";
        return await GetOrCreateThumbnailCachePathAsync(cacheKey,
            (outputPath, token) => GenerateThumbnailCoreAsync(filePath, extension, outputPath, maxPixelSize, token, loadBytes: false, hasGenerationGate, receiveBitmap),
            rememberFailure: true, ct,
            manageGenerationGate: hasGenerationGate)
            .ConfigureAwait(false);
    }

    public Task<Bitmap?> GetThumbnailBitmapAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        => Task.Run(() => BoundedImageDecoder.LoadOrGenerateBitmapAsync(
            receive => GetCachePathAsync(filePath, maxPixelSize, ct, receive), maxPixelSize, ct, _diskCacheDirectory), ct);

    public async Task<ThumbnailResult?> GetThumbnailResultAsync(
        string filePath,
        int maxPixelSize,
        CancellationToken ct = default)
    {
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(filePath) || !SupportsThumbnailExtension(extension) || !DirectoryAccess.Current.CanAccess(filePath))
            return null;
        var source = new FileInfo(filePath);
        if (!source.Exists || source.Length <= 0 || MacOS.MacSandboxNative.IsDataless(filePath))
            return null;

        // Version generated thumbnails separately so older generic audio glyphs are never reused.
        var isImage = IsImageFile(extension);
        if (!isImage && IsQuickLookExtensionOnCooldown(extension))
            return null;
        var hasGenerationGate = !isImage || SvgThumbnailRenderer.Supports(extension);
        var cacheKey = $"{GetThumbnailCachePrefix(extension, isImage)}{filePath}:{source.LastWriteTimeUtc.Ticks}:{maxPixelSize}";
        return await GetOrCreateThumbnailAsync(cacheKey,
            (outputPath, token) => GenerateThumbnailAsync(filePath, extension, outputPath, maxPixelSize, token, hasGenerationGate),
            rememberFailure: true, ct,
            manageGenerationGate: hasGenerationGate)
            .ConfigureAwait(false);
    }

    internal static string GetThumbnailCachePrefix(string extension, bool isImage)
        => isImage ? "image-v3:" : AudioArtworkExtensions.Contains(extension) ? "audio-artwork-v1:" : "";

    private static readonly SemaphoreSlim ArchiveThumbnailReads = new(2, 2);
    private static readonly SemaphoreSlim[] ArchiveThumbnailGates = Enumerable.Range(0, 32)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal async Task<string?> GetArchiveThumbnailCachePathAsync(ArchiveService archive, FileSystemEntry entry,
        int pixels, CancellationToken ct)
    {
        var extension = entry.Extension.ToLowerInvariant();
        if (entry.ArchiveThumbnailVersion is not { } version || !SupportsThumbnailExtension(extension)) return null;
        var (path, key) = ArchivePathHelper.Parse(entry.FullPath);
        if (!DirectoryAccess.Current.CanAccess(path) || ArchiveService.GetThumbnailVersion(path) != version) return null;
        var cacheKey = $"archive-v1:{version}:{path.Length}:{path}:{key}:{pixels}";
        return await GetOrCreateThumbnailCachePathAsync(cacheKey, async (output, token) =>
        {
            var gate = ArchiveThumbnailGates[(StringComparer.Ordinal.GetHashCode(path) & int.MaxValue) % ArchiveThumbnailGates.Length];
            var temporary = await ReadArchiveThumbnailSourceAsync(archive, path, key, gate, token).ConfigureAwait(false);
            if (temporary == null) return new(false, null);
            try
            {
                return ArchiveService.GetThumbnailVersion(path) == version
                    ? await GenerateThumbnailCoreAsync(temporary, extension, output, pixels, token, loadBytes: false, hasGenerationGate: false).ConfigureAwait(false)
                    : new(false, null);
            }
            finally { archive.TryReleaseTemporaryPreviewFile(temporary); }
        }, rememberFailure: true, ct, manageGenerationGate: false).ConfigureAwait(false);
    }

    internal async Task<ThumbnailResult?> GetArchiveThumbnailAsync(ArchiveService archive, FileSystemEntry entry,
        int pixels, CancellationToken ct)
    {
        var extension = entry.Extension.ToLowerInvariant();
        if (entry.ArchiveThumbnailVersion is not { } version || !SupportsThumbnailExtension(extension)) return null;
        var (path, key) = ArchivePathHelper.Parse(entry.FullPath);
        if (!DirectoryAccess.Current.CanAccess(path) || ArchiveService.GetThumbnailVersion(path) != version) return null;
        var cacheKey = $"archive-v1:{version}:{path.Length}:{path}:{key}:{pixels}";
        return await GetOrCreateThumbnailAsync(cacheKey, async (output, token) =>
        {
            var gate = ArchiveThumbnailGates[(StringComparer.Ordinal.GetHashCode(path) & int.MaxValue) % ArchiveThumbnailGates.Length];
            var temporary = await ReadArchiveThumbnailSourceAsync(archive, path, key, gate, token).ConfigureAwait(false);
            if (temporary == null) return null;
            try
            {
                return ArchiveService.GetThumbnailVersion(path) == version
                    ? await GenerateThumbnailAsync(temporary, extension, output, pixels, token, hasGenerationGate: false).ConfigureAwait(false) : null;
            }
            finally { archive.TryReleaseTemporaryPreviewFile(temporary); }
        }, rememberFailure: true, ct, manageGenerationGate: false).ConfigureAwait(false);
    }

    private static async Task<string?> ReadArchiveThumbnailSourceAsync(ArchiveService archive, string path, string key,
        SemaphoreSlim gate, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ArchiveThumbnailReads.WaitAsync(ct).ConfigureAwait(false);
            try { return await archive.ExtractThumbnailSourceAsync(path, key, ct).ConfigureAwait(false); }
            finally { ArchiveThumbnailReads.Release(); }
        }
        finally { gate.Release(); }
    }

    private async Task<string?> GetOrCreateThumbnailCachePathAsync(
        string cacheKey,
        Func<string, CancellationToken, Task<GeneratedThumbnail>> generate,
        bool rememberFailure,
        CancellationToken ct,
        TimeSpan? generationTimeout = null,
        bool manageGenerationGate = true)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref _lastMemoryAccess, DateTime.UtcNow.Ticks);
        if (rememberFailure && IsFailedThumbnail(cacheKey)) return null;
        var cachePath = GetCachePath(cacheKey);
        if (TryTouchExisting(cachePath))
        {
            return cachePath;
        }

        var requestGate = _requestGates[(StringComparer.Ordinal.GetHashCode(cacheKey) & int.MaxValue) % _requestGates.Length];
        await requestGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryTouchExisting(cachePath))
            {
                return cachePath;
            }
            if (rememberFailure && IsFailedThumbnail(cacheKey)) return null;

            var stagingPath = CreateTemporaryPath("generated") + ".png";
            try
            {
                GeneratedThumbnail generatedResult;
                if (manageGenerationGate)
                {
                    await _generationGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        using var generationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        if (rememberFailure) generationCts.CancelAfter(generationTimeout ?? GenerationTimeout);
                        try
                        {
                            generatedResult = await Task.Run(() => generate(stagingPath, generationCts.Token),
                                generationCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested && rememberFailure)
                        {
                            generatedResult = default;
                        }
                    }
                    finally
                    {
                        _generationGate.Release();
                    }
                }
                else
                {
                    try
                    {
                        generatedResult = await Task.Run(() => generate(stagingPath, ct), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        return null;
                    }
                }

                ct.ThrowIfCancellationRequested();
                if (!generatedResult.Succeeded || !File.Exists(stagingPath))
                {
                    if (rememberFailure)
                        RememberFailure(cacheKey, generatedResult.NoThumbnail);
                    return null;
                }

                await PublishCachePathAsync(cacheKey, cachePath, stagingPath, ct).ConfigureAwait(false);
                return cachePath;
            }
            finally
            {
                TryDelete(stagingPath);
            }
        }
        finally
        {
            requestGate.Release();
        }
    }

    private Task PublishCachePathAsync(string cacheKey, string cachePath, string stagingPath, CancellationToken ct)
        => PublishCacheAsync(cacheKey, cachePath, null, stagingPath, ct);

    // Generators write a private staging path, never the final cache path. Publication
    // and trimming are serialized, but neither consumes a native-generation slot.
    internal async Task<ThumbnailResult?> GetOrCreateThumbnailAsync(
        string cacheKey,
        Func<string, CancellationToken, Task<byte[]?>> generate,
        bool rememberFailure,
        CancellationToken ct,
        TimeSpan? generationTimeout = null,
        bool manageGenerationGate = true)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref _lastMemoryAccess, DateTime.UtcNow.Ticks);
        if (rememberFailure && IsFailedThumbnail(cacheKey)) return null;
        var cachePath = GetCachePath(cacheKey);
        if (_memoryCache.TryGetValue(cacheKey, out var memoryBytes) && File.Exists(cachePath))
        {
            TouchCacheFile(cachePath);
            return new ThumbnailResult(memoryBytes, cachePath);
        }

        // Disk hits, like memory hits, must not wait behind an unrelated generator
        // that hashes to the same stripe. Keep the locked recheck for actual misses.
        var diskBytes = await TryReadCacheFileAsync(cachePath, ct).ConfigureAwait(false);
        if (diskBytes != null)
        {
            AddToMemory(cacheKey, diskBytes);
            return new ThumbnailResult(diskBytes, cachePath);
        }

        var requestGate = _requestGates[(StringComparer.Ordinal.GetHashCode(cacheKey) & int.MaxValue) % _requestGates.Length];
        await requestGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Recheck after waiting: a different pane may have just completed this key.
            if (_memoryCache.TryGetValue(cacheKey, out memoryBytes))
            {
                if (!File.Exists(cachePath))
                    await PublishCacheAsync(cacheKey, cachePath, memoryBytes, null, ct).ConfigureAwait(false);
                else
                    TouchCacheFile(cachePath);
                return new ThumbnailResult(memoryBytes, cachePath);
            }

            var cached = await TryReadCacheFileAsync(cachePath, ct).ConfigureAwait(false);
            if (cached != null)
            {
                AddToMemory(cacheKey, cached);
                return new ThumbnailResult(cached, cachePath);
            }
            if (rememberFailure && IsFailedThumbnail(cacheKey)) return null;

            var stagingPath = CreateTemporaryPath("generated") + ".png";
            try
            {
                byte[]? generated;
                if (manageGenerationGate)
                {
                    await _generationGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        // Time in the queue does not consume the generator's timeout.
                        using var generationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        if (rememberFailure) generationCts.CancelAfter(generationTimeout ?? GenerationTimeout);
                        try
                        {
                            generated = await Task.Run(() => generate(stagingPath, generationCts.Token),
                                generationCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested && rememberFailure)
                        {
                            generated = null;
                        }
                    }
                    finally
                    {
                        _generationGate.Release();
                    }
                }
                else
                {
                    try
                    {
                        generated = await Task.Run(() => generate(stagingPath, ct), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // A stage's own cancellation budget is not a failed image.
                        return null;
                    }
                }

                // Leaving the viewport is cancellation, not a failed thumbnail.
                ct.ThrowIfCancellationRequested();
                if (generated == null)
                {
                    if (rememberFailure)
                        RememberFailure(cacheKey, noThumbnail: false);
                    return null;
                }

                await PublishCacheAsync(cacheKey, cachePath, generated, stagingPath, ct).ConfigureAwait(false);
                return new ThumbnailResult(generated, cachePath);
            }
            finally
            {
                TryDelete(stagingPath);
            }
        }
        finally
        {
            requestGate.Release();
        }
    }

    private bool IsFailedThumbnail(string cacheKey)
        => _failedThumbnails.TryGetValue(cacheKey, out var retryAfter) && retryAfter > DateTime.UtcNow;

    private void RememberFailure(string cacheKey, bool noThumbnail)
    {
        if (_failedThumbnails.Count >= MaxFailedEntries) _failedThumbnails.Clear();
        _failedThumbnails[cacheKey] = DateTime.UtcNow.Add(noThumbnail ? NoThumbnailFailureTtl : FailureTtl);
    }

    private bool IsQuickLookExtensionOnCooldown(string extension)
    {
        if (!TextAndCodeQuickLookExtensions.Contains(extension)) return false;
        if (!_quickLookExtensionMisses.TryGetValue(extension, out var state)) return false;
        if (state.CooldownUntilTick == 0) return false;
        if (unchecked(Environment.TickCount64 - state.CooldownUntilTick) < 0) return true;
        _quickLookExtensionMisses.TryRemove(extension, out _);
        return false;
    }

    private void RecordQuickLookExtensionOutcome(string extension, bool succeeded, bool noThumbnail)
    {
        if (!TextAndCodeQuickLookExtensions.Contains(extension)) return;
        if (succeeded)
        {
            _quickLookExtensionMisses.TryRemove(extension, out _);
            return;
        }
        if (!noThumbnail) return;
        _quickLookExtensionMisses.AddOrUpdate(
            extension,
            static _ => (1, 0),
            static (_, current) =>
            {
                var misses = current.ConsecutiveMisses + 1;
                var until = misses >= QuickLookExtensionMissThreshold
                    ? Environment.TickCount64 + (long)QuickLookExtensionCooldown.TotalMilliseconds
                    : 0;
                return (misses, until);
            });
    }

    private async Task PublishCacheAsync(string cacheKey, string cachePath, byte[]? bytes,
        string? stagingPath, CancellationToken ct)
    {
        await _cacheWriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var preWriteTicks = GetDirectoryWriteTicks(_diskCacheDirectory);
            var oldLength = TryGetFileLength(cachePath);
            if (stagingPath != null)
                PromoteTemporaryFile(stagingPath, cachePath);
            else if (bytes != null && !File.Exists(cachePath))
                await WriteCacheFileAtomicallyAsync(cachePath, bytes, ct).ConfigureAwait(false);
            var addedBytes = TryGetFileLength(cachePath) - oldLength;
            TouchCacheFile(cachePath);
            if (bytes != null) AddToMemory(cacheKey, bytes);
            _failedThumbnails.TryRemove(cacheKey, out _);
            // Keep the existing per-write disk budget and current-result protection.
            // Private .tmp-* staging files are not candidates for eviction.
            // Await inside this gate: Task.Run moves the scan off the caller thread,
            // not outside the critical section. Trims cannot overlap in this service.
            await Task.Run(() => TrimDiskCache(cachePath, preWriteTicks, addedBytes)).ConfigureAwait(false);
        }
        finally
        {
            _cacheWriteGate.Release();
        }
    }

    public async Task<byte[]?> GetFaceCropAsync(
        string filePath,
        float bx,
        float by,
        float bw,
        float bh,
        int maxPixelSize = 128,
        CancellationToken ct = default)
    {
        if (!File.Exists(filePath) || bw <= 0 || bh <= 0)
            return null;

        var cacheKey = $"face-v2:{filePath}:{File.GetLastWriteTimeUtc(filePath).Ticks}:{bx:F4}:{by:F4}:{bw:F4}:{bh:F4}:{maxPixelSize}";
        if (_memoryCache.TryGetValue(cacheKey, out var memoryBytes))
            return memoryBytes;

        var result = await GetOrCreateThumbnailAsync(cacheKey,
            (outputPath, token) => GenerateFaceCropAsync(filePath, outputPath, bx, by, bw, bh, maxPixelSize, token),
            rememberFailure: false, ct).ConfigureAwait(false);
        return result?.Bytes;
    }

    private async Task<byte[]?> GenerateFaceCropAsync(string filePath, string outputPath,
        float bx, float by, float bw, float bh, int maxPixelSize, CancellationToken ct)
    {
        if (DistributionChannel.IsAppStore)
            return (await GenerateWithNativeHelperAsync(filePath, outputPath, maxPixelSize,
                ct, ["face", bx.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    by.ToString(System.Globalization.CultureInfo.InvariantCulture), bw.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    bh.ToString(System.Globalization.CultureInfo.InvariantCulture)]).ConfigureAwait(false)).Bytes;
        var dimensions = await GetDimensionsAsync(filePath, ct).ConfigureAwait(false);
        if (dimensions == null) return null;

        var (width, height) = dimensions.Value;
        var cropWidth = Math.Clamp((int)Math.Round(bw * width * 1.6), 1, width);
        var cropHeight = Math.Clamp((int)Math.Round(bh * height * 1.6), 1, height);
        var centerX = (bx + bw / 2f) * width;
        var centerY = (1f - by - bh / 2f) * height;
        var offsetX = Math.Clamp((int)Math.Round(centerX - cropWidth / 2f), 0, Math.Max(0, width - cropWidth));
        var offsetY = Math.Clamp((int)Math.Round(centerY - cropHeight / 2f), 0, Math.Max(0, height - cropHeight));

        var croppedPath = CreateTemporaryPath("face-crop");
        var generatedPath = CreateTemporaryPath("face-result");
        try
        {
            var cropArguments = new[]
            {
                "-c", cropHeight.ToString(), cropWidth.ToString(),
                "--cropOffset", offsetY.ToString(), offsetX.ToString(),
                "--setProperty", "format", "png",
                filePath, "--out", croppedPath
            };
            if (!await RunSipsAsync(cropArguments, ct).ConfigureAwait(false) || !File.Exists(croppedPath))
                return null;

            var resizeArguments = new[]
            {
                "-Z", Math.Max(1, maxPixelSize).ToString(),
                "--setProperty", "format", "png",
                croppedPath, "--out", generatedPath
            };
            if (!await RunSipsAsync(resizeArguments, ct).ConfigureAwait(false) || !File.Exists(generatedPath))
                return null;

            var bytes = await File.ReadAllBytesAsync(generatedPath, ct).ConfigureAwait(false);
            PromoteTemporaryFile(generatedPath, outputPath);
            return bytes;
        }
        finally
        {
            TryDelete(croppedPath);
            TryDelete(generatedPath);
        }
    }

    public void EvictFromCache(string filePath)
    {
        foreach (var key in _memoryCache.Keys.Where(key => key.Contains(filePath, StringComparison.Ordinal)))
            RemoveFromMemory(key);
        var extension = Path.GetExtension(filePath);
        var prefix = GetThumbnailCachePrefix(extension, IsImageFile(extension)) + filePath + ":";
        foreach (var key in _failedThumbnails.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)))
            _failedThumbnails.TryRemove(key, out _);
    }

    public void ClearCache()
    {
        lock (_memorySync)
        {
            _memoryCache.Clear();
            _failedThumbnails.Clear();
            Interlocked.Exchange(ref _memoryBytes, 0);
            _cacheOrder.Clear(); _cacheNodes.Clear();
        }
    }

    private readonly record struct GeneratedThumbnail(bool Succeeded, byte[]? Bytes, bool NoThumbnail = false);

    private async Task<byte[]?> GenerateThumbnailAsync(
        string sourcePath,
        string extension,
        string cachePath,
        int maxPixelSize,
        CancellationToken ct,
        bool hasGenerationGate)
        => (await GenerateThumbnailCoreAsync(sourcePath, extension, cachePath, maxPixelSize, ct, loadBytes: true, hasGenerationGate).ConfigureAwait(false)).Bytes;

    private async Task<GeneratedThumbnail> RunGatedAsync(
        bool hasGenerationGate,
        CancellationToken ct,
        Func<CancellationToken, Task<GeneratedThumbnail>> work)
    {
        if (hasGenerationGate)
            return await work(ct).ConfigureAwait(false);
        await _generationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var generationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            generationCts.CancelAfter(GenerationTimeout);
            try
            {
                return await work(generationCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return default;
            }
        }
        finally
        {
            _generationGate.Release();
        }
    }

    private async Task<GeneratedThumbnail> GenerateThumbnailCoreAsync(
        string sourcePath,
        string extension,
        string cachePath,
        int maxPixelSize,
        CancellationToken ct,
        bool loadBytes,
        bool hasGenerationGate,
        Action<Bitmap>? receiveBitmap = null)
    {
        if (AudioArtworkExtensions.Contains(extension))
        {
            return await RunGatedAsync(hasGenerationGate, ct, async token =>
            {
                var art = await GenerateWithNativeHelperAsync(sourcePath, cachePath, maxPixelSize,
                    token, ["artwork"], loadBytes).ConfigureAwait(false);
                return new GeneratedThumbnail(art.Succeeded, art.Bytes);
            }).ConfigureAwait(false);
        }

        if (SvgThumbnailRenderer.Supports(extension) || EmbeddedThumbnailReader.Supports(extension))
        {
            return await RunGatedAsync(hasGenerationGate, ct, token =>
            {
                var svg = SvgThumbnailRenderer.Supports(extension);
                using var embedded = svg ? null : EmbeddedThumbnailReader.ReadSkia(sourcePath, extension, maxPixelSize, token);
                using var png = svg
                    ? SvgThumbnailRenderer.RenderFile(sourcePath, extension == ".svgz", maxPixelSize, token)
                    : embedded?.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90);
                if (png == null) return Task.FromResult(default(GeneratedThumbnail));
                token.ThrowIfCancellationRequested();
                using (var output = File.Create(cachePath)) png.SaveTo(output);
                if (embedded != null && receiveBitmap != null)
                    receiveBitmap(BoundedImageDecoder.CopyBitmap(embedded));
                return Task.FromResult(new GeneratedThumbnail(true, loadBytes ? png.ToArray() : null));
            }).ConfigureAwait(false);
        }

        if (!IsImageFile(extension))
        {
            return await RunGatedAsync(hasGenerationGate, ct, async token =>
            {
                var ql = await GenerateQuickLookThumbnailCoreAsync(sourcePath, cachePath, maxPixelSize, token, loadBytes: loadBytes)
                    .ConfigureAwait(false);
                RecordQuickLookExtensionOutcome(extension, ql.Succeeded, ql.NoThumbnail);
                return ql;
            }).ConfigureAwait(false);
        }

        // Standard raster formats decode in-process via Skia without spawning Quick Look or sips subprocesses.
        if (SkiaFastImageExtensions.Contains(extension))
        {
            try
            {
                bool encoded;
                using (var destination = new FileStream(cachePath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
                    encoded = BoundedImageDecoder.EncodePngFileToStream(sourcePath, maxPixelSize, destination, ct, receiveBitmap);
                if (encoded)
                    return new(true, loadBytes ? await File.ReadAllBytesAsync(cachePath, ct).ConfigureAwait(false) : null);
                TryDelete(cachePath);
            }
            catch (OperationCanceledException) { throw; }
            catch { TryDelete(cachePath); }
        }

        GeneratedThumbnail result;
        await _generationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var standardCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            standardCts.CancelAfter(GenerationTimeout + NativeImageTimeout);
            try
            {
                result = await GenerateThumbnailWithFallbackAsync(
                    token => GenerateQuickLookThumbnailCoreAsync(sourcePath, cachePath, maxPixelSize, token,
                        allowQlManageFallback: false, loadBytes: loadBytes),
                    token => GenerateSipsThumbnailCoreAsync(sourcePath, cachePath, maxPixelSize, token, loadBytes, receiveBitmap),
                    NativeImageTimeout, standardCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                result = default;
            }
        }
        finally
        {
            _generationGate.Release();
        }

        if (result.Succeeded) return result;
        var rawSlot = RawDecodeGate.WaitAsync(ct);
        RawDecodeQueued?.Invoke();
        await rawSlot.ConfigureAwait(false);
        try
        {
            // RAW queue time does not consume its budget or a normal image slot.
            using var rawCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            rawCts.CancelAfter(RawDecodeTimeout);
            var rawBytes = await Task.Run(() => LibRawThumbnailDecoder.Decode(sourcePath, maxPixelSize, rawCts.Token),
                rawCts.Token).ConfigureAwait(false);
            rawCts.Token.ThrowIfCancellationRequested();
            ct.ThrowIfCancellationRequested();
            if (rawBytes != null)
            {
                await File.WriteAllBytesAsync(cachePath, rawBytes, ct).ConfigureAwait(false);
                return new(true, loadBytes ? rawBytes : null);
            }
            return default;
        }
        finally
        {
            RawDecodeGate.Release();
        }
    }

    private static async Task<GeneratedThumbnail> GenerateThumbnailWithFallbackAsync(
        Func<CancellationToken, Task<GeneratedThumbnail>> nativeQuickLook,
        Func<CancellationToken, Task<GeneratedThumbnail>> fallback,
        TimeSpan nativeTimeout,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var nativeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        nativeCts.CancelAfter(nativeTimeout);
        try
        {
            var result = await nativeQuickLook(nativeCts.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result.Succeeded) return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        ct.ThrowIfCancellationRequested();
        return await fallback(ct).ConfigureAwait(false);
    }

    internal static async Task<byte[]?> GenerateImageWithFallbackAsync(
        Func<CancellationToken, Task<byte[]?>> nativeQuickLook,
        Func<CancellationToken, Task<byte[]?>> fallback,
        TimeSpan nativeTimeout,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // A slow/missing native generator must leave time for the existing image path.
        using var nativeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        nativeCts.CancelAfter(nativeTimeout);
        try
        {
            var result = await nativeQuickLook(nativeCts.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result != null) return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Only the native attempt timed out. The fallback uses the original token.
        }
        ct.ThrowIfCancellationRequested();
        return await fallback(ct).ConfigureAwait(false);
    }

    private async Task<GeneratedThumbnail> GenerateSipsThumbnailCoreAsync(
        string sourcePath,
        string cachePath,
        int maxPixelSize,
        CancellationToken ct,
        bool loadBytes,
        Action<Bitmap>? receiveBitmap)
    {
        if (DistributionChannel.IsAppStore)
        {
            var nativeResult = await GenerateWithNativeHelperAsync(sourcePath, cachePath, maxPixelSize,
                ct, ["image"], loadBytes).ConfigureAwait(false);
            if (nativeResult.Succeeded) return new(true, nativeResult.Bytes);
        }
        else
        {
            var arguments = new[]
            {
                "-Z", Math.Max(32, maxPixelSize).ToString(),
                "--setProperty", "format", "png", sourcePath, "--out", cachePath
            };
            if (await RunSipsAsync(arguments, ct).ConfigureAwait(false) && File.Exists(cachePath))
                return new(true, loadBytes ? await File.ReadAllBytesAsync(cachePath, ct).ConfigureAwait(false) : null);
        }

        // cachePath is already private staging. The caller alone publishes it.
        using (var destination = new FileStream(cachePath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
            if (!BoundedImageDecoder.EncodePngFileToStream(sourcePath, maxPixelSize, destination, ct, receiveBitmap))
                return default;
        return new(true, loadBytes ? await File.ReadAllBytesAsync(cachePath, ct).ConfigureAwait(false) : null);
    }

    internal static bool ShouldFallbackToQlManage(bool helperAttempted, bool allowQlManageFallback, bool isAppStore)
        => !helperAttempted && allowQlManageFallback && !isAppStore;

    private readonly record struct NativeHelperResult(bool Attempted, bool Succeeded, byte[]? Bytes, bool NoThumbnail = false);

    private async Task<GeneratedThumbnail> GenerateQuickLookThumbnailCoreAsync(
        string sourcePath,
        string cachePath,
        int maxPixelSize,
        CancellationToken ct,
        bool allowQlManageFallback = true,
        bool loadBytes = true)
    {
        var native = await GenerateWithNativeHelperAsync(sourcePath, cachePath, maxPixelSize, ct, loadBytes: loadBytes).ConfigureAwait(false);
        if (native.Succeeded || !ShouldFallbackToQlManage(native.Attempted, allowQlManageFallback, DistributionChannel.IsAppStore))
            return new(native.Succeeded, native.Bytes, native.NoThumbnail);

        var outputDirectory = Path.Combine(_stagingDirectory, ".quicklook-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outputDirectory);
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "/usr/bin/qlmanage",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in new[] { "-t", "-s", Math.Max(32, maxPixelSize).ToString(), "-o", outputDirectory, sourcePath })
                startInfo.ArgumentList.Add(argument);

            using var process = Process.Start(startInfo);
            if (process == null) return default;
            using var tracked = MacHelperProcessGuard.Track(process);
            TrySetBelowNormalPriority(process);
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            ObserveTask(stdout);
            ObserveTask(stderr);
            try
            {
                await process.WaitForExitAsync(ct);
                await Task.WhenAll(stdout, stderr);
            }
            catch (OperationCanceledException)
            {
                TryKillProcess(process);
                throw;
            }

            if (process.ExitCode != 0) return default;
            var generatedPath = Directory.EnumerateFiles(outputDirectory, "*.png").FirstOrDefault();
            if (generatedPath == null) return default;
            PromoteTemporaryFile(generatedPath, cachePath);
            return new(true, loadBytes ? await File.ReadAllBytesAsync(cachePath, ct).ConfigureAwait(false) : null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return default;
        }
        finally
        {
            try { Directory.Delete(outputDirectory, recursive: true); }
            catch { }
        }
    }

    internal static void PrewarmWorker()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var helperPath = Path.Combine(RuntimePaths.BundleExecutableDirectory, "MacExplorer.Thumbnail");
        if (!File.Exists(helperPath)) return;
        SharedThumbnailWorker.TryPrewarm(helperPath);
    }

    private static readonly PersistentThumbnailWorker SharedThumbnailWorker = new();

    private sealed class PersistentThumbnailWorker
    {
        public void TryPrewarm(string helperPath)
        {
            if (_serverUnsupported) return;
            lock (_gate)
            {
                if (_process != null && !_process.HasExited) return;
                TryStartLocked(helperPath, bookmarks: null, signature: null);
            }
        }
        private readonly object _gate = new();
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private Process? _process;
        private IDisposable? _tracked;
        private StreamWriter? _stdin;
        private string? _bookmarksSignature;
        private string? _helperPath;
        private long _nextId;
        private readonly ConcurrentDictionary<long, TaskCompletionSource<int>> _pending = new();
        private Timer? _idleTimer;
        private int _activeCount;
        private Task? _readerTask;
        private bool _serverUnsupported;

        public async Task<(bool Handled, int ExitCode)> TryRunAsync(
            string helperPath,
            string sourcePath,
            string generatedPath,
            int maxPixelSize,
            IReadOnlyList<string>? imageArguments,
            CancellationToken ct)
        {
            if (_serverUnsupported) return (false, -1);
            var bookmarks = ResolveBookmarksForHelper(sourcePath, generatedPath);
            var signature = bookmarks;

            Process? proc;
            StreamWriter? stdin;
            lock (_gate)
            {
                _idleTimer?.Dispose();
                _idleTimer = null;
                if (_process == null || _process.HasExited || !string.Equals(_helperPath, helperPath, StringComparison.Ordinal)
                    || !string.Equals(_bookmarksSignature, signature, StringComparison.Ordinal))
                {
                    if (_pending.IsEmpty)
                        ShutdownLocked();
                    if (_process == null || _process.HasExited)
                    {
                        if (!TryStartLocked(helperPath, bookmarks, signature))
                            return (false, -1);
                    }
                    else
                    {
                        // Active requests still reference the previous bookmark set; fallback single-shot for this call.
                        return (false, -1);
                    }
                }
                proc = _process;
                stdin = _stdin;
                if (proc == null || stdin == null) return (false, -1);
                _activeCount++;
            }

            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            using var reg = ct.Register(static state =>
            {
                var (self, reqId) = ((PersistentThumbnailWorker, long))state!;
                if (self._pending.TryRemove(reqId, out var waiter))
                    waiter.TrySetCanceled();
            }, (this, id));

            try
            {
                var payload = BuildRequestJson(id, sourcePath, generatedPath, maxPixelSize, imageArguments);
                await _writeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await stdin.WriteLineAsync(payload).ConfigureAwait(false);
                    await stdin.FlushAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _writeGate.Release();
                }

                var exitCode = await tcs.Task.ConfigureAwait(false);
                return (true, exitCode);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                _pending.TryRemove(id, out _);
                return (false, -1);
            }
            finally
            {
                _pending.TryRemove(id, out _);
                lock (_gate)
                {
                    if (_activeCount > 0) _activeCount--;
                    if (_activeCount == 0 && _process != null && !_process.HasExited)
                    {
                        _idleTimer?.Dispose();
                        _idleTimer = new Timer(static s => ((PersistentThumbnailWorker)s!).ShutdownIfIdle(), this,
                            TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan);
                    }
                }
            }
        }

        private static string? ResolveBookmarksForHelper(string sourcePath, string generatedPath)
        {
            var probe = new ProcessStartInfo();
            DirectoryAccess.Current.ConfigureHelper(probe, sourcePath, generatedPath);
            return probe.Environment.TryGetValue("MACEXPLORER_FILE_BOOKMARKS", out var val) ? val : null;
        }

        private static string BuildRequestJson(
            long id,
            string sourcePath,
            string generatedPath,
            int maxPixelSize,
            IReadOnlyList<string>? imageArguments)
        {
            var mode = imageArguments?.FirstOrDefault() ?? "quicklook";
            var size = Math.Max(mode == "face" ? 1 : 32, maxPixelSize);
            using var ms = new MemoryStream(256);
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", id);
                writer.WriteString("input", sourcePath);
                writer.WriteString("output", generatedPath);
                writer.WriteNumber("size", size);
                writer.WriteString("mode", mode);
                if (mode == "face" && imageArguments != null && imageArguments.Count >= 5)
                {
                    writer.WriteStartArray("face");
                    for (var i = 1; i < 5; i++)
                    {
                        if (double.TryParse(imageArguments[i], System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var num))
                            writer.WriteNumberValue(num);
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private bool TryStartLocked(string helperPath, string? bookmarks, string? signature)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = helperPath,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                MacHelperProcessGuard.ConfigureParentBoundHelper(startInfo);
                startInfo.ArgumentList.Add("--server");
                if (!string.IsNullOrEmpty(bookmarks))
                    startInfo.Environment["MACEXPLORER_FILE_BOOKMARKS"] = bookmarks;
                var proc = Process.Start(startInfo);
                if (proc == null) return false;
                var tracked = MacHelperProcessGuard.Track(proc);
                TrySetBelowNormalPriority(proc);
                _process = proc;
                _tracked = tracked;
                _stdin = proc.StandardInput;
                _helperPath = helperPath;
                _bookmarksSignature = signature;
                var stderr = proc.StandardError;
                var stdout = proc.StandardOutput;
                _ = Task.Run(async () =>
                {
                    try { while (await stderr.ReadLineAsync().ConfigureAwait(false) != null) { } }
                    catch { }
                });
                _readerTask = Task.Run(() => ReadLoopAsync(proc, stdout));
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task ReadLoopAsync(Process proc, StreamReader stdout)
        {
            var receivedAny = false;
            try
            {
                while (true)
                {
                    var line = await stdout.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                    if (line.Length == 0) continue;
                    receivedAny = true;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.TryGetProperty("id", out var idEl)
                            && doc.RootElement.TryGetProperty("exitCode", out var codeEl))
                        {
                            var id = idEl.GetInt64();
                            var code = codeEl.GetInt32();
                            if (_pending.TryRemove(id, out var waiter))
                                waiter.TrySetResult(code);
                        }
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                if (!receivedAny)
                {
                    try
                    {
                        if (proc.HasExited && proc.ExitCode == 2)
                            _serverUnsupported = true;
                    }
                    catch { }
                }
                foreach (var kv in _pending.ToArray())
                {
                    if (_pending.TryRemove(kv.Key, out var waiter))
                        waiter.TrySetException(new IOException("Thumbnail helper exited unexpectedly."));
                }
                lock (_gate)
                {
                    if (ReferenceEquals(_process, proc))
                        ShutdownLocked();
                }
            }
        }

        private void ShutdownIfIdle()
        {
            lock (_gate)
            {
                if (_activeCount == 0 && _pending.IsEmpty)
                    ShutdownLocked();
            }
        }

        private void ShutdownLocked()
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
            var proc = _process;
            var stdin = _stdin;
            var tracked = _tracked;
            _process = null;
            _stdin = null;
            _tracked = null;
            _bookmarksSignature = null;
            _helperPath = null;
            try { stdin?.Dispose(); } catch { }
            if (proc != null)
            {
                TryKillProcess(proc);
                proc.Dispose();
            }
            tracked?.Dispose();
        }
    }

    private static async Task<NativeHelperResult> GenerateWithNativeHelperAsync(
        string sourcePath,
        string cachePath,
        int maxPixelSize,
        CancellationToken ct,
        IReadOnlyList<string>? imageArguments = null,
        bool loadBytes = true)
    {
        var helperPath = Path.Combine(RuntimePaths.BundleExecutableDirectory, "MacExplorer.Thumbnail");
        if (!File.Exists(helperPath)) return new(false, false, null);

        // Try persistent --server worker first (0 fork per file -> no malloc fork-lock stalls on UI thread).
        try
        {
            var (handled, workerExitCode) = await SharedThumbnailWorker.TryRunAsync(
                helperPath, sourcePath, cachePath, maxPixelSize, imageArguments, ct).ConfigureAwait(false);
            if (handled)
            {
                if (workerExitCode != 0 || !File.Exists(cachePath))
                {
                    var noThumbnail = workerExitCode == 4;
                    if (!noThumbnail)
                        MemoryDiagnostics.Record("image.helper_failed", new ThumbnailHelperFailure("thumbnail-helper",
                            workerExitCode, maxPixelSize));
                    return new(true, false, null, noThumbnail);
                }
                var workerBytes = loadBytes ? await File.ReadAllBytesAsync(cachePath, ct).ConfigureAwait(false) : null;
                return new(true, true, workerBytes);
            }
        }
        catch (OperationCanceledException)
        {
            MemoryDiagnostics.Record("image.helper_cancelled", new ThumbnailHelperCancellation("thumbnail-helper",
                maxPixelSize));
            throw;
        }
        catch
        {
            // Fall through to single-shot process below.
        }

        // The caller supplies a private, per-request staging file.
        var generatedPath = cachePath;
        Process? process = null;
        var attempted = false;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = helperPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            MacHelperProcessGuard.ConfigureParentBoundHelper(startInfo);
            startInfo.ArgumentList.Add(sourcePath);
            startInfo.ArgumentList.Add(generatedPath);
            startInfo.ArgumentList.Add(Math.Max(imageArguments?.FirstOrDefault() == "face" ? 1 : 32, maxPixelSize).ToString());
            if (imageArguments != null)
                foreach (var argument in imageArguments) startInfo.ArgumentList.Add(argument);
            DirectoryAccess.Current.ConfigureHelper(startInfo, sourcePath, generatedPath);
            process = Process.Start(startInfo);
            if (process == null) return new(false, false, null);
            using var tracked = MacHelperProcessGuard.Track(process);
            attempted = true;
            TrySetBelowNormalPriority(process);
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            ObserveTask(stdout);
            ObserveTask(stderr);
            await process.WaitForExitAsync(ct);
            await Task.WhenAll(stdout, stderr);
            if (process.ExitCode != 0 || !File.Exists(generatedPath))
            {
                var noThumbnail = process.ExitCode == 4;
                if (!noThumbnail)
                    MemoryDiagnostics.Record("image.helper_failed", new ThumbnailHelperFailure("thumbnail-helper",
                                                                        process.ExitCode, maxPixelSize));
                return new(true, false, null, noThumbnail);
            }

            var bytes = loadBytes ? await File.ReadAllBytesAsync(cachePath, ct) : null;
            return new(true, true, bytes);
        }
        catch (OperationCanceledException)
        {
            MemoryDiagnostics.Record("image.helper_cancelled", new ThumbnailHelperCancellation("thumbnail-helper",
                                                                   maxPixelSize));
            if (process != null) TryKillProcess(process);
            throw;
        }
        catch
        {
            return new(attempted, false, null);
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static async Task<(int Width, int Height)?> GetDimensionsAsync(
        string filePath,
        CancellationToken ct)
    {
        var startInfo = CreateSipsStartInfo(["-g", "pixelWidth", "-g", "pixelHeight", filePath]);
        using var process = Process.Start(startInfo);
        if (process == null) return null;
        var outputTask = process.StandardOutput.ReadToEndAsync(ct);
        ObserveTask(outputTask);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }

        var output = await outputTask;
        if (process.ExitCode != 0) return null;

        int width = 0, height = 0;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(':', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2) continue;
            if (parts[0] == "pixelWidth") int.TryParse(parts[1], out width);
            if (parts[0] == "pixelHeight") int.TryParse(parts[1], out height);
        }
        return width > 0 && height > 0 ? (width, height) : null;
    }

    private static async Task<bool> RunSipsAsync(IEnumerable<string> arguments, CancellationToken ct)
    {
        Process? process = null;
        try
        {
            process = Process.Start(CreateSipsStartInfo(arguments));
            if (process == null) return false;
            TrySetBelowNormalPriority(process);
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            ObserveTask(stdout);
            ObserveTask(stderr);
            await process.WaitForExitAsync(ct);
            await Task.WhenAll(stdout, stderr);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            if (process != null)
                TryKillProcess(process);
            throw;
        }
        catch
        {
            return false;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static ProcessStartInfo CreateSipsStartInfo(IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "/usr/bin/sips",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private static void TrySetBelowNormalPriority(Process process)
    {
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
        }
    }

    private string GetCachePath(string cacheKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey))).ToLowerInvariant();
        return Path.Combine(_diskCacheDirectory, hash + ".png");
    }

    private string CreateTemporaryPath(string purpose)
    {
        Directory.CreateDirectory(_stagingDirectory);
        return Path.Combine(_stagingDirectory, $".tmp-{purpose}-{Guid.NewGuid():N}");
    }

    private async Task<byte[]?> TryReadCacheFileAsync(string cachePath, CancellationToken ct)
    {
        if (!File.Exists(cachePath)) return null;
        try
        {
            var bytes = await File.ReadAllBytesAsync(cachePath, ct);
            TouchCacheFile(cachePath);
            return bytes;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A transient read error does not prove this published file is corrupt.
            return null;
        }
    }

    private async Task WriteCacheFileAtomicallyAsync(
        string cachePath,
        byte[] bytes,
        CancellationToken ct)
    {
        var temporaryPath = CreateTemporaryPath("write");
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, bytes, ct);
            PromoteTemporaryFile(temporaryPath, cachePath);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private static void PromoteTemporaryFile(string temporaryPath, string cachePath)
        => File.Move(temporaryPath, cachePath, overwrite: true);

    // On APFS, one getattrlistbulk call returns many lengths without a stat syscall per file.
    private static unsafe long GetPublishedBytes(string path)
    {
        long total = 0;
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                if (MacOS.MacSandboxNative.EnumerateDirBulk(path, &AddPublishedBytes, (IntPtr)(&total)) == 0)
                    return total;
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        }
        var lengths = new FsEnum.FileSystemEnumerable<long>(path,
            static (ref FsEnum.FileSystemEntry entry) => entry.Length, new EnumerationOptions { AttributesToSkip = 0 })
            { ShouldIncludePredicate = Published };
        total = 0;
        foreach (var length in lengths) total += length;
        return total;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe int AddPublishedBytes(IntPtr name, int len, uint type, uint flags, long size,
        long mtime, long mtimeNs, long ctime, long ctimeNs, IntPtr context)
    {
        if (type != 1 || len < 4) return 1; // VREG
        var bytes = new ReadOnlySpan<byte>((void*)name, len);
        if (bytes[^4] == '.' && (bytes[^3] | 32) == 'p' && (bytes[^2] | 32) == 'n' &&
            (bytes[^1] | 32) == 'g' && !bytes.StartsWith(".tmp-"u8) && !bytes.StartsWith(".thumbnail-"u8))
            *(long*)context += size;
        return 1;
    }

    private static bool Published(ref FsEnum.FileSystemEntry entry)
        => !entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) == 0
            && entry.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            && !entry.FileName.StartsWith(".tmp-", StringComparison.Ordinal)
            && !entry.FileName.StartsWith(".thumbnail-", StringComparison.Ordinal);

    private void TrimDiskCache(string protectedPath, long preWriteTicks, long addedBytes)
    {
        try
        {
            if (_diskBytes >= 0 && preWriteTicks != 0 && preWriteTicks == _lastKnownDirWriteTicks
                && _diskBytes + addedBytes <= _maxDiskBytes)
            {
                _diskBytes = Math.Max(0, _diskBytes + addedBytes);
                _lastKnownDirWriteTicks = GetDirectoryWriteTicks(_diskCacheDirectory);
                return;
            }

            var totalBytes = GetPublishedBytes(_diskCacheDirectory);
            if (totalBytes <= _maxDiskBytes)
            {
                _diskBytes = totalBytes;
                _lastKnownDirWriteTicks = GetDirectoryWriteTicks(_diskCacheDirectory);
                return;
            }

            var options = new EnumerationOptions { AttributesToSkip = 0 };
            var files = new FsEnum.FileSystemEnumerable<(string FullName, long Length, DateTimeOffset Access)>(
                _diskCacheDirectory, static (ref FsEnum.FileSystemEntry entry) =>
                    (entry.ToFullPath(), entry.Length, entry.LastAccessTimeUtc), options)
                { ShouldIncludePredicate = Published }.ToList();
            files.Sort(static (x, y) => x.Access.CompareTo(y.Access));
            totalBytes = files.Sum(f => f.Length);
            foreach (var file in files)
            {
                if (totalBytes <= _targetDiskBytes) break;
                if (string.Equals(file.FullName, protectedPath, StringComparison.Ordinal)) continue;
                var length = file.Length;
                try
                {
                    File.Delete(file.FullName);
                    totalBytes -= length;
                }
                catch
                {
                    // Locked and concurrently removed files are skipped; the next write retries trimming.
                }
            }
            _diskBytes = Math.Max(0, totalBytes);
            _lastKnownDirWriteTicks = GetDirectoryWriteTicks(_diskCacheDirectory);
        }
        catch
        {
            // Cache cleanup is best-effort and must not fail thumbnail delivery.
        }
    }

    private static long TryGetFileLength(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    private static long GetDirectoryWriteTicks(string path)
    {
        try { return Directory.GetLastWriteTimeUtc(path).Ticks; }
        catch { return 0; }
    }

    private static bool TryTouchExisting(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return false;
        try
        {
            var now = DateTime.UtcNow;
            if (now - file.LastAccessTimeUtc >= TouchInterval) file.LastAccessTimeUtc = now;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return true;
    }

    private static void TouchCacheFile(string cachePath)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (now - File.GetLastAccessTimeUtc(cachePath) < TouchInterval)
                return;
            File.SetLastAccessTimeUtc(cachePath, now);
        }
        catch { }
    }

    private void AddToMemory(string key, byte[] bytes)
    {
        lock (_memorySync)
        {
            Interlocked.Exchange(ref _lastMemoryAccess, DateTime.UtcNow.Ticks);
            if (!_memoryCache.TryAdd(key, bytes)) return;
            _cacheNodes[key] = _cacheOrder.AddLast(key);
            Interlocked.Add(ref _memoryBytes, bytes.LongLength);

            while (_memoryCache.Count > MaxMemoryEntries || Interlocked.Read(ref _memoryBytes) > MaxMemoryBytes)
            {
                if (_cacheOrder.First is not { } oldest) break;
                RemoveFromMemory(oldest.Value);
            }
        }
    }

    public void TrimMemory(DateTime unusedBefore)
    {
        lock (_memorySync)
        {
            if (Interlocked.Read(ref _lastMemoryAccess) >= unusedBefore.Ticks) return;
            _memoryCache.Clear();
            _cacheOrder.Clear(); _cacheNodes.Clear();
            Interlocked.Exchange(ref _memoryBytes, 0);
            _failedThumbnails.Clear();
        }
    }

    private void RemoveFromMemory(string key)
    {
        lock (_memorySync)
        {
            if (_memoryCache.TryRemove(key, out var removed)) Interlocked.Add(ref _memoryBytes, -removed.LongLength);
            if (_cacheNodes.Remove(key, out var node)) _cacheOrder.Remove(node);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch { }
    }

    private static void ObserveTask(Task task)
    {
        if (!task.IsCompleted)
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        else if (task.IsFaulted)
            _ = task.Exception;
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(500);
            }
        }
        catch
        {
        }
    }
}
