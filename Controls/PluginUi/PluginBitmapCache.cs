using MacExplorer.Services;

namespace MacExplorer.AwAUI.Controls.PluginUi;

/// <summary>Owns decoded plugin-surface AwAUI bitmaps with a bounded LRU and explicit native disposal.</summary>
internal sealed class PluginBitmapCache : IDisposable, IIdleMemoryCache, IMemoryDiagnosticSource
{
    private const long SharedBudgetBytes = 96L * 1024 * 1024;
    private const int SharedMaxEntries = 512;
    private static readonly object SharedGate = new();
    private static readonly LinkedList<Entry> SharedLru = new();
    private static long _sharedBytes;

    private sealed class Entry(PluginBitmapCache owner, string key, global::AwAUI.Graphics.Bitmap bitmap)
    {
        internal PluginBitmapCache Owner { get; } = owner;
        internal string Key { get; } = key;
        internal global::AwAUI.Graphics.Bitmap Bitmap { get; } = bitmap;
        internal long Bytes { get; } = (long)bitmap.Width * bitmap.Height * 4;
        internal int Owners;
        internal DateTime LastUsedUtc = DateTime.UtcNow;
        internal LinkedListNode<Entry>? CacheNode;
        internal LinkedListNode<Entry>? SharedNode;
    }

    private readonly long _budget;
    private readonly int _maxEntries;
    private readonly bool _useSharedBudget;
    private readonly object _gate;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private readonly Dictionary<PluginVisualImage, Entry> _bound = [];
    private long _ownedBytes;
    private bool _disposed;

    internal PluginBitmapCache(long budget, int maxEntries, bool shareGlobalBudget = false)
    {
        _budget = Math.Max(1, budget);
        _maxEntries = Math.Max(1, maxEntries);
        _useSharedBudget = shareGlobalBudget;
        _gate = shareGlobalBudget ? SharedGate : new object();
        MemoryCacheMaintenance.Register(this);
        MemoryDiagnostics.Register(this);
    }

    internal int Count
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    internal int BoundCount
    {
        get
        {
            lock (_gate) return _bound.Count;
        }
    }

    internal bool TryBind(PluginVisualImage visual, string key)
    {
        lock (_gate)
        {
            if (_disposed || !_entries.TryGetValue(key, out var entry)) return false;
            TouchLocked(entry);
            BindLocked(visual, entry);
            return true;
        }
    }

    internal bool BindOrAdd(PluginVisualImage visual, string key, global::AwAUI.Graphics.Bitmap bitmap)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                bitmap.Dispose();
                return false;
            }
            if (_entries.TryGetValue(key, out var existing))
            {
                bitmap.Dispose();
                TouchLocked(existing);
                BindLocked(visual, existing);
                return true;
            }

            var entry = new Entry(this, key, bitmap);
            entry.CacheNode = _lru.AddFirst(entry);
            _entries.Add(key, entry);
            _ownedBytes += entry.Bytes;
            if (_useSharedBudget)
            {
                entry.SharedNode = SharedLru.AddFirst(entry);
                _sharedBytes += entry.Bytes;
            }

            EnforceLimitsLocked();
            if (!_entries.TryGetValue(key, out var retained) || !ReferenceEquals(retained, entry))
                return false;

            BindLocked(visual, entry);
            return true;
        }
    }

    internal void ClearVisual(PluginVisualImage visual)
    {
        lock (_gate)
        {
            if (_disposed) return;
            visual.Source = null;
            ReleaseBindingLocked(visual);
        }
    }

    private void BindLocked(PluginVisualImage visual, Entry entry)
    {
        _bound.TryGetValue(visual, out var previous);
        if (ReferenceEquals(previous, entry))
        {
            entry.LastUsedUtc = DateTime.UtcNow;
            TouchLocked(entry);
            return;
        }

        visual.Source = entry.Bitmap;
        entry.Owners++;
        _bound[visual] = entry;
        if (previous != null) ReleaseEntryLocked(previous);
        TouchLocked(entry);
    }

    private void ReleaseBindingLocked(PluginVisualImage visual)
    {
        if (!_bound.Remove(visual, out var entry)) return;
        ReleaseEntryLocked(entry);
    }

    private static void ReleaseEntryLocked(Entry entry)
    {
        entry.Owners = Math.Max(0, entry.Owners - 1);
    }

    private void TouchLocked(Entry entry)
    {
        entry.LastUsedUtc = DateTime.UtcNow;
        if (entry.CacheNode != null)
        {
            _lru.Remove(entry.CacheNode);
            entry.CacheNode = _lru.AddFirst(entry);
        }
        if (entry.SharedNode != null)
        {
            SharedLru.Remove(entry.SharedNode);
            entry.SharedNode = SharedLru.AddFirst(entry);
        }
    }

    private void EnforceLimitsLocked()
    {
        while (_ownedBytes > _budget || _entries.Count > _maxEntries)
        {
            if (!EvictOldestUnownedLocked()) break;
        }
        if (_useSharedBudget)
        {
            while (_sharedBytes > SharedBudgetBytes || SharedLru.Count > SharedMaxEntries)
            {
                if (!EvictSharedOldestUnownedLocked()) break;
            }
        }
    }

    private bool EvictOldestUnownedLocked()
    {
        for (var node = _lru.Last; node != null; node = node.Previous)
        {
            if (node.Value.Owners != 0) continue;
            DestroyEntryLocked(node.Value);
            return true;
        }
        return false;
    }

    private static bool EvictSharedOldestUnownedLocked()
    {
        for (var node = SharedLru.Last; node != null; node = node.Previous)
        {
            if (node.Value.Owners != 0) continue;
            node.Value.Owner.DestroyEntryLocked(node.Value);
            return true;
        }
        return false;
    }

    private void DestroyEntryLocked(Entry entry)
    {
        if (!_entries.TryGetValue(entry.Key, out var current) || !ReferenceEquals(current, entry)) return;
        _entries.Remove(entry.Key);
        if (entry.CacheNode != null)
        {
            _lru.Remove(entry.CacheNode);
            entry.CacheNode = null;
        }
        if (entry.SharedNode != null)
        {
            SharedLru.Remove(entry.SharedNode);
            entry.SharedNode = null;
            _sharedBytes -= entry.Bytes;
        }
        _ownedBytes -= entry.Bytes;
        entry.Bitmap.Dispose();
    }

    public void TrimMemory(DateTime unusedBefore)
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var entry in _entries.Values
                         .Where(entry => entry.Owners == 0 && entry.LastUsedUtc < unusedBefore)
                         .ToArray())
            {
                DestroyEntryLocked(entry);
            }
        }
    }

    public MemoryDiagnosticState GetMemoryState()
    {
        if (!Monitor.TryEnter(_gate))
            return new("plugin-bitmaps", 0, Owners: 0, Skipped: 1);
        try
        {
            return new("plugin-bitmaps", _entries.Count, _ownedBytes,
                Owners: _bound.Count, Pending: 0);
        }
        finally { Monitor.Exit(_gate); }
    }

    public void Dispose()
    {
        List<PluginVisualImage> visuals;
        List<Entry> entries;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            visuals = [.. _bound.Keys];
            entries = [.. _entries.Values];
            _bound.Clear();
            _entries.Clear();
            _lru.Clear();
            foreach (var entry in entries)
            {
                entry.Owners = 0;
                entry.CacheNode = null;
                if (entry.SharedNode != null)
                {
                    SharedLru.Remove(entry.SharedNode);
                    entry.SharedNode = null;
                    _sharedBytes -= entry.Bytes;
                }
            }
            _ownedBytes = 0;
        }

        foreach (var visual in visuals) visual.Source = null;
        foreach (var entry in entries) entry.Bitmap.Dispose();
    }
}
