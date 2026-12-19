using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;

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

    internal static bool HasAvailableOcrLanguages() => WindowsOcrNative.HasAvailableLanguages();

    internal static Task<List<RecognizedText>> RecognizeTextAsync(string filePath, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var results = new List<RecognizedText>();
            try
            {
                ct.ThrowIfCancellationRequested();
                var fullPath = Path.GetFullPath(filePath);
                var lines = WindowsOcrNative.RecognizeFile(fullPath, ct);
                foreach (var (text, words) in lines)
                {
                    var keywords = words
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
            catch (OperationCanceledException) { throw; }
            catch
            {
                // Unsupported image formats or missing language packs gracefully return empty OCR text.
            }

            return results;
        }, ct);
    }
}
