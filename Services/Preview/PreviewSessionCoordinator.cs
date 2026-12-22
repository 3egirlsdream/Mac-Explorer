using MacExplorer.Models;

namespace MacExplorer.Services.Preview;

/// <summary>
/// Per-host preview session coordinator managing monotonic generations, cancellation tokens,
/// temporary archive extraction cleanup ordering (dispose views and bitmaps before deleting files),
/// active preview host tracking, and non-blocking memory reclamation on close.
/// </summary>
internal sealed class PreviewSessionCoordinator : IDisposable
{
    private static int _activeHostCount;
    private readonly List<string> _temporaryFiles = [];
    private readonly object _tempGate = new();
    private CancellationTokenSource? _activeCts;
    private int _generation;
    private long _trackedBitmapBytes;
    private bool _isHostActive;
    private bool _disposed;

    public static int ActiveHostCount => Volatile.Read(ref _activeHostCount);
    public int Generation => Volatile.Read(ref _generation);
    public event Action? PluginProvidersChanged;

    private IPreviewPluginProviderChangeSource? _providerSource;

    public void AttachProviderSource(IPreviewPluginProviderChangeSource? source)
    {
        if (ReferenceEquals(_providerSource, source)) return;
        if (_providerSource != null)
            _providerSource.ProvidersChanged -= OnProvidersChanged;
        _providerSource = source;
        if (_providerSource != null)
            _providerSource.ProvidersChanged += OnProvidersChanged;
    }

    private void OnProvidersChanged()
    {
        if (!_disposed)
            PluginProvidersChanged?.Invoke();
    }

    public void SetHostActive(bool active)
    {
        if (_disposed || _isHostActive == active) return;
        _isHostActive = active;
        if (active)
            Interlocked.Increment(ref _activeHostCount);
        else
            Interlocked.Decrement(ref _activeHostCount);
    }

    public (int Generation, CancellationToken Token) BeginRequest(CancellationToken linkedToken = default)
    {
        CancelActive();
        var next = Interlocked.Increment(ref _generation);
        var cts = linkedToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(linkedToken)
            : new CancellationTokenSource();
        _activeCts = cts;
        return (next, cts.Token);
    }

    public bool IsCurrent(int generation, CancellationToken token)
        => !_disposed && generation == Volatile.Read(ref _generation) && !token.IsCancellationRequested;

    public void CancelActive()
    {
        Interlocked.Increment(ref _generation);
        var cts = Interlocked.Exchange(ref _activeCts, null);
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    public void RegisterTemporaryFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        lock (_tempGate) _temporaryFiles.Add(path);
    }

    public void TrackBitmapBytes(long deltaBytes)
        => Interlocked.Add(ref _trackedBitmapBytes, deltaBytes);

    /// <summary>
    /// Cleans up temporary archive extracts AFTER callers have disposed native views and decoded bitmaps.
    /// </summary>
    public void DeleteTrackedTemporaryFiles()
    {
        string[] paths;
        lock (_tempGate)
        {
            if (_temporaryFiles.Count == 0) return;
            paths = _temporaryFiles.ToArray();
            _temporaryFiles.Clear();
        }
        foreach (var path in paths)
            DeleteTemporaryFileSafe(path);
    }

    public void NotifyPreviewClosed(bool releasePoolIfIdle = true)
    {
        var released = Interlocked.Exchange(ref _trackedBitmapBytes, 0);
        SetHostActive(false);
        DeleteTrackedTemporaryFiles();
        var remainingHosts = Math.Max(0, Volatile.Read(ref _activeHostCount));
        if (releasePoolIfIdle && remainingHosts == 0)
            PreviewCloseHooks.NotifyAllPreviewHostsClosed();
        if (released > 0 || remainingHosts == 0)
            MemoryPressureRelief.Current.NotifyPreviewClosed(released, remainingHosts == 0);
    }

    public static bool IsFileTooLargeForPreview(FileSystemEntry entry, string resolvedPath, long maxBytes)
    {
        try
        {
            var size = entry.Size > 0 ? entry.Size : new FileInfo(resolvedPath).Length;
            return size > maxBytes;
        }
        catch
        {
            return false;
        }
    }

    public static void DeleteTemporaryFileSafe(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (directory != null && Path.GetFileName(Path.GetDirectoryName(directory)) == "MacExplorer-archive-temp")
                Directory.Delete(directory, recursive: true);
            else if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_providerSource != null)
        {
            _providerSource.ProvidersChanged -= OnProvidersChanged;
            _providerSource = null;
        }
        CancelActive();
        NotifyPreviewClosed();
    }
}

internal interface IPreviewPluginProviderChangeSource
{
    event Action? ProvidersChanged;
}

internal static class PreviewCloseHooks
{
    private static Action? _onAllHostsClosed;

    internal static void RegisterAllHostsClosed(Action callback)
        => _onAllHostsClosed += callback;

    internal static void UnregisterAllHostsClosed(Action callback)
        => _onAllHostsClosed -= callback;

    internal static void NotifyAllPreviewHostsClosed()
        => _onAllHostsClosed?.Invoke();
}
