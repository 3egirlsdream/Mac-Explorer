using MacExplorer.Serialization;
using MacExplorer.Services.Subscriptions;
using System.Text.Json;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MacExplorer.Models;

namespace MacExplorer.Services.Impl;

/// <summary>Owns the selected palette/texture source; windows compose it independently at their own size.</summary>
public sealed class BackgroundThemeService : IDisposable, IMemoryDiagnosticSource, IIdleMemoryCache
{
    internal const string SettingKey = "background_theme";
    private const string StartupCacheSigFile = "startup_cache.sig";
    private readonly ISettingsService _settings;
    private readonly string _directory;
    private readonly HashSet<object> _consumers = [];
    private readonly HashSet<object> _settingsConsumers = [];
    private static readonly TimeSpan SteadyStateReleaseDelay = TimeSpan.FromSeconds(15);
    private BackgroundThemeArtwork? _artwork;
    private Task? _initialization;
    private bool _initializationFull;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _steadyStateReleaseCts;
    private DateTime _lastUsedUtc = DateTime.UtcNow;
    private int _generation;
    private bool _disposed;
    public event Action? Changed;
    public BackgroundThemeOptions Options { get; private set; }
    public Bitmap? Image => _artwork?.Preview;
    public Bitmap? GetPreview(bool dark) => dark ? _artwork?.DarkPreview : Image;
    internal bool HasFullArtwork => _artwork is { IsPreviewOnly: false };
    internal int ActiveConsumerCount => _consumers.Count;
    private bool HasConfiguredSource => Options.ImageFile.Length > 0 || Options.PresetId.Length > 0;
    private bool NeedsFullArtwork() => Options.Enabled && HasConfiguredSource && _artwork is not { IsPreviewOnly: false };
    internal BackgroundThemeArtwork? AcquireArtwork()
    {
        if (_artwork == null) return null;
        CancelSteadyStateRelease();
        _lastUsedUtc = DateTime.UtcNow;
        return _artwork.Retain();
    }

    internal async Task<BackgroundThemeArtwork?> AcquireFullArtworkAsync(CancellationToken token = default)
    {
        if (_disposed) return null;
        CancelSteadyStateRelease();
        _lastUsedUtc = DateTime.UtcNow;
        if (NeedsFullArtwork())
        {
            var initTask = InitializeAsync();
            if (!initTask.IsCompleted)
                await initTask.WaitAsync(token);
        }
        return AcquireArtwork();
    }

    internal void RegisterConsumer(object consumer)
    {
        _consumers.Add(consumer);
        _lastUsedUtc = DateTime.UtcNow;
    }
    internal void UnregisterConsumer(object consumer)
    {
        if (_consumers.Remove(consumer))
            _lastUsedUtc = DateTime.UtcNow;
    }

    internal void RegisterSettingsConsumer(object consumer)
    {
        _settingsConsumers.Add(consumer);
        _lastUsedUtc = DateTime.UtcNow;
    }

    internal void UnregisterSettingsConsumer(object consumer)
    {
        if (_settingsConsumers.Remove(consumer))
            _lastUsedUtc = DateTime.UtcNow;
    }

    internal void NotifyConsumerRenderSettled()
    {
        if (_disposed || !HasFullArtwork || !Options.Enabled || _consumers.Count == 0)
            return;
        if (HasSettingsViewListener() || HasRenderingConsumer())
            return;

        CancelSteadyStateRelease();
        var cts = new CancellationTokenSource();
        _steadyStateReleaseCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SteadyStateReleaseDelay, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _disposed)
                    return;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!token.IsCancellationRequested
                        && !_disposed
                        && _consumers.Count > 0
                        && !HasSettingsViewListener()
                        && !HasRenderingConsumer())
                    {
                        ReleaseTexture();
                    }
                }, DispatcherPriority.Background);
            }
            catch (OperationCanceledException) { }
            finally
            {
                Interlocked.CompareExchange(ref _steadyStateReleaseCts, null, cts);
                cts.Dispose();
            }
        });
    }

    private bool HasRenderingConsumer()
    {
        foreach (var consumer in _consumers)
        {
            if (consumer is MacExplorer.Controls.WindowBackgroundTheme { IsRendering: true }
                || consumer is MacExplorer.Controls.WindowBackgroundTheme { Frame: null })
                return true;
        }
        return false;
    }

    private void CancelPendingLoad()
    {
        var cts = Interlocked.Exchange(ref _loadCts, null);
        if (cts == null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void CancelSteadyStateRelease()
    {
        var cts = Interlocked.Exchange(ref _steadyStateReleaseCts, null);
        if (cts == null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }
    public bool IsActive => Options.Enabled && _artwork?.Preview != null && Volatile.Read(ref _hasThemeAccess);
    internal bool HasThemeAccess => Volatile.Read(ref _hasThemeAccess);

    private string StartupCachePath(bool dark)
        => Path.Combine(_directory, dark ? "startup_cache_dark.png" : "startup_cache_light.png");

    private string StartupCacheSignaturePath => Path.Combine(_directory, StartupCacheSigFile);

    internal static string ComputeStartupCacheSignature(BackgroundThemeOptions options)
    {
        var normalized = options.Normalize();
        var sb = new System.Text.StringBuilder();
        sb.Append(normalized.PresetId).Append('|')
            .Append(normalized.ImageFile).Append('|')
            .Append(normalized.Strength).Append('|')
            .Append(normalized.TextureStrength);
        foreach (var entry in normalized.Colors.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            var c = entry.Value.Normalize();
            sb.Append('|').Append(entry.Key).Append('=').Append(c.PaletteId).Append(':').Append(c.CustomColor);
        }
        return sb.ToString();
    }

    internal SkiaSharp.SKBitmap? TryLoadStartupCacheBitmap(bool dark)
    {
        if (_disposed || !Options.Enabled || !HasConfiguredSource || !HasThemeAccess)
            return null;
        try
        {
            var sigPath = StartupCacheSignaturePath;
            var imgPath = StartupCachePath(dark);
            if (!File.Exists(sigPath) || !File.Exists(imgPath))
                return null;
            var storedSig = File.ReadAllText(sigPath).Trim();
            if (!string.Equals(storedSig, ComputeStartupCacheSignature(Options), StringComparison.Ordinal))
                return null;
            var bmp = SkiaSharp.SKBitmap.Decode(imgPath);
            if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0)
            {
                bmp?.Dispose();
                return null;
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    internal void SaveStartupCache(SkiaSharp.SKBitmap composed, bool dark, BackgroundThemeOptions options)
    {
        if (_disposed || !options.Enabled || !Options.Enabled || !HasConfiguredSource)
            return;
        var expectedSig = ComputeStartupCacheSignature(options);
        if (!string.Equals(expectedSig, ComputeStartupCacheSignature(Options), StringComparison.Ordinal))
            return;
        try
        {
            Directory.CreateDirectory(_directory);
            const int maxDim = 640;
            var size = BoundedImageDecoder.Fit(composed.Width, composed.Height, maxDim);
            SkiaSharp.SKBitmap target = composed;
            var ownsTarget = false;
            if (size.Width < composed.Width || size.Height < composed.Height)
            {
                target = composed.Resize(
                    new SkiaSharp.SKImageInfo(size.Width, size.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul),
                    new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear));
                ownsTarget = true;
            }
            try
            {
                using var encoded = target.Encode(SkiaSharp.SKEncodedImageFormat.Png, 85);
                if (encoded == null) return;
                var imgPath = StartupCachePath(dark);
                var tmpPath = imgPath + ".tmp";
                using (var fs = File.Create(tmpPath)) encoded.SaveTo(fs);
                File.Move(tmpPath, imgPath, overwrite: true);

                var sigPath = StartupCacheSignaturePath;
                var sigTmp = sigPath + ".tmp";
                File.WriteAllText(sigTmp, expectedSig);
                File.Move(sigTmp, sigPath, overwrite: true);
            }
            finally
            {
                if (ownsTarget) target.Dispose();
            }
        }
        catch { }
    }

    private void DeleteStartupCache()
    {
        foreach (var path in (string[])[StartupCacheSignaturePath, StartupCachePath(false), StartupCachePath(true)])
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
    private readonly FeatureAccessService? _access;
    private bool _hasThemeAccess;
    private void OnAccessChanged()
    {
        Volatile.Write(ref _hasThemeAccess, _access?.CanUse(PremiumFeature.BackgroundThemes) ?? !DistributionChannel.IsAppStore);
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            if (Volatile.Read(ref _hasThemeAccess) && NeedsFullArtwork())
            {
                _initialization = null;
                _initializationFull = false;
                _ = InitializeAsync();
            }
            Changed?.Invoke();
        });
    }
    public string? ErrorKey { get; private set; }

    public BackgroundThemeService(ISettingsService settings, FeatureAccessService? access = null)
        : this(settings, Path.Combine(RuntimePaths.DataDirectory, "Themes"), access) { }

    internal BackgroundThemeService(ISettingsService settings, string directory, FeatureAccessService? access = null)
    {
        _access = access;
        _hasThemeAccess = access?.CanUse(PremiumFeature.BackgroundThemes) ?? !DistributionChannel.IsAppStore;
        if (_access != null) _access.Changed += OnAccessChanged;
        _settings = settings;
        _directory = directory;
        MemoryDiagnostics.Register(this);
        MemoryCacheMaintenance.Register(this);
        try { Options = (JsonSerializer.Deserialize(settings.Get(SettingKey) ?? "{}", AppJsonContext.Default.BackgroundThemeOptions) ?? new()).Normalize(); }
        catch (JsonException) { Options = new(); }
    }

    MemoryDiagnosticState IMemoryDiagnosticSource.GetMemoryState() => new("background-source", _artwork == null ? 0 : 1,
        (_artwork?.Texture is { } texture ? (long)texture.RowBytes * texture.Height : 0)
        + (_artwork?.Preview is { } preview ? (long)preview.PixelSize.Width * preview.PixelSize.Height * (_artwork.HasDistinctDarkPreview ? 8 : 4) : 0));

    public Task InitializeAsync()
    {
        if (_disposed || !HasConfiguredSource) return Task.CompletedTask;
        var needFull = Options.Enabled;
        if (_initialization != null && (_initializationFull || !needFull))
            return _initialization;
        _initializationFull = needFull;
        return _initialization = LoadAsync(needFull);
    }

    internal async Task InitializeForDisplayAsync()
    {
        if (_access != null) await _access.StartAsync();
        await InitializeAsync();
    }

    private async Task LoadAsync(bool fullTexture)
    {
        if (!HasConfiguredSource) return;
        CancelPendingLoad();
        var loadCts = new CancellationTokenSource();
        _loadCts = loadCts;
        var loadToken = loadCts.Token;
        var generation = ++_generation;
        var options = Options;
        BackgroundThemeArtwork? artwork = null;
        try
        {
            artwork = await LoadArtworkAsync(options, previewOnly: !fullTexture, loadToken);
            if (loadToken.IsCancellationRequested || _disposed || generation != _generation) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (loadToken.IsCancellationRequested || _disposed || generation != _generation) return;
                artwork.ReleaseEncoded();
                var old = _artwork;
                _artwork = artwork; artwork = null;
                _lastUsedUtc = DateTime.UtcNow;
                ErrorKey = null;
                Changed?.Invoke();
                old?.Dispose();
            });
        }
        catch (OperationCanceledException) when (loadToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (loadToken.IsCancellationRequested || _disposed || generation != _generation) return;
                ErrorKey = "background.unavailable";
                Changed?.Invoke();
            });
        }
        finally
        {
            artwork?.Dispose();
            Interlocked.CompareExchange(ref _loadCts, null, loadCts);
            loadCts.Dispose();
        }
    }

    public async Task ImportAsync(Stream source, string displayName, CancellationToken token = default)
    {
        FeatureAccess.Require(PremiumFeature.BackgroundThemes);
        Dispatcher.UIThread.VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialization is { IsCompleted: false } pending) await pending;
        token.ThrowIfCancellationRequested();
        var generation = ++_generation;
        BackgroundThemeArtwork? artwork = null;
        var file = Guid.NewGuid().ToString("N") + ".png";
        var path = Path.Combine(_directory, file);
        try
        {
            artwork = await Task.Run(async () =>
            {
                Directory.CreateDirectory(_directory);
                if (source.CanSeek && source.Position == 0)
                    return BackgroundThemeArtwork.Import(source, path, token);

                // Decoders may rewind. Only spool streams without a usable origin.
                await using var spool = new FileStream(path + ".tmp", FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                var chunk = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    int count;
                    while ((count = await source.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
                    {
                        if (spool.Position + count > BoundedImageDecoder.MaxEncodedBytes) throw new InvalidDataException();
                        await spool.WriteAsync(chunk.AsMemory(0, count), token).ConfigureAwait(false);
                    }
                }
                finally { System.Buffers.ArrayPool<byte>.Shared.Return(chunk); }
                spool.Position = 0;
                return BackgroundThemeArtwork.Import(spool, path, token);
            }, token);
            token.ThrowIfCancellationRequested();
            if (_disposed || generation != _generation) return;
            var previous = Options.ImageFile;
            var old = _artwork;
            _artwork = artwork; artwork = null;
            _initialization = Task.CompletedTask;
            _initializationFull = true;
            _lastUsedUtc = DateTime.UtcNow;
            Options = (Options with { Enabled = true, PresetId = "", ImageFile = file, DisplayName = displayName }).Normalize();
            ErrorKey = null;
            Save();
            DeleteStartupCache();
            old?.Dispose();
            DeleteManagedFile(previous);
        }
        finally
        {
            artwork?.Dispose();
            if (Options.ImageFile != file) DeleteManagedFile(file);
        }
    }

    public async Task SelectPresetAsync(string presetId, CancellationToken token = default, BackgroundThemeColorSelection? colors = null)
    {
        FeatureAccess.Require(PremiumFeature.BackgroundThemes);
        Dispatcher.UIThread.VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialization is { IsCompleted: false } pending) await pending;
        var preset = BackgroundThemePresets.Find(presetId);
        if (presetId.Length > 0 && preset == null) throw new ArgumentException("Unknown background preset.", nameof(presetId));
        var options = (Options with { PresetId = presetId, Enabled = true,
            Colors = colors == null || preset == null ? Options.Colors : Options.Colors.SetItem(presetId, colors.Normalize()),
            TextureStrength = presetId == Options.PresetId ? Options.TextureStrength : preset?.TextureStrength ?? Options.TextureStrength }).Normalize();
        var generation = ++_generation;
        if (presetId == Options.PresetId && preset != null && _artwork is { IsPreviewOnly: false })
        {
            token.ThrowIfCancellationRequested();
            _artwork.UpdatePreviews(options);
            _lastUsedUtc = DateTime.UtcNow;
            Options = options;
            Save();
            return;
        }
        BackgroundThemeArtwork? artwork = await LoadArtworkAsync(options, previewOnly: false, token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (_disposed || generation != _generation) return;
            artwork.ReleaseEncoded();
            var old = _artwork;
            _artwork = artwork; artwork = null;
            _initialization = Task.CompletedTask;
            _initializationFull = true;
            _lastUsedUtc = DateTime.UtcNow;
            Options = options;
            ErrorKey = null;
            Save();
            DeleteStartupCache();
            old?.Dispose();
        }
        finally { artwork?.Dispose(); }
    }

    private async Task<BackgroundThemeArtwork> LoadArtworkAsync(BackgroundThemeOptions options, bool previewOnly, CancellationToken token)
    {
        if (options.PresetId.Length == 0)
        {
            return await Task.Run(() => BackgroundThemeArtwork.LoadFile(
                Path.Combine(_directory, options.ImageFile), previewOnly, token), token);
        }
        var preset = BackgroundThemePresets.Find(options.PresetId) ?? throw new InvalidDataException();
        return await Task.Run(() =>
        {
            if (previewOnly)
            {
                using var previewTexture = preset.TextureAsset == null ? null : BackgroundThemeArtwork.DecodePresetPreview(preset.TextureAsset, token);
                token.ThrowIfCancellationRequested();
                using var preview = BackgroundThemeComposition.Render(previewTexture, options, 360, 240, false, token);
                using var darkPreview = BackgroundThemeComposition.Render(previewTexture, options, 360, 240, true, token);
                var light = BackgroundThemeArtwork.ToBitmap(preview);
                try { return new BackgroundThemeArtwork(null, light, [], BackgroundThemeArtwork.ToBitmap(darkPreview), isPreviewOnly: true); }
                catch { light.Dispose(); throw; }
            }
            var texture = preset.TextureAsset == null ? null : BackgroundThemeArtwork.DecodePresetTexture(preset.TextureAsset, token);
            try
            {
                token.ThrowIfCancellationRequested();
                using var preview = BackgroundThemeComposition.Render(texture, options, 360, 240, false, token);
                using var darkPreview = BackgroundThemeComposition.Render(texture, options, 360, 240, true, token);
                var light = BackgroundThemeArtwork.ToBitmap(preview);
                try { return new BackgroundThemeArtwork(texture, light, [], BackgroundThemeArtwork.ToBitmap(darkPreview)); }
                catch { light.Dispose(); throw; }
            }
            catch { texture?.Dispose(); throw; }
        }, token);
    }

    public void Update(bool enabled, int strength)
    {
        if (enabled || strength != (Options.PresetId.Length == 0 ? Options.Strength : Options.TextureStrength)) FeatureAccess.Require(PremiumFeature.BackgroundThemes);
        Dispatcher.UIThread.VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var options = (Options.PresetId.Length == 0
            ? Options with { Enabled = enabled, Strength = strength }
            : Options with { Enabled = enabled, TextureStrength = strength }).Normalize();
        if (options == Options) return;
        var wasEnabled = Options.Enabled;
        Options = options;
        _lastUsedUtc = DateTime.UtcNow;
        if (!enabled)
        {
            DeleteStartupCache();
            ReleaseTexture();
        }
        else if (!wasEnabled && NeedsFullArtwork())
        {
            _initialization = null;
            _initializationFull = false;
            _ = InitializeAsync();
        }
        Save(deferred: true);
    }

    public void UpdateCustomColor(string presetId, string color) => UpdateColors(presetId, new("custom", color));

    internal void RestorePresetColors(string presetId) => UpdateColors(presetId, new());

    private void UpdateColors(string presetId, BackgroundThemeColorSelection colors)
    {
        FeatureAccess.Require(PremiumFeature.BackgroundThemes);
        Dispatcher.UIThread.VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (presetId != Options.PresetId || BackgroundThemePresets.Find(presetId) == null) return;
        var selection = colors.Normalize();
        if (Options.GetColors(presetId) == selection) return;
        var options = Options with { Colors = Options.Colors.SetItem(presetId, selection) };
        _lastUsedUtc = DateTime.UtcNow;
        Options = options;
        DeleteStartupCache();
        if (_artwork is { IsPreviewOnly: false })
            _artwork.UpdatePreviews(options);
        else if (NeedsFullArtwork() || _artwork is { IsPreviewOnly: true })
        {
            _initialization = null;
            _initializationFull = false;
            _ = InitializeAsync();
        }
        Save(deferred: true);
    }

    public void Reset()
    {
        Dispatcher.UIThread.VerifyAccess();
        CancelPendingLoad();
        CancelSteadyStateRelease();
        ++_generation;
        var previous = Options.ImageFile;
        var old = _artwork;
        _artwork = null;
        _initialization = null;
        _initializationFull = false;
        Options = new();
        ErrorKey = null;
        Save();
        DeleteStartupCache();
        old?.Dispose();
        DeleteManagedFile(previous);
    }

    internal void TrimMemory(DateTime unusedBefore)
    {
        if (_disposed || _artwork == null) return;
        if (_lastUsedUtc > unusedBefore) return;
        var hasAccess = Volatile.Read(ref _hasThemeAccess);
        if (Options.Enabled && hasAccess && _consumers.Count > 0)
        {
            if (!HasSettingsViewListener() && !HasRenderingConsumer())
                ReleaseTexture();
            return;
        }
        if (HasSettingsViewListener())
        {
            if (!Options.Enabled || !hasAccess) ReleaseTexture();
            return;
        }
        ReleaseArtwork();
    }

    void IIdleMemoryCache.TrimMemory(DateTime unusedBefore) => TrimMemory(unusedBefore);

    private void ReleaseTexture()
    {
        if (_artwork is not { Texture: not null } current) return;
        CancelPendingLoad();
        ++_generation;
        _initialization = null;
        _initializationFull = false;
        var previewOnly = current.DetachPreviewOnly();
        _artwork = previewOnly;
        current.Dispose();
    }

    private void ReleaseArtwork()
    {
        CancelPendingLoad();
        ++_generation;
        _initialization = null;
        _initializationFull = false;
        var old = _artwork;
        if (old == null) return;
        _artwork = null;
        Changed?.Invoke();
        old.Dispose();
    }

    private bool HasSettingsViewListener()
    {
        if (_settingsConsumers.Count > 0) return true;
        var handlers = Changed;
        if (handlers == null) return false;
        foreach (var handler in handlers.GetInvocationList())
            if (handler.Target is MacExplorer.Controls.BackgroundThemeSettingsView) return true;
        return false;
    }

    private void Save(bool deferred = false)
    {
        var json = JsonSerializer.Serialize(Options, AppJsonContext.Default.BackgroundThemeOptions);
        if (deferred) _settings.SetDeferred(SettingKey, json);
        else _settings.Set(SettingKey, json);
        Changed?.Invoke();
    }

    private void DeleteManagedFile(string file)
    {
        // Only files created by this service may be removed, never the imported source.
        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _) || Path.GetExtension(file) != ".png") return;
        try { File.Delete(Path.Combine(_directory, Path.GetFileName(file))); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _disposed = true; ++_generation;
        CancelPendingLoad();
        CancelSteadyStateRelease();
        _consumers.Clear();
        _settingsConsumers.Clear();
        _initialization = null;
        _initializationFull = false;
        var old = _artwork; _artwork = null;
        Changed?.Invoke();
        if (_access != null) _access.Changed -= OnAccessChanged;
        Changed = null;
        old?.Dispose();
    }

}
