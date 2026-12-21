using System.Text;
using System.Text.Json;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Plugins.Capabilities;
using SkiaSharp;
using Xunit;

namespace MacExplorer.Tests;

public sealed class WindowsPluginCompatibilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "macexplorer-wincompat-tests-" + Guid.NewGuid().ToString("N"));
    private CancellationToken Token => TestContext.Current.CancellationToken;

    public WindowsPluginCompatibilityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void PathOperationsHandlesDriveRootsUncAndSandboxVirtualPaths()
    {
        // Simulated Windows host path rules (safe to run on macOS)
        var driveInfo = PluginPathOperations.InfoCore(@"D:\", isWindows: true);
        Assert.Equal(@"D:\", driveInfo.Normalized);
        Assert.Equal(@"D:\", driveInfo.Root);
        Assert.True(driveInfo.IsRoot);
        Assert.True(driveInfo.IsAbsolute);
        Assert.Equal(@"\", driveInfo.Separator);
        Assert.True(driveInfo.CaseInsensitive);
        Assert.Equal("windows", driveInfo.Platform);

        var repoInfo = PluginPathOperations.InfoCore(@"C:/Projects/MyRepo/", isWindows: true);
        Assert.Equal(@"C:\Projects\MyRepo", repoInfo.Normalized);
        Assert.Equal("MyRepo", repoInfo.FileName);
        Assert.Equal(@"C:\Projects", repoInfo.Directory);
        Assert.Equal(@"C:\", repoInfo.Root);
        Assert.False(repoInfo.IsRoot);

        Assert.Equal(@"D:\svn\.svn", PluginPathOperations.JoinCore(@"D:\", ["svn", ".svn"], isWindows: true));
        Assert.Equal(@"C:\Projects\MyRepo\.svn", PluginPathOperations.JoinCore(@"C:\Projects/MyRepo/", [".svn"], isWindows: true));
        Assert.Equal(@"\\server\share\repo\.svn", PluginPathOperations.JoinCore(@"\\server\share\repo\", [".svn"], isWindows: true));

        var relRoot = PluginPathOperations.RelativeCore(@"D:\", @"d:\repo\src\main.rs", isWindows: true);
        Assert.True(relRoot.IsWithinRoot);
        Assert.Equal("repo/src/main.rs", relRoot.RelativePath);

        var relChild = PluginPathOperations.RelativeCore(@"C:\Projects\MyRepo\", @"c:/projects/myrepo/src/lib.rs", isWindows: true);
        Assert.True(relChild.IsWithinRoot);
        Assert.Equal("src/lib.rs", relChild.RelativePath);

        var relSame = PluginPathOperations.RelativeCore(@"C:\Projects\MyRepo", @"c:\projects\myrepo\", isWindows: true);
        Assert.True(relSame.IsWithinRoot);
        Assert.Equal("", relSame.RelativePath);

        var relOutside = PluginPathOperations.RelativeCore(@"C:\RepoA", @"D:\RepoB\a.txt", isWindows: true);
        Assert.False(relOutside.IsWithinRoot);

        Assert.True(PluginPathOperations.EqualsCore(@"C:\Repo\", @"c:/repo", isWindows: true));
        Assert.False(PluginPathOperations.EqualsCore(@"C:\RepoA", @"C:\RepoB", isWindows: true));

        // Sandbox virtual paths stay strictly POSIX '/' even when isWindows is true
        Assert.Equal("/work/out/card.png", PluginPathOperations.JoinCore("/work", ["out", "card.png"], isWindows: true));
        Assert.Equal("/in/0/photo.jpg", PluginPathOperations.JoinCore("/in/0", ["photo.jpg"], isWindows: true));
        var vRel = PluginPathOperations.RelativeCore("/in/0", "/in/0/sub/file.txt", isWindows: true);
        Assert.True(vRel.IsWithinRoot);
        Assert.Equal("sub/file.txt", vRel.RelativePath);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task HostApiDispatcherExposesPathRpcsWithoutExtraPermissions()
    {
        var work = Path.Combine(_root, "work");
        var data = Path.Combine(_root, "data");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(data);

        var manifest = new PluginManifest
        {
            Id = "test.zero-perm",
            Name = "Zero Perm",
            Version = "1.0.0",
            ApiVersion = 3,
            Runtime = "wasm-wasip1",
            Architecture = "wasm32",
            Entry = "p.wasm",
            Permissions = []
        };
        var storage = new PluginStorageService(Path.Combine(_root, "kv.db"));
        var dispatcher = new PluginHostApiDispatcher(manifest, work, data, [], storage);

        var infoResp = await dispatcher.HandleAsync(
            new HostCallRequest("path.info", JsonDocument.Parse("""{"path":"/work/sub/file.txt"}""").RootElement), Token);
        Assert.True(infoResp.Ok);
        Assert.Equal("file.txt", infoResp.Result!.Value.GetProperty("fileName").GetString());
        Assert.Equal("/work/sub", infoResp.Result!.Value.GetProperty("directory").GetString());

        var joinResp = await dispatcher.HandleAsync(
            new HostCallRequest("path.join", JsonDocument.Parse("""{"base":"/work","parts":["a","b.png"]}""").RootElement), Token);
        Assert.True(joinResp.Ok);
        Assert.Equal("/work/a/b.png", joinResp.Result!.Value.GetProperty("path").GetString());

        var relResp = await dispatcher.HandleAsync(
            new HostCallRequest("path.relative", JsonDocument.Parse("""{"root":"/in/0","path":"/in/0/src/main.rs"}""").RootElement), Token);
        Assert.True(relResp.Ok);
        Assert.True(relResp.Result!.Value.GetProperty("isWithinRoot").GetBoolean());
        Assert.Equal("src/main.rs", relResp.Result!.Value.GetProperty("relativePath").GetString());

        var eqResp = await dispatcher.HandleAsync(
            new HostCallRequest("path.equals", JsonDocument.Parse("""{"left":"/work/","right":"/work"}""").RootElement), Token);
        Assert.True(eqResp.Ok);
        Assert.True(eqResp.Result!.Value.GetProperty("equal").GetBoolean());
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void ProcessCapabilityExpandsBothSlashesAndFallsBackOnInvalidUtf8()
    {
        var fakeHome = Path.Combine(_root, "home");
        Assert.Equal(Path.Combine(fakeHome, ".dotnet", "dotnet"), PluginProcessCapability.ExpandHomePrefix("~/.dotnet/dotnet", fakeHome));
        Assert.Equal(Path.Combine(fakeHome, ".dotnet", "dotnet.exe"), PluginProcessCapability.ExpandHomePrefix(@"~\.dotnet\dotnet.exe", fakeHome));
        Assert.Equal(fakeHome, PluginProcessCapability.ExpandHomePrefix("~", fakeHome));

        // Valid UTF-8 stays untouched
        var utf8 = Encoding.UTF8.GetBytes("中文正常输出");
        Assert.Equal("中文正常输出", PluginProcessCapability.DecodeProcessBytes(utf8, _ => "SHOULD_NOT_CALL"));

        // Invalid UTF-8 (GBK bytes for "测试": 0xB2 0xE2 0xCA 0xD4) triggers fallback decoder cleanly
        byte[] gbkSample = [0xB2, 0xE2, 0xCA, 0xD4];
        var decoded = PluginProcessCapability.DecodeProcessBytes(gbkSample, bytes => bytes.SequenceEqual(gbkSample) ? "测试" : null);
        Assert.Equal("测试", decoded);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task SkiaImageFallbackReadsSizeConvertsFormatsAndRejectsHeicWithoutHelper()
    {
        var srcPng = Path.Combine(_root, "source.png");
        using (var bmp = new SKBitmap(320, 180))
        {
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(new SKColor(40, 120, 220, 255));
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            await using var fs = File.Create(srcPng);
            data.SaveTo(fs);
        }

        // Read size via Skia fallback
        var size = ImageConversionEngine.ReadImageSizeWithSkia(srcPng);
        Assert.Equal(320, size.Width);
        Assert.Equal(180, size.Height);

        // Convert PNG -> scaled WebP via Skia fallback
        var outWebp = Path.Combine(_root, "out.webp");
        var warnings = new List<string>();
        await ImageConversionEngine.ConvertWithSkiaAsync(
            new FileConversionRequest(srcPng, FileConversionFormat.Webp)
            {
                Options = new ConversionOptions { ResizeMode = "max-edge", MaxEdge = 160, Quality = 80, StripMetadata = true }
            },
            outWebp,
            warnings,
            Token);
        Assert.True(File.Exists(outWebp));
        var webpSize = ImageConversionEngine.ReadImageSizeWithSkia(outWebp);
        Assert.Equal(160, webpSize.Width);
        Assert.Equal(90, webpSize.Height);

        // Convert PNG -> JPG via Skia fallback
        var outJpg = Path.Combine(_root, "out.jpg");
        await ImageConversionEngine.ConvertWithSkiaAsync(
            new FileConversionRequest(srcPng, FileConversionFormat.Jpg) { Options = new ConversionOptions { Quality = 85 } },
            outJpg,
            warnings,
            Token);
        Assert.True(File.Exists(outJpg) && new FileInfo(outJpg).Length > 0);

        // Unsupported HEIC throws NotSupportedException with clear message
        var fakeHeic = Path.Combine(_root, "photo.heic");
        await File.WriteAllBytesAsync(fakeHeic, [1, 2, 3], Token);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            ImageConversionEngine.ConvertWithSkiaAsync(
                new FileConversionRequest(fakeHeic, FileConversionFormat.Jpg),
                Path.Combine(_root, "heic.jpg"),
                warnings,
                Token));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void PlatformPathAndPluginRequestsPreserveRootAndPrecomputeRelativeDir()
    {
        var tempSub = Path.Combine(_root, "sub", "dir");
        Directory.CreateDirectory(tempSub);
        Assert.True(PlatformPath.IsSameOrChild(tempSub, _root));
        Assert.Equal("sub/dir", PluginPathOperations.ComputeRelativeDirectory(_root, tempSub));
        Assert.Equal("", PluginPathOperations.ComputeRelativeDirectory(_root, _root));

        var req = new PluginDecorateDirectoryRequest(tempSub, _root, ["a.txt"], "zh-CN")
        {
            RelativeDirectory = PluginPathOperations.ComputeRelativeDirectory(_root, tempSub),
            Platform = PluginPathOperations.CurrentPlatformName()
        };
        var json = JsonSerializer.Serialize(req, PluginJsonContext.Default.PluginDecorateDirectoryRequest);
        Assert.Contains("\"relativeDirectory\":\"sub/dir\"", json);
        Assert.Contains("\"platform\":", json);
    }
}
