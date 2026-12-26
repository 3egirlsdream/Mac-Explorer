using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace MacExplorer.Platforms.Shared;

/// <summary>
/// Minimal, strictly read-only binary protocol between MExplorer (standard user)
/// and MExplorer.IndexService (LocalSystem Named Pipe proxy).
/// Zero JSON overhead; validates lengths and drive letters strictly.
/// </summary>
public static class NtfsIndexProtocol
{
    public const string PipeName = "MExplorer.Index.v1";
    public const string ServiceName = "MExplorerIndexService";
    public const string RegistryKeyPath = @"SOFTWARE\MExplorer\IndexService";
    public const string AllowedSidValueName = "AllowedSid";

    public const uint Magic = 0x4D584E31; // "MXN1"
    public const ushort Version = 1;
    public const int HeaderSize = 12; // uint magic + ushort version + byte op + byte status + uint payloadLen
    public const int MaxPayloadBytes = 4 * 1024 * 1024; // 4 MiB hard cap per frame

    public const uint ReasonDataOverwrite = 0x00000001;
    public const uint ReasonDataExtend = 0x00000002;
    public const uint ReasonDataTruncation = 0x00000004;
    public const uint ReasonFileCreate = 0x00000100;
    public const uint ReasonFileDelete = 0x00000200;
    public const uint ReasonRenamedOldName = 0x00001000;
    public const uint ReasonRenamedNewName = 0x00002000;
    public const uint ReasonClose = 0x80000000;

    public const uint TrackedUsnReasonMask =
        ReasonDataOverwrite
        | ReasonDataExtend
        | ReasonDataTruncation
        | ReasonFileCreate
        | ReasonFileDelete
        | ReasonRenamedOldName
        | ReasonRenamedNewName
        | ReasonClose;

    public enum OpCode : byte
    {
        Ping = 1,
        ListNtfsVolumes = 2,
        EnumerateMft = 3,
        EnumerateMftChunk = 4,
        EnumerateMftEnd = 5,
        ReadUsn = 6
    }

    public enum StatusCode : byte
    {
        Ok = 0,
        BadRequest = 1,
        UnsupportedVolume = 2,
        AccessDenied = 3,
        JournalReset = 4,
        IoError = 5
    }

    public readonly record struct FrameHeader(OpCode Op, StatusCode Status, int PayloadLength);

    public readonly record struct VolumeDescriptor(
        char DriveLetter,
        ulong VolumeSerial,
        ulong JournalId,
        long FirstUsn,
        long NextUsn);

    public readonly record struct UsnChangeRecord(
        ulong Frn,
        ulong ParentFrn,
        string Name,
        uint Attributes,
        uint Reason,
        long TimestampFileTime);

    public readonly record struct UsnDeltaResult(
        StatusCode Status,
        ulong JournalId,
        long NextUsn,
        IReadOnlyList<UsnChangeRecord> Records);

    public static bool IsValidDriveLetter(char letter)
        => letter is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    public static char NormalizeDriveLetter(char letter)
        => char.ToUpperInvariant(letter);

    public static void WriteFrameHeader(Span<byte> dest, OpCode op, StatusCode status, int payloadLength)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dest[0..4], Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[4..6], Version);
        dest[6] = (byte)op;
        dest[7] = (byte)status;
        BinaryPrimitives.WriteUInt32LittleEndian(dest[8..12], (uint)payloadLength);
    }

    public static bool TryReadFrameHeader(ReadOnlySpan<byte> src, out FrameHeader header)
    {
        header = default;
        if (src.Length < HeaderSize)
            return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(src[0..4]) != Magic)
            return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(src[4..6]) != Version)
            return false;
        var len = BinaryPrimitives.ReadUInt32LittleEndian(src[8..12]);
        if (len > MaxPayloadBytes)
            return false;
        var op = (OpCode)src[6];
        var status = (StatusCode)src[7];
        if (!Enum.IsDefined(op) || !Enum.IsDefined(status))
            return false;
        header = new FrameHeader(op, status, (int)len);
        return true;
    }

    public static async Task WriteFrameAsync(Stream stream, OpCode op, StatusCode status, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (payload.Length > MaxPayloadBytes)
            throw new InvalidOperationException("Frame payload exceeds maximum allowed size.");
        var header = ArrayPool<byte>.Shared.Rent(HeaderSize);
        try
        {
            WriteFrameHeader(header.AsSpan(0, HeaderSize), op, status, payload.Length);
            await stream.WriteAsync(header.AsMemory(0, HeaderSize), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }
        if (payload.Length > 0)
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<(FrameHeader Header, byte[] Payload)?> ReadFrameAsync(
        Stream stream, CancellationToken ct, int maxPayloadBytes = MaxPayloadBytes, bool allowEofAtStart = true)
    {
        FrameHeader header;
        var headerBuf = ArrayPool<byte>.Shared.Rent(HeaderSize);
        try
        {
            if (!await ReadExactOrEofAsync(stream, headerBuf, HeaderSize, allowEofAtStart, ct).ConfigureAwait(false))
                return null;
            if (!TryReadFrameHeader(headerBuf.AsSpan(0, HeaderSize), out header))
                throw new InvalidDataException("Invalid NTFS index protocol frame header.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBuf);
        }
        if (header.PayloadLength > maxPayloadBytes)
            throw new InvalidDataException("NTFS index protocol frame payload exceeds allowed limit.");
        var payload = header.PayloadLength == 0 ? [] : new byte[header.PayloadLength];
        if (payload.Length > 0)
            await ReadExactOrEofAsync(stream, payload, payload.Length, allowEofAtStart: false, ct).ConfigureAwait(false);
        return (header, payload);
    }

    private static async Task<bool> ReadExactOrEofAsync(Stream stream, byte[] buffer, int length, bool allowEofAtStart, CancellationToken ct)
    {
        var offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, length - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (offset == 0 && allowEofAtStart) return false;
                throw new EndOfStreamException();
            }
            offset += read;
        }
        return true;
    }

    public static byte[] EncodeDriveRequest(char driveLetter)
    {
        var norm = NormalizeDriveLetter(driveLetter);
        if (!IsValidDriveLetter(norm))
            throw new ArgumentOutOfRangeException(nameof(driveLetter));
        return [(byte)norm];
    }

    public static bool TryDecodeDriveRequest(ReadOnlySpan<byte> payload, out char driveLetter)
    {
        driveLetter = '\0';
        if (payload.Length != 1)
            return false;
        var ch = (char)payload[0];
        if (!IsValidDriveLetter(ch))
            return false;
        driveLetter = NormalizeDriveLetter(ch);
        return true;
    }

    public static byte[] EncodeReadUsnRequest(char driveLetter, ulong journalId, long startUsn, int maxBytes)
    {
        var norm = NormalizeDriveLetter(driveLetter);
        if (!IsValidDriveLetter(norm))
            throw new ArgumentOutOfRangeException(nameof(driveLetter));
        var buf = new byte[1 + 8 + 8 + 4];
        buf[0] = (byte)norm;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(1, 8), journalId);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(9, 8), startUsn);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(17, 4), Math.Clamp(maxBytes, 4096, 1024 * 1024));
        return buf;
    }

    public static bool TryDecodeReadUsnRequest(ReadOnlySpan<byte> payload, out char driveLetter, out ulong journalId, out long startUsn, out int maxBytes)
    {
        driveLetter = '\0';
        journalId = 0;
        startUsn = 0;
        maxBytes = 0;
        if (payload.Length != 21)
            return false;
        var ch = (char)payload[0];
        if (!IsValidDriveLetter(ch))
            return false;
        driveLetter = NormalizeDriveLetter(ch);
        journalId = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(1, 8));
        startUsn = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(9, 8));
        maxBytes = Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(17, 4)), 4096, 1024 * 1024);
        return true;
    }

    public static byte[] EncodeVolumes(IReadOnlyList<VolumeDescriptor> volumes)
    {
        const int rowBytes = 1 + 8 + 8 + 8 + 8; // 33 bytes
        var total = checked(4L + (long)volumes.Count * rowBytes);
        if (total > MaxPayloadBytes)
            throw new InvalidOperationException("Volume list exceeds maximum protocol frame size.");
        var buf = new byte[(int)total];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), volumes.Count);
        var pos = 4;
        foreach (var v in volumes)
        {
            buf[pos] = (byte)NormalizeDriveLetter(v.DriveLetter);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(pos + 1, 8), v.VolumeSerial);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(pos + 9, 8), v.JournalId);
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(pos + 17, 8), v.FirstUsn);
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(pos + 25, 8), v.NextUsn);
            pos += rowBytes;
        }
        return buf;
    }

    public static IReadOnlyList<VolumeDescriptor> DecodeVolumes(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4) return [];
        var count = BinaryPrimitives.ReadInt32LittleEndian(payload[0..4]);
        const int rowBytes = 33;
        if (count < 0 || count > 26 || 4L + (long)count * rowBytes > payload.Length)
            return [];
        var list = new List<VolumeDescriptor>(count);
        var pos = 4;
        for (var i = 0; i < count; i++)
        {
            var letter = (char)payload[pos];
            if (IsValidDriveLetter(letter))
            {
                list.Add(new VolumeDescriptor(
                    NormalizeDriveLetter(letter),
                    BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(pos + 1, 8)),
                    BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(pos + 9, 8)),
                    BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(pos + 17, 8)),
                    BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(pos + 25, 8))));
            }
            pos += rowBytes;
        }
        return list;
    }

    // MFT chunk layout: [ulong frn][ulong parentFrn][uint attrs][ushort utf16ByteLen][utf16 bytes...]
    // Returns bytes written, -1 when dest buffer is full, or -2 when name bytes are invalid/too long.
    public static int WriteMftRecord(Span<byte> dest, ulong frn, ulong parentFrn, uint attrs, ReadOnlySpan<byte> utf16NameBytes)
    {
        if (utf16NameBytes.Length > ushort.MaxValue || (utf16NameBytes.Length & 1) != 0)
            return -2;
        var needed = 22 + utf16NameBytes.Length;
        if (needed > dest.Length)
            return -1;
        BinaryPrimitives.WriteUInt64LittleEndian(dest[0..8], frn);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[8..16], parentFrn);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[16..20], attrs);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[20..22], (ushort)utf16NameBytes.Length);
        utf16NameBytes.CopyTo(dest[22..]);
        return needed;
    }

    public delegate void MftRecordCallback(ulong frn, ulong parentFrn, uint attrs, ReadOnlySpan<byte> utf16NameBytes);

    public static bool TryDecodeMftChunk(ReadOnlySpan<byte> payload, MftRecordCallback onRecord)
    {
        var pos = 0;
        while (pos < payload.Length)
        {
            if (pos + 22 > payload.Length) return false;
            var frn = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(pos, 8));
            var parentFrn = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(pos + 8, 8));
            var attrs = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(pos + 16, 4));
            var nameByteLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(pos + 20, 2));
            pos += 22;
            if ((nameByteLen & 1) != 0 || pos + nameByteLen > payload.Length) return false;
            onRecord(frn, parentFrn, attrs, payload.Slice(pos, nameByteLen));
            pos += nameByteLen;
        }
        return true;
    }

    // MFT end trailer: [ulong volumeSerial][ulong journalId][long nextUsn]
    public static byte[] EncodeMftEnd(ulong volumeSerial, ulong journalId, long nextUsn)
    {
        var buf = new byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), volumeSerial);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), journalId);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(16, 8), nextUsn);
        return buf;
    }

    public static bool TryDecodeMftEnd(ReadOnlySpan<byte> payload, out ulong volumeSerial, out ulong journalId, out long nextUsn)
    {
        volumeSerial = 0;
        journalId = 0;
        nextUsn = 0;
        if (payload.Length != 24) return false;
        volumeSerial = BinaryPrimitives.ReadUInt64LittleEndian(payload[0..8]);
        journalId = BinaryPrimitives.ReadUInt64LittleEndian(payload[8..16]);
        nextUsn = BinaryPrimitives.ReadInt64LittleEndian(payload[16..24]);
        return true;
    }

    // USN delta payload: [ulong journalId][long nextUsn][int count] + records
    // record: [ulong frn][ulong parentFrn][uint attrs][uint reason][long timestamp][ushort nameByteLen][utf16 bytes]
    public static byte[] EncodeUsnDelta(ulong journalId, long nextUsn, IReadOnlyList<UsnChangeRecord> records)
    {
        long total = 20;
        foreach (var r in records)
        {
            var nameByteLen = checked(r.Name.Length * 2);
            if (nameByteLen > ushort.MaxValue)
                throw new InvalidDataException("USN record name exceeds maximum protocol length.");
            total = checked(total + 34L + nameByteLen);
            if (total > MaxPayloadBytes)
                throw new InvalidOperationException("USN delta payload exceeds maximum protocol frame size.");
        }
        var buf = new byte[(int)total];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), journalId);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(8, 8), nextUsn);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), records.Count);
        var pos = 20;
        foreach (var r in records)
        {
            var nameByteLen = r.Name.Length * 2;
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(pos, 8), r.Frn);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(pos + 8, 8), r.ParentFrn);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 16, 4), r.Attributes);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 20, 4), r.Reason);
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(pos + 24, 8), r.TimestampFileTime);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos + 32, 2), (ushort)nameByteLen);
            pos += 34;
            if (nameByteLen > 0)
                Encoding.Unicode.GetBytes(r.Name, buf.AsSpan(pos, nameByteLen));
            pos += nameByteLen;
        }
        return buf;
    }

    public static bool TryDecodeUsnDelta(ReadOnlySpan<byte> payload, out ulong journalId, out long nextUsn, out List<UsnChangeRecord> records)
    {
        journalId = 0;
        nextUsn = 0;
        records = [];
        if (payload.Length < 20) return false;
        journalId = BinaryPrimitives.ReadUInt64LittleEndian(payload[0..8]);
        nextUsn = BinaryPrimitives.ReadInt64LittleEndian(payload[8..16]);
        var count = BinaryPrimitives.ReadInt32LittleEndian(payload[16..20]);
        if (count < 0 || count > 200_000 || (long)count * 34 > payload.Length - 20) return false;
        records = new List<UsnChangeRecord>(Math.Min(count, 4096));
        var pos = 20;
        for (var i = 0; i < count; i++)
        {
            if (pos + 34 > payload.Length) return false;
            var frn = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(pos, 8));
            var parentFrn = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(pos + 8, 8));
            var attrs = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(pos + 16, 4));
            var reason = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(pos + 20, 4));
            var ts = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(pos + 24, 8));
            var nameByteLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(pos + 32, 2));
            pos += 34;
            if ((nameByteLen & 1) != 0 || pos + nameByteLen > payload.Length) return false;
            var name = nameByteLen == 0 ? string.Empty : Encoding.Unicode.GetString(payload.Slice(pos, nameByteLen));
            pos += nameByteLen;
            records.Add(new UsnChangeRecord(frn, parentFrn, name, attrs, reason, ts));
        }
        return true;
    }
}
