using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Platforms.Shared;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Tests;
using Xunit;

namespace MacExplorer.UnitTests;

[Trait("Kind", "Unit")]
[Trait("Area", "Platform")]
public sealed class WindowsMilestone2Tests
{
    [Fact]
    public void EmbeddedPinyinInitialsMatchesExpectedChineseAndMixedNames()
    {
        var pinyin = new EmbeddedPinyinInitials();

        Assert.Equal("CSWD2026", pinyin.GetInitials("测试文档2026"));
        Assert.Equal("GZBG.PDF", pinyin.GetInitials("工作报告.pdf"));
        Assert.Equal("XMA_JDB", pinyin.GetInitials("项目A_进度表"));
        Assert.Equal("JTYFT", pinyin.GetInitials("简体與繁體"));
        Assert.Equal(string.Empty, pinyin.GetInitials("readme.md"));
        Assert.Equal(string.Empty, pinyin.GetInitials(string.Empty));
    }

    [Fact]
    public void FileIdentitySnapshotReturnsStableVolumeAndIndexOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M2_Id_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var file1 = Path.Combine(tempDir, "a.txt");
            var file2 = Path.Combine(tempDir, "b.txt");
            File.WriteAllText(file1, "hello");
            File.WriteAllText(file2, "world");

            var ct = TestContext.Current.CancellationToken;
            var id1a = FileIdentitySnapshot.Capture(file1, content: false, ct)?.Identity;
            var id1b = FileIdentitySnapshot.Capture(file1, content: false, ct)?.Identity;
            var id2 = FileIdentitySnapshot.Capture(file2, content: false, ct)?.Identity;
            var dirId = FileIdentitySnapshot.Capture(tempDir, content: false, ct)?.Identity;

            Assert.False(string.IsNullOrWhiteSpace(id1a));
            Assert.Equal(id1a, id1b);
            Assert.NotEqual(id1a, id2);
            Assert.False(string.IsNullOrWhiteSpace(dirId));

            var colon = id1a!.IndexOf(':');
            Assert.True(colon > 0, $"Expected volume:index format, got '{id1a}'");
            Assert.True(ulong.TryParse(id1a[..colon], out _), $"Expected numeric volume prefix, got '{id1a}'");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LocalFileCopyHandlesSmallLargeAndSelfSubdirectoryOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M2_Copy_" + Guid.NewGuid().ToString("N"));
        var destDir = Path.Combine(tempDir, "dest");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(destDir);
        try
        {
            // Small file copy
            var smallSrc = Path.Combine(tempDir, "small.bin");
            var smallDst = Path.Combine(destDir, "small.bin");
            File.WriteAllText(smallSrc, "small-payload-测试", Encoding.UTF8);
            LocalFileCopy.Copy(smallSrc, destDir, progress: null, CancellationToken.None);
            Assert.Equal("small-payload-测试", File.ReadAllText(smallDst, Encoding.UTF8));

            // 5 MiB file copy (exercises Win32 CopyFile2 with COPY_FILE_NO_BUFFERING & progress callback)
            var largeSrc = Path.Combine(tempDir, "large.bin");
            var largeDst = Path.Combine(destDir, "large.bin");
            var payload = new byte[5 * 1024 * 1024];
            Random.Shared.NextBytes(payload);
            File.WriteAllBytes(largeSrc, payload);

            double maxPercent = 0;
            var progress = new SyncProgress(p => maxPercent = Math.Max(maxPercent, p.Percentage));
            LocalFileCopy.Copy(largeSrc, destDir, progress, CancellationToken.None);
            Assert.True(File.Exists(largeDst));
            Assert.Equal(payload.Length, new FileInfo(largeDst).Length);
            Assert.True(maxPercent >= 99.9, $"Expected copy progress to reach 100%, got {maxPercent}");
            Assert.Equal(SHA256.HashData(payload), SHA256.HashData(File.ReadAllBytes(largeDst)));

            // Nested folder copy to another directory and same parent directory (exercises directory metadata copy on Windows)
            var nestedSourceRoot = Path.Combine(tempDir, "nested-src", "01法律尽调");
            var reportDir = Path.Combine(nestedSourceRoot, "报告（定稿）");
            var subDirA = Path.Combine(reportDir, "法律意见书");
            var subDirB = Path.Combine(reportDir, "法律尽调报告");
            Directory.CreateDirectory(subDirA);
            Directory.CreateDirectory(subDirB);
            File.WriteAllText(Path.Combine(subDirA, "opinion.txt"), "opinion-content", Encoding.UTF8);
            File.WriteAllText(Path.Combine(subDirB, "report.txt"), "report-content", Encoding.UTF8);
            var expectedDirTime = new DateTime(2025, 6, 15, 8, 30, 0, DateTimeKind.Utc);
            Directory.SetLastWriteTimeUtc(subDirA, expectedDirTime);
            Directory.SetLastWriteTimeUtc(subDirB, expectedDirTime);
            Directory.SetLastWriteTimeUtc(reportDir, expectedDirTime);
            Directory.SetLastWriteTimeUtc(nestedSourceRoot, expectedDirTime);

            var copiedDifferentParent = LocalFileCopy.Copy(nestedSourceRoot, destDir, progress: null, CancellationToken.None);
            Assert.Equal(Path.Combine(destDir, "01法律尽调"), copiedDifferentParent);
            Assert.Equal("opinion-content", File.ReadAllText(Path.Combine(copiedDifferentParent, "报告（定稿）", "法律意见书", "opinion.txt"), Encoding.UTF8));
            Assert.Equal("report-content", File.ReadAllText(Path.Combine(copiedDifferentParent, "报告（定稿）", "法律尽调报告", "report.txt"), Encoding.UTF8));
            Assert.Equal(expectedDirTime, Directory.GetLastWriteTimeUtc(copiedDifferentParent));
            Assert.Equal(expectedDirTime, Directory.GetLastWriteTimeUtc(Path.Combine(copiedDifferentParent, "报告（定稿）", "法律意见书")));

            var sameParent = Path.GetDirectoryName(nestedSourceRoot)!;
            var copiedSameParent = LocalFileCopy.Copy(nestedSourceRoot, sameParent, progress: null, CancellationToken.None);
            Assert.Equal(Path.Combine(sameParent, "01法律尽调 副本"), copiedSameParent);
            Assert.Equal("opinion-content", File.ReadAllText(Path.Combine(copiedSameParent, "报告（定稿）", "法律意见书", "opinion.txt"), Encoding.UTF8));

            // Self-subdirectory copy rejection
            var folderSrc = Path.Combine(tempDir, "parent");
            var nestedDir = Path.Combine(folderSrc, "nested");
            Directory.CreateDirectory(nestedDir);
            Assert.Throws<IOException>(() => LocalFileCopy.Copy(folderSrc, nestedDir, progress: null, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LocalFileMoveRemovesReadOnlySourceFileOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M2_MoveRo_" + Guid.NewGuid().ToString("N"));
        var destDir = Path.Combine(tempDir, "dest");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(destDir);
        try
        {
            var source = Path.Combine(tempDir, "wechat-readonly.zip");
            var destination = Path.Combine(destDir, "wechat-readonly.zip");
            var payload = Encoding.UTF8.GetBytes("archive-payload-测试");
            File.WriteAllBytes(source, payload);
            File.SetAttributes(source, FileAttributes.ReadOnly | FileAttributes.Archive);

            LocalFileMove.Move([source], destDir, progress: null, TestContext.Current.CancellationToken);

            Assert.False(File.Exists(source));
            Assert.True(File.Exists(destination));
            Assert.Equal(payload, File.ReadAllBytes(destination));
        }
        finally
        {
            ForceDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task WindowsPdfConversionGeneratesValidPdfAndGatesUnsupportedFormats()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M2_WinPdf_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prevHook = MacExplorer.Services.Impl.FileConversionService.PlatformPdfToImages;
        try
        {
            var svc = new MacExplorer.Services.Impl.FileConversionService();

            // Unsupported media / legacy rich documents hidden on Windows without native helper.
            var mp4 = Path.Combine(tempDir, "clip.mp4");
            File.WriteAllBytes(mp4, [0, 0, 0, 24]);
            Assert.Empty(svc.GetAvailableFormats(mp4));
            var rtf = Path.Combine(tempDir, "legacy.rtf");
            File.WriteAllText(rtf, "{\\rtf1 hello}");
            Assert.Empty(svc.GetAvailableFormats(rtf));

            // Without PlatformPdfToImages hook, pdf-to-image targets are hidden.
            MacExplorer.Services.Impl.FileConversionService.PlatformPdfToImages = null;
            var pdfPath = Path.Combine(tempDir, "sample.pdf");
            File.WriteAllText(pdfPath, "%PDF-1.4\n");
            Assert.Empty(svc.GetAvailableFormats(pdfPath));

            // With PlatformPdfToImages hook registered, PdfToPng/PdfToJpg are exposed.
            MacExplorer.Services.Impl.FileConversionService.PlatformPdfToImages =
                (_, _, _, _, _, _, _, _) => Task.FromResult(Array.Empty<string>());
            var pdfFormats = svc.GetAvailableFormats(pdfPath);
            Assert.Contains(MacExplorer.Services.FileConversionFormat.PdfToPng, pdfFormats);
            Assert.Contains(MacExplorer.Services.FileConversionFormat.PdfToJpg, pdfFormats);
            Assert.DoesNotContain(MacExplorer.Services.FileConversionFormat.PdfCompress, pdfFormats);

            // Text / Markdown -> PDF works with zero extra dependencies (SkiaSharp).
            var md = Path.Combine(tempDir, "note.md");
            File.WriteAllText(md, "# 中文标题 Title\n\n这是 Windows 轻量化 PDF 测试。\n\n- 列表项一\n- Item two\n", Encoding.UTF8);
            var textOut = Path.Combine(tempDir, "out-text");
            var textRes = await svc.ConvertAsync(
                new MacExplorer.Services.FileConversionRequest(md, MacExplorer.Services.FileConversionFormat.Pdf),
                textOut, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(textRes.OutputPath));
            var textPdfBytes = File.ReadAllBytes(textRes.OutputPath);
            Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(textPdfBytes, 0, Math.Min(5, textPdfBytes.Length)));
            Assert.True(textPdfBytes.Length > 500);

            // Images -> PDF works with zero extra dependencies (SkiaSharp).
            var img1 = Path.Combine(tempDir, "a.png");
            var img2 = Path.Combine(tempDir, "b.png");
            using (var bmp = new SkiaSharp.SKBitmap(64, 48))
            {
                bmp.Erase(SkiaSharp.SKColors.CornflowerBlue);
                using var image = SkiaSharp.SKImage.FromBitmap(bmp);
                using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(img1, data.ToArray());
                File.WriteAllBytes(img2, data.ToArray());
            }
            var imgOut = Path.Combine(tempDir, "out-img");
            var imgRes = await svc.ConvertAsync(
                new MacExplorer.Services.FileConversionRequest(img1, MacExplorer.Services.FileConversionFormat.ImagesToPdf)
                {
                    SourcePaths = [img1, img2]
                },
                imgOut, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(imgRes.OutputPath));
            var imgPdfBytes = File.ReadAllBytes(imgRes.OutputPath);
            Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(imgPdfBytes, 0, Math.Min(5, imgPdfBytes.Length)));
            Assert.True(imgPdfBytes.Length > 500);
        }
        finally
        {
            MacExplorer.Services.Impl.FileConversionService.PlatformPdfToImages = prevHook;
            ForceDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task GitServicesWorkWithWindowsGitAndChinesePaths()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var version = await GitStatusService.CheckAvailabilityAsync();
        Assert.False(string.IsNullOrWhiteSpace(version));

        Assert.True(GitStatusService.IsInsideGitDir(@"C:\repo\.git\HEAD"));
        Assert.True(GitStatusService.IsInsideGitDir(@"C:\repo\.git"));
        Assert.False(GitStatusService.IsInsideGitDir(@"C:\repo\src\file.cs"));

        var gitExe = GitStatusService.ResolveSystemGit();
        Assert.False(string.IsNullOrWhiteSpace(gitExe));

        var repoDir = Path.Combine(Path.GetTempPath(), "MExplorer_M2_Git_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repoDir);
        try
        {
            RunGit(gitExe!, repoDir, "init");
            RunGit(gitExe!, repoDir, "config", "user.name", "Test User");
            RunGit(gitExe!, repoDir, "config", "user.email", "test@example.com");

            var trackedFile = Path.Combine(repoDir, "测试文件.txt");
            File.WriteAllText(trackedFile, "line1\n", Encoding.UTF8);
            RunGit(gitExe!, repoDir, "add", ".");
            RunGit(gitExe!, repoDir, "commit", "-m", "初始提交");

            // Modify tracked file and create an untracked Chinese file
            File.WriteAllText(trackedFile, "line1\nline2-已修改\n", Encoding.UTF8);
            var untrackedFile = Path.Combine(repoDir, "新建说明.md");
            File.WriteAllText(untrackedFile, "# 标题\n内容\n", Encoding.UTF8);

            using var statusService = new GitStatusService();
            var status = await statusService.GetRepoStatusAsync(repoDir);
            Assert.NotNull(status);
            Assert.Equal(GitFileStatus.Modified, status!.FileStatuses["测试文件.txt"]);
            Assert.Equal(GitFileStatus.Untracked, status.FileStatuses["新建说明.md"]);

            var ct = TestContext.Current.CancellationToken;
            var context = await statusService.GetContextAsync([trackedFile], ct);
            Assert.NotNull(context);
            Assert.Contains("测试文件.txt", context!.Paths);

            var diff = await statusService.GetDiffAsync(trackedFile, staged: false, ct);
            Assert.Contains("+line2-已修改", diff);

            var workspace = new GitWorkspaceService(new InMemorySettingsService(), statusService);
            await workspace.AddRepositoriesAsync([repoDir], ct);
            var summary = await workspace.GetRepositoryAsync(repoDir, ct);
            Assert.NotNull(summary);
            Assert.True(summary!.HasChanges);

            var untrackedDiff = await workspace.GetDiffAsync(repoDir, "新建说明.md", staged: false, ct);
            Assert.Contains("+# 标题", untrackedDiff);
        }
        finally
        {
            ForceDeleteDirectory(repoDir);
        }
    }

    [Fact]
    public async Task HomeScriptRunnerCreatesWindowsPowerShellAndCmdLaunchFiles()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "MExplorer_M2_Script_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var psScript = Path.Combine(tempDir, "hello.ps1");
            File.WriteAllText(psScript, "Write-Host 'hi'");
            Assert.True(HomeScriptCommand.IsScript(psScript));
            Assert.True(HomeScriptCommand.IsScript(Path.Combine(tempDir, "run.bat")));
            Assert.True(HomeScriptCommand.IsScript(Path.Combine(tempDir, "run.cmd")));

            var psCmd = HomeScriptCommand.Create(psScript);
            Assert.Equal("powershell", psCmd.Shell);

            var ct = TestContext.Current.CancellationToken;
            var launchPs = await HomeScriptRunner.CreateCommandFileAsync(psScript, psCmd, tempDir);
            Assert.EndsWith(".ps1", launchPs, StringComparison.OrdinalIgnoreCase);
            var psContent = await File.ReadAllTextAsync(launchPs, ct);
            Assert.Contains("$env:SCRIPT", psContent);
            Assert.Contains("Set-Location", psContent);

            var batCmd = new HomeScriptCommand("id2", "运行批处理", "echo %SCRIPT%", "cmd", tempDir);
            var launchBat = await HomeScriptRunner.CreateCommandFileAsync(psScript, batCmd, tempDir);
            Assert.EndsWith(".cmd", launchBat, StringComparison.OrdinalIgnoreCase);
            var batContent = await File.ReadAllTextAsync(launchBat, ct);
            Assert.Contains("chcp 65001", batContent);
            Assert.Contains("set \"SCRIPT=", batContent);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void IssueReportServiceRedactsWindowsPathsAndSecrets()
    {
        var raw = @"Failed opening C:\Users\alice\Documents\secret.docx and D:\PrivateProj\budget.xlsx with Bearer abcdef123456";
        var sanitized = IssueReportService.Sanitize(raw, redactNames: true, userName: "alice", homeDirectory: @"C:\Users\alice");

        Assert.DoesNotContain("alice", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret.docx", sanitized);
        Assert.DoesNotContain("PrivateProj", sanitized);
        Assert.DoesNotContain("budget.xlsx", sanitized);
        Assert.DoesNotContain("abcdef123456", sanitized);
        Assert.Contains("Bearer <redacted>", sanitized);
        Assert.Contains("<drive>\\<redacted>", sanitized);
    }

    private static void RunGit(string gitExe, string workingDir, params string[] args)
    {
        var psi = new ProcessStartInfo(gitExe)
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git");
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}");
    }

    private static void ForceDeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
        }
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    private sealed class SyncProgress(Action<FileOperationProgress> report) : IProgress<FileOperationProgress>
    {
        public void Report(FileOperationProgress value) => report(value);
    }
}
