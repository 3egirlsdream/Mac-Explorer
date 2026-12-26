using System.Buffers.Binary;
using System.Text;

namespace MacExplorer.Services.Search;

/// <summary>
/// Cross-platform parser and builder helpers for voidtools Everything IPC QUERY2W / LIST2 binary payloads.
/// Kept platform-independent so payload parsing and boundary safety can be unit tested on macOS and Linux.
/// </summary>
public static class EverythingIpcPayloadParser
{
    public const uint CopyDataQuery2W = 18;
    public const uint RequestFullPathAndName = 0x00000004;
    public const uint RequestExtension = 0x00000008;
    public const uint RequestSize = 0x00000010;
    public const uint RequestDateCreated = 0x00000020;
    public const uint RequestDateModified = 0x00000040;
    public const uint RequestDateAccessed = 0x00000080;
    public const uint RequestAttributes = 0x00000100;

    public const uint RequestName = 0x00000001;
    public const uint RequestPath = 0x00000002;

    public const uint DefaultRequestFlags =
        RequestFullPathAndName
        | RequestExtension
        | RequestSize
        | RequestDateCreated
        | RequestDateModified
        | RequestAttributes;

    public const uint SortNameAscending = 1;
    public const uint ItemFlagFolder = 0x00000001;
    public const uint ItemFlagDrive = 0x00000002;
    public const uint FileAttributeHidden = 0x00000002;
    public const uint FileAttributeReparsePoint = 0x00000400;

    public const int Query2HeaderBytes = 28; // 7 x uint32
    public const int List2HeaderBytes = 20;  // 5 x uint32
    public const int Item2Bytes = 8;         // 2 x uint32

    public sealed record ParsedItem(
        string FullPath,
        string Name,
        string ParentPath,
        string Extension,
        long Size,
        bool HasKnownSize,
        bool IsDirectory,
        bool IsHidden,
        bool IsSymbolicLink,
        long CreatedUtcTicks,
        long ModifiedUtcTicks);

    public sealed record ParsedList(
        uint TotalItems,
        IReadOnlyList<ParsedItem> Items);

    /// <summary>Builds a QUERY2W request buffer: 28-byte header + null-terminated UTF-16 search string.</summary>
    public static byte[] BuildQuery2WPayload(
        uint replyHwndLow32,
        uint replyCopyDataMessage,
        uint searchFlags,
        uint offset,
        uint maxResults,
        uint requestFlags,
        uint sortType,
        string searchQuery)
    {
        var query = searchQuery ?? string.Empty;
        var stringBytes = checked((query.Length + 1) * 2);
        var buffer = new byte[checked(Query2HeaderBytes + stringBytes)];
        var span = buffer.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], replyHwndLow32);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], replyCopyDataMessage);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..12], searchFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..16], offset);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], maxResults);
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..24], requestFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..28], sortType);
        Encoding.Unicode.GetBytes(query, span[Query2HeaderBytes..]);
        return buffer;
    }

    /// <summary>Safely parses an Everything EVERYTHING_IPC_LIST2 payload with strict bounds checks.</summary>
    public static ParsedList? ParseList2(ReadOnlySpan<byte> payload, int maxItems = 10_000)
    {
        if (payload.Length < List2HeaderBytes)
            return null;

        var totalItems = BinaryPrimitives.ReadUInt32LittleEndian(payload[0..4]);
        var numItems = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]);
        var requestFlags = BinaryPrimitives.ReadUInt32LittleEndian(payload[12..16]);

        var safeCount = (int)Math.Min(numItems, (uint)Math.Max(0, maxItems));
        var itemsTableEnd = (long)List2HeaderBytes + (long)safeCount * Item2Bytes;
        if (itemsTableEnd > payload.Length)
            return null;

        var results = new List<ParsedItem>(safeCount);
        var remainingDecodedBytes = Math.Max(64L * 1024L, (long)payload.Length * 2L);
        for (var i = 0; i < safeCount; i++)
        {
            var entryPos = List2HeaderBytes + i * Item2Bytes;
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(entryPos, 4));
            var dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(entryPos + 4, 4));
            if (dataOffset < itemsTableEnd || dataOffset >= (uint)payload.Length)
                return null;

            var isDir = (flags & (ItemFlagFolder | ItemFlagDrive)) != 0;
            var cursor = (int)dataOffset;
            string? name = null;
            string? path = null;
            string? fullPath = null;
            string ext = string.Empty;
            long size = 0;
            var hasKnownSize = false;
            long createdTicks = 0;
            long modifiedTicks = 0;
            uint attributes = 0;

            if ((requestFlags & RequestName) != 0 && !TryReadLengthPrefixedUtf16(payload, ref cursor, ref remainingDecodedBytes, out name))
                return null;
            if ((requestFlags & RequestPath) != 0 && !TryReadLengthPrefixedUtf16(payload, ref cursor, ref remainingDecodedBytes, out path))
                return null;
            if ((requestFlags & RequestFullPathAndName) != 0 && !TryReadLengthPrefixedUtf16(payload, ref cursor, ref remainingDecodedBytes, out fullPath))
                return null;
            if ((requestFlags & RequestExtension) != 0)
            {
                if (!TryReadLengthPrefixedUtf16(payload, ref cursor, ref remainingDecodedBytes, out var extRaw))
                    return null;
                if (!isDir && !string.IsNullOrEmpty(extRaw))
                    ext = extRaw[0] == '.' ? extRaw : "." + extRaw;
            }
            if ((requestFlags & RequestSize) != 0)
            {
                if (payload.Length - cursor < 8) return null;
                var rawSize = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(cursor, 8));
                cursor += 8;
                if (rawSize >= 0)
                {
                    size = rawSize;
                    hasKnownSize = true;
                }
            }
            if ((requestFlags & RequestDateCreated) != 0)
            {
                if (payload.Length - cursor < 8) return null;
                createdTicks = FileTimeToUtcTicks(BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(cursor, 8)));
                cursor += 8;
            }
            if ((requestFlags & RequestDateModified) != 0)
            {
                if (payload.Length - cursor < 8) return null;
                modifiedTicks = FileTimeToUtcTicks(BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(cursor, 8)));
                cursor += 8;
            }
            if ((requestFlags & RequestDateAccessed) != 0)
            {
                if (payload.Length - cursor < 8) return null;
                cursor += 8;
            }
            if ((requestFlags & RequestAttributes) != 0)
            {
                if (payload.Length - cursor < 4) return null;
                attributes = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cursor, 4));
                cursor += 4;
            }

            if (string.IsNullOrEmpty(fullPath))
            {
                if (!string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(name))
                    fullPath = path.EndsWith('\\') ? path + name : path + "\\" + name;
                else
                    fullPath = name ?? path ?? string.Empty;
            }

            if (string.IsNullOrEmpty(fullPath))
                continue;

            var trimmed = fullPath.TrimEnd('\\');
            var lastSep = trimmed.LastIndexOf('\\');
            var resolvedName = !string.IsNullOrEmpty(name)
                ? name
                : (lastSep >= 0 && lastSep + 1 < trimmed.Length ? trimmed[(lastSep + 1)..] : fullPath);
            var resolvedParent = !string.IsNullOrEmpty(path)
                ? path
                : (lastSep > 0
                    ? (lastSep == 2 && trimmed[1] == ':' ? trimmed[..3] : trimmed[..lastSep])
                    : (trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + "\\" : string.Empty));

            var isHidden = (attributes & FileAttributeHidden) != 0;
            var isSymlink = (attributes & FileAttributeReparsePoint) != 0;

            results.Add(new ParsedItem(
                fullPath,
                resolvedName,
                resolvedParent,
                isDir ? string.Empty : ext,
                size,
                hasKnownSize,
                isDir,
                isHidden,
                isSymlink,
                createdTicks,
                modifiedTicks));
        }

        return new ParsedList(totalItems, results);
    }

    private static bool TryReadLengthPrefixedUtf16(
        ReadOnlySpan<byte> payload, ref int cursor, ref long remainingDecodedBytes, out string value)
    {
        value = string.Empty;
        if (payload.Length - cursor < 4)
            return false;
        var charLen = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cursor, 4));
        cursor += 4;
        var byteLen = (long)charLen * 2;
        var totalWithNull = byteLen + 2;
        if (charLen > 32_768 || payload.Length - cursor < totalWithNull)
            return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(cursor + (int)byteLen, 2)) != 0)
            return false;
        if (byteLen > remainingDecodedBytes)
            return false;
        remainingDecodedBytes -= byteLen;
        if (charLen > 0)
            value = Encoding.Unicode.GetString(payload.Slice(cursor, (int)byteLen));
        cursor += (int)totalWithNull;
        return true;
    }

    private static long FileTimeToUtcTicks(long fileTime)
    {
        if (fileTime <= 0 || fileTime == long.MaxValue)
            return 0;
        try { return DateTime.FromFileTimeUtc(fileTime).Ticks; }
        catch (ArgumentOutOfRangeException) { return 0; }
    }

    /// <summary>Converts a structured SearchQuery into safe voidtools Everything query syntax.</summary>
    public static string BuildEverythingQuery(string scopeRoot, SearchQuery query)
    {
        var sb = new StringBuilder(128);
        if (!string.IsNullOrWhiteSpace(scopeRoot))
        {
            var normalized = scopeRoot.Trim().Replace("\"", string.Empty);
            if (normalized.Length > 0)
            {
                if (!normalized.EndsWith('\\'))
                    normalized += '\\';
                sb.Append("path:\"").Append(normalized).Append('"');
            }
        }

        foreach (var term in query.NameTerms)
        {
            if (sb.Length > 0) sb.Append(' ');
            AppendQuotedOrRaw(sb, term);
        }

        foreach (var pt in query.PathTerms)
        {
            if (sb.Length > 0) sb.Append(' ');
            var clean = pt.Replace("\"", string.Empty);
            sb.Append("path:\"").Append(clean).Append('"');
        }

        if (query.Extensions.Count > 0)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append("ext:");
            for (var i = 0; i < query.Extensions.Count; i++)
            {
                if (i > 0) sb.Append(';');
                sb.Append(query.Extensions[i].TrimStart('.').Replace("\"", string.Empty).Replace(";", string.Empty));
            }
        }

        return sb.ToString();
    }

    private static void AppendQuotedOrRaw(StringBuilder sb, string term)
    {
        var clean = term.Replace("\"", string.Empty);
        if (clean.Length == 0) return;
        if (clean.IndexOfAny([' ', '\t', '|', '!', '<', '>']) >= 0)
            sb.Append('"').Append(clean).Append('"');
        else
            sb.Append(clean);
    }
}
