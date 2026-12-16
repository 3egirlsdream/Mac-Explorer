using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using MacExplorer.FileConversion.Plugin;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using SkiaSharp;
using Xunit;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace MacExplorer.Tests;

[Trait("Area", "FileConversion")]
public sealed class FileConversionExpansionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fkfinder-conv-exp-" + Guid.NewGuid().ToString("N"));

    public FileConversionExpansionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static FileConversionService NativeService(TimeSpan? timeout = null)
    {
        var helper = Path.Combine(PluginTestEnvironment.Repository, "Plugins", "FileConversion", "bin",
            PluginTestEnvironment.Configuration, "net10.0", "osx-arm64", "MacExplorer.FileConversion");
        if (!File.Exists(helper))
            helper = Path.Combine(PluginTestEnvironment.ApplicationOutput, "MacExplorer.FileConversion");
        Assert.True(File.Exists(helper), $"Native helper not found at {helper}");
        return new FileConversionService(helper, timeout ?? TimeSpan.FromSeconds(60));
    }

    private string CreateSamplePng(string name, int width, int height, SKColor color, string? label = null)
    {
        var path = Path.Combine(_root, name);
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        var canvas = surface.Canvas;
        canvas.Clear(color);
        if (!string.IsNullOrEmpty(label))
        {
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, Math.Max(24, height / 6f));
            canvas.DrawText(label, 24, height / 2f, SKTextAlign.Left, font, paint);
        }
        using var img = surface.Snapshot();
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
        return path;
    }

    private string CreateSampleWav(string name, double seconds = 1.0)
    {
        var path = Path.Combine(_root, name);
        const int sampleRate = 44100;
        const short channels = 2;
        const short bitsPerSample = 16;
        var sampleCount = (int)(sampleRate * seconds);
        var dataSize = sampleCount * channels * (bitsPerSample / 8);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);
        for (var i = 0; i < sampleCount; i++)
        {
            var sample = (short)(Math.Sin(2 * Math.PI * 440.0 * i / sampleRate) * 12000);
            bw.Write(sample);
            bw.Write(sample);
        }
        return path;
    }

    private async Task<string> CreateSampleMovAsync(string name, double seconds = 1.2, bool includeAudio = true)
    {
        var output = Path.Combine(_root, name);
        var scriptPath = Path.Combine(_root, "make-mov.swift");
        var script = """
            import AVFoundation
            import CoreGraphics
            import CoreMedia
            import Foundation

            let outputURL = URL(fileURLWithPath: CommandLine.arguments[1])
            let durationSec = Double(CommandLine.arguments[2]) ?? 1.2
            let includeAudio = (CommandLine.arguments.count > 3 ? CommandLine.arguments[3] : "true") == "true"
            try? FileManager.default.removeItem(at: outputURL)

            let writer = try AVAssetWriter(outputURL: outputURL, fileType: .mov)
            let width = 320, height = 240, fps: Int32 = 15
            let videoInput = AVAssetWriterInput(mediaType: .video, outputSettings: [
                AVVideoCodecKey: AVVideoCodecType.h264,
                AVVideoWidthKey: width,
                AVVideoHeightKey: height
            ])
            let adaptor = AVAssetWriterInputPixelBufferAdaptor(assetWriterInput: videoInput, sourcePixelBufferAttributes: [
                kCVPixelBufferPixelFormatTypeKey as String: Int(kCVPixelFormatType_32ARGB),
                kCVPixelBufferWidthKey as String: width,
                kCVPixelBufferHeightKey as String: height
            ])
            writer.add(videoInput)

            var audioInput: AVAssetWriterInput?
            if includeAudio {
                let ai = AVAssetWriterInput(mediaType: .audio, outputSettings: [
                    AVFormatIDKey: kAudioFormatLinearPCM,
                    AVSampleRateKey: 44100,
                    AVNumberOfChannelsKey: 1,
                    AVLinearPCMBitDepthKey: 16,
                    AVLinearPCMIsFloatKey: false,
                    AVLinearPCMIsBigEndianKey: false,
                    AVLinearPCMIsNonInterleaved: false
                ])
                writer.add(ai)
                audioInput = ai
            }

            writer.startWriting()
            writer.startSession(atSourceTime: .zero)

            let totalFrames = max(5, Int(durationSec * Double(fps)))
            let sampleRate = 44100
            let samplesPerFrame = sampleRate / Int(fps)
            var asbd = AudioStreamBasicDescription(
                mSampleRate: Double(sampleRate), mFormatID: kAudioFormatLinearPCM,
                mFormatFlags: kAudioFormatFlagIsSignedInteger | kAudioFormatFlagIsPacked,
                mBytesPerPacket: 2, mFramesPerPacket: 1, mBytesPerFrame: 2,
                mChannelsPerFrame: 1, mBitsPerChannel: 16, mReserved: 0)
            var formatDesc: CMAudioFormatDescription?
            CMAudioFormatDescriptionCreate(allocator: kCFAllocatorDefault, asbd: &asbd, layoutSize: 0, layout: nil, magicCookieSize: 0, magicCookie: nil, extensions: nil, formatDescriptionOut: &formatDesc)

            for i in 0..<totalFrames {
                while !videoInput.isReadyForMoreMediaData { Thread.sleep(forTimeInterval: 0.005) }
                var pb: CVPixelBuffer?
                CVPixelBufferCreate(kCFAllocatorDefault, width, height, kCVPixelFormatType_32ARGB, nil, &pb)
                if let buffer = pb {
                    CVPixelBufferLockBaseAddress(buffer, [])
                    if let base = CVPixelBufferGetBaseAddress(buffer) {
                        let color = UInt8((i * 15) % 255)
                        memset(base, Int32(color), width * height * 4)
                    }
                    CVPixelBufferUnlockBaseAddress(buffer, [])
                    adaptor.append(buffer, withPresentationTime: CMTime(value: CMTimeValue(i), timescale: fps))
                }
                if let ai = audioInput, let desc = formatDesc {
                    var samples = [Int16](repeating: 0, count: samplesPerFrame)
                    let baseSample = i * samplesPerFrame
                    for s in 0..<samplesPerFrame {
                        samples[s] = Int16(sin(2.0 * .pi * 440.0 * Double(baseSample + s) / Double(sampleRate)) * 8000.0)
                    }
                    var blockBuf: CMBlockBuffer?
                    let byteCount = samplesPerFrame * 2
                    CMBlockBufferCreateWithMemoryBlock(allocator: kCFAllocatorDefault, memoryBlock: nil, blockLength: byteCount, blockAllocator: kCFAllocatorDefault, customBlockSource: nil, offsetToData: 0, dataLength: byteCount, flags: 0, blockBufferOut: &blockBuf)
                    if let bb = blockBuf {
                        samples.withUnsafeBytes { raw in _ = CMBlockBufferReplaceDataBytes(with: raw.baseAddress!, blockBuffer: bb, offsetIntoDestination: 0, dataLength: byteCount) }
                        var sampleBuf: CMSampleBuffer?
                        var timing = CMSampleTimingInfo(duration: CMTime(value: 1, timescale: Int32(sampleRate)), presentationTimeStamp: CMTime(value: CMTimeValue(baseSample), timescale: Int32(sampleRate)), decodeTimeStamp: .invalid)
                        CMSampleBufferCreate(allocator: kCFAllocatorDefault, dataBuffer: bb, dataReady: true, makeDataReadyCallback: nil, refcon: nil, formatDescription: desc, sampleCount: samplesPerFrame, sampleTimingEntryCount: 1, sampleTimingArray: &timing, sampleSizeEntryCount: 0, sampleSizeArray: nil, sampleBufferOut: &sampleBuf)
                        if let sb = sampleBuf {
                            while !ai.isReadyForMoreMediaData { Thread.sleep(forTimeInterval: 0.005) }
                            ai.append(sb)
                        }
                    }
                }
            }
            videoInput.markAsFinished()
            audioInput?.markAsFinished()

            let sem = DispatchSemaphore(value: 0)
            writer.finishWriting { sem.signal() }
            sem.wait()
            if writer.status != .completed { fputs("failed\n", stderr); exit(1) }
            """;
        await File.WriteAllTextAsync(scriptPath, script, TestContext.Current.CancellationToken);
        var psi = new ProcessStartInfo("/usr/bin/swift", $"\"{scriptPath}\" \"{output}\" {seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)} {(includeAudio ? "true" : "false")}")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        var err = await proc.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await proc.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(proc.ExitCode == 0 && File.Exists(output), $"Failed to create sample MOV: {err}");
        return output;
    }

    // ────────────────────────── Direction A: Images ──────────────────────────

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task ImageFullFormatConversionsQualityResizeAndIconsWork()
    {
        var service = NativeService();
        var ct = TestContext.Current.CancellationToken;
        var sourcePng = CreateSamplePng("hero.png", 320, 160, new SKColor(40, 120, 220));

        // PNG -> WebP / HEIC / TIFF / JPG (low vs high quality)
        var webpRes = await service.ConvertAsync(new(sourcePng, FileConversionFormat.Webp)
        {
            Options = new() { Quality = 80, ResizeMode = "scale", ScalePercent = 50 }
        }, Path.Combine(_root, "out-webp"), ct);
        using (var codec = SKCodec.Create(webpRes.OutputPath))
        {
            Assert.NotNull(codec);
            Assert.Equal(SKEncodedImageFormat.Webp, codec.EncodedFormat);
            Assert.Equal(160, codec.Info.Width);
            Assert.Equal(80, codec.Info.Height);
        }

        var heicRes = await service.ConvertAsync(new(sourcePng, FileConversionFormat.Heic)
        {
            Options = new() { Quality = 85, ResizeMode = "max-edge", MaxEdge = 160 }
        }, Path.Combine(_root, "out-heic"), ct);
        Assert.Equal(new ConversionImageSize(160, 80), await service.GetImageSizeAsync(heicRes.OutputPath, ct));

        // HEIC -> JPG with quality comparison
        var jpgHigh = await service.ConvertAsync(new(heicRes.OutputPath, FileConversionFormat.Jpg)
        {
            Options = new() { Quality = 95, StripMetadata = true }
        }, Path.Combine(_root, "out-jpg-hi"), ct);
        var jpgLow = await service.ConvertAsync(new(heicRes.OutputPath, FileConversionFormat.Jpg)
        {
            Options = new() { Quality = 20, StripMetadata = true }
        }, Path.Combine(_root, "out-jpg-lo"), ct);
        Assert.True(new FileInfo(jpgLow.OutputPath).Length <= new FileInfo(jpgHigh.OutputPath).Length);

        var tiffRes = await service.ConvertAsync(new(sourcePng, FileConversionFormat.Tiff), Path.Combine(_root, "out-tiff"), ct);
        Assert.True(new FileInfo(tiffRes.OutputPath).Length > 0);

        // ICO container structure verification
        var icoRes = await service.ConvertAsync(new(sourcePng, FileConversionFormat.Ico), Path.Combine(_root, "out-ico"), ct);
        var icoBytes = await File.ReadAllBytesAsync(icoRes.OutputPath, ct);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(icoBytes.AsSpan(0, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(icoBytes.AsSpan(2, 2)));
        Assert.Equal(6, BinaryPrimitives.ReadUInt16LittleEndian(icoBytes.AsSpan(4, 2)));

        // ICNS container structure verification
        var icnsRes = await service.ConvertAsync(new(sourcePng, FileConversionFormat.Icns), Path.Combine(_root, "out-icns"), ct);
        var icnsBytes = await File.ReadAllBytesAsync(icnsRes.OutputPath, ct);
        Assert.Equal("icns", Encoding.ASCII.GetString(icnsBytes, 0, 4));
        Assert.Equal((uint)icnsBytes.Length, BinaryPrimitives.ReadUInt32BigEndian(icnsBytes.AsSpan(4, 4)));
    }

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task BatchImageConversionViaPluginProducesAllOutputsAndReportsTaskPanel()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = CreateSamplePng("batch-a.png", 64, 64, SKColors.Red);
        var b = CreateSamplePng("batch-b.png", 64, 64, SKColors.Green);
        var work = Path.Combine(_root, "plugin-work");
        Directory.CreateDirectory(work);

        var plugin = new ConversionPlugin();
        var invocation = new PluginInvocation("batch-img", "to-webp", [new PluginFile(a), new PluginFile(b)], work);
        var progressReports = new List<PluginProgress>();
        var result = await plugin.ExecuteAsync(invocation, new SyncProgress<PluginProgress>(progressReports.Add), ct);
        Assert.Equal(2, result.Outputs.Length);
        Assert.Contains(progressReports, p => p.ShowInTaskPanel);

        var committed = await PluginOutputCommitter.CommitAsync(result.Outputs, invocation.Files, work, ct);
        Assert.Equal(2, committed.Length);
        Assert.All(committed, p => Assert.True(p.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) && new FileInfo(p).Length > 0));
    }

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task StripMetadataRemovesGpsExifFromExportedJpeg()
    {
        var ct = TestContext.Current.CancellationToken;
        var sourceWithGps = Path.Combine(_root, "gps.jpg");
        var scriptPath = Path.Combine(_root, "make-gps-jpg.swift");
        await File.WriteAllTextAsync(scriptPath, """
            import CoreGraphics
            import ImageIO
            import UniformTypeIdentifiers
            import Foundation
            let out = URL(fileURLWithPath: CommandLine.arguments[1])
            let ctx = CGContext(data: nil, width: 64, height: 64, bitsPerComponent: 8, bytesPerRow: 0,
                                space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
            ctx.setFillColor(red: 0.2, green: 0.5, blue: 0.8, alpha: 1)
            ctx.fill(CGRect(x: 0, y: 0, width: 64, height: 64))
            let img = ctx.makeImage()!
            let dest = CGImageDestinationCreateWithURL(out as CFURL, UTType.jpeg.identifier as CFString, 1, nil)!
            let props: [CFString: Any] = [
                kCGImagePropertyGPSDictionary: [
                    kCGImagePropertyGPSLatitude: 37.7749,
                    kCGImagePropertyGPSLatitudeRef: "N",
                    kCGImagePropertyGPSLongitude: 122.4194,
                    kCGImagePropertyGPSLongitudeRef: "W"
                ]
            ]
            CGImageDestinationAddImage(dest, img, props as CFDictionary)
            CGImageDestinationFinalize(dest)
            """, ct);
        var psi = new ProcessStartInfo("/usr/bin/swift", $"\"{scriptPath}\" \"{sourceWithGps}\"") { UseShellExecute = false };
        using (var p = Process.Start(psi)!) await p.WaitForExitAsync(ct);
        Assert.True(File.Exists(sourceWithGps));

        var service = NativeService();
        var stripped = await service.ConvertAsync(new(sourceWithGps, FileConversionFormat.Jpg)
        {
            Options = new() { Quality = 88, StripMetadata = true }
        }, Path.Combine(_root, "stripped"), ct);

        var checkScript = Path.Combine(_root, "check-gps.swift");
        await File.WriteAllTextAsync(checkScript, """
            import ImageIO
            import Foundation
            let src = CGImageSourceCreateWithURL(URL(fileURLWithPath: CommandLine.arguments[1]) as CFURL, nil)!
            let props = (CGImageSourceCopyPropertiesAtIndex(src, 0, nil) as? [CFString: Any]) ?? [:]
            print(props[kCGImagePropertyGPSDictionary] != nil ? "HAS_GPS" : "NO_GPS")
            """, ct);
        async Task<string> HasGpsAsync(string path)
        {
            var cp = new ProcessStartInfo("/usr/bin/swift", $"\"{checkScript}\" \"{path}\"") { RedirectStandardOutput = true, UseShellExecute = false };
            using var proc = Process.Start(cp)!;
            var text = (await proc.StandardOutput.ReadToEndAsync(ct)).Trim();
            await proc.WaitForExitAsync(ct);
            return text;
        }
        Assert.Equal("HAS_GPS", await HasGpsAsync(sourceWithGps));
        Assert.Equal("NO_GPS", await HasGpsAsync(stripped.OutputPath));
    }

    // ────────────────────────── Direction B: PDF Toolkit ──────────────────────────

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task PdfImagesToPdfMergeExportImagesCompressAndOcrTextWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = NativeService();
        var img1 = CreateSamplePng("scan1.png", 600, 260, SKColors.White, "HELLO PDF OCR 2026");
        var img2 = CreateSamplePng("scan2.png", 600, 260, new SKColor(235, 245, 255), "SECOND PAGE");

        // 1. Multiple images -> single PDF (A4 layout)
        var pdf1 = await service.ConvertAsync(new(img1, FileConversionFormat.ImagesToPdf)
        {
            SourcePaths = [img1, img2],
            Options = new() { PdfPageLayout = "a4" }
        }, Path.Combine(_root, "img2pdf"), ct);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString((await File.ReadAllBytesAsync(pdf1.OutputPath, ct)).Take(5).ToArray()));

        // 2. Merge two PDFs -> 3 pages total
        var pdf2 = await service.ConvertAsync(new(img2, FileConversionFormat.ImagesToPdf)
        {
            SourcePaths = [img2],
            Options = new() { PdfPageLayout = "fit-image" }
        }, Path.Combine(_root, "img2pdf2"), ct);

        var merged = await service.ConvertAsync(new(pdf1.OutputPath, FileConversionFormat.PdfMerge)
        {
            SourcePaths = [pdf1.OutputPath, pdf2.OutputPath]
        }, Path.Combine(_root, "pdf-merge"), ct);
        Assert.True(new FileInfo(merged.OutputPath).Length > 0);

        // 3. PDF -> PNG pages with page range "1-2" and subfolder output via PluginOutputCommitter
        var exported = await service.ConvertAsync(new(merged.OutputPath, FileConversionFormat.PdfToPng)
        {
            Options = new() { PageRange = "1-2", PdfDpi = 144, OutputToSubfolder = true }
        }, Path.Combine(_root, "pdf-pages"), ct);
        Assert.NotNull(exported.OutputFiles);
        Assert.Equal(2, exported.OutputFiles!.Count);
        Assert.False(string.IsNullOrEmpty(exported.OutputSubdirectory));

        // Verify PluginOutputCommitter creates unique subfolder cleanly
        var commitWork = Path.Combine(_root, "commit-work");
        Directory.CreateDirectory(commitWork);
        var stagedOutputs = new List<PluginOutput>();
        foreach (var f in exported.OutputFiles)
        {
            var staged = Path.Combine(commitWork, Path.GetFileName(f.Path));
            File.Copy(f.Path, staged);
            stagedOutputs.Add(new PluginOutput(staged, f.SuggestedName) { SourcePath = merged.OutputPath, Subdirectory = f.Subdirectory });
        }
        var committed = await PluginOutputCommitter.CommitAsync(stagedOutputs.ToArray(), [new PluginFile(merged.OutputPath)], commitWork, ct);
        Assert.Equal(2, committed.Length);
        Assert.All(committed, p => Assert.Contains(exported.OutputSubdirectory!, Path.GetDirectoryName(p)!));

        // 4. PDF Compress
        var compressed = await service.ConvertAsync(new(merged.OutputPath, FileConversionFormat.PdfCompress)
        {
            Options = new() { PdfCompressionLevel = "small" }
        }, Path.Combine(_root, "pdf-compress"), ct);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString((await File.ReadAllBytesAsync(compressed.OutputPath, ct)).Take(5).ToArray()));

        // 5. Scanned PDF -> Markdown with Vision OCR
        var extracted = await service.ConvertAsync(new(pdf1.OutputPath, FileConversionFormat.PdfToMarkdown)
        {
            Options = new() { EnableOcr = true }
        }, Path.Combine(_root, "pdf-ocr"), ct);
        var md = await File.ReadAllTextAsync(extracted.OutputPath, ct);
        Assert.Contains("HELLO", md, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("## Page 1", md);
    }

    // ────────────────────────── Direction C: Office & Data & Encoding ──────────────────────────

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task SpreadsheetDocxMarkdownRichDocStructuredDataAndUtf8Work()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = NativeService();

        // 1. CSV -> XLSX -> Multi-sheet CSV/JSON
        var csvPath = Path.Combine(_root, "sales.csv");
        await File.WriteAllTextAsync(csvPath, "Name,Amount,Active\nApple,42,true\n\"Banana, Fresh\",15.5,false\n", ct);
        var xlsxRes = await service.ConvertAsync(new(csvPath, FileConversionFormat.Xlsx), Path.Combine(_root, "csv2xlsx"), ct);
        Assert.True(new FileInfo(xlsxRes.OutputPath).Length > 0);

        var jsonFromXlsx = await service.ConvertAsync(new(xlsxRes.OutputPath, FileConversionFormat.Json), Path.Combine(_root, "xlsx2json"), ct);
        var jsonText = await File.ReadAllTextAsync(jsonFromXlsx.OutputPath, ct);
        Assert.Contains("Banana, Fresh", jsonText);
        Assert.Contains("42", jsonText);

        // Multi-sheet XLSX export all sheets into subfolder
        var multiXlsx = Path.Combine(_root, "multi.xlsx");
        using (var doc = SpreadsheetDocument.Create(multiXlsx, SpreadsheetDocumentType.Workbook))
        {
            var wb = doc.AddWorkbookPart(); wb.Workbook = new S.Workbook();
            var sheets = wb.Workbook.AppendChild(new S.Sheets());
            for (uint s = 1; s <= 2; s++)
            {
                var ws = wb.AddNewPart<WorksheetPart>();
                ws.Worksheet = new S.Worksheet(new S.SheetData(
                    new S.Row(new S.Cell { DataType = S.CellValues.InlineString, InlineString = new S.InlineString(new S.Text($"Sheet{s}Col")) }),
                    new S.Row(new S.Cell { DataType = S.CellValues.InlineString, InlineString = new S.InlineString(new S.Text($"Val{s}")) })));
                sheets.Append(new S.Sheet { Id = wb.GetIdOfPart(ws), SheetId = s, Name = $"Tab{s}" });
            }
            wb.Workbook.Save();
        }
        var allSheetsCsv = await service.ConvertAsync(new(multiXlsx, FileConversionFormat.Csv)
        {
            Options = new() { ExportAllSheets = true }
        }, Path.Combine(_root, "multi-csv"), ct);
        Assert.Equal(2, allSheetsCsv.OutputFiles!.Count);
        Assert.False(string.IsNullOrEmpty(allSheetsCsv.OutputSubdirectory));

        // 2. DOCX -> Markdown & TXT
        var docxPath = Path.Combine(_root, "notes.docx");
        using (var doc = WordprocessingDocument.Create(docxPath, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new W.Document(new W.Body(
                new W.Paragraph(
                    new W.ParagraphProperties(new W.ParagraphStyleId { Val = "Heading1" }),
                    new W.Run(new W.Text("Release Title"))),
                new W.Paragraph(
                    new W.Run(new W.RunProperties(new W.Bold()), new W.Text("Important")),
                    new W.Run(new W.Text(" body text.")))));
            main.Document.Save();
        }
        var docxToMd = await service.ConvertAsync(new(docxPath, FileConversionFormat.Markdown), Path.Combine(_root, "docx2md"), ct);
        var mdOut = await File.ReadAllTextAsync(docxToMd.OutputPath, ct);
        Assert.Contains("# Release Title", mdOut);
        Assert.Contains("**Important**", mdOut);

        // 3. Markdown -> Standalone HTML with inlined local image
        var embeddedImg = CreateSamplePng("diagram.png", 32, 32, SKColors.CornflowerBlue);
        var mdPath = Path.Combine(_root, "guide.md");
        await File.WriteAllTextAsync(mdPath, "# Guide\n\n![diagram](diagram.png)\n", ct);
        var htmlRes = await service.ConvertAsync(new(mdPath, FileConversionFormat.Html), Path.Combine(_root, "md2html"), ct);
        var htmlOut = await File.ReadAllTextAsync(htmlRes.OutputPath, ct);
        Assert.Contains("data:image/png;base64,", htmlOut);

        // 4. RTF -> PDF & DOCX
        var rtfPath = Path.Combine(_root, "memo.rtf");
        await File.WriteAllTextAsync(rtfPath, @"{\rtf1\ansi{\b Hello RTF World}}", ct);
        var rtfPdf = await service.ConvertAsync(new(rtfPath, FileConversionFormat.Pdf), Path.Combine(_root, "rtf2pdf"), ct);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString((await File.ReadAllBytesAsync(rtfPdf.OutputPath, ct)).Take(5).ToArray()));

        // 5. JSON -> YAML -> XML -> JSON
        var jsonPath = Path.Combine(_root, "config.json");
        await File.WriteAllTextAsync(jsonPath, """{"app":{"name":"FKFinder","version":2,"tags":["fast","native"]}}""", ct);
        var yamlRes = await service.ConvertAsync(new(jsonPath, FileConversionFormat.Yaml), Path.Combine(_root, "j2y"), ct);
        var yamlText = await File.ReadAllTextAsync(yamlRes.OutputPath, ct);
        Assert.Contains("name: FKFinder", yamlText);
        var xmlRes = await service.ConvertAsync(new(yamlRes.OutputPath, FileConversionFormat.Xml), Path.Combine(_root, "y2x"), ct);
        var parsedXml = XDocument.Load(xmlRes.OutputPath);
        Assert.Equal("FKFinder", parsedXml.Descendants("name").First().Value);

        // 6. Legacy GBK Chinese text -> UTF-8 with LF line endings
        // "中文测试\r\n第二行" in GBK bytes: D6 D0 CE C4 B2 E2 CA D4 0D 0A B5 DA B6 FE D0 D0
        var gbkPath = Path.Combine(_root, "legacy-gbk.txt");
        await File.WriteAllBytesAsync(gbkPath, [0xD6, 0xD0, 0xCE, 0xC4, 0xB2, 0xE2, 0xCA, 0xD4, 0x0D, 0x0A, 0xB5, 0xDA, 0xB6, 0xFE, 0xD0, 0xD0], ct);
        var utf8Res = await service.ConvertAsync(new(gbkPath, FileConversionFormat.Utf8)
        {
            Options = new() { NormalizeLineEndings = true }
        }, Path.Combine(_root, "gbk2utf8"), ct);
        var utf8Text = await File.ReadAllTextAsync(utf8Res.OutputPath, Encoding.UTF8, ct);
        Assert.Equal("中文测试\n第二行", utf8Text);
    }

    // ────────────────────────── Direction D: Native Media + Progress + Cancel ──────────────────────────

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task NativeMediaConversionsProgressAndCleanCancellationWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = NativeService(TimeSpan.FromMinutes(2));
        var mov = await CreateSampleMovAsync("clip.mov", 1.2);
        var wav = CreateSampleWav("tone.wav", 1.0);

        // 1. MOV -> MP4 with progress callback
        var progressValues = new List<double>();
        var mp4 = await service.ConvertAsync(new(mov, FileConversionFormat.Mp4)
        {
            Options = new() { VideoPreset = "balanced", VideoCodec = "h264" }
        }, Path.Combine(_root, "mov2mp4"), pct => progressValues.Add(pct), ct);
        Assert.True(new FileInfo(mp4.OutputPath).Length > 0);
        Assert.Contains(progressValues, p => p >= 100);

        // 2. MOV -> M4A audio extraction & WAV audio extraction
        var m4a = await service.ConvertAsync(new(mov, FileConversionFormat.M4a)
        {
            Options = new() { AudioBitrateKbps = 192 }
        }, Path.Combine(_root, "mov2m4a"), ct);
        Assert.True(new FileInfo(m4a.OutputPath).Length > 0);

        // 3. MOV -> GIF & Cover Frame PNG
        var gif = await service.ConvertAsync(new(mov, FileConversionFormat.Gif)
        {
            Options = new() { GifFps = 8, GifMaxWidth = 320, GifMaxSeconds = 10 }
        }, Path.Combine(_root, "mov2gif"), ct);
        var gifHeader = Encoding.ASCII.GetString((await File.ReadAllBytesAsync(gif.OutputPath, ct)).Take(6).ToArray());
        Assert.StartsWith("GIF8", gifHeader);

        var frame = await service.ConvertAsync(new(mov, FileConversionFormat.VideoFramePng), Path.Combine(_root, "mov2frame"), ct);
        using (var bitmap = SKBitmap.Decode(frame.OutputPath))
        {
            Assert.NotNull(bitmap);
            Assert.True(bitmap.Width > 0 && bitmap.Height > 0);
        }

        // 4. Audio WAV -> M4A -> WAV round-trip
        var wavToM4a = await service.ConvertAsync(new(wav, FileConversionFormat.M4a), Path.Combine(_root, "wav2m4a"), ct);
        var m4aToWav = await service.ConvertAsync(new(wavToM4a.OutputPath, FileConversionFormat.Wav), Path.Combine(_root, "m4a2wav"), ct);
        Assert.Equal("RIFF", Encoding.ASCII.GetString((await File.ReadAllBytesAsync(m4aToWav.OutputPath, ct)).Take(4).ToArray()));

        // 5. Mid-flight cancellation kills child helper cleanly and leaves zero temp work dirs
        var longMov = await CreateSampleMovAsync("long-cancel.mov", 3.0, includeAudio: false);
        var cancelWork = Path.Combine(_root, "cancel-out");
        var startedPids = new List<int>();
        void TrackPid(int pid, long _) => startedPids.Add(pid);
        PluginChildProcesses.Started += TrackPid;
        using var cancelCts = new CancellationTokenSource();
        try
        {
            var cancelTask = service.ConvertAsync(new(longMov, FileConversionFormat.Gif)
            {
                Options = new() { GifFps = 15, GifMaxWidth = 640, GifMaxSeconds = 30 }
            }, cancelWork, pct =>
            {
                if (pct > 0) cancelCts.Cancel();
            }, cancelCts.Token);
            // Fallback cancel in case conversion is super fast on Apple Silicon
            _ = Task.Delay(50, ct).ContinueWith(_ => cancelCts.Cancel(), TaskScheduler.Default);
            try { await cancelTask; }
            catch (OperationCanceledException) { }
        }
        finally { PluginChildProcesses.Started -= TrackPid; }

        await Task.Delay(100, ct);
        // Verify zero leftover .conversion-* temp dirs and no surviving helper processes
        if (Directory.Exists(cancelWork))
            Assert.Empty(Directory.GetDirectories(cancelWork, ".conversion-*"));
        foreach (var pid in startedPids)
        {
            var alive = false;
            try { using var p = Process.GetProcessById(pid); alive = !p.HasExited; }
            catch (ArgumentException) { alive = false; }
            Assert.False(alive, $"Helper process {pid} leaked after cancellation.");
        }
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
