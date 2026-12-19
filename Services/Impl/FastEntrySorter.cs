using System.Runtime.CompilerServices;
using MacExplorer.Models;
using MacExplorer.ViewModels;

namespace MacExplorer.Services.Impl;

/// <summary>
/// High-performance stable parallel sorter for FileSystemEntry lists.
/// Produces the exact same total order and tie-breaking stability as SortFilterViewModel's EntriesComparer,
/// while avoiding per-comparison interface dispatch, IsFolder re-evaluation, and LINQ allocations.
/// </summary>
internal static class FastEntrySorter
{
    private const int ParallelThreshold = 16_384;

    public static FileSystemEntry[] SortStable(
        IReadOnlyList<FileSystemEntry> source,
        SortField sortField,
        bool ascending,
        SortPriority priority,
        CancellationToken ct = default)
    {
        var count = source.Count;
        if (count == 0) return [];
        if (count == 1) return [source[0]];
        ct.ThrowIfCancellationRequested();

        if (priority is not SortPriority.Files and not SortPriority.Folders)
            return SortRangeStable(source, 0, count, null, sortField, ascending, ct);

        // Partition once O(N) into primary and secondary groups instead of checking IsFolder twice per comparison.
        // SortPriority.Files: non-folders first, folders second (matches left.IsFolder.CompareTo(right.IsFolder)).
        // SortPriority.Folders: folders first, non-folders second (matches right.IsFolder.CompareTo(left.IsFolder)).
        var foldersFirst = priority == SortPriority.Folders;
        var primary = new List<FileSystemEntry>(count);
        var secondary = new List<FileSystemEntry>(Math.Min(count, 256));
        for (var i = 0; i < count; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            var entry = source[i];
            if (entry.IsFolder == foldersFirst)
                primary.Add(entry);
            else
                secondary.Add(entry);
        }

        if (secondary.Count == 0)
            return SortRangeStable(primary, 0, primary.Count, null, sortField, ascending, ct);
        if (primary.Count == 0)
            return SortRangeStable(secondary, 0, secondary.Count, null, sortField, ascending, ct);

        var result = new FileSystemEntry[count];
        SortRangeStable(primary, 0, primary.Count, result, sortField, ascending, ct);
        var secondSorted = SortRangeStable(secondary, 0, secondary.Count, null, sortField, ascending, ct);
        Array.Copy(secondSorted, 0, result, primary.Count, secondSorted.Length);
        return result;
    }

    private static FileSystemEntry[] SortRangeStable(
        IReadOnlyList<FileSystemEntry> items,
        int offset,
        int count,
        FileSystemEntry[]? destination,
        SortField sortField,
        bool ascending,
        CancellationToken ct)
    {
        var output = destination ?? new FileSystemEntry[count];
        if (count == 0) return output;
        if (count == 1)
        {
            output[offset] = items[0];
            return output;
        }

        switch (sortField)
        {
            case SortField.Size:
                SortNumericKeys(items, count, output, offset, static e => e.Size, ascending, ct);
                break;
            case SortField.Modified:
                SortNumericKeys(items, count, output, offset, static e => e.LastModified.Ticks, ascending, ct);
                break;
            case SortField.Type:
                SortTypeKeys(items, count, output, offset, ascending, ct);
                break;
            default:
                SortNameKeys(items, count, output, offset, ascending, ct);
                break;
        }

        return output;
    }

    private readonly struct LongKey(long value, int index)
    {
        public readonly long Value = value;
        public readonly int Index = index;
    }

    private readonly struct LongAscComparer : IComparer<LongKey>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(LongKey a, LongKey b)
        {
            var cmp = a.Value.CompareTo(b.Value);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        }
    }

    private readonly struct LongDescComparer : IComparer<LongKey>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(LongKey a, LongKey b)
        {
            var cmp = b.Value.CompareTo(a.Value);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        }
    }

    private static void SortNumericKeys(
        IReadOnlyList<FileSystemEntry> items,
        int count,
        FileSystemEntry[] output,
        int offset,
        Func<FileSystemEntry, long> selector,
        bool ascending,
        CancellationToken ct)
    {
        var keys = new LongKey[count];
        for (var i = 0; i < count; i++)
            keys[i] = new LongKey(selector(items[i]), i);

        if (ascending)
            ParallelOrSerialSort(keys, new LongAscComparer(), ct);
        else
            ParallelOrSerialSort(keys, new LongDescComparer(), ct);

        for (var i = 0; i < count; i++)
            output[offset + i] = items[keys[i].Index];
    }

    private readonly struct NameKey(ulong prefix, string name, int index)
    {
        public readonly ulong Prefix = prefix;
        public readonly string Name = name;
        public readonly int Index = index;
    }

    /// <summary>
    /// Packs up to 8 leading ASCII characters (uppercased for OrdinalIgnoreCase order) big-endian into a ulong.
    /// Non-ASCII characters abort packing and set bit 0 sentinel so ties always fall back to exact OrdinalIgnoreCase.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackAsciiPrefix(string value)
    {
        ulong acc = 0;
        var len = value.Length;
        var limit = len < 8 ? len : 8;
        for (var i = 0; i < limit; i++)
        {
            var c = value[i];
            if (c >= 128)
            {
                // Pad remaining bytes with 0xFF so non-ASCII sorts strictly after ASCII (matching OrdinalIgnoreCase),
                // and all non-ASCII collisions at the same prefix fall through to exact string.Compare.
                var shift = (8 - i) * 8;
                return shift == 64 ? ulong.MaxValue : (acc << shift) | ((1UL << shift) - 1UL);
            }
            if ((uint)(c - 'a') <= ('z' - 'a'))
                c = (char)(c - 32);
            acc = (acc << 8) | c;
        }
        if (limit < 8)
            acc <<= (8 - limit) * 8;
        return acc;
    }

    private readonly struct NameAscComparer : IComparer<NameKey>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(NameKey a, NameKey b)
        {
            if (a.Prefix != b.Prefix)
                return a.Prefix < b.Prefix ? -1 : 1;
            var cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        }
    }

    private readonly struct NameDescComparer : IComparer<NameKey>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(NameKey a, NameKey b)
        {
            if (a.Prefix != b.Prefix)
                return a.Prefix > b.Prefix ? -1 : 1;
            var cmp = string.Compare(b.Name, a.Name, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        }
    }

    private static void SortNameKeys(
        IReadOnlyList<FileSystemEntry> items,
        int count,
        FileSystemEntry[] output,
        int offset,
        bool ascending,
        CancellationToken ct)
    {
        var keys = new NameKey[count];
        for (var i = 0; i < count; i++)
        {
            var name = items[i].Name;
            keys[i] = new NameKey(PackAsciiPrefix(name), name, i);
        }

        if (ascending)
            ParallelOrSerialSort(keys, new NameAscComparer(), ct);
        else
            ParallelOrSerialSort(keys, new NameDescComparer(), ct);

        for (var i = 0; i < count; i++)
            output[offset + i] = items[keys[i].Index];
    }

    private readonly struct TypeKey(string extension, string name, int index)
    {
        public readonly string Extension = extension;
        public readonly string Name = name;
        public readonly int Index = index;
    }

    private readonly struct TypeAscComparer : IComparer<TypeKey>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(TypeKey a, TypeKey b)
        {
            var ext = ReferenceEquals(a.Extension, b.Extension)
                ? 0
                : string.Compare(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase);
            if (ext != 0) return ext;
            var name = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return name != 0 ? name : a.Index.CompareTo(b.Index);
        }
    }

    private readonly struct TypeDescComparer : IComparer<TypeKey>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(TypeKey a, TypeKey b)
        {
            var ext = ReferenceEquals(a.Extension, b.Extension)
                ? 0
                : string.Compare(b.Extension, a.Extension, StringComparison.OrdinalIgnoreCase);
            if (ext != 0) return ext;
            // Matches EntriesComparer.TypeOrdered: name tie-breaker stays ascending in both directions.
            var name = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return name != 0 ? name : a.Index.CompareTo(b.Index);
        }
    }

    private static void SortTypeKeys(
        IReadOnlyList<FileSystemEntry> items,
        int count,
        FileSystemEntry[] output,
        int offset,
        bool ascending,
        CancellationToken ct)
    {
        var keys = new TypeKey[count];
        for (var i = 0; i < count; i++)
        {
            var e = items[i];
            keys[i] = new TypeKey(e.Extension, e.Name, i);
        }

        if (ascending)
            ParallelOrSerialSort(keys, new TypeAscComparer(), ct);
        else
            ParallelOrSerialSort(keys, new TypeDescComparer(), ct);

        for (var i = 0; i < count; i++)
            output[offset + i] = items[keys[i].Index];
    }

    private static void ParallelOrSerialSort<T, TComparer>(T[] keys, TComparer comparer, CancellationToken ct)
        where TComparer : struct, IComparer<T>
    {
        var n = keys.Length;
        if (n < ParallelThreshold || Environment.ProcessorCount < 2)
        {
            keys.AsSpan().Sort(comparer);
            return;
        }

        var chunks = Math.Min(Environment.ProcessorCount, 8);
        // Round chunks down to power of 2 (2, 4, or 8) for clean pairwise parallel merge.
        chunks = chunks >= 8 ? 8 : chunks >= 4 ? 4 : 2;
        var bounds = new int[chunks + 1];
        for (var i = 0; i <= chunks; i++)
            bounds[i] = (int)((long)n * i / chunks);

        Parallel.For(0, chunks, new ParallelOptions { CancellationToken = ct }, c =>
        {
            var start = bounds[c];
            var len = bounds[c + 1] - start;
            keys.AsSpan(start, len).Sort(comparer);
        });

        var scratch = new T[n];
        var src = keys;
        var dst = scratch;
        var step = 1;
        while (step < chunks)
        {
            var pairCount = chunks / (step * 2);
            var localSrc = src;
            var localDst = dst;
            var localStep = step;
            Parallel.For(0, pairCount, new ParallelOptions { CancellationToken = ct }, p =>
            {
                var leftStart = bounds[p * localStep * 2];
                var mid = bounds[p * localStep * 2 + localStep];
                var rightEnd = bounds[(p + 1) * localStep * 2];
                Merge(localSrc, localDst, leftStart, mid, rightEnd, comparer);
            });
            (src, dst) = (dst, src);
            step *= 2;
        }

        if (!ReferenceEquals(src, keys))
            Array.Copy(src, keys, n);
    }

    private static void Merge<T, TComparer>(T[] src, T[] dst, int leftStart, int mid, int rightEnd, TComparer comparer)
        where TComparer : struct, IComparer<T>
    {
        var i = leftStart;
        var j = mid;
        var k = leftStart;
        while (i < mid && j < rightEnd)
        {
            if (comparer.Compare(src[i], src[j]) <= 0)
                dst[k++] = src[i++];
            else
                dst[k++] = src[j++];
        }
        while (i < mid) dst[k++] = src[i++];
        while (j < rightEnd) dst[k++] = src[j++];
    }
}
