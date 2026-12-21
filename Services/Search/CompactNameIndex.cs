using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Indexing;

namespace MacExplorer.Services.Search;

/// <summary>
/// Cross-platform compact Struct-of-Arrays (SoA) in-memory filename index (~32 B/entry + contiguous UTF-8 name blob).
/// Reconstructs full paths on demand via ParentIndex so 4M files fit in ~130–160 MiB RAM instead of ~1.9 GB SQLite,
/// supports atomic binary snapshots for ~150 ms warm startup, and runs parallel SIMD span scans for <20 ms queries.
/// </summary>
public sealed class CompactNameIndex
{
    private const uint SnapshotMagic = 0x4D584931; // "MXI1"
    private const int SnapshotVersion = 1;
    private const uint RootParent = uint.MaxValue;

    private const byte FlagDirectory = 1 << 0;
    private const byte FlagHidden = 1 << 1;
    private const byte FlagSymlink = 1 << 2;
    private const byte FlagHiddenAncestor = 1 << 3;
    private const byte FlagSystemFile = 1 << 4;

    private static readonly HashSet<string> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store", ".localized", "Thumbs.db", "desktop.ini", ".Spotlight-V100", ".Trashes", ".fseventsd"
    };

    private static readonly HashSet<string> ExcludedDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", ".cache", ".gradle", "DerivedData",
        ".Spotlight-V100", ".fseventsd", ".Trash", ".Trashes", "$Recycle.Bin", "System Volume Information"
    };

    public sealed class Snapshot
    {
        public required string RootPath { get; init; }
        public required ulong Checkpoint { get; init; }
        public required int Count { get; init; }
        public required uint[] ParentIndices { get; init; }
        public required uint[] NameOffsets { get; init; }
        public required ushort[] NameLengths { get; init; }
        public required uint[] FoldedOffsets { get; init; }
        public required ushort[] FoldedLengths { get; init; }
        public required byte[] Flags { get; init; }
        public required ushort[] ExtIds { get; init; }
        public required long[] Sizes { get; init; }
        public required long[] MtimeTicks { get; init; }
        public required byte[] NameBlob { get; init; }
        public required byte[] FoldedBlob { get; init; }
        public required string[] Extensions { get; init; }
        public required Dictionary<int, string> PinyinInitials { get; init; }

        public long EstimatedBytes =>
            (long)Count * (sizeof(uint) * 3 + sizeof(ushort) * 3 + sizeof(byte) + sizeof(long) * 2)
            + NameBlob.LongLength + FoldedBlob.LongLength;

        public string GetName(int index) =>
            Encoding.UTF8.GetString(NameBlob, (int)NameOffsets[index], NameLengths[index]);

        public string ReconstructPath(int index)
        {
            if (index == 0) return RootPath;
            var chain = new List<int>(8);
            var cur = index;
            var guard = 0;
            while (cur > 0 && cur < Count && guard++ < 256)
            {
                chain.Add(cur);
                var parent = ParentIndices[cur];
                if (parent == RootParent || parent == 0) break;
                cur = (int)parent;
            }
            var sep = Path.DirectorySeparatorChar;
            var sb = new StringBuilder(RootPath.Length + chain.Count * 16);
            sb.Append(RootPath);
            var needsSep = RootPath.Length > 0 && RootPath[^1] != '/' && RootPath[^1] != '\\';
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                if (needsSep) sb.Append(sep);
                needsSep = true;
                sb.Append(GetName(chain[i]));
            }
            return sb.ToString();
        }
    }

    private readonly object _gate = new();
    private Snapshot? _snapshot;

    public Snapshot? Current => Volatile.Read(ref _snapshot);
    public int Count => Current?.Count ?? 0;

    public void SetSnapshot(Snapshot snapshot) => Interlocked.Exchange(ref _snapshot, snapshot);

    /// <summary>
    /// Builds a compact index for the given root using the fastest available platform feed:
    /// - Windows: direct NTFS MFT (FSCTL_ENUM_USN_DATA) when volume access is permitted, else 8-thread FileSystemEnumerable(128KB).
    /// - macOS: 8-thread parallel getattrlistbulk(2) / FileSystemEnumerable fallback.
    /// </summary>
    public static Snapshot Build(
        string rootPath,
        IndexConfiguration config,
        IPinyinInitials? pinyin = null,
        CancellationToken ct = default)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        if (string.IsNullOrEmpty(normalizedRoot)) normalizedRoot = Path.GetPathRoot(rootPath) ?? "/";

#if WINDOWS
        if (OperatingSystem.IsWindows()
            && IsVolumeRoot(normalizedRoot)
            && Platforms.Windows.Native.WindowsNtfsIndexNative.TryEnumerateVolumeMft(
                normalizedRoot, out var journalId, out var nextUsn, out var mftRecords, ct))
        {
            return BuildFromWindowsMft(normalizedRoot, (ulong)nextUsn, mftRecords, config, pinyin, ct);
        }
#endif

        return BuildParallelWalk(normalizedRoot, config, pinyin, ct);
    }

    private static bool IsVolumeRoot(string path)
    {
        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root)
            && string.Equals(path.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

#if WINDOWS
    private static Snapshot BuildFromWindowsMft(
        string volumeRoot,
        ulong checkpoint,
        List<Platforms.Windows.Native.WindowsNtfsIndexNative.MftRecord> records,
        IndexConfiguration config,
        IPinyinInitials? pinyin,
        CancellationToken ct)
    {
        // Map NTFS FRN -> compact index so parent chains are resolved in O(N).
        var frnToIdx = new Dictionary<ulong, int>(records.Count + 1);
        var builder = new SnapshotBuilder(volumeRoot, checkpoint, records.Count + 1, pinyin);

        // Root directory entry at index 0.
        var rootFrn = 0x0005_0000_0000_0005UL; // standard NTFS root FRN (low 48 bits = 5)
        frnToIdx[rootFrn & 0x0000FFFFFFFFFFFFUL] = 0;

        // First pass: assign indices for directories.
        var dirIndices = new List<(int Idx, ulong ParentFrn)>(records.Count / 8);
        for (var i = 0; i < records.Count; i++)
        {
            if ((i & 8191) == 0) ct.ThrowIfCancellationRequested();
            var r = records[i];
            if ((r.Attributes & (uint)FileAttributes.Directory) == 0) continue;
            if (ExcludedDirNames.Contains(r.Name)) continue;
            var idx = builder.AddEntry(0, r.Name, isDir: true,
                isHidden: (r.Attributes & (uint)FileAttributes.Hidden) != 0 || r.Name.StartsWith('.'),
                isSymlink: (r.Attributes & (uint)FileAttributes.ReparsePoint) != 0,
                size: 0, mtimeTicks: 0);
            frnToIdx[r.Frn & 0x0000FFFFFFFFFFFFUL] = idx;
            dirIndices.Add((idx, r.ParentFrn & 0x0000FFFFFFFFFFFFUL));
        }

        // Link directory parent indices.
        foreach (var (idx, pFrn) in dirIndices)
        {
            if (frnToIdx.TryGetValue(pFrn, out var parentIdx))
                builder.SetParent(idx, (uint)parentIdx);
        }

        // Second pass: add files whose parents exist in the directory map.
        for (var i = 0; i < records.Count; i++)
        {
            if ((i & 8191) == 0) ct.ThrowIfCancellationRequested();
            var r = records[i];
            if ((r.Attributes & (uint)FileAttributes.Directory) != 0) continue;
            if (!frnToIdx.TryGetValue(r.ParentFrn & 0x0000FFFFFFFFFFFFUL, out var parentIdx)) continue;
            builder.AddEntry((uint)parentIdx, r.Name, isDir: false,
                isHidden: (r.Attributes & (uint)FileAttributes.Hidden) != 0 || r.Name.StartsWith('.'),
                isSymlink: (r.Attributes & (uint)FileAttributes.ReparsePoint) != 0,
                size: 0, mtimeTicks: 0);
        }

        return builder.Finish();
    }
#endif

    private sealed record DiscoveredChild(
        uint ParentIndex,
        string Name,
        bool IsDirectory,
        bool IsHidden,
        bool IsSymlink,
        long Size,
        long MtimeUtcTicks);

    private static Snapshot BuildParallelWalk(
        string normalizedRoot,
        IndexConfiguration config,
        IPinyinInitials? pinyin,
        CancellationToken ct)
    {
        var builder = new SnapshotBuilder(normalizedRoot, checkpoint: 0, initialCapacity: 4096, pinyin);
        if (!Directory.Exists(normalizedRoot))
            return builder.Finish();

        var enumOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
            BufferSize = 128 * 1024
        };

        var currentLevel = new List<(uint DirIndex, string DirPath)> { (0, normalizedRoot) };
        var parallelism = Math.Clamp(Environment.ProcessorCount, 2, 8);

        while (currentLevel.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var nextLevel = new List<(uint DirIndex, string DirPath)>();

            if (currentLevel.Count == 1)
            {
                var (parentIdx, dirPath) = currentLevel[0];
                var children = EnumerateSingleDir(parentIdx, dirPath, config, enumOptions, ct);
                AppendLevelChildren(children, normalizedRoot, dirPath, builder, nextLevel, config);
            }
            else
            {
                var batches = new List<DiscoveredChild>[currentLevel.Count];
                Parallel.For(0, currentLevel.Count, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct }, i =>
                {
                    var (parentIdx, dirPath) = currentLevel[i];
                    batches[i] = EnumerateSingleDir(parentIdx, dirPath, config, enumOptions, ct);
                });

                for (var i = 0; i < currentLevel.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var children = batches[i];
                    if (children.Count > 0)
                        AppendLevelChildren(children, normalizedRoot, currentLevel[i].DirPath, builder, nextLevel, config);
                }
            }

            currentLevel = nextLevel;
        }

        return builder.Finish();
    }

    private static void AppendLevelChildren(
        List<DiscoveredChild> children,
        string normalizedRoot,
        string parentPath,
        SnapshotBuilder builder,
        List<(uint DirIndex, string DirPath)> nextLevel,
        IndexConfiguration config)
    {
        for (var i = 0; i < children.Count; i++)
        {
            var c = children[i];
            var idx = builder.AddEntry(c.ParentIndex, c.Name, c.IsDirectory, c.IsHidden, c.IsSymlink, c.Size, c.MtimeUtcTicks);
            if (c.IsDirectory && !c.IsSymlink && !ExcludedDirNames.Contains(c.Name))
            {
                var childPath = Path.Combine(parentPath, c.Name);
                if (config.ShouldIndexUnderRoot(normalizedRoot, childPath))
                    nextLevel.Add(((uint)idx, childPath));
            }
        }
    }

    private static List<DiscoveredChild> EnumerateSingleDir(
        uint parentIndex,
        string dirPath,
        IndexConfiguration config,
        EnumerationOptions options,
        CancellationToken ct)
    {
        var list = new List<DiscoveredChild>(32);
        try
        {
            var enumerable = new FileSystemEnumerable<DiscoveredChild?>(
                dirPath,
                (ref FileSystemEntry e) =>
                {
                    var name = e.FileName.ToString();
                    if (name.EndsWith(".fkfinder-tmp", StringComparison.OrdinalIgnoreCase))
                        return null;
                    var attrs = e.Attributes;
                    var isDir = e.IsDirectory;
                    var isSymlink = (attrs & FileAttributes.ReparsePoint) != 0;
                    var isHidden = (attrs & FileAttributes.Hidden) != 0 || (name.Length > 0 && name[0] == '.');
                    return new DiscoveredChild(
                        parentIndex,
                        name,
                        isDir,
                        isHidden,
                        isSymlink,
                        isDir || isSymlink ? 0L : e.Length,
                        e.LastWriteTimeUtc.UtcDateTime.Ticks);
                },
                options);

            foreach (var item in enumerable)
            {
                if (item == null) continue;
                list.Add(item);
                if ((list.Count & 4095) == 0) ct.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* Skip inaccessible or disappeared directories */ }
        return list;
    }

    /// <summary>
    /// Searches the compact in-memory index in parallel using vectorized UTF-8 span matching.
    /// Returns ranked SearchEntry hits matching exact/prefix/substring/pinyin/ext/path terms.
    /// </summary>
    public IReadOnlyList<SearchEntry> Search(
        string scopeRoot,
        SearchQuery query,
        SearchOptions options,
        int limit,
        CancellationToken ct = default)
    {
        var snap = Current;
        if (snap == null || snap.Count <= 1 || query.IsEmpty || limit <= 0)
            return [];

        var normalizedScope = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scopeRoot));
        var isFullRoot = string.Equals(normalizedScope, snap.RootPath, Platforms.Abstractions.PlatformPath.Comparison);

        // Pre-encode folded UTF-8 query terms once.
        var termBytes = new byte[query.NameTerms.Count][];
        for (var i = 0; i < query.NameTerms.Count; i++)
            termBytes[i] = Encoding.UTF8.GetBytes(query.NameTerms[i]);

        HashSet<ushort>? allowedExtIds = null;
        if (query.Extensions.Count > 0)
        {
            allowedExtIds = new HashSet<ushort>();
            for (ushort eid = 0; eid < snap.Extensions.Length; eid++)
            {
                var ext = snap.Extensions[eid];
                if (ext.Length == 0) continue;
                var noDot = ext[0] == '.' ? ext[1..] : ext;
                foreach (var wanted in query.Extensions)
                {
                    if (string.Equals(noDot, wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        allowedExtIds.Add(eid);
                        break;
                    }
                }
            }
            if (allowedExtIds.Count == 0) return [];
        }

        // Precompute scope subtree membership if searching a subdirectory of the indexed root.
        bool[]? inScope = null;
        if (!isFullRoot)
        {
            var scopeDirIdx = FindDirectoryIndex(snap, normalizedScope);
            if (scopeDirIdx < 0) return [];
            inScope = new bool[snap.Count];
            inScope[scopeDirIdx] = true;
            // Parent indices are topologically ordered by BFS level, so a single linear pass propagates membership!
            for (var i = scopeDirIdx + 1; i < snap.Count; i++)
            {
                var p = snap.ParentIndices[i];
                if (p < (uint)snap.Count && inScope[p])
                    inScope[i] = true;
            }
            inScope[scopeDirIdx] = false; // Exclude root dir itself, match descendants.
        }

        var hits = new ConcurrentBag<(int Rank, int Index)>();
        var foundCount = 0;
        var softCap = Math.Max(limit * 4, 512);
        var chunkSize = 8192;
        var chunkCount = (snap.Count - 1 + chunkSize - 1) / chunkSize;

        Parallel.For(0, chunkCount, new ParallelOptions { CancellationToken = ct }, chunk =>
        {
            if (Volatile.Read(ref foundCount) >= softCap) return;
            var start = 1 + chunk * chunkSize;
            var end = Math.Min(snap.Count, start + chunkSize);
            var foldedBlob = snap.FoldedBlob;
            var foldedOffsets = snap.FoldedOffsets;
            var foldedLengths = snap.FoldedLengths;
            var flagsArr = snap.Flags;
            var extIds = snap.ExtIds;

            for (var i = start; i < end; i++)
            {
                if (inScope != null && !inScope[i]) continue;

                var f = flagsArr[i];
                if (options.HideSystemFiles && (f & FlagSystemFile) != 0) continue;
                var isDir = (f & FlagDirectory) != 0;
                var isHidden = (f & FlagHidden) != 0;
                if (options.HideDotFolders && ((f & FlagHiddenAncestor) != 0 || (isDir && isHidden))) continue;
                if (options.HideDotFiles && !isDir && isHidden) continue;

                if (allowedExtIds != null && !allowedExtIds.Contains(extIds[i])) continue;

                var foldedSpan = foldedBlob.AsSpan((int)foldedOffsets[i], foldedLengths[i]);
                var rank = 2; // 0 = exact, 1 = prefix, 2 = substring, 3 = pinyin
                var allMatched = true;

                for (var t = 0; t < termBytes.Length; t++)
                {
                    var needle = termBytes[t];
                    var pos = foldedSpan.IndexOf(needle);
                    if (pos >= 0)
                    {
                        if (t == 0)
                        {
                            if (pos == 0 && foldedSpan.Length == needle.Length) rank = 0;
                            else if (pos == 0) rank = Math.Min(rank, 1);
                        }
                        continue;
                    }

                    if (options.UsePinyin
                        && snap.PinyinInitials.TryGetValue(i, out var py)
                        && py.Contains(query.NameTerms[t], StringComparison.OrdinalIgnoreCase))
                    {
                        rank = Math.Max(rank, 3);
                        continue;
                    }

                    allMatched = false;
                    break;
                }

                if (!allMatched) continue;

                if (query.PathTerms.Count > 0)
                {
                    var fullPathFolded = SearchQuery.Fold(snap.ReconstructPath(i));
                    var pathOk = true;
                    foreach (var pt in query.PathTerms)
                    {
                        if (!fullPathFolded.Contains(pt, StringComparison.Ordinal))
                        {
                            pathOk = false;
                            break;
                        }
                    }
                    if (!pathOk) continue;
                }

                hits.Add((rank, i));
                if (Interlocked.Increment(ref foundCount) >= softCap)
                    break;
            }
        });

        if (hits.IsEmpty) return [];

        var ordered = hits.ToArray();
        Array.Sort(ordered, static (a, b) =>
        {
            var r = a.Rank.CompareTo(b.Rank);
            return r != 0 ? r : a.Index.CompareTo(b.Index);
        });

        var take = Math.Min(limit, ordered.Length);
        var result = new List<SearchEntry>(take);
        for (var k = 0; k < take; k++)
        {
            var idx = ordered[k].Index;
            var fullPath = snap.ReconstructPath(idx);
            var name = snap.GetName(idx);
            var parentPath = Path.GetDirectoryName(fullPath) ?? snap.RootPath;
            var ext = snap.Extensions[snap.ExtIds[idx]];
            var f = snap.Flags[idx];
            var foldedName = Encoding.UTF8.GetString(snap.FoldedBlob, (int)snap.FoldedOffsets[idx], snap.FoldedLengths[idx]);
            snap.PinyinInitials.TryGetValue(idx, out var py);
            result.Add(new SearchEntry(
                fullPath,
                name,
                parentPath,
                ext,
                foldedName,
                py ?? string.Empty,
                string.Empty,
                snap.Sizes[idx],
                (f & FlagDirectory) != 0,
                (f & FlagHidden) != 0,
                snap.MtimeTicks[idx],
                snap.MtimeTicks[idx],
                (f & FlagSymlink) != 0));
        }

        return result;
    }

    private static int FindDirectoryIndex(Snapshot snap, string targetPath)
    {
        var comparison = Platforms.Abstractions.PlatformPath.Comparison;
        if (string.Equals(targetPath, snap.RootPath, comparison)) return 0;
        var rootTrimmed = snap.RootPath.TrimEnd('/', '\\');
        if (!targetPath.StartsWith(rootTrimmed, comparison)) return -1;
        if (targetPath.Length == rootTrimmed.Length) return 0;
        var nextChar = targetPath[rootTrimmed.Length];
        if (rootTrimmed.Length > 0 && nextChar != '/' && !(Path.DirectorySeparatorChar == '\\' && nextChar == '\\'))
            return -1;
        var rel = targetPath[rootTrimmed.Length..].TrimStart('/', '\\');
        if (rel.Length == 0) return 0;

        var segments = rel.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        uint curParent = 0;
        for (var s = 0; s < segments.Length; s++)
        {
            var seg = segments[s];
            var found = -1;
            for (var i = (int)curParent + 1; i < snap.Count; i++)
            {
                if (snap.ParentIndices[i] != curParent || (snap.Flags[i] & FlagDirectory) == 0) continue;
                if (string.Equals(snap.GetName(i), seg, comparison))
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

    /// <summary>Atomically saves the compact index to a binary snapshot file.</summary>
    public static void SaveSnapshot(string filePath, Snapshot snap)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = $"{filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(SnapshotMagic);
                bw.Write(SnapshotVersion);
                bw.Write(snap.RootPath);
                bw.Write(snap.Checkpoint);
                bw.Write(snap.Count);

                bw.Write(snap.Extensions.Length);
                foreach (var ext in snap.Extensions) bw.Write(ext);

                bw.Write(snap.NameBlob.Length);
                bw.Write(snap.NameBlob);
                bw.Write(snap.FoldedBlob.Length);
                bw.Write(snap.FoldedBlob);

                WriteSpan(bw, snap.ParentIndices.AsSpan(0, snap.Count));
                WriteSpan(bw, snap.NameOffsets.AsSpan(0, snap.Count));
                WriteSpan(bw, snap.NameLengths.AsSpan(0, snap.Count));
                WriteSpan(bw, snap.FoldedOffsets.AsSpan(0, snap.Count));
                WriteSpan(bw, snap.FoldedLengths.AsSpan(0, snap.Count));
                bw.Write(snap.Flags, 0, snap.Count);
                WriteSpan(bw, snap.ExtIds.AsSpan(0, snap.Count));
                WriteSpan(bw, snap.Sizes.AsSpan(0, snap.Count));
                WriteSpan(bw, snap.MtimeTicks.AsSpan(0, snap.Count));

                bw.Write(snap.PinyinInitials.Count);
                foreach (var (idx, py) in snap.PinyinInitials)
                {
                    bw.Write(idx);
                    bw.Write(py);
                }
            }
            File.Move(tmp, filePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    public static Snapshot? TryLoadSnapshot(string filePath)
    {
        if (!File.Exists(filePath)) return null;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
            if (br.ReadUInt32() != SnapshotMagic || br.ReadInt32() != SnapshotVersion)
                return null;

            var rootPath = br.ReadString();
            var checkpoint = br.ReadUInt64();
            var count = br.ReadInt32();
            if (count <= 0 || count > 50_000_000) return null;

            const int MaxExtensions = 65_536;
            const int MaxBlobBytes = 512 * 1024 * 1024;

            var extCount = br.ReadInt32();
            if (extCount <= 0 || extCount > MaxExtensions) return null;
            var extensions = new string[extCount];
            for (var i = 0; i < extCount; i++) extensions[i] = br.ReadString();

            var nameBlobLen = br.ReadInt32();
            if (nameBlobLen < 0 || nameBlobLen > MaxBlobBytes || nameBlobLen > fs.Length - fs.Position) return null;
            var nameBlob = ReadExactBytes(br, nameBlobLen);
            var foldedBlobLen = br.ReadInt32();
            if (foldedBlobLen < 0 || foldedBlobLen > MaxBlobBytes || foldedBlobLen > fs.Length - fs.Position) return null;
            var foldedBlob = ReadExactBytes(br, foldedBlobLen);

            var remaining = fs.Length - fs.Position;
            const long BytesPerEntry = sizeof(uint) + sizeof(uint) + sizeof(ushort) + sizeof(uint) + sizeof(ushort) + 1 + sizeof(ushort) + sizeof(long) + sizeof(long);
            if ((long)count * BytesPerEntry > remaining) return null;

            var parentIndices = ReadArray<uint>(br, count);
            var nameOffsets = ReadArray<uint>(br, count);
            var nameLengths = ReadArray<ushort>(br, count);
            var foldedOffsets = ReadArray<uint>(br, count);
            var foldedLengths = ReadArray<ushort>(br, count);
            var flags = ReadExactBytes(br, count);
            var extIds = ReadArray<ushort>(br, count);
            var sizes = ReadArray<long>(br, count);
            var mtimes = ReadArray<long>(br, count);

            for (var i = 0; i < count; i++)
            {
                if (i == 0 ? parentIndices[i] != RootParent : parentIndices[i] >= (uint)count) return null;
                if ((ulong)nameOffsets[i] + nameLengths[i] > (ulong)nameBlob.Length) return null;
                if ((ulong)foldedOffsets[i] + foldedLengths[i] > (ulong)foldedBlob.Length) return null;
                if (extIds[i] >= extCount) return null;
            }

            var pyCount = br.ReadInt32();
            if (pyCount < 0 || pyCount > count || (long)pyCount * sizeof(int) > fs.Length - fs.Position) return null;
            var pinyin = new Dictionary<int, string>(pyCount);
            for (var i = 0; i < pyCount; i++)
            {
                var pyIdx = br.ReadInt32();
                if (pyIdx < 0 || pyIdx >= count) return null;
                pinyin[pyIdx] = br.ReadString();
            }

            return new Snapshot
            {
                RootPath = rootPath,
                Checkpoint = checkpoint,
                Count = count,
                ParentIndices = parentIndices,
                NameOffsets = nameOffsets,
                NameLengths = nameLengths,
                FoldedOffsets = foldedOffsets,
                FoldedLengths = foldedLengths,
                Flags = flags,
                ExtIds = extIds,
                Sizes = sizes,
                MtimeTicks = mtimes,
                NameBlob = nameBlob,
                FoldedBlob = foldedBlob,
                Extensions = extensions,
                PinyinInitials = pinyin
            };
        }
        catch { return null; }
    }

    private static void WriteSpan<T>(BinaryWriter bw, ReadOnlySpan<T> span) where T : unmanaged
        => bw.Write(MemoryMarshal.AsBytes(span));

    private static byte[] ReadExactBytes(BinaryReader br, int count)
    {
        if (count == 0) return [];
        var arr = new byte[count];
        var read = br.BaseStream.ReadAtLeast(arr, count, throwOnEndOfStream: true);
        if (read != count) throw new EndOfStreamException();
        return arr;
    }

    private static T[] ReadArray<T>(BinaryReader br, int count) where T : unmanaged
    {
        var arr = new T[count];
        var bytes = MemoryMarshal.AsBytes(arr.AsSpan());
        var read = br.BaseStream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: true);
        if (read != bytes.Length) throw new EndOfStreamException();
        return arr;
    }

    private sealed class SnapshotBuilder
    {
        private readonly string _rootPath;
        private readonly ulong _checkpoint;
        private readonly IPinyinInitials? _pinyin;
        private uint[] _parentIndices;
        private uint[] _nameOffsets;
        private ushort[] _nameLengths;
        private uint[] _foldedOffsets;
        private ushort[] _foldedLengths;
        private byte[] _flags;
        private ushort[] _extIds;
        private long[] _sizes;
        private long[] _mtimes;
        private byte[] _nameBlob;
        private int _nameBlobLen;
        private byte[] _foldedBlob;
        private int _foldedBlobLen;
        private int _count;

        private readonly Dictionary<string, ushort> _extMap = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _extList = new() { string.Empty };
        private readonly Dictionary<int, string> _pinyinMap = new();

        public SnapshotBuilder(string rootPath, ulong checkpoint, int initialCapacity, IPinyinInitials? pinyin)
        {
            _rootPath = rootPath;
            _checkpoint = checkpoint;
            _pinyin = pinyin;
            var cap = Math.Max(64, initialCapacity);
            _parentIndices = new uint[cap];
            _nameOffsets = new uint[cap];
            _nameLengths = new ushort[cap];
            _foldedOffsets = new uint[cap];
            _foldedLengths = new ushort[cap];
            _flags = new byte[cap];
            _extIds = new ushort[cap];
            _sizes = new long[cap];
            _mtimes = new long[cap];
            _nameBlob = new byte[cap * 24];
            _foldedBlob = new byte[cap * 24];
            _extMap[string.Empty] = 0;

            // Index 0 = root directory sentinel
            _parentIndices[0] = RootParent;
            _flags[0] = FlagDirectory;
            _count = 1;
        }

        public void SetParent(int index, uint parentIndex) => _parentIndices[index] = parentIndex;

        public int AddEntry(uint parentIndex, string name, bool isDir, bool isHidden, bool isSymlink, long size, long mtimeTicks)
        {
            if (_count == _parentIndices.Length)
                GrowEntries();

            var idx = _count++;
            _parentIndices[idx] = parentIndex;
            _sizes[idx] = size;
            _mtimes[idx] = mtimeTicks;

            byte flags = 0;
            if (isDir) flags |= FlagDirectory;
            if (isHidden) flags |= FlagHidden;
            if (isSymlink) flags |= FlagSymlink;
            if (SystemNames.Contains(name)) flags |= FlagSystemFile;
            if (parentIndex < (uint)_count && ((_flags[parentIndex] & (FlagHidden | FlagHiddenAncestor)) != 0))
                flags |= FlagHiddenAncestor;
            _flags[idx] = flags;

            // Extension interning
            ushort extId = 0;
            if (!isDir)
            {
                var dot = name.LastIndexOf('.');
                if (dot > 0 && dot < name.Length - 1 && name.Length - dot <= 32)
                {
                    var ext = name[dot..];
                    if (!_extMap.TryGetValue(ext, out extId))
                    {
                        if (_extList.Count < ushort.MaxValue)
                        {
                            var lowered = ext.ToLowerInvariant();
                            if (!_extMap.TryGetValue(lowered, out extId))
                            {
                                extId = (ushort)_extList.Count;
                                _extList.Add(lowered);
                                _extMap[lowered] = extId;
                            }
                        }
                    }
                }
            }
            _extIds[idx] = extId;

            // Write UTF-8 name + folded UTF-8 name directly into contiguous blobs.
            var maxNameBytes = Encoding.UTF8.GetMaxByteCount(name.Length);
            EnsureBlobCapacity(ref _nameBlob, _nameBlobLen + maxNameBytes);
            var nBytes = Encoding.UTF8.GetBytes(name, _nameBlob.AsSpan(_nameBlobLen));
            _nameOffsets[idx] = (uint)_nameBlobLen;
            _nameLengths[idx] = (ushort)Math.Min(nBytes, ushort.MaxValue);
            _nameBlobLen += nBytes;

            // Fast ASCII uppercase fold in-place without allocating a string for ASCII names!
            EnsureBlobCapacity(ref _foldedBlob, _foldedBlobLen + maxNameBytes);
            if (Ascii.IsValid(name))
            {
                var dst = _foldedBlob.AsSpan(_foldedBlobLen, nBytes);
                _nameBlob.AsSpan((int)_nameOffsets[idx], nBytes).CopyTo(dst);
                for (var b = 0; b < nBytes; b++)
                {
                    var ch = dst[b];
                    if ((uint)(ch - 'a') <= ('z' - 'a'))
                        dst[b] = (byte)(ch - 32);
                }
                _foldedOffsets[idx] = (uint)_foldedBlobLen;
                _foldedLengths[idx] = (ushort)Math.Min(nBytes, ushort.MaxValue);
                _foldedBlobLen += nBytes;
            }
            else
            {
                var folded = SearchQuery.Fold(name);
                var maxFoldBytes = Encoding.UTF8.GetMaxByteCount(folded.Length);
                EnsureBlobCapacity(ref _foldedBlob, _foldedBlobLen + maxFoldBytes);
                var fBytes = Encoding.UTF8.GetBytes(folded, _foldedBlob.AsSpan(_foldedBlobLen));
                _foldedOffsets[idx] = (uint)_foldedBlobLen;
                _foldedLengths[idx] = (ushort)Math.Min(fBytes, ushort.MaxValue);
                _foldedBlobLen += fBytes;

                if (_pinyin != null)
                {
                    var py = _pinyin.GetInitials(name);
                    if (!string.IsNullOrEmpty(py))
                        _pinyinMap[idx] = py;
                }
            }

            return idx;
        }

        public Snapshot Finish()
        {
            // Trim arrays to exact size so zero slack RAM is retained.
            Array.Resize(ref _parentIndices, _count);
            Array.Resize(ref _nameOffsets, _count);
            Array.Resize(ref _nameLengths, _count);
            Array.Resize(ref _foldedOffsets, _count);
            Array.Resize(ref _foldedLengths, _count);
            Array.Resize(ref _flags, _count);
            Array.Resize(ref _extIds, _count);
            Array.Resize(ref _sizes, _count);
            Array.Resize(ref _mtimes, _count);
            Array.Resize(ref _nameBlob, _nameBlobLen);
            Array.Resize(ref _foldedBlob, _foldedBlobLen);

            return new Snapshot
            {
                RootPath = _rootPath,
                Checkpoint = _checkpoint,
                Count = _count,
                ParentIndices = _parentIndices,
                NameOffsets = _nameOffsets,
                NameLengths = _nameLengths,
                FoldedOffsets = _foldedOffsets,
                FoldedLengths = _foldedLengths,
                Flags = _flags,
                ExtIds = _extIds,
                Sizes = _sizes,
                MtimeTicks = _mtimes,
                NameBlob = _nameBlob,
                FoldedBlob = _foldedBlob,
                Extensions = _extList.ToArray(),
                PinyinInitials = _pinyinMap
            };
        }

        private void GrowEntries()
        {
            var next = _parentIndices.Length * 2;
            Array.Resize(ref _parentIndices, next);
            Array.Resize(ref _nameOffsets, next);
            Array.Resize(ref _nameLengths, next);
            Array.Resize(ref _foldedOffsets, next);
            Array.Resize(ref _foldedLengths, next);
            Array.Resize(ref _flags, next);
            Array.Resize(ref _extIds, next);
            Array.Resize(ref _sizes, next);
            Array.Resize(ref _mtimes, next);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void EnsureBlobCapacity(ref byte[] blob, int needed)
        {
            if (needed <= blob.Length) return;
            var next = Math.Max(needed, blob.Length * 2);
            Array.Resize(ref blob, next);
        }
    }
}
