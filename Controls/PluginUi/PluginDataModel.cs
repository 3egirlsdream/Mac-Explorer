using System.Globalization;
using System.Text.Json;
using MacExplorer.PluginSdk;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Lightweight reactive key-value DataModel for A2UI Plugin Surfaces.
/// Updating a single key only notifies bindings subscribed to that key (zero tree rebuild).
/// </summary>
public sealed class PluginDataModel
{
    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Action<JsonElement?>>> _listeners = new(StringComparer.Ordinal);

    public PluginDataModel(Dictionary<string, JsonElement>? initial = null)
    {
        if (initial == null) return;
        foreach (var (k, v) in initial)
            _values[k] = v.Clone();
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
        var cloned = value.Clone();
        if (_values.TryGetValue(key, out var existing) && JsonEquals(existing, cloned))
            return;
        _values[key] = cloned;
        Notify(key);
    }

    public void SetBool(string key, bool value)
        => Set(key, JsonSerializer.SerializeToElement(value, PluginJsonContext.Default.Boolean));

    public void SetDouble(string key, double value)
        => Set(key, JsonSerializer.SerializeToElement(value, PluginJsonContext.Default.Double));

    public void SetInt(string key, int value)
        => Set(key, JsonSerializer.SerializeToElement(value, PluginJsonContext.Default.Int32));

    public void SetString(string key, string value)
        => Set(key, JsonSerializer.SerializeToElement(value, PluginJsonContext.Default.String));

    public void Remove(string key)
    {
        if (!_values.Remove(key)) return;
        Notify(key);
    }

    public void ApplyPatch(Dictionary<string, JsonElement>? patch, string[]? removeKeys = null)
    {
        var changed = new HashSet<string>(StringComparer.Ordinal);
        if (removeKeys != null)
        {
            foreach (var key in removeKeys)
                if (_values.Remove(key)) changed.Add(key);
        }
        if (patch != null)
        {
            foreach (var (key, val) in patch)
            {
                var cloned = val.Clone();
                if (_values.TryGetValue(key, out var existing) && JsonEquals(existing, cloned))
                    continue;
                _values[key] = cloned;
                changed.Add(key);
            }
        }
        foreach (var key in changed)
            Notify(key);
    }

    public Dictionary<string, JsonElement> Snapshot()
    {
        var copy = new Dictionary<string, JsonElement>(_values.Count, StringComparer.Ordinal);
        foreach (var (k, v) in _values) copy[k] = v.Clone();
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
            _ => string.Equals(a.GetRawText(), b.GetRawText(), StringComparison.Ordinal)
        };
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
