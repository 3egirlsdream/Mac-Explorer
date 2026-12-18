using System.Globalization;
using System.Text;
using System.Text.Json;
using MacExplorer.PluginSdk;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Lightweight reactive key-value DataModel for A2UI Plugin Surfaces.
/// Updating a single key only notifies bindings subscribed to that key (zero tree rebuild).
/// </summary>
public sealed class PluginDataModel
{
    internal const int MaxEntries = 1024;
    internal const int MaxValueBytes = 2 * 1024 * 1024;
    internal const int MaxTotalBytes = 8 * 1024 * 1024;
    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _sizes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Action<JsonElement?>>> _listeners = new(StringComparer.Ordinal);
    private int _totalBytes;

    public PluginDataModel(Dictionary<string, JsonElement>? initial = null)
    {
        if (initial == null) return;
        foreach (var (k, v) in initial)
        {
            if (k == null) continue;
            var entry = CreateEntry(k, v);
            if (_values.Count >= MaxEntries || _totalBytes + entry.Bytes > MaxTotalBytes)
                throw new InvalidDataException($"插件界面 DataModel 超过上限（最多 {MaxEntries} 项、{MaxTotalBytes / (1024 * 1024)} MiB）。");
            _values[k] = entry.Value;
            _sizes[k] = entry.Bytes;
            _totalBytes += entry.Bytes;
        }
    }

    public JsonElement? Get(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_values.TryGetValue(path, out var direct))
            return direct;

        var dot = path.IndexOf('.');
        if (dot <= 0) return null;
        var rootKey = path[..dot];
        if (!_values.TryGetValue(rootKey, out var current))
            return null;

        foreach (var seg in path[(dot + 1)..].Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(seg, out current))
                return null;
        }
        return current;
    }

    public void Set(string key, JsonElement value)
    {
        if (!TrySet(key, value))
            throw new InvalidDataException($"DataModel 字段「{key}」超过大小或总量上限。");
    }

    public bool TrySet(string key, JsonElement value)
    {
        if (string.IsNullOrEmpty(key)) return false;
        if (EstimateJsonBytes(value) > MaxValueBytes) return false;
        var entry = CreateEntry(key, value);
        if (_values.TryGetValue(key, out var existing) && JsonEquals(existing, entry.Value))
            return true;
        if (!_values.ContainsKey(key) && _values.Count >= MaxEntries)
            return false;
        var nextBytes = _totalBytes - (_sizes.TryGetValue(key, out var previousBytes) ? previousBytes : 0) + entry.Bytes;
        if (entry.Bytes > MaxValueBytes || nextBytes > MaxTotalBytes)
            return false;
        _values[key] = entry.Value;
        _sizes[key] = entry.Bytes;
        _totalBytes = nextBytes;
        Notify(key);
        return true;
    }

    public void SetBool(string key, bool value)
        => Set(key, JsonSerializer.SerializeToElement(value, PluginJsonContext.Default.Boolean));

    public bool TrySetBool(string key, bool value)
        => TrySet(key, JsonSerializer.SerializeToElement(value, PluginJsonContext.Default.Boolean));

    public void SetDouble(string key, double value)
        => Set(key, JsonSerializer.SerializeToElement(value, PluginJsonContext.Default.Double));

    public bool TrySetDouble(string key, double value)
        => TrySet(key, JsonSerializer.SerializeToElement(value, PluginJsonContext.Default.Double));

    public void SetInt(string key, int value)
        => Set(key, JsonSerializer.SerializeToElement(value, PluginJsonContext.Default.Int32));

    public void SetString(string key, string value)
        => Set(key, JsonSerializer.SerializeToElement(value, PluginJsonContext.Default.String));

    public bool TrySetString(string key, string value)
        => TrySet(key, JsonSerializer.SerializeToElement(value, PluginJsonContext.Default.String));

    public void Remove(string key)
    {
        if (!_values.Remove(key)) return;
        if (_sizes.Remove(key, out var bytes)) _totalBytes -= bytes;
        Notify(key);
    }

    public void ApplyPatch(Dictionary<string, JsonElement>? patch, string[]? removeKeys = null)
    {
        var changed = new HashSet<string>(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        int removedBytes = 0;
        if (removeKeys != null)
        {
            foreach (var key in removeKeys)
            {
                if (!_values.ContainsKey(key) || !removed.Add(key)) continue;
                removedBytes += _sizes[key];
                changed.Add(key);
            }
        }

        int projectedCount = _values.Count - removed.Count;
        int projectedBytes = _totalBytes - removedBytes;
        var additions = new List<(string Key, JsonElement Value, int Bytes)>();
        if (patch != null)
        {
            foreach (var (key, val) in patch)
            {
                if (string.IsNullOrEmpty(key)) continue;
                var entry = CreateEntry(key, val);
                bool replacing = _values.ContainsKey(key) && !removed.Contains(key);
                if (replacing && JsonEquals(_values[key], entry.Value))
                    continue;
                if (replacing)
                    projectedBytes -= _sizes[key];
                else
                    projectedCount++;
                projectedBytes += entry.Bytes;
                if (entry.Bytes > MaxValueBytes || projectedCount > MaxEntries || projectedBytes > MaxTotalBytes)
                    throw new InvalidDataException($"插件界面 DataModel 补丁超过上限（最多 {MaxEntries} 项、{MaxTotalBytes / (1024 * 1024)} MiB）。");
                additions.Add((key, entry.Value, entry.Bytes));
            }
        }

        foreach (var key in removed)
        {
            _values.Remove(key);
            _sizes.Remove(key);
            changed.Add(key);
        }
        foreach (var addition in additions)
        {
            _values[addition.Key] = addition.Value;
            _sizes[addition.Key] = addition.Bytes;
            changed.Add(addition.Key);
        }
        _totalBytes = projectedBytes;
        foreach (var key in changed)
            Notify(key);
    }

    public Dictionary<string, JsonElement> Snapshot(IReadOnlyCollection<string>? keys = null)
        => SnapshotCore(keys, int.MaxValue, out _);

    internal string[] GetKeys() => [.. _values.Keys];

    internal bool TrySnapshot(
        IReadOnlyCollection<string>? keys,
        int maxBytes,
        out Dictionary<string, JsonElement> snapshot,
        out int bytes)
    {
        snapshot = SnapshotCore(keys, maxBytes, out bytes);
        return bytes <= maxBytes;
    }

    private Dictionary<string, JsonElement> SnapshotCore(
        IReadOnlyCollection<string>? keys,
        int maxBytes,
        out int bytes)
    {
        bytes = 0;
        if (keys != null)
        {
            var filtered = new Dictionary<string, JsonElement>(keys.Count, StringComparer.Ordinal);
            foreach (var key in keys)
            {
                if (filtered.ContainsKey(key) || !_values.TryGetValue(key, out var value)) continue;
                var size = _sizes[key];
                if ((long)bytes + size > maxBytes)
                {
                    bytes = maxBytes == int.MaxValue ? int.MaxValue : maxBytes + 1;
                    return [];
                }
                filtered[key] = value;
                bytes += size;
            }
            return filtered;
        }
        var copy = new Dictionary<string, JsonElement>(_values.Count, StringComparer.Ordinal);
        foreach (var (key, value) in _values)
        {
            var size = _sizes[key];
            if ((long)bytes + size > maxBytes)
            {
                bytes = maxBytes == int.MaxValue ? int.MaxValue : maxBytes + 1;
                return [];
            }
            copy[key] = value;
            bytes += size;
        }
        return copy;
    }

    public IDisposable Subscribe(string path, Action<JsonElement?> listener)
    {
        var rootKey = RootKeyOf(path);
        if (!_listeners.TryGetValue(rootKey, out var list))
        {
            list = [];
            _listeners[rootKey] = list;
        }
        Action<JsonElement?> wrapper = _ => listener(Get(path));
        list.Add(wrapper);
        return new Subscription(() =>
        {
            if (_listeners.TryGetValue(rootKey, out var current))
            {
                current.Remove(wrapper);
                if (current.Count == 0) _listeners.Remove(rootKey);
            }
        });
    }

    public JsonElement? EvaluateElement(PluginUiBinding binding)
    {
        var raw = Get(binding.Path);
        if (raw is null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
            return binding.Fallback;
        return raw;
    }

    public bool EvaluateBool(PluginUiBinding binding)
    {
        if (binding.All is { Length: > 0 } all)
        {
            bool combined = true;
            foreach (var sub in all)
            {
                if (!EvaluateBool(sub)) { combined = false; break; }
            }
            return binding.Negate ? !combined : combined;
        }
        var raw = EvaluateElement(binding);
        bool result;
        if (binding.EqualsValue is { } expected)
        {
            result = raw is { } actual && JsonEquals(actual, expected);
        }
        else
        {
            result = IsTruthy(raw);
        }
        return binding.Negate ? !result : result;
    }

    public double EvaluateDouble(PluginUiBinding binding, double fallback = 0)
    {
        var raw = EvaluateElement(binding);
        if (raw is { ValueKind: JsonValueKind.Number } num && num.TryGetDouble(out var d))
            return d;
        if (raw is { ValueKind: JsonValueKind.String } str &&
            double.TryParse(str.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return fallback;
    }

    public string EvaluateString(PluginUiBinding binding, string fallback = "")
    {
        var raw = EvaluateElement(binding);
        if (raw is null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
            return fallback;

        if (!string.IsNullOrEmpty(binding.Format))
        {
            try
            {
                object arg = raw.Value.ValueKind switch
                {
                    JsonValueKind.Number when raw.Value.TryGetDouble(out var d) => d,
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String => raw.Value.GetString() ?? "",
                    _ => raw.Value.GetRawText()
                };
                return string.Format(CultureInfo.InvariantCulture, binding.Format, arg);
            }
            catch { /* fall through */ }
        }

        return raw.Value.ValueKind switch
        {
            JsonValueKind.String => raw.Value.GetString() ?? fallback,
            JsonValueKind.Number => raw.Value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => raw.Value.GetRawText()
        };
    }

    private void Notify(string key)
    {
        var rootKey = RootKeyOf(key);
        if (!_listeners.TryGetValue(rootKey, out var list) || list.Count == 0) return;
        foreach (var callback in list.ToArray())
            callback(_values.TryGetValue(rootKey, out var v) ? v : null);
    }

    private static string RootKeyOf(string path)
    {
        var dot = path.IndexOf('.');
        return dot > 0 ? path[..dot] : path;
    }

    public static bool IsTruthy(JsonElement? el)
    {
        if (el is null) return false;
        return el.Value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined => false,
            JsonValueKind.Number => el.Value.TryGetDouble(out var d) && Math.Abs(d) > double.Epsilon,
            JsonValueKind.String => !string.IsNullOrEmpty(el.Value.GetString()),
            JsonValueKind.Array => el.Value.GetArrayLength() > 0,
            JsonValueKind.Object => el.Value.EnumerateObject().MoveNext(),
            _ => false
        };
    }

    public static bool JsonEquals(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind)
        {
            if (a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number)
                return a.TryGetDouble(out var da) && b.TryGetDouble(out var db) && Math.Abs(da - db) < 1e-9;
            return false;
        }
        return a.ValueKind switch
        {
            JsonValueKind.String => string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => a.TryGetDouble(out var da) && b.TryGetDouble(out var db) && Math.Abs(da - db) < 1e-9,
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined => true,
            JsonValueKind.Array => ArrayEquals(a, b),
            JsonValueKind.Object => ObjectEquals(a, b),
            _ => true
        };
    }

    private static bool ArrayEquals(JsonElement a, JsonElement b)
    {
        if (a.GetArrayLength() != b.GetArrayLength()) return false;
        using var left = a.EnumerateArray();
        using var right = b.EnumerateArray();
        while (left.MoveNext() && right.MoveNext())
        {
            if (!JsonEquals(left.Current, right.Current)) return false;
        }
        return true;
    }

    private static bool ObjectEquals(JsonElement a, JsonElement b)
    {
        int count = 0;
        foreach (var property in a.EnumerateObject())
        {
            count++;
            if (!b.TryGetProperty(property.Name, out var other) || !JsonEquals(property.Value, other))
                return false;
        }
        return count == b.EnumerateObject().Count();
    }

    private static (JsonElement Value, int Bytes) CreateEntry(string key, JsonElement value)
    {
        var valueBytes = EstimateJsonBytes(value);
        if (valueBytes > MaxValueBytes)
            throw new InvalidDataException($"DataModel 字段「{key}」超过 {MaxValueBytes / (1024 * 1024)} MiB 上限。");
        var cloned = value.Clone();
        return (cloned, Encoding.UTF8.GetByteCount(key) + valueBytes + 4);
    }

    private static int EstimateJsonBytes(JsonElement value)
    {
        try
        {
            return Encoding.UTF8.GetByteCount(value.GetRawText());
        }
        catch
        {
            return MaxValueBytes + 1;
        }
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
