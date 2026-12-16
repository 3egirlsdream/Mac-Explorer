using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SkiaSharp;

namespace MacExplorer.Services.Plugins.Capabilities;

internal sealed record PluginExifInfo
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int Orientation { get; init; } = 1;
    public string? Make { get; init; }
    public string? Model { get; init; }
    public string? LensMake { get; init; }
    public string? LensModel { get; init; }
    public string? FocalLength { get; init; }
    public string? FocalLength35mm { get; init; }
    public string? FNumber { get; init; }
    public string? ExposureTime { get; init; }
    public string? ShutterSpeedValue { get; init; }
    public string? ExposureBiasValue { get; init; }
    public string? Iso { get; init; }
    public string? DateTimeOriginal { get; init; }
    public string? DateTime { get; init; }
    public string? Software { get; init; }
    public string? Artist { get; init; }
    public string? Copyright { get; init; }
    public string? ImageDescription { get; init; }
}

/// <summary>Zero-reflection, AOT-safe EXIF metadata reader for JPEG, WebP, TIFF and PNG images.</summary>
internal static class PluginExifReader
{
    public static PluginExifInfo Read(string path)
    {
        int width = 0, height = 0;
        int orientation = 1;
        try
        {
            using var codec = SKCodec.Create(path);
            if (codec != null)
            {
                width = codec.Info.Width;
                height = codec.Info.Height;
                orientation = (int)codec.EncodedOrigin;
                if (orientation is 5 or 6 or 7 or 8)
                    (width, height) = (height, width);
            }
        }
        catch { /* fallback below */ }

        var tags = new Dictionary<ushort, string>();
        try
        {
            var tiff = ExtractTiffExifBlock(path);
            if (tiff != null && tiff.Length >= 8)
            {
                ParseTiff(tiff, tags, ref orientation);
            }
        }
        catch { /* best-effort EXIF extraction */ }

        return new PluginExifInfo
        {
            Width = width,
            Height = height,
            Orientation = orientation,
            Make = Clean(tags.GetValueOrDefault((ushort)0x010F)),
            Model = Clean(tags.GetValueOrDefault((ushort)0x0110)),
            LensMake = Clean(tags.GetValueOrDefault((ushort)0xA433)),
            LensModel = Clean(tags.GetValueOrDefault((ushort)0xA434)),
            FocalLength = tags.GetValueOrDefault((ushort)0x920A),
            FocalLength35mm = tags.GetValueOrDefault((ushort)0xA405),
            FNumber = tags.GetValueOrDefault((ushort)0x829D),
            ExposureTime = tags.GetValueOrDefault((ushort)0x829A),
            ShutterSpeedValue = tags.GetValueOrDefault((ushort)0x9201) ?? tags.GetValueOrDefault((ushort)0x829A),
            ExposureBiasValue = tags.GetValueOrDefault((ushort)0x9204),
            Iso = tags.GetValueOrDefault((ushort)0x8827),
            DateTimeOriginal = Clean(tags.GetValueOrDefault((ushort)0x9003) ?? tags.GetValueOrDefault((ushort)0x0132)),
            DateTime = Clean(tags.GetValueOrDefault((ushort)0x0132) ?? tags.GetValueOrDefault((ushort)0x9003)),
            Software = Clean(tags.GetValueOrDefault((ushort)0x0131)),
            Artist = Clean(tags.GetValueOrDefault((ushort)0x013B)),
            Copyright = Clean(tags.GetValueOrDefault((ushort)0x8298)),
            ImageDescription = Clean(tags.GetValueOrDefault((ushort)0x010E))
        };
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Trim('\0', ' ', '\t', '\r', '\n');
    }

    private static byte[]? ExtractTiffExifBlock(string path)
    {
        using var fs = File.OpenRead(path);
        Span<byte> head = stackalloc byte[12];
        if (fs.Read(head) < 12) return null;

        // Direct TIFF (II* or MM*)
        if ((head[0] == 'I' && head[1] == 'I' && head[2] == 42 && head[3] == 0) ||
            (head[0] == 'M' && head[1] == 'M' && head[2] == 0 && head[3] == 42))
        {
            fs.Position = 0;
            var max = (int)Math.Min(fs.Length, 2 * 1024 * 1024);
            var buf = new byte[max];
            fs.ReadExactly(buf);
            return buf;
        }

        // JPEG (FF D8)
        if (head[0] == 0xFF && head[1] == 0xD8)
        {
            fs.Position = 2;
            Span<byte> marker = stackalloc byte[4];
            while (fs.Position < Math.Min(fs.Length, 2 * 1024 * 1024))
            {
                if (fs.Read(marker[..2]) < 2) break;
                while (marker[0] == 0xFF && marker[1] == 0xFF)
                {
                    int b = fs.ReadByte();
                    if (b < 0) return null;
                    marker[1] = (byte)b;
                }
                if (marker[0] != 0xFF) break;
                byte kind = marker[1];
                if (kind == 0xDA || kind == 0xD9) break; // SOS / EOI
                if (fs.Read(marker[..2]) < 2) break;
                int segLen = BinaryPrimitives.ReadUInt16BigEndian(marker[..2]) - 2;
                if (segLen < 0) break;
                if (kind == 0xE1 && segLen >= 6)
                {
                    var seg = new byte[segLen];
                    if (fs.Read(seg) == segLen &&
                        seg[0] == 'E' && seg[1] == 'x' && seg[2] == 'i' && seg[3] == 'f' && seg[4] == 0 && seg[5] == 0)
                    {
                        return seg[6..];
                    }
                }
                else
                {
                    fs.Position += segLen;
                }
            }
            return null;
        }

        // WebP (RIFF .... WEBP)
        if (head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F' &&
            head[8] == 'W' && head[9] == 'E' && head[10] == 'B' && head[11] == 'P')
        {
            fs.Position = 12;
            Span<byte> chunk = stackalloc byte[8];
            while (fs.Position + 8 <= fs.Length)
            {
                if (fs.Read(chunk) < 8) break;
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..8]);
                if (chunk[0] == 'E' && chunk[1] == 'X' && chunk[2] == 'I' && chunk[3] == 'F' && size >= 8 && size <= 4 * 1024 * 1024)
                {
                    var data = new byte[size];
                    if (fs.Read(data) == size)
                    {
                        if (size >= 6 && data[0] == 'E' && data[1] == 'x' && data[2] == 'i' && data[3] == 'f' && data[4] == 0 && data[5] == 0)
                            return data[6..];
                        return data;
                    }
                }
                fs.Position += size + (size & 1);
            }
        }

        return null;
    }

    private static void ParseTiff(byte[] data, Dictionary<ushort, string> tags, ref int orientation)
    {
        bool le = data[0] == 'I' && data[1] == 'I';
        if (!le && !(data[0] == 'M' && data[1] == 'M')) return;
        uint ifd0 = ReadU32(data, 4, le);
        uint exifIfd = ParseIfd(data, ifd0, le, tags, ref orientation);
        if (exifIfd > 0)
            ParseIfd(data, exifIfd, le, tags, ref orientation);
    }

    private static uint ParseIfd(byte[] data, uint offset, bool le, Dictionary<ushort, string> tags, ref int orientation)
    {
        if (offset + 2 > data.Length) return 0;
        ushort count = ReadU16(data, (int)offset, le);
        uint exifSubIfd = 0;
        int pos = (int)offset + 2;
        for (int i = 0; i < count && pos + 12 <= data.Length; i++, pos += 12)
        {
            ushort tag = ReadU16(data, pos, le);
            ushort type = ReadU16(data, pos + 2, le);
            uint num = ReadU32(data, pos + 4, le);
            uint valOrOff = ReadU32(data, pos + 8, le);

            if (tag == 0x8769)
            {
                exifSubIfd = valOrOff;
                continue;
            }
            if (tag == 0x0112 && type == 3)
            {
                orientation = ReadU16(data, pos + 8, le);
                continue;
            }

            switch (tag)
            {
                case 0x010E: // ImageDescription
                case 0x010F: // Make
                case 0x0110: // Model
                case 0x0131: // Software
                case 0x0132: // DateTime
                case 0x013B: // Artist
                case 0x8298: // Copyright
                case 0x9003: // DateTimeOriginal
                case 0xA433: // LensMake
                case 0xA434: // LensModel
                    if (type == 2) // ASCII
                    {
                        var text = ReadAscii(data, pos + 8, num, valOrOff);
                        if (!string.IsNullOrEmpty(text)) tags[tag] = text;
                    }
                    break;
                case 0x9201: // ShutterSpeedValue (SRATIONAL APEX)
                    if (type == 10 && TryReadSRational(data, valOrOff, le, out var ssNum, out var ssDen) && ssDen != 0)
                    {
                        double apex = (double)ssNum / ssDen;
                        double sec = Math.Pow(2.0, -apex);
                        if (sec > 0 && sec < 1.0)
                        {
                            long inv = Math.Max(1, (long)Math.Round(1.0 / sec));
                            tags[tag] = $"1/{inv}s";
                        }
                        else if (sec >= 1.0)
                        {
                            tags[tag] = sec.ToString("0.#", CultureInfo.InvariantCulture) + "s";
                        }
                    }
                    break;
                case 0x9204: // ExposureBiasValue (SRATIONAL)
                    if (type == 10 && TryReadSRational(data, valOrOff, le, out var ebNum, out var ebDen) && ebDen != 0)
                    {
                        double ev = (double)ebNum / ebDen;
                        tags[tag] = ev.ToString("0.##", CultureInfo.InvariantCulture) + " EV";
                    }
                    break;
                case 0x8827: // ISO
                case 0xA405: // FocalLengthIn35mmFilm
                    if (type == 3 && num >= 1)
                    {
                        ushort v = num == 1 ? ReadU16(data, pos + 8, le)
                            : (valOrOff + 2 <= data.Length ? ReadU16(data, (int)valOrOff, le) : (ushort)0);
                        if (v > 0) tags[tag] = v.ToString(CultureInfo.InvariantCulture);
                    }
                    break;
                case 0x920A: // FocalLength (rational)
                    if (type == 5 && TryReadRational(data, valOrOff, le, out var flNum, out var flDen) && flDen > 0)
                    {
                        double mm = (double)flNum / flDen;
                        tags[tag] = mm % 1 == 0
                            ? ((int)mm).ToString(CultureInfo.InvariantCulture) + "mm"
                            : mm.ToString("0.#", CultureInfo.InvariantCulture) + "mm";
                    }
                    break;
                case 0x829D: // FNumber (rational)
                    if (type == 5 && TryReadRational(data, valOrOff, le, out var fnNum, out var fnDen) && fnDen > 0)
                    {
                        double f = (double)fnNum / fnDen;
                        tags[tag] = "f/" + f.ToString("0.#", CultureInfo.InvariantCulture);
                    }
                    break;
                case 0x829A: // ExposureTime (rational)
                    if (type == 5 && TryReadRational(data, valOrOff, le, out var exNum, out var exDen) && exDen > 0 && exNum > 0)
                    {
                        if (exNum < exDen)
                        {
                            long inv = (long)Math.Round((double)exDen / exNum);
                            tags[tag] = $"1/{inv}s";
                        }
                        else
                        {
                            double sec = (double)exNum / exDen;
                            tags[tag] = sec.ToString("0.#", CultureInfo.InvariantCulture) + "s";
                        }
                    }
                    break;
            }
        }
        return exifSubIfd;
    }

    private static string? ReadAscii(byte[] data, int inlineOffset, uint count, uint offset)
    {
        if (count == 0 || count > 4096) return null;
        int start = count <= 4 ? inlineOffset : (int)offset;
        if (start < 0 || start + count > data.Length) return null;
        return Encoding.UTF8.GetString(data, start, (int)count).TrimEnd('\0');
    }

    private static bool TryReadRational(byte[] data, uint offset, bool le, out uint num, out uint den)
    {
        num = 0; den = 0;
        if (offset + 8 > data.Length) return false;
        num = ReadU32(data, (int)offset, le);
        den = ReadU32(data, (int)offset + 4, le);
        return true;
    }

    private static bool TryReadSRational(byte[] data, uint offset, bool le, out int num, out int den)
    {
        num = 0; den = 0;
        if (offset + 8 > data.Length) return false;
        num = unchecked((int)ReadU32(data, (int)offset, le));
        den = unchecked((int)ReadU32(data, (int)offset + 4, le));
        return true;
    }

    private static ushort ReadU16(byte[] d, int off, bool le) =>
        le ? BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(off, 2))
           : BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(off, 2));

    private static uint ReadU32(byte[] d, int off, bool le) =>
        le ? BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(off, 4))
           : BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
}
