using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using MacExplorer.Platforms.Abstractions;

namespace MacExplorer.Services.Search;

public sealed partial class CompactNameIndex
{
    private const int MaxExtensions = 65_536;
    private const int MaxBlobBytes = 512 * 1024 * 1024;
    private const int MaxEntries = 50_000_000;

    // Open the replacement before publishing. Both files allow delete sharing, so a
    // failed write, mapping or rename leaves the current mapping and its delta intact.
    public bool SaveSnapshot(string filePath, CancellationToken ct = default)
    {
        _rw.EnterWriteLock();
        try
        {
            if (_disposed || _snapshot is not { } snap) return false;
            ct.ThrowIfCancellationRequested();
            var target = Path.GetFullPath(filePath);
            if (Directory.Exists(target))
                throw new IOException($"Target path is a directory: {target}");
            var tmp = WriteSnapshotToTempFile(target, snap, ct);
            Snapshot? next = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                next = TryLoadMappedSnapshot(tmp, validateGraph: false, ct) ?? throw new InvalidDataException("Invalid MXI snapshot");
                ct.ThrowIfCancellationRequested();
                if (Directory.Exists(target))
                    throw new IOException($"Target path is a directory: {target}");

                if (OperatingSystem.IsWindows())
                {
                    var sameMappedTarget = snap.Mapped != null && PlatformPath.PathsEqual(snap.Mapped.FilePath, target);
                    next.DisposeMapped();
                    next = null;
                    if (sameMappedTarget)
                    {
                        snap.DisposeMapped();
                        try
                        {
                            File.Move(tmp, target, overwrite: true);
                        }
                        catch
                        {
                            var restored = TryLoadMappedSnapshot(target, validateGraph: false, CancellationToken.None);
                            if (restored != null)
                            {
                                snap.Mapped = restored.Mapped;
                                restored.Mapped = null;
                            }
                            throw;
                        }
                    }
                    else
                    {
                        File.Move(tmp, target, overwrite: true);
                    }
                    next = TryLoadMappedSnapshot(target, validateGraph: false, CancellationToken.None)
                        ?? throw new InvalidDataException("Invalid MXI snapshot");
                }
                else
                {
                    File.Move(tmp, target, overwrite: true);
                }

                next.PeakBuildBatchBytes = snap.PeakBuildBatchBytes;
                next.Mapped!.FilePath = target;
                Volatile.Write(ref _snapshot, next);
                next = null;
                _frnMap?.Dispose();
                _frnMap = null;
                snap.DisposeMapped();
                return true;
            }
            finally
            {
                next?.DisposeMapped();
                try { File.Delete(tmp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        finally { _rw.ExitWriteLock(); }
    }

    /// <summary>Atomically saves the compact MXI5 index to a binary snapshot file.</summary>
    public static void SaveSnapshot(string filePath, Snapshot snap)
    {
        var tmp = WriteSnapshotToTempFile(filePath, snap);
        try
        {
            File.Move(tmp, filePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static string WriteSnapshotToTempFile(string filePath, Snapshot snap, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = $"{filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(SnapshotMagicV5);
                bw.Write(SnapshotVersion);
                bw.Write(snap.RootPath);
                bw.Write(snap.VolumeSerial);
                bw.Write(snap.JournalId);
                bw.Write(snap.Checkpoint);
                bw.Write(snap.Count);
                bw.Write(snap.DeletedCount);
                byte contentFlags = 0;
                if (snap.HasMetadata) contentFlags |= ContentFlagMetadata;
                if (snap.HasFrns) contentFlags |= ContentFlagFrns | ContentFlagSortedFrn;
                if (snap.IncludesHiddenFolders) contentFlags |= ContentFlagHiddenFolders;
                bw.Write(contentFlags);

                bw.Write(snap.Extensions.Length);
                foreach (var ext in snap.Extensions) bw.Write(ext);

                if (snap.Replacements != null || snap.FlagOverrides != null)
                    WriteReplacedBody(bw, snap, ct);
                else if (snap.Mapped is { } mapped)
                    WriteMappedSnapshotBody(bw, snap, mapped, ct);
                else
                    WriteHeapSnapshotBody(bw, snap);

                ct.ThrowIfCancellationRequested();
                snap.NonAsciiFolded.Write(bw, snap, ct);
                ct.ThrowIfCancellationRequested();
                snap.PinyinInitials.Write(bw, snap, ct);
                if (snap.HasFrns)
                {
                    ct.ThrowIfCancellationRequested();
                    WriteSortedFrnTable(bw, snap, ct);
                }
                bw.Flush();
                fs.Flush(flushToDisk: true);
            }
            return tmp;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void WriteReplacedBody(BinaryWriter bw, Snapshot snap, CancellationToken ct)
    {
        // Keep row IDs stable even when a renamed directory precedes its new parent.
        int n = snap.Count, length = 0;
        using var lengths = new NativeBuffer<ushort>(n, zeroed: false);
        bw.Flush();
        var lenPos = bw.BaseStream.Position;
        bw.Write(0);
        for (int i = 0; i < n; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            var bytes = snap.GetNameBytes(i);
            var byteLen = checked((ushort)bytes.Length);
            lengths[i] = byteLen;
            length = checked(length + byteLen);
            bw.Write(bytes);
        }
        bw.Flush();
        var afterNames = bw.BaseStream.Position;
        bw.BaseStream.Position = lenPos;
        bw.Write(length);
        bw.Flush();
        bw.BaseStream.Position = afterNames;

        for (int i = 0; i < n; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            bw.Write(snap.GetParentIndex(i));
        }
        uint offset = 0;
        for (int i = 0; i < n; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            bw.Write(offset);
            offset += lengths[i];
        }
        WriteSpan(bw, lengths.Span);
        for (int i = 0; i < n; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            bw.Write(snap.GetFlag(i));
        }
        for (int i = 0; i < n; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            bw.Write(snap.GetExtId(i));
        }
        if (snap.HasFrns)
            for (int i = 0; i < n; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                bw.Write(snap.GetFrn(i));
            }
        if (snap.HasMetadata)
        {
            for (int i = 0; i < n; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                bw.Write(snap.GetSize(i));
            }
            for (int i = 0; i < n; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                bw.Write(snap.GetMtimeTicks(i));
            }
        }
    }

    private static void WriteHeapSnapshotBody(BinaryWriter bw, Snapshot snap)
    {
        bw.Write(snap.NameBlobLength);
        bw.Write(snap.NameBlob, 0, snap.NameBlobLength);

        WriteSpan(bw, snap.ParentIndices.AsSpan(0, snap.Count));
        WriteSpan(bw, snap.NameOffsets.AsSpan(0, snap.Count));
        WriteSpan(bw, snap.NameLengths.AsSpan(0, snap.Count));
        bw.Write(snap.Flags, 0, snap.Count);
        WriteSpan(bw, snap.ExtIds.AsSpan(0, snap.Count));
        if (snap.HasFrns)
            WriteSpan(bw, snap.Frns!.AsSpan(0, snap.Count));
        if (snap.HasMetadata)
        {
            WriteSpan(bw, snap.Sizes!.AsSpan(0, snap.Count));
            WriteSpan(bw, snap.MtimeTicks!.AsSpan(0, snap.Count));
        }
    }

    private static void WriteMappedSnapshotBody(BinaryWriter bw, Snapshot snap, MappedBacking mapped, CancellationToken ct)
    {
        var delta = snap.Delta;
        var baseCount = snap.BaseCount;
        var baseBlobLen = mapped.BaseNameBlobLength;
        var addedCount = delta?.AddedCount ?? 0;
        var deltaBlobLen = delta?.NameBlobLength ?? 0;

        bw.Write(checked(baseBlobLen + deltaBlobLen));
        if (baseBlobLen > 0)
            WriteMappedBytes(bw, mapped, mapped.NameBlobOffset, baseBlobLen, ct);
        if (deltaBlobLen > 0)
            bw.Write(delta!.NameBlob, 0, deltaBlobLen);

        WriteMappedArray(bw, mapped, mapped.ParentIndicesOffset, baseCount, ct);
        if (addedCount > 0) WriteSpan(bw, CollectionsMarshal.AsSpan(delta!.ParentIndices));

        WriteMappedArray(bw, mapped, mapped.NameOffsetsOffset, baseCount, ct);
        if (addedCount > 0)
        {
            var baseOff = (uint)baseBlobLen;
            for (var i = 0; i < addedCount; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                bw.Write(checked(delta!.NameOffsets[i] + baseOff));
            }
        }

        WriteMappedArray(bw, mapped, mapped.NameLengthsOffset, baseCount, ct);
        if (addedCount > 0) WriteSpan(bw, CollectionsMarshal.AsSpan(delta!.NameLengths));

        if (delta is { DeletedBase.Count: > 0 })
        {
            var scratch = ArrayPool<byte>.Shared.Rent(Math.Min(baseCount, 65536));
            try
            {
                var written = 0;
                while (written < baseCount)
                {
                    ct.ThrowIfCancellationRequested();
                    var take = Math.Min(scratch.Length, baseCount - written);
                    mapped.Slice(mapped.FlagsOffset + written, take).CopyTo(scratch);
                    for (var i = 0; i < take; i++)
                    {
                        if (delta.DeletedBase.Contains(written + i))
                            scratch[i] |= FlagDeleted;
                    }
                    bw.Write(scratch, 0, take);
                    written += take;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(scratch); }
        }
        else
        {
            WriteMappedBytes(bw, mapped, mapped.FlagsOffset, baseCount, ct);
        }
        if (addedCount > 0) bw.Write(CollectionsMarshal.AsSpan(delta!.Flags));

        WriteMappedArray(bw, mapped, mapped.ExtIdsOffset, baseCount, ct);
        if (addedCount > 0) WriteSpan(bw, CollectionsMarshal.AsSpan(delta!.ExtIds));

        if (snap.HasFrns)
        {
            WriteMappedBytes(bw, mapped, mapped.FrnsOffset, (long)baseCount * sizeof(ulong), ct);
            if (addedCount > 0) WriteSpan(bw, CollectionsMarshal.AsSpan(delta!.Frns!));
        }

        if (snap.HasMetadata)
        {
            if (delta?.MetadataOverrides is { Count: > 0 } ov)
            {
                for (var i = 0; i < baseCount; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    bw.Write(ov.TryGetValue(i, out var meta) ? meta.Size : mapped.Read<long>(mapped.SizesOffset, i));
                }
                if (addedCount > 0) WriteSpan(bw, CollectionsMarshal.AsSpan(delta.Sizes!));

                for (var i = 0; i < baseCount; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    bw.Write(ov.TryGetValue(i, out var meta) ? meta.MtimeTicks : mapped.Read<long>(mapped.MtimesOffset, i));
                }
                if (addedCount > 0) WriteSpan(bw, CollectionsMarshal.AsSpan(delta.MtimeTicks!));
            }
            else
            {
                WriteMappedBytes(bw, mapped, mapped.SizesOffset, (long)baseCount * sizeof(long), ct);
                if (addedCount > 0) WriteSpan(bw, CollectionsMarshal.AsSpan(delta!.Sizes!));

                WriteMappedBytes(bw, mapped, mapped.MtimesOffset, (long)baseCount * sizeof(long), ct);
                if (addedCount > 0) WriteSpan(bw, CollectionsMarshal.AsSpan(delta!.MtimeTicks!));
            }
        }
    }

    private static void WriteMappedArray(BinaryWriter bw, MappedBacking mapped, long offset, int count, CancellationToken ct)
    {
        var elemSize = offset == mapped.NameLengthsOffset || offset == mapped.ExtIdsOffset ? sizeof(ushort) : sizeof(uint);
        WriteMappedBytes(bw, mapped, offset, (long)count * elemSize, ct);
    }

    private static void WriteMappedBytes(BinaryWriter bw, MappedBacking mapped, long offset, long byteCount, CancellationToken ct = default)
    {
        const int chunkBytes = 1024 * 1024;
        var remaining = byteCount;
        var cur = offset;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            var take = (int)Math.Min(remaining, chunkBytes);
            bw.Write(mapped.Slice(cur, take));
            cur += take;
            remaining -= take;
        }
    }

    public static bool HasValidSnapshotHeader(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            if (fs.Length < sizeof(uint) + sizeof(int)) return false;
            Span<byte> header = stackalloc byte[sizeof(uint) + sizeof(int)];
            if (fs.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length)
                return false;
            var magic = BitConverter.ToUInt32(header[..4]);
            var version = BitConverter.ToInt32(header[4..8]);
            return magic == SnapshotMagicV5 && version == SnapshotVersion;
        }
        catch { return false; }
    }

    /// <summary>
    /// Opens an MXI5 snapshot as a zero-copy read-only MemoryMappedFile. The SoA arrays and NameBlob
    /// stay in OS file-backed pages (OS-managed reclamation, no per-row managed keys).
    /// Returns null if the file is missing, corrupt, or not MXI5.
    /// </summary>
    public static Snapshot? TryLoadMappedSnapshot(string filePath, CancellationToken ct = default)
        => TryLoadMappedSnapshot(filePath, validateGraph: true, ct);

    internal static Snapshot? TryLoadMappedSnapshot(string filePath, bool validateGraph, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        var fullPath = Path.GetFullPath(filePath);
        FileStream? fs = null;
        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? accessor = null;
        MappedBacking? backing = null;
        try
        {
            fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
            var fileLength = fs.Length;
            if (fileLength < 32)
                return null;

            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
            if (br.ReadUInt32() != SnapshotMagicV5 || br.ReadInt32() != SnapshotVersion)
                return null;

            var rootPath = br.ReadString();
            var volumeSerial = br.ReadUInt64();
            var journalId = br.ReadUInt64();
            var checkpoint = br.ReadUInt64();
            var count = br.ReadInt32();
            var deletedCount = br.ReadInt32();
            var contentFlags = br.ReadByte();
            if (count <= 0 || count > MaxEntries || deletedCount < 0 || deletedCount >= count || contentFlags > 15)
                return null;
            var hasMetadata = (contentFlags & ContentFlagMetadata) != 0;
            var hasFrns = (contentFlags & ContentFlagFrns) != 0;
            var hasSortedFrn = (contentFlags & ContentFlagSortedFrn) != 0;
            if (hasSortedFrn && !hasFrns) return null;

            var extCount = br.ReadInt32();
            if (extCount <= 0 || extCount > MaxExtensions) return null;
            var extensions = new string[extCount];
            for (var i = 0; i < extCount; i++) extensions[i] = br.ReadString();

            var nameBlobLen = br.ReadInt32();
            if (nameBlobLen < 0 || nameBlobLen > MaxBlobBytes) return null;

            var nameBlobOffset = fs.Position;
            long cursor = nameBlobOffset;
            if (nameBlobLen > fileLength - cursor) return null;
            cursor += nameBlobLen;

            var parentBytes = (long)count * sizeof(uint);
            var nameOffBytes = (long)count * sizeof(uint);
            var nameLenBytes = (long)count * sizeof(ushort);
            var flagBytes = (long)count;
            var extIdBytes = (long)count * sizeof(ushort);
            var frnBytes = hasFrns ? (long)count * sizeof(ulong) : 0L;
            var metaBytes = hasMetadata ? (long)count * sizeof(long) : 0L;
            var totalSoaBytes = parentBytes + nameOffBytes + nameLenBytes + flagBytes + extIdBytes + frnBytes + metaBytes * 2;
            if (totalSoaBytes > fileLength - cursor) return null;

            var parentIndicesOffset = cursor; cursor += parentBytes;
            var nameOffsetsOffset = cursor; cursor += nameOffBytes;
            var nameLengthsOffset = cursor; cursor += nameLenBytes;
            var flagsOffset = cursor; cursor += flagBytes;
            var extIdsOffset = cursor; cursor += extIdBytes;
            var frnsOffset = cursor; cursor += frnBytes;
            var sizesOffset = cursor; cursor += metaBytes;
            var mtimesOffset = cursor; cursor += metaBytes;

            // Skip past the contiguous SoA block without faulting those pages from disk.
            fs.Position = cursor;
            var nonAsciiFolded = KeyTable.Read(br, count);
            var pinyin = KeyTable.Read(br, count);

            long sortedFrnOffset = 0;
            int sortedFrnCount = 0;
            if (hasSortedFrn)
            {
                if (fileLength - fs.Position < sizeof(int)) return null;
                sortedFrnCount = br.ReadInt32();
                if (sortedFrnCount < 0 || sortedFrnCount > count) return null;
                sortedFrnOffset = fs.Position;
                long sortedBytes;
                unsafe { sortedBytes = (long)sortedFrnCount * sizeof(SortedFrnEntry); }
                if (sortedBytes > fileLength - fs.Position) return null;
                fs.Position += sortedBytes;
            }
            if (fs.Position != fileLength) return null;

            backing = new MappedBacking
            {
                FilePath = fullPath,
                Length = fileLength,
                BaseCount = count,
                BaseNameBlobLength = nameBlobLen,
                HasFrns = hasFrns,
                HasMetadata = hasMetadata,
                NameBlobOffset = nameBlobOffset,
                ParentIndicesOffset = parentIndicesOffset,
                NameOffsetsOffset = nameOffsetsOffset,
                NameLengthsOffset = nameLengthsOffset,
                FlagsOffset = flagsOffset,
                ExtIdsOffset = extIdsOffset,
                FrnsOffset = frnsOffset,
                SizesOffset = sizesOffset,
                MtimesOffset = mtimesOffset,
                SortedFrnOffset = sortedFrnOffset,
                SortedFrnCount = sortedFrnCount
            };

            mmf = MemoryMappedFile.CreateFromFile(
                fs,
                mapName: null,
                capacity: 0,
                MemoryMappedFileAccess.Read,
                HandleInheritability.None,
                leaveOpen: false);
            fs = null; // owned by mmf now

            accessor = mmf.CreateViewAccessor(0, fileLength, MemoryMappedFileAccess.Read);
            backing.Attach(mmf, accessor);
            mmf = null;
            accessor = null;

            nonAsciiFolded.Validate(backing, ct);
            pinyin.Validate(backing, ct);
            var result = new Snapshot
            {
                RootPath = rootPath,
                VolumeSerial = volumeSerial,
                JournalId = journalId,
                Checkpoint = checkpoint,
                Count = count,
                BaseCount = count,
                DeletedCount = deletedCount,
                HasMetadata = hasMetadata,
                HasFrns = hasFrns,
                Extensions = extensions,
                NonAsciiFolded = nonAsciiFolded,
                PinyinInitials = pinyin,
                IncludesHiddenFolders = (contentFlags & 4) != 0,
                Mapped = backing
            };
            if (validateGraph)
                ValidateGraph(result, ct);
            return result;
        }
        catch
        {
            backing?.Dispose();
            accessor?.Dispose();
            mmf?.Dispose();
            ct.ThrowIfCancellationRequested();
            return null;
        }
        finally { fs?.Dispose(); }
    }

    public static Snapshot? TryLoadSnapshot(string filePath)
    {
        var mapped = TryLoadMappedSnapshot(filePath);
        if (mapped == null) return null;
        try { return CompactSnapshot(mapped); }
        finally { mapped.DisposeMapped(); }
    }

    private static void ValidateGraph(Snapshot snap, CancellationToken ct = default)
    {
        var n = snap.Count;
        if (snap.GetParentIndex(0) != RootParent || (snap.GetFlag(0) & (FlagDirectory | FlagDeleted)) != FlagDirectory)
            throw new InvalidDataException();
        // 2 bits per row (0 = unvisited, 1 = visiting, 2 = done) in NativeMemory: ~580 KB for 2.36M rows, zero GC.
        using var states = new NativeBuffer<byte>((n + 3) >> 2, zeroed: true);
        SetState(states.Span, 0, 2);
        int deleted = 0;
        for (int i = 1; i < n; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            if (snap.Mapped is { } m && i < snap.BaseCount && snap.Replacements == null &&
                ((ulong)snap.GetNameOffset(i) + snap.GetNameLength(i) > (ulong)m.BaseNameBlobLength ||
                m.Read<ushort>(m.ExtIdsOffset, i) >= snap.Extensions.Length))
                throw new InvalidDataException();
            if ((snap.GetFlag(i) & FlagDeleted) != 0) { deleted++; continue; }
            int j = i;
            while (GetState(states.Span, j) == 0)
            {
                SetState(states.Span, j, 1);
                var parent = snap.GetParentIndex(j);
                if (parent >= n || (snap.GetFlag((int)parent) & (FlagDeleted | FlagDirectory)) != FlagDirectory)
                    throw new InvalidDataException("Invalid MXI parent");
                j = (int)parent;
            }
            if (GetState(states.Span, j) == 1) throw new InvalidDataException("Cyclic MXI parent");
            for (j = i; GetState(states.Span, j) == 1; j = (int)snap.GetParentIndex(j))
                SetState(states.Span, j, 2);
        }
        if (deleted != snap.DeletedCount) throw new InvalidDataException();

        static int GetState(Span<byte> packed, int index)
            => (packed[index >> 2] >> ((index & 3) << 1)) & 3;

        static void SetState(Span<byte> packed, int index, int value)
        {
            var shift = (index & 3) << 1;
            var b = packed[index >> 2];
            packed[index >> 2] = (byte)((b & ~(3 << shift)) | ((value & 3) << shift));
        }
    }

    private static unsafe void WriteSortedFrnTable(BinaryWriter bw, Snapshot snap, CancellationToken ct)
    {
        var liveCap = Math.Max(0, snap.LiveCount);
        using var sorted = new NativeBuffer<SortedFrnEntry>(liveCap, zeroed: false);
        var written = 0;
        var count = snap.Count;
        for (var i = 1; i < count; i++)
        {
            if ((i & 16383) == 0) ct.ThrowIfCancellationRequested();
            if ((snap.GetFlag(i) & FlagDeleted) != 0) continue;
            var frn = snap.GetFrn(i);
            if (frn == 0) continue;
            if (written < sorted.Length)
                sorted[written++] = new SortedFrnEntry(frn, i);
        }
        NativeFrnSort.Sort(sorted.Ptr, written);
        bw.Write(written);
        WriteNativeSortedFrnEntries(bw, sorted.Ptr, written, ct);
    }

    private static unsafe void WriteNativeSortedFrnEntries(BinaryWriter bw, SortedFrnEntry* ptr, int count, CancellationToken ct)
    {
        if (count <= 0) return;
        var chunkCount = Math.Max(1, (1024 * 1024) / sizeof(SortedFrnEntry));
        var offset = 0;
        while (offset < count)
        {
            ct.ThrowIfCancellationRequested();
            var take = Math.Min(chunkCount, count - offset);
            bw.Write(MemoryMarshal.AsBytes(new ReadOnlySpan<SortedFrnEntry>(ptr + offset, take)));
            offset += take;
        }
    }

    private static void WriteSpan<T>(BinaryWriter bw, ReadOnlySpan<T> span) where T : unmanaged
        => bw.Write(MemoryMarshal.AsBytes(span));

}
