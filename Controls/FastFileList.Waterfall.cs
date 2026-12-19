using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services;

namespace MacExplorer.Controls;

/// <summary>Asynchronous image header ratio reader and debounced reflow for justified waterfall rows.</summary>
public sealed partial class FastFileList
{
    private const int WaterfallRatioBatchSize = 64;
    private const int WaterfallRatioCacheLimit = 4096;

    private readonly record struct AspectRatioKey(string Path, DateTime Modified, long Size);

    private readonly Dictionary<AspectRatioKey, double> _aspectRatios = [];
    private readonly Queue<AspectRatioKey> _aspectRatioOrder = new();
    private readonly HashSet<AspectRatioKey> _aspectRatioMisses = [];
    private CancellationTokenSource? _waterfallRatioRead;
    private DispatcherTimer? _waterfallReflowTimer;
    private bool _waterfallReflowPending;

    private static AspectRatioKey GetAspectRatioKey(FileSystemEntry entry)
        => new(entry.FullPath, entry.LastModified, entry.Size);

    private static bool IsHeaderReadableImage(FileSystemEntry entry)
    {
        if (entry.IsDirectory || entry.IsVirtual || !Path.IsPathFullyQualified(entry.FullPath))
            return false;
        var ext = string.IsNullOrEmpty(entry.Extension) ? Path.GetExtension(entry.Name) : entry.Extension;
        return ext.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".ico" or ".tif" or ".tiff" => true,
            _ => false
        };
    }

    private static bool IsMediaRatioCandidate(FileSystemEntry entry)
    {
        if (entry.IsDirectory || entry.IsVirtual)
            return false;
        var ext = (string.IsNullOrEmpty(entry.Extension) ? Path.GetExtension(entry.Name) : entry.Extension).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".ico"
            or ".heic" or ".heif" or ".avif" or ".tif" or ".tiff" or ".psd" or ".svg"
            or ".cr2" or ".cr3" or ".nef" or ".arw" or ".orf" or ".rw2" or ".raf" or ".dng"
            or ".mp4" or ".mov" or ".m4v" or ".mkv" or ".avi" or ".webm";
    }

    private double GetWaterfallAspectRatio(int index)
    {
        var entry = _rows[index];
        var key = GetAspectRatioKey(entry);
        if (_aspectRatios.TryGetValue(key, out var ratio))
            return ratio;
        if (entry.IsDirectory || entry.IsVirtual || !IsMediaRatioCandidate(entry))
            return 1.0;
        return FastFileListLayout.DefaultPhotoRatio;
    }

    /// <summary>Pre-seeds waterfall ratios from already decoded thumbnails in memory before building layout.</summary>
    private void SeedAspectRatiosFromCachedImages()
    {
        if (_rows.Count == 0) return;
        var (first, end) = _layout.Count == _rows.Count
            ? VisibleRange
            : (0, Math.Min(_rows.Count, 80));
        var from = Math.Max(0, first - 16);
        var to = Math.Min(_rows.Count, Math.Max(end + 24, from + 80));
        for (var i = from; i < to; i++)
        {
            var entry = _rows[i];
            if (entry.IsDirectory || entry.IsVirtual) continue;
            var key = GetAspectRatioKey(entry);
            if (_aspectRatios.ContainsKey(key)) continue;
            if (_images.TryGetCachedRatio(entry) is { } ratio)
                StoreAspectRatio(key, Math.Clamp(ratio, FastFileListLayout.MinAspectRatio, FastFileListLayout.MaxAspectRatio));
        }
    }

    private void RecordEntryAspectRatio(FileSystemEntry entry, int width, int height)
    {
        if (entry.IsDirectory || width <= 0 || height <= 0) return;
        var ratio = Math.Clamp((double)width / height, FastFileListLayout.MinAspectRatio, FastFileListLayout.MaxAspectRatio);
        var key = GetAspectRatioKey(entry);
        if (_aspectRatios.TryGetValue(key, out var existing) && Math.Abs(existing - ratio) < 0.015)
            return;
        StoreAspectRatio(key, ratio);
        if (IsGrid && GridLayoutStyle == GridLayoutStyle.Waterfall && EnsureIndices().ContainsKey(entry.FullPath))
            QueueWaterfallReflow();
    }

    private void StoreAspectRatio(AspectRatioKey key, double ratio)
    {
        if (!_aspectRatios.ContainsKey(key))
        {
            _aspectRatioOrder.Enqueue(key);
            if (_aspectRatios.Count >= WaterfallRatioCacheLimit && _aspectRatioOrder.Count > 0)
                _aspectRatios.Remove(_aspectRatioOrder.Dequeue());
        }
        _aspectRatios[key] = ratio;
        _aspectRatioMisses.Remove(key);
    }

    private void CancelWaterfallRatioRead()
    {
        _waterfallRatioRead?.Cancel();
        _waterfallRatioRead?.Dispose();
        _waterfallRatioRead = null;
        _waterfallReflowTimer?.Stop();
        _waterfallReflowPending = false;
    }

    private void ScheduleWaterfallRatioScan(int first, int end)
    {
        if (!IsGrid || GridLayoutStyle != GridLayoutStyle.Waterfall || IsLoading || _isSizing || IsLayoutMorphActive || _rows.Count == 0)
            return;
        if (_waterfallRatioRead != null)
            return;

        var lookahead = Math.Min(_rows.Count, end + Math.Max(8, _layout.Columns * 2));
        List<FileSystemEntry>? batch = null;
        for (var i = first; i < lookahead && (batch?.Count ?? 0) < WaterfallRatioBatchSize; i++)
        {
            var entry = _rows[i];
            if (!IsHeaderReadableImage(entry)) continue;
            var key = GetAspectRatioKey(entry);
            if (_aspectRatios.ContainsKey(key) || _aspectRatioMisses.Contains(key)) continue;
            (batch ??= new List<FileSystemEntry>(Math.Min(WaterfallRatioBatchSize, lookahead - i))).Add(entry);
        }

        if (batch is not { Count: > 0 })
            return;

        var cts = new CancellationTokenSource();
        _waterfallRatioRead = cts;
        _ = ReadWaterfallRatioBatchAsync(batch, cts);
    }

    private async Task ReadWaterfallRatioBatchAsync(List<FileSystemEntry> batch, CancellationTokenSource request)
    {
        try
        {
            var token = request.Token;
            var results = await Task.Run(() =>
            {
                var ratios = new double?[batch.Count];
                Parallel.For(0, batch.Count, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 6),
                    CancellationToken = token
                }, i =>
                {
                    ratios[i] = ImageHeaderReader.TryReadDisplayRatio(batch[i].FullPath);
                });
                return ratios;
            }, token);

            if (request.IsCancellationRequested || !ReferenceEquals(_waterfallRatioRead, request))
                return;

            _waterfallRatioRead = null;
            var changed = false;
            for (var i = 0; i < batch.Count; i++)
            {
                var key = GetAspectRatioKey(batch[i]);
                if (results[i] is { } ratio)
                {
                    var clamped = Math.Clamp(ratio, FastFileListLayout.MinAspectRatio, FastFileListLayout.MaxAspectRatio);
                    if (!_aspectRatios.TryGetValue(key, out var prev) || Math.Abs(prev - clamped) >= 0.015)
                    {
                        StoreAspectRatio(key, clamped);
                        changed = true;
                    }
                }
                else
                {
                    if (_aspectRatioMisses.Count >= WaterfallRatioCacheLimit)
                        _aspectRatioMisses.Clear();
                    _aspectRatioMisses.Add(key);
                }
            }

            if (changed)
                QueueWaterfallReflow();
            else if (_attached && IsGrid && GridLayoutStyle == GridLayoutStyle.Waterfall)
            {
                var (first, end) = VisibleRange;
                ScheduleWaterfallRatioScan(first, end);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_waterfallRatioRead, request))
                _waterfallRatioRead = null;
            request.Dispose();
        }
    }

    private void QueueWaterfallReflow()
    {
        if (!_attached || !IsGrid || GridLayoutStyle != GridLayoutStyle.Waterfall || _isSizing || IsLayoutMorphActive)
            return;
        _waterfallReflowPending = true;
        _waterfallReflowTimer ??= CreateWaterfallReflowTimer();
        if (!_waterfallReflowTimer.IsEnabled)
            _waterfallReflowTimer.Start();
    }

    private DispatcherTimer CreateWaterfallReflowTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_waterfallReflowPending || !_attached || !IsGrid || GridLayoutStyle != GridLayoutStyle.Waterfall || _isSizing || IsLayoutMorphActive)
                return;
            _waterfallReflowPending = false;
            ReflowPreservingAnchor();
        };
        return timer;
    }

    private void ReflowPreservingAnchor()
    {
        if (_rows.Count == 0) return;
        var (first, _) = VisibleRange;
        var anchor = first < _rows.Count ? first : -1;
        var anchorY = anchor >= 0 ? _layout.Bounds(anchor).Y - _offset : 0;
        BuildLayout();
        if (anchor >= 0)
            _offset = _layout.Bounds(anchor).Y - anchorY;
        _offset = ClampOffset(_offset);
        UpdateScrollGeometry();
        ScheduleVisibleUpdate();
        InvalidateVisual();
        ViewportChanged?.Invoke();
    }
}
