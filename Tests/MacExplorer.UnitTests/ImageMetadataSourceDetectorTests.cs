using System.Buffers.Binary;
using System.Text;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.UnitTests;

public sealed class ImageMetadataSourceDetectorTests
{
    [Fact]
    public void JpegWithXmpOnlyFieldsAndExifLens_MarksOnlyNonExifFields()
    {
        var exifTiff = BuildMiniTiff(
            ifd0Entries: [],
            exifEntries:
            [
                (0xA434, 2, Encoding.ASCII.GetBytes("Sony FE 24-105mm F4 G OSS\0")),
                (0x8822, 3, [3, 0, 0, 0]), // ExposureProgram = 3
                (0x8832, 4, [200, 0, 0, 0]) // RecommendedExposureIndex = 200
            ]);

        const string xmp = """
            <?xpacket begin="" id="W5M0MpCehiHzreSzNTczkc9d"?>
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about=""
                  xmlns:tiff="http://ns.adobe.com/tiff/1.0/"
                  xmlns:xmp="http://ns.adobe.com/xap/1.0/"
                  xmlns:aux="http://ns.adobe.com/exif/1.0/aux/"
                  xmlns:exif="http://ns.adobe.com/exif/1.0/"
                  tiff:Make="SONY"
                  tiff:Model="ILCE-7M2"
                  xmp:CreateDate="2020-06-27T05:34:52"
                  aux:Lens="Sony FE 24-105mm F4 G OSS"
                  exif:ExposureProgram="3">
                  <exif:ISOSpeedRatings><rdf:Seq><rdf:li>200</rdf:li></rdf:Seq></exif:ISOSpeedRatings>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            <?xpacket end="w"?>
            """;

        using var jpeg = BuildJpeg(exifTiff, xmp);
        var xmpOnly = ImageMetadataSourceDetector.DetectXmpOnlyFields(jpeg);

        Assert.Contains(nameof(ImageMetadata.CameraMake), xmpOnly);
        Assert.Contains(nameof(ImageMetadata.CameraModel), xmpOnly);
        Assert.Contains(nameof(ImageMetadata.PhotoTakenDate), xmpOnly);

        // Present in EXIF -> must NOT be tagged as XMP-only.
        Assert.DoesNotContain(nameof(ImageMetadata.LensModel), xmpOnly);
        Assert.DoesNotContain(nameof(ImageMetadata.ExposureProgram), xmpOnly);
        Assert.DoesNotContain(nameof(ImageMetadata.IsoSpeed), xmpOnly);
    }

    [Fact]
    public void JpegWithBothExifAndXmpForSameFields_ReturnsEmpty()
    {
        var exifTiff = BuildMiniTiff(
            ifd0Entries:
            [
                (0x010F, 2, Encoding.ASCII.GetBytes("SONY\0")),
                (0x0110, 2, Encoding.ASCII.GetBytes("ILCE-7M2\0"))
            ],
            exifEntries:
            [
                (0x9003, 2, Encoding.ASCII.GetBytes("2020:06:27 05:34:52\0"))
            ]);

        const string xmp = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about=""
                  xmlns:tiff="http://ns.adobe.com/tiff/1.0/"
                  xmlns:xmp="http://ns.adobe.com/xap/1.0/"
                  tiff:Make="SONY"
                  tiff:Model="ILCE-7M2"
                  xmp:CreateDate="2020-06-27T05:34:52"/>
              </rdf:RDF>
            </x:xmpmeta>
            """;

        using var jpeg = BuildJpeg(exifTiff, xmp);
        var xmpOnly = ImageMetadataSourceDetector.DetectXmpOnlyFields(jpeg);

        Assert.Empty(xmpOnly);
    }

    [Fact]
    public void JpegWithoutXmp_ReturnsEmpty()
    {
        var exifTiff = BuildMiniTiff(
            ifd0Entries: [(0x010F, 2, Encoding.ASCII.GetBytes("Canon\0"))],
            exifEntries: []);

        using var jpeg = BuildJpeg(exifTiff, xmpXml: null);
        Assert.Empty(ImageMetadataSourceDetector.DetectXmpOnlyFields(jpeg));
    }

    [Fact]
    public void PngWithXmpITxtOnly_MarksXmpOnlyFields()
    {
        const string xmp = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about=""
                  xmlns:tiff="http://ns.adobe.com/tiff/1.0/"
                  tiff:Make="FUJIFILM"
                  tiff:Model="X-T5"/>
              </rdf:RDF>
            </x:xmpmeta>
            """;

        using var png = BuildPngWithXmp(xmp);
        var xmpOnly = ImageMetadataSourceDetector.DetectXmpOnlyFields(png);

        Assert.Contains(nameof(ImageMetadata.CameraMake), xmpOnly);
        Assert.Contains(nameof(ImageMetadata.CameraModel), xmpOnly);
    }

    [Fact]
    public void NonImageOrCorruptedStream_ReturnsEmptySafely()
    {
        using var ms = new MemoryStream("not an image at all"u8.ToArray());
        Assert.Empty(ImageMetadataSourceDetector.DetectXmpOnlyFields(ms));
    }

    private static MemoryStream BuildJpeg(byte[]? exifTiff, string? xmpXml)
    {
        var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]); // SOI

        if (exifTiff != null)
        {
            var payload = new byte[6 + exifTiff.Length];
            "Exif\0\0"u8.CopyTo(payload);
            exifTiff.CopyTo(payload, 6);
            WriteApp1(ms, payload);
        }

        if (xmpXml != null)
        {
            var header = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
            var xmlBytes = Encoding.UTF8.GetBytes(xmpXml);
            var payload = new byte[header.Length + xmlBytes.Length];
            header.CopyTo(payload, 0);
            xmlBytes.CopyTo(payload, header.Length);
            WriteApp1(ms, payload);
        }

        ms.Write([0xFF, 0xDA, 0x00, 0x02, 0xFF, 0xD9]); // SOS + EOI
        ms.Position = 0;
        return ms;
    }

    private static void WriteApp1(Stream ms, byte[] payload)
    {
        ms.Write([0xFF, 0xE1]);
        Span<byte> len = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)(payload.Length + 2));
        ms.Write(len);
        ms.Write(payload);
    }

    private static MemoryStream BuildPngWithXmp(string xmpXml)
    {
        var ms = new MemoryStream();
        ms.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        var keyword = "XML:com.adobe.xmp\0"u8.ToArray();
        var xmlBytes = Encoding.UTF8.GetBytes(xmpXml);
        // keyword + compressionFlag(0) + compressionMethod(0) + lang(\0) + translated(\0) + xml
        var payload = new byte[keyword.Length + 4 + xmlBytes.Length];
        keyword.CopyTo(payload, 0);
        xmlBytes.CopyTo(payload, keyword.Length + 4);

        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)payload.Length);
        ms.Write(len);
        ms.Write("iTXt"u8);
        ms.Write(payload);
        ms.Write([0, 0, 0, 0]); // dummy CRC

        ms.Write([0, 0, 0, 0]);
        ms.Write("IEND"u8);
        ms.Write([0, 0, 0, 0]);
        ms.Position = 0;
        return ms;
    }

    private static byte[] BuildMiniTiff(
        (ushort Tag, ushort Type, byte[] Data)[] ifd0Entries,
        (ushort Tag, ushort Type, byte[] Data)[] exifEntries)
    {
        // Little-endian TIFF: header(8) + IFD0 + ExifIFD + overflow data
        var hasExif = exifEntries.Length > 0;
        var ifd0Count = ifd0Entries.Length + (hasExif ? 1 : 0);
        var ifd0Offset = 8;
        var ifd0Size = 2 + ifd0Count * 12 + 4;
        var exifOffset = ifd0Offset + ifd0Size;
        var exifSize = hasExif ? 2 + exifEntries.Length * 12 + 4 : 0;

        var dataArea = new MemoryStream();
        var baseDataOffset = exifOffset + exifSize;

        using var ms = new MemoryStream();
        ms.Write("II"u8);
        WriteU16(ms, 42);
        WriteU32(ms, (uint)ifd0Offset);

        WriteU16(ms, (ushort)ifd0Count);
        foreach (var entry in ifd0Entries)
            WriteIfdEntry(ms, entry.Tag, entry.Type, entry.Data, dataArea, baseDataOffset);
        if (hasExif)
        {
            WriteU16(ms, 0x8769);
            WriteU16(ms, 4);
            WriteU32(ms, 1);
            WriteU32(ms, (uint)exifOffset);
        }
        WriteU32(ms, 0);

        if (hasExif)
        {
            WriteU16(ms, (ushort)exifEntries.Length);
            foreach (var entry in exifEntries)
                WriteIfdEntry(ms, entry.Tag, entry.Type, entry.Data, dataArea, baseDataOffset);
            WriteU32(ms, 0);
        }

        dataArea.WriteTo(ms);
        return ms.ToArray();
    }

    private static void WriteIfdEntry(Stream ms, ushort tag, ushort type, byte[] data, MemoryStream dataArea, int baseDataOffset)
    {
        WriteU16(ms, tag);
        WriteU16(ms, type);
        uint count = type switch
        {
            2 => (uint)data.Length,
            3 => (uint)(data.Length / 2),
            4 => (uint)(data.Length / 4),
            _ => 1
        };
        if (type is 3 or 4 && data.Length == 4) count = 1;
        WriteU32(ms, count);

        if (data.Length <= 4)
        {
            ms.Write(data);
            for (int i = data.Length; i < 4; i++) ms.WriteByte(0);
        }
        else
        {
            uint offset = (uint)(baseDataOffset + dataArea.Length);
            WriteU32(ms, offset);
            dataArea.Write(data);
        }
    }

    [Fact]
    public void CraftedOverflowingTiffAndGpsOffsets_DoNotWrapOrFalselySuppressXmp()
    {
        // Craft TIFF with overflowing IFD0 offset (0xFFFFFFFE).
        var badIfd0 = new byte[12];
        badIfd0[0] = (byte)'I';
        badIfd0[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(badIfd0.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(badIfd0.AsSpan(4), 0xFFFFFFFEu);

        const string xmp = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about=""
                  xmlns:tiff="http://ns.adobe.com/tiff/1.0/"
                  tiff:Make="SONY"/>
              </rdf:RDF>
            </x:xmpmeta>
            """;

        using var badJpeg = BuildJpeg(badIfd0, xmp);
        var badResult = ImageMetadataSourceDetector.DetectXmpOnlyFields(badJpeg);
        Assert.Contains(nameof(ImageMetadata.CameraMake), badResult);

        // Craft valid GPS IFD where Latitude rational offset is 0xFFFFFFE8 (would wrap +24 to 0 under uint32).
        var gpsBuf = new MemoryStream();
        WriteU16(gpsBuf, 1); // 1 entry
        WriteU16(gpsBuf, 0x0002); // GPSLatitude
        WriteU16(gpsBuf, 5); // RATIONAL
        WriteU32(gpsBuf, 3); // 3 rationals
        WriteU32(gpsBuf, 0xFFFFFFE8u); // overflowing offset
        WriteU32(gpsBuf, 0); // next IFD

        // Header(8) + IFD0(2 + 12 + 4 = 18) = 26 -> GPS IFD starts at offset 26
        var tiff = new MemoryStream();
        tiff.Write([(byte)'I', (byte)'I']);
        WriteU16(tiff, 42);
        WriteU32(tiff, 8);
        WriteU16(tiff, 1); // IFD0 entry count
        WriteU16(tiff, 0x8825); // GPSInfoIFDPointer
        WriteU16(tiff, 4); // LONG
        WriteU32(tiff, 1);
        WriteU32(tiff, 26);
        WriteU32(tiff, 0);
        tiff.Write(gpsBuf.ToArray());

        const string gpsXmp = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about=""
                  xmlns:exif="http://ns.adobe.com/exif/1.0/"
                  exif:GPSLatitude="31,13.8N"/>
              </rdf:RDF>
            </x:xmpmeta>
            """;

        using var gpsJpeg = BuildJpeg(tiff.ToArray(), gpsXmp);
        var gpsResult = ImageMetadataSourceDetector.DetectXmpOnlyFields(gpsJpeg);
        Assert.Contains(nameof(ImageMetadata.Latitude), gpsResult);
    }

    private static void WriteU16(Stream ms, ushort v)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buf, v);
        ms.Write(buf);
    }

    private static void WriteU32(Stream ms, uint v)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, v);
        ms.Write(buf);
    }
}
