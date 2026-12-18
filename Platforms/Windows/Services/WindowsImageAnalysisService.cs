using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Windows image analysis service using the built-in OS WinRT OCR engine (Windows.Media.Ocr)
/// and Win32 IPropertyStore EXIF metadata, with optional ONNX DirectML face/scene pack support.
/// </summary>
public sealed class WindowsImageAnalysisService : IImageAnalysisService
{
    public async Task<ImageAnalysisResult> AnalyzeImageAsync(string filePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new ImageAnalysisResult();

        var recognizedTexts = await RecognizeTextAsync(filePath, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var shell = await Task.Run(() => WindowsShellNative.ReadPropertyStoreMetadata(filePath), ct).ConfigureAwait(false);
        var imageInfo = shell.ImageInfo;

        string? cameraInfo = null;
        PhotoDateInfo? dateInfo = null;
        LocationInfo? locationInfo = null;

        if (imageInfo != null)
        {
            var parts = new[] { imageInfo.CameraMake, imageInfo.CameraModel }
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToArray();
            if (parts.Length > 0)
                cameraInfo = string.Join(" ", parts);

            if (imageInfo.PhotoTakenDate is { } taken)
            {
                dateInfo = new PhotoDateInfo
                {
                    TakenAt = taken,
                    YearMonth = taken.ToString("yyyy-MM"),
                    Day = taken.ToString("yyyy-MM-dd")
                };
            }

            if (imageInfo.Latitude != 0 || imageInfo.Longitude != 0)
            {
                locationInfo = new LocationInfo
                {
                    Latitude = imageInfo.Latitude,
                    Longitude = imageInfo.Longitude
                };
            }
        }

        return new ImageAnalysisResult
        {
            RecognizedTexts = recognizedTexts,
            CameraInfo = cameraInfo,
            DateInfo = dateInfo,
            Location = locationInfo
        };
    }

    public float ComputeFaceDistance(byte[] print1, byte[] print2)
    {
        if (print1.Length == 0 || print1.Length != print2.Length || print1.Length % sizeof(float) != 0)
            return float.MaxValue;

        var count = print1.Length / sizeof(float);
        double sum = 0;
        for (var i = 0; i < count; i++)
        {
            var diff = BitConverter.ToSingle(print1, i * sizeof(float)) - BitConverter.ToSingle(print2, i * sizeof(float));
            sum += diff * diff;
        }
        return (float)Math.Sqrt(sum);
    }

    internal static async Task<List<RecognizedText>> RecognizeTextAsync(string filePath, CancellationToken ct)
    {
        var results = new List<RecognizedText>();
        try
        {
            var engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null)
            {
                var fallbackLang = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault();
                if (fallbackLang != null)
                    engine = OcrEngine.TryCreateFromLanguage(fallbackLang);
            }
            if (engine == null)
                return results;

            ct.ThrowIfCancellationRequested();
            var fullPath = Path.GetFullPath(filePath);
            var storageFile = await StorageFile.GetFileFromPathAsync(fullPath).AsTask(ct).ConfigureAwait(false);
            using var stream = await storageFile.OpenAsync(FileAccessMode.Read).AsTask(ct).ConfigureAwait(false);
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);

            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0
                || decoder.PixelWidth > OcrEngine.MaxImageDimension
                || decoder.PixelHeight > OcrEngine.MaxImageDimension)
            {
                var scale = Math.Min(
                    (double)OcrEngine.MaxImageDimension / Math.Max(1u, decoder.PixelWidth),
                    (double)OcrEngine.MaxImageDimension / Math.Max(1u, decoder.PixelHeight));
                var transform = new BitmapTransform
                {
                    ScaledWidth = (uint)Math.Max(1, Math.Floor(decoder.PixelWidth * scale)),
                    ScaledHeight = (uint)Math.Max(1, Math.Floor(decoder.PixelHeight * scale))
                };
                using var scaledBitmap = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);
                var ocr = await engine.RecognizeAsync(scaledBitmap).AsTask(ct).ConfigureAwait(false);
                CollectLines(ocr, results);
                return results;
            }

            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied).AsTask(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var ocrResult = await engine.RecognizeAsync(softwareBitmap).AsTask(ct).ConfigureAwait(false);
            CollectLines(ocrResult, results);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // Unsupported image formats or missing language packs gracefully return empty OCR text.
        }

        return results;
    }

    private static void CollectLines(OcrResult ocrResult, List<RecognizedText> results)
    {
        if (ocrResult?.Lines == null) return;
        foreach (var line in ocrResult.Lines)
        {
            var text = line.Text?.Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;

            var keywords = line.Words
                .Select(w => w.Text?.Trim())
                .Where(w => !string.IsNullOrWhiteSpace(w))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            results.Add(new RecognizedText
            {
                Text = text,
                Confidence = 0.9f,
                Keywords = keywords
            });
        }
    }
}
