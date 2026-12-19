using System.Diagnostics;
using System.Text;

namespace MacExplorer.Services.Impl;

/// <summary>
/// Opt-in monotonic startup stage recorder enabled only when MACEXPLORER_STARTUP_TRACE_FILE is set.
/// Records only fixed stage names, elapsed milliseconds from Main entry, and managed thread IDs.
/// </summary>
internal static class StartupProfiler
{
    private static readonly object Sync = new();
    private static long _startTimestamp;
    private static string? _traceFilePath;
    private static StreamWriter? _writer;
    private static bool _enabled;
    private static readonly HashSet<string> RecordedOnce = new(StringComparer.Ordinal);

    public static bool IsEnabled => Volatile.Read(ref _enabled);

    public static void Start()
    {
        var path = Environment.GetEnvironmentVariable("MACEXPLORER_STARTUP_TRACE_FILE");
        if (string.IsNullOrWhiteSpace(path))
            return;

        lock (Sync)
        {
            if (_enabled)
                return;

            _startTimestamp = Stopwatch.GetTimestamp();
            _traceFilePath = path;
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                _writer = new StreamWriter(
                    new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                {
                    AutoFlush = true
                };
                _enabled = true;
            }
            catch
            {
                _writer = null;
                _traceFilePath = null;
                _enabled = false;
                return;
            }
        }

        Mark("main_entered", includeQpc: true);
    }

    public static void Mark(string stage, bool once = false, bool includeQpc = false)
    {
        if (!Volatile.Read(ref _enabled))
            return;

        var nowQpc = Stopwatch.GetTimestamp();
        var elapsedMs = Stopwatch.GetElapsedTime(_startTimestamp, nowQpc).TotalMilliseconds;
        var threadId = Environment.CurrentManagedThreadId;

        lock (Sync)
        {
            if (!_enabled || _writer == null)
                return;
            if (once && !RecordedOnce.Add(stage))
                return;

            try
            {
                _writer.Write("{\"stage\":\"");
                _writer.Write(stage);
                _writer.Write("\",\"ms\":");
                _writer.Write(elapsedMs.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
                _writer.Write(",\"tid\":");
                _writer.Write(threadId);
                if (includeQpc || stage is "tray_summon_received" or "tray_summon_revealed")
                {
                    _writer.Write(",\"qpc\":");
                    _writer.Write(nowQpc);
                    _writer.Write(",\"freq\":");
                    _writer.Write(Stopwatch.Frequency);
                }
                _writer.WriteLine('}');
            }
            catch
            {
                // Never let diagnostic logging affect startup behavior.
            }
        }
    }

    public static void Stop()
    {
        lock (Sync)
        {
            if (!_enabled)
                return;
            _enabled = false;
            try { _writer?.Dispose(); } catch { }
            _writer = null;
            _traceFilePath = null;
            RecordedOnce.Clear();
        }
    }
}
