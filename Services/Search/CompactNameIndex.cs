using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Indexing;

namespace MacExplorer.Services.Search;

/// <summary>
/// Cross-platform ultra-compact Struct-of-Arrays (SoA) filename index (MXI5 format).
/// Supports both mutable heap-backed snapshots (for building/compaction) and zero-copy read-only
/// MemoryMappedFile snapshots with a lightweight mutable delta overlay (zero LOH allocation,
/// instant OS demand-paging and clean reclamation).
/// </summary>
public sealed partial class CompactNameIndex : IDisposable
{
    private const uint SnapshotMagicV5 = 0x4D584935; // "MXI5"
    private const int SnapshotVersion = 5;
    private const uint RootParent = uint.MaxValue;
    private const ulong FrnMask48 = 0x0000_FFFF_FFFF_FFFFUL;
    private const ulong NtfsRootFrn48 = 5UL;

    private const byte FlagDirectory = 1 << 0;
    private const byte FlagHidden = 1 << 1;
    private const byte FlagSymlink = 1 << 2;
    private const byte FlagHiddenAncestor = 1 << 3;
    private const byte FlagSystemFile = 1 << 4;
    private const byte FlagDeleted = 1 << 5;
    private const byte FlagNonAscii = 1 << 6;

    private static readonly HashSet<string> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store", ".localized", "Thumbs.db", "desktop.ini", ".Spotlight-V100", ".Trashes", ".fseventsd"
    };

    private static readonly HashSet<string> ExcludedDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", ".cache", ".gradle", "DerivedData",
        ".Spotlight-V100", ".fseventsd", ".Trash", ".Trashes", "$Recycle.Bin", "System Volume Information"
    };

    internal sealed unsafe class MappedBacking : IDisposable
    {
        private MemoryMappedFile? _mmf;
        private MemoryMappedViewAccessor? _accessor;
        private byte* _rawPtr;
        private byte* _basePtr;
        private bool _pointerAcquired;
        private int _disposed;

        public required string FilePath { get; set; }
        public required long Length { get; init; }
        public required int BaseCount { get; init; }
        public required int BaseNameBlobLength { get; init; }
        public required bool HasFrns { get; init; }
        public required bool HasMetadata { get; init; }
        public required long NameBlobOffset { get; init; }
        public required long ParentIndicesOffset { get; init; }
        public required long NameOffsetsOffset { get; init; }
        public required long NameLengthsOffset { get; init; }
        public required long FlagsOffset { get; init; }
        public required long ExtIdsOffset { get; init; }
        public required long FrnsOffset { get; init; }
        public required long SizesOffset { get; init; }
        public required long MtimesOffset { get; init; }

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Attach(MemoryMappedFile mmf, MemoryMappedViewAccessor accessor)
        {
            _mmf = mmf;
            _accessor = accessor;
            byte* ptr = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            _rawPtr = ptr;
            _basePtr = ptr + accessor.PointerOffset;
            _pointerAcquired = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T Read<T>(long arrayOffset, int index) where T : unmanaged
            => Unsafe.ReadUnaligned<T>(_basePtr + arrayOffset + (long)index * sizeof(T));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<byte> Slice(long offset, int length)
        {
            if (length <= 0 || offset < 0 || offset + length > Length)
                return default;
            return new ReadOnlySpan<byte>(_basePtr + offset, length);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            if (_pointerAcquired && _accessor != null)
            {
                _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                _pointerAcquired = false;
            }
            _rawPtr = null;
            _basePtr = null;
            _accessor?.Dispose();
            _accessor = null;
            _mmf?.Dispose();
            _mmf = null;
        }
    }

    internal sealed class SnapshotDelta(bool hasMetadata, bool hasFrns)
    {
        public readonly HashSet<int> DeletedBase = [];
        public Dictionary<int, (long Size, long MtimeTicks)>? MetadataOverrides;
        public readonly List<uint> ParentIndices = [];
        public readonly List<uint> NameOffsets = [];
        public readonly List<ushort> NameLengths = [];
        public readonly List<byte> Flags = [];
        public readonly List<ushort> ExtIds = [];
        public readonly List<ulong>? Frns = hasFrns ? [] : null;
        public readonly List<long>? Sizes = hasMetadata ? [] : null;
        public readonly List<long>? MtimeTicks = hasMetadata ? [] : null;
        public byte[] NameBlob = [];
        public int NameBlobLength;

        public int AddedCount => ParentIndices.Count;

        public long EstimatedBytes
        {
            get
            {
                var perEntry = sizeof(uint) * 2 + sizeof(ushort) * 2 + sizeof(byte);
                if (Frns != null) perEntry += sizeof(ulong);
                if (Sizes != null) perEntry += sizeof(long) * 2;
                return (long)ParentIndices.Capacity * perEntry
                       + NameBlob.LongLength
                       + (long)DeletedBase.Count * sizeof(int) * 2
                       + (MetadataOverrides?.Count ?? 0L) * 24L;
            }
        }
    }

    public sealed class Snapshot
    {
        public required string RootPath { get; init; }
        public required ulong VolumeSerial { get; init; }
        public required ulong JournalId { get; init; }
        public ulong Checkpoint { get; internal set; }
        public int Count { get; internal set; }
        public int DeletedCount { get; internal set; }
        public required bool HasMetadata { get; init; }
        public bool HasFrns { get; init; }
        public uint[] ParentIndices { get; internal set; } = [];
        public uint[] NameOffsets { get; internal set; } = [];
        public ushort[] NameLengths { get; internal set; } = [];
        public byte[] Flags { get; internal set; } = [];
        public ushort[] ExtIds { get; internal set; } = [];
        public long[]? Sizes { get; internal set; }
        public long[]? MtimeTicks { get; internal set; }
        public ulong[]? Frns { get; internal set; }
        public byte[] NameBlob { get; internal set; } = [];
        public int NameBlobLength { get; internal set; }
        public string[] Extensions { get; internal set; } = [];
        internal KeyTable NonAsciiFolded { get; init; } = new();
        public bool IncludesHiddenFolders { get; internal set; } = true;
        internal List<(string Path, uint[] Bits)>? Scopes;
        internal long ScopeBytes;
        internal readonly object ScopeGate = new();
        internal Dictionary<int, (uint Parent, byte Flags, ushort Ext, byte[] Name)>? Replacements;
        internal Dictionary<int, byte>? FlagOverrides;
        internal ReadOnlySpan<byte> Folded(int row) => NonAsciiFolded.Get(Mapped, row);
        internal ReadOnlySpan<byte> Pinyin(int row) => PinyinInitials.Get(Mapped, row);
        public long DeltaBytes => (Delta?.EstimatedBytes ?? 0) + (FlagOverrides?.Count ?? 0) * 24L
            + (Replacements?.Sum(x => 64L + x.Value.Name.Length) ?? 0);
        internal KeyTable PinyinInitials { get; init; } = new();

        internal MappedBacking? Mapped { get; set; }
        internal int BaseCount { get; init; }
        internal SnapshotDelta? Delta { get; set; }
        internal Dictionary<string, ushort>? ExtMap;

        public bool IsMapped => Mapped != null;
        public long MappedBytes => Mapped?.Length ?? 0;
        public long PeakBuildBatchBytes { get; internal set; }
        public int LiveCount => Math.Max(0, Count - DeletedCount);
        public double TombstoneRatio => Count > 0 ? (double)DeletedCount / Count : 0;

        /// <summary>Estimated managed GC heap bytes (excludes OS-managed mapped file pages).</summary>
        public long EstimatedBytes
        {
            get
            {
                var extra = 512L + DeltaBytes + NonAsciiFolded.HeapBytes + PinyinInitials.HeapBytes
                    + Extensions.Sum(x => 32L + x.Length * 2) + Volatile.Read(ref ScopeBytes);
                if (Mapped != null) return extra;
                var perEntry = sizeof(uint) * 2 + sizeof(ushort) * 2 + sizeof(byte);
                if (HasFrns) perEntry += sizeof(ulong);
                if (HasMetadata) perEntry += sizeof(long) * 2;
                return extra + (long)ParentIndices.Length * perEntry + NameBlob.LongLength;
            }
        }

        internal SnapshotDelta EnsureDelta() => Delta ??= new SnapshotDelta(HasMetadata, HasFrns);

        internal void DisposeMapped()
        {
            var mapped = Mapped;
            Mapped = null;
            mapped?.Dispose();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal uint GetParentIndex(int index)
        {
            if (Replacements != null && Replacements.TryGetValue(index, out var replacement)) return replacement.Parent;
            if (Mapped is { } mapped)
                return index < BaseCount ? mapped.Read<uint>(mapped.ParentIndicesOffset, index) : Delta!.ParentIndices[index - BaseCount];
            return ParentIndices[index];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal uint GetNameOffset(int index)
        {
            if (Mapped is { } mapped)
                return index < BaseCount ? mapped.Read<uint>(mapped.NameOffsetsOffset, index) : Delta!.NameOffsets[index - BaseCount];
            return NameOffsets[index];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ushort GetNameLength(int index)
        {
            if (Mapped is { } mapped)
                return index < BaseCount ? mapped.Read<ushort>(mapped.NameLengthsOffset, index) : Delta!.NameLengths[index - BaseCount];
            return NameLengths[index];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal byte GetFlag(int index)
        {
            if (FlagOverrides != null && FlagOverrides.TryGetValue(index, out var flags)) return flags;
            if (Mapped is { } mapped)
            {
                if (index < BaseCount)
                {
                    var f = mapped.Read<byte>(mapped.FlagsOffset, index);
                    if (Delta is { DeletedBase.Count: > 0 } delta && delta.DeletedBase.Contains(index))
                        f |= FlagDeleted;
                    return f;
                }
                return Delta!.Flags[index - BaseCount];
            }
            return Flags[index];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ushort GetExtId(int index)
        {
            if (Replacements != null && Replacements.TryGetValue(index, out var replacement)) return replacement.Ext;
            ushort id;
            if (Mapped is { } mapped)
                id = index < BaseCount ? mapped.Read<ushort>(mapped.ExtIdsOffset, index) : Delta!.ExtIds[index - BaseCount];
            else
                id = ExtIds[index];
            return id < Extensions.Length ? id : (ushort)0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ulong GetFrn(int index)
        {
            if (!HasFrns) return 0;
            if (Mapped is { } mapped)
                return index < BaseCount ? mapped.Read<ulong>(mapped.FrnsOffset, index) : Delta!.Frns![index - BaseCount];
            return Frns![index];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal long GetSize(int index)
        {
            if (!HasMetadata) return 0;
            if (Mapped is { } mapped)
            {
                if (index < BaseCount)
                {
                    if (Delta?.MetadataOverrides is { } ov && ov.TryGetValue(index, out var meta))
                        return meta.Size;
                    return mapped.Read<long>(mapped.SizesOffset, index);
                }
                return Delta!.Sizes![index - BaseCount];
            }
            return Sizes![index];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal long GetMtimeTicks(int index)
        {
            if (!HasMetadata) return 0;
            if (Mapped is { } mapped)
            {
                if (index < BaseCount)
                {
                    if (Delta?.MetadataOverrides is { } ov && ov.TryGetValue(index, out var meta))
                        return meta.MtimeTicks;
                    return mapped.Read<long>(mapped.MtimesOffset, index);
                }
                return Delta!.MtimeTicks![index - BaseCount];
            }
            return MtimeTicks![index];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ReadOnlySpan<byte> GetNameBytes(int index)
        {
            if (Replacements != null && Replacements.TryGetValue(index, out var replacement)) return replacement.Name;
            if (Mapped is { } mapped)
            {
                if (index < BaseCount)
                {
                    var off = mapped.Read<uint>(mapped.NameOffsetsOffset, index);
                    var len = mapped.Read<ushort>(mapped.NameLengthsOffset, index);
                    if ((ulong)off + len > (ulong)mapped.BaseNameBlobLength)
                        return default;
                    return mapped.Slice(mapped.NameBlobOffset + off, len);
                }
                var dIdx = index - BaseCount;
                var delta = Delta!;
                return delta.NameBlob.AsSpan((int)delta.NameOffsets[dIdx], delta.NameLengths[dIdx]);
            }
            return NameBlob.AsSpan((int)NameOffsets[index], NameLengths[index]);
        }

        public string GetName(int index) => Encoding.UTF8.GetString(GetNameBytes(index));

        public string ReconstructPath(int index)
        {
            if (index == 0) return RootPath;
            Span<int> stackChain = stackalloc int[32];
            List<int>? heapChain = null;
            var stackLen = 0;
            var cur = index;
            var guard = 0;
            while (cur > 0 && cur < Count && guard++ < Count)
            {
                if (heapChain != null)
                {
                    heapChain.Add(cur);
                }
                else if (stackLen < stackChain.Length)
                {
                    stackChain[stackLen++] = cur;
                }
                else
                {
                    heapChain = new List<int>(64);
                    for (var s = 0; s < stackLen; s++) heapChain.Add(stackChain[s]);
                    heapChain.Add(cur);
                }

                var parent = GetParentIndex(cur);
                if (parent == RootParent || parent == 0 || parent >= (uint)Count) break;
                cur = (int)parent;
            }

            var sep = Path.DirectorySeparatorChar;
            var chainCount = heapChain?.Count ?? stackLen;
            var sb = new StringBuilder(RootPath.Length + chainCount * 16);
            sb.Append(RootPath);
            var needsSep = RootPath.Length > 0 && RootPath[^1] != '/' && RootPath[^1] != '\\';
            for (var i = chainCount - 1; i >= 0; i--)
            {
                if (needsSep) sb.Append(sep);
                needsSep = true;
                sb.Append(GetName(heapChain != null ? heapChain[i] : stackChain[i]));
            }
            return sb.ToString();
        }
    }

    private readonly ReaderWriterLockSlim _rw = new(LockRecursionPolicy.NoRecursion);
    private Snapshot? _snapshot;
    private CompactFrnMap? _frnMap;
    private bool _disposed;

    /// <summary>
    /// Flat open-addressing map for 48-bit NTFS FRNs (0 = empty, ulong.MaxValue = tombstone).
    /// Uses ~12 bytes/slot (~45-50% smaller than Dictionary&lt;ulong, int&gt;) with zero GC references.
    /// </summary>
    internal sealed class CompactFrnMap
    {
        private const ulong EmptyKey = 0UL;
        private const ulong TombstoneKey = ulong.MaxValue;
        private ulong[] _keys;
        private int[] _values;
        private int _mask;
        private int _count;
        private int _used; // count + tombstones

        public CompactFrnMap(int expectedCount)
        {
            var cap = 64;
            var target = (int)Math.Min(int.MaxValue / 2, Math.Max(64L, (long)expectedCount * 10 / 7 + 16));
            while (cap < target) cap <<= 1;
            _keys = new ulong[cap];
            _values = new int[cap];
            _mask = cap - 1;
        }

        public int Count => _count;
        public long EstimatedBytes => (long)_keys.Length * (sizeof(ulong) + sizeof(int));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Mix(ulong key)
        {
            key ^= key >> 33;
            key *= 0xff51afd7ed558ccdUL;
            key ^= key >> 33;
            return (int)key;
        }

        public bool TryGetValue(ulong key, out int value)
        {
            if (key == EmptyKey || key == TombstoneKey)
            {
                value = 0;
                return false;
            }
            var idx = Mix(key) & _mask;
            while (true)
            {
                var k = _keys[idx];
                if (k == key)
                {
                    value = _values[idx];
                    return true;
                }
                if (k == EmptyKey)
                {
                    value = 0;
                    return false;
                }
                idx = (idx + 1) & _mask;
            }
        }

        public void Set(ulong key, int value)
        {
            if (key == EmptyKey || key == TombstoneKey) return;
            if (((long)_used + 1) * 10 >= (long)_keys.Length * 7)
                Rehash((long)_count * 2 >= _keys.Length ? _keys.Length * 2 : _keys.Length);

            var idx = Mix(key) & _mask;
            var firstTombstone = -1;
            while (true)
            {
                var k = _keys[idx];
                if (k == key)
                {
                    _values[idx] = value;
                    return;
                }
                if (k == TombstoneKey)
                {
                    if (firstTombstone < 0) firstTombstone = idx;
                }
                else if (k == EmptyKey)
                {
                    if (firstTombstone >= 0)
                    {
                        _keys[firstTombstone] = key;
                        _values[firstTombstone] = value;
                        _count++;
                        return;
                    }
                    _keys[idx] = key;
                    _values[idx] = value;
                    _count++;
                    _used++;
                    return;
                }
                idx = (idx + 1) & _mask;
            }
        }

        public bool Remove(ulong key)
        {
            if (key == EmptyKey || key == TombstoneKey) return false;
            var idx = Mix(key) & _mask;
            while (true)
            {
                var k = _keys[idx];
                if (k == key)
                {
                    _keys[idx] = TombstoneKey;
                    _values[idx] = 0;
                    _count--;
                    return true;
                }
                if (k == EmptyKey)
                    return false;
                idx = (idx + 1) & _mask;
            }
        }

        private void Rehash(int newCap)
        {
            var oldKeys = _keys;
            var oldVals = _values;
            _keys = new ulong[newCap];
            _values = new int[newCap];
            _mask = newCap - 1;
            _count = 0;
            _used = 0;
            for (var i = 0; i < oldKeys.Length; i++)
            {
                var k = oldKeys[i];
                if (k == EmptyKey || k == TombstoneKey) continue;
                var idx = Mix(k) & _mask;
                while (_keys[idx] != EmptyKey) idx = (idx + 1) & _mask;
                _keys[idx] = k;
                _values[idx] = oldVals[i];
                _count++;
                _used++;
            }
        }
    }

    public readonly record struct MemoryUsage(long EstimatedManagedBytes, long MappedBytes,
        long DeltaBytes, long FrnMapBytes, long PeakBuildBatchBytes, long? ProcessFootprintBytes, long WorkingSetBytes);

    // Sample on demand only. Delta and FRN storage are included in EstimatedManagedBytes.
    public MemoryUsage GetMemoryUsage()
    {
        var physical = MemoryDiagnostics.ReadPhysicalFootprint();
        _rw.EnterReadLock();
        try
        {
            var snap = _snapshot;
            return new((snap?.EstimatedBytes ?? 0) + FrnMapBytes, snap?.MappedBytes ?? 0, snap?.DeltaBytes ?? 0,
                FrnMapBytes, snap?.PeakBuildBatchBytes ?? 0, physical, Environment.WorkingSet);
        }
        finally { _rw.ExitReadLock(); }
    }

    public long FrnMapBytes => _frnMap?.EstimatedBytes ?? 0;
    public Snapshot? Current => Volatile.Read(ref _snapshot);

    public int Count
    {
        get
        {
            if (_disposed) return 0;
            _rw.EnterReadLock();
            try { return _snapshot?.LiveCount ?? 0; }
            finally { _rw.ExitReadLock(); }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _rw.EnterWriteLock();
        try
        {
            _snapshot?.DisposeMapped();
            _snapshot = null;
            _frnMap = null;
        }
        finally
        {
            _rw.ExitWriteLock();
        }
        // A reader may have passed the disposed check before acquiring the lock.
    }

    public void SetSnapshot(Snapshot snapshot)
    {
        _rw.EnterWriteLock();
        try
        {
            var previous = _snapshot;
            Volatile.Write(ref _snapshot, snapshot);
            _frnMap = null;
            if (!ReferenceEquals(previous, snapshot))
                previous?.DisposeMapped();
        }
        finally
        {
            _rw.ExitWriteLock();
        }
    }

    /// <summary>
    /// Immediately unloads the active snapshot and disposes any MemoryMappedFile handles.
    /// Returns true if a heap-backed snapshot (not read-only memory-mapped) was released.
    /// </summary>
    public bool UnloadSnapshot()
    {
        if (_disposed) return false;
        _rw.EnterWriteLock();
        try
        {
            var previous = _snapshot;
            if (previous == null) return false;
            var wasHeapBacked = !previous.IsMapped;
            previous.DisposeMapped();
            Volatile.Write(ref _snapshot, null);
            _frnMap = null;
            return wasHeapBacked;
        }
        finally
        {
            _rw.ExitWriteLock();
        }
    }

    /// <summary>Releases the transient FRN lookup dictionary when idle (rebuilt lazily on next USN mutation).</summary>
    public bool TrimFrnMap()
    {
        if (_disposed) return false;
        _rw.EnterWriteLock();
        try
        {
            if (_frnMap == null) return false;
            _frnMap = null;
            return true;
        }
        finally
        {
            _rw.ExitWriteLock();
        }
    }

    public readonly record struct DirectoryChild(
        string Name,
        bool IsDirectory,
        bool IsHidden,
        bool IsSymlink,
        long Size,
        long MtimeUtcTicks);

    /// <summary>
    /// Builds a compact index for the given root (used for cross-platform local folders / tests).
    /// On Windows NTFS Tier-2, callers MUST use TryBuildFromMftOnly or StreamingMftBuilder so HDDs are never parallel-walked.
    /// </summary>
    public static Snapshot Build(
        string rootPath,
        IndexConfiguration config,
        IPinyinInitials? pinyin = null,
        CancellationToken ct = default)
        => Build(rootPath, config, pinyin, includeHiddenFolders: true, canDescend: null, ct);

    public static Snapshot Build(
        string rootPath,
        IndexConfiguration config,
        IPinyinInitials? pinyin,
        bool includeHiddenFolders,
        Func<string, bool>? canDescend,
        CancellationToken ct = default,
        Action<long, string?>? onProgress = null, bool requireComplete = false)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        if (string.IsNullOrEmpty(normalizedRoot)) normalizedRoot = Path.GetPathRoot(rootPath) ?? "/";

#if WINDOWS
        if (OperatingSystem.IsWindows()
            && IsVolumeRoot(normalizedRoot)
            && TryBuildFromMftOnly(normalizedRoot, pinyin, ct) is { } mftSnap)
        {
            return mftSnap;
        }
#endif

        return BuildParallelWalk(normalizedRoot, config, pinyin, includeHiddenFolders, canDescend, ct, onProgress, requireComplete);
    }

#if WINDOWS
    /// <summary>
    /// Strictly MFT-only builder: returns null when volume read access is unavailable
    /// (never falls back to 8-thread HDD recursive walk).
    /// </summary>
    public static Snapshot? TryBuildFromMftOnly(
        string volumeRoot,
        IPinyinInitials? pinyin = null,
        CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(volumeRoot))
            return null;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(volumeRoot));
        if (!IsVolumeRoot(root))
            return null;

        var builder = new StreamingMftBuilder(root, pinyin);
        if (!Platforms.Windows.Native.WindowsNtfsIndexNative.TryStreamEnumerateMft(
                root,
                out var volumeSerial,
                out var journalId,
                out var nextUsn,
                (frn, parentFrn, attrs, utf16NameBytes) => builder.AddRawRecord(frn, parentFrn, attrs, utf16NameBytes),
                ct))
        {
            return null;
        }

        return builder.Finish(volumeSerial, journalId, (ulong)Math.Max(0, nextUsn), ct);
    }
#endif

    private static bool IsVolumeRoot(string path)
    {
        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root)
            && string.Equals(path.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Single-pass streaming builder that decodes raw UTF-16 record names directly into a single contiguous
    /// UTF-8 blob without allocating FoldedBlob, Sizes, MtimeTicks, or an intermediate List&lt;MftRecord&gt;.
    /// </summary>
    public sealed class StreamingMftBuilder
    {
        private readonly SnapshotBuilder _builder;
        private readonly Dictionary<ulong, int> _frnToIdx = new(65536);
        private readonly List<(int Idx, ulong ParentFrn)> _pendingParents = new(65536);
        private int _recordCount;

        public StreamingMftBuilder(string volumeRoot, IPinyinInitials? pinyin = null)
        {
            _builder = new SnapshotBuilder(
                volumeRoot,
                initialCapacity: 65536,
                trackMetadata: false,
                trackFrns: true,
                pinyin);
            _frnToIdx[NtfsRootFrn48] = 0;
        }

        public int RecordCount => _recordCount;

        public void AddRawRecord(ulong frn, ulong parentFrn, uint attrs, ReadOnlySpan<byte> utf16NameBytes)
        {
            if (utf16NameBytes.Length == 0 || (utf16NameBytes.Length & 1) != 0)
                return;
            var name = Encoding.Unicode.GetString(utf16NameBytes);
            AddRecord(frn, parentFrn, attrs, name);
        }

        public void AddRecord(ulong frn, ulong parentFrn, uint attrs, string name)
        {
            if (string.IsNullOrEmpty(name)) return;
            var frn48 = frn & FrnMask48;
            var parent48 = parentFrn & FrnMask48;
            var isDir = (attrs & (uint)FileAttributes.Directory) != 0;
            if (frn48 == NtfsRootFrn48 || isDir && ExcludedDirNames.Contains(name))
                return;

            var isHidden = (attrs & (uint)FileAttributes.Hidden) != 0 || name.StartsWith('.');
            var isSymlink = (attrs & (uint)FileAttributes.ReparsePoint) != 0;
            var idx = _builder.AddEntry(0, name, isDir, isHidden, isSymlink, size: 0, mtimeTicks: 0, frn48);
            if (isDir)
                _frnToIdx[frn48] = idx;
            _pendingParents.Add((idx, parent48));
            _recordCount++;
        }

        public Snapshot Finish(ulong volumeSerial, ulong journalId, ulong nextUsn, CancellationToken ct = default)
        {
            var deletedCount = 0;
            for (var i = 0; i < _pendingParents.Count; i++)
            {
                if ((i & 16383) == 0) ct.ThrowIfCancellationRequested();
                var (idx, pFrn) = _pendingParents[i];
                if (_frnToIdx.TryGetValue(pFrn, out var parentIdx))
                    _builder.SetParent(idx, (uint)parentIdx);
                else
                {
                    _builder.MarkDeleted(idx);
                    deletedCount++;
                }
            }

            _pendingParents.Clear();
            _pendingParents.TrimExcess();
            _frnToIdx.Clear();
            _frnToIdx.TrimExcess();

            deletedCount += _builder.PropagateHiddenAncestors(ct);
            return _builder.Finish(volumeSerial, journalId, nextUsn, deletedCount);
        }
    }

    private readonly record struct DiscoveredChild(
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
        bool includeHiddenFolders,
        Func<string, bool>? canDescend,
        CancellationToken ct,
        Action<long, string?>? onProgress, bool requireComplete)
    {
        var builder = new SnapshotBuilder(normalizedRoot, initialCapacity: 4096, trackMetadata: true, trackFrns: false, pinyin);
        if (!Directory.Exists(normalizedRoot))
            throw new DirectoryNotFoundException(normalizedRoot);

        var enumOptions = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
            BufferSize = 128 * 1024
        };

        var pending = new Stack<(uint Id, string Path)>();
        pending.Push((0, normalizedRoot));
        var parallelism = Math.Clamp(Environment.ProcessorCount, 1, 8);
        if (normalizedRoot.StartsWith(@"\\") || OperatingSystem.IsWindows() && IsVolumeRoot(normalizedRoot))
            parallelism = 1;
        long queuedBytes = 0, peakBatchBytes = 0;
        long lastReport = Environment.TickCount64;
        onProgress?.Invoke(0, normalizedRoot);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var group = new (uint Id, string Path)[Math.Min(256, pending.Count)];
            for (int i = 0; i < group.Length; i++) group[i] = pending.Pop();
            using var batches = new BlockingCollection<(string Path, List<DiscoveredChild> Rows, long Bytes)>(8);
            var produce = Task.Run(() =>
            {
                try
                {
                    Parallel.ForEach(group, new ParallelOptions
                    {
                        MaxDegreeOfParallelism = parallelism,
                        CancellationToken = stop.Token
                    }, item => EnumerateSingleDir(item.Id, item.Path, enumOptions, stop.Token,
                        (rows, nameChars) =>
                        {
                            var bytes = rows.Capacity * (long)Unsafe.SizeOf<DiscoveredChild>() + rows.Count * 24L + nameChars * 2L;
                            var outstanding = Interlocked.Add(ref queuedBytes, bytes);
                            batches.Add((item.Path, rows, bytes), stop.Token);
                            long previous;
                            while ((previous = Volatile.Read(ref peakBatchBytes)) < outstanding &&
                                   Interlocked.CompareExchange(ref peakBatchBytes, outstanding, previous) != previous) { }
                        }, requireComplete || item.Id == 0));
                }
                finally { batches.CompleteAdding(); }
            });
            try
            {
                foreach (var (path, rows, bytes) in batches.GetConsumingEnumerable(ct))
                {
                    AppendLevelChildren(rows, normalizedRoot, path, builder, pending, config, includeHiddenFolders, canDescend);
                    Interlocked.Add(ref queuedBytes, -bytes);
                    if (onProgress != null && Environment.TickCount64 - lastReport >= 120)
                    {
                        lastReport = Environment.TickCount64;
                        onProgress(builder.Count, path);
                    }
                }
            }
            finally
            {
                if (!batches.IsCompleted) stop.Cancel();
                produce.GetAwaiter().GetResult();
            }
        }
        onProgress?.Invoke(builder.Count, normalizedRoot);
        var snapshot = builder.Finish(0, 0, 0, 0);
        snapshot.PeakBuildBatchBytes = peakBatchBytes;
        snapshot.IncludesHiddenFolders = includeHiddenFolders;
        return snapshot;
    }

    private static void AppendLevelChildren(
        List<DiscoveredChild> children,
        string normalizedRoot,
        string parentPath,
        SnapshotBuilder builder,
        Stack<(uint DirIndex, string DirPath)> nextLevel,
        IndexConfiguration config,
        bool includeHiddenFolders,
        Func<string, bool>? canDescend)
    {
        for (var i = 0; i < children.Count; i++)
        {
            var c = children[i];
            var idx = builder.AddEntry(c.ParentIndex, c.Name, c.IsDirectory, c.IsHidden, c.IsSymlink, c.Size, c.MtimeUtcTicks, frn: 0);
            if (c.IsDirectory && !c.IsSymlink)
            {
                var childPath = Path.Combine(parentPath, c.Name);
                if (MxiIndexPolicy.CanDescend(normalizedRoot, childPath, c.Name, c.IsHidden, includeHiddenFolders, config, canDescend))
                    nextLevel.Push(((uint)idx, childPath));
            }
        }
    }

    private static void EnumerateSingleDir(
        uint parentIndex,
        string dirPath,
        EnumerationOptions options,
        CancellationToken ct, Action<List<DiscoveredChild>, int> emit, bool requireComplete)
    {
        var list = new List<DiscoveredChild>(32);
        int nameChars = 0;
        try
        {
            var enumerable = new System.IO.Enumeration.FileSystemEnumerable<DiscoveredChild?>(
                dirPath,
                (ref System.IO.Enumeration.FileSystemEntry e) =>
                {
                    var name = e.FileName.ToString();
                    if (MxiIndexPolicy.IsIndexArtifact(name))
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
                if (!item.HasValue) continue;
                list.Add(item.Value);
                nameChars += item.Value.Name.Length;
                if (list.Count == 512)
                {
                    ct.ThrowIfCancellationRequested();
                    emit(list, nameChars);
                    nameChars = 0;
                    list = new(512);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (!requireComplete && ex is IOException or UnauthorizedAccessException) { return; }
        if (list.Count > 0) emit(list, nameChars);
    }

    private sealed class SnapshotBuilder
    {
        private readonly string _rootPath;
        private readonly bool _trackMetadata;
        private readonly bool _trackFrns;
        private readonly IPinyinInitials? _pinyin;
        private uint[] _parentIndices;
        private uint[] _nameOffsets;
        private ushort[] _nameLengths;
        private byte[] _flags;
        private ushort[] _extIds;
        private long[]? _sizes;
        private long[]? _mtimes;
        private ulong[]? _frns;
        private byte[] _nameBlob;
        private int _nameBlobLen;
        private int _count;

        private readonly Dictionary<string, ushort> _extMap = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _extList = [string.Empty];
        private readonly KeyTable _nonAsciiFolded = new();
        private readonly KeyTable _pinyinMap = new();

        public SnapshotBuilder(string rootPath, int initialCapacity, bool trackMetadata, bool trackFrns, IPinyinInitials? pinyin)
        {
            _rootPath = rootPath;
            _trackMetadata = trackMetadata;
            _trackFrns = trackFrns;
            _pinyin = pinyin;
            var cap = Math.Max(64, initialCapacity);
            _parentIndices = new uint[cap];
            _nameOffsets = new uint[cap];
            _nameLengths = new ushort[cap];
            _flags = new byte[cap];
            _extIds = new ushort[cap];
            if (trackFrns)
                _frns = new ulong[cap];
            if (trackMetadata)
            {
                _sizes = new long[cap];
                _mtimes = new long[cap];
            }
            _nameBlob = new byte[Math.Min(cap, 1_000_000) * 20L is var initBlob && initBlob > int.MaxValue ? 16 * 1024 * 1024 : (int)initBlob];
            _extMap[string.Empty] = 0;

            _parentIndices[0] = RootParent;
            _flags[0] = FlagDirectory;
            if (trackFrns)
                _frns![0] = NtfsRootFrn48;
            _count = 1;
        }

        public int Count => _count;

        public void SetParent(int index, uint parentIndex) => _parentIndices[index] = parentIndex;
        public void MarkDeleted(int index) => _flags[index] |= FlagDeleted;

        public int PropagateHiddenAncestors(CancellationToken ct)
        {
            var state = new byte[_count];
            state[0] = 2;
            var chain = new Stack<int>();
            int deleted = 0;
            for (int i = 1; i < _count; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                int cur = i;
                while (state[cur] == 0)
                {
                    state[cur] = 1;
                    chain.Push(cur);
                    cur = checked((int)_parentIndices[cur]);
                }
                if (state[cur] == 1) throw new InvalidDataException("Cyclic MFT parent");
                while (chain.TryPop(out var child))
                {
                    var parentFlags = _flags[_parentIndices[child]];
                    if ((parentFlags & FlagDeleted) != 0 && (_flags[child] & FlagDeleted) == 0)
                    {
                        _flags[child] |= FlagDeleted;
                        deleted++;
                    }
                    if ((parentFlags & (FlagHidden | FlagHiddenAncestor)) != 0)
                        _flags[child] |= FlagHiddenAncestor;
                    state[child] = 2;
                }
            }
            return deleted;
        }

        public void CopyExtensions(string[] extensions)
        {
            _extList.Clear();
            _extMap.Clear();
            for (var i = 0; i < extensions.Length; i++)
            {
                var ext = extensions[i];
                _extList.Add(ext);
                _extMap[ext] = (ushort)i;
            }
        }

        public int AddCompactedEntry(
            uint parentIndex,
            ReadOnlySpan<byte> nameBytes,
            byte rawFlags,
            ushort extId,
            long size,
            long mtimeTicks,
            ulong frn,
            ReadOnlySpan<byte> foldedBytes,
            ReadOnlySpan<byte> pinyinBytes)
        {
            if (_count == _parentIndices.Length)
                GrowEntries();

            var idx = _count++;
            _parentIndices[idx] = parentIndex;
            if (_trackFrns)
                _frns![idx] = frn;
            if (_trackMetadata)
            {
                _sizes![idx] = size;
                _mtimes![idx] = mtimeTicks;
            }

            var flags = (byte)(rawFlags & ~(FlagDeleted | FlagHiddenAncestor));
            _flags[idx] = flags;
            _extIds[idx] = extId < _extList.Count ? extId : (ushort)0;

            if (nameBytes.Length > ushort.MaxValue)
                throw new InvalidDataException("Filename exceeds maximum indexed UTF-8 byte length.");
            EnsureBlobCapacity(ref _nameBlob, checked(_nameBlobLen + nameBytes.Length));
            nameBytes.CopyTo(_nameBlob.AsSpan(_nameBlobLen));
            _nameOffsets[idx] = (uint)_nameBlobLen;
            _nameLengths[idx] = (ushort)nameBytes.Length;
            _nameBlobLen = checked(_nameBlobLen + nameBytes.Length);

            if ((flags & FlagNonAscii) != 0)
            {
                _nonAsciiFolded.AddBytes(idx, foldedBytes);
                _pinyinMap.AddBytes(idx, pinyinBytes);
            }

            return idx;
        }

        public int AddEntry(
            uint parentIndex,
            string name,
            bool isDir,
            bool isHidden,
            bool isSymlink,
            long size,
            long mtimeTicks,
            ulong frn,
            string? existingPinyin = null)
        {
            if (_count == _parentIndices.Length)
                GrowEntries();

            var idx = _count++;
            _parentIndices[idx] = parentIndex;
            if (_trackFrns)
                _frns![idx] = frn;
            if (_trackMetadata)
            {
                _sizes![idx] = size;
                _mtimes![idx] = mtimeTicks;
            }

            var isAscii = Ascii.IsValid(name);
            byte flags = 0;
            if (isDir) flags |= FlagDirectory;
            if (isHidden) flags |= FlagHidden;
            if (isSymlink) flags |= FlagSymlink;
            if (SystemNames.Contains(name)) flags |= FlagSystemFile;
            if (parentIndex < (uint)_count && ((_flags[parentIndex] & (FlagHidden | FlagHiddenAncestor)) != 0))
                flags |= FlagHiddenAncestor;
            if (!isAscii) flags |= FlagNonAscii;
            _flags[idx] = flags;

            ushort extId = 0;
            if (!isDir)
            {
                var dot = name.LastIndexOf('.');
                if (dot > 0 && dot < name.Length - 1 && name.Length - dot <= 32)
                {
                    var ext = name[dot..];
                    if (!_extMap.TryGetValue(ext, out extId) && _extList.Count < ushort.MaxValue)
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
            _extIds[idx] = extId;

            var maxNameBytes = Encoding.UTF8.GetMaxByteCount(name.Length);
            EnsureBlobCapacity(ref _nameBlob, checked(_nameBlobLen + maxNameBytes));
            var nBytes = Encoding.UTF8.GetBytes(name, _nameBlob.AsSpan(_nameBlobLen));
            if (nBytes > ushort.MaxValue)
                throw new InvalidDataException("Filename exceeds maximum indexed UTF-8 byte length.");
            _nameOffsets[idx] = (uint)_nameBlobLen;
            _nameLengths[idx] = (ushort)nBytes;
            _nameBlobLen = checked(_nameBlobLen + nBytes);

            if (!isAscii)
            {
                _nonAsciiFolded.Add(idx, SearchQuery.Fold(name));
                var py = existingPinyin ?? _pinyin?.GetInitials(name);
                if (!string.IsNullOrEmpty(py)) _pinyinMap.Add(idx, SearchQuery.Fold(py));
            }

            return idx;
        }

        public Snapshot Finish(ulong volumeSerial, ulong journalId, ulong checkpoint, int deletedCount)
        {
            var entrySlack = Math.Clamp(_count / 64, 1024, 16384);
            var targetEntries = _count + entrySlack;
            if (_parentIndices.Length > targetEntries + Math.Max(16384, _count / 10))
            {
                Array.Resize(ref _parentIndices, targetEntries);
                Array.Resize(ref _nameOffsets, targetEntries);
                Array.Resize(ref _nameLengths, targetEntries);
                Array.Resize(ref _flags, targetEntries);
                Array.Resize(ref _extIds, targetEntries);
                if (_trackFrns)
                    Array.Resize(ref _frns, targetEntries);
                if (_trackMetadata)
                {
                    Array.Resize(ref _sizes, targetEntries);
                    Array.Resize(ref _mtimes, targetEntries);
                }
            }

            var blobSlack = Math.Clamp(_nameBlobLen / 64, 32 * 1024, 1024 * 1024);
            var targetBlob = _nameBlobLen + blobSlack;
            if (_nameBlob.Length > targetBlob + Math.Max(1024 * 1024, _nameBlobLen / 10))
                Array.Resize(ref _nameBlob, targetBlob);

            return new Snapshot
            {
                RootPath = _rootPath,
                VolumeSerial = volumeSerial,
                JournalId = journalId,
                Checkpoint = checkpoint,
                Count = _count,
                BaseCount = _count,
                DeletedCount = Math.Clamp(deletedCount, 0, Math.Max(0, _count - 1)),
                HasMetadata = _trackMetadata,
                HasFrns = _trackFrns,
                ParentIndices = _parentIndices,
                NameOffsets = _nameOffsets,
                NameLengths = _nameLengths,
                Flags = _flags,
                ExtIds = _extIds,
                Sizes = _sizes,
                MtimeTicks = _mtimes,
                Frns = _frns,
                NameBlob = _nameBlob,
                NameBlobLength = _nameBlobLen,
                Extensions = _extList.ToArray(),
                NonAsciiFolded = _nonAsciiFolded,
                PinyinInitials = _pinyinMap,
                ExtMap = _extMap
            };
        }

        private void GrowEntries()
        {
            var cur = _parentIndices.Length;
            var step = cur < 262_144 ? cur : Math.Clamp(cur / 4, 65_536, 524_288);
            var next = cur + step;
            Array.Resize(ref _parentIndices, next);
            Array.Resize(ref _nameOffsets, next);
            Array.Resize(ref _nameLengths, next);
            Array.Resize(ref _flags, next);
            Array.Resize(ref _extIds, next);
            if (_trackFrns)
                Array.Resize(ref _frns, next);
            if (_trackMetadata)
            {
                Array.Resize(ref _sizes, next);
                Array.Resize(ref _mtimes, next);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void EnsureBlobCapacity(ref byte[] blob, int needed)
        {
            if (needed <= blob.Length) return;
            var cur = blob.Length;
            var step = cur < 8 * 1024 * 1024 ? cur : Math.Clamp(cur / 4, 1024 * 1024, 16 * 1024 * 1024);
            var grown = (int)Math.Min(int.MaxValue, (long)cur + step);
            var next = Math.Max(needed, grown);
            Array.Resize(ref blob, next);
        }
    }
}
