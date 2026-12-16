import AppKit
import WebKit
import ImageIO
import UniformTypeIdentifiers
import CoreImage
import PDFKit
import Vision
import AVFoundation
import CoreMedia
import AudioToolbox

func emitProgress(_ completed: Int, _ total: Int) {
    guard total > 0 else { return }
    let clamped = min(max(completed, 0), total)
    fputs("PROGRESS \(clamped) \(total)\n", stderr)
    fflush(stderr)
}

func fail(_ message: String, detail: String? = nil) -> Never {
    let language = (ProcessInfo.processInfo.environment["MACEXPLORER_CONVERSION_LANGUAGE"] ?? "zh-CN").lowercased()
    let english: [String: String] = [
        "无法完成 PDF 排版或写入": "Unable to lay out or write the PDF",
        "未生成有效的 PDF": "No valid PDF was generated",
        "PDF 排版失败": "PDF layout failed",
        "PDF 排版进程意外退出": "The PDF layout process exited unexpectedly",
        "无法读取图像文件": "Unable to read the image file",
        "无法解码 WebP 图像": "Unable to decode the WebP image",
        "图标不包含可读取的图像": "The icon contains no readable image",
        "缺少输出路径": "Missing output path",
        "图像尺寸超出限制": "Image dimensions exceed the limit",
        "无法创建图像": "Unable to create the image",
        "无法写入图像": "Unable to write the image",
        "图像写入失败": "Image write failed",
        "无法还原 Word 图片": "Unable to restore the Word image",
        "不支持的转换模式": "Unsupported conversion mode",
        "无法读取 Word 文档（可能已加密或格式损坏）": "Unable to read the Word document (it may be encrypted or damaged)",
        "无法读取文档（可能已加密或格式损坏）": "Unable to read the document (it may be encrypted or damaged)",
        "无法读取 PDF 文件（可能已加密或格式损坏）": "Unable to read the PDF file (it may be encrypted or damaged)",
        "PDF 页码范围无效": "Invalid PDF page range",
        "无法写入 PDF 文件": "Unable to write the PDF file",
        "媒体文件不包含音轨": "The media file contains no audio track",
        "媒体文件不包含视频轨": "The media file contains no video track",
        "无法导出视频": "Unable to export video",
        "无法导出音频": "Unable to export audio",
        "无法生成 GIF 动图": "Unable to create animated GIF",
        "无法抽取视频帧": "Unable to extract video frame",
        "无法写入文档": "Unable to write the document"
    ]
    let french: [String: String] = [
        "无法完成 PDF 排版或写入": "Impossible de mettre en page ou d’écrire le PDF",
        "未生成有效的 PDF": "Aucun PDF valide n’a été généré",
        "PDF 排版失败": "Échec de la mise en page du PDF",
        "PDF 排版进程意外退出": "Le processus de mise en page du PDF s’est arrêté de façon inattendue",
        "无法读取图像文件": "Impossible de lire le fichier image",
        "无法解码 WebP 图像": "Impossible de décoder l’image WebP",
        "图标不包含可读取的图像": "L’icône ne contient aucune image lisible",
        "缺少输出路径": "Chemin de sortie manquant",
        "图像尺寸超出限制": "Les dimensions de l’image dépassent la limite",
        "无法创建图像": "Impossible de créer l’image",
        "无法写入图像": "Impossible d’écrire l’image",
        "图像写入失败": "Échec de l’écriture de l’image",
        "无法还原 Word 图片": "Impossible de restaurer l’image Word",
        "不支持的转换模式": "Mode de conversion non pris en charge",
        "无法读取 Word 文档（可能已加密或格式损坏）": "Impossible de lire le document Word (il est peut-être chiffré ou endommagé)",
        "无法读取文档（可能已加密或格式损坏）": "Impossible de lire le document (il est peut-être chiffré ou endommagé)",
        "无法读取 PDF 文件（可能已加密或格式损坏）": "Impossible de lire le fichier PDF (il est peut-être chiffré ou endommagé)",
        "PDF 页码范围无效": "Plage de pages PDF non valide",
        "无法写入 PDF 文件": "Impossible d’écrire le fichier PDF",
        "媒体文件不包含音轨": "Le fichier multimédia ne contient aucune piste audio",
        "媒体文件不包含视频轨": "Le fichier multimédia ne contient aucune piste vidéo",
        "无法导出视频": "Impossible d’exporter la vidéo",
        "无法导出音频": "Impossible d’exporter l’audio",
        "无法生成 GIF 动图": "Impossible de créer le GIF animé",
        "无法抽取视频帧": "Impossible d’extraire une image de la vidéo",
        "无法写入文档": "Impossible d’écrire le document"
    ]
    let traditional: [String: String] = [
        "无法完成 PDF 排版或写入": "無法完成 PDF 排版或寫入",
        "未生成有效的 PDF": "未生成有效的 PDF",
        "PDF 排版失败": "PDF 排版失敗",
        "PDF 排版进程意外退出": "PDF 排版程序意外退出",
        "无法读取图像文件": "無法讀取圖像檔案",
        "无法解码 WebP 图像": "無法解碼 WebP 圖像",
        "图标不包含可读取的图像": "圖標不包含可讀取的圖像",
        "缺少输出路径": "缺少輸出路徑",
        "图像尺寸超出限制": "圖像尺寸超出限制",
        "无法创建图像": "無法創建圖像",
        "无法写入图像": "無法寫入圖像",
        "图像写入失败": "圖像寫入失敗",
        "无法还原 Word 图片": "無法還原 Word 圖片",
        "不支持的转换模式": "不支持的轉換模式",
        "无法读取 Word 文档（可能已加密或格式损坏）": "無法讀取 Word 文件（可能已加密或格式損壞）",
        "无法读取文档（可能已加密或格式损坏）": "無法讀取文件（可能已加密或格式損壞）",
        "无法读取 PDF 文件（可能已加密或格式损坏）": "無法讀取 PDF 檔案（可能已加密或格式損壞）",
        "PDF 页码范围无效": "PDF 頁碼範圍無效",
        "无法写入 PDF 文件": "無法寫入 PDF 檔案",
        "媒体文件不包含音轨": "媒體檔案不包含音軌",
        "媒体文件不包含视频轨": "媒體檔案不包含視訊軌",
        "无法导出视频": "無法導出視訊",
        "无法导出音频": "無法導出音訊",
        "无法生成 GIF 动图": "無法生成 GIF 動圖",
        "无法抽取视频帧": "無法抽取視訊影格",
        "无法写入文档": "無法寫入文件"
    ]
    let translations = language.hasPrefix("fr") ? french
        : language.hasPrefix("zh-hant") || ["zh-tw", "zh-hk", "zh-mo"].contains(language) ? traditional
        : language.hasPrefix("en") ? english : [:]
    let text = (translations[message] ?? message) + (detail.map { ": " + $0 } ?? "")
    fputs(text + "\n", stderr)
    exit(1)
}

func printInfo() -> NSPrintInfo {
    let info = NSPrintInfo.shared.copy() as! NSPrintInfo
    info.paperSize = NSSize(width: 595.28, height: 841.89)
    info.leftMargin = 56.69
    info.rightMargin = 56.69
    info.topMargin = 56.69
    info.bottomMargin = 56.69
    info.horizontalPagination = .fit
    info.verticalPagination = .automatic
    info.isHorizontallyCentered = false
    info.isVerticallyCentered = false
    info.scalingFactor = 1
    info.dictionary()[NSPrintInfo.AttributeKey.allPages] = true
    info.dictionary()[NSPrintInfo.AttributeKey.copies] = 1
    return info
}

func savePDF(_ operation: NSPrintOperation, _ output: String) {
    operation.printInfo.jobDisposition = .save
    operation.printInfo.dictionary()[NSPrintInfo.AttributeKey.jobSavingURL] = URL(fileURLWithPath: output)
    operation.showsPrintPanel = false
    operation.showsProgressPanel = false
    if !operation.run() { fail("无法完成 PDF 排版或写入") }
    guard let data = try? Data(contentsOf: URL(fileURLWithPath: output)),
          data.starts(with: Data("%PDF-".utf8)) else { fail("未生成有效的 PDF") }
    exit(0)
}

final class HTMLPrinter: NSObject, WKNavigationDelegate {
    let output: String
    let webView: WKWebView
    let window: NSWindow
    init(input: String, output: String) {
        self.output = output
        let configuration = WKWebViewConfiguration()
        configuration.preferences.javaScriptCanOpenWindowsAutomatically = false
        let info = printInfo()
        webView = WKWebView(frame: NSRect(x: 0, y: 0, width: info.paperSize.width - info.leftMargin - info.rightMargin, height: 728), configuration: configuration)
        window = NSWindow(contentRect: webView.frame, styleMask: .borderless, backing: .buffered, defer: false)
        super.init()
        window.contentView = webView
        webView.navigationDelegate = self
        let url = URL(fileURLWithPath: input)
        webView.loadFileURL(url, allowingReadAccessTo: url.deletingLastPathComponent())
    }
    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        Task { @MainActor in
            do {
                _ = try await webView.callAsyncJavaScript("await document.fonts.ready; await Promise.all(Array.from(document.images).map(i => i.complete ? Promise.resolve() : new Promise(r => { i.onload=r; i.onerror=r; }))); return true;", arguments: [:], in: nil, contentWorld: .defaultClient)
                let info = printInfo()
                info.jobDisposition = .save
                info.dictionary()[NSPrintInfo.AttributeKey.jobSavingURL] = URL(fileURLWithPath: self.output)
                let operation = webView.printOperation(with: info)
                operation.showsPrintPanel = false
                operation.showsProgressPanel = false
                operation.canSpawnSeparateThread = true
                operation.runModal(for: self.window, delegate: self, didRun: #selector(self.printFinished(_:success:context:)), contextInfo: nil)
            } catch { fail(error.localizedDescription) }
        }
    }
    @objc func printFinished(_ operation: NSPrintOperation, success: Bool, context: UnsafeMutableRawPointer?) {
        if !success { fail("PDF 排版失败") }
        exit(0)
    }
    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) { fail(error.localizedDescription) }
    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) { fail(error.localizedDescription) }
    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { fail("PDF 排版进程意外退出") }
}

let sharedCIContext = CIContext(options: [.useSoftwareRenderer: false])

func orientCGImage(_ image: CGImage, orientation: UInt32) -> CGImage {
    if orientation <= 1 || orientation > 8 { return image }
    guard let exifOrientation = CGImagePropertyOrientation(rawValue: orientation) else { return image }
    let ci = CIImage(cgImage: image).oriented(exifOrientation)
    let extent = ci.extent
    guard extent.width > 0, extent.height > 0,
          let oriented = sharedCIContext.createCGImage(ci, from: extent) else { return image }
    return oriented
}

func conversionImage(_ path: String) -> (image: CGImage, animatedWebP: Bool, properties: [CFString: Any]?) {
    let url = URL(fileURLWithPath: path)
    let ext = url.pathExtension.lowercased()
    guard let source = CGImageSourceCreateWithURL(url as CFURL, nil) else { fail("无法读取图像文件") }
    let count = CGImageSourceGetCount(source)
    if ext == "webp" {
        guard let image = CGImageSourceCreateImageAtIndex(source, 0, nil) else { fail("无法解码 WebP 图像") }
        let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any]
        let orientation = (props?[kCGImagePropertyOrientation] as? NSNumber)?.uint32Value ?? 1
        return (orientCGImage(image, orientation: orientation), count > 1, props)
    }
    if ext == "ico" || ext == "icns" {
        var best: CGImage?
        for index in 0..<count {
            if let image = CGImageSourceCreateImageAtIndex(source, index, nil),
               best == nil || image.width * image.height > best!.width * best!.height { best = image }
        }
        guard let image = best else { fail("图标不包含可读取的图像") }
        return (image, false, nil)
    }
    guard let raw = CGImageSourceCreateImageAtIndex(source, 0, nil) else { fail("无法读取图像文件") }
    let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any]
    let orientation = (props?[kCGImagePropertyOrientation] as? NSNumber)?.uint32Value ?? 1
    return (orientCGImage(raw, orientation: orientation), false, props)
}

func imageDestinationUTType(for path: String) -> UTType {
    switch URL(fileURLWithPath: path).pathExtension.lowercased() {
    case "jpg", "jpeg": return .jpeg
    case "heic", "heif": return .heic
    case "tif", "tiff": return .tiff
    case "gif": return .gif
    default: return .png
    }
}

func parsePageRange(_ spec: String, pageCount: Int) -> [Int] {
    let trimmed = spec.trimmingCharacters(in: .whitespacesAndNewlines)
    if trimmed.isEmpty || trimmed.lowercased() == "all" {
        return Array(0..<pageCount)
    }
    var pages: [Int] = []
    var seen = Set<Int>()
    let normalized = trimmed.replacingOccurrences(of: "，", with: ",")
    for token in normalized.split(separator: ",") {
        let part = token.trimmingCharacters(in: .whitespaces)
        if part.isEmpty { continue }
        if part.contains("-") {
            let bounds = part.split(separator: "-", maxSplits: 1).map { $0.trimmingCharacters(in: .whitespaces) }
            guard bounds.count == 2, let start = Int(bounds[0]), let end = Int(bounds[1]),
                  start >= 1, end >= start, end <= pageCount else { fail("PDF 页码范围无效") }
            for p in start...end {
                if seen.insert(p - 1).inserted { pages.append(p - 1) }
            }
        } else {
            guard let page = Int(part), page >= 1, page <= pageCount else { fail("PDF 页码范围无效") }
            if seen.insert(page - 1).inserted { pages.append(page - 1) }
        }
    }
    guard !pages.isEmpty else { fail("PDF 页码范围无效") }
    return pages
}

func renderPDFPageToCGImage(_ page: PDFPage, dpi: CGFloat) -> CGImage? {
    let bounds = page.bounds(for: .mediaBox)
    let scale = max(0.25, dpi / 72.0)
    let width = max(1, min(8192, Int(ceil(bounds.width * scale))))
    let height = max(1, min(8192, Int(ceil(bounds.height * scale))))
    guard let ctx = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: 0,
                              space: CGColorSpace(name: CGColorSpace.sRGB)!,
                              bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
    ctx.setFillColor(NSColor.white.cgColor)
    ctx.fill(CGRect(x: 0, y: 0, width: width, height: height))
    ctx.interpolationQuality = .high
    ctx.scaleBy(x: CGFloat(width) / max(1, bounds.width), y: CGFloat(height) / max(1, bounds.height))
    ctx.translateBy(x: -bounds.origin.x, y: -bounds.origin.y)
    page.draw(with: .mediaBox, to: ctx)
    return ctx.makeImage()
}

func ocrText(from image: CGImage) -> String {
    let request = VNRecognizeTextRequest()
    request.recognitionLevel = .accurate
    request.usesLanguageCorrection = true
    request.automaticallyDetectsLanguage = true
    request.recognitionLanguages = ["zh-Hans", "zh-Hant", "en-US", "fr-FR"]
    let handler = VNImageRequestHandler(cgImage: image, options: [:])
    do {
        try handler.perform([request])
        let observations = request.results ?? []
        return observations.compactMap { $0.topCandidates(1).first?.string }.joined(separator: "\n")
    } catch {
        return ""
    }
}

func exportAudio(input: String, output: String, ext: String, bitrateKbps: Int) {
    let asset = AVURLAsset(url: URL(fileURLWithPath: input))
    let audioTracks = asset.tracks(withMediaType: .audio)
    guard !audioTracks.isEmpty else { fail("媒体文件不包含音轨") }

    let outURL = URL(fileURLWithPath: output)
    try? FileManager.default.removeItem(at: outURL)

    do {
        let reader = try AVAssetReader(asset: asset)
        let readerOutputSettings: [String: Any] = [
            AVFormatIDKey: kAudioFormatLinearPCM,
            AVSampleRateKey: 44100,
            AVNumberOfChannelsKey: 2,
            AVLinearPCMBitDepthKey: 16,
            AVLinearPCMIsBigEndianKey: false,
            AVLinearPCMIsFloatKey: false,
            AVLinearPCMIsNonInterleaved: false
        ]
        let readerOutput = AVAssetReaderAudioMixOutput(audioTracks: audioTracks, audioSettings: readerOutputSettings)
        readerOutput.alwaysCopiesSampleData = false
        guard reader.canAdd(readerOutput) else { fail("无法导出音频") }
        reader.add(readerOutput)

        let fileType: AVFileType = ext == "wav" ? .wav : .m4a
        let writer = try AVAssetWriter(outputURL: outURL, fileType: fileType)
        let writerSettings: [String: Any]
        if ext == "wav" {
            writerSettings = [
                AVFormatIDKey: kAudioFormatLinearPCM,
                AVSampleRateKey: 44100,
                AVNumberOfChannelsKey: 2,
                AVLinearPCMBitDepthKey: 16,
                AVLinearPCMIsBigEndianKey: false,
                AVLinearPCMIsFloatKey: false,
                AVLinearPCMIsNonInterleaved: false
            ]
        } else {
            writerSettings = [
                AVFormatIDKey: kAudioFormatMPEG4AAC,
                AVSampleRateKey: 44100,
                AVNumberOfChannelsKey: 2,
                AVEncoderBitRateKey: max(64, min(320, bitrateKbps)) * 1000
            ]
        }
        let writerInput = AVAssetWriterInput(mediaType: .audio, outputSettings: writerSettings)
        writerInput.expectsMediaDataInRealTime = false
        guard writer.canAdd(writerInput) else { fail("无法导出音频") }
        writer.add(writerInput)

        guard reader.startReading(), writer.startWriting() else {
            fail("无法导出音频", detail: reader.error?.localizedDescription ?? writer.error?.localizedDescription)
        }
        writer.startSession(atSourceTime: .zero)

        let durationSec = max(0.1, CMTimeGetSeconds(asset.duration))
        let semaphore = DispatchSemaphore(value: 0)
        let queue = DispatchQueue(label: "com.macexplorer.audio-convert")
        var lastPct = -1

        writerInput.requestMediaDataWhenReady(on: queue) {
            while writerInput.isReadyForMoreMediaData {
                if let sample = readerOutput.copyNextSampleBuffer() {
                    let pts = CMTimeGetSeconds(CMSampleBufferGetPresentationTimeStamp(sample))
                    if pts.isFinite {
                        let pct = min(99, max(0, Int((pts / durationSec) * 100.0)))
                        if pct >= lastPct + 3 {
                            lastPct = pct
                            emitProgress(pct, 100)
                        }
                    }
                    if !writerInput.append(sample) {
                        reader.cancelReading()
                        writerInput.markAsFinished()
                        semaphore.signal()
                        return
                    }
                } else {
                    writerInput.markAsFinished()
                    semaphore.signal()
                    return
                }
            }
        }
        semaphore.wait()

        if reader.status == .failed {
            fail("无法导出音频", detail: reader.error?.localizedDescription)
        }
        let finishSem = DispatchSemaphore(value: 0)
        writer.finishWriting { finishSem.signal() }
        finishSem.wait()
        if writer.status != .completed {
            fail("无法导出音频", detail: writer.error?.localizedDescription)
        }
        emitProgress(100, 100)
        exit(0)
    } catch {
        fail("无法导出音频", detail: error.localizedDescription)
    }
}

let mp4PresetsHighHevc = [AVAssetExportPresetHEVCHighestQuality, AVAssetExportPresetHEVC3840x2160, AVAssetExportPresetHEVC1920x1080, AVAssetExportPresetHighestQuality, AVAssetExportPreset1920x1080, AVAssetExportPreset1280x720, AVAssetExportPreset960x540, AVAssetExportPreset640x480, AVAssetExportPresetMediumQuality]
let mp4PresetsHighH264 = [AVAssetExportPresetHighestQuality, AVAssetExportPreset1920x1080, AVAssetExportPreset1280x720, AVAssetExportPreset960x540, AVAssetExportPreset640x480, AVAssetExportPresetMediumQuality]
let mp4PresetsSmallHevc = [AVAssetExportPreset1280x720, AVAssetExportPreset960x540, AVAssetExportPreset640x480, AVAssetExportPresetMediumQuality, AVAssetExportPresetHEVC1920x1080, AVAssetExportPresetHighestQuality]
let mp4PresetsSmallH264 = [AVAssetExportPreset1280x720, AVAssetExportPreset960x540, AVAssetExportPreset640x480, AVAssetExportPresetMediumQuality, AVAssetExportPresetLowQuality, AVAssetExportPresetHighestQuality]
let mp4PresetsBalancedHevc = [AVAssetExportPresetHEVC1920x1080, AVAssetExportPresetHEVCHighestQuality, AVAssetExportPreset1920x1080, AVAssetExportPreset1280x720, AVAssetExportPreset960x540, AVAssetExportPreset640x480, AVAssetExportPresetMediumQuality, AVAssetExportPresetHighestQuality]
let mp4PresetsBalancedH264 = [AVAssetExportPreset1920x1080, AVAssetExportPreset1280x720, AVAssetExportPreset960x540, AVAssetExportPreset640x480, AVAssetExportPresetMediumQuality, AVAssetExportPresetHighestQuality]

@inline(never)
func mp4CandidatePresets(preset: String, codec: String) -> [String] {
    if preset == "high" { return codec == "hevc" ? mp4PresetsHighHevc : mp4PresetsHighH264 }
    if preset == "small" { return codec == "hevc" ? mp4PresetsSmallHevc : mp4PresetsSmallH264 }
    return codec == "hevc" ? mp4PresetsBalancedHevc : mp4PresetsBalancedH264
}

func exportVideoToMP4(input: String, output: String, preset: String, codec: String) {
    let asset = AVURLAsset(url: URL(fileURLWithPath: input))
    guard !asset.tracks(withMediaType: .video).isEmpty else { fail("媒体文件不包含视频轨") }

    let candidates = mp4CandidatePresets(preset: preset, codec: codec)
    var selectedSession: AVAssetExportSession?
    for name in candidates {
        if let candidate = AVAssetExportSession(asset: asset, presetName: name),
           candidate.supportedFileTypes.contains(.mp4) {
            selectedSession = candidate
            break
        }
    }
    guard let session = selectedSession else { fail("无法导出视频") }

    let outURL = URL(fileURLWithPath: output)
    try? FileManager.default.removeItem(at: outURL)
    session.outputURL = outURL
    session.outputFileType = .mp4
    session.shouldOptimizeForNetworkUse = true

    let semaphore = DispatchSemaphore(value: 0)
    session.exportAsynchronously {
        semaphore.signal()
    }
    var lastPct = -1
    while semaphore.wait(timeout: .now() + .milliseconds(150)) == .timedOut {
        let pct = min(99, max(0, Int(session.progress * 100.0)))
        if pct != lastPct {
            lastPct = pct
            emitProgress(pct, 100)
        }
    }
    if session.status != .completed {
        fail("无法导出视频", detail: session.error?.localizedDescription)
    }
    emitProgress(100, 100)
    exit(0)
}

func exportVideoToGIF(input: String, output: String, fps: Int, maxWidth: Int, maxSeconds: Int) {
    let asset = AVURLAsset(url: URL(fileURLWithPath: input))
    guard !asset.tracks(withMediaType: .video).isEmpty else { fail("媒体文件不包含视频轨") }
    let fullDuration = CMTimeGetSeconds(asset.duration)
    guard fullDuration.isFinite, fullDuration > 0 else { fail("无法生成 GIF 动图") }

    let clampedFps = max(5, min(20, fps))
    let clampedWidth = max(160, min(1280, maxWidth))
    let clampedMaxSec = Double(max(1, min(60, maxSeconds)))
    let truncated = fullDuration > clampedMaxSec + 0.1
    let effectiveDuration = min(fullDuration, clampedMaxSec)
    let frameCount = max(1, min(600, Int(floor(effectiveDuration * Double(clampedFps)))))

    let generator = AVAssetImageGenerator(asset: asset)
    generator.appliesPreferredTrackTransform = true
    generator.maximumSize = CGSize(width: clampedWidth, height: clampedWidth)
    let tolerance = CMTime(seconds: 0.5 / Double(clampedFps), preferredTimescale: 600)
    generator.requestedTimeToleranceBefore = tolerance
    generator.requestedTimeToleranceAfter = tolerance

    let outURL = URL(fileURLWithPath: output)
    guard let destination = CGImageDestinationCreateWithURL(outURL as CFURL, UTType.gif.identifier as CFString, frameCount, nil) else {
        fail("无法生成 GIF 动图")
    }
    let fileProperties: [CFString: Any] = [
        kCGImagePropertyGIFDictionary: [kCGImagePropertyGIFLoopCount: 0]
    ]
    CGImageDestinationSetProperties(destination, fileProperties as CFDictionary)

    let delay = 1.0 / Double(clampedFps)
    let frameProperties: [CFString: Any] = [
        kCGImagePropertyGIFDictionary: [
            kCGImagePropertyGIFDelayTime: delay,
            kCGImagePropertyGIFUnclampedDelayTime: delay
        ]
    ]

    var added = 0
    for index in 0..<frameCount {
        let time = CMTime(seconds: Double(index) * delay, preferredTimescale: 600)
        if let cgImage = try? generator.copyCGImage(at: time, actualTime: nil) {
            CGImageDestinationAddImage(destination, cgImage, frameProperties as CFDictionary)
            added += 1
        }
        emitProgress(index + 1, frameCount)
    }
    guard added > 0, CGImageDestinationFinalize(destination) else { fail("无法生成 GIF 动图") }
    if truncated { print("gif-truncated") }
    exit(0)
}

func exportVideoFrame(input: String, output: String) {
    let asset = AVURLAsset(url: URL(fileURLWithPath: input))
    guard !asset.tracks(withMediaType: .video).isEmpty else { fail("媒体文件不包含视频轨") }
    let duration = CMTimeGetSeconds(asset.duration)
    let targetSeconds = (duration.isFinite && duration > 0) ? min(1.0, duration * 0.1) : 0.0
    let generator = AVAssetImageGenerator(asset: asset)
    generator.appliesPreferredTrackTransform = true
    let time = CMTime(seconds: targetSeconds, preferredTimescale: 600)
    guard let cgImage = (try? generator.copyCGImage(at: time, actualTime: nil))
            ?? (try? generator.copyCGImage(at: .zero, actualTime: nil)) else { fail("无法抽取视频帧") }
    let utType = imageDestinationUTType(for: output)
    guard let destination = CGImageDestinationCreateWithURL(URL(fileURLWithPath: output) as CFURL, utType.identifier as CFString, 1, nil) else {
        fail("无法写入图像")
    }
    CGImageDestinationAddImage(destination, cgImage, [kCGImageDestinationLossyCompressionQuality: 0.92] as CFDictionary)
    if !CGImageDestinationFinalize(destination) { fail("图像写入失败") }
    exit(0)
}

let args = CommandLine.arguments
guard args.count >= 3 else { fail("usage: FileConversion <mode> <args...>") }
let mode = args[1]

switch mode {
case "image-info":
    let image = conversionImage(args[2]).image
    print("\(image.width) \(image.height)")
    exit(0)

case "image":
    guard args.count >= 6, let width = Int(args[4]), let height = Int(args[5]),
          width > 0, height > 0, width <= 8192, height <= 8192, width * height <= 32_000_000 else { fail("图像尺寸超出限制") }
    let input = args[2], output = args[3]
    let quality = args.count >= 7 ? min(1.0, max(0.1, Double(args[6]) ?? 0.9)) : 0.9
    let stripMetadata = args.count >= 8 && args[7] == "strip"
    let (image, animatedWebP, sourceProps) = conversionImage(input)
    let utType = imageDestinationUTType(for: output)
    let opaqueBackground = utType == .jpeg
    guard let context = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: 0,
                                  space: CGColorSpace(name: CGColorSpace.sRGB)!,
                                  bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { fail("无法创建图像") }
    if opaqueBackground {
        context.setFillColor(NSColor.white.cgColor)
        context.fill(CGRect(x: 0, y: 0, width: width, height: height))
    }
    context.interpolationQuality = .high
    context.draw(image, in: CGRect(x: 0, y: 0, width: width, height: height))
    guard let rendered = context.makeImage(),
          let destination = CGImageDestinationCreateWithURL(URL(fileURLWithPath: output) as CFURL, utType.identifier as CFString, 1, nil) else {
        fail("无法写入图像")
    }
    var destOptions: [CFString: Any] = [kCGImageDestinationLossyCompressionQuality: quality]
    if !stripMetadata, let props = sourceProps {
        for (key, value) in props {
            if key == kCGImagePropertyPixelWidth || key == kCGImagePropertyPixelHeight || key == kCGImagePropertyOrientation { continue }
            destOptions[key] = value
        }
        destOptions[kCGImagePropertyOrientation] = 1
    }
    CGImageDestinationAddImage(destination, rendered, destOptions as CFDictionary)
    if !CGImageDestinationFinalize(destination) { fail("图像写入失败") }
    if animatedWebP { print("webp-first-frame") }
    exit(0)

case "images-to-pdf":
    guard args.count >= 5 else { fail("缺少输出路径") }
    let output = args[2], layout = args[3]
    let inputs = Array(args[4...])
    let outURL = URL(fileURLWithPath: output)
    let a4Box = CGRect(x: 0, y: 0, width: 595.28, height: 841.89)
    var defaultBox = a4Box
    guard let pdfContext = CGContext(outURL as CFURL, mediaBox: &defaultBox, nil) else { fail("无法写入 PDF 文件") }
    for (index, imgPath) in inputs.enumerated() {
        let (cgImage, _, _) = conversionImage(imgPath)
        let imgW = CGFloat(cgImage.width), imgH = CGFloat(cgImage.height)
        if layout == "a4" {
            let margin: CGFloat = 36
            let availW = a4Box.width - margin * 2
            let availH = a4Box.height - margin * 2
            let scale = min(availW / max(1, imgW), availH / max(1, imgH))
            let drawW = imgW * scale, drawH = imgH * scale
            let drawRect = CGRect(x: (a4Box.width - drawW) / 2, y: (a4Box.height - drawH) / 2, width: drawW, height: drawH)
            var box = a4Box
            pdfContext.beginPage(mediaBox: &box)
            pdfContext.setFillColor(NSColor.white.cgColor)
            pdfContext.fill(a4Box)
            pdfContext.interpolationQuality = .high
            pdfContext.draw(cgImage, in: drawRect)
            pdfContext.endPage()
        } else {
            var box = CGRect(x: 0, y: 0, width: imgW, height: imgH)
            pdfContext.beginPage(mediaBox: &box)
            pdfContext.interpolationQuality = .high
            pdfContext.draw(cgImage, in: box)
            pdfContext.endPage()
        }
        emitProgress(index + 1, inputs.count)
    }
    pdfContext.closePDF()
    guard let data = try? Data(contentsOf: outURL), data.starts(with: Data("%PDF-".utf8)) else { fail("未生成有效的 PDF") }
    exit(0)

case "pdf-merge":
    guard args.count >= 5 else { fail("缺少输出路径") }
    let output = args[2]
    let inputs = Array(args[3...])
    let merged = PDFDocument()
    var pageOffset = 0
    for (index, path) in inputs.enumerated() {
        guard let doc = PDFDocument(url: URL(fileURLWithPath: path)) else {
            fail("无法读取 PDF 文件（可能已加密或格式损坏）", detail: URL(fileURLWithPath: path).lastPathComponent)
        }
        if doc.isLocked { fail("无法读取 PDF 文件（可能已加密或格式损坏）", detail: URL(fileURLWithPath: path).lastPathComponent) }
        for pageIndex in 0..<doc.pageCount {
            if let page = doc.page(at: pageIndex) {
                merged.insert(page, at: pageOffset)
                pageOffset += 1
            }
        }
        emitProgress(index + 1, inputs.count)
    }
    guard pageOffset > 0, merged.write(to: URL(fileURLWithPath: output)) else { fail("无法写入 PDF 文件") }
    exit(0)

case "pdf-to-images":
    guard args.count >= 7 else { fail("缺少输出路径") }
    let input = args[2], outputDir = args[3], ext = args[4].lowercased()
    let dpi = CGFloat(max(72, min(400, Int(args[5]) ?? 144)))
    let rangeSpec = args[6]
    let quality = args.count >= 8 ? min(1.0, max(0.1, Double(args[7]) ?? 0.9)) : 0.9
    guard let doc = PDFDocument(url: URL(fileURLWithPath: input)), !doc.isLocked, doc.pageCount > 0 else {
        fail("无法读取 PDF 文件（可能已加密或格式损坏）")
    }
    let pages = parsePageRange(rangeSpec, pageCount: doc.pageCount)
    try? FileManager.default.createDirectory(atPath: outputDir, withIntermediateDirectories: true)
    let utType: UTType = ext == "jpg" ? .jpeg : .png
    let digits = max(3, String(doc.pageCount).count)
    for (idx, pageIndex) in pages.enumerated() {
        guard let page = doc.page(at: pageIndex),
              let cgImage = renderPDFPageToCGImage(page, dpi: dpi) else { fail("无法创建图像") }
        let fileName = String(format: "page-%0\(digits)d.\(ext)", pageIndex + 1)
        let destURL = URL(fileURLWithPath: outputDir).appendingPathComponent(fileName)
        guard let destination = CGImageDestinationCreateWithURL(destURL as CFURL, utType.identifier as CFString, 1, nil) else {
            fail("无法写入图像")
        }
        CGImageDestinationAddImage(destination, cgImage, [kCGImageDestinationLossyCompressionQuality: quality] as CFDictionary)
        if !CGImageDestinationFinalize(destination) { fail("图像写入失败") }
        print(fileName)
        emitProgress(idx + 1, pages.count)
    }
    exit(0)

case "pdf-compress":
    guard args.count >= 5 else { fail("缺少输出路径") }
    let input = args[2], output = args[3], level = args[4].lowercased()
    let (dpi, quality): (CGFloat, Double) = switch level {
    case "light": (180, 0.82)
    case "small": (108, 0.45)
    default: (144, 0.65)
    }
    guard let doc = PDFDocument(url: URL(fileURLWithPath: input)), !doc.isLocked, doc.pageCount > 0 else {
        fail("无法读取 PDF 文件（可能已加密或格式损坏）")
    }
    let outURL = URL(fileURLWithPath: output)
    var defaultBox = doc.page(at: 0)!.bounds(for: .mediaBox)
    guard let pdfContext = CGContext(outURL as CFURL, mediaBox: &defaultBox, nil) else { fail("无法写入 PDF 文件") }
    for pageIndex in 0..<doc.pageCount {
        guard let page = doc.page(at: pageIndex),
              let rendered = renderPDFPageToCGImage(page, dpi: dpi) else { fail("无法创建图像") }
        let jpegData = NSMutableData()
        guard let dest = CGImageDestinationCreateWithData(jpegData, UTType.jpeg.identifier as CFString, 1, nil) else { fail("无法创建图像") }
        CGImageDestinationAddImage(dest, rendered, [kCGImageDestinationLossyCompressionQuality: quality] as CFDictionary)
        guard CGImageDestinationFinalize(dest),
              let provider = CGDataProvider(data: jpegData),
              let jpegImage = CGImage(jpegDataProviderSource: provider, decode: nil, shouldInterpolate: true, intent: .defaultIntent) else {
            fail("无法创建图像")
        }
        var box = page.bounds(for: .mediaBox)
        pdfContext.beginPage(mediaBox: &box)
        pdfContext.draw(jpegImage, in: CGRect(x: 0, y: 0, width: box.width, height: box.height))
        pdfContext.endPage()
        emitProgress(pageIndex + 1, doc.pageCount)
    }
    pdfContext.closePDF()
    let originalSize = (try? FileManager.default.attributesOfItem(atPath: input)[.size] as? Int64) ?? 0
    let newSize = (try? FileManager.default.attributesOfItem(atPath: output)[.size] as? Int64) ?? 0
    if originalSize > 0 && newSize >= originalSize {
        try? FileManager.default.removeItem(at: outURL)
        try? FileManager.default.copyItem(atPath: input, toPath: output)
        print("already-optimal")
    }
    exit(0)

case "pdf-extract-text":
    guard args.count >= 6 else { fail("缺少输出路径") }
    let input = args[2], output = args[3], format = args[4].lowercased(), useOcr = args[5].lowercased() == "true"
    guard let doc = PDFDocument(url: URL(fileURLWithPath: input)), !doc.isLocked, doc.pageCount > 0 else {
        fail("无法读取 PDF 文件（可能已加密或格式损坏）")
    }
    var sections: [String] = []
    var ocrPages = 0
    for pageIndex in 0..<doc.pageCount {
        guard let page = doc.page(at: pageIndex) else { continue }
        var text = (page.string ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if text.count < 15 && useOcr, let cgImage = renderPDFPageToCGImage(page, dpi: 180) {
            let recognized = ocrText(from: cgImage).trimmingCharacters(in: .whitespacesAndNewlines)
            if !recognized.isEmpty {
                text = recognized
                ocrPages += 1
            }
        }
        if format == "md" {
            sections.append(doc.pageCount > 1 ? "## Page \(pageIndex + 1)\n\n\(text)" : text)
        } else {
            sections.append(text)
        }
        emitProgress(pageIndex + 1, doc.pageCount)
    }
    let joined = sections.filter { !$0.isEmpty }.joined(separator: "\n\n")
    do {
        try (joined.isEmpty ? "\n" : joined + "\n").write(toFile: output, atomically: true, encoding: .utf8)
    } catch { fail("无法写入文档", detail: error.localizedDescription) }
    if ocrPages > 0 { print("ocr-pages:\(ocrPages)") }
    exit(0)

case "video-to-mp4":
    guard args.count >= 6 else { fail("缺少输出路径") }
    exportVideoToMP4(input: args[2], output: args[3], preset: args[4].lowercased(), codec: args[5].lowercased())

case "video-to-audio", "audio-convert":
    guard args.count >= 5 else { fail("缺少输出路径") }
    let bitrate = args.count >= 6 ? (Int(args[5]) ?? 192) : 192
    exportAudio(input: args[2], output: args[3], ext: args[4].lowercased(), bitrateKbps: bitrate)

case "video-to-gif":
    guard args.count >= 7 else { fail("缺少输出路径") }
    exportVideoToGIF(input: args[2], output: args[3],
                     fps: Int(args[4]) ?? 10, maxWidth: Int(args[5]) ?? 640, maxSeconds: Int(args[6]) ?? 30)

case "video-frame":
    guard args.count >= 4 else { fail("缺少输出路径") }
    exportVideoFrame(input: args[2], output: args[3])

case "decode-text":
    guard args.count >= 4 else { fail("缺少输出路径") }
    let data = try? Data(contentsOf: URL(fileURLWithPath: args[2]))
    guard let rawData = data else { fail("无法读取文档（可能已加密或格式损坏）") }
    let normalizeLf = args.count >= 5 && args[4] == "lf"
    let cfEncodings: [CFStringEncodings] = [.GB_18030_2000, .big5, .shiftJIS, .EUC_KR]
    var decoded: String? = String(data: rawData, encoding: .utf8)
    if decoded == nil {
        for cfEnc in cfEncodings {
            let nsEnc = CFStringConvertEncodingToNSStringEncoding(CFStringEncoding(cfEnc.rawValue))
            if let text = String(data: rawData, encoding: String.Encoding(rawValue: nsEnc)) {
                decoded = text
                break
            }
        }
    }
    if decoded == nil {
        decoded = String(data: rawData, encoding: .utf16)
            ?? String(data: rawData, encoding: .windowsCP1252)
            ?? String(data: rawData, encoding: .isoLatin1)
    }
    guard var text = decoded else { fail("无法读取文档（可能已加密或格式损坏）") }
    if normalizeLf {
        text = text.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n")
    }
    do {
        try text.write(toFile: args[3], atomically: true, encoding: .utf8)
        exit(0)
    } catch { fail("无法写入文档", detail: error.localizedDescription) }

default:
    break
}

guard args.count >= 4 else { fail("缺少输出路径") }
let input = args[2], output = args[3]
let application = NSApplication.shared
application.setActivationPolicy(.prohibited)
application.finishLaunching()

if mode == "word-pdf" {
    do {
        let type: NSAttributedString.DocumentType = URL(fileURLWithPath: input).pathExtension.lowercased() == "doc" ? .docFormat : .officeOpenXML
        let content = NSMutableAttributedString(attributedString: try NSAttributedString(url: URL(fileURLWithPath: input), options: [.documentType: type], documentAttributes: nil))
        if args.count == 5 {
            struct Attachment: Decodable { let Marker: String; let Path: String; let Width: Double; let Height: Double }
            let attachments = try JSONDecoder().decode([Attachment].self, from: Data(contentsOf: URL(fileURLWithPath: args[4])))
            for item in attachments {
                let range = (content.string as NSString).range(of: item.Marker)
                guard range.location != NSNotFound, let image = NSImage(contentsOfFile: item.Path) else { fail("无法还原 Word 图片") }
                image.size = NSSize(width: item.Width, height: item.Height)
                let attachment = NSTextAttachment()
                attachment.attachmentCell = NSTextAttachmentCell(imageCell: image)
                content.replaceCharacters(in: range, with: NSAttributedString(attachment: attachment))
            }
        }
        let info = printInfo()
        let width = info.paperSize.width - info.leftMargin - info.rightMargin
        let view = NSTextView(frame: NSRect(x: 0, y: 0, width: width, height: 728))
        view.textContainerInset = .zero
        view.textContainer?.lineFragmentPadding = 0
        view.textContainer?.containerSize = NSSize(width: width, height: CGFloat.greatestFiniteMagnitude)
        view.textStorage?.setAttributedString(content)
        if let manager = view.layoutManager, let container = view.textContainer {
            manager.ensureLayout(for: container)
            view.setFrameSize(NSSize(width: width, height: max(1, ceil(manager.usedRect(for: container).height))))
        }
        savePDF(NSPrintOperation(view: view, printInfo: info), output)
    } catch { fail("无法读取 Word 文档（可能已加密或格式损坏）", detail: error.localizedDescription) }
} else if mode == "rich-convert" {
    guard args.count >= 5 else { fail("缺少输出路径") }
    let target = args[4].lowercased()
    do {
        let ext = URL(fileURLWithPath: input).pathExtension.lowercased()
        var readOptions: [NSAttributedString.DocumentReadingOptionKey: Any] = [:]
        switch ext {
        case "rtf": readOptions[.documentType] = NSAttributedString.DocumentType.rtf
        case "rtfd": readOptions[.documentType] = NSAttributedString.DocumentType.rtfd
        case "html", "htm": readOptions[.documentType] = NSAttributedString.DocumentType.html
        case "webarchive": readOptions[.documentType] = NSAttributedString.DocumentType.webArchive
        case "odt": readOptions[.documentType] = NSAttributedString.DocumentType.openDocument
        case "doc": readOptions[.documentType] = NSAttributedString.DocumentType.docFormat
        case "docx": readOptions[.documentType] = NSAttributedString.DocumentType.officeOpenXML
        default: break
        }
        let content = try NSAttributedString(url: URL(fileURLWithPath: input), options: readOptions, documentAttributes: nil)
        if target == "txt" {
            try (content.string + "\n").write(toFile: output, atomically: true, encoding: .utf8)
            exit(0)
        } else if target == "docx" {
            let data = try content.data(from: NSRange(location: 0, length: content.length),
                                        documentAttributes: [.documentType: NSAttributedString.DocumentType.officeOpenXML])
            try data.write(to: URL(fileURLWithPath: output))
            exit(0)
        } else if target == "pdf" {
            let info = printInfo()
            let width = info.paperSize.width - info.leftMargin - info.rightMargin
            let view = NSTextView(frame: NSRect(x: 0, y: 0, width: width, height: 728))
            view.textContainerInset = .zero
            view.textContainer?.lineFragmentPadding = 0
            view.textContainer?.containerSize = NSSize(width: width, height: CGFloat.greatestFiniteMagnitude)
            view.textStorage?.setAttributedString(content)
            if let manager = view.layoutManager, let container = view.textContainer {
                manager.ensureLayout(for: container)
                view.setFrameSize(NSSize(width: width, height: max(1, ceil(manager.usedRect(for: container).height))))
            }
            savePDF(NSPrintOperation(view: view, printInfo: info), output)
        } else {
            fail("不支持的转换模式")
        }
    } catch { fail("无法读取文档（可能已加密或格式损坏）", detail: error.localizedDescription) }
} else if mode == "html-pdf" {
    let printer = HTMLPrinter(input: input, output: output)
    withExtendedLifetime(printer) { application.run() }
} else { fail("不支持的转换模式") }
