using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Indexing;
using MacExplorer.Platforms.Abstractions;

namespace MacExplorer.Services.Search;

public sealed partial class CompactNameIndex
{
    public IReadOnlyList<SearchEntry> Search(
        string scopeRoot,
        SearchQuery query,
        SearchOptions options,
        int limit,
        CancellationToken ct = default)
    {
        if (_disposed || query.IsEmpty || limit <= 0)
            return [];

        _rw.EnterReadLock();
        try
        {
            var snap = _snapshot;
            if (snap == null || snap.Count <= 1)
                return [];

            return SearchCore(snap, scopeRoot, query, options, limit, ct);
        }
        finally
        {
            _rw.ExitReadLock();
        }
    }

    private static IReadOnlyList<SearchEntry> SearchCore(
        Snapshot snap,
        string scopeRoot,
        SearchQuery query,
        SearchOptions options,
        int limit,
        CancellationToken ct)
    {
        var count = snap.Count;
        var normalizedScope = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scopeRoot));
        if (string.IsNullOrEmpty(normalizedScope)) normalizedScope = Path.GetPathRoot(scopeRoot) ?? "/";
        var isFullRoot = string.Equals(normalizedScope, snap.RootPath, PlatformPath.Comparison);

        var termCount = query.NameTerms.Count;
        var termBytes = new byte[termCount][];
        var termIsAscii = new bool[termCount];
        for (var i = 0; i < termCount; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(query.NameTerms[i]);
            termBytes[i] = bytes;
            termIsAscii[i] = Ascii.IsValid(bytes);
        }

        var singleExtId = -1;
        var useExtMask = false;
        ulong extMask = 0;
        HashSet<ushort>? allowedExtIds = null;
        if (query.Extensions.Count > 0)
        {
            var matchCount = 0;
            var allFit64 = true;
            for (int eid = 0; eid < snap.Extensions.Length; eid++)
            {
                var ext = snap.Extensions[eid];
                if (ext.Length == 0) continue;
                var noDot = ext[0] == '.' ? ext[1..] : ext;
                for (var w = 0; w < query.Extensions.Count; w++)
                {
                    if (string.Equals(noDot, query.Extensions[w], StringComparison.OrdinalIgnoreCase))
                    {
                        matchCount++;
                        if (singleExtId < 0) singleExtId = eid;
                        if (eid < 64) extMask |= 1UL << eid;
                        else allFit64 = false;
                        (allowedExtIds ??= []).Add((ushort)eid);
                        break;
                    }
                }
            }
            if (matchCount == 0) return [];
            if (matchCount > 1)
            {
                singleExtId = -1;
                useExtMask = allFit64;
                if (useExtMask) allowedExtIds = null;
            }
            else
            {
                allowedExtIds = null;
            }
        }

        var scope = isFullRoot ? null : GetScope(snap, normalizedScope, ct);
        if (!isFullRoot && scope == null) return [];
        int Compare((int Rank, int Index) a, (int Rank, int Index) b)
        {
            int order = a.Rank.CompareTo(b.Rank);
            if (order != 0) return order;
            order = CompareFolded(snap, a.Index, b.Index);
            if (order != 0 || a.Index == b.Index) return order;
            return ComparePath(snap, a.Index, b.Index);
        }
        var worstFirst = Comparer<(int Rank, int Index)>.Create((a, b) => Compare(b, a));
        var hits = new List<(int Rank, int Index)>(Math.Min(limit, 512));
        var hitsGate = new object();
        const int chunkSize = 8192;
        var chunkCount = (count - 1 + chunkSize - 1) / chunkSize;
        var hasPathTerms = query.PathTerms.Count > 0;
        var exact = Encoding.UTF8.GetBytes(string.Join(" ", query.NameTerms));

        // Keep at least one core free for UI responsiveness while typing rapidly.
        var maxWorkers = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);
        Parallel.For(
            0,
            chunkCount,
            new ParallelOptions { MaxDegreeOfParallelism = maxWorkers, CancellationToken = ct },
            () => new PriorityQueue<int, (int Rank, int Index)>(worstFirst),
            (chunk, loopState, localHits) =>
            {
                ct.ThrowIfCancellationRequested();
                var start = 1 + chunk * chunkSize;
                var end = Math.Min(count, start + chunkSize);

                for (var i = start; i < end; i++)
                {
                    if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                    var f = snap.GetFlag(i);
                    if ((f & FlagDeleted) != 0) continue;
                    if (scope != null)
                    {
                        var word = i >> 5;
                        if ((uint)word >= (uint)scope.Length || (scope[word] & (1u << (i & 31))) == 0) continue;
                    }

                    if (options.HideSystemFiles && (f & FlagSystemFile) != 0) continue;
                    var isDir = (f & FlagDirectory) != 0;
                    var isHidden = (f & FlagHidden) != 0;
                    if (options.HideDotFolders && ((f & FlagHiddenAncestor) != 0 || (isDir && isHidden))) continue;
                    if (options.HideDotFiles && !isDir && isHidden) continue;
                    if (singleExtId >= 0)
                    {
                        if (snap.GetExtId(i) != singleExtId) continue;
                    }
                    else if (useExtMask)
                    {
                        var eid = snap.GetExtId(i);
                        if (eid >= 64 || (extMask & (1UL << eid)) == 0) continue;
                    }
                    else if (allowedExtIds != null && !allowedExtIds.Contains(snap.GetExtId(i)))
                    {
                        continue;
                    }

                    var isNonAscii = (f & FlagNonAscii) != 0;
                    ReadOnlySpan<byte> haystack = default;
                    var haystackLoaded = false;

                    var rank = 2;
                    var allMatched = true;

                    for (var t = 0; t < termCount; t++)
                    {
                        var needle = termBytes[t];
                        int pos;
                        if (!isNonAscii)
                        {
                            if (!termIsAscii[t])
                            {
                                pos = -1;
                            }
                            else
                            {
                                if (!haystackLoaded)
                                {
                                    haystack = snap.GetNameBytes(i);
                                    haystackLoaded = true;
                                }
                                pos = IndexOfAsciiUpperNeedle(haystack, needle);
                            }
                        }
                        else
                        {
                            if (!haystackLoaded)
                            {
                                haystack = snap.Folded(i);
                                haystackLoaded = true;
                            }
                            pos = haystack.IndexOf(needle);
                        }

                        if (pos >= 0)
                        {
                            if (t == 0)
                            {
                                if (pos == 0 && haystack.Length == exact.Length &&
                                    (isNonAscii ? haystack.SequenceEqual(exact) : Ascii.EqualsIgnoreCase(haystack, exact))) rank = 0;
                                else if (pos == 0) rank = Math.Min(rank, 1);
                            }
                            continue;
                        }

                        if (options.UsePinyin
                            && isNonAscii
                            && snap.Pinyin(i).IndexOf(needle) >= 0)
                        {
                            rank = Math.Max(rank, 3);
                            continue;
                        }

                        allMatched = false;
                        break;
                    }

                    if (!allMatched) continue;

                    if (hasPathTerms)
                    {
                        var fullPathFolded = SearchQuery.Fold(snap.ReconstructPath((int)snap.GetParentIndex(i)));
                        var pathOk = true;
                        for (var pIdx = 0; pIdx < query.PathTerms.Count; pIdx++)
                        {
                            if (!fullPathFolded.Contains(query.PathTerms[pIdx], StringComparison.Ordinal))
                            {
                                pathOk = false;
                                break;
                            }
                        }
                        if (!pathOk) continue;
                    }

                    var candidate = (rank, i);
                    if (localHits.Count < limit) localHits.Enqueue(i, candidate);
                    else if (localHits.TryPeek(out _, out var worst) && Compare(candidate, worst) < 0)
                        localHits.DequeueEnqueue(i, candidate);
                }
                return localHits;
            },
            localHits =>
            {
                lock (hitsGate)
                    foreach (var hit in localHits.UnorderedItems) hits.Add(hit.Priority);
            });

        if (hits.Count == 0) return [];
        hits.Sort(Compare);
        var take = Math.Min(limit, hits.Count);
        var result = new List<SearchEntry>(take);
        for (var k = 0; k < take; k++)
        {
            var idx = hits[k].Index;
            var fullPath = snap.ReconstructPath(idx);
            var name = snap.GetName(idx);
            var parentPath = Path.GetDirectoryName(fullPath) ?? snap.RootPath;
            var ext = snap.Extensions[snap.GetExtId(idx)];
            var f = snap.GetFlag(idx);
            var foldedName = (f & FlagNonAscii) != 0
                ? Encoding.UTF8.GetString(snap.Folded(idx))
                : ToUpperAsciiIfNeeded(name);
            var py = options.UsePinyin ? Encoding.UTF8.GetString(snap.Pinyin(idx)) : string.Empty;
            var size = snap.HasMetadata ? snap.GetSize(idx) : 0L;
            var mtime = snap.HasMetadata ? snap.GetMtimeTicks(idx) : 0L;
            result.Add(new SearchEntry(
                fullPath,
                name,
                parentPath,
                ext,
                foldedName,
                py,
                string.Empty,
                size,
                (f & FlagDirectory) != 0,
                (f & FlagHidden) != 0,
                mtime,
                mtime,
                (f & FlagSymlink) != 0));
        }

        return result;
    }

    private static string ToUpperAsciiIfNeeded(string ascii)
    {
        for (var i = 0; i < ascii.Length; i++)
        {
            if (ascii[i] is >= 'a' and <= 'z')
            {
                return string.Create(ascii.Length, ascii, static (dst, src) =>
                {
                    for (var j = 0; j < src.Length; j++)
                    {
                        var c = src[j];
                        dst[j] = c is >= 'a' and <= 'z' ? (char)(c - 32) : c;
                    }
                });
            }
        }
        return ascii;
    }

    // Compare path components from the root. A common name (e.g. README) can
    // have thousands of equal-ranked matches, so avoid constructing full paths.
    private static int ComparePath(Snapshot snap, int a, int b)
    {
        if (snap.GetParentIndex(a) == snap.GetParentIndex(b))
            return snap.GetNameBytes(a).SequenceCompareTo(snap.GetNameBytes(b));
        Span<int> left = stackalloc int[64];
        Span<int> right = stackalloc int[64];
        int x = 0, y = 0;
        for (int i = a; i != 0; i = (int)snap.GetParentIndex(i))
        {
            if (x == left.Length) return CompareDeepPaths(snap, a, b);
            left[x++] = i;
        }
        for (int i = b; i != 0; i = (int)snap.GetParentIndex(i))
        {
            if (y == right.Length) return CompareDeepPaths(snap, a, b);
            right[y++] = i;
        }
        while (x > 0 && y > 0)
        {
            int l = left[--x], r = right[--y];
            if (l == r) continue;
            int order = snap.GetNameBytes(l).SequenceCompareTo(snap.GetNameBytes(r));
            if (order != 0) return order;
        }
        return x.CompareTo(y);
    }

    private static int CompareDeepPaths(Snapshot snap, int a, int b)
    {
        // Preserve the same ordering for paths deeper than the stack buffer.
        var left = ArrayPool<int>.Shared.Rent(128);
        var right = ArrayPool<int>.Shared.Rent(128);
        try
        {
            int Fill(int index, ref int[] chain)
            {
                int n = 0;
                for (; index != 0; index = (int)snap.GetParentIndex(index))
                {
                    if (n == chain.Length)
                    {
                        var expanded = ArrayPool<int>.Shared.Rent(n * 2);
                        chain.CopyTo(expanded, 0);
                        ArrayPool<int>.Shared.Return(chain);
                        chain = expanded;
                    }
                    chain[n++] = index;
                }
                return n;
            }
            int x = Fill(a, ref left), y = Fill(b, ref right);
            while (x > 0 && y > 0)
            {
                int order = snap.GetNameBytes(left[--x]).SequenceCompareTo(snap.GetNameBytes(right[--y]));
                if (order != 0) return order;
            }
            return x.CompareTo(y);
        }
        finally { ArrayPool<int>.Shared.Return(left); ArrayPool<int>.Shared.Return(right); }
    }

    private static int CompareFolded(Snapshot snap, int a, int b)
    {
        var foldedA = (snap.GetFlag(a) & FlagNonAscii) != 0;
        var foldedB = (snap.GetFlag(b) & FlagNonAscii) != 0;
        var x = foldedA ? snap.Folded(a) : snap.GetNameBytes(a);
        var y = foldedB ? snap.Folded(b) : snap.GetNameBytes(b);
        if (foldedA && foldedB) return x.SequenceCompareTo(y);
        for (int i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            int l = x[i], r = y[i];
            if (l is >= 97 and <= 122) l -= 32;
            if (r is >= 97 and <= 122) r -= 32;
            if (l != r) return l - r;
        }
        return x.Length.CompareTo(y.Length);
    }

    private const int MaxCachedScopes = 4;

    private static uint[]? GetScope(Snapshot snap, string path, CancellationToken ct)
    {
        lock (snap.ScopeGate)
        {
            var scopes = snap.Scopes;
            if (scopes != null)
            {
                for (var i = 0; i < scopes.Count; i++)
                {
                    var cached = scopes[i];
                    if (!string.Equals(path, cached.Path, PlatformPath.Comparison)) continue;
                    if (i != scopes.Count - 1)
                    {
                        scopes.RemoveAt(i);
                        scopes.Add(cached);
                    }
                    return cached.Bits;
                }
            }
            var root = FindDirectoryIndex(snap, path, ct);
            if (root < 0) return null;
            var bits = new uint[(snap.Count + 31) / 32];
            var known = ArrayPool<byte>.Shared.Rent(snap.Count);
            try
            {
                Array.Clear(known, 0, snap.Count);
                known[0] = 1;
                known[root] = 2;
                for (int i = 1; i < snap.Count; i++)
                {
                    if ((i & 2047) == 0) ct.ThrowIfCancellationRequested();
                    if (known[i] != 0 || (snap.GetFlag(i) & FlagDeleted) != 0) continue;
                    int j = i;
                    while (known[j] == 0) j = (int)snap.GetParentIndex(j);
                    var state = known[j];
                    for (j = i; known[j] == 0; j = (int)snap.GetParentIndex(j))
                    {
                        known[j] = state;
                        if (state == 2) bits[j >> 5] |= 1u << (j & 31);
                    }
                }
                scopes ??= snap.Scopes = new List<(string Path, uint[] Bits)>(MaxCachedScopes);
                if (scopes.Count >= MaxCachedScopes)
                    scopes.RemoveAt(0);
                scopes.Add((path, bits));
                long total = 0;
                for (var i = 0; i < scopes.Count; i++)
                    total += scopes[i].Bits.LongLength * 4L;
                Volatile.Write(ref snap.ScopeBytes, total);
                return bits;
            }
            finally { ArrayPool<byte>.Shared.Return(known); }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int IndexOfAsciiUpperNeedle(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> upperNeedle)
    {
        var nLen = upperNeedle.Length;
        if (nLen == 0) return 0;
        var lastStart = haystack.Length - nLen;
        if (lastStart < 0) return -1;

        var firstUpper = upperNeedle[0];
        var firstLower = firstUpper is >= (byte)'A' and <= (byte)'Z'
            ? (byte)(firstUpper + 32)
            : firstUpper;

        var offset = 0;
        while (offset <= lastStart)
        {
            var slice = haystack.Slice(offset, lastStart - offset + 1);
            var rel = firstUpper == firstLower
                ? slice.IndexOf(firstUpper)
                : slice.IndexOfAny(firstUpper, firstLower);
            if (rel < 0) return -1;

            var pos = offset + rel;
            var match = true;
            for (var j = 1; j < nLen; j++)
            {
                var hb = haystack[pos + j];
                if (hb is >= (byte)'a' and <= (byte)'z') hb = (byte)(hb - 32);
                if (hb != upperNeedle[j])
                {
                    match = false;
                    break;
                }
            }
            if (match) return pos;
            offset = pos + 1;
        }
        return -1;
    }

    private static int FindDirectoryIndex(Snapshot snap, string targetPath, CancellationToken ct = default)
    {
        var comparison = PlatformPath.Comparison;
        if (string.Equals(targetPath, snap.RootPath, comparison)) return 0;
        var rootTrimmed = snap.RootPath.TrimEnd('/', '\\');
        if (!targetPath.StartsWith(rootTrimmed, comparison)) return -1;
        if (targetPath.Length == rootTrimmed.Length) return 0;
        var nextChar = targetPath[rootTrimmed.Length];
        if (rootTrimmed.Length > 0 && nextChar != '/' && !(Path.DirectorySeparatorChar == '\\' && nextChar == '\\'))
            return -1;

        var rel = targetPath.AsSpan(rootTrimmed.Length).TrimStart(['/', '\\']);
        if (rel.IsEmpty) return 0;

        uint curParent = 0;
        var count = snap.Count;
        var pos = 0;
        while (pos < rel.Length)
        {
            while (pos < rel.Length && (rel[pos] == '/' || rel[pos] == '\\')) pos++;
            if (pos >= rel.Length) break;
            var segStart = pos;
            while (pos < rel.Length && rel[pos] != '/' && rel[pos] != '\\') pos++;
            var seg = rel.Slice(segStart, pos - segStart);

            var found = -1;
            for (var i = 1; i < count; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                var f = snap.GetFlag(i);
                if ((f & FlagDeleted) != 0 || snap.GetParentIndex(i) != curParent || (f & FlagDirectory) == 0) continue;
                if (Utf8Equals(snap.GetNameBytes(i), seg, comparison))
                {
                    found = i;
                    break;
                }
            }
            if (found < 0) return -1;
            curParent = (uint)found;
        }
        return (int)curParent;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Utf8Equals(ReadOnlySpan<byte> utf8, ReadOnlySpan<char> expected, StringComparison comparison)
    {
        if (utf8.Length == expected.Length && Ascii.IsValid(utf8) && Ascii.IsValid(expected))
        {
            if (comparison == StringComparison.Ordinal)
            {
                for (var i = 0; i < utf8.Length; i++)
                    if (utf8[i] != expected[i]) return false;
                return true;
            }
            for (var i = 0; i < utf8.Length; i++)
            {
                var a = utf8[i];
                var b = (uint)expected[i];
                if (a == b) continue;
                if (a is >= (byte)'a' and <= (byte)'z') a = (byte)(a - 32);
                if (b is >= 'a' and <= 'z') b -= 32;
                if (a != b) return false;
            }
            return true;
        }

        if (utf8.Length <= 256)
        {
            Span<char> buf = stackalloc char[256];
            if (Utf8.ToUtf16(utf8, buf, out _, out var charsWritten) == OperationStatus.Done)
                return buf[..charsWritten].Equals(expected, comparison);
        }
        return Encoding.UTF8.GetString(utf8).AsSpan().Equals(expected, comparison);
    }
}
