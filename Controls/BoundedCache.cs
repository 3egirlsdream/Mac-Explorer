using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Media.Imaging;
using MacExplorer.Services;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Thread-safe bounded LRU bitmap cache registered with <see cref="MemoryCacheMaintenance"/>
/// and <see cref="MemoryDiagnostics"/>. Drops strong references on eviction instead of
/// disposing synchronously so in-flight UI nodes and paint passes cannot hit disposed bitmaps.
/// </summary>
internal sealed class BoundedBitmapLruCache : IIdleMemoryCache, IMemoryDiagnosticSource
{
    public const long DefaultMaxBytes = 48L * 1024 * 1024;
    public const int DefaultMaxEntries = 512;

    public static readonly BoundedBitmapLruCache SharedThumbnails = new("awaui-thumbnails", DefaultMaxBytes, DefaultMaxEntries);

    private sealed class Entry(string key, Bitmap bitmap, long bytes)
    {
        public readonly string Key = key;
        public readonly Bitmap Bitmap = bitmap;
        public readonly long Bytes = bytes;
        public DateTime LastUsed = DateTime.UtcNow;
    }

    private readonly string _name;
    private readonly long _maxBytes;
    private readonly int _maxEntries;
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private readonly object _sync = new();
    private long _bytes;
    private bool _registered;

    public BoundedBitmapLruCache(string name, long maxBytes = DefaultMaxBytes, int maxEntries = DefaultMaxEntries)
    {
        _name = name;
        _maxBytes = Math.Max(1024 * 1024, maxBytes);
        _maxEntries = Math.Max(8, maxEntries);
    }

    public MemoryDiagnosticState GetMemoryState()
    {
        if (!Monitor.TryEnter(_sync))
            return new MemoryDiagnosticState(_name, 0, Skipped: 1);
        try
        {
            return new MemoryDiagnosticState(_name, _entries.Count, _bytes);
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    public bool TryGetValue(string key, out Bitmap? bitmap)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out var node))
            {
                bitmap = null;
                return false;
            }
            node.Value.LastUsed = DateTime.UtcNow;
            if (!ReferenceEquals(_lru.First, node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }
            bitmap = node.Value.Bitmap;
            return true;
        }
    }

    public void Set(string key, Bitmap bitmap)
    {
        var bytes = Math.Max(1L, (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4L + key.Length * 2L);
        lock (_sync)
        {
            if (!_registered)
            {
                MemoryCacheMaintenance.Register(this);
                MemoryDiagnostics.Register(this);
                _registered = true;
            }

            if (_entries.TryGetValue(key, out var existing))
                RemoveLocked(existing);

            _entries[key] = _lru.AddFirst(new Entry(key, bitmap, bytes));
            _bytes += bytes;

            while ((_bytes > _maxBytes || _entries.Count > _maxEntries) && _lru.Last is { } last)
                RemoveLocked(last);
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
            _lru.Clear();
            _bytes = 0;
        }
    }

    /// <summary>
    /// Removes every cached size variant for a file path (keys formatted as "{path}:{size}" or exact "{path}").
    /// </summary>
    public int RemoveByPathPrefix(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath)) return 0;
        var prefix = fullPath + ":";
        lock (_sync)
        {
            List<LinkedListNode<Entry>>? matches = null;
            foreach (var kv in _entries)
            {
                if (string.Equals(kv.Key, fullPath, StringComparison.Ordinal)
                    || kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    matches ??= [];
                    matches.Add(kv.Value);
                }
            }
            if (matches == null) return 0;
            for (var i = 0; i < matches.Count; i++)
                RemoveLocked(matches[i]);
            return matches.Count;
        }
    }

    public void TrimMemory(DateTime unusedBefore)
    {
        lock (_sync)
        {
            var node = _lru.Last;
            while (node != null)
            {
                var prev = node.Previous;
                if (node.Value.LastUsed < unusedBefore)
                    RemoveLocked(node);
                node = prev;
            }
        }
    }

    private void RemoveLocked(LinkedListNode<Entry> node)
    {
        _entries.Remove(node.Value.Key);
        _lru.Remove(node);
        _bytes -= node.Value.Bytes;
    }
}

/// <summary>
/// Thread-safe bounded LRU dictionary for lightweight metadata caches
/// (directory listings, collage photo paths, text snippets, directory counts, aspect ratios).
/// </summary>
internal sealed class BoundedLruDictionary<TKey, TValue> where TKey : notnull
{
    private readonly int _maxEntries;
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _entries;
    private readonly LinkedList<(TKey Key, TValue Value)> _lru = new();
    private readonly object _sync = new();

    public BoundedLruDictionary(int maxEntries, IEqualityComparer<TKey>? comparer = null)
    {
        _maxEntries = Math.Max(4, maxEntries);
        _entries = new Dictionary<TKey, LinkedListNode<(TKey, TValue)>>(comparer);
    }

    public int Count
    {
        get { lock (_sync) return _entries.Count; }
    }

    public bool TryGetValue(TKey key, out TValue value)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out var node))
            {
                value = default!;
                return false;
            }
            if (!ReferenceEquals(_lru.First, node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }
            value = node.Value.Value;
            return true;
        }
    }

    public void Set(TKey key, TValue value)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                _entries.Remove(key);
                _lru.Remove(existing);
            }

            _entries[key] = _lru.AddFirst((key, value));
            while (_entries.Count > _maxEntries && _lru.Last is { } last)
            {
                _entries.Remove(last.Value.Key);
                _lru.RemoveLast();
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
            _lru.Clear();
        }
    }
}
