using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace MacExplorer.Services.Search;

/// <summary>
/// Packed 12-byte entry for the on-disk sorted FRN lookup table inside MXI snapshots.
/// Allows O(log N) zero-allocation binary search directly over a read-only MemoryMappedFile.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct SortedFrnEntry(ulong frn, int row)
{
    public readonly ulong Frn = frn;
    public readonly int Row = row;
}

/// <summary>
/// Exact-length unmanaged buffer backed by <see cref="NativeMemory"/>.
/// Avoids ArrayPool power-of-two inflation and LOH retention; returns memory to the OS immediately on Dispose.
/// </summary>
internal unsafe struct NativeBuffer<T> : IDisposable where T : unmanaged
{
    private T* _ptr;
    private int _length;

    public NativeBuffer(int length, bool zeroed = true)
    {
        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length));
        if (length == 0)
        {
            _ptr = null;
            _length = 0;
            return;
        }

        _ptr = zeroed
            ? (T*)NativeMemory.AllocZeroed((nuint)length, (nuint)sizeof(T))
            : (T*)NativeMemory.Alloc((nuint)length, (nuint)sizeof(T));
        _length = length;
    }

    public readonly T* Ptr => _ptr;
    public readonly int Length => _length;
    public readonly Span<T> Span => _ptr == null ? default : new Span<T>(_ptr, _length);

    public readonly ref T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref _ptr[index];
    }

    public void Dispose()
    {
        var ptr = _ptr;
        if (ptr != null)
        {
            _ptr = null;
            _length = 0;
            NativeMemory.Free(ptr);
        }
    }
}

/// <summary>
/// Fixed-chunk unmanaged array for streaming index construction without Array.Resize doubling or LOH allocations.
/// </summary>
internal sealed unsafe class NativeChunkedArray<T> : IDisposable where T : unmanaged
{
    private const int ChunkShift = 16; // 65,536 elements per chunk
    private const int ChunkSize = 1 << ChunkShift;
    private const int ChunkMask = ChunkSize - 1;

    private readonly List<nint> _chunks = [];
    private int _count;
    private bool _disposed;

    public int Count => _count;

    public ref T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var chunk = (T*)_chunks[index >> ChunkShift];
            return ref chunk[index & ChunkMask];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Add(T value)
    {
        var idx = _count;
        var chunkIdx = idx >> ChunkShift;
        if (chunkIdx >= _chunks.Count)
            AllocateChunk();
        var chunk = (T*)_chunks[chunkIdx];
        chunk[idx & ChunkMask] = value;
        _count = idx + 1;
        return idx;
    }

    public void WriteTo(BinaryWriter writer, CancellationToken ct = default)
    {
        var remaining = _count;
        for (var c = 0; c < _chunks.Count && remaining > 0; c++)
        {
            ct.ThrowIfCancellationRequested();
            var take = Math.Min(remaining, ChunkSize);
            var span = new ReadOnlySpan<T>((T*)_chunks[c], take);
            writer.Write(MemoryMarshal.AsBytes(span));
            remaining -= take;
        }
    }

    public T[] ToManagedArray()
    {
        if (_count == 0) return [];
        var result = new T[_count];
        var remaining = _count;
        var dstOffset = 0;
        for (var c = 0; c < _chunks.Count && remaining > 0; c++)
        {
            var take = Math.Min(remaining, ChunkSize);
            new ReadOnlySpan<T>((T*)_chunks[c], take).CopyTo(result.AsSpan(dstOffset, take));
            dstOffset += take;
            remaining -= take;
        }
        return result;
    }

    private void AllocateChunk()
    {
        var ptr = NativeMemory.Alloc((nuint)ChunkSize, (nuint)sizeof(T));
        _chunks.Add((nint)ptr);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        FreeChunks();
        GC.SuppressFinalize(this);
    }

    ~NativeChunkedArray() => FreeChunks();

    private void FreeChunks()
    {
        for (var i = 0; i < _chunks.Count; i++)
        {
            var ptr = (void*)_chunks[i];
            if (ptr != null)
                NativeMemory.Free(ptr);
        }
        _chunks.Clear();
        _count = 0;
    }
}

/// <summary>
/// Fixed-chunk unmanaged byte buffer (4 MiB chunks) for NameBlob and KeyTable blobs during streaming builds.
/// Preserves exact contiguous byte offsets across chunks with zero Array.Resize copies.
/// </summary>
internal sealed unsafe class NativeChunkedBytes : IDisposable
{
    private const int ChunkSize = 4 * 1024 * 1024;
    private readonly List<(nint Ptr, int Used)> _chunks = [];
    private int _totalLength;
    private bool _disposed;

    public int Length => _totalLength;

    public uint Append(ReadOnlySpan<byte> data)
    {
        var startOffset = (uint)_totalLength;
        if (data.IsEmpty) return startOffset;

        _totalLength = checked(_totalLength + data.Length);
        var src = data;
        while (!src.IsEmpty)
        {
            if (_chunks.Count == 0 || _chunks[^1].Used == ChunkSize)
            {
                var ptr = (nint)NativeMemory.Alloc((nuint)ChunkSize);
                _chunks.Add((ptr, 0));
            }
            var lastIdx = _chunks.Count - 1;
            var (chunkPtr, used) = _chunks[lastIdx];
            var avail = ChunkSize - used;
            var take = Math.Min(avail, src.Length);
            src[..take].CopyTo(new Span<byte>((byte*)chunkPtr + used, take));
            _chunks[lastIdx] = (chunkPtr, used + take);
            src = src[take..];
        }
        return startOffset;
    }

    public void WriteTo(BinaryWriter writer, CancellationToken ct = default)
    {
        const int sliceBytes = 1024 * 1024;
        for (var c = 0; c < _chunks.Count; c++)
        {
            var (ptr, used) = _chunks[c];
            var pos = 0;
            while (pos < used)
            {
                ct.ThrowIfCancellationRequested();
                var take = Math.Min(sliceBytes, used - pos);
                writer.Write(new ReadOnlySpan<byte>((byte*)ptr + pos, take));
                pos += take;
            }
        }
    }

    public byte[] ToManagedArray()
    {
        if (_totalLength == 0) return [];
        var result = new byte[_totalLength];
        var dstPos = 0;
        for (var c = 0; c < _chunks.Count; c++)
        {
            var (ptr, used) = _chunks[c];
            new ReadOnlySpan<byte>((byte*)ptr, used).CopyTo(result.AsSpan(dstPos, used));
            dstPos += used;
        }
        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        FreeChunks();
        GC.SuppressFinalize(this);
    }

    ~NativeChunkedBytes() => FreeChunks();

    private void FreeChunks()
    {
        for (var i = 0; i < _chunks.Count; i++)
        {
            var ptr = (void*)_chunks[i].Ptr;
            if (ptr != null)
                NativeMemory.Free(ptr);
        }
        _chunks.Clear();
        _totalLength = 0;
    }
}

/// <summary>
/// Zero-GC in-place introsort for native <see cref="SortedFrnEntry"/> arrays (O(N log N) worst-case).
/// </summary>
internal static unsafe class NativeFrnSort
{
    public static void Sort(in NativeBuffer<SortedFrnEntry> buffer, int count)
        => Sort(buffer.Ptr, count);

    public static void Sort(SortedFrnEntry* ptr, int count)
    {
        if (count <= 1) return;
        var depthLimit = 2 * (31 - BitOperations.LeadingZeroCount((uint)count));
        IntroSort(ptr, 0, count - 1, depthLimit);
    }

    private static void IntroSort(SortedFrnEntry* ptr, int lo, int hi, int depthLimit)
    {
        while (hi - lo > 16)
        {
            if (depthLimit == 0)
            {
                HeapSort(ptr, lo, hi);
                return;
            }
            depthLimit--;
            var p = Partition(ptr, lo, hi);
            if (p - lo < hi - p)
            {
                IntroSort(ptr, lo, p - 1, depthLimit);
                lo = p + 1;
            }
            else
            {
                IntroSort(ptr, p + 1, hi, depthLimit);
                hi = p - 1;
            }
        }
        InsertionSort(ptr, lo, hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Less(SortedFrnEntry a, SortedFrnEntry b)
        => a.Frn < b.Frn || (a.Frn == b.Frn && a.Row < b.Row);

    private static int Partition(SortedFrnEntry* ptr, int lo, int hi)
    {
        var mid = lo + ((hi - lo) >> 1);
        if (Less(ptr[mid], ptr[lo])) Swap(ptr, lo, mid);
        if (Less(ptr[hi], ptr[lo])) Swap(ptr, lo, hi);
        if (Less(ptr[hi], ptr[mid])) Swap(ptr, mid, hi);

        var pivot = ptr[mid];
        Swap(ptr, mid, hi - 1);
        var i = lo;
        var j = hi - 1;
        while (true)
        {
            while (Less(ptr[++i], pivot)) { }
            while (Less(pivot, ptr[--j])) { }
            if (i >= j) break;
            Swap(ptr, i, j);
        }
        Swap(ptr, i, hi - 1);
        return i;
    }

    private static void HeapSort(SortedFrnEntry* ptr, int lo, int hi)
    {
        var n = hi - lo + 1;
        for (var i = n / 2; i >= 1; i--)
            DownHeap(ptr, lo, i, n);
        for (var i = n; i > 1; i--)
        {
            Swap(ptr, lo, lo + i - 1);
            DownHeap(ptr, lo, 1, i - 1);
        }
    }

    private static void DownHeap(SortedFrnEntry* ptr, int lo, int i, int n)
    {
        var d = ptr[lo + i - 1];
        while (i <= n / 2)
        {
            var child = 2 * i;
            if (child < n && Less(ptr[lo + child - 1], ptr[lo + child]))
                child++;
            if (!Less(d, ptr[lo + child - 1]))
                break;
            ptr[lo + i - 1] = ptr[lo + child - 1];
            i = child;
        }
        ptr[lo + i - 1] = d;
    }

    private static void InsertionSort(SortedFrnEntry* ptr, int lo, int hi)
    {
        for (var i = lo + 1; i <= hi; i++)
        {
            var t = ptr[i];
            var j = i - 1;
            while (j >= lo && Less(t, ptr[j]))
            {
                ptr[j + 1] = ptr[j];
                j--;
            }
            ptr[j + 1] = t;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Swap(SortedFrnEntry* ptr, int a, int b)
    {
        var tmp = ptr[a];
        ptr[a] = ptr[b];
        ptr[b] = tmp;
    }
}
