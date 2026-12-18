using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using MacExplorer.PluginSdk;

namespace MacExplorer.Services.Plugins.Capabilities;

/// <summary>
/// Host-managed registry for long-running background CLI processes spawned by Wasm plugins via `process.spawn`.
/// Strictly isolated per plugin ID, bounded by concurrent process count and per-job log ring buffer,
/// tracked with <see cref="PluginChildProcesses"/> so host exit or plugin disable/uninstall always reaps every process tree.
/// </summary>
internal sealed class PluginManagedProcessRegistry
{
    public const int MaxRunningPerPlugin = 16;
    public const int MaxRetainedPerPlugin = 32;
    public const int DefaultMaxLogBytes = 512 * 1024;
    public const int HardMaxLogBytes = 2 * 1024 * 1024;

    private readonly ConcurrentDictionary<string, PluginJobBucket> _buckets = new(StringComparer.Ordinal);
    private long _nextJobId;

    internal sealed record JobSnapshot(
        string JobId,
        int Pid,
        string Executable,
        string ResolvedPath,
        string Cwd,
        string Label,
        bool Running,
        int? ExitCode,
        DateTimeOffset StartedAt,
        DateTimeOffset? ExitedAt,
        int LogLength);

    internal sealed record LogReadSnapshot(
        string JobId,
        bool Running,
        int? ExitCode,
        int Offset,
        int NextOffset,
        string Text,
        bool Truncated);

    public async Task<(JobSnapshot Snapshot, string InitialOutput)> SpawnAsync(
        string pluginId,
        string executable,
        string resolvedPath,
        string cwd,
        string label,
        ProcessStartInfo startInfo,
        int maxLogBytes,
        int startupWaitMs,
        CancellationToken token)
    {
        var bucket = _buckets.GetOrAdd(pluginId, _ => new PluginJobBucket());
        bucket.EnsureCapacityForNewRunning();

        var jobId = $"job-{Interlocked.Increment(ref _nextJobId)}";
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"无法启动后台进程：{resolvedPath}");

        IDisposable? tracked = null;
        try
        {
            tracked = PluginChildProcesses.Track(process);
            try { process.StandardInput.Close(); } catch { }

            var clampedMaxLog = Math.Clamp(maxLogBytes, 16 * 1024, HardMaxLogBytes);
            var job = new ManagedJob(jobId, executable, resolvedPath, cwd, label, process, tracked, clampedMaxLog);
            bucket.Add(job);
            job.StartPumps();

            if (startupWaitMs > 0)
            {
                var waitMs = Math.Clamp(startupWaitMs, 50, 2500);
                try
                {
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    waitCts.CancelAfter(waitMs);
                    await job.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                    // Give stdout/stderr pumps a brief moment to flush final lines on immediate exit.
                    await job.WaitForPumpsAsync(150).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    // Process is still running after startupWaitMs — expected for long-running apps/servers.
                }
            }

            var logs = job.ReadLogs(0, 64 * 1024);
            return (job.ToSnapshot(), logs.Text);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            tracked?.Dispose();
            process.Dispose();
            throw;
        }
    }

    public async Task<(JobSnapshot Snapshot, bool Stopped, string TailOutput)> StopAsync(
        string pluginId,
        string jobId,
        CancellationToken token)
    {
        if (!_buckets.TryGetValue(pluginId, out var bucket) || !bucket.TryGet(jobId, out var job))
            throw new KeyNotFoundException($"找不到运行任务：{jobId}");

        var stopped = await job.StopAsync(token).ConfigureAwait(false);
        var logs = job.ReadLogs(Math.Max(0, job.LogLength - 64 * 1024), 64 * 1024);
        return (job.ToSnapshot(), stopped, logs.Text);
    }

    public IReadOnlyList<JobSnapshot> ListJobs(string pluginId, bool includeExited)
    {
        if (!_buckets.TryGetValue(pluginId, out var bucket))
            return [];
        return bucket.List(includeExited);
    }

    public LogReadSnapshot ReadLogs(string pluginId, string jobId, int offset, int maxBytes)
    {
        if (!_buckets.TryGetValue(pluginId, out var bucket) || !bucket.TryGet(jobId, out var job))
            throw new KeyNotFoundException($"找不到运行任务：{jobId}");
        return job.ReadLogs(offset, Math.Clamp(maxBytes, 1024, HardMaxLogBytes));
    }

    public void StopAllForPlugin(string pluginId)
    {
        if (_buckets.TryRemove(pluginId, out var bucket))
            bucket.KillAllAndDispose();
    }

    public void StopAll()
    {
        foreach (var key in _buckets.Keys.ToArray())
        {
            if (_buckets.TryRemove(key, out var bucket))
                bucket.KillAllAndDispose();
        }
    }

    private sealed class PluginJobBucket
    {
        private readonly object _gate = new();
        private readonly List<ManagedJob> _jobs = [];

        public void EnsureCapacityForNewRunning()
        {
            lock (_gate)
            {
                int running = _jobs.Count(j => j.IsRunning);
                if (running >= MaxRunningPerPlugin)
                    throw new InvalidOperationException($"单个插件最多同时运行 {MaxRunningPerPlugin} 个后台进程，请先停止部分任务。");
            }
        }

        public void Add(ManagedJob job)
        {
            lock (_gate)
            {
                _jobs.Add(job);
                while (_jobs.Count > MaxRetainedPerPlugin)
                {
                    var oldestExited = _jobs.FindIndex(j => !j.IsRunning);
                    if (oldestExited < 0) break;
                    var removed = _jobs[oldestExited];
                    _jobs.RemoveAt(oldestExited);
                    removed.DisposeResources();
                }
            }
        }

        public bool TryGet(string jobId, out ManagedJob job)
        {
            lock (_gate)
            {
                var found = _jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.Ordinal));
                if (found != null)
                {
                    job = found;
                    return true;
                }
                job = null!;
                return false;
            }
        }

        public IReadOnlyList<JobSnapshot> List(bool includeExited)
        {
            lock (_gate)
            {
                return _jobs
                    .Where(j => includeExited || j.IsRunning)
                    .OrderByDescending(j => j.StartedAt)
                    .Select(j => j.ToSnapshot())
                    .ToArray();
            }
        }

        public void KillAllAndDispose()
        {
            ManagedJob[] snapshot;
            lock (_gate)
            {
                snapshot = _jobs.ToArray();
                _jobs.Clear();
            }
            foreach (var job in snapshot)
                job.ForceKillAndDispose();
        }
    }

    private sealed class ManagedJob
    {
        private readonly Process _process;
        private readonly IDisposable? _tracked;
        private readonly int _maxLogBytes;
        private readonly object _logGate = new();
        private readonly StringBuilder _log = new();
        private int _baseOffset;
        private int _totalWritten;
        private bool _truncated;
        private Task? _stdoutTask;
        private Task? _stderrTask;
        private Task? _exitWatcher;
        private volatile bool _exited;
        private int? _exitCode;
        private DateTimeOffset? _exitedAt;
        private bool _disposed;

        public string JobId { get; }
        public int Pid { get; }
        public string Executable { get; }
        public string ResolvedPath { get; }
        public string Cwd { get; }
        public string Label { get; }
        public DateTimeOffset StartedAt { get; }

        public bool IsRunning
        {
            get
            {
                if (_exited || _disposed) return false;
                try
                {
                    if (_process.HasExited)
                    {
                        MarkExited(_process.ExitCode);
                        return false;
                    }
                    return true;
                }
                catch
                {
                    MarkExited(-1);
                    return false;
                }
            }
        }

        public int LogLength
        {
            get { lock (_logGate) return _totalWritten; }
        }

        public ManagedJob(
            string jobId,
            string executable,
            string resolvedPath,
            string cwd,
            string label,
            Process process,
            IDisposable? tracked,
            int maxLogBytes)
        {
            JobId = jobId;
            Executable = executable;
            ResolvedPath = resolvedPath;
            Cwd = cwd;
            Label = label;
            _process = process;
            _tracked = tracked;
            _maxLogBytes = maxLogBytes;
            StartedAt = DateTimeOffset.UtcNow;
            Pid = SafeGetPid(process);
        }

        private static int SafeGetPid(Process p)
        {
            try { return p.Id; } catch { return -1; }
        }

        public void StartPumps()
        {
            _stdoutTask = Task.Run(() => PumpAsync(_process.StandardOutput));
            _stderrTask = Task.Run(() => PumpAsync(_process.StandardError));
            _exitWatcher = Task.Run(async () =>
            {
                try
                {
                    await _process.WaitForExitAsync().ConfigureAwait(false);
                    MarkExited(_process.ExitCode);
                }
                catch
                {
                    MarkExited(-1);
                }
                finally
                {
                    try { _tracked?.Dispose(); } catch { }
                }
            });
        }

        public Task WaitForExitAsync(CancellationToken token) => _process.WaitForExitAsync(token);

        public async Task WaitForPumpsAsync(int ms)
        {
            var tasks = new List<Task>(2);
            if (_stdoutTask != null) tasks.Add(_stdoutTask);
            if (_stderrTask != null) tasks.Add(_stderrTask);
            if (tasks.Count == 0) return;
            try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromMilliseconds(ms)).ConfigureAwait(false); }
            catch { }
        }

        public async Task<bool> StopAsync(CancellationToken token)
        {
            if (!IsRunning) return false;
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch { }

            try
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                waitCts.CancelAfter(TimeSpan.FromSeconds(2));
                await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch { }

            int code = -1;
            try { if (_process.HasExited) code = _process.ExitCode; } catch { }
            MarkExited(code);
            await WaitForPumpsAsync(200).ConfigureAwait(false);
            try { _tracked?.Dispose(); } catch { }
            return true;
        }

        public void ForceKillAndDispose()
        {
            try { if (!_disposed && !_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
            MarkExited(-1);
            DisposeResources();
        }

        public void DisposeResources()
        {
            if (_disposed) return;
            _disposed = true;
            try { _tracked?.Dispose(); } catch { }
            try { _process.Dispose(); } catch { }
        }

        private void MarkExited(int code)
        {
            if (_exited) return;
            _exitCode = code;
            _exitedAt = DateTimeOffset.UtcNow;
            _exited = true;
        }

        private async Task PumpAsync(StreamReader reader)
        {
            var buf = new char[4096];
            try
            {
                while (true)
                {
                    int n = await reader.ReadAsync(buf.AsMemory()).ConfigureAwait(false);
                    if (n <= 0) break;
                    AppendLog(buf, n);
                }
            }
            catch { }
        }

        private void AppendLog(char[] buf, int count)
        {
            lock (_logGate)
            {
                _log.Append(buf, 0, count);
                _totalWritten += count;
                if (_log.Length > _maxLogBytes)
                {
                    int excess = _log.Length - _maxLogBytes;
                    _log.Remove(0, excess);
                    _baseOffset += excess;
                    _truncated = true;
                }
            }
        }

        public LogReadSnapshot ReadLogs(int requestedOffset, int maxChars)
        {
            bool running = IsRunning;
            lock (_logGate)
            {
                int effectiveOffset = Math.Max(requestedOffset, _baseOffset);
                int startIdx = Math.Clamp(effectiveOffset - _baseOffset, 0, _log.Length);
                int available = _log.Length - startIdx;
                int take = Math.Min(available, maxChars);
                string text = take > 0 ? _log.ToString(startIdx, take) : "";
                int nextOffset = _baseOffset + startIdx + take;
                return new LogReadSnapshot(
                    JobId,
                    running,
                    _exitCode,
                    effectiveOffset,
                    nextOffset,
                    text,
                    _truncated || (requestedOffset < _baseOffset));
            }
        }

        public JobSnapshot ToSnapshot()
        {
            bool running = IsRunning;
            lock (_logGate)
            {
                return new JobSnapshot(
                    JobId,
                    Pid,
                    Executable,
                    ResolvedPath,
                    Cwd,
                    Label,
                    running,
                    _exitCode,
                    StartedAt,
                    _exitedAt,
                    _totalWritten);
            }
        }
    }
}
