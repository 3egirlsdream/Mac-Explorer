using System.Text;
using System.Text.Json;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;

namespace MacExplorer.Services.Plugins;

/// <summary>
/// Bounded stale-while-revalidate snapshot cache for declarative plugin Surfaces.
/// Keeps only lightweight serialized <see cref="PluginSurfaceSchema"/> JSON (never live processes or bitmaps),
/// allowing instant first paint on tab reopen or app restart while live data refreshes in the background.
/// </summary>
internal sealed class PluginSurfaceSnapshotCache : IIdleMemoryCache
{
    internal const int MaxMemoryEntries = 16;
    internal const int MaxSnapshotBytes = 256 * 1024;

    private readonly record struct SnapshotKey(string PluginId, string SurfaceId, string Culture);

    private sealed class MemoryEntry(string pluginSha256, string schemaJson, DateTime lastUsedUtc)
    {
        public string PluginSha256 { get; } = pluginSha256;
        public string SchemaJson { get; } = schemaJson;
        public DateTime LastUsedUtc { get; set; } = lastUsedUtc;
    }

    private readonly PluginStorageService _storage;
    private readonly object _gate = new();
    private readonly Dictionary<SnapshotKey, MemoryEntry> _memory = new();
    private readonly int _maxMemoryEntries;
    private readonly int _maxSnapshotBytes;

    public PluginSurfaceSnapshotCache(
        PluginStorageService storage,
        int maxMemoryEntries = MaxMemoryEntries,
        int maxSnapshotBytes = MaxSnapshotBytes)
    {
        _storage = storage;
        _maxMemoryEntries = Math.Max(1, maxMemoryEntries);
        _maxSnapshotBytes = Math.Max(1024, maxSnapshotBytes);
        MemoryCacheMaintenance.Register(this);
    }

    internal int MemoryEntryCount
    {
        get
        {
            lock (_gate) return _memory.Count;
        }
    }

    public bool TryGetV2(
        string pluginId,
        string surfaceId,
        string culture,
        string pluginSha256,
        out PluginSurfaceV2Schema? schema)
    {
        schema = null;
        if (!TryReadSnapshotJson(pluginId, surfaceId, culture, pluginSha256, out var key, out var json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                RemoveKey(key);
                return false;
            }
            if (IsV2Json(doc.RootElement))
            {
                schema = JsonSerializer.Deserialize(json, PluginJsonContext.Default.PluginSurfaceV2Schema);
                return schema?.Root != null;
            }
            var v1 = JsonSerializer.Deserialize(json, PluginJsonContext.Default.PluginSurfaceSchema);
            if (v1?.Root == null) return false;
            schema = SurfaceV1ToV2Adapter.ConvertSchema(v1);
            return true;
        }
        catch
        {
            RemoveKey(key);
            return false;
        }
    }

    public bool TryGet(
        string pluginId,
        string surfaceId,
        string culture,
        string pluginSha256,
        out PluginSurfaceSchema? schema)
    {
        schema = null;
        if (!TryReadSnapshotJson(pluginId, surfaceId, culture, pluginSha256, out var key, out var json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || IsV2Json(doc.RootElement))
                return false;
            schema = JsonSerializer.Deserialize(json, PluginJsonContext.Default.PluginSurfaceSchema);
            return schema?.Root != null;
        }
        catch
        {
            RemoveKey(key);
            return false;
        }
    }

    private bool TryReadSnapshotJson(
        string pluginId,
        string surfaceId,
        string culture,
        string pluginSha256,
        out SnapshotKey key,
        out string json)
    {
        json = "";
        key = default;
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(surfaceId) || string.IsNullOrWhiteSpace(pluginSha256))
            return false;

        var normCulture = NormalizeCulture(culture);
        key = new SnapshotKey(pluginId, surfaceId, normCulture);

        lock (_gate)
        {
            if (_memory.TryGetValue(key, out var entry))
            {
                if (string.Equals(entry.PluginSha256, pluginSha256, StringComparison.Ordinal))
                {
                    entry.LastUsedUtc = DateTime.UtcNow;
                    json = entry.SchemaJson;
                    return true;
                }
                _memory.Remove(key);
            }
        }

        try
        {
            var persisted = _storage.GetSurfaceSnapshot(pluginId, surfaceId, normCulture);
            if (persisted is not { } row)
                return false;
            if (!string.Equals(row.PluginSha256, pluginSha256, StringComparison.Ordinal) ||
                Encoding.UTF8.GetByteCount(row.SchemaJson) > _maxSnapshotBytes)
            {
                _storage.DeleteSurfaceSnapshot(pluginId, surfaceId, normCulture);
                return false;
            }
            json = row.SchemaJson;
            PutMemory(key, pluginSha256, json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsV2Json(JsonElement root)
        => (root.TryGetProperty("a2UiVersion", out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt32() >= 2)
           || (root.TryGetProperty("a2uiVersion", out var v2) && v2.ValueKind == JsonValueKind.Number && v2.GetInt32() >= 2);

    public bool SaveV2(
        string pluginId,
        string surfaceId,
        string culture,
        string pluginSha256,
        PluginSurfaceV2Schema schema)
    {
        if (string.IsNullOrWhiteSpace(pluginId) ||
            string.IsNullOrWhiteSpace(surfaceId) ||
            string.IsNullOrWhiteSpace(pluginSha256) ||
            schema.Root == null)
            return false;

        string json;
        try
        {
            json = JsonSerializer.Serialize(schema, PluginJsonContext.Default.PluginSurfaceV2Schema);
        }
        catch
        {
            return false;
        }

        return SaveSnapshotJson(pluginId, surfaceId, culture, pluginSha256, json);
    }

    public bool Save(
        string pluginId,
        string surfaceId,
        string culture,
        string pluginSha256,
        PluginSurfaceSchema schema)
    {
        if (string.IsNullOrWhiteSpace(pluginId) ||
            string.IsNullOrWhiteSpace(surfaceId) ||
            string.IsNullOrWhiteSpace(pluginSha256) ||
            schema.Root == null)
            return false;

        string json;
        try
        {
            json = JsonSerializer.Serialize(schema, PluginJsonContext.Default.PluginSurfaceSchema);
        }
        catch
        {
            return false;
        }

        return SaveSnapshotJson(pluginId, surfaceId, culture, pluginSha256, json);
    }

    private bool SaveSnapshotJson(
        string pluginId,
        string surfaceId,
        string culture,
        string pluginSha256,
        string json)
    {
        var normCulture = NormalizeCulture(culture);
        var key = new SnapshotKey(pluginId, surfaceId, normCulture);

        if (Encoding.UTF8.GetByteCount(json) > _maxSnapshotBytes)
        {
            RemoveKey(key);
            return false;
        }

        PutMemory(key, pluginSha256, json);
        try
        {
            _storage.SaveSurfaceSnapshot(pluginId, surfaceId, normCulture, pluginSha256, json);
        }
        catch { }
        return true;
    }

    public void InvalidatePlugin(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;
        lock (_gate)
        {
            foreach (var key in _memory.Keys.Where(k => string.Equals(k.PluginId, pluginId, StringComparison.Ordinal)).ToArray())
                _memory.Remove(key);
        }
        try { _storage.DeleteSurfaceSnapshotsForPlugin(pluginId); } catch { }
    }

    void IIdleMemoryCache.TrimMemory(DateTime unusedBefore)
    {
        lock (_gate)
        {
            foreach (var item in _memory.Where(kv => kv.Value.LastUsedUtc <= unusedBefore).Select(kv => kv.Key).ToArray())
                _memory.Remove(item);
        }
    }

    private void PutMemory(SnapshotKey key, string pluginSha256, string json)
    {
        lock (_gate)
        {
            _memory[key] = new MemoryEntry(pluginSha256, json, DateTime.UtcNow);
            while (_memory.Count > _maxMemoryEntries)
            {
                var oldest = _memory.OrderBy(kv => kv.Value.LastUsedUtc).First().Key;
                _memory.Remove(oldest);
            }
        }
    }

    private void RemoveKey(SnapshotKey key)
    {
        lock (_gate) _memory.Remove(key);
        try { _storage.DeleteSurfaceSnapshot(key.PluginId, key.SurfaceId, key.Culture); } catch { }
    }

    private static string NormalizeCulture(string? culture)
        => string.IsNullOrWhiteSpace(culture) ? "zh-CN" : culture.Trim();
}
