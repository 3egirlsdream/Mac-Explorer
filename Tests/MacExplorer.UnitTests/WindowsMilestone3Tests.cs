#if WINDOWS
using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Platforms.Windows.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using SkiaSharp;
using Xunit;

namespace MacExplorer.UnitTests;

[Trait("Kind", "Unit")]
[Trait("Area", "Platform")]
public sealed class WindowsMilestone3Tests
{
    [Fact]
    public async Task WindowsClipboardRoundTripsFilesCutCopyImageAndText()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M3_Clip_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var f1 = Path.Combine(tempDir, "文档一.txt");
            var f2 = Path.Combine(tempDir, "report.pdf");
            File.WriteAllText(f1, "a");
            File.WriteAllText(f2, "b");

            var fileService = new WindowsFileService();
            var clipboard = new WindowsClipboardService(fileService);

            // 1. Copy files -> CF_HDROP + DROPEFFECT_COPY
            clipboard.CopyFiles([f1, f2]);
            Assert.True(clipboard.HasClipboardFiles);
            Assert.Equal(ClipboardPasteKind.InAppFiles, clipboard.GetPasteKind());
            Assert.True(WindowsClipboardNative.HasFiles());
            Assert.True(WindowsClipboardNative.TryReadFiles(out var copiedPaths, out var copiedCut));
            Assert.False(copiedCut);
            Assert.Equal(2, copiedPaths.Length);
            Assert.Contains(f1, copiedPaths, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(f2, copiedPaths, StringComparer.OrdinalIgnoreCase);

            // 2. Cut files -> CF_HDROP + DROPEFFECT_MOVE & external adoption by another instance
            clipboard.CutFiles([f1]);
            Assert.True(WindowsClipboardNative.TryReadFiles(out var cutPaths, out var isCut));
            Assert.True(isCut);
            Assert.Single(cutPaths);

            var secondInstance = new WindowsClipboardService(fileService);
            Assert.Equal(ClipboardPasteKind.ExternalFiles, secondInstance.GetPasteKind());
            Assert.True(secondInstance.TryAdoptExternalFiles());
            var adopted = secondInstance.GetClipboardEntry();
            Assert.NotNull(adopted);
            Assert.Equal(ClipboardOperation.Cut, adopted!.Operation);
            Assert.Single(adopted.SourcePaths);

            // 3. Copy & read PNG / DIB image
            var png = CreateTestPng(48, 32, SKColors.CornflowerBlue);
            await clipboard.CopyImageAsync(png);
            Assert.True(WindowsClipboardNative.HasImage());
            var externalImg = secondInstance.ReadExternalImage();
            Assert.NotNull(externalImg);
            Assert.Equal(".png", externalImg!.Extension);
            using (var decoded = SKBitmap.Decode(externalImg.Bytes))
            {
                Assert.NotNull(decoded);
                Assert.Equal(48, decoded!.Width);
                Assert.Equal(32, decoded.Height);
            }

            // 4. Copy text supersedes earlier file clipboard entry
            await clipboard.CopyTextAsync("MExplorer 剪贴板测试");
            Assert.Equal("MExplorer 剪贴板测试", WindowsClipboardNative.TryReadText());
            Assert.False(clipboard.HasClipboardFiles);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task WindowsThumbnailAndShellIconExtractValidPngs()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M3_Thumb_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var imgPath = Path.Combine(tempDir, "sample.png");
            File.WriteAllBytes(imgPath, CreateTestPng(240, 160, SKColors.MediumSeaGreen));

            var thumbService = new WindowsThumbnailService();
            var result = await thumbService.GetThumbnailResultAsync(imgPath, 64, ct);
            Assert.NotNull(result);
            Assert.True(result!.Bytes.Length > 0);
            Assert.True(File.Exists(result.CachePath));

            var crop = await thumbService.GetFaceCropAsync(imgPath, 0.25f, 0.25f, 0.5f, 0.5f, 64, ct);
            Assert.NotNull(crop);
            using (var bmp = SKBitmap.Decode(crop!))
            {
                Assert.NotNull(bmp);
                Assert.True(bmp!.Width <= 64 && bmp.Height <= 64);
            }

            // Real COM IShellItemImageFactory on explorer.exe
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var iconPng = WindowsShellNative.TryExtractThumbnailOrIconPng(explorer, 64, iconOnly: true);
            Assert.NotNull(iconPng);
            using var iconBmp = SKBitmap.Decode(iconPng!);
            Assert.NotNull(iconBmp);
            Assert.True(iconBmp!.Width >= 16 && iconBmp.Height >= 16);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task WindowsMetadataReadsImageDimensionsFromPropertyStore()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M3_Meta_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var imgPath = Path.Combine(tempDir, "photo.png");
            File.WriteAllBytes(imgPath, CreateTestPng(320, 180, SKColors.Coral));

            var metadataService = new WindowsMetadataService();
            var meta = await metadataService.GetMetadataAsync(imgPath);

            Assert.Equal("photo.png", meta.Name);
            Assert.NotNull(meta.ImageInfo);
            Assert.Equal(320, meta.ImageInfo!.PixelWidth);
            Assert.Equal(180, meta.ImageInfo.PixelHeight);
            Assert.False(string.IsNullOrWhiteSpace(meta.Owner));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WindowsShellAssociationsDiscoverTxtApplicationsAndIcons()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var defaultExe = WindowsShellNative.GetDefaultAppExePath(".txt");
        var associated = WindowsShellNative.EnumerateAssociatedApps(".txt");

        Assert.True(!string.IsNullOrWhiteSpace(defaultExe) || associated.Count > 0,
            "Expected Windows to report at least one registered handler for .txt");

        var iconTarget = !string.IsNullOrWhiteSpace(defaultExe) && File.Exists(defaultExe)
            ? defaultExe
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
        var iconBase64 = WindowsShellNative.TryExtractIconBase64(iconTarget, 48);
        Assert.False(string.IsNullOrWhiteSpace(iconBase64));
    }

    [Fact]
    public void WindowsQuickLookProtocolAndOptionalComponentInstallWorks()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var pipeName = WindowsQuickLookService.GetPipeName();
        Assert.StartsWith("QuickLook.App.Pipe.S-", pipeName, StringComparison.Ordinal);
        Assert.Equal(
            "QuickLook.App.PipeMessages.Toggle|C:\\demo\\report.pdf\n",
            WindowsQuickLookService.BuildPipeMessage(WindowsQuickLookService.ToggleCommand, @"C:\demo\report.pdf"));

        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M3_QL_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var svc = new OptionalComponentsService(Path.Combine(tempDir, "Components"));
            Assert.Contains("QuickLook", svc.GetDefaultDownloadUrl(OptionalComponentId.QuickLook), StringComparison.OrdinalIgnoreCase);

            var zipPath = Path.Combine(tempDir, "QuickLook-test.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("QuickLook.exe");
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write("stub");
            }

            svc.InstallFromZipArchive(OptionalComponentId.QuickLook, zipPath);
            var installed = svc.GetStatus(OptionalComponentId.QuickLook);
            Assert.True(installed.IsInstalled);
            Assert.False(installed.IsSystemProvided);
            Assert.EndsWith("QuickLook.exe", installed.ResolvedPrimaryPath!, StringComparison.OrdinalIgnoreCase);

            var qlService = new WindowsQuickLookService(svc);
            Assert.True(qlService.IsAvailable);

            svc.Remove(OptionalComponentId.QuickLook);
            Assert.False(File.Exists(installed.ResolvedPrimaryPath!));

            // Stale download & staging cleanup removes only aged leftovers.
            var componentsDir = svc.ComponentsRoot;
            Directory.CreateDirectory(componentsDir);
            var staleZip = Path.Combine(componentsDir, ".download-QuickLook-stale.zip");
            var freshZip = Path.Combine(componentsDir, ".download-QuickLook-fresh.zip");
            var staleStaging = Path.Combine(componentsDir, "quicklook.staging-old");
            var freshStaging = Path.Combine(componentsDir, "quicklook.staging-new");
            File.WriteAllText(staleZip, "old");
            File.WriteAllText(freshZip, "new");
            Directory.CreateDirectory(staleStaging);
            Directory.CreateDirectory(freshStaging);
            File.SetLastWriteTimeUtc(staleZip, DateTime.UtcNow.AddHours(-2));
            File.SetLastWriteTimeUtc(freshZip, DateTime.UtcNow);
            Directory.SetLastWriteTimeUtc(staleStaging, DateTime.UtcNow.AddHours(-2));
            Directory.SetLastWriteTimeUtc(freshStaging, DateTime.UtcNow);

            var removed = svc.CleanupStaleDownloads(TimeSpan.FromMinutes(10));
            Assert.Equal(2, removed);
            Assert.False(File.Exists(staleZip));
            Assert.True(File.Exists(freshZip));
            Assert.False(Directory.Exists(staleStaging));
            Assert.True(Directory.Exists(freshStaging));

            // Custom user-installed QuickLook folder resolution.
            var customDir = Path.Combine(tempDir, "CustomQuickLook");
            Directory.CreateDirectory(customDir);
            var customExe = Path.Combine(customDir, "QuickLook.exe");
            File.WriteAllText(customExe, "stub");
            var customSvc = new OptionalComponentsService(
                Path.Combine(tempDir, "ComponentsEmpty"),
                customQuickLookPathProvider: () => customDir);
            var customStatus = customSvc.GetStatus(OptionalComponentId.QuickLook);
            Assert.True(customStatus.IsInstalled);
            Assert.True(customStatus.IsSystemProvided);
            Assert.Equal(Path.GetFullPath(customExe), customStatus.ResolvedPrimaryPath);
            // Duplicate-process guard: never spawn another QuickLook.exe if already running or pipe delivered.
            Assert.False(WindowsQuickLookService.ShouldSpawnNewProcess(isAlreadyRunning: true, pipeDelivered: false, customExe));
            Assert.False(WindowsQuickLookService.ShouldSpawnNewProcess(isAlreadyRunning: false, pipeDelivered: true, customExe));
            Assert.False(WindowsQuickLookService.ShouldSpawnNewProcess(isAlreadyRunning: false, pipeDelivered: false, "QuickLook.exe"));
            Assert.True(WindowsQuickLookService.ShouldSpawnNewProcess(isAlreadyRunning: false, pipeDelivered: false, customExe));

            // Calling Remove must never delete the user's own folder.
            customSvc.Remove(OptionalComponentId.QuickLook);
            Assert.True(File.Exists(customExe));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static byte[] CreateTestPng(int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
            canvas.Clear(color);
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
#endif
