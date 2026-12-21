using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.PluginSdk;

namespace MacExplorer.Services.Plugins.Capabilities;

/// <summary>
/// Controlled, shell-free CLI execution capability (`process.exec`, `process.spawn`, `process.stop`,
/// `process.list`, `process.readLogs`) for Wasm plugins.
/// Enforces manifest `allowedCommands` whitelist, forbids generic shell/escalation interpreters,
/// resolves binaries safely (with optional user-configured override path & standard macOS toolchain dirs),
/// validates `cwd` against sandbox + authorized directories, and bounds execution time and output size.
/// </summary>
internal sealed class PluginProcessCapability
{
    public const int DefaultTimeoutSeconds = 30;
    public const int MaxTimeoutSeconds = 300;
    public const int DefaultMaxOutputBytes = 4 * 1024 * 1024;
    public const int HardMaxOutputBytes = 16 * 1024 * 1024;

    private static readonly HashSet<string> AllowedEnvKeys = new(StringComparer.Ordinal)
    {
        "LANG", "LC_ALL", "LC_CTYPE", "LC_MESSAGES", "TZ", "NO_COLOR", "TERM"
    };

    private readonly PluginManifest _manifest;
    private readonly PluginStorageService _storage;
    private readonly HashSet<string> _allowedCommands;
    private readonly Func<string, string?> _resolveAuthorizedDirectory;
    private readonly Func<string, string?>? _executableResolverOverride;
    private readonly PluginManagedProcessRegistry _managedProcesses;
    private readonly object _resolveCacheGate = new();
    private readonly Dictionary<(string Executable, string SettingKey, string CustomHint), (long KvVersion, string ResolvedPath)> _resolvedExecutableCache = new();

    public PluginProcessCapability(
        PluginManifest manifest,
        PluginStorageService storage,
        Func<string, string?> resolveAuthorizedDirectory,
        Func<string, string?>? executableResolverOverride = null,
        PluginManagedProcessRegistry? managedProcesses = null)
    {
        _manifest = manifest;
        _storage = storage;
        _allowedCommands = new HashSet<string>(manifest.AllowedCommands ?? [], StringComparer.Ordinal);
        _resolveAuthorizedDirectory = resolveAuthorizedDirectory;
        _executableResolverOverride = executableResolverOverride;
        _managedProcesses = managedProcesses ?? new PluginManagedProcessRegistry();
    }

    public async Task<JsonElement> ExecuteAsync(JsonElement payload, CancellationToken token)
    {
        var executable = ValidateExecutable(payload);
        var workingDir = ResolveWorkingDirectory(payload);
        var resolvedBinary = ResolveExecutable(executable, payload, out var searchedPaths);
        if (resolvedBinary == null)
            return BuildNotFoundJson(executable, searchedPaths);
        var args = ParseArgs(payload);
        string? stdin = payload.TryGetProperty("stdin", out var stdinEl) && stdinEl.ValueKind == JsonValueKind.String
            ? stdinEl.GetString() : null;
        int timeoutSeconds = payload.TryGetProperty("timeoutSeconds", out var toEl) && toEl.TryGetInt32(out var toVal)
            ? Math.Clamp(toVal, 1, MaxTimeoutSeconds) : DefaultTimeoutSeconds;
        int maxOutputBytes = payload.TryGetProperty("maxOutputBytes", out var maxEl) && maxEl.TryGetInt32(out var maxVal)
            ? Math.Clamp(maxVal, 4096, HardMaxOutputBytes) : DefaultMaxOutputBytes;

        var startInfo = BuildStartInfo(resolvedBinary, workingDir, args, payload);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"无法启动命令行工具：{resolvedBinary}");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        bool timedOut = false;

        try
        {
            if (stdin != null)
            {
                await process.StandardInput.WriteAsync(stdin.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
            }
            process.StandardInput.Close();

            var stdoutTask = ReadBoundedOutputAsync(process.StandardOutput.BaseStream, maxOutputBytes, timeoutCts.Token);
            var stderrTask = ReadBoundedOutputAsync(process.StandardError.BaseStream, Math.Min(maxOutputBytes, 1024 * 1024), timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var (stdout, stdoutTruncated) = await stdoutTask.ConfigureAwait(false);
            var (stderr, stderrTruncated) = await stderrTask.ConfigureAwait(false);

            return SerializeJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("notFound", false);
                w.WriteString("executable", executable);
                w.WriteString("resolvedPath", resolvedBinary);
                w.WriteNumber("exitCode", process.ExitCode);
                w.WriteString("stdout", stdout);
                w.WriteString("stderr", stderr);
                w.WriteBoolean("timedOut", false);
                w.WriteBoolean("truncated", stdoutTruncated || stderrTruncated);
                w.WriteEndObject();
            });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            timedOut = true;
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return SerializeJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("notFound", false);
                w.WriteString("executable", executable);
                w.WriteString("resolvedPath", resolvedBinary);
                w.WriteNumber("exitCode", -1);
                w.WriteString("stdout", "");
                w.WriteString("stderr", $"命令执行超时（超过 {timeoutSeconds} 秒）。");
                w.WriteBoolean("timedOut", timedOut);
                w.WriteBoolean("truncated", false);
                w.WriteEndObject();
            });
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }

    public async Task<JsonElement> SpawnAsync(JsonElement payload, CancellationToken token)
    {
        var executable = ValidateExecutable(payload);
        var workingDir = ResolveWorkingDirectory(payload);
        var resolvedBinary = ResolveExecutable(executable, payload, out var searchedPaths);
        if (resolvedBinary == null)
            return BuildNotFoundJson(executable, searchedPaths);
        var args = ParseArgs(payload);
        var label = payload.TryGetProperty("label", out var labelEl) && labelEl.ValueKind == JsonValueKind.String
            ? (labelEl.GetString()?.Trim() ?? "")
            : "";
        if (string.IsNullOrEmpty(label))
            label = string.IsNullOrEmpty(workingDir) ? executable : Path.GetFileName(workingDir);

        int maxLogBytes = payload.TryGetProperty("maxLogBytes", out var logEl) && logEl.TryGetInt32(out var logVal)
            ? logVal : PluginManagedProcessRegistry.DefaultMaxLogBytes;
        int startupWaitMs = payload.TryGetProperty("startupWaitMs", out var waitEl) && waitEl.TryGetInt32(out var waitVal)
            ? Math.Clamp(waitVal, 0, 2500) : 0;

        var startInfo = BuildStartInfo(resolvedBinary, workingDir, args, payload);
        var (snap, initialOutput) = await _managedProcesses.SpawnAsync(
            _manifest.Id,
            executable,
            resolvedBinary,
            workingDir ?? "",
            label,
            startInfo,
            maxLogBytes,
            startupWaitMs,
            token).ConfigureAwait(false);

        return SerializeJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("notFound", false);
            w.WriteString("jobId", snap.JobId);
            w.WriteNumber("pid", snap.Pid);
            w.WriteString("executable", snap.Executable);
            w.WriteString("resolvedPath", snap.ResolvedPath);
            w.WriteString("cwd", snap.Cwd);
            w.WriteString("label", snap.Label);
            w.WriteBoolean("running", snap.Running);
            if (snap.ExitCode.HasValue) w.WriteNumber("exitCode", snap.ExitCode.Value);
            w.WriteString("output", initialOutput);
            w.WriteString("startedAt", snap.StartedAt.ToString("O"));
            if (snap.ExitedAt.HasValue) w.WriteString("exitedAt", snap.ExitedAt.Value.ToString("O"));
            w.WriteNumber("logLength", snap.LogLength);
            w.WriteEndObject();
        });
    }

    public async Task<JsonElement> StopAsync(JsonElement payload, CancellationToken token)
    {
        var jobId = GetRequiredString(payload, "jobId").Trim();
        var (snap, stopped, tailOutput) = await _managedProcesses.StopAsync(_manifest.Id, jobId, token).ConfigureAwait(false);
        return SerializeJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jobId", snap.JobId);
            w.WriteBoolean("stopped", stopped);
            w.WriteBoolean("running", snap.Running);
            if (snap.ExitCode.HasValue) w.WriteNumber("exitCode", snap.ExitCode.Value);
            w.WriteString("output", tailOutput);
            w.WriteEndObject();
        });
    }

    public JsonElement ListJobs(JsonElement payload)
    {
        bool includeExited = !payload.TryGetProperty("includeExited", out var incEl) || incEl.ValueKind != JsonValueKind.False;
        var jobs = _managedProcesses.ListJobs(_manifest.Id, includeExited);
        return SerializeJson(w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("jobs");
            w.WriteStartArray();
            foreach (var snap in jobs)
            {
                w.WriteStartObject();
                w.WriteString("jobId", snap.JobId);
                w.WriteNumber("pid", snap.Pid);
                w.WriteString("executable", snap.Executable);
                w.WriteString("resolvedPath", snap.ResolvedPath);
                w.WriteString("cwd", snap.Cwd);
                w.WriteString("label", snap.Label);
                w.WriteBoolean("running", snap.Running);
                if (snap.ExitCode.HasValue) w.WriteNumber("exitCode", snap.ExitCode.Value);
                w.WriteString("startedAt", snap.StartedAt.ToString("O"));
                if (snap.ExitedAt.HasValue) w.WriteString("exitedAt", snap.ExitedAt.Value.ToString("O"));
                w.WriteNumber("logLength", snap.LogLength);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    public JsonElement ReadLogs(JsonElement payload)
    {
        var jobId = GetRequiredString(payload, "jobId").Trim();
        int offset = payload.TryGetProperty("offset", out var offEl) && offEl.TryGetInt32(out var offVal)
            ? Math.Max(0, offVal) : 0;
        int maxBytes = payload.TryGetProperty("maxBytes", out var maxEl) && maxEl.TryGetInt32(out var maxVal)
            ? maxVal : 128 * 1024;
        var snap = _managedProcesses.ReadLogs(_manifest.Id, jobId, offset, maxBytes);
        return SerializeJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jobId", snap.JobId);
            w.WriteBoolean("running", snap.Running);
            if (snap.ExitCode.HasValue) w.WriteNumber("exitCode", snap.ExitCode.Value);
            w.WriteNumber("offset", snap.Offset);
            w.WriteNumber("nextOffset", snap.NextOffset);
            w.WriteString("text", snap.Text);
            w.WriteBoolean("truncated", snap.Truncated);
            w.WriteEndObject();
        });
    }

    private string ValidateExecutable(JsonElement payload)
    {
        var executable = GetRequiredString(payload, "executable").Trim();
        if (executable.Contains('/') || executable.Contains('\\') || executable.Contains('\0'))
            throw new UnauthorizedAccessException($"executable 必须是纯命令名，不允许包含路径分隔符：{executable}");
        if (PluginPermissions.ForbiddenExecutables.Contains(executable))
            throw new UnauthorizedAccessException($"安全拦截：禁止调用通用 Shell 或提权解释器（{executable}）。");
        if (!_allowedCommands.Contains(executable))
            throw new UnauthorizedAccessException($"插件「{_manifest.Name}」未在 allowedCommands 中声明命令：{executable}");
        return executable;
    }

    private string? ResolveWorkingDirectory(JsonElement payload)
    {
        if (payload.TryGetProperty("cwd", out var cwdEl) && cwdEl.ValueKind == JsonValueKind.String)
        {
            var rawCwd = cwdEl.GetString() ?? "";
            if (!string.IsNullOrWhiteSpace(rawCwd))
            {
                var workingDir = _resolveAuthorizedDirectory(rawCwd)
                    ?? throw new UnauthorizedAccessException($"拒绝在未授权目录中执行命令：{rawCwd}");
                if (!Directory.Exists(workingDir))
                    throw new DirectoryNotFoundException($"工作目录不存在：{workingDir}");
                return workingDir;
            }
        }
        return null;
    }

    private static List<string> ParseArgs(JsonElement payload)
    {
        var args = new List<string>();
        if (payload.TryGetProperty("args", out var argsEl))
        {
            if (argsEl.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("args 必须为字符串数组。");
            foreach (var item in argsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("args 数组元素必须为字符串。");
                var val = item.GetString() ?? "";
                if (val.Contains('\0'))
                    throw new InvalidDataException("args 包含非法空字节。");
                args.Add(val);
            }
        }
        return args;
    }

    private static ProcessStartInfo BuildStartInfo(
        string resolvedBinary,
        string? workingDir,
        List<string> args,
        JsonElement payload)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = resolvedBinary,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        if (!string.IsNullOrEmpty(workingDir))
        {
            DirectoryAccess.Current.EnsureAccess(workingDir);
            startInfo.WorkingDirectory = workingDir;
        }
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        // Sanitized deterministic environment; ensure sibling binaries (e.g. node for npm, rustc for cargo) are resolvable.
        if (!OperatingSystem.IsWindows())
        {
            startInfo.Environment["LC_ALL"] = "en_US.UTF-8";
            startInfo.Environment["LANG"] = "en_US.UTF-8";
        }
        startInfo.Environment["SVN_EDITOR"] = "true";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";

        var binDir = Path.GetDirectoryName(resolvedBinary);
        var pathParts = new List<string>();
        if (!string.IsNullOrEmpty(binDir)) pathParts.Add(binDir);
        foreach (var d in BuildDefaultSearchDirs())
        {
            if (!pathParts.Contains(d, PlatformPath.Comparer))
                pathParts.Add(d);
        }
        var existingPath = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(existingPath))
        {
            foreach (var d in existingPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!pathParts.Contains(d, PlatformPath.Comparer))
                    pathParts.Add(d);
            }
        }
        startInfo.Environment["PATH"] = string.Join(Path.PathSeparator, pathParts);

        if (payload.TryGetProperty("env", out var envEl) && envEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in envEl.EnumerateObject())
            {
                if (AllowedEnvKeys.Contains(prop.Name) && prop.Value.ValueKind == JsonValueKind.String)
                    startInfo.Environment[prop.Name] = prop.Value.GetString() ?? "";
            }
        }

        return startInfo;
    }

    private static JsonElement BuildNotFoundJson(string executable, List<string> searchedPaths)
        => SerializeJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("notFound", true);
            w.WriteString("executable", executable);
            w.WriteNumber("exitCode", -1);
            w.WriteString("stdout", "");
            w.WriteString("stderr", $"找不到本机命令「{executable}」，请确认已安装或在插件设置中指定完整路径。");
            w.WritePropertyName("searchedPaths");
            w.WriteStartArray();
            foreach (var p in searchedPaths) w.WriteStringValue(p);
            w.WriteEndArray();
            w.WriteEndObject();
        });

    private string? ResolveExecutable(string executable, JsonElement payload, out List<string> searched)
    {
        searched = [];
        if (_executableResolverOverride != null)
        {
            var overridden = _executableResolverOverride(executable);
            if (!string.IsNullOrWhiteSpace(overridden) && File.Exists(overridden))
                return overridden;
        }

        var settingKey = payload.TryGetProperty("executableSettingKey", out var skEl) && skEl.ValueKind == JsonValueKind.String
            ? (skEl.GetString()?.Trim() ?? "")
            : "";
        var customHint = payload.TryGetProperty("customPath", out var customEl) && customEl.ValueKind == JsonValueKind.String
            ? (customEl.GetString()?.Trim() ?? "")
            : "";
        var kvVersion = _storage.GetKvVersion(_manifest.Id);
        var cacheKey = (executable, settingKey, customHint);
        lock (_resolveCacheGate)
        {
            if (_resolvedExecutableCache.TryGetValue(cacheKey, out var cached) &&
                cached.KvVersion == kvVersion &&
                File.Exists(cached.ResolvedPath))
            {
                return cached.ResolvedPath;
            }
        }

        string? resolved = ResolveExecutableCore(executable, settingKey, customHint, searched);
        if (resolved != null)
        {
            lock (_resolveCacheGate)
                _resolvedExecutableCache[cacheKey] = (kvVersion, resolved);
        }
        return resolved;
    }

    private string? ResolveExecutableCore(string executable, string explicitSettingKey, string customHint, List<string> searched)
    {
        // 1. Optional user-configured binary path stored in plugin settings
        var settingKeys = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(explicitSettingKey))
        {
            var normalized = explicitSettingKey.StartsWith("settings:", StringComparison.Ordinal)
                ? explicitSettingKey
                : $"settings:{explicitSettingKey}";
            settingKeys.Add(normalized);
        }
        settingKeys.Add($"settings:{executable}Path");
        settingKeys.Add($"settings:{executable}_path");
        settingKeys.Add("settings:executablePath");

        foreach (var key in settingKeys.Distinct(StringComparer.Ordinal))
        {
            var configured = _storage.GetKv(_manifest.Id, key)?.Trim();
            if (string.IsNullOrWhiteSpace(configured)) continue;
            var expanded = ExpandHomePrefix(configured);
            searched.Add(expanded);
            if (IsValidConfiguredBinary(expanded, executable))
                return Path.GetFullPath(expanded);
        }

        // 2. Explicit customPathHint in payload
        if (!string.IsNullOrWhiteSpace(customHint))
        {
            var expanded = ExpandHomePrefix(customHint);
            searched.Add(expanded);
            if (IsValidConfiguredBinary(expanded, executable))
                return Path.GetFullPath(expanded);
        }

        // 3. Standard toolchain directories (Windows or macOS/Unix) + PATH
        var dirs = BuildDefaultSearchDirs();
        var envPath = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(envPath))
        {
            foreach (var dir in envPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!dirs.Contains(dir, PlatformPath.Comparer))
                    dirs.Add(dir);
            }
        }

        foreach (var dir in dirs)
        {
            if (OperatingSystem.IsWindows() && !Path.HasExtension(executable))
            {
                foreach (var ext in new[] { ".exe", ".cmd", ".bat" })
                {
                    var winCandidate = Path.Combine(dir, executable + ext);
                    searched.Add(winCandidate);
                    if (File.Exists(winCandidate))
                        return winCandidate;
                }
            }
            var candidate = Path.Combine(dir, executable);
            searched.Add(candidate);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    internal static List<string> BuildDefaultSearchDirs()
    {
        var dirs = new List<string>(24);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            dirs.Add(Path.Combine(home, ".dotnet"));
            dirs.Add(Path.Combine(home, ".cargo", "bin"));
            dirs.Add(Path.Combine(home, ".local", "bin"));
            dirs.Add(Path.Combine(home, ".volta", "bin"));
            dirs.Add(Path.Combine(home, ".docker", "bin"));
        }

        if (OperatingSystem.IsWindows())
        {
            void AddIfValid(string? dir)
            {
                if (!string.IsNullOrWhiteSpace(dir) && !dirs.Contains(dir, PlatformPath.Comparer))
                    dirs.Add(dir);
            }

            if (!string.IsNullOrEmpty(home))
                AddIfValid(Path.Combine(home, "scoop", "shims"));

            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var commonApp = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

            foreach (var root in new[] { pf, pf86 })
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                AddIfValid(Path.Combine(root, "TortoiseSVN", "bin"));
                AddIfValid(Path.Combine(root, "SlikSvn", "bin"));
                AddIfValid(Path.Combine(root, "VisualSVN", "bin"));
                AddIfValid(Path.Combine(root, "VisualSVN Server", "bin"));
                AddIfValid(Path.Combine(root, "dotnet"));
                AddIfValid(Path.Combine(root, "nodejs"));
                AddIfValid(Path.Combine(root, "Go", "bin"));
                AddIfValid(Path.Combine(root, "CMake", "bin"));
                AddIfValid(Path.Combine(root, "Git", "bin"));
                AddIfValid(Path.Combine(root, "Docker", "Docker", "resources", "bin"));
            }
            if (!string.IsNullOrWhiteSpace(localApp))
            {
                AddIfValid(Path.Combine(localApp, "Microsoft", "WindowsApps"));
                AddIfValid(Path.Combine(localApp, "pnpm"));
                AddIfValid(Path.Combine(localApp, "Volta", "bin"));
                AddIfValid(Path.Combine(localApp, "Programs", "Python"));
                AddIfValid(Path.Combine(localApp, "Programs", "Microsoft VS Code", "bin"));
            }
            if (!string.IsNullOrWhiteSpace(commonApp))
                AddIfValid(Path.Combine(commonApp, "chocolatey", "bin"));
            return dirs;
        }

        dirs.Add("/opt/homebrew/bin");
        dirs.Add("/opt/homebrew/opt/openjdk/bin");
        dirs.Add("/opt/homebrew/opt/openjdk@21/bin");
        dirs.Add("/opt/homebrew/opt/openjdk@17/bin");
        dirs.Add("/usr/local/share/dotnet");
        dirs.Add("/usr/local/go/bin");
        dirs.Add("/usr/local/bin");
        dirs.Add("/Applications/Docker.app/Contents/Resources/bin");
        dirs.Add("/usr/bin");
        dirs.Add("/bin");
        return dirs;
    }

    internal static string ExpandHomePrefix(string path)
        => ExpandHomePrefix(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static string ExpandHomePrefix(string path, string? home)
    {
        if (string.IsNullOrEmpty(home)) return path;
        if (path == "~") return home;
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var rest = path[2..].Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            return Path.Combine(home, rest);
        }
        return path;
    }

    private static bool IsValidConfiguredBinary(string path, string expectedExecutable)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) return false;
        var baseName = Path.GetFileName(full);
        if (PluginPermissions.ForbiddenExecutables.Contains(baseName)) return false;
        if (string.Equals(baseName, expectedExecutable, StringComparison.OrdinalIgnoreCase))
            return true;
        if (OperatingSystem.IsWindows())
        {
            var ext = Path.GetExtension(baseName);
            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                var stem = Path.GetFileNameWithoutExtension(baseName);
                if (PluginPermissions.ForbiddenExecutables.Contains(stem)) return false;
                return string.Equals(stem, expectedExecutable, StringComparison.OrdinalIgnoreCase);
            }
        }
        return false;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding LossyUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private static async Task<(string Text, bool Truncated)> ReadBoundedOutputAsync(Stream stream, int maxBytes, CancellationToken token)
    {
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        bool truncated = false;
        while (true)
        {
            int n = await stream.ReadAsync(buf.AsMemory(), token).ConfigureAwait(false);
            if (n <= 0) break;
            if (!truncated)
            {
                int remaining = maxBytes - (int)ms.Length;
                if (n > remaining)
                {
                    if (remaining > 0)
                        ms.Write(buf, 0, remaining);
                    truncated = true;
                }
                else
                {
                    ms.Write(buf, 0, n);
                }
            }
        }
        return (DecodeProcessBytes(ms.ToArray()), truncated);
    }

    internal static string DecodeProcessBytes(byte[] bytes, Func<byte[], string?>? fallbackDecoder = null)
    {
        if (bytes.Length == 0) return string.Empty;
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            if (fallbackDecoder != null)
            {
                var custom = fallbackDecoder(bytes);
                if (custom != null) return custom;
            }
            if (OperatingSystem.IsWindows())
            {
                var decoded = TryDecodeWindowsCodePage(bytes, GetOEMCP()) ?? TryDecodeWindowsCodePage(bytes, GetACP());
                if (decoded != null) return decoded;
            }
            return LossyUtf8.GetString(bytes);
        }
    }

    private static string? TryDecodeWindowsCodePage(byte[] bytes, uint codePage)
    {
        if (bytes.Length == 0 || codePage == 0 || codePage == 65001) return null;
        try
        {
            int charCount = MultiByteToWideChar(codePage, 0, bytes, bytes.Length, null, 0);
            if (charCount <= 0) return null;
            var chars = new char[charCount];
            int written = MultiByteToWideChar(codePage, 0, bytes, bytes.Length, chars, charCount);
            return written > 0 ? new string(chars, 0, written) : null;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int MultiByteToWideChar(uint codePage, uint dwFlags, byte[] lpMultiByteStr, int cbMultiByte, char[]? lpWideCharStr, int cchWideChar);

    private static string GetRequiredString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
            throw new InvalidDataException($"缺少必需参数：{name}");
        return el.GetString()!;
    }

    private static JsonElement SerializeJson(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) write(w);
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }
}
