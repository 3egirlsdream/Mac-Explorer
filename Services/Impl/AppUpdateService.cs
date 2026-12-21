using MacExplorer.Serialization;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using MacExplorer.Models;

namespace MacExplorer.Services.Impl;

public class AppUpdateService : IAppUpdateService
{
    private readonly HttpClient _http;
    private const string DefaultBundleIdentifier = "com.thankful.top.macexplorer";
    private static string VersionApiUrl => OperatingSystem.IsWindows()
        ? "http://thankful.top:4396/api/CloudSync/GetVersion?Client=MExplorer"
        : "http://thankful.top:4396/api/CloudSync/GetVersion?Client=MacExplorer";

    public AppUpdateService(HttpClient http)
    {
        _http = http;
    }

    public string CurrentVersion => FormatVersion(GetCurrentVersion());

    public Uri? UpdatePageUri => null;

    internal static IAppUpdateService Create(HttpClient http) => DistributionChannel.IsAppStore
        ? new AppStoreUpdateService(http)
        : new AppUpdateService(http);

    public async Task<VersionInfo?> CheckVersionAsync(CancellationToken ct = default)
    {
        var latest = await GetVersionDetailsAsync(ct).ConfigureAwait(false);
        return latest != null && TryParseVersion(latest.Version, out var version) && version > GetCurrentVersion()
            ? latest : null;
    }

    public async Task<VersionInfo?> GetVersionDetailsAsync(CancellationToken ct = default)
    {
        DistributionChannel.RequireWebsite("自更新");
        var response = await _http.GetFromJsonAsync(
            VersionApiUrl + "&CurrentVersion=" + Uri.EscapeDataString(CurrentVersion), WebAppJsonContext.Default.VersionCheckResponse, ct).ConfigureAwait(false);

        if (response?.Success != true)
            throw new InvalidOperationException("更新服务器返回了失败状态");

        if (response.Data == null)
            throw new InvalidOperationException("更新服务器未返回版本信息");

        if (string.IsNullOrWhiteSpace(response.Data.Version))
            throw new InvalidOperationException("更新服务器返回的版本号为空");

        if (!TryParseVersion(response.Data.Version, out _))
            throw new InvalidOperationException($"无法识别服务器版本号: {response.Data.Version}");

        return response.Data;
    }

    public async Task DownloadAndInstallAsync(
        VersionInfo versionInfo,
        IProgress<(double Progress, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        DistributionChannel.RequireWebsite("安装官网更新");
        if (OperatingSystem.IsWindows())
        {
            await DownloadAndInstallWindowsAsync(versionInfo, progress, ct).ConfigureAwait(false);
            return;
        }
        var currentAppPath = GetCurrentAppBundlePath();
        var currentInfoPlist = Path.Combine(currentAppPath, "Contents", "Info.plist");
        var currentBundleIdentifier = ReadBundleValue(currentInfoPlist, "CFBundleIdentifier");
        if (string.IsNullOrWhiteSpace(currentBundleIdentifier))
            currentBundleIdentifier = DefaultBundleIdentifier;
        var currentExecutableName = ReadBundleValue(currentInfoPlist, "CFBundleExecutable");
        if (string.IsNullOrWhiteSpace(currentExecutableName))
            currentExecutableName = "MacExplorer";

        var downloadUri = ResolveDownloadUri(versionInfo.Path, versionInfo.Version,
            RuntimeInformation.ProcessArchitecture);

        var tempDir = Path.Combine(
            Path.GetTempPath(), $"MacExplorer_Update_{Environment.ProcessId}");

        // Clean up any leftover from a previous failed attempt
        TryDeleteDirectory(tempDir);
        Directory.CreateDirectory(tempDir);

        // Determine download file name & whether it's a zip
        var urlFileName = Path.GetFileName(downloadUri.AbsolutePath);
        if (string.IsNullOrWhiteSpace(urlFileName))
            urlFileName = "update.bin";

        var isZip = urlFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        var downloadPath = Path.Combine(tempDir, urlFileName);
        var extractDir = Path.Combine(tempDir, "extracted");
        var stagedPath = currentAppPath + ".new";
        var handoffStarted = false;

        try
        {
            ct.ThrowIfCancellationRequested();
            using var response = await _http.GetAsync(
                downloadUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (!isZip && contentType != null)
            {
                isZip = contentType.Equals("application/zip", StringComparison.OrdinalIgnoreCase)
                     || contentType.Equals("application/x-zip-compressed", StringComparison.OrdinalIgnoreCase);
            }

            var total = response.Content.Headers.ContentLength ?? -1L;

            var tmpDownloadPath = downloadPath + ".part";
            await using (var contentStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(
                tmpDownloadPath, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                var downloaded = 0L;
                int read;
                while ((read = await contentStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;
                    var mbDown = downloaded / 1024.0 / 1024.0;
                    if (total > 0)
                    {
                        var pct = (double)downloaded / total * 100;
                        var mbTotal = total / 1024.0 / 1024.0;
                        progress?.Report((pct, $"下载中 {mbDown:F1} / {mbTotal:F1} MB"));
                    }
                    else
                    {
                        progress?.Report((-1, $"下载中 {mbDown:F1} MB"));
                    }
                }
            }

            if (File.Exists(downloadPath))
                File.Delete(downloadPath);
            File.Move(tmpDownloadPath, downloadPath);

            ct.ThrowIfCancellationRequested();

            string appBundle;

            if (isZip || IsZipFile(downloadPath))
            {
                progress?.Report((100, "正在解压更新包..."));
                TryDeleteDirectory(extractDir);
                await ExtractUpdateArchiveAsync(downloadPath, extractDir, ct).ConfigureAwait(false);

                appBundle = FindAppBundle(extractDir, currentBundleIdentifier)
                    ?? throw new InvalidOperationException("更新包中未找到 .app 文件");
            }
            else
            {
                throw new InvalidOperationException(
                    $"无法识别的更新文件格式: {urlFileName}。期望 .zip 或 .app 文件。");
            }

            ct.ThrowIfCancellationRequested();
            progress?.Report((100, "正在校验更新包..."));
            await EnsureLaunchableAppBundleAsync(
                appBundle,
                currentBundleIdentifier,
                currentExecutableName,
                ct).ConfigureAwait(false);

            progress?.Report((100, "正在准备安装..."));
            TryDeleteDirectory(stagedPath);
            if (Directory.Exists(stagedPath))
                throw new InvalidOperationException("无法清理上次遗留的更新文件");
            await RunProcessAsync("/usr/bin/ditto", [appBundle, stagedPath], ct).ConfigureAwait(false);

            if (!Directory.Exists(stagedPath))
                throw new InvalidOperationException("无法准备更新文件");

            ct.ThrowIfCancellationRequested();

            var scriptPath = Path.Combine(
                Path.GetTempPath(), $"mac_explorer_update_{Environment.ProcessId}.sh");
            var logPath = Path.Combine(
                Path.GetTempPath(), $"mac_explorer_update_{Environment.ProcessId}.log");

            var script = $@"#!/bin/bash

PARENT_PID={System.Environment.ProcessId}
STAGED={ShellQuote(stagedPath)}
CURRENT={ShellQuote(currentAppPath)}
TEMP={ShellQuote(tempDir)}
LOG={ShellQuote(logPath)}
BACKUP=""$CURRENT.update-backup""
SUCCESS=0

exec >> ""$LOG"" 2>&1
echo ""[$(date)] Starting MacExplorer update""

cleanup() {{
    if [ ""$SUCCESS"" -ne 1 ]; then
        rm -rf ""$STAGED"" 2>/dev/null || true
    fi
    rm -rf ""$TEMP"" 2>/dev/null || true
    rm -f ""$0"" 2>/dev/null || true
}}
trap cleanup EXIT

for i in $(seq 1 60); do
    if ! kill -0 ""$PARENT_PID"" 2>/dev/null; then
        break
    fi
    sleep 0.5
done

if kill -0 ""$PARENT_PID"" 2>/dev/null; then
    echo ""Timed out waiting for the current app to exit""
    exit 1
fi

sleep 1

if [ ! -d ""$STAGED"" ]; then
    echo ""Staged app does not exist: $STAGED""
    exit 1
fi

rm -rf ""$BACKUP"" 2>/dev/null || true
if ! mv ""$CURRENT"" ""$BACKUP""; then
    echo ""Failed to back up current app: $CURRENT""
    exit 1
fi

if ! mv ""$STAGED"" ""$CURRENT""; then
    echo ""Failed to move staged app into place; restoring previous app""
    mv ""$BACKUP"" ""$CURRENT"" 2>/dev/null || true
    exit 1
fi

if ! /usr/bin/open ""$CURRENT""; then
    echo ""Failed to open updated app; restoring previous app""
    rm -rf ""$CURRENT"" 2>/dev/null || true
    mv ""$BACKUP"" ""$CURRENT"" 2>/dev/null || true
    /usr/bin/open ""$CURRENT"" 2>/dev/null || true
    exit 1
fi

rm -rf ""$BACKUP"" 2>/dev/null || true
SUCCESS=1
echo ""[$(date)] Update completed""
";

            await File.WriteAllTextAsync(scriptPath, script, ct).ConfigureAwait(false);

            await RunProcessAsync("/bin/chmod", ["+x", scriptPath], ct).ConfigureAwait(false);

            var launcher = Process.Start(new ProcessStartInfo
            {
                FileName = "/bin/sh",
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList =
                {
                    "-c",
                    $"nohup /bin/bash {ShellQuote(scriptPath)} </dev/null >/dev/null 2>&1 &"
                }
            });
            if (launcher == null)
                throw new InvalidOperationException("无法启动更新安装程序");

            launcher.Dispose();
            handoffStarted = true;
            progress?.Report((100, "更新已下载，正在重启应用..."));
            Environment.Exit(0);
        }
        finally
        {
            if (!handoffStarted)
            {
                TryDeleteDirectory(stagedPath);
                TryDeleteDirectory(tempDir);
            }
        }
    }

    internal static Task ExtractUpdateArchiveAsync(
        string archivePath,
        string destinationPath,
        CancellationToken ct = default) =>
        RunProcessAsync(
            "/usr/bin/ditto",
            ["-x", "-k", archivePath, destinationPath],
            ct);

    internal static Uri ResolveDownloadUri(string path, string version, Architecture architecture)
    {
        if (!Uri.TryCreate(path, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException("更新下载地址无效");

        var fileName = Path.GetFileName(uri.AbsolutePath);
        foreach (var extension in new[] { ".zip", ".dmg" })
        {
            var armName = $"MacExplorer-{version}-macos{extension}";
            var intelName = $"MacExplorer-{version}-macos-intel{extension}";
            if (fileName != armName && fileName != intelName)
                continue;

            // Preserve the running edition under Rosetta as well as on Intel Macs.
            var selected = GetMacOSArchitecture(architecture) == "x86_64" ? intelName : armName;
            if (fileName == selected)
                return uri;
            return new UriBuilder(uri)
            {
                Path = uri.AbsolutePath[..(uri.AbsolutePath.LastIndexOf('/') + 1)] + selected
            }.Uri;
        }

        foreach (var suffix in new[] { "-setup.exe", "-portable.zip", ".exe", ".zip" })
        {
            var x64Name = $"MExplorer-{version}-win-x64{suffix}";
            var arm64Name = $"MExplorer-{version}-win-arm64{suffix}";
            if (!fileName.Equals(x64Name, StringComparison.OrdinalIgnoreCase)
                && !fileName.Equals(arm64Name, StringComparison.OrdinalIgnoreCase))
                continue;

            var selected = architecture == Architecture.Arm64 ? arm64Name : x64Name;
            if (fileName.Equals(selected, StringComparison.OrdinalIgnoreCase))
                return uri;
            return new UriBuilder(uri)
            {
                Path = uri.AbsolutePath[..(uri.AbsolutePath.LastIndexOf('/') + 1)] + selected
            }.Uri;
        }
        return uri;
    }

    private async Task DownloadAndInstallWindowsAsync(
        VersionInfo versionInfo,
        IProgress<(double Progress, string Status)>? progress,
        CancellationToken ct)
    {
        var downloadUri = ResolveDownloadUri(versionInfo.Path, versionInfo.Version, RuntimeInformation.ProcessArchitecture);
        var tempDir = Path.Combine(Path.GetTempPath(), $"MExplorer_Update_{Environment.ProcessId}");
        TryDeleteDirectory(tempDir);
        Directory.CreateDirectory(tempDir);

        var urlFileName = Path.GetFileName(downloadUri.AbsolutePath);
        if (string.IsNullOrWhiteSpace(urlFileName))
            urlFileName = "MExplorer-Update.exe";

        var downloadPath = Path.Combine(tempDir, urlFileName);
        var tmpDownloadPath = downloadPath + ".part";
        var handoffStarted = false;

        try
        {
            ct.ThrowIfCancellationRequested();
            using var response = await _http.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? -1L;
            await using (var contentStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(tmpDownloadPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long downloaded = 0;
                int read;
                while ((read = await contentStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;
                    var mbDown = downloaded / 1024.0 / 1024.0;
                    if (total > 0)
                    {
                        var pct = (double)downloaded / total * 100;
                        progress?.Report((pct, $"下载中 {mbDown:F1} / {total / 1024.0 / 1024.0:F1} MB"));
                    }
                    else
                    {
                        progress?.Report((-1, $"下载中 {mbDown:F1} MB"));
                    }
                }
            }

            if (File.Exists(downloadPath)) File.Delete(downloadPath);
            File.Move(tmpDownloadPath, downloadPath);
            ct.ThrowIfCancellationRequested();

            if (downloadPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report((100, "正在校验更新文件..."));
                if (!IsWindowsPeExecutable(downloadPath))
                    throw new InvalidOperationException("下载的更新文件不是有效的 Windows 可执行程序。");

                var currentExe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
                    throw new InvalidOperationException("无法定位当前运行的程序路径。");

                var isLegacyInstaller = urlFileName.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase);
                if (isLegacyInstaller)
                {
                    progress?.Report((100, "正在启动更新安装程序..."));
                    var installerPsi = new ProcessStartInfo(downloadPath)
                    {
                        UseShellExecute = true,
                        Arguments = "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS"
                    };
                    using var installerProc = Process.Start(installerPsi) ?? throw new InvalidOperationException("无法启动 Windows 更新安装程序");
                    handoffStarted = true;
                    Environment.Exit(0);
                    return;
                }

                // Single-file portable exe: stage beside the running executable and swap atomically after exit.
                progress?.Report((100, "正在准备替换并重启..."));
                var stagedExe = currentExe + ".new";
                try
                {
                    if (File.Exists(stagedExe)) File.Delete(stagedExe);
                    File.Move(downloadPath, stagedExe);
                }
                catch
                {
                    // Cross-volume or protected folder: keep staged file in tempDir and copy during handoff.
                    stagedExe = downloadPath;
                }

                var backupExe = currentExe + ".update-backup";
                var updaterScript = Path.Combine(Path.GetTempPath(), $"mexplorer_update_{Environment.ProcessId}.ps1");
                var logPath = Path.Combine(Path.GetTempPath(), $"mexplorer_update_{Environment.ProcessId}.log");
                var scriptContent = BuildWindowsSingleFileUpdateScript(
                    Environment.ProcessId,
                    currentExe,
                    stagedExe,
                    backupExe,
                    tempDir,
                    logPath);

                await File.WriteAllTextAsync(
                    updaterScript,
                    scriptContent,
                    new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
                    ct).ConfigureAwait(false);
                var psi = new ProcessStartInfo("powershell.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-ExecutionPolicy");
                psi.ArgumentList.Add("Bypass");
                psi.ArgumentList.Add("-File");
                psi.ArgumentList.Add(updaterScript);
                using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 Windows 更新脚本");
                handoffStarted = true;
                progress?.Report((100, "更新已下载，正在重启应用..."));
                Environment.Exit(0);
                return;
            }

            if (downloadPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || IsZipFile(downloadPath))
            {
                progress?.Report((100, "正在解压更新包..."));
                var extractDir = Path.Combine(tempDir, "extracted");
                System.IO.Compression.ZipFile.ExtractToDirectory(downloadPath, extractDir, overwriteFiles: true);
                var currentDir = AppContext.BaseDirectory.TrimEnd('\\');
                var currentExe = Environment.ProcessPath ?? Path.Combine(currentDir, "MExplorer.exe");

                // Guard against legacy single-file EXE users who placed the exe on Desktop/Downloads:
                // if the current directory lacks our side-by-side runtime DLLs and appears to be a shared user folder,
                // install the NativeAOT portable folder under %LOCALAPPDATA%\MExplorer\App instead of scattering DLLs.
                var targetDir = currentDir;
                var hasSideBySideRuntime = File.Exists(Path.Combine(currentDir, "libSkiaSharp.dll"));
                if (!hasSideBySideRuntime)
                {
                    var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory).TrimEnd('\\');
                    var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
                    var downloadsDir = Path.Combine(userProfile, "Downloads");
                    if (string.Equals(currentDir, desktopDir, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(currentDir, downloadsDir, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(currentDir, userProfile, StringComparison.OrdinalIgnoreCase))
                    {
                        targetDir = Path.Combine(RuntimePaths.DataDirectory, "App");
                        Directory.CreateDirectory(targetDir);
                    }
                }

                var extractedExe = File.Exists(Path.Combine(extractDir, "MExplorer.exe"))
                    ? "MExplorer.exe"
                    : File.Exists(Path.Combine(extractDir, "MacExplorer.exe"))
                        ? "MacExplorer.exe"
                        : Path.GetFileName(currentExe);
                var launchExe = Path.Combine(targetDir, extractedExe);

                var updaterScript = Path.Combine(Path.GetTempPath(), $"mexplorer_update_{Environment.ProcessId}.ps1");
                var scriptContent = $$"""
                    $ErrorActionPreference = 'Stop'
                    $parentPid = {{Environment.ProcessId}}
                    $targetDir = '{{PowerShellSingleQuote(targetDir)}}'
                    $extractDir = '{{PowerShellSingleQuote(extractDir)}}'
                    $launchExe = '{{PowerShellSingleQuote(launchExe)}}'
                    $tempDir = '{{PowerShellSingleQuote(tempDir)}}'
                    $expectedExe = Join-Path $extractDir '{{PowerShellSingleQuote(extractedExe)}}'
                    if (-not (Test-Path -LiteralPath $expectedExe)) {
                        exit 2
                    }
                    for ($i = 0; $i -lt 60; $i++) {
                        if (-not (Get-Process -Id $parentPid -ErrorAction SilentlyContinue)) { break }
                        Start-Sleep -Milliseconds 500
                    }
                    Start-Sleep -Milliseconds 500
                    New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
                    Copy-Item -Path (Join-Path $extractDir '*') -Destination $targetDir -Recurse -Force
                    if (-not (Test-Path -LiteralPath $launchExe)) {
                        exit 3
                    }
                    Start-Process -FilePath $launchExe
                    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
                    Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
                    """;
                await File.WriteAllTextAsync(updaterScript, scriptContent, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct).ConfigureAwait(false);
                var psi = new ProcessStartInfo("powershell.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-ExecutionPolicy");
                psi.ArgumentList.Add("Bypass");
                psi.ArgumentList.Add("-File");
                psi.ArgumentList.Add(updaterScript);
                using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动更新脚本");
                handoffStarted = true;
                progress?.Report((100, "更新已下载，正在重启应用..."));
                Environment.Exit(0);
                return;
            }

            throw new InvalidOperationException($"无法识别的 Windows 更新包格式: {urlFileName}");
        }
        finally
        {
            if (!handoffStarted)
                TryDeleteDirectory(tempDir);
        }
    }

    private static string GetMacOSArchitecture(Architecture architecture) => architecture switch
    {
        Architecture.X64 => "x86_64",
        Architecture.Arm64 => "arm64",
        _ => throw new InvalidOperationException($"自动更新不支持当前架构: {architecture}")
    };

    internal static Task EnsureUpdateArchitectureAsync(string executablePath, Architecture architecture,
        CancellationToken ct = default) => RunProcessAsync("/usr/bin/lipo",
            [executablePath, "-verify_arch", GetMacOSArchitecture(architecture)], ct);

    private static async Task EnsureLaunchableAppBundleAsync(
        string appBundle,
        string expectedBundleIdentifier,
        string expectedExecutableName,
        CancellationToken ct)
    {
        var infoPlistPath = Path.Combine(
            appBundle, "Contents", "Info.plist");
        if (!File.Exists(infoPlistPath))
            throw new InvalidOperationException("更新包中的 .app 缺少 Contents/Info.plist");

        var bundleIdentifier = ReadBundleValue(infoPlistPath, "CFBundleIdentifier");
        if (!string.Equals(bundleIdentifier, expectedBundleIdentifier, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"更新包与当前 Avalonia 版本不兼容（{bundleIdentifier}）。" +
                $"需要 Bundle ID 为 {expectedBundleIdentifier} 的更新包。");
        }

        var executableName = ReadBundleValue(infoPlistPath, "CFBundleExecutable");
        if (string.IsNullOrWhiteSpace(executableName))
            throw new InvalidOperationException("更新包中的 .app 缺少 CFBundleExecutable");
        if (!string.Equals(executableName, expectedExecutableName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"更新包主程序与当前版本不兼容（{executableName}）。" +
                $"需要主程序 {expectedExecutableName}。");
        }

        var executablePath = Path.Combine(
            appBundle, "Contents", "MacOS", executableName);
        if (!File.Exists(executablePath))
            throw new InvalidOperationException(
                $"更新包中的主程序不存在: Contents/MacOS/{executableName}");

        await EnsureUpdateArchitectureAsync(executablePath, RuntimeInformation.ProcessArchitecture, ct)
            .ConfigureAwait(false);
        await RunProcessAsync("/bin/chmod", ["+x", executablePath], ct).ConfigureAwait(false);
        await VerifyUpdateSignatureAsync(appBundle, ct).ConfigureAwait(false);
    }

    internal static async Task VerifyUpdateSignatureAsync(string appBundle, CancellationToken ct)
    {
        using var requirementStream = typeof(AppUpdateService).Assembly.GetManifestResourceStream(
            "MacExplorer.WebsiteSigningRequirement")!;
        using var reader = new StreamReader(requirementStream);
        var requirement = (await reader.ReadToEndAsync(ct).ConfigureAwait(false)).Trim();
        await RunProcessAsync("/usr/bin/codesign",
            ["--verify", "--all-architectures", "--deep", "--strict", "-R", "=" + requirement, appBundle],
            ct).ConfigureAwait(false);
    }

    private static string? FindAppBundle(string root, string expectedBundleIdentifier)
    {
        var bundles = Directory.GetDirectories(root, "*.app", SearchOption.AllDirectories)
            .Where(path => !path
                .Split(Path.DirectorySeparatorChar)
                .Contains("__MACOSX"))
            .Where(path => File.Exists(Path.Combine(path, "Contents", "Info.plist")))
            .OrderBy(path => path.Count(c => c == Path.DirectorySeparatorChar))
            .ToList();

        return bundles.FirstOrDefault(path => string.Equals(
                   ReadBundleValue(Path.Combine(path, "Contents", "Info.plist"), "CFBundleIdentifier"),
                   expectedBundleIdentifier,
                   StringComparison.Ordinal))
               ?? bundles.FirstOrDefault();
    }

    private static string ReadBundleValue(string infoPlistPath, string key)
    {
        return Platforms.MacOS.MacSandboxNative.ReadPlistValue(infoPlistPath, key);
    }

    private static string GetCurrentAppBundlePath()
    {
        var bundlePath = TryGetCurrentAppBundlePath();
        if (bundlePath == null)
        {
            throw new InvalidOperationException(
                "当前程序不是从 macOS .app 中运行，无法自动安装更新。请从应用程序文件夹启动后重试。");
        }

        return bundlePath;
    }

    private static string? TryGetCurrentAppBundlePath()
    {
        var candidates = new[]
        {
            AppContext.BaseDirectory,
            Environment.ProcessPath,
        };

        foreach (var candidate in candidates.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            var directory = Directory.Exists(candidate)
                ? new DirectoryInfo(candidate!)
                : new FileInfo(candidate!).Directory;

            while (directory != null)
            {
                if (directory.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(Path.Combine(directory.FullName, "Contents", "Info.plist")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }
        }

        return null;
    }

    private static async Task RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }
        };

        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        if (!process.Start())
            throw new InvalidOperationException($"无法启动 {fileName}");

        var outputTask = process.StandardOutput.ReadToEndAsync(ct);
        var errorTask = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Process may already have exited.
            }

            throw;
        }

        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(error) ? output : error;
            throw new InvalidOperationException(
                $"{Path.GetFileName(fileName)} 执行失败: {detail.Trim()}");
        }
    }

    private static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string PowerShellSingleQuote(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    internal static string BuildWindowsSingleFileUpdateScript(
        int parentPid,
        string currentExe,
        string stagedExe,
        string backupExe,
        string tempDir,
        string logPath,
        string? relaunchArguments = null)
    {
        var startLine = string.IsNullOrEmpty(relaunchArguments)
            ? "Start-Process -FilePath $currentExe"
            : $"Start-Process -FilePath $currentExe -ArgumentList '{PowerShellSingleQuote(relaunchArguments)}'";
        return $$"""
            $ErrorActionPreference = 'Stop'
            $parentPid = {{parentPid}}
            $currentExe = '{{PowerShellSingleQuote(currentExe)}}'
            $stagedExe = '{{PowerShellSingleQuote(stagedExe)}}'
            $backupExe = '{{PowerShellSingleQuote(backupExe)}}'
            $tempDir = '{{PowerShellSingleQuote(tempDir)}}'
            $logPath = '{{PowerShellSingleQuote(logPath)}}'

            function Write-Log([string]$msg) {
                try { Add-Content -Path $logPath -Value "[$(Get-Date -Format 's')] $msg" } catch {}
            }

            Write-Log "Starting MExplorer single-file update"
            for ($i = 0; $i -lt 60; $i++) {
                if (-not (Get-Process -Id $parentPid -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 500
            }
            Start-Sleep -Milliseconds 400

            if (-not (Test-Path $stagedExe)) {
                Write-Log "Staged exe missing: $stagedExe"
                exit 1
            }

            try {
                if (Test-Path $backupExe) { Remove-Item -Path $backupExe -Force -ErrorAction SilentlyContinue }
                $moved = $false
                for ($attempt = 0; $attempt -lt 8; $attempt++) {
                    try {
                        Move-Item -Path $currentExe -Destination $backupExe -Force
                        $moved = $true
                        break
                    } catch {
                        Start-Sleep -Milliseconds 300
                    }
                }
                if (-not $moved) { throw "Unable to move running executable to backup: $currentExe" }

                try {
                    Move-Item -Path $stagedExe -Destination $currentExe -Force
                } catch {
                    Copy-Item -Path $stagedExe -Destination $currentExe -Force
                }
                {{startLine}}
                Start-Sleep -Milliseconds 600
                Remove-Item -Path $backupExe -Force -ErrorAction SilentlyContinue
                Write-Log "Update completed successfully"
            } catch {
                Write-Log "Update failed: $_"
                try {
                    if (Test-Path $backupExe) {
                        if (Test-Path $currentExe) { Remove-Item -Path $currentExe -Force -ErrorAction SilentlyContinue }
                        Move-Item -Path $backupExe -Destination $currentExe -Force
                        {{startLine}}
                    }
                } catch {}
            } finally {
                Remove-Item -Path $stagedExe -Force -ErrorAction SilentlyContinue
                Remove-Item -Path $tempDir -Recurse -Force -ErrorAction SilentlyContinue
                Remove-Item -Path $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
            }
            """;
    }

    internal static bool IsWindowsPeExecutable(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 64)
                return false;
            using var fs = File.OpenRead(path);
            Span<byte> header = stackalloc byte[2];
            return fs.Read(header) == 2 && header[0] == 0x4D && header[1] == 0x5A; // "MZ"
        }
        catch
        {
            return false;
        }
    }

    private static bool IsZipFile(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var header = new byte[4];
            if (fs.Read(header, 0, 4) < 4)
                return false;
            // PK magic bytes
            return header[0] == 0x50 && header[1] == 0x4B
                && (header[2] == 0x03 || header[2] == 0x05 || header[2] == 0x07)
                && header[3] == 0x04;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch
        {
            // ignore — will be cleaned up on next successful update
        }
    }

    internal static Version GetCurrentVersion()
    {
        var bundlePath = TryGetCurrentAppBundlePath();
        if (bundlePath != null)
        {
            var bundleVersion = ReadBundleValue(
                Path.Combine(bundlePath, "Contents", "Info.plist"),
                "CFBundleShortVersionString");
            if (TryParseVersion(bundleVersion, out var parsedBundleVersion))
                return parsedBundleVersion;
        }

        var assembly = System.Reflection.Assembly.GetExecutingAssembly();
        var informationalVersion = assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        if (TryParseVersion(informationalVersion, out var parsedInformationalVersion))
            return parsedInformationalVersion;

        var version = assembly.GetName().Version;
        if (version != null && version.Major > 0)
            return version;
        return new Version(1, 0);
    }

    internal static bool TryParseVersion(string? value, out Version version)
    {
        var normalized = value?.Trim().TrimStart('v', 'V');
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            var metadataIndex = normalized.IndexOfAny(['-', '+']);
            if (metadataIndex >= 0)
                normalized = normalized[..metadataIndex];
        }

        if (!Version.TryParse(normalized, out version!)) return false;
        version = new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
        return true;
    }

    internal static string FormatVersion(Version version)
    {
        if (version.Revision > 0)
            return version.ToString(4);
        if (version.Build > 0)
            return version.ToString(3);
        return version.ToString(2);
    }
}
