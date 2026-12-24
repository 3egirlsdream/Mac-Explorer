using System.Text;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Plugins;

namespace MacExplorer.Services.Preview;

internal sealed record PreviewPluginProvider(
    string PluginId,
    string PluginVersion,
    string PluginName,
    string ProviderId,
    int Priority,
    long MaxFileBytes,
    string[] Extensions,
    string Mode = "image",
    bool SupportsCompactSurface = false)
{
    public bool SupportsSurface => Mode is "surface" or "both";
    public bool SupportsImage => Mode is "" or "image" or "both";
}

/// <summary>
/// Resolves enabled WASM preview plugin providers by single extension (via <see cref="Path.GetExtension"/>)
/// ordered by Priority DESC, PluginId ASC, ProviderId ASC.
/// Deduplicates PluginManager.Changed using a canonical provider signature to prevent re-match loops.
/// </summary>
internal sealed class PreviewPluginProviderRegistry : IPreviewPluginProviderChangeSource, IDisposable
{
    private readonly PluginManager _pluginManager;
    private readonly object _gate = new();
    private PreviewPluginProvider[] _providers = [];
    private string _signature = "";
    private bool _disposed;

    public event Action? ProvidersChanged;

    public PreviewPluginProviderRegistry(PluginManager pluginManager)
    {
        _pluginManager = pluginManager;
        RefreshSnapshot(notify: false);
        _pluginManager.Changed += OnPluginManagerChanged;
    }

    public IReadOnlyList<PreviewPluginProvider> Providers => Volatile.Read(ref _providers);

    public IReadOnlyList<PreviewPluginProvider> Match(FileSystemEntry entry)
        => entry.IsDirectory ? [] : Match(entry.Name);

    public IReadOnlyList<PreviewPluginProvider> Match(string fileNameOrPath)
    {
        var ext = PreviewExtensionHelper.NormalizeFromFileName(fileNameOrPath);
        if (string.IsNullOrEmpty(ext)) return [];
        var all = Volatile.Read(ref _providers);
        List<PreviewPluginProvider>? matches = null;
        foreach (var provider in all)
        {
            if (Array.IndexOf(provider.Extensions, ext) >= 0)
            {
                matches ??= [];
                matches.Add(provider);
            }
        }
        return matches is null ? [] : matches;
    }

    private void OnPluginManagerChanged()
    {
        if (!_disposed)
            RefreshSnapshot(notify: true);
    }

    internal void RefreshSnapshot(bool notify)
    {
        var list = new List<PreviewPluginProvider>();
        foreach (var plugin in _pluginManager.Plugins)
        {
            if (!plugin.Enabled || plugin.Manifest.ApiVersion is not (3 or 4))
                continue;
            if (!string.Equals(plugin.Manifest.Runtime, "wasm-wasip1", StringComparison.Ordinal))
                continue;
            var previews = plugin.Manifest.Contributions?.Previews;
            if (previews is not { Length: > 0 })
                continue;
            var maxMb = Math.Clamp(
                plugin.Manifest.Limits?.MaxPreviewFileMb ?? PreviewLimits.DefaultMaxPluginPreviewFileMb,
                PreviewLimits.MinPreviewFileMb,
                PreviewLimits.MaxPreviewFileMb);
            var maxBytes = maxMb * 1024L * 1024L;
            foreach (var p in previews)
            {
                if (p == null || string.IsNullOrWhiteSpace(p.Id) || p.Extensions is not { Length: > 0 })
                    continue;
                var normalizedExts = p.Extensions
                    .Where(PreviewExtensionHelper.IsValidDeclaredExtension)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToArray();
                if (normalizedExts.Length == 0) continue;
                var mode = string.IsNullOrWhiteSpace(p.Mode) ? "image" : p.Mode.Trim().ToLowerInvariant();
                if (mode is not ("image" or "surface" or "both"))
                    mode = "image";
                list.Add(new PreviewPluginProvider(
                    plugin.Manifest.Id,
                    plugin.Manifest.Version,
                    plugin.Manifest.Name,
                    p.Id,
                    p.Priority,
                    maxBytes,
                    normalizedExts,
                    mode,
                    mode is "surface" or "both" && p.SupportsCompactSurface));
            }
        }

        var ordered = list
            .OrderByDescending(p => p.Priority)
            .ThenBy(p => p.PluginId, StringComparer.Ordinal)
            .ThenBy(p => p.ProviderId, StringComparer.Ordinal)
            .ToArray();

        var sig = BuildSignature(ordered);
        bool changed;
        lock (_gate)
        {
            changed = !string.Equals(_signature, sig, StringComparison.Ordinal);
            if (changed)
            {
                _signature = sig;
                Volatile.Write(ref _providers, ordered);
            }
        }
        if (changed && notify)
            ProvidersChanged?.Invoke();
    }

    internal static async Task<MacExplorer.Views.PluginSurfaceView?> TryOpenInteractiveSurfaceAsync(
        PreviewPluginProvider provider,
        PluginManager pluginManager,
        string previewPath,
        string sessionId,
        string mode,
        bool isDarkTheme,
        int viewportWidthPx,
        int viewportHeightPx,
        double scaleFactor,
        string culture,
        CancellationToken token)
    {
        PluginSession? session = null;
        try
        {
            var files = new[] { new PluginFile(previewPath) };
            session = await pluginManager.OpenSurfaceSessionAsync(provider.PluginId, files, token);
            var inv = new PluginInvocation(sessionId, provider.ProviderId, files, session.WorkDirectory)
            {
                Culture = culture
            };
            var payload = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)
            {
                ["mode"] = System.Text.Json.JsonSerializer.SerializeToElement(mode, PluginJsonContext.Default.String),
                ["theme"] = System.Text.Json.JsonSerializer.SerializeToElement(isDarkTheme ? "dark" : "light", PluginJsonContext.Default.String),
                ["viewportWidthPx"] = System.Text.Json.JsonSerializer.SerializeToElement(viewportWidthPx, PluginJsonContext.Default.Int32),
                ["viewportHeightPx"] = System.Text.Json.JsonSerializer.SerializeToElement(viewportHeightPx, PluginJsonContext.Default.Int32),
                ["scaleFactor"] = System.Text.Json.JsonSerializer.SerializeToElement(scaleFactor, PluginJsonContext.Default.Double),
            };
            var schema = await session.OpenSurfaceV2Async(
                provider.ProviderId,
                inv,
                payload,
                transientAuthorizedRoots: null,
                PreviewLimits.PluginOpenTimeout,
                token);
            if (token.IsCancellationRequested)
            {
                await session.DisposeAsync();
                return null;
            }
            var surfaceView = new MacExplorer.Views.PluginSurfaceView(
                session,
                inv,
                schema,
                ownsSession: true,
                showEmbeddedHeader: false,
                token);
            session = null;
            return surfaceView;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (session != null) await session.DisposeAsync();
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Preview plugin surface open failed ({provider.PluginId}/{provider.ProviderId}): {ex.Message}");
            if (session != null) await session.DisposeAsync();
            return null;
        }
    }

    private static string BuildSignature(PreviewPluginProvider[] providers)
    {
        var sb = new StringBuilder(256);
        foreach (var p in providers)
        {
            sb.Append(p.PluginId).Append('|')
              .Append(p.PluginVersion).Append('|')
              .Append(p.ProviderId).Append('|')
              .Append(p.Priority).Append('|')
              .Append(p.MaxFileBytes).Append('|')
              .Append(p.Mode).Append('|')
              .Append(p.SupportsCompactSurface ? '1' : '0').Append('|')
              .Append(string.Join(',', p.Extensions))
              .Append(';');
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pluginManager.Changed -= OnPluginManagerChanged;
    }
}
