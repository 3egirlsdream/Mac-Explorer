#if WINDOWS
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Platforms.Windows.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Tests;
using Microsoft.Win32;
using SkiaSharp;
using Xunit;

namespace MacExplorer.UnitTests;

[Trait("Kind", "Unit")]
[Trait("Area", "Platform")]
public sealed class WindowsMilestone4Tests
{
    [Fact]
    public void WindowsDefaultAppServiceSetsAndRestoresRegistryLosslessly()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var guid = Guid.NewGuid().ToString("N");
        var testRoot = $@"Software\MExplorer_UnitTest_{guid}";
        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M4_DefFM_" + guid);
        Directory.CreateDirectory(tempDir);
        var backupFile = Path.Combine(tempDir, "backup.json");
        var fakeExe = Path.Combine(tempDir, "MExplorer.exe");

        try
        {
            // Pre-seed Folder\shell\open\command with an existing command + DelegateExecute
            const string originalCmd = @"%SystemRoot%\Explorer.exe /idlist,%I,%L";
            const string originalDelegate = "{11dbb47c-a525-400b-9e80-a54615a090c0}";
            using (var folderKey = Registry.CurrentUser.CreateSubKey($@"{testRoot}\Folder\shell\open\command", writable: true)!)
            {
                folderKey.SetValue(null, originalCmd, RegistryValueKind.String);
                folderKey.SetValue("DelegateExecute", originalDelegate, RegistryValueKind.String);
            }

            using var service = new WindowsDefaultAppService(testRoot, backupFile, enableWinEHook: false, executablePath: fakeExe);
            Assert.False(service.IsDefaultFolderHandler());

            var setResult = service.SetAsDefaultFolderHandler();
            Assert.True(setResult.Success, setResult.Message);
            Assert.True(service.IsDefaultFolderHandler());
            Assert.True(File.Exists(backupFile));

            // Verify DelegateExecute points to our COM LocalServer32 while active
            using (var folderKey = Registry.CurrentUser.OpenSubKey($@"{testRoot}\Folder\shell\open\command")!)
            {
                Assert.Contains(fakeExe, folderKey.GetValue(null) as string, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(WindowsDelegateExecuteServer.ClsidString, folderKey.GetValue("DelegateExecute") as string);
            }
            using (var localServerKey = Registry.CurrentUser.OpenSubKey($@"{testRoot}\CLSID\{WindowsDelegateExecuteServer.ClsidString}\LocalServer32")!)
            {
                Assert.Contains(fakeExe, localServerKey.GetValue(null) as string, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(WindowsDelegateExecuteServer.DelegateExecuteCliArgument, localServerKey.GetValue(null) as string, StringComparison.Ordinal);
            }

            // Reset must restore original Folder values AND remove newly created Directory/Drive/CLSID keys
            var resetResult = service.ResetDefaultFolderHandler();
            Assert.True(resetResult.Success, resetResult.Message);
            Assert.False(service.IsDefaultFolderHandler());
            Assert.False(File.Exists(backupFile));

            using (var folderKey = Registry.CurrentUser.OpenSubKey($@"{testRoot}\Folder\shell\open\command")!)
            {
                Assert.Equal(originalCmd, folderKey.GetValue(null) as string);
                Assert.Equal(originalDelegate, folderKey.GetValue("DelegateExecute") as string);
            }
            using (var dirKey = Registry.CurrentUser.OpenSubKey($@"{testRoot}\Directory\shell\open\command"))
            {
                Assert.Null(dirKey);
            }
            using (var clsidKey = Registry.CurrentUser.OpenSubKey($@"{testRoot}\CLSID\{WindowsDelegateExecuteServer.ClsidString}"))
            {
                Assert.Null(clsidKey);
            }

            // Home / This PC CLSIDs open MExplorer Home; other virtual CLSIDs forward to explorer.exe
            Assert.True(WindowsDefaultAppService.IsHomeShellTarget("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"));
            Assert.True(WindowsDefaultAppService.IsHomeShellTarget("::{F874310E-B6B7-47DC-BC84-B9E6B38F5903}"));
            Assert.False(WindowsDefaultAppService.IsVirtualShellTarget("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"));
            Assert.True(WindowsDefaultAppService.IsVirtualShellTarget("::{26EE0668-A00A-44D7-9371-BEB064C98683}"));
            Assert.True(WindowsDefaultAppService.IsVirtualShellTarget("shell:ControlPanelFolder"));
            Assert.True(WindowsDefaultAppService.IsVirtualShellTarget("search-ms:query=test"));
            Assert.False(WindowsDefaultAppService.IsVirtualShellTarget(@"C:\Users\Demo"));

            // CLI /select,<path> parsing + single-instance payload round-trip
            var sampleFile = Path.Combine(tempDir, "select-target.txt");
            File.WriteAllText(sampleFile, "ok");
            var parsedSelect = App.ParseLaunchTarget([$"/select,\"{sampleFile}\""]);
            Assert.Equal(Path.GetFullPath(sampleFile), parsedSelect.Path);
            Assert.True(parsedSelect.RevealInParent);

            var parsedDir = App.ParseLaunchTarget([tempDir]);
            Assert.Equal(Path.GetFullPath(tempDir), parsedDir.Path);
            Assert.False(parsedDir.RevealInParent);

            var wire = WindowsSingleInstanceBridge.SerializeArgs(["/select," + sampleFile]);
            var unpacked = WindowsSingleInstanceBridge.DeserializeArgs(wire);
            Assert.Equal(["/select," + sampleFile], unpacked);
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(testRoot, throwOnMissingSubKey: false); } catch { }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WindowsDpapiAndArchiveVaultProtectAndUnprotectKeys()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var secret = Encoding.UTF8.GetBytes("SuperSecretArchiveKey-2026!");
        var entropy = Encoding.UTF8.GetBytes("UnitTestEntropy");

        var protectedBytes = WindowsDpapiNative.Protect(secret, entropy);
        Assert.NotEqual(secret, protectedBytes);

        var recovered = WindowsDpapiNative.TryUnprotect(protectedBytes, entropy);
        Assert.Equal(secret, recovered);

        // Tampered ciphertext must fail cleanly
        var tampered = (byte[])protectedBytes.Clone();
        tampered[^1] ^= 0xFF;
        Assert.Null(WindowsDpapiNative.TryUnprotect(tampered, entropy));

        // End-to-end ArchivePasswordKeyFile on Windows uses DPAPI
        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M4_Vault_" + Guid.NewGuid().ToString("N"));
        try
        {
            var key1 = ArchivePasswordKeyFile.Read(tempDir, create: true);
            var key2 = ArchivePasswordKeyFile.Read(tempDir, create: false);
            Assert.NotNull(key1);
            Assert.Equal(32, key1!.Length);
            Assert.Equal(key1, key2);
            Assert.True(File.Exists(Path.Combine(tempDir, "key-v1.dpapi")));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WindowsDiskNativeEnumeratesSystemDriveWithValidMetrics()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var disks = WindowsDiskNative.GetMountedDisks();
        Assert.NotEmpty(disks);

        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var sysDisk = disks.FirstOrDefault(d => string.Equals(d.Path, systemRoot, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(sysDisk);
        Assert.False(string.IsNullOrWhiteSpace(sysDisk!.Format));
        Assert.True(sysDisk.TotalBytes > 0);
        Assert.True(sysDisk.FreeBytes >= 0);
        Assert.False(string.IsNullOrWhiteSpace(sysDisk.Identity));
    }

    [Fact]
    public void WindowsNetworkNativeConvertsSmbAndWebDavUris()
    {
        Assert.Equal(@"\\nas.local\media\photos", WindowsNetworkNative.ConvertUriToWindowsRemoteName("smb://nas.local/media/photos"));
        Assert.Equal(@"\\192.168.1.10\share", WindowsNetworkNative.ConvertUriToWindowsRemoteName(@"\\192.168.1.10\share\"));
        Assert.Equal(@"\\dav.example.com@SSL\DavWWWRoot\files", WindowsNetworkNative.ConvertUriToWindowsRemoteName("https://dav.example.com/files/"));
        Assert.Equal(@"\\dav.example.com@8080\DavWWWRoot\files", WindowsNetworkNative.ConvertUriToWindowsRemoteName("http://dav.example.com:8080/files/"));
    }

    [Fact]
    public async Task WindowsImageAnalysisRunsBuiltInWindowsMediaOcr()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M4_Ocr_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var imgPath = Path.Combine(tempDir, "ocr_sample.png");
            using (var bmp = new SKBitmap(new SKImageInfo(720, 200, SKColorType.Bgra8888, SKAlphaType.Premul)))
            using (var canvas = new SKCanvas(bmp))
            {
                canvas.Clear(SKColors.White);
                using var typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) ?? SKTypeface.Default;
                using var font = new SKFont(typeface, 56);
                using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
                canvas.DrawText("HELLO MEXPLORER 2026", 40, 120, SKTextAlign.Left, font, paint);
                using var image = SKImage.FromBitmap(bmp);
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(imgPath, data.ToArray());
            }

            var service = new WindowsImageAnalysisService();
            var result = await service.AnalyzeImageAsync(imgPath, ct);

            // If at least one OCR language pack is installed on Windows, verify real recognition output.
            if (Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages.Count > 0)
            {
                var combined = string.Join(" ", result.RecognizedTexts.Select(t => t.Text));
                Assert.True(
                    combined.Contains("HELLO", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("MEXPLORER", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("2026", StringComparison.OrdinalIgnoreCase),
                    $"Expected Windows.Media.Ocr to recognize text from sample image, got: '{combined}'");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OptionalComponentsServiceInstallsAndRemovesZipPacks()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M4_Opt_" + Guid.NewGuid().ToString("N"));
        var compRoot = Path.Combine(tempDir, "Components");
        Directory.CreateDirectory(tempDir);
        try
        {
            var service = new OptionalComponentsService(compRoot);
            Assert.False(service.GetStatus(OptionalComponentId.OnnxAiModels).IsInstalled);

            // Create synthetic ONNX pack ZIP and install
            var onnxZip = Path.Combine(tempDir, "onnx.zip");
            using (var zip = ZipFile.Open(onnxZip, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("models/face_embedding.onnx");
                using var s = entry.Open();
                s.Write(Encoding.UTF8.GetBytes("FAKE_ONNX_HEADER"));
            }

            service.InstallFromZipArchive(OptionalComponentId.OnnxAiModels, onnxZip);
            var installed = service.GetStatus(OptionalComponentId.OnnxAiModels);
            Assert.True(installed.IsInstalled);
            Assert.False(installed.IsSystemProvided);
            Assert.True(installed.InstalledBytes > 0);

            service.Remove(OptionalComponentId.OnnxAiModels);
            Assert.False(service.GetStatus(OptionalComponentId.OnnxAiModels).IsInstalled);

            // Create synthetic FFmpeg pack ZIP and install
            var ffmpegZip = Path.Combine(tempDir, "ffmpeg.zip");
            using (var zip = ZipFile.Open(ffmpegZip, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("bin/ffmpeg.exe");
                using var s = entry.Open();
                s.Write(Encoding.UTF8.GetBytes("MZ_STUB"));
            }

            service.InstallFromZipArchive(OptionalComponentId.Ffmpeg, ffmpegZip);
            var ffStatus = service.GetStatus(OptionalComponentId.Ffmpeg);
            Assert.True(ffStatus.IsInstalled);
            Assert.False(ffStatus.IsSystemProvided);
            Assert.EndsWith("ffmpeg.exe", ffStatus.ResolvedPrimaryPath!, StringComparison.OrdinalIgnoreCase);

            service.Remove(OptionalComponentId.Ffmpeg);
            Assert.False(Directory.Exists(service.GetComponentDirectory(OptionalComponentId.Ffmpeg)));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task WindowsUxPolishTerminalIconFolderIconNoFinderAndDriveName()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // 1. Windows Terminal icon & label
        var wtIcon = WindowsShellNative.TryExtractWindowsTerminalIconBase64(64);
        Assert.False(string.IsNullOrWhiteSpace(wtIcon));
        using (var wtBmp = SKBitmap.Decode(Convert.FromBase64String(wtIcon!)))
        {
            Assert.NotNull(wtBmp);
            Assert.True(wtBmp!.Width >= 16 && wtBmp.Height >= 16);
        }

        // 2. Native Windows File Explorer default folder icon
        var folderPng = WindowsShellNative.TryExtractStockFolderIconPng(64);
        Assert.NotNull(folderPng);
        using (var folderBmp = SKBitmap.Decode(folderPng!))
        {
            Assert.NotNull(folderBmp);
            Assert.True(folderBmp!.Width >= 16 && folderBmp.Height >= 16);
        }

        // 3. Windows drive naming style
        Assert.Equal("本地磁盘(C:)", Platforms.Abstractions.PlatformPath.FormatWindowsDriveName(@"C:\", ""));
        Assert.Equal("数据盘(D:)", Platforms.Abstractions.PlatformPath.FormatWindowsDriveName(@"D:\", "数据盘"));

        // 4. OpenWithAppService hides Finder and shows Windows Terminal with icon on Windows
        var tempDb = Path.Combine(Path.GetTempPath(), $"mexplorer_openwith_{Guid.NewGuid():N}.db");
        try
        {
            var factory = new DatabaseConnectionFactory(tempDb);
            Indexing.SqliteSchema.EnsureInitialized(factory);
            using var openWith = new OpenWithAppService(factory);
            var apps = await openWith.GetAllAsync();
            Assert.DoesNotContain(apps, a => Models.BuiltInOpenWithActions.IsRevealInFinder(a.BundleId));
            var terminal = apps.FirstOrDefault(a => Models.BuiltInOpenWithActions.IsOpenInTerminal(a.BundleId));
            Assert.NotNull(terminal);
            Assert.Equal(Models.BuiltInOpenWithActions.WindowsTerminalLabel, terminal!.DisplayLabel);
            Assert.False(string.IsNullOrWhiteSpace(terminal.IconBase64));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public void WindowsSingleFileAutoUpdateResolvesArchValidatesPeAndSwapsAtomically()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // 1. Architecture resolution for single-file .exe URLs
        var x64Url = "https://github.com/thankful/MacExplorer/releases/download/v2.0.36/MExplorer-2.0.36-win-x64.exe";
        var resolvedArm64 = AppUpdateService.ResolveDownloadUri(x64Url, "2.0.36", System.Runtime.InteropServices.Architecture.Arm64);
        Assert.EndsWith("/MExplorer-2.0.36-win-arm64.exe", resolvedArm64.AbsolutePath, StringComparison.Ordinal);
        var resolvedX64 = AppUpdateService.ResolveDownloadUri(x64Url, "2.0.36", System.Runtime.InteropServices.Architecture.X64);
        Assert.EndsWith("/MExplorer-2.0.36-win-x64.exe", resolvedX64.AbsolutePath, StringComparison.Ordinal);

        // 2. PE header validation + atomic swap & relaunch script live execution
        var root = Path.Combine(Path.GetTempPath(), $"MExplorer_UpdateTest_{Guid.NewGuid():N}");
        var tempDir = Path.Combine(root, "temp");
        Directory.CreateDirectory(tempDir);
        try
        {
            var badFile = Path.Combine(root, "bad.exe");
            File.WriteAllText(badFile, "<html>404</html>");
            Assert.False(AppUpdateService.IsWindowsPeExecutable(badFile));

            var currentExe = Path.Combine(root, "MExplorer.cmd");
            var stagedExe = currentExe + ".new";
            var backupExe = currentExe + ".update-backup";
            var markerFile = Path.Combine(root, "relaunched.txt");
            var scriptPath = Path.Combine(root, "updater.ps1");
            var logPath = Path.Combine(root, "updater.log");

            // Check real PE header on cmd.exe
            var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            Assert.True(AppUpdateService.IsWindowsPeExecutable(cmdExe));

            // Use a lightweight .cmd target so Start-Process cleanly writes a marker proving relaunch succeeded.
            File.WriteAllText(currentExe, "@echo off\r\necho OLD\r\n");
            File.WriteAllText(stagedExe, $"@echo off\r\necho UPDATED>\"{markerFile}\"\r\n");

            var script = AppUpdateService.BuildWindowsSingleFileUpdateScript(
                parentPid: 999999,
                currentExe: currentExe,
                stagedExe: stagedExe,
                backupExe: backupExe,
                tempDir: tempDir,
                logPath: logPath);
            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            using var proc = System.Diagnostics.Process.Start(psi);
            Assert.NotNull(proc);
            Assert.True(proc!.WaitForExit(15000));
            Assert.Equal(0, proc.ExitCode);

            // Wait briefly for relaunched cmd to write marker
            for (var i = 0; i < 20 && !File.Exists(markerFile); i++)
                Thread.Sleep(100);

            Assert.True(File.Exists(markerFile), "Updated executable should have been relaunched.");
            Assert.Contains("UPDATED", File.ReadAllText(markerFile));
            Assert.Contains("UPDATED", File.ReadAllText(currentExe));
            Assert.False(File.Exists(stagedExe));
            Assert.False(File.Exists(backupExe));
            Assert.False(Directory.Exists(tempDir));
            Assert.False(File.Exists(scriptPath));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WindowsDisablesAiAnalysisHidesAiSidebarAndUsesThisPcWording()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Assert.False(ViewModels.AiViewModel.IsSupportedOnCurrentPlatform);

        var settings = new InMemorySettingsService();
        settings.Set("ai_analysis_enabled", true);
        settings.Set("sidebar_show_ai_people", true);
        settings.Set("sidebar_show_ai_categories", true);
        settings.Set("sidebar_show_ai_locations", true);
        settings.Set("sidebar_show_ai_dates", true);
        settings.Set("sidebar_show_ai_text_search", true);

        var ai = new ViewModels.AiViewModel(settingsService: settings);
        Assert.False(ai.IsAiAnalysisEnabled);
        ai.IsAiAnalysisEnabled = true;
        Assert.False(ai.IsAiAnalysisEnabled);

        Assert.Equal("此电脑", LocalizationCatalog.Get("ui.662.windows", LocalizationCatalog.GetPack(AppLanguage.ChineseSimplified)));
        Assert.Equal("本機", LocalizationCatalog.Get("ui.662.windows", LocalizationCatalog.GetPack("zh-Hant")));
        Assert.Equal("This PC", LocalizationCatalog.Get("ui.662.windows", LocalizationCatalog.GetPack(AppLanguage.English)));
        Assert.Equal("Ce PC", LocalizationCatalog.Get("ui.662.windows", LocalizationCatalog.GetPack("fr")));
    }

    [Fact]
    public void WindowsVolumeMonitorSeparatesLocalFixedDisksFromExternalMounts()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Assert.True(WindowsDiskNative.IsExternalBusType(4));  // FireWire
        Assert.True(WindowsDiskNative.IsExternalBusType(7));  // USB
        Assert.True(WindowsDiskNative.IsExternalBusType(12)); // SD
        Assert.True(WindowsDiskNative.IsExternalBusType(13)); // MMC
        Assert.False(WindowsDiskNative.IsExternalBusType(1)); // SCSI
        Assert.False(WindowsDiskNative.IsExternalBusType(3)); // ATA
        Assert.False(WindowsDiskNative.IsExternalBusType(8)); // RAID
        Assert.False(WindowsDiskNative.IsExternalBusType(11)); // SATA
        Assert.False(WindowsDiskNative.IsExternalBusType(17)); // NVMe

        using var monitor = new WindowsVolumeMonitorService();
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var locals = monitor.LocalVolumes;
        var externals = monitor.ExternalVolumes;

        Assert.DoesNotContain(locals, v => string.Equals(v.Path, systemRoot, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(externals, v => string.Equals(v.Path, systemRoot, StringComparison.OrdinalIgnoreCase));
        Assert.All(locals, v =>
        {
            Assert.False(v.IsExternal);
            Assert.False(v.IsNetwork);
            Assert.False(v.IsRemovable);
            Assert.DoesNotContain(externals, ext => string.Equals(ext.Path, v.Path, StringComparison.OrdinalIgnoreCase));
        });

        var expectedLocalFixed = DriveInfo.GetDrives()
            .Where(d => d.IsReady
                && d.DriveType is DriveType.Fixed or DriveType.Ram
                && !string.Equals(d.RootDirectory.FullName, systemRoot, StringComparison.OrdinalIgnoreCase)
                && !WindowsDiskNative.IsExternalDrive(d))
            .Select(d => d.RootDirectory.FullName)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.Equal(expectedLocalFixed, locals.Select(v => v.Path).ToArray());
    }
}
#endif
