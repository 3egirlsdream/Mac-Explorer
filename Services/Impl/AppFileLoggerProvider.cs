using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace MacExplorer.Services.Impl;

internal sealed partial class AppFileLoggerProvider : ILoggerProvider
{
    public const string MainLogFileName = "macexplorer.log";
    public const string BackupLogFileName = "macexplorer.1.log";
    public const string CrashLogFileName = "macexplorer_crash.log";

    private const long MaxFileBytes = 512 * 1024;
    private const int RawTailLineLimit = 400;
    private const int MaxConsecutiveFrameworkFrames = 4;
    private const int MaxLinesPerEntry = 28;

    private readonly string _logDirectory;
    private readonly LogLevel _minimumLevel;
    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private readonly ConcurrentQueue<string> _pendingLines = new();
    private int _flushScheduled;
    private Task _flushTask = Task.CompletedTask;
    private TraceListener? _traceListener;
    private bool _disposed;

    [GeneratedRegex(@"^\[\d{2,4}[-:]\d{2}")]
    private static partial Regex EntryHeaderRegex();

    public AppFileLoggerProvider(string? logDirectory = null, LogLevel minimumLevel = LogLevel.Information)
    {
        _logDirectory = logDirectory ?? RuntimePaths.LogDirectory;
        _minimumLevel = minimumLevel;
    }

    public string MainLogPath => Path.Combine(_logDirectory, MainLogFileName);

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, ShortenCategory(categoryName));

    /// <summary>
    /// Captures Trace.TraceWarning / Trace.TraceError calls from views and native bridges
    /// without ingesting noisy Trace.WriteLine output (such as Avalonia's LogToTrace).
    /// </summary>
    internal void AttachTraceErrorListener()
    {
        lock (_gate)
        {
            if (_disposed || _traceListener != null) return;
            _traceListener = new ErrorTraceListener(this);
            Trace.Listeners.Add(_traceListener);
        }
    }

    public void Dispose()
    {
        TraceListener? listener;
        lock (_gate)
        {
            _disposed = true;
            listener = _traceListener;
            _traceListener = null;
        }
        if (listener != null)
            Trace.Listeners.Remove(listener);
        FlushAndWait(TimeSpan.FromSeconds(2));
    }

    internal bool IsEnabled(LogLevel level) => !_disposed && level != LogLevel.None && level >= _minimumLevel;

    internal void WriteLine(LogLevel level, string category, string message, Exception? exception)
    {
        if (!IsEnabled(level)) return;
        var sb = new StringBuilder(160);
        sb.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append("] [")
          .Append(LevelTag(level)).Append("] [").Append(category).Append("] ")
          .AppendLine(message);
        if (exception != null)
            sb.AppendLine(exception.ToString());

        _pendingLines.Enqueue(sb.ToString());
        ScheduleFlush();
    }

    private void ScheduleFlush()
    {
        if (_disposed || Interlocked.CompareExchange(ref _flushScheduled, 1, 0) != 0)
            return;
        _flushTask = Task.Run(FlushLoop);
    }

    private void FlushLoop()
    {
        try
        {
            FlushPendingSync();
        }
        finally
        {
            Interlocked.Exchange(ref _flushScheduled, 0);
            if (!_disposed && !_pendingLines.IsEmpty)
                ScheduleFlush();
        }
    }

    internal void FlushAndWait(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero) timeout = TimeSpan.Zero;
        if (_pendingLines.IsEmpty && _flushTask.IsCompleted) return;

        var started = Stopwatch.GetTimestamp();
        var drain = Task.Run(() =>
        {
            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
            TryFlushPending(remaining);
        });
        try { drain.Wait(timeout); } catch { }
    }

    internal void FlushPendingSync()
    {
        lock (_writeGate)
            FlushPendingCore();
    }

    private bool TryFlushPending(TimeSpan timeout)
    {
        if (!Monitor.TryEnter(_writeGate, timeout))
            return false;
        try
        {
            FlushPendingCore();
            return true;
        }
        finally
        {
            Monitor.Exit(_writeGate);
        }
    }

    private void FlushPendingCore()
    {
        if (_pendingLines.IsEmpty) return;
        var batch = new StringBuilder(512);
        while (_pendingLines.TryDequeue(out var line))
            batch.Append(line);
        if (batch.Length == 0) return;

        try
        {
            Directory.CreateDirectory(_logDirectory);
            var path = MainLogPath;
            RotateIfNeeded(path);
            File.AppendAllText(path, batch.ToString(), Encoding.UTF8);
        }
        catch
        {
            // Logging must never crash or block application workflows.
        }
    }

    private void RotateIfNeeded(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MaxFileBytes) return;
            var backup = Path.Combine(_logDirectory, BackupLogFileName);
            File.Move(path, backup, overwrite: true);
        }
        catch
        {
            // Ignore rotation contention.
        }
    }

    internal static string? FindPrimaryLogFile(string logDirectory)
    {
        var main = Path.Combine(logDirectory, MainLogFileName);
        if (File.Exists(main)) return main;
        var crash = Path.Combine(logDirectory, CrashLogFileName);
        if (File.Exists(crash)) return crash;
        var backup = Path.Combine(logDirectory, BackupLogFileName);
        if (File.Exists(backup)) return backup;
        return null;
    }

    internal static IReadOnlyList<string> ReadRecentLogLines(string logDirectory, int maxLines = 80)
    {
        var entries = ReadRecentLogEntries(logDirectory, maxLines);
        var flattened = new List<string>(entries.Sum(e => e.Count));
        foreach (var entry in entries)
            flattened.AddRange(entry);
        return flattened;
    }

    internal static IReadOnlyList<IReadOnlyList<string>> ReadRecentLogEntries(string logDirectory, int maxLines = 80)
    {
        if (maxLines <= 0) return [];

        var mainPath = Path.Combine(logDirectory, MainLogFileName);
        var backupPath = Path.Combine(logDirectory, BackupLogFileName);
        var crashPath = Path.Combine(logDirectory, CrashLogFileName);

        var mainEntries = ReadCompactedEntries(mainPath);
        if (mainEntries.Sum(e => e.Count) < 20 && File.Exists(backupPath))
        {
            var backupEntries = ReadCompactedEntries(backupPath);
            if (backupEntries.Count > 0)
            {
                backupEntries.AddRange(mainEntries);
                mainEntries = backupEntries;
            }
        }

        var crashEntries = ReadCompactedEntries(crashPath);
        if (mainEntries.Count == 0 && crashEntries.Count == 0)
            return [];

        if (crashEntries.Count == 0)
            return SelectRecentEntries(mainEntries, maxLines);

        if (mainEntries.Count == 0)
            return SelectRecentEntries(crashEntries, maxLines);

        var crashBudget = Math.Max(30, maxLines / 2);
        var selectedCrash = SelectRecentEntries(crashEntries, Math.Min(crashBudget, maxLines));
        var crashLines = selectedCrash.Sum(e => e.Count);
        var mainBudget = maxLines - crashLines - 1;
        var selectedMain = mainBudget > 0 ? SelectRecentEntries(mainEntries, mainBudget) : [];

        var result = new List<IReadOnlyList<string>>(selectedMain.Count + selectedCrash.Count + 1);
        result.AddRange(selectedMain);
        if (selectedMain.Count > 0)
            result.Add(["--- crash log ---"]);
        result.AddRange(selectedCrash);
        return result;
    }

    private static List<IReadOnlyList<string>> ReadCompactedEntries(string path)
    {
        var rawLines = ReadTailLines(path, RawTailLineLimit);
        if (rawLines.Count == 0) return [];

        var grouped = GroupIntoEntries(rawLines);
        var compacted = new List<IReadOnlyList<string>>(grouped.Count);
        foreach (var entry in grouped)
        {
            var lines = CompactEntry(entry);
            if (lines.Count > 0)
                compacted.Add(lines);
        }
        return compacted;
    }

    private static List<List<string>> GroupIntoEntries(List<string> rawLines)
    {
        var hasTimestampHeader = rawLines.Any(IsEntryHeader);
        var entries = new List<List<string>>();

        if (!hasTimestampHeader)
        {
            foreach (var line in rawLines)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    entries.Add([line]);
            }
            return entries;
        }

        List<string>? current = null;
        foreach (var line in rawLines)
        {
            if (IsEntryHeader(line))
            {
                FinishEntry(entries, current);
                current = [line];
            }
            else if (current != null)
            {
                current.Add(line);
            }
        }
        FinishEntry(entries, current);
        return entries;
    }

    private static void FinishEntry(List<List<string>> entries, List<string>? current)
    {
        if (current == null) return;
        while (current.Count > 0 && string.IsNullOrWhiteSpace(current[^1]))
            current.RemoveAt(current.Count - 1);
        if (current.Count > 0)
            entries.Add(current);
    }

    private static bool IsEntryHeader(string line) => EntryHeaderRegex().IsMatch(line);

    private static List<string> CompactEntry(List<string> entry)
    {
        if (entry.Count <= 1) return entry;

        var result = new List<string>(Math.Min(entry.Count, MaxLinesPerEntry)) { entry[0] };
        var consecutiveFrameworkFrames = 0;
        var omittedFrameworkFrames = 0;

        void FlushOmitted()
        {
            if (omittedFrameworkFrames <= 0) return;
            result.Add($"   ... ({omittedFrameworkFrames} framework frames omitted)");
            omittedFrameworkFrames = 0;
        }

        for (var i = 1; i < entry.Count; i++)
        {
            var line = entry[i];
            if (IsFrameworkStackFrame(line))
            {
                if (consecutiveFrameworkFrames < MaxConsecutiveFrameworkFrames)
                {
                    result.Add(line);
                    consecutiveFrameworkFrames++;
                }
                else
                {
                    omittedFrameworkFrames++;
                }
                continue;
            }

            FlushOmitted();
            consecutiveFrameworkFrames = 0;
            result.Add(line);
        }

        FlushOmitted();

        if (result.Count > MaxLinesPerEntry)
        {
            var keep = MaxLinesPerEntry - 1;
            var omitted = result.Count - keep;
            result = result.GetRange(0, keep);
            result.Add($"   ... ({omitted} more lines omitted)");
        }

        return result;
    }

    private static bool IsFrameworkStackFrame(string line)
    {
        var trimmed = line.AsSpan().TrimStart();
        if (!trimmed.StartsWith("at ", StringComparison.Ordinal))
            return false;
        return !line.Contains("MacExplorer.", StringComparison.Ordinal);
    }

    private static List<IReadOnlyList<string>> SelectRecentEntries(List<IReadOnlyList<string>> entries, int maxLines)
    {
        var selected = new List<IReadOnlyList<string>>();
        var used = 0;

        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (used + entry.Count > maxLines)
            {
                // Always keep at least the latest entry (trimmed from its tail if needed, never its header).
                if (selected.Count == 0 && maxLines > 0)
                    selected.Add(TrimEntryTail(entry, maxLines));
                break;
            }
            selected.Add(entry);
            used += entry.Count;
        }

        selected.Reverse();
        return selected;
    }

    private static IReadOnlyList<string> TrimEntryTail(IReadOnlyList<string> entry, int maxLines)
    {
        if (entry.Count <= maxLines) return entry;
        if (maxLines == 1) return [entry[0]];
        var trimmed = new List<string>(maxLines);
        for (var i = 0; i < maxLines - 1; i++)
            trimmed.Add(entry[i]);
        trimmed.Add($"   ... ({entry.Count - (maxLines - 1)} more lines omitted)");
        return trimmed;
    }

    private static List<string> ReadTailLines(string path, int maxLines)
    {
        if (maxLines <= 0 || !File.Exists(path)) return [];
        try
        {
            var queue = new Queue<string>(maxLines + 1);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (queue.Count == maxLines) queue.Dequeue();
                queue.Enqueue(line);
            }
            return [.. queue];
        }
        catch
        {
            return [];
        }
    }

    private static string LevelTag(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "LOG"
    };

    private static string ShortenCategory(string categoryName)
    {
        var idx = categoryName.LastIndexOf('.');
        return idx >= 0 && idx < categoryName.Length - 1 ? categoryName[(idx + 1)..] : categoryName;
    }

    private sealed class FileLogger(AppFileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => provider.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var message = formatter(state, exception);
            if (string.IsNullOrEmpty(message) && exception == null) return;
            provider.WriteLine(logLevel, category, message, exception);
        }
    }

    private sealed class ErrorTraceListener(AppFileLoggerProvider provider) : TraceListener
    {
        public override void Write(string? message) { }
        public override void WriteLine(string? message) { }

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
        {
            var level = MapLevel(eventType);
            if (level == LogLevel.None || string.IsNullOrWhiteSpace(message)) return;
            provider.WriteLine(level, "Trace", message, null);
        }

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? format, params object?[]? args)
        {
            var level = MapLevel(eventType);
            if (level == LogLevel.None || string.IsNullOrWhiteSpace(format)) return;
            var formatted = args is { Length: > 0 } ? SafeFormat(format, args) : format;
            provider.WriteLine(level, "Trace", formatted, null);
        }

        private static LogLevel MapLevel(TraceEventType eventType) => eventType switch
        {
            TraceEventType.Critical => LogLevel.Critical,
            TraceEventType.Error => LogLevel.Error,
            TraceEventType.Warning => LogLevel.Warning,
            _ => LogLevel.None
        };

        private static string SafeFormat(string format, object?[] args)
        {
            try { return string.Format(format, args); }
            catch (FormatException) { return format; }
        }
    }
}
