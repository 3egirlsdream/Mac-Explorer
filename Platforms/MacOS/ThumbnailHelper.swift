import AVFoundation
import Foundation
import ImageIO
import QuickLookThumbnailing
import UniformTypeIdentifiers

let arguments = CommandLine.arguments

func writePNG(_ image: CGImage, to outputURL: URL) -> Bool {
    guard let destination = CGImageDestinationCreateWithURL(
        outputURL as CFURL, UTType.png.identifier as CFString, 1, nil) else { return false }
    CGImageDestinationAddImage(destination, image, nil)
    return CGImageDestinationFinalize(destination)
}

func downsample(_ source: CGImageSource, size: Double) -> CGImage? {
    CGImageSourceCreateThumbnailAtIndex(source, 0, [
        kCGImageSourceCreateThumbnailFromImageAlways: true,
        kCGImageSourceCreateThumbnailWithTransform: true,
        kCGImageSourceThumbnailMaxPixelSize: max(1, size)
    ] as CFDictionary)
}

func renderArtwork(from url: URL, to outputURL: URL, size: Double) async -> Int32 {
    let asset = AVURLAsset(url: url)
    let metadata = (try? await asset.load(.commonMetadata)) ?? []
    let artwork = AVMetadataItem.metadataItems(from: metadata, filteredByIdentifier: .commonIdentifierArtwork)
    for item in artwork.prefix(4) {
        guard let data = try? await item.load(.dataValue), data.count <= 8 * 1024 * 1024,
              let source = CGImageSourceCreateWithData(data as CFData,
                  [kCGImageSourceShouldCache: false] as CFDictionary),
              let image = downsample(source, size: min(size, 2048)) else { continue }
        return writePNG(image, to: outputURL) ? 0 : 1
    }
    // Absence of cover art is expected. Do not substitute a Quick Look glyph.
    return 4
}

func runArtworkSync(inputURL: URL, outputURL: URL, size: Double) -> Int32 {
    let sem = DispatchSemaphore(value: 0)
    var code: Int32 = 3
    Task.detached {
        code = await renderArtwork(from: inputURL, to: outputURL, size: size)
        sem.signal()
    }
    _ = sem.wait(timeout: .now() + 3)
    return code
}

func runImageOrFace(inputURL: URL, outputURL: URL, size: Double, mode: String, face: [Double]) -> Int32 {
    guard (mode == "image") || (mode == "face" && face.count == 4),
          let source = CGImageSourceCreateWithURL(inputURL as CFURL,
              [kCGImageSourceShouldCache: false] as CFDictionary) else { return 2 }
    var decodeSize = size
    if mode == "face" {
        guard face.allSatisfy({ $0.isFinite }), face[2] > 0, face[3] > 0,
              let properties = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let pixelWidth = properties[kCGImagePropertyPixelWidth] as? NSNumber,
              let pixelHeight = properties[kCGImagePropertyPixelHeight] as? NSNumber else { return 2 }
        let orientation = (properties[kCGImagePropertyOrientation] as? NSNumber)?.intValue ?? 1
        let width = (5...8).contains(orientation) ? pixelHeight.doubleValue : pixelWidth.doubleValue
        let height = (5...8).contains(orientation) ? pixelWidth.doubleValue : pixelHeight.doubleValue
        let cropSize = max(min(1, face[2] * 1.6) * width, min(1, face[3] * 1.6) * height)
        guard width > 0, height > 0, cropSize > 0 else { return 2 }
        decodeSize = min(max(width, height), ceil(size * max(width, height) / cropSize))
    }
    guard var image = downsample(source, size: decodeSize) else { return 1 }
    if mode == "face" {
        let width = Double(image.width), height = Double(image.height)
        let cropWidth = min(width, max(1, (face[2] * width * 1.6).rounded()))
        let cropHeight = min(height, max(1, (face[3] * height * 1.6).rounded()))
        let x = min(width - cropWidth, max(0, ((face[0] + face[2] / 2) * width - cropWidth / 2).rounded()))
        let y = min(height - cropHeight, max(0, ((1 - face[1] - face[3] / 2) * height - cropHeight / 2).rounded()))
        guard let cropped = image.cropping(to: CGRect(x: x, y: y, width: cropWidth, height: cropHeight)) else { return 1 }
        image = cropped
        let scale = min(1, size / Double(max(image.width, image.height)))
        let targetWidth = max(1, Int((Double(image.width) * scale).rounded()))
        let targetHeight = max(1, Int((Double(image.height) * scale).rounded()))
        guard let context = CGContext(data: nil, width: targetWidth, height: targetHeight,
            bitsPerComponent: 8, bytesPerRow: 0, space: CGColorSpaceCreateDeviceRGB(),
            bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return 1 }
        context.interpolationQuality = .high
        context.draw(image, in: CGRect(x: 0, y: 0, width: targetWidth, height: targetHeight))
        guard let resized = context.makeImage() else { return 1 }
        image = resized
    }
    return writePNG(image, to: outputURL) ? 0 : 1
}

func runQuickLook(inputURL: URL, outputURL: URL, size: Double) -> (Int32, String?) {
    let request = QLThumbnailGenerator.Request(
        fileAt: inputURL,
        size: CGSize(width: max(32, size), height: max(32, size)),
        scale: 1,
        representationTypes: .thumbnail
    )
    let semaphore = DispatchSemaphore(value: 0)
    var exitCode: Int32 = 1
    var errorMessage: String? = nil

    QLThumbnailGenerator.shared.generateBestRepresentation(for: request) { representation, error in
        defer { semaphore.signal() }
        guard error == nil, let image = representation?.cgImage else {
            if let error {
                let nsError = error as NSError
                if nsError.domain == QLThumbnailErrorDomain,
                   let code = QLThumbnailError.Code(rawValue: nsError.code),
                   code == .generationFailed || code == .noCachedThumbnail || code == .noCloudThumbnail || code == .requestInvalid {
                    exitCode = 4
                    return
                }
                errorMessage = error.localizedDescription
            }
            return
        }
        guard writePNG(image, to: outputURL) else {
            errorMessage = "Could not write PNG thumbnail"
            return
        }
        exitCode = 0
    }

    if semaphore.wait(timeout: .now() + 3) == .timedOut {
        return (3, "Quick Look thumbnail generation timed out")
    }
    return (exitCode, errorMessage)
}

func runServer() -> Never {
    let outLock = NSLock()
    let workSem = DispatchSemaphore(value: 4)
    let workQueue = DispatchQueue(label: "com.macexplorer.thumbnail.server", qos: .utility, attributes: .concurrent)

    func writeResponse(id: Int64, exitCode: Int32, error: String?) {
        var dict: [String: Any] = ["id": id, "exitCode": Int(exitCode)]
        if let error { dict["error"] = error }
        guard let data = try? JSONSerialization.data(withJSONObject: dict),
              let text = String(data: data, encoding: .utf8) else { return }
        outLock.lock()
        print(text)
        fflush(stdout)
        outLock.unlock()
    }

    while let line = readLine(strippingNewline: true) {
        if line.isEmpty { continue }
        guard let data = line.data(using: .utf8),
              let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { continue }
        if let cmd = obj["cmd"] as? String, cmd == "quit" {
            exit(0)
        }
        guard let id = (obj["id"] as? NSNumber)?.int64Value,
              let input = obj["input"] as? String,
              let output = obj["output"] as? String,
              let size = (obj["size"] as? NSNumber)?.doubleValue, size.isFinite, size > 0 else {
            if let id = (obj["id"] as? NSNumber)?.int64Value {
                writeResponse(id: id, exitCode: 2, error: "invalid request")
            }
            continue
        }
        let mode = (obj["mode"] as? String) ?? "quicklook"
        let face = (obj["face"] as? [NSNumber])?.map { $0.doubleValue } ?? []
        let inputURL = URL(fileURLWithPath: input)
        let outputURL = URL(fileURLWithPath: output)

        workSem.wait()
        workQueue.async {
            defer { workSem.signal() }
            autoreleasepool {
                switch mode {
                case "artwork":
                    writeResponse(id: id, exitCode: runArtworkSync(inputURL: inputURL, outputURL: outputURL, size: size), error: nil)
                case "image", "face":
                    writeResponse(id: id, exitCode: runImageOrFace(inputURL: inputURL, outputURL: outputURL, size: size, mode: mode, face: face), error: nil)
                default:
                    let (code, err) = runQuickLook(inputURL: inputURL, outputURL: outputURL, size: size)
                    writeResponse(id: id, exitCode: code, error: err)
                }
            }
        }
    }
    exit(0)
}

if arguments.count == 2 && arguments[1] == "--server" {
    runServer()
}

guard arguments.count >= 4,
      let size = Double(arguments[3]), size.isFinite, size > 0 else {
    fputs("usage: MacExplorer.Thumbnail <input> <output.png> <size> [image|artwork|face x y width height]\n", stderr)
    exit(2)
}

let inputURL = URL(fileURLWithPath: CommandLine.arguments[1])
let outputURL = URL(fileURLWithPath: CommandLine.arguments[2])

if arguments.count == 5 && arguments[4] == "artwork" {
    exit(runArtworkSync(inputURL: inputURL, outputURL: outputURL, size: size))
}

if arguments.count > 4 {
    let mode = arguments[4]
    let face = mode == "face" && arguments.count == 9 ? arguments[5...8].compactMap(Double.init) : []
    exit(runImageOrFace(inputURL: inputURL, outputURL: outputURL, size: size, mode: mode, face: face))
}

let (qlCode, qlError) = runQuickLook(inputURL: inputURL, outputURL: outputURL, size: size)
if let qlError {
    fputs("\(qlError)\n", stderr)
}
exit(qlCode)
