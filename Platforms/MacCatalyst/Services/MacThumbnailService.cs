using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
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

    private const int MaxMemoryEntries = 300;
    private const long MaxMemoryBytes = 32L * 1024 * 1024;
    private const long DefaultMaxDiskBytes = 256L * 1024 * 1024;
    private const double DefaultDiskTargetRatio = 0.8;
    private static readonly TimeSpan GenerationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NativeImageTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RawDecodeTimeout = TimeSpan.FromSeconds(30);
    private static readonly SemaphoreSlim RawDecodeGate = new(1, 1);
    internal event Action? RawDecodeQueued;
    private readonly ConcurrentDictionary<string, byte[]> _memoryCache = new();
    private readonly LinkedList<string> _cacheOrder = new();
    private readonly Dictionary<string, LinkedListNode<string>> _cacheNodes = new(StringComparer.Ordinal);
    internal int CacheOrderCount { get { lock (_memorySync) return _cacheOrder.Count; } }
    private readonly ConcurrentDictionary<string, DateTime> _failedThumbnails = new();
    // Bound native process work independently from cache publication/maintenance.
    private readonly SemaphoreSlim _generationGate;
    private readonly SemaphoreSlim _cacheWriteGate = new(1, 1);
    // Fixed stripes avoid retaining one semaphore for every file ever visited.
    // A collision only serializes unrelated keys; identical keys always share a gate.
    private readonly SemaphoreSlim[] _requestGates = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly string _diskCacheDirectory;
    private readonly long _maxDiskBytes;
    private readonly long _targetDiskBytes;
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
        Directory.CreateDirectory(_diskCacheDirectory);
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

    public async Task<ThumbnailResult?> GetThumbnailResultAsync(
        string filePath,
        int maxPixelSize,
        CancellationToken ct = default)
    {
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        if (!SupportsThumbnailExtension(extension) || !DirectoryAccess.Current.CanAccess(filePath) || !File.Exists(filePath)
            || MacOS.MacSandboxNative.IsDataless(filePath))
            return null;

        // Version generated thumbnails separately so older generic audio glyphs are never reused.
        var isImage = IsImageFile(extension);
        var cacheKey = $"{GetThumbnailCachePrefix(extension, isImage)}{filePath}:{File.GetLastWriteTimeUtc(filePath).Ticks}:{maxPixelSize}";
        return await GetOrCreateThumbnailAsync(cacheKey,
            (outputPath, token) => GenerateThumbnailAsync(filePath, extension, outputPath, maxPixelSize, token),
            rememberFailure: true, ct,
            manageGenerationGate: !isImage || SvgThumbnailRenderer.Supports(extension))
            .ConfigureAwait(false);
    }

    internal static string GetThumbnailCachePrefix(string extension, bool isImage)
        => isImage ? "image-v3:" : AudioArtworkExtensions.Contains(extension) ? "audio-artwork-v1:" : "";

    private static readonly SemaphoreSlim ArchiveThumbnailReads = new(2, 2);
    private static readonly SemaphoreSlim[] ArchiveThumbnailGates = Enumerable.Range(0, 32)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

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
                    ? await GenerateThumbnailAsync(temporary, extension, output, pixels, token).ConfigureAwait(false) : null;
            }
            finally { Directory.Delete(Path.GetDirectoryName(temporary)!, recursive: true); }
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

            var stagingPath = CreateTemporaryPath("generated");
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
                    {
                        if (_failedThumbnails.Count >= MaxMemoryEntries) _failedThumbnails.Clear();
                        _failedThumbnails[cacheKey] = DateTime.UtcNow.AddMinutes(1);
                    }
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

    private async Task PublishCacheAsync(string cacheKey, string cachePath, byte[] bytes,
        string? stagingPath, CancellationToken ct)
    {
        await _cacheWriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (stagingPath != null)
                PromoteTemporaryFile(stagingPath, cachePath);
            else if (!File.Exists(cachePath))
                await WriteCacheFileAtomicallyAsync(cachePath, bytes, ct).ConfigureAwait(false);
            TouchCacheFile(cachePath);
            AddToMemory(cacheKey, bytes);
            _failedThumbnails.TryRemove(cacheKey, out _);
            // Keep the existing per-write disk budget and current-result protection.
            // Private .tmp-* staging files are not candidates for eviction.
            // Await inside this gate: Task.Run moves the scan off the caller thread,
            // not outside the critical section. Trims cannot overlap in this service.
            await Task.Run(() => TrimDiskCache(cachePath)).ConfigureAwait(false);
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
                _diskCacheDirectory, ct, ["face", bx.ToString(System.Globalization.CultureInfo.InvariantCulture),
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

    private async Task<byte[]?> GenerateThumbnailAsync(
        string sourcePath,
        string extension,
        string cachePath,
        int maxPixelSize,
        CancellationToken ct)
    {
        if (AudioArtworkExtensions.Contains(extension))
            return (await GenerateWithNativeHelperAsync(sourcePath, cachePath, maxPixelSize,
                _diskCacheDirectory, ct, ["artwork"]).ConfigureAwait(false)).Bytes;

        if (SvgThumbnailRenderer.Supports(extension) || EmbeddedThumbnailReader.Supports(extension))
        {
            var png = SvgThumbnailRenderer.Supports(extension)
                ? await SvgThumbnailRenderer.RenderFileAsync(sourcePath, extension == ".svgz", maxPixelSize, ct).ConfigureAwait(false)
                : await EmbeddedThumbnailReader.ReadPngAsync(sourcePath, extension, maxPixelSize, ct).ConfigureAwait(false);
            if (png != null)
                await WriteCacheFileAtomicallyAsync(cachePath, png, ct).ConfigureAwait(false);
            return png;
        }

        if (!IsImageFile(extension))
            return await GenerateQuickLookThumbnailAsync(sourcePath, cachePath, maxPixelSize, ct);

        byte[]? result;
        await _generationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var standardCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            standardCts.CancelAfter(GenerationTimeout + NativeImageTimeout);
            try
            {
                result = await GenerateImageWithFallbackAsync(
                    token => GenerateQuickLookThumbnailAsync(sourcePath, cachePath, maxPixelSize, token,
                        allowQlManageFallback: false),
                    token => GenerateSipsThumbnailAsync(sourcePath, cachePath, maxPixelSize, token),
                    NativeImageTimeout, standardCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                result = null;
            }
        }
        finally
        {
            _generationGate.Release();
        }

        if (result != null) return result;
        var rawSlot = RawDecodeGate.WaitAsync(ct);
        RawDecodeQueued?.Invoke();
        await rawSlot.ConfigureAwait(false);
        try
        {
            // RAW queue time does not consume its budget or a normal image slot.
            using var rawCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            rawCts.CancelAfter(RawDecodeTimeout);
            result = await Task.Run(() => LibRawThumbnailDecoder.Decode(sourcePath, maxPixelSize, rawCts.Token),
                rawCts.Token).ConfigureAwait(false);
            rawCts.Token.ThrowIfCancellationRequested();
            ct.ThrowIfCancellationRequested();
            if (result != null)
                await WriteCacheFileAtomicallyAsync(cachePath, result, ct).ConfigureAwait(false);
            return result;
        }
        finally
        {
            RawDecodeGate.Release();
        }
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

    private async Task<byte[]?> GenerateSipsThumbnailAsync(
        string sourcePath,
        string cachePath,
        int maxPixelSize,
        CancellationToken ct)
    {
        if (DistributionChannel.IsAppStore)
        {
            var nativeResult = (await GenerateWithNativeHelperAsync(sourcePath, cachePath, maxPixelSize,
                _diskCacheDirectory, ct, ["image"]).ConfigureAwait(false)).Bytes;
            if (nativeResult != null) return nativeResult;
        }
        else
        {
            var generatedPath = CreateTemporaryPath("thumbnail");
            try
            {
                var arguments = new[]
                {
                    "-Z", Math.Max(32, maxPixelSize).ToString(),
                    "--setProperty", "format", "png",
                    sourcePath, "--out", generatedPath
                };
                if (await RunSipsAsync(arguments, ct) && File.Exists(generatedPath))
                {
                    PromoteTemporaryFile(generatedPath, cachePath);
                    var generated = await File.ReadAllBytesAsync(cachePath, ct);
                    TouchCacheFile(cachePath);
                    return generated;
                }
            }
            finally
            {
                TryDelete(generatedPath);
            }
        }

        var info = new FileInfo(sourcePath);
        if (info.Length > 10 * 1024 * 1024) return null;

        var sourceBytes = await BoundedImageDecoder.ReadSourceAsync(sourcePath, ct);
        if (sourceBytes == null) return null;
        var normalized = BoundedImageDecoder.DecodePng(sourceBytes, maxPixelSize, ct);
        if (normalized == null) return null;
        await WriteCacheFileAtomicallyAsync(cachePath, normalized, ct);
        return normalized;
    }

    internal static bool ShouldFallbackToQlManage(bool helperAttempted, bool allowQlManageFallback, bool isAppStore)
        => !helperAttempted && allowQlManageFallback && !isAppStore;

    private readonly record struct NativeHelperResult(bool Attempted, byte[]? Bytes);

    private async Task<byte[]?> GenerateQuickLookThumbnailAsync(
        string sourcePath,
        string cachePath,
        int maxPixelSize,
        CancellationToken ct,
        bool allowQlManageFallback = true)
    {
        var outputDirectory = Path.Combine(_diskCacheDirectory, ".quicklook-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outputDirectory);
        try
        {
            var native = await GenerateWithNativeHelperAsync(sourcePath, cachePath, maxPixelSize, outputDirectory, ct).ConfigureAwait(false);
            if (native.Bytes != null || !ShouldFallbackToQlManage(native.Attempted, allowQlManageFallback, DistributionChannel.IsAppStore))
                return native.Bytes;

            var startInfo = new ProcessStartInfo
            {
                FileName = "/usr/bin/qlmanage",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in new[] { "-t", "-s", Math.Max(32, maxPixelSize).ToString(), "-o", outputDirectory, sourcePath })
                startInfo.ArgumentList.Add(argument);

            using var process = Process.Start(startInfo);
            if (process == null) return null;
            TrySetBelowNormalPriority(process);
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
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

            if (process.ExitCode != 0) return null;
            var generatedPath = Directory.EnumerateFiles(outputDirectory, "*.png").FirstOrDefault();
            if (generatedPath == null) return null;
            var temporaryPath = CreateTemporaryPath("quicklook");
            try
            {
                File.Move(generatedPath, temporaryPath, overwrite: true);
                PromoteTemporaryFile(temporaryPath, cachePath);
                var generated = await File.ReadAllBytesAsync(cachePath, ct);
                TouchCacheFile(cachePath);
                return generated;
            }
            finally
            {
                TryDelete(temporaryPath);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { Directory.Delete(outputDirectory, recursive: true); }
            catch { }
        }
    }

    private static async Task<NativeHelperResult> GenerateWithNativeHelperAsync(
        string sourcePath,
        string cachePath,
        int maxPixelSize,
        string outputDirectory,
        CancellationToken ct,
        IReadOnlyList<string>? imageArguments = null)
    {
        var helperPath = Path.Combine(RuntimePaths.BundleExecutableDirectory, "MacExplorer.Thumbnail");
        if (!File.Exists(helperPath)) return new(false, null);

        var generatedPath = Path.Combine(outputDirectory, ".thumbnail-" + Guid.NewGuid().ToString("N") + ".png");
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
            startInfo.ArgumentList.Add(sourcePath);
            startInfo.ArgumentList.Add(generatedPath);
            startInfo.ArgumentList.Add(Math.Max(imageArguments?.FirstOrDefault() == "face" ? 1 : 32, maxPixelSize).ToString());
            if (imageArguments != null)
                foreach (var argument in imageArguments) startInfo.ArgumentList.Add(argument);
            DirectoryAccess.Current.ConfigureHelper(startInfo, sourcePath, generatedPath);
            process = Process.Start(startInfo);
            if (process == null) return new(false, null);
            attempted = true;
            TrySetBelowNormalPriority(process);
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            await Task.WhenAll(stdout, stderr);
            if (process.ExitCode != 0 || !File.Exists(generatedPath))
            {
                if (process.ExitCode != 4 || imageArguments?.FirstOrDefault() != "artwork")
                    MemoryDiagnostics.Record("image.helper_failed", new ThumbnailHelperFailure("thumbnail-helper",
                                                                        process.ExitCode, maxPixelSize));
                return new(true, null);
            }

            PromoteTemporaryFile(generatedPath, cachePath);
            var bytes = await File.ReadAllBytesAsync(cachePath, ct);
            TouchCacheFile(cachePath);
            return new(true, bytes);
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
            return new(attempted, null);
        }
        finally
        {
            process?.Dispose();
            TryDelete(generatedPath);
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
        => Path.Combine(_diskCacheDirectory, $".tmp-{purpose}-{Guid.NewGuid():N}");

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
        catch
        {
            TryDelete(cachePath);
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
            TouchCacheFile(cachePath);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private static void PromoteTemporaryFile(string temporaryPath, string cachePath)
        => File.Move(temporaryPath, cachePath, overwrite: true);

    private void TrimDiskCache(string protectedPath)
    {
        try
        {
            var files = new DirectoryInfo(_diskCacheDirectory).EnumerateFiles("*.png", SearchOption.TopDirectoryOnly)
                .Where(info => !info.Name.StartsWith(".tmp-", StringComparison.Ordinal))
                .Where(info => info.Exists)
                .ToList();
            var totalBytes = files.Sum(info => info.Length);
            if (totalBytes <= _maxDiskBytes) return;

            foreach (var file in files.OrderBy(info => info.LastAccessTimeUtc))
            {
                if (totalBytes <= _targetDiskBytes) break;
                if (string.Equals(file.FullName, protectedPath, StringComparison.Ordinal)) continue;
                var length = file.Length;
                try
                {
                    file.Delete();
                    totalBytes -= length;
                }
                catch
                {
                    // Locked and concurrently removed files are skipped; the next write retries trimming.
                }
            }
        }
        catch
        {
            // Cache cleanup is best-effort and must not fail thumbnail delivery.
        }
    }

    private static void TouchCacheFile(string cachePath)
    {
        try { File.SetLastAccessTimeUtc(cachePath, DateTime.UtcNow); }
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

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }
}
