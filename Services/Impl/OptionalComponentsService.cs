using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace MacExplorer.Services.Impl;

public enum OptionalComponentId
{
    QuickLook,
    Ffmpeg,
    OnnxAiModels
}

public sealed record OptionalComponentStatus(
    OptionalComponentId Id,
    bool IsInstalled,
    bool IsSystemProvided,
    string InstallDirectory,
    string? ResolvedPrimaryPath,
    long InstalledBytes);

/// <summary>
/// Manages on-demand downloadable optional components for Windows (FFmpeg media pack and
/// ONNX DirectML face/scene AI models), keeping the main installer lean (~30 MB).
/// </summary>
public sealed class OptionalComponentsService
{
    public const string CustomQuickLookPathSettingKey = "windows_quicklook_custom_path";
    private static readonly ConcurrentDictionary<string, byte> ActiveTempFiles = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _componentsRoot;
    private readonly HttpClient? _httpClient;
    private readonly Func<string?>? _customQuickLookPathProvider;

    public OptionalComponentsService(
        string? componentsRoot = null,
        HttpClient? httpClient = null,
        Func<string?>? customQuickLookPathProvider = null)
    {
        _componentsRoot = componentsRoot ?? Path.Combine(RuntimePaths.DataDirectory, "Components");
        _httpClient = httpClient;
        _customQuickLookPathProvider = customQuickLookPathProvider;
    }

    public static string? ResolveQuickLookExecutableFromPath(string? selectedPath)
    {
        if (string.IsNullOrWhiteSpace(selectedPath))
            return null;

        try
        {
            var trimmed = selectedPath.Trim().Trim('"');
            if (File.Exists(trimmed)
                && string.Equals(Path.GetFileName(trimmed), "QuickLook.exe", StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(trimmed);

            if (!Directory.Exists(trimmed))
                return null;

            var direct = Path.Combine(trimmed, "QuickLook.exe");
            if (File.Exists(direct))
                return Path.GetFullPath(direct);

            return FindFileRecursive(trimmed, "QuickLook.exe", maxDepth: 2);
        }
        catch
        {
            return null;
        }
    }

    public string ComponentsRoot => _componentsRoot;

    public string GetComponentDirectory(OptionalComponentId id) => id switch
    {
        OptionalComponentId.QuickLook => Path.Combine(_componentsRoot, "quicklook"),
        OptionalComponentId.Ffmpeg => Path.Combine(_componentsRoot, "ffmpeg"),
        OptionalComponentId.OnnxAiModels => Path.Combine(_componentsRoot, "onnx-ai"),
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    public string GetDefaultDownloadUrl(OptionalComponentId id)
    {
        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        return id switch
        {
            OptionalComponentId.QuickLook => "https://github.com/QL-Win/QuickLook/releases/download/4.6.0/QuickLook-4.6.0.zip",
            OptionalComponentId.Ffmpeg => $"https://github.com/3egirlsdream/Mac-Explorer/releases/download/components-v1/ffmpeg-{arch}.zip",
            OptionalComponentId.OnnxAiModels => $"https://github.com/3egirlsdream/Mac-Explorer/releases/download/components-v1/onnx-directml-models-{arch}.zip",
            _ => throw new ArgumentOutOfRangeException(nameof(id))
        };
    }

    public OptionalComponentStatus GetStatus(OptionalComponentId id)
    {
        var dir = GetComponentDirectory(id);
        if (id == OptionalComponentId.QuickLook)
        {
            var localExe = FindFileRecursive(dir, "QuickLook.exe");
            if (localExe != null)
                return new(id, true, false, dir, localExe, ComputeDirectorySize(dir));

            var customExe = ResolveQuickLookExecutableFromPath(_customQuickLookPathProvider?.Invoke());
            if (customExe != null)
                return new(id, true, true, dir, customExe, 0);

            var systemExe = FindSystemQuickLookExecutable();
            if (systemExe != null)
                return new(id, true, true, dir, systemExe, 0);

            return new(id, false, false, dir, null, 0);
        }

        if (id == OptionalComponentId.Ffmpeg)
        {
            var localExe = FindFileRecursive(dir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            if (localExe != null)
                return new(id, true, false, dir, localExe, ComputeDirectorySize(dir));

            var systemExe = FindExecutableOnPath(OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            if (systemExe != null)
                return new(id, true, true, dir, systemExe, 0);

            return new(id, false, false, dir, null, 0);
        }

        // ONNX AI models pack: check presence of any .onnx model in the component directory
        var onnxFile = FindExtensionRecursive(dir, ".onnx");
        if (onnxFile != null)
            return new(id, true, false, dir, dir, ComputeDirectorySize(dir));

        return new(id, false, false, dir, null, 0);
    }

    public async Task InstallFromUrlAsync(
        OptionalComponentId id,
        string? urlOverride = null,
        string? expectedSha256 = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        using var ownedClient = _httpClient == null ? new HttpClient { Timeout = TimeSpan.FromMinutes(15) } : null;
        var client = _httpClient ?? ownedClient!;
        var url = string.IsNullOrWhiteSpace(urlOverride)
            ? (id == OptionalComponentId.QuickLook
                ? await ResolveLatestQuickLookZipUrlAsync(client, ct).ConfigureAwait(false)
                : GetDefaultDownloadUrl(id))
            : urlOverride;

        Directory.CreateDirectory(_componentsRoot);
        CleanupStaleDownloads();
        var tempZip = Path.Combine(_componentsRoot, $".download-{id}-{Guid.NewGuid():N}.zip");
        ActiveTempFiles[tempZip] = 0;

        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength;
            await using (var remote = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var local = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long readTotal = 0;
                int read;
                while ((read = await remote.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await local.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    readTotal += read;
                    if (totalBytes is > 0)
                        progress?.Report(Math.Clamp(100.0 * readTotal / totalBytes.Value, 0, 100));
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                await using var stream = File.OpenRead(tempZip);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
                if (!string.Equals(hash, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("组件安装包校验失败（SHA-256 不匹配）。");
            }

            InstallFromZipArchive(id, tempZip);
            progress?.Report(100);
        }
        finally
        {
            ActiveTempFiles.TryRemove(tempZip, out _);
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    public int CleanupStaleDownloads(TimeSpan? minAge = null)
    {
        if (!Directory.Exists(_componentsRoot))
            return 0;

        var threshold = DateTime.UtcNow - (minAge ?? TimeSpan.FromMinutes(10));
        var removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(_componentsRoot, ".download-*.zip", SearchOption.TopDirectoryOnly))
            {
                if (ActiveTempFiles.ContainsKey(file))
                    continue;
                try
                {
                    if (File.GetLastWriteTimeUtc(file) > threshold)
                        continue;
                    File.Delete(file);
                    removed++;
                }
                catch { }
            }

            foreach (var dir in Directory.EnumerateDirectories(_componentsRoot, "*.staging-*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) > threshold)
                        continue;
                    Directory.Delete(dir, recursive: true);
                    removed++;
                }
                catch { }
            }
        }
        catch { }
        return removed;
    }

    public void InstallFromZipArchive(OptionalComponentId id, string zipPath)
    {
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("找不到组件压缩包。", zipPath);

        var targetDir = GetComponentDirectory(id);
        var stageDir = targetDir + ".staging-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(stageDir);

        try
        {
            ZipFile.ExtractToDirectory(zipPath, stageDir, overwriteFiles: true);
            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);
            Directory.Move(stageDir, targetDir);
        }
        catch
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
            throw;
        }
    }

    public void Remove(OptionalComponentId id)
    {
        var dir = GetComponentDirectory(id);
        if (id == OptionalComponentId.QuickLook)
            StopProcessesInDirectory(dir);
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    private async Task<string> ResolveLatestQuickLookZipUrlAsync(HttpClient client, CancellationToken ct)
    {
        var fallback = GetDefaultDownloadUrl(OptionalComponentId.QuickLook);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/QL-Win/QuickLook/releases/latest");
            req.Headers.TryAddWithoutValidation("User-Agent", "MExplorer");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await client.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return fallback;

            await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var downloadUrl = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (!string.IsNullOrEmpty(name)
                        && !string.IsNullOrEmpty(downloadUrl)
                        && name.StartsWith("QuickLook-", StringComparison.OrdinalIgnoreCase)
                        && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        return downloadUrl;
                    }
                }
            }
        }
        catch
        {
            // Fall back to pinned release URL when GitHub API is unreachable or rate-limited.
        }
        return fallback;
    }

    private static string? FindSystemQuickLookExecutable()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "QuickLook", "QuickLook.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "QuickLook", "QuickLook.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "QuickLook", "QuickLook.exe"),
            string.IsNullOrEmpty(userProfile) ? string.Empty : Path.Combine(userProfile, "scoop", "apps", "quicklook", "current", "QuickLook.exe"),
            string.IsNullOrEmpty(programData) ? string.Empty : Path.Combine(programData, "chocolatey", "lib", "quicklook", "tools", "QuickLook.exe")
        ];
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
                return candidate;
        }

        var fromRegistry = FindQuickLookFromRegistry();
        if (fromRegistry != null)
            return fromRegistry;

        var onPath = FindExecutableOnPath("QuickLook.exe");
        if (onPath != null)
            return onPath;

        try
        {
            var running = Process.GetProcessesByName("QuickLook");
            try
            {
                if (running.Length > 0)
                {
                    foreach (var proc in running)
                    {
                        try
                        {
                            var fileName = proc.MainModule?.FileName;
                            if (!string.IsNullOrEmpty(fileName) && File.Exists(fileName))
                                return fileName;
                        }
                        catch { }
                    }
                    return "QuickLook.exe";
                }
            }
            finally
            {
                foreach (var p in running) p.Dispose();
            }
        }
        catch { }

        return null;
    }

    private static string? FindQuickLookFromRegistry()
    {
#if WINDOWS
        const string appPathsSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\QuickLook.exe";
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey(appPathsSubKey);
                var resolved = ResolveQuickLookExecutableFromPath(key?.GetValue(null) as string);
                if (resolved != null)
                    return resolved;
            }
            catch { }
        }

        string[] uninstallSubKeys =
        [
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        ];
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var subKeyPath in uninstallSubKeys)
            {
                try
                {
                    using var rootKey = hive.OpenSubKey(subKeyPath);
                    if (rootKey == null) continue;
                    foreach (var name in rootKey.GetSubKeyNames())
                    {
                        try
                        {
                            using var entry = rootKey.OpenSubKey(name);
                            var displayName = entry?.GetValue("DisplayName") as string;
                            if (string.IsNullOrWhiteSpace(displayName)
                                || !displayName.Contains("QuickLook", StringComparison.OrdinalIgnoreCase))
                                continue;

                            var fromInstall = ResolveQuickLookExecutableFromPath(entry?.GetValue("InstallLocation") as string);
                            if (fromInstall != null)
                                return fromInstall;

                            var icon = entry?.GetValue("DisplayIcon") as string;
                            if (!string.IsNullOrWhiteSpace(icon))
                            {
                                var comma = icon.IndexOf(',');
                                var iconPath = (comma >= 0 ? icon[..comma] : icon).Trim().Trim('"');
                                var fromIcon = ResolveQuickLookExecutableFromPath(iconPath);
                                if (fromIcon != null)
                                    return fromIcon;
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
#endif
        return null;
    }

    private static void StopProcessesInDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(directory))
            return;

        try
        {
            var normalizedDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (var proc in Process.GetProcessesByName("QuickLook"))
            {
                try
                {
                    var path = proc.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path) && path.StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase))
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(2000);
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }
    }

    private static string? FindFileRecursive(string directory, string fileName, int maxDepth = int.MaxValue)
    {
        if (!Directory.Exists(directory)) return null;
        if (maxDepth == int.MaxValue)
        {
            try
            {
                return Directory.EnumerateFiles(directory, fileName, SearchOption.AllDirectories).FirstOrDefault();
            }
            catch { return null; }
        }
        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                MaxRecursionDepth = maxDepth
            };
            return Directory.EnumerateFiles(directory, fileName, options).FirstOrDefault();
        }
        catch { return null; }
    }

    private static string? FindExtensionRecursive(string directory, string extension)
    {
        if (!Directory.Exists(directory)) return null;
        try
        {
            return Directory.EnumerateFiles(directory, "*" + extension, SearchOption.AllDirectories).FirstOrDefault();
        }
        catch { return null; }
    }

    private static long ComputeDirectorySize(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    private static string? FindExecutableOnPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (dir.Length == 0) continue;
            try
            {
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch { }
        }
        return null;
    }
}
