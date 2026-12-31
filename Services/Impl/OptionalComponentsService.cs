using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace MacExplorer.Services.Impl;

public enum OptionalComponentId
{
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
    private static readonly ConcurrentDictionary<string, byte> ActiveTempFiles = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _componentsRoot;
    private readonly HttpClient? _httpClient;

    public OptionalComponentsService(
        string? componentsRoot = null,
        HttpClient? httpClient = null)
    {
        _componentsRoot = componentsRoot ?? Path.Combine(RuntimePaths.DataDirectory, "Components");
        _httpClient = httpClient;
    }

    public string ComponentsRoot => _componentsRoot;

    public string GetComponentDirectory(OptionalComponentId id) => id switch
    {
        OptionalComponentId.Ffmpeg => Path.Combine(_componentsRoot, "ffmpeg"),
        OptionalComponentId.OnnxAiModels => Path.Combine(_componentsRoot, "onnx-ai"),
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    public string GetDefaultDownloadUrl(OptionalComponentId id)
    {
        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        return id switch
        {
            OptionalComponentId.Ffmpeg => $"https://github.com/3egirlsdream/Mac-Explorer/releases/download/components-v1/ffmpeg-{arch}.zip",
            OptionalComponentId.OnnxAiModels => $"https://github.com/3egirlsdream/Mac-Explorer/releases/download/components-v1/onnx-directml-models-{arch}.zip",
            _ => throw new ArgumentOutOfRangeException(nameof(id))
        };
    }

    public OptionalComponentStatus GetStatus(OptionalComponentId id)
    {
        var dir = GetComponentDirectory(id);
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
            ? GetDefaultDownloadUrl(id)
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

            ct.ThrowIfCancellationRequested();

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                await using var stream = File.OpenRead(tempZip);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
                if (!string.Equals(hash, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("组件安装包校验失败（SHA-256 不匹配）。");
            }

            ct.ThrowIfCancellationRequested();
            InstallFromZipArchive(id, tempZip, ct);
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
        => InstallFromZipArchive(id, zipPath, CancellationToken.None);

    public void InstallFromZipArchive(OptionalComponentId id, string zipPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("找不到组件压缩包。", zipPath);

        var targetDir = GetComponentDirectory(id);
        var stageDir = targetDir + ".staging-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(stageDir);

        try
        {
            ct.ThrowIfCancellationRequested();
            ZipFile.ExtractToDirectory(zipPath, stageDir, overwriteFiles: true);
            ct.ThrowIfCancellationRequested();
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
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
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
