using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MacExplorer.PluginSdk;

namespace MacExplorer.Services.Plugins.Capabilities;

/// <summary>
/// Controlled, shell-free CLI execution capability (`process.exec`) for Wasm plugins.
/// Enforces manifest `allowedCommands` whitelist, forbids generic shell/escalation interpreters,
/// resolves binaries safely (with optional user-configured override path), validates `cwd` against
/// sandbox + authorized directories, and bounds execution time and output size.
/// </summary>
internal sealed class PluginProcessCapability
{
    public const int DefaultTimeoutSeconds = 30;
    public const int MaxTimeoutSeconds = 120;
    public const int DefaultMaxOutputBytes = 4 * 1024 * 1024;
    public const int HardMaxOutputBytes = 16 * 1024 * 1024;

    private static readonly string[] DefaultSearchDirs =
    [
        "/opt/homebrew/bin",
        "/usr/local/bin",
        "/usr/bin",
        "/bin"
    ];

    private static readonly HashSet<string> AllowedEnvKeys = new(StringComparer.Ordinal)
    {
        "LANG", "LC_ALL", "LC_CTYPE", "LC_MESSAGES", "TZ", "NO_COLOR", "TERM"
    };

    private readonly PluginManifest _manifest;
    private readonly PluginStorageService _storage;
    private readonly HashSet<string> _allowedCommands;
    private readonly Func<string, string?> _resolveAuthorizedDirectory;
    private readonly Func<string, string?>? _executableResolverOverride;

    public PluginProcessCapability(
        PluginManifest manifest,
        PluginStorageService storage,
        Func<string, string?> resolveAuthorizedDirectory,
        Func<string, string?>? executableResolverOverride = null)
    {
        _manifest = manifest;
        _storage = storage;
        _allowedCommands = new HashSet<string>(manifest.AllowedCommands ?? [], StringComparer.Ordinal);
        _resolveAuthorizedDirectory = resolveAuthorizedDirectory;
        _executableResolverOverride = executableResolverOverride;
    }

    public async Task<JsonElement> ExecuteAsync(JsonElement payload, CancellationToken token)
    {
        var executable = GetRequiredString(payload, "executable").Trim();
        if (executable.Contains('/') || executable.Contains('\\') || executable.Contains('\0'))
            throw new UnauthorizedAccessException($"executable 必须是纯命令名，不允许包含路径分隔符：{executable}");
        if (PluginPermissions.ForbiddenExecutables.Contains(executable))
            throw new UnauthorizedAccessException($"安全拦截：禁止调用通用 Shell 或提权解释器（{executable}）。");
        if (!_allowedCommands.Contains(executable))
            throw new UnauthorizedAccessException($"插件「{_manifest.Name}」未在 allowedCommands 中声明命令：{executable}");

        var resolvedBinary = ResolveExecutable(executable, payload, out var searchedPaths);
        if (resolvedBinary == null)
        {
            return SerializeJson(w =>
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
        }

        string? workingDir = null;
        if (payload.TryGetProperty("cwd", out var cwdEl) && cwdEl.ValueKind == JsonValueKind.String)
        {
            var rawCwd = cwdEl.GetString() ?? "";
            if (!string.IsNullOrWhiteSpace(rawCwd))
            {
                workingDir = _resolveAuthorizedDirectory(rawCwd)
                    ?? throw new UnauthorizedAccessException($"拒绝在未授权目录中执行命令：{rawCwd}");
                if (!Directory.Exists(workingDir))
                    throw new DirectoryNotFoundException($"工作目录不存在：{workingDir}");
            }
        }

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

        string? stdin = payload.TryGetProperty("stdin", out var stdinEl) && stdinEl.ValueKind == JsonValueKind.String
            ? stdinEl.GetString() : null;
        int timeoutSeconds = payload.TryGetProperty("timeoutSeconds", out var toEl) && toEl.TryGetInt32(out var toVal)
            ? Math.Clamp(toVal, 1, MaxTimeoutSeconds) : DefaultTimeoutSeconds;
        int maxOutputBytes = payload.TryGetProperty("maxOutputBytes", out var maxEl) && maxEl.TryGetInt32(out var maxVal)
            ? Math.Clamp(maxVal, 4096, HardMaxOutputBytes) : DefaultMaxOutputBytes;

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

        // Sanitized deterministic environment; never inherit interactive editor prompts.
        startInfo.Environment["LC_ALL"] = "en_US.UTF-8";
        startInfo.Environment["LANG"] = "en_US.UTF-8";
        startInfo.Environment["SVN_EDITOR"] = "true";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (payload.TryGetProperty("env", out var envEl) && envEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in envEl.EnumerateObject())
            {
                if (AllowedEnvKeys.Contains(prop.Name) && prop.Value.ValueKind == JsonValueKind.String)
                    startInfo.Environment[prop.Name] = prop.Value.GetString() ?? "";
            }
        }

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

            var stdoutTask = ReadBoundedAsync(process.StandardOutput, maxOutputBytes, timeoutCts.Token);
            var stderrTask = ReadBoundedAsync(process.StandardError, Math.Min(maxOutputBytes, 1024 * 1024), timeoutCts.Token);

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

    private string? ResolveExecutable(string executable, JsonElement payload, out List<string> searched)
    {
        searched = [];
        if (_executableResolverOverride != null)
        {
            var overridden = _executableResolverOverride(executable);
            if (!string.IsNullOrWhiteSpace(overridden) && File.Exists(overridden))
                return overridden;
        }

        // 1. Optional user-configured binary path stored in plugin settings (settings:<exe>Path or settings:binaryPath)
        var settingKeys = new[] { $"settings:{executable}Path", $"settings:{executable}_path", "settings:executablePath" };
        foreach (var key in settingKeys)
        {
            var configured = _storage.GetKv(_manifest.Id, key)?.Trim();
            if (string.IsNullOrWhiteSpace(configured)) continue;
            searched.Add(configured);
            if (IsValidConfiguredBinary(configured, executable))
                return Path.GetFullPath(configured);
        }

        // 2. Explicit customPathHint in payload only if it matches a setting-approved path or standard dirs
        if (payload.TryGetProperty("customPath", out var customEl) && customEl.ValueKind == JsonValueKind.String)
        {
            var custom = customEl.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(custom))
            {
                searched.Add(custom);
                if (IsValidConfiguredBinary(custom, executable))
                    return Path.GetFullPath(custom);
            }
        }

        // 3. Standard macOS/Homebrew directories + PATH
        var dirs = new List<string>(DefaultSearchDirs);
        var envPath = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(envPath))
        {
            foreach (var dir in envPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!dirs.Contains(dir, StringComparer.Ordinal))
                    dirs.Add(dir);
            }
        }

        foreach (var dir in dirs)
        {
            var candidate = Path.Combine(dir, executable);
            searched.Add(candidate);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static bool IsValidConfiguredBinary(string path, string expectedExecutable)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) return false;
        var baseName = Path.GetFileName(full);
        if (PluginPermissions.ForbiddenExecutables.Contains(baseName)) return false;
        return string.Equals(baseName, expectedExecutable, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(StreamReader reader, int maxBytes, CancellationToken token)
    {
        var sb = new StringBuilder();
        var buf = new char[4096];
        int totalBytes = 0;
        bool truncated = false;
        while (true)
        {
            int n = await reader.ReadAsync(buf.AsMemory(), token).ConfigureAwait(false);
            if (n <= 0) break;
            if (!truncated)
            {
                int bytes = Encoding.UTF8.GetByteCount(buf, 0, n);
                if (totalBytes + bytes > maxBytes)
                {
                    int remaining = Math.Max(0, maxBytes - totalBytes);
                    if (remaining > 0)
                    {
                        var slice = new string(buf, 0, Math.Min(n, remaining));
                        sb.Append(slice);
                    }
                    truncated = true;
                }
                else
                {
                    sb.Append(buf, 0, n);
                    totalBytes += bytes;
                }
            }
        }
        return (sb.ToString(), truncated);
    }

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
