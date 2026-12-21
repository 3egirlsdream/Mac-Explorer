using System.Buffers.Binary;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using MacExplorer.Models;

namespace MacExplorer.Services.Impl;

/// <summary>
/// Detects image metadata fields that exist in embedded XMP packets but are absent from
/// standard EXIF tags (IFD0, Exif SubIFD, GPS SubIFD). Zero-reflection and NativeAOT-safe.
/// </summary>
internal static class ImageMetadataSourceDetector
{
    private const int MaxHeaderScanBytes = 2 * 1024 * 1024;
    private const int MaxXmpBytes = 1024 * 1024;

    private static readonly byte[] ExifHeader = "Exif\0\0"u8.ToArray();
    private static readonly byte[] XmpApp1Header = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
    private static readonly byte[] PngSignature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] PngXmpKeyword = "XML:com.adobe.xmp\0"u8.ToArray();

    private const string NsRdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private const string NsTiff = "http://ns.adobe.com/tiff/1.0/";
    private const string NsExif = "http://ns.adobe.com/exif/1.0/";
    private const string NsExifEx = "http://cipa.jp/exif/1.0/";
    private const string NsAux = "http://ns.adobe.com/exif/1.0/aux/";
    private const string NsXmp = "http://ns.adobe.com/xap/1.0/";
    private const string NsPhotoshop = "http://ns.adobe.com/photoshop/1.0/";

    public static HashSet<string> DetectXmpOnlyFields(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new HashSet<string>(StringComparer.Ordinal);

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return DetectXmpOnlyFields(fs);
        }
        catch
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    internal static HashSet<string> DetectXmpOnlyFields(Stream stream)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (!TryExtractMetadataBlocks(stream, out var exifTiff, out var xmpXml))
                return result;

            if (string.IsNullOrWhiteSpace(xmpXml))
                return result;

            var xmpFields = CollectXmpFields(xmpXml);
            if (xmpFields.Count == 0)
                return result;

            if (exifTiff is { Length: >= 8 })
            {
                var exifFields = CollectExifFields(exifTiff);
                xmpFields.ExceptWith(exifFields);
            }

            return xmpFields;
        }
        catch
        {
            return result;
        }
    }

    private static bool TryExtractMetadataBlocks(Stream stream, out byte[]? exifTiff, out string? xmpXml)
    {
        exifTiff = null;
        xmpXml = null;

        Span<byte> head = stackalloc byte[12];
        var read = ReadFully(stream, head);
        if (read < 8)
            return false;

        // Direct TIFF / DNG (II*\0 or MM\0*)
        if ((head[0] == 'I' && head[1] == 'I' && head[2] == 42 && head[3] == 0) ||
            (head[0] == 'M' && head[1] == 'M' && head[2] == 0 && head[3] == 42))
        {
            stream.Position = 0;
            var max = (int)Math.Min(stream.Length, MaxHeaderScanBytes);
            var buf = new byte[max];
            var actual = ReadFully(stream, buf);
            if (actual < 8) return false;
            if (actual < max) Array.Resize(ref buf, actual);
            exifTiff = buf;
            xmpXml = ExtractXmpFromTiff(buf);
            return true;
        }

        // JPEG (FF D8)
        if (head[0] == 0xFF && head[1] == 0xD8)
        {
            ExtractFromJpeg(stream, out exifTiff, out xmpXml);
            return true;
        }

        // PNG
        if (head[..8].SequenceEqual(PngSignature))
        {
            ExtractFromPng(stream, out exifTiff, out xmpXml);
            return true;
        }

        // WebP (RIFF .... WEBP)
        if (read >= 12 &&
            head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F' &&
            head[8] == 'W' && head[9] == 'E' && head[10] == 'B' && head[11] == 'P')
        {
            ExtractFromWebP(stream, out exifTiff, out xmpXml);
            return true;
        }

        return false;
    }

    private static void ExtractFromJpeg(Stream stream, out byte[]? exifTiff, out string? xmpXml)
    {
        exifTiff = null;
        xmpXml = null;
        stream.Position = 2;
        var limit = Math.Min(stream.Length, MaxHeaderScanBytes);
        Span<byte> header = stackalloc byte[2];

        while (stream.Position < limit && (exifTiff == null || xmpXml == null))
        {
            int b = stream.ReadByte();
            if (b < 0) break;
            if (b != 0xFF) break;

            int kind = stream.ReadByte();
            while (kind == 0xFF)
                kind = stream.ReadByte();
            if (kind < 0) break;

            // SOS or EOI terminates JPEG metadata headers.
            if (kind == 0xDA || kind == 0xD9) break;
            // Standalone markers with no payload length.
            if (kind == 0x01 || kind == 0xD8 || (kind >= 0xD0 && kind <= 0xD7)) continue;

            if (ReadFully(stream, header) < 2) break;
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(header) - 2;
            if (segLen < 0 || stream.Position + segLen > stream.Length) break;

            if (kind == 0xE1 && segLen >= ExifHeader.Length && segLen <= MaxXmpBytes)
            {
                var seg = new byte[segLen];
                if (ReadFully(stream, seg) < segLen) break;

                if (exifTiff == null && seg.AsSpan().StartsWith(ExifHeader))
                {
                    exifTiff = seg[ExifHeader.Length..];
                }
                else if (xmpXml == null && seg.Length > XmpApp1Header.Length && seg.AsSpan().StartsWith(XmpApp1Header))
                {
                    xmpXml = Encoding.UTF8.GetString(seg, XmpApp1Header.Length, seg.Length - XmpApp1Header.Length);
                }
            }
            else
            {
                stream.Position += segLen;
            }
        }
    }

    private static void ExtractFromWebP(Stream stream, out byte[]? exifTiff, out string? xmpXml)
    {
        exifTiff = null;
        xmpXml = null;
        stream.Position = 12;
        Span<byte> chunk = stackalloc byte[8];

        while (stream.Position + 8 <= stream.Length && (exifTiff == null || xmpXml == null))
        {
            if (ReadFully(stream, chunk) < 8) break;
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..8]);
            long paddedSize = (long)size + (size & 1u);
            if (stream.Position + size > stream.Length) break;

            if (exifTiff == null && chunk[0] == 'E' && chunk[1] == 'X' && chunk[2] == 'I' && chunk[3] == 'F'
                && size >= 8 && size <= MaxHeaderScanBytes)
            {
                var data = new byte[size];
                if (ReadFully(stream, data) < size) break;
                exifTiff = data.AsSpan().StartsWith(ExifHeader) ? data[ExifHeader.Length..] : data;
                if ((size & 1) == 1 && stream.Position < stream.Length) stream.Position++;
            }
            else if (xmpXml == null && chunk[0] == 'X' && chunk[1] == 'M' && chunk[2] == 'P' && chunk[3] == ' '
                && size > 0 && size <= MaxXmpBytes)
            {
                var data = new byte[size];
                if (ReadFully(stream, data) < size) break;
                xmpXml = Encoding.UTF8.GetString(data);
                if ((size & 1) == 1 && stream.Position < stream.Length) stream.Position++;
            }
            else
            {
                stream.Position += paddedSize;
            }
        }
    }

    private static void ExtractFromPng(Stream stream, out byte[]? exifTiff, out string? xmpXml)
    {
        exifTiff = null;
        xmpXml = null;
        stream.Position = 8;
        Span<byte> chunk = stackalloc byte[8];

        while (stream.Position + 12 <= stream.Length && (exifTiff == null || xmpXml == null))
        {
            if (ReadFully(stream, chunk) < 8) break;
            uint len = BinaryPrimitives.ReadUInt32BigEndian(chunk[..4]);
            if (stream.Position + len + 4 > stream.Length) break;

            if (chunk[4] == 'I' && chunk[5] == 'E' && chunk[6] == 'N' && chunk[7] == 'D')
                break;

            if (exifTiff == null && chunk[4] == 'e' && chunk[5] == 'X' && chunk[6] == 'I' && chunk[7] == 'f'
                && len >= 8 && len <= MaxHeaderScanBytes)
            {
                var data = new byte[len];
                if (ReadFully(stream, data) < len) break;
                exifTiff = data.AsSpan().StartsWith(ExifHeader) ? data[ExifHeader.Length..] : data;
                stream.Position += 4; // CRC
            }
            else if (xmpXml == null && chunk[4] == 'i' && chunk[5] == 'T' && chunk[6] == 'X' && chunk[7] == 't'
                && len > PngXmpKeyword.Length + 4 && len <= MaxXmpBytes)
            {
                var data = new byte[len];
                if (ReadFully(stream, data) < len) break;
                stream.Position += 4; // CRC
                if (data.AsSpan().StartsWith(PngXmpKeyword))
                {
                    int idx = PngXmpKeyword.Length;
                    byte compressionFlag = data[idx++];
                    idx++; // compressionMethod
                    if (compressionFlag == 0)
                    {
                        // Skip languageTag\0 and translatedKeyword\0
                        while (idx < data.Length && data[idx] != 0) idx++;
                        idx++;
                        while (idx < data.Length && data[idx] != 0) idx++;
                        idx++;
                        if (idx < data.Length)
                            xmpXml = Encoding.UTF8.GetString(data, idx, data.Length - idx);
                    }
                }
            }
            else
            {
                stream.Position += len + 4; // data + CRC
            }
        }
    }

    private static string? ExtractXmpFromTiff(byte[] data)
    {
        if (data.Length < 8) return null;
        bool le = data[0] == 'I' && data[1] == 'I';
        if (!le && !(data[0] == 'M' && data[1] == 'M')) return null;

        uint ifd0 = ReadU32(data, 4, le);
        if ((ulong)ifd0 + 2 > (ulong)data.Length) return null;
        ushort count = ReadU16(data, (int)ifd0, le);
        int pos = (int)ifd0 + 2;
        for (int i = 0; i < count && pos + 12 <= data.Length; i++, pos += 12)
        {
            ushort tag = ReadU16(data, pos, le);
            if (tag != 0x02BC) continue; // XMLPacket
            ushort type = ReadU16(data, pos + 2, le);
            uint num = ReadU32(data, pos + 4, le);
            uint valOrOff = ReadU32(data, pos + 8, le);
            if ((type == 1 || type == 7) && num > 0 && num <= MaxXmpBytes)
            {
                int start = num <= 4 ? pos + 8 : (int)valOrOff;
                if (start >= 0 && start + num <= data.Length)
                    return Encoding.UTF8.GetString(data, start, (int)num);
            }
        }
        return null;
    }

    private static HashSet<string> CollectExifFields(byte[] data)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        bool le = data[0] == 'I' && data[1] == 'I';
        if (!le && !(data[0] == 'M' && data[1] == 'M')) return fields;

        uint ifd0 = ReadU32(data, 4, le);
        var (exifSubIfd, gpsSubIfd) = ParseStandardIfd(data, ifd0, le, fields);
        if (exifSubIfd > 0 && exifSubIfd != ifd0)
            ParseStandardIfd(data, exifSubIfd, le, fields);
        if (gpsSubIfd > 0 && gpsSubIfd != ifd0)
            ParseGpsIfd(data, gpsSubIfd, le, fields);
        return fields;
    }

    private static (uint ExifSubIfd, uint GpsSubIfd) ParseStandardIfd(byte[] data, uint offset, bool le, HashSet<string> fields)
    {
        if ((ulong)offset + 2 > (ulong)data.Length) return (0, 0);
        ushort count = ReadU16(data, (int)offset, le);
        uint exifSubIfd = 0;
        uint gpsSubIfd = 0;
        int pos = (int)offset + 2;

        for (int i = 0; i < count && pos + 12 <= data.Length; i++, pos += 12)
        {
            ushort tag = ReadU16(data, pos, le);
            ushort type = ReadU16(data, pos + 2, le);
            uint num = ReadU32(data, pos + 4, le);
            uint valOrOff = ReadU32(data, pos + 8, le);

            switch (tag)
            {
                case 0x8769:
                    exifSubIfd = valOrOff;
                    break;
                case 0x8825:
                    gpsSubIfd = valOrOff;
                    break;
                case 0x010F: // Make
                    if (HasNonEmptyAscii(data, pos + 8, type, num, valOrOff))
                        fields.Add(nameof(ImageMetadata.CameraMake));
                    break;
                case 0x0110: // Model
                    if (HasNonEmptyAscii(data, pos + 8, type, num, valOrOff))
                        fields.Add(nameof(ImageMetadata.CameraModel));
                    break;
                case 0xA434: // LensModel
                    if (HasNonEmptyAscii(data, pos + 8, type, num, valOrOff))
                        fields.Add(nameof(ImageMetadata.LensModel));
                    break;
                case 0x0132: // DateTime
                case 0x9003: // DateTimeOriginal
                case 0x9004: // DateTimeDigitized
                    if (HasNonEmptyAscii(data, pos + 8, type, num, valOrOff))
                        fields.Add(nameof(ImageMetadata.PhotoTakenDate));
                    break;
                case 0x920A: // FocalLength
                    if (HasPositiveRational(data, type, valOrOff, le))
                        fields.Add(nameof(ImageMetadata.FocalLength));
                    break;
                case 0xA405: // FocalLengthIn35mmFilm
                    if (HasPositiveInteger(data, pos + 8, type, num, valOrOff, le))
                        fields.Add(nameof(ImageMetadata.FocalLength));
                    break;
                case 0x829D: // FNumber
                    if (HasPositiveRational(data, type, valOrOff, le))
                        fields.Add(nameof(ImageMetadata.Aperture));
                    break;
                case 0x9202: // ApertureValue
                    if (HasValidRational(data, type, valOrOff, le))
                        fields.Add(nameof(ImageMetadata.Aperture));
                    break;
                case 0x829A: // ExposureTime
                    if (HasPositiveRational(data, type, valOrOff, le))
                        fields.Add(nameof(ImageMetadata.ExposureTime));
                    break;
                case 0x9201: // ShutterSpeedValue
                    if (HasValidSRational(data, type, valOrOff, le))
                        fields.Add(nameof(ImageMetadata.ExposureTime));
                    break;
                case 0x8827: // ISOSpeedRatings / PhotographicSensitivity
                case 0x8832: // RecommendedExposureIndex
                case 0x8833: // ISOSpeed
                    if (HasPositiveInteger(data, pos + 8, type, num, valOrOff, le))
                        fields.Add(nameof(ImageMetadata.IsoSpeed));
                    break;
                case 0xA403: // WhiteBalance
                    if (num >= 1) fields.Add(nameof(ImageMetadata.WhiteBalance));
                    break;
                case 0x9209: // Flash
                    if (num >= 1) fields.Add(nameof(ImageMetadata.Flash));
                    break;
                case 0x8822: // ExposureProgram
                    if (num >= 1) fields.Add(nameof(ImageMetadata.ExposureProgram));
                    break;
                case 0x9207: // MeteringMode
                    if (num >= 1) fields.Add(nameof(ImageMetadata.MeteringMode));
                    break;
                case 0xA001: // ColorSpace
                    if (num >= 1) fields.Add(nameof(ImageMetadata.ColorSpace));
                    break;
            }
        }

        return (exifSubIfd, gpsSubIfd);
    }

    private static void ParseGpsIfd(byte[] data, uint offset, bool le, HashSet<string> fields)
    {
        if ((ulong)offset + 2 > (ulong)data.Length) return;
        ushort count = ReadU16(data, (int)offset, le);
        int pos = (int)offset + 2;

        for (int i = 0; i < count && pos + 12 <= data.Length; i++, pos += 12)
        {
            ushort tag = ReadU16(data, pos, le);
            ushort type = ReadU16(data, pos + 2, le);
            uint num = ReadU32(data, pos + 4, le);
            uint valOrOff = ReadU32(data, pos + 8, le);

            switch (tag)
            {
                case 0x0002: // GPSLatitude (3 rationals)
                    if (type == 5 && num >= 3 && (ulong)valOrOff + 24 <= (ulong)data.Length)
                        fields.Add(nameof(ImageMetadata.Latitude));
                    break;
                case 0x0004: // GPSLongitude (3 rationals)
                    if (type == 5 && num >= 3 && (ulong)valOrOff + 24 <= (ulong)data.Length)
                        fields.Add(nameof(ImageMetadata.Longitude));
                    break;
                case 0x0006: // GPSAltitude (rational)
                    if (HasValidRational(data, type, valOrOff, le))
                        fields.Add(nameof(ImageMetadata.Altitude));
                    break;
            }
        }
    }

    private static HashSet<string> CollectXmpFields(string rawXmp)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        var xml = TrimXmpPacket(rawXmp);
        if (string.IsNullOrWhiteSpace(xml)) return fields;

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true
            };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            var doc = XDocument.Load(reader, LoadOptions.None);
            var rdfDescName = XName.Get("Description", NsRdf);

            foreach (var desc in doc.Descendants(rdfDescName))
            {
                foreach (var attr in desc.Attributes())
                {
                    if (attr.IsNamespaceDeclaration || string.IsNullOrWhiteSpace(attr.Value))
                        continue;
                    if (MapXmpField(attr.Name.NamespaceName, attr.Name.LocalName) is { } field)
                        fields.Add(field);
                }

                foreach (var el in desc.Elements())
                {
                    if (MapXmpField(el.Name.NamespaceName, el.Name.LocalName) is not { } field)
                        continue;
                    if (!string.IsNullOrWhiteSpace(el.Value) || el.HasAttributes || el.HasElements)
                        fields.Add(field);
                }
            }
        }
        catch
        {
            // Ignore malformed XMP packets.
        }

        return fields;
    }

    private static string? TrimXmpPacket(string raw)
    {
        var trimmed = raw.Trim('\0', ' ', '\t', '\r', '\n', '\uFEFF');
        int start = trimmed.IndexOf("<x:xmpmeta", StringComparison.Ordinal);
        if (start < 0) start = trimmed.IndexOf("<rdf:RDF", StringComparison.Ordinal);
        if (start < 0) return null;

        int end = trimmed.LastIndexOf("</x:xmpmeta>", StringComparison.Ordinal);
        if (end >= start)
            return trimmed[start..(end + "</x:xmpmeta>".Length)];

        end = trimmed.LastIndexOf("</rdf:RDF>", StringComparison.Ordinal);
        if (end >= start)
            return trimmed[start..(end + "</rdf:RDF>".Length)];

        return null;
    }

    private static string? MapXmpField(string ns, string localName)
    {
        if (ns == NsTiff)
        {
            return localName switch
            {
                "Make" => nameof(ImageMetadata.CameraMake),
                "Model" => nameof(ImageMetadata.CameraModel),
                _ => null
            };
        }

        if (ns == NsAux)
        {
            return localName switch
            {
                "Lens" => nameof(ImageMetadata.LensModel),
                _ => null
            };
        }

        if (ns == NsExifEx)
        {
            return localName switch
            {
                "LensModel" => nameof(ImageMetadata.LensModel),
                "PhotographicSensitivity" or "RecommendedExposureIndex" or "ISOSpeed" => nameof(ImageMetadata.IsoSpeed),
                _ => null
            };
        }

        if (ns == NsExif)
        {
            return localName switch
            {
                "FocalLength" or "FocalLengthIn35mmFilm" => nameof(ImageMetadata.FocalLength),
                "FNumber" or "ApertureValue" => nameof(ImageMetadata.Aperture),
                "ExposureTime" or "ShutterSpeedValue" => nameof(ImageMetadata.ExposureTime),
                "ISOSpeedRatings" => nameof(ImageMetadata.IsoSpeed),
                "WhiteBalance" => nameof(ImageMetadata.WhiteBalance),
                "Flash" => nameof(ImageMetadata.Flash),
                "ExposureProgram" => nameof(ImageMetadata.ExposureProgram),
                "MeteringMode" => nameof(ImageMetadata.MeteringMode),
                "ColorSpace" => nameof(ImageMetadata.ColorSpace),
                "DateTimeOriginal" or "DateTimeDigitized" => nameof(ImageMetadata.PhotoTakenDate),
                "GPSLatitude" => nameof(ImageMetadata.Latitude),
                "GPSLongitude" => nameof(ImageMetadata.Longitude),
                "GPSAltitude" => nameof(ImageMetadata.Altitude),
                _ => null
            };
        }

        if (ns == NsXmp && localName == "CreateDate")
            return nameof(ImageMetadata.PhotoTakenDate);

        if (ns == NsPhotoshop && localName == "DateCreated")
            return nameof(ImageMetadata.PhotoTakenDate);

        return null;
    }

    private static bool HasNonEmptyAscii(byte[] data, int inlineOffset, ushort type, uint count, uint offset)
    {
        if (type != 2 || count == 0 || count > 4096) return false;
        int start = count <= 4 ? inlineOffset : (int)offset;
        if (start < 0 || start + count > data.Length) return false;
        var text = Encoding.UTF8.GetString(data, start, (int)count).Trim('\0', ' ', '\t', '\r', '\n');
        return text.Length > 0;
    }

    private static bool HasPositiveInteger(byte[] data, int inlineOffset, ushort type, uint count, uint offset, bool le)
    {
        if (count == 0) return false;
        if (type == 3) // SHORT
        {
            ushort v = count == 1 ? ReadU16(data, inlineOffset, le)
                : ((ulong)offset + 2 <= (ulong)data.Length ? ReadU16(data, (int)offset, le) : (ushort)0);
            return v > 0;
        }
        if (type == 4) // LONG
        {
            uint v = count == 1 ? ReadU32(data, inlineOffset, le)
                : ((ulong)offset + 4 <= (ulong)data.Length ? ReadU32(data, (int)offset, le) : 0u);
            return v > 0;
        }
        return false;
    }

    private static bool HasPositiveRational(byte[] data, ushort type, uint offset, bool le)
    {
        if (type != 5 || (ulong)offset + 8 > (ulong)data.Length) return false;
        uint num = ReadU32(data, (int)offset, le);
        uint den = ReadU32(data, (int)offset + 4, le);
        return num > 0 && den > 0;
    }

    private static bool HasValidRational(byte[] data, ushort type, uint offset, bool le)
    {
        if (type != 5 || (ulong)offset + 8 > (ulong)data.Length) return false;
        return ReadU32(data, (int)offset + 4, le) > 0;
    }

    private static bool HasValidSRational(byte[] data, ushort type, uint offset, bool le)
    {
        if (type != 10 || (ulong)offset + 8 > (ulong)data.Length) return false;
        return unchecked((int)ReadU32(data, (int)offset + 4, le)) != 0;
    }

    private static int ReadFully(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer[total..]);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static ushort ReadU16(byte[] d, int off, bool le) =>
        le ? BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(off, 2))
           : BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(off, 2));

    private static uint ReadU32(byte[] d, int off, bool le) =>
        le ? BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(off, 4))
           : BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));
}
