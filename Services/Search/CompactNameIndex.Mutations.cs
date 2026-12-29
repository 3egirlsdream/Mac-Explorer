using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.Shared;

namespace MacExplorer.Services.Search;

public sealed partial class CompactNameIndex
{
    public IReadOnlyList<string> ApplyUsnChanges(
        IReadOnlyList<NtfsIndexProtocol.UsnChangeRecord> changes,
        ulong newNextUsn,
        IPinyinInitials? pinyin = null)
        => ApplyUsnChanges(changes, newNextUsn, pinyin, out _);

    /// <summary>
    /// Applies incremental NTFS USN change records IN PLACE (zero full-index cloning) and returns affected
    /// parent directory paths. On memory-mapped snapshots, mutations are written to a lightweight delta overlay.
    /// Sets <paramref name="indexMutated"/> only when index entries were added, deleted, or renamed.
    /// </summary>
    public IReadOnlyList<string> ApplyUsnChanges(
        IReadOnlyList<NtfsIndexProtocol.UsnChangeRecord> changes,
        ulong newNextUsn,
        IPinyinInitials? pinyin,
        out bool indexMutated)
    {
        indexMutated = false;
        if (_disposed) return [];

        HashSet<string>? changedDirs = null;
        _rw.EnterWriteLock();
        try
        {
            var snap = _snapshot;
            if (snap == null || !snap.HasFrns) return [];

            // Zero-allocation fast path when no records arrived.
            if (changes.Count == 0)
            {
                if (newNextUsn > snap.Checkpoint)
                    snap.Checkpoint = newNextUsn;
                return [];
            }

            // Option B: when the mapped snapshot carries a sorted FRN lookup table, replay USN deltas
            // via O(log N) binary search over the read-only mmap + tiny session FrnOverlay (zero 50 MB FrnMap).
            var useSortedMmapLookup = snap.HasSortedFrnIndex;
            CompactFrnMap? frnMap = useSortedMmapLookup ? null : (_frnMap ??= BuildFrnMap(snap));
            EnsureExtMap(snap);

            List<int>? removed = null;
            List<int>? renamed = null;
            var invalidateAllScopes = false;
            for (var i = 0; i < changes.Count; i++)
            {
                var rec = changes[i];
                var frn48 = rec.Frn & FrnMask48;
                var parent48 = rec.ParentFrn & FrnMask48;
                var isDir = (rec.Attributes & (uint)FileAttributes.Directory) != 0;
                var reason = rec.Reason;
                if (frn48 == NtfsRootFrn48) continue;

                if (parent48 == NtfsRootFrn48)
                    (changedDirs ??= new(StringComparer.OrdinalIgnoreCase)).Add(snap.RootPath);
                else if (TryResolveFrn(snap, frnMap, parent48, out var pIdx) && (snap.GetFlag(pIdx) & FlagDeleted) == 0)
                    (changedDirs ??= new(StringComparer.OrdinalIgnoreCase)).Add(snap.ReconstructPath(pIdx));

                if ((reason & NtfsIndexProtocol.ReasonFileDelete) != 0)
                {
                    if (TryResolveFrn(snap, frnMap, frn48, out var delIdx) && (snap.GetFlag(delIdx) & FlagDeleted) == 0)
                    {
                        if (!TryResolveFrn(snap, frnMap, parent48, out _))
                            invalidateAllScopes = true;
                        MarkEntryDeleted(snap, delIdx, frnMap, useSortedMmapLookup);
                        if (isDir) (removed ??= []).Add(delIdx);
                        indexMutated = true;
                    }
                    continue;
                }

                // OLD_NAME is only a notification. The existing FRN remains valid
                // until NEW_NAME arrives, including across replay batches and reloads.
                if ((reason & (NtfsIndexProtocol.ReasonFileCreate | NtfsIndexProtocol.ReasonRenamedNewName)) != 0)
                {
                    var exists = TryResolveFrn(snap, frnMap, frn48, out var existingIdx);
                    var knownParent = TryResolveFrn(snap, frnMap, parent48, out var parentIdx) &&
                        (snap.GetFlag(parentIdx) & (FlagDeleted | FlagDirectory)) == FlagDirectory;
                    var excluded = !knownParent || isDir && ExcludedDirNames.Contains(rec.Name);
                    if (excluded && !exists) continue;
                    if (!knownParent)
                    {
                        // Keep the graph rooted while the actual parent is outside the index.
                        // The next NEW_NAME record supplies the real parent on return.
                        parentIdx = 0;
                        invalidateAllScopes = true;
                    }

                    var isHidden = (rec.Attributes & (uint)FileAttributes.Hidden) != 0 || rec.Name.StartsWith('.');
                    var isSymlink = (rec.Attributes & (uint)FileAttributes.ReparsePoint) != 0;
                    if (exists)
                    {
                        var oldParent = snap.GetParentIndex(existingIdx);
                        if (oldParent != (uint)parentIdx)
                            (changedDirs ??= new(StringComparer.OrdinalIgnoreCase)).Add(snap.ReconstructPath((int)oldParent));
                        if (isDir)
                        {
                            for (int p = parentIdx; p != 0; p = (int)snap.GetParentIndex(p))
                                if (p == existingIdx) throw new InvalidDataException("Invalid USN move");
                        }
                        byte flags = isDir ? FlagDirectory : (byte)0;
                        if (isHidden) flags |= FlagHidden;
                        if (isSymlink) flags |= FlagSymlink;
                        if (excluded || (snap.GetFlag(parentIdx) & FlagExcluded) != 0) flags |= FlagExcluded;
                        if (SystemNames.Contains(rec.Name)) flags |= FlagSystemFile;
                        if ((snap.GetFlag(parentIdx) & (FlagHidden | FlagHiddenAncestor)) != 0) flags |= FlagHiddenAncestor;
                        if (!Ascii.IsValid(rec.Name)) flags |= FlagNonAscii;
                        (snap.Replacements ??= [])[existingIdx] = ((uint)parentIdx, flags,
                            InternExtension(snap, rec.Name, isDir), Encoding.UTF8.GetBytes(rec.Name));
                        (snap.FlagOverrides ??= [])[existingIdx] = flags;
                        snap.NonAsciiFolded.Replace(existingIdx, (flags & FlagNonAscii) == 0 ? "" : SearchQuery.Fold(rec.Name));
                        snap.PinyinInitials.Replace(existingIdx, (flags & FlagNonAscii) == 0 ? "" : SearchQuery.Fold(pinyin?.GetInitials(rec.Name) ?? ""));
                        if (isDir) (renamed ??= []).Add(existingIdx);
                        indexMutated = true;
                        continue;
                    }
                    var newIdx = AppendEntryInPlace(snap, (uint)parentIdx, rec.Name, isDir, isHidden, isSymlink, frn48, pinyin);
                    if (useSortedMmapLookup)
                        (snap.FrnOverlay ??= [])[frn48] = newIdx;
                    else
                        frnMap!.Set(frn48, newIdx);
                    indexMutated = true;
                }
            }

            if (removed != null) VisitDescendants(snap, removed, frnMap, delete: true, trackFrnOverlay: useSortedMmapLookup);
            if (renamed != null) VisitDescendants(snap, renamed, frnMap, delete: false, trackFrnOverlay: useSortedMmapLookup);
            if (indexMutated)
                InvalidateScopes(snap, changedDirs, invalidateAllScopes || removed != null || renamed != null);
            if (newNextUsn > snap.Checkpoint)
                snap.Checkpoint = newNextUsn;

            if (indexMutated && snap.Count > 50_000 && snap.TombstoneRatio > 0.15)
            {
                var compacted = CompactSnapshot(snap);
                Volatile.Write(ref _snapshot, compacted);
                _frnMap?.Dispose();
                _frnMap = null;
                if (!ReferenceEquals(snap, compacted))
                    snap.DisposeMapped();
            }
        }
        finally
        {
            _rw.ExitWriteLock();
        }

        return changedDirs == null || changedDirs.Count == 0 ? [] : [.. changedDirs];
    }

    public bool HasDirectory(string directoryPath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(directoryPath))
            return false;
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        _rw.EnterReadLock();
        try
        {
            return _snapshot != null && FindDirectoryIndex(_snapshot, normalized) >= 0;
        }
        finally
        {
            _rw.ExitReadLock();
        }
    }

    /// <summary>
    /// Incrementally reconciles the direct children of one directory (used by macOS FSEvents and
    /// Windows non-NTFS FileSystemWatcher). Mutates in place (or into the lightweight delta overlay
    /// when backed by a read-only MemoryMappedFile) with zero full-index cloning.
    /// </summary>
    public bool ApplyDirectoryRefresh(
        string directoryPath,
        IReadOnlyList<DirectoryChild> children,
        ulong newCheckpoint,
        IPinyinInitials? pinyin,
        out bool indexMutated, List<string>? addedDirectories = null)
    {
        indexMutated = false;
        if (_disposed || string.IsNullOrWhiteSpace(directoryPath))
            return false;

        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        _rw.EnterWriteLock();
        try
        {
            var snap = _snapshot;
            if (snap == null) return false;

            var dirIdx = FindDirectoryIndex(snap, normalized);
            if (dirIdx < 0) return false;

            List<int>? removed = null;
            var structureChanged = false;
            EnsureExtMap(snap);
            var existingByName = new Dictionary<string, int>(PlatformPath.Comparer);
            var count = snap.Count;
            for (var i = 1; i < count; i++)
            {
                if ((snap.GetFlag(i) & FlagDeleted) != 0 || snap.GetParentIndex(i) != (uint)dirIdx) continue;
                existingByName[snap.GetName(i)] = i;
            }

            for (var c = 0; c < children.Count; c++)
            {
                var child = children[c];
                if (string.IsNullOrEmpty(child.Name)) continue;

                if (existingByName.Remove(child.Name, out var existingIdx))
                {
                    var oldFlags = snap.GetFlag(existingIdx);
                    var wasDir = (oldFlags & FlagDirectory) != 0;
                    var wasHidden = (oldFlags & FlagHidden) != 0;
                    var wasSymlink = (oldFlags & FlagSymlink) != 0;
                    if (wasDir == child.IsDirectory && wasHidden == child.IsHidden && wasSymlink == child.IsSymlink
                        && Utf8Equals(snap.GetNameBytes(existingIdx), child.Name, StringComparison.Ordinal))
                    {
                        if (snap.HasMetadata)
                        {
                            var oldSize = snap.GetSize(existingIdx);
                            var oldMtime = snap.GetMtimeTicks(existingIdx);
                            if (oldSize != child.Size || oldMtime != child.MtimeUtcTicks)
                            {
                                SetEntryMetadata(snap, existingIdx, child.Size, child.MtimeUtcTicks);
                                indexMutated = true;
                            }
                        }
                        continue;
                    }

                    MarkEntryDeletedWithoutFrnMap(snap, existingIdx);
                    if (wasDir)
                        (removed ??= []).Add(existingIdx);
                    _frnMap?.Dispose();
                    _frnMap = null;
                    structureChanged = true;
                    indexMutated = true;
                }

                if (child.IsDirectory && !child.IsSymlink) addedDirectories?.Add(child.Name);
                var newIdx = AppendEntryInPlace(
                    snap,
                    (uint)dirIdx,
                    child.Name,
                    child.IsDirectory,
                    child.IsHidden,
                    child.IsSymlink,
                    frn: 0,
                    pinyin);
                if (snap.HasMetadata)
                    SetEntryMetadata(snap, newIdx, child.Size, child.MtimeUtcTicks);
                structureChanged = true;
                indexMutated = true;
            }

            if (existingByName.Count > 0)
            {
                foreach (var staleIdx in existingByName.Values)
                {
                    var wasDir = (snap.GetFlag(staleIdx) & FlagDirectory) != 0;
                    MarkEntryDeletedWithoutFrnMap(snap, staleIdx);
                    if (wasDir)
                        (removed ??= []).Add(staleIdx);
                }
                _frnMap?.Dispose();
                _frnMap = null;
                structureChanged = true;
                indexMutated = true;
            }

            if (removed != null) VisitDescendants(snap, removed, null, delete: true);
            if (structureChanged)
                InvalidateScopes(snap, removed != null ? null : [normalized], invalidateAll: removed != null);
            if (newCheckpoint > snap.Checkpoint)
                snap.Checkpoint = newCheckpoint;

            if (indexMutated && snap.Count > 50_000 && snap.TombstoneRatio > 0.15)
            {
                var compacted = CompactSnapshot(snap);
                Volatile.Write(ref _snapshot, compacted);
                _frnMap?.Dispose();
                _frnMap = null;
                if (!ReferenceEquals(snap, compacted))
                    snap.DisposeMapped();
            }
            return true;
        }
        finally
        {
            _rw.ExitWriteLock();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetEntryMetadata(Snapshot snap, int index, long size, long mtimeTicks)
    {
        if (snap.IsMapped)
        {
            var delta = snap.EnsureDelta();
            if (index < snap.BaseCount)
            {
                (delta.MetadataOverrides ??= [])[index] = (size, mtimeTicks);
            }
            else
            {
                var dIdx = index - snap.BaseCount;
                delta.Sizes![dIdx] = size;
                delta.MtimeTicks![dIdx] = mtimeTicks;
            }
            return;
        }
        snap.Sizes![index] = size;
        snap.MtimeTicks![index] = mtimeTicks;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryResolveFrn(Snapshot snap, CompactFrnMap? frnMap, ulong frn48, out int index)
    {
        if (frn48 == NtfsRootFrn48)
        {
            index = 0;
            return true;
        }
        if (frnMap != null)
            return frnMap.TryGetValue(frn48, out index);
        if (snap.FrnOverlay != null && snap.FrnOverlay.TryGetValue(frn48, out var ov))
        {
            if (ov < 0)
            {
                index = 0;
                return false;
            }
            index = ov;
            return true;
        }
        if (snap.Mapped is { HasSortedFrnIndex: true } mapped
            && mapped.TryFindSortedFrn(frn48, out var baseRow)
            && (snap.GetFlag(baseRow) & FlagDeleted) == 0)
        {
            index = baseRow;
            return true;
        }
        index = 0;
        return false;
    }

    private static void MarkEntryDeletedWithoutFrnMap(Snapshot snap, int index)
        => MarkEntryDeleted(snap, index, null, trackFrnOverlay: false);

    private static void MarkEntryDeleted(Snapshot snap, int index, CompactFrnMap? map, bool trackFrnOverlay = false)
    {
        var flags = snap.GetFlag(index);
        if ((flags & FlagDeleted) != 0) return;
        if (snap.FlagOverrides != null && snap.FlagOverrides.ContainsKey(index))
            snap.FlagOverrides[index] = (byte)(flags | FlagDeleted);
        else if (!snap.IsMapped) snap.Flags[index] |= FlagDeleted;
        else if (index < snap.BaseCount) snap.EnsureDelta().DeletedBase.Add(index);
        else snap.EnsureDelta().Flags[index - snap.BaseCount] |= FlagDeleted;
        snap.DeletedCount++;
        if (snap.HasFrns)
        {
            var frn = snap.GetFrn(index);
            if (frn != 0)
            {
                if (map != null && map.TryGetValue(frn, out var id) && id == index)
                    map.Remove(frn);
                else if (trackFrnOverlay)
                    (snap.FrnOverlay ??= [])[frn] = -1;
            }
        }
    }

    private static void VisitDescendants(Snapshot snap, List<int> roots, CompactFrnMap? map, bool delete, bool trackFrnOverlay = false)
    {
        int n = snap.Count;
        using var first = new NativeBuffer<int>(n, zeroed: true);
        using var next = new NativeBuffer<int>(n, zeroed: false);
        for (int i = 1; i < n; i++)
        {
            var parent = snap.GetParentIndex(i);
            if (parent >= n) continue;
            next[i] = first[(int)parent];
            first[(int)parent] = i;
        }
        for (int k = 0; k < roots.Count; k++)
        {
            int parent = roots[k];
            var parentFlags = snap.GetFlag(parent);
            var hidden = (parentFlags & (FlagHidden | FlagHiddenAncestor)) != 0;
            var excluded = (parentFlags & FlagExcluded) != 0;
            for (int i = first[parent]; i != 0; i = next[i])
            {
                var flags = snap.GetFlag(i);
                if ((flags & FlagDeleted) != 0) continue;
                if (delete) MarkEntryDeleted(snap, i, map, trackFrnOverlay);
                else
                {
                    var updated = flags & ~(FlagHiddenAncestor | FlagExcluded);
                    if (hidden) updated |= FlagHiddenAncestor;
                    if (excluded || (flags & (FlagExcluded | FlagDirectory)) == (FlagExcluded | FlagDirectory)
                        && ExcludedDirNames.Contains(snap.GetName(i)))
                        updated |= FlagExcluded;
                    if (updated != flags) (snap.FlagOverrides ??= [])[i] = (byte)updated;
                }
                if ((flags & FlagDirectory) != 0) roots.Add(i);
            }
        }
    }

    private static void EnsureExtMap(Snapshot snap)
    {
        if (snap.ExtMap != null) return;
        var map = new Dictionary<string, ushort>(snap.Extensions.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < snap.Extensions.Length; i++)
            map[snap.Extensions[i]] = (ushort)i;
        snap.ExtMap = map;
    }

    private static ushort InternExtension(Snapshot snap, string name, bool isDir)
    {
        if (isDir) return 0;
        var dot = name.LastIndexOf('.');
        if (dot <= 0 || dot >= name.Length - 1 || name.Length - dot > 32)
            return 0;

        var ext = name[dot..];
        if (snap.ExtMap!.TryGetValue(ext, out var extId) || snap.Extensions.Length >= ushort.MaxValue)
            return extId;

        var lowered = ext.ToLowerInvariant();
        if (snap.ExtMap.TryGetValue(lowered, out extId))
            return extId;

        extId = (ushort)snap.Extensions.Length;
        var nextExts = new string[snap.Extensions.Length + 1];
        Array.Copy(snap.Extensions, nextExts, snap.Extensions.Length);
        nextExts[extId] = lowered;
        snap.Extensions = nextExts;
        snap.ExtMap[lowered] = extId;
        return extId;
    }

    private static int AppendEntryInPlace(
        Snapshot snap,
        uint parentIndex,
        string name,
        bool isDir,
        bool isHidden,
        bool isSymlink,
        ulong frn,
        IPinyinInitials? pinyin)
    {
        byte flags = 0;
        if (isDir) flags |= FlagDirectory;
        if (isHidden) flags |= FlagHidden;
        if (isSymlink) flags |= FlagSymlink;
        if (SystemNames.Contains(name)) flags |= FlagSystemFile;
        if (parentIndex < (uint)snap.Count)
        {
            var parentFlags = snap.GetFlag((int)parentIndex);
            if ((parentFlags & (FlagHidden | FlagHiddenAncestor)) != 0) flags |= FlagHiddenAncestor;
            if ((parentFlags & FlagExcluded) != 0) flags |= FlagExcluded;
        }

        var isAscii = Ascii.IsValid(name);
        if (!isAscii) flags |= FlagNonAscii;
        var extId = InternExtension(snap, name, isDir);

        int idx;
        if (snap.IsMapped)
        {
            var delta = snap.EnsureDelta();
            idx = snap.Count++;
            delta.ParentIndices.Add(parentIndex);
            delta.Flags.Add(flags);
            delta.ExtIds.Add(extId);
            delta.Frns?.Add(frn);
            delta.Sizes?.Add(0);
            delta.MtimeTicks?.Add(0);

            var maxNameBytes = Encoding.UTF8.GetMaxByteCount(name.Length);
            var neededBlob = checked(delta.NameBlobLength + maxNameBytes);
            if (neededBlob > delta.NameBlob.Length)
            {
                var step = Math.Clamp(delta.NameBlob.Length / 2, 4096, 256 * 1024);
                var grown = (int)Math.Min(int.MaxValue, (long)delta.NameBlob.Length + step);
                var nextLen = Math.Max(neededBlob, grown);
                Array.Resize(ref delta.NameBlob, nextLen);
            }
            var nBytes = Encoding.UTF8.GetBytes(name, delta.NameBlob.AsSpan(delta.NameBlobLength));
            if (nBytes > ushort.MaxValue)
                throw new InvalidDataException("Filename exceeds maximum indexed UTF-8 byte length.");
            delta.NameOffsets.Add((uint)delta.NameBlobLength);
            delta.NameLengths.Add((ushort)nBytes);
            delta.NameBlobLength = checked(delta.NameBlobLength + nBytes);
        }
        else
        {
            if (snap.Count == snap.ParentIndices.Length)
                GrowSnapshotArraysIncremental(snap);

            idx = snap.Count++;
            snap.ParentIndices[idx] = parentIndex;
            if (snap.HasFrns)
                snap.Frns![idx] = frn;
            if (snap.HasMetadata)
            {
                snap.Sizes![idx] = 0;
                snap.MtimeTicks![idx] = 0;
            }
            snap.Flags[idx] = flags;
            snap.ExtIds[idx] = extId;

            var maxNameBytes = Encoding.UTF8.GetMaxByteCount(name.Length);
            var neededBlob = checked(snap.NameBlobLength + maxNameBytes);
            if (neededBlob > snap.NameBlob.Length)
            {
                var step = Math.Clamp(snap.NameBlob.Length / 16, 64 * 1024, 2 * 1024 * 1024);
                var grown = (int)Math.Min(int.MaxValue, (long)snap.NameBlob.Length + step);
                var nextLen = Math.Max(neededBlob, grown);
                var nextBlob = snap.NameBlob;
                Array.Resize(ref nextBlob, nextLen);
                snap.NameBlob = nextBlob;
            }

            var nBytes = Encoding.UTF8.GetBytes(name, snap.NameBlob.AsSpan(snap.NameBlobLength));
            if (nBytes > ushort.MaxValue)
                throw new InvalidDataException("Filename exceeds maximum indexed UTF-8 byte length.");
            snap.NameOffsets[idx] = (uint)snap.NameBlobLength;
            snap.NameLengths[idx] = (ushort)nBytes;
            snap.NameBlobLength = checked(snap.NameBlobLength + nBytes);
        }

        if (!isAscii)
        {
            snap.NonAsciiFolded.Replace(idx, SearchQuery.Fold(name));
            var py = pinyin?.GetInitials(name);
            if (!string.IsNullOrEmpty(py)) snap.PinyinInitials.Replace(idx, SearchQuery.Fold(py));
        }

        return idx;
    }

    private static void GrowSnapshotArraysIncremental(Snapshot snap)
    {
        var cur = snap.ParentIndices.Length;
        var step = Math.Clamp(cur / 16, 4096, 65536);
        var next = cur + step;

        var parentIndices = snap.ParentIndices; Array.Resize(ref parentIndices, next); snap.ParentIndices = parentIndices;
        var nameOffsets = snap.NameOffsets; Array.Resize(ref nameOffsets, next); snap.NameOffsets = nameOffsets;
        var nameLengths = snap.NameLengths; Array.Resize(ref nameLengths, next); snap.NameLengths = nameLengths;
        var flags = snap.Flags; Array.Resize(ref flags, next); snap.Flags = flags;
        var extIds = snap.ExtIds; Array.Resize(ref extIds, next); snap.ExtIds = extIds;
        if (snap.HasFrns)
        {
            var frns = snap.Frns!; Array.Resize(ref frns, next); snap.Frns = frns;
        }
        if (snap.HasMetadata)
        {
            var sizes = snap.Sizes!; Array.Resize(ref sizes, next); snap.Sizes = sizes;
            var mtimes = snap.MtimeTicks!; Array.Resize(ref mtimes, next); snap.MtimeTicks = mtimes;
        }
    }

    /// <summary>Pure in-memory compaction removing tombstoned rows with zero disk I/O.</summary>
    public static Snapshot CompactSnapshot(Snapshot snap)
    {
        ValidateGraph(snap);
        if (snap.DeletedCount == 0 && !snap.IsMapped && snap.Replacements == null)
            return snap;

        var remap = new int[snap.Count];
        Array.Fill(remap, -1);
        var nextId = 0;
        for (int i = 0; i < snap.Count; i++)
            if ((snap.GetFlag(i) & FlagDeleted) == 0) remap[i] = nextId++;

        var liveCap = Math.Max(64, snap.LiveCount + 1);
        var builder = new SnapshotBuilder(snap.RootPath, liveCap, snap.HasMetadata, snap.HasFrns, pinyin: null);
        builder.CopyExtensions(snap.Extensions);

        for (var i = 1; i < snap.Count; i++)
        {
            var f = snap.GetFlag(i);
            if ((f & FlagDeleted) != 0) continue;
            var oldParent = snap.GetParentIndex(i);
            var nonAscii = (f & FlagNonAscii) != 0;
            builder.AddCompactedEntry(
                (uint)remap[oldParent],
                snap.GetNameBytes(i),
                f,
                snap.GetExtId(i),
                snap.HasMetadata ? snap.GetSize(i) : 0,
                snap.HasMetadata ? snap.GetMtimeTicks(i) : 0,
                snap.HasFrns ? snap.GetFrn(i) : 0,
                nonAscii ? snap.Folded(i) : default,
                nonAscii ? snap.Pinyin(i) : default);
        }
        builder.PropagateHiddenAncestors(default);
        var result = builder.Finish(snap.VolumeSerial, snap.JournalId, snap.Checkpoint, deletedCount: 0);
        result.IncludesHiddenFolders = snap.IncludesHiddenFolders;
        return result;
    }

    private static void InvalidateScopes(Snapshot snap, IEnumerable<string>? affectedDirs, bool invalidateAll)
    {
        lock (snap.ScopeGate)
        {
            if (snap.Scopes == null || snap.Scopes.Count == 0) return;
            if (invalidateAll || affectedDirs == null)
            {
                snap.Scopes.Clear();
                Volatile.Write(ref snap.ScopeBytes, 0);
                return;
            }
            for (var i = snap.Scopes.Count - 1; i >= 0; i--)
            {
                var scopePath = snap.Scopes[i].Path;
                foreach (var dir in affectedDirs)
                {
                    if (PlatformPath.IsSameOrChild(dir, scopePath) || PlatformPath.IsSameOrChild(scopePath, dir))
                    {
                        snap.Scopes.RemoveAt(i);
                        break;
                    }
                }
            }
            long total = 0;
            for (var i = 0; i < snap.Scopes.Count; i++)
                total += snap.Scopes[i].Bits.LongLength * 4L;
            Volatile.Write(ref snap.ScopeBytes, total);
        }
    }

    private static CompactFrnMap BuildFrnMap(Snapshot snap)
    {
        var map = new CompactFrnMap(Math.Max(64, snap.LiveCount + 1));
        map.Set(NtfsRootFrn48, 0);
        if (!snap.HasFrns) return map;
        var count = snap.Count;
        for (var i = 1; i < count; i++)
        {
            if ((snap.GetFlag(i) & FlagDeleted) != 0) continue;
            var frn = snap.GetFrn(i);
            if (frn != 0) map.Set(frn, i);
        }
        return map;
    }
}
