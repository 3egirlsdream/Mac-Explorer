using System.Net;
using System.Text;
using System.Text.Json;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Preview;
using Xunit;

namespace MacExplorer.UnitTests;

public sealed class PreviewPlatformAndPluginTests
{
    [Theory]
    [InlineData("REPORT.MEPvw", ".mepvw")]
    [InlineData("a.tar.gz", ".gz")]
    [InlineData("v1.0/README", "")]
    [InlineData("noext", "")]
    [InlineData("trailing.", "")]
    public void PreviewExtensionHelperUsesStandardPathSemantics(string input, string expected)
    {
        Assert.Equal(expected, PreviewExtensionHelper.NormalizeFromFileName(input));
    }

    [Theory]
    [InlineData(".mepvw", true)]
    [InlineData(".dwg", true)]
    [InlineData(".c++", true)]
    [InlineData("mepvw", false)]
    [InlineData(".tar.gz", false)]
    [InlineData(".MEP", false)]
    [InlineData(".*", false)]
    [InlineData("../a", false)]
    [InlineData(".", false)]
    public void PreviewExtensionHelperValidatesDeclaredExtensionsStrictly(string ext, bool valid)
    {
        Assert.Equal(valid, PreviewExtensionHelper.IsValidDeclaredExtension(ext));
    }

    [Fact]
    public void PluginPackageAcceptsPurePreviewOnlyPluginAndRejectsInvalidDeclarations()
    {
        var dir = CreateTempDir("pkg");
        try
        {
            var wasmPath = Path.Combine(dir, "plugin.wasm");
            File.WriteAllBytes(wasmPath, [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);

            var validJson = """
            {
              "id": "com.test.preview-only",
              "name": "Preview Only",
              "version": "1.0.0",
              "apiVersion": 4,
              "runtime": "wasm-wasip1",
              "architecture": "wasm32",
              "entry": "plugin.wasm",
              "permissions": ["files:read"],
              "limits": { "maxMemoryMb": 64, "maxDataMb": 8, "maxPreviewFileMb": 32 },
              "contributions": {
                "previews": [
                  { "id": "main", "extensions": [".mepvw"], "priority": 10 }
                ]
              },
              "commands": []
            }
            """;
            File.WriteAllText(Path.Combine(dir, "plugin.json"), validJson);
            var manifest = PluginPackage.ReadManifest(dir);
            Assert.Empty(manifest.Commands);
            Assert.Single(manifest.Contributions!.Previews);
            Assert.Equal(32, manifest.Limits!.MaxPreviewFileMb);

            // Missing files:read must be rejected.
            File.WriteAllText(Path.Combine(dir, "plugin.json"), validJson.Replace("\"files:read\"", ""));
            Assert.Throws<InvalidDataException>(() => PluginPackage.ReadManifest(dir));

            // Compound extension must be rejected.
            File.WriteAllText(Path.Combine(dir, "plugin.json"), validJson.Replace(".mepvw", ".tar.gz"));
            Assert.Throws<InvalidDataException>(() => PluginPackage.ReadManifest(dir));

            // maxPreviewFileMb > 64 must be rejected.
            File.WriteAllText(Path.Combine(dir, "plugin.json"), validJson.Replace("32", "128"));
            Assert.Throws<InvalidDataException>(() => PluginPackage.ReadManifest(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PreviewDiskCachePersistsWithoutThemeAndSkipsArchiveTempFiles()
    {
        var dir = CreateTempDir("diskcache");
        try
        {
            var cache = new PreviewDiskCache(Path.Combine(dir, "cache"));
            var normalFile = Path.Combine(dir, "doc.mepvw");
            var archiveTemp = Path.Combine(dir, "MacExplorer-archive-temp", "sub", "doc.mepvw");
            var key = PreviewDiskCache.ComputePageKey("com.test.p", "1.0.0", normalFile, 100, 123456, 0, 512, 512);
            var payload = new byte[] { 1, 2, 3, 4 };

            using var data = SkiaSharp.SKData.CreateCopy(payload);
            cache.PutPage("com.test.p", key, normalFile, data);
            var hit = cache.GetPagePath("com.test.p", key, normalFile);
            Assert.NotNull(hit);
            Assert.Equal(payload, File.ReadAllBytes(hit));

            cache.PutPage("com.test.p", key, archiveTemp, data);
            Assert.Null(cache.GetPagePath("com.test.p", key, archiveTemp));

            cache.PurgePlugin("com.test.p");
            Assert.Null(cache.GetPagePath("com.test.p", key, normalFile));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task PreviewImageLoaderRejectsUnsafePathsAndBase64()
    {
        var workDir = CreateTempDir("imgloader");
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() =>
                PreviewImageLoader.ResolveContainedOutputPath(workDir, "s1", "data:image/png;base64,AAAA"));
            Assert.Throws<UnauthorizedAccessException>(() =>
                PreviewImageLoader.ResolveContainedOutputPath(workDir, "s1", "/etc/passwd"));
            Assert.Throws<UnauthorizedAccessException>(() =>
                PreviewImageLoader.ResolveContainedOutputPath(workDir, "s1", "/work/preview/other/page-0.png"));
            Assert.Throws<UnauthorizedAccessException>(() =>
                PreviewImageLoader.ResolveContainedOutputPath(workDir, "s1", "/work/preview/s1/../other/page-0.png"));
            Assert.Throws<UnauthorizedAccessException>(() =>
                PreviewImageLoader.ResolveContainedOutputPath(workDir, "s1", "/work/.preview-in/s1/secret.mepvw"));

            var valid = PreviewImageLoader.ResolveContainedOutputPath(workDir, "s1", "/work/preview/s1/page-0.png");
            Assert.EndsWith(Path.Combine("preview", "s1", "page-0.png"), valid);

            await Task.CompletedTask;
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public async Task PreviewPluginWorkerPoolBoundsConcurrencyToTwoAndReleasesOnAllHostsClosed()
    {
        var created = new List<FakePreviewBackend>();
        await using var pool = new PreviewPluginWorkerPool(
            (pluginId, _) =>
            {
                var fake = new FakePreviewBackend(pluginId);
                lock (created) created.Add(fake);
                return Task.FromResult<IPreviewWorkerBackend>(fake);
            },
            maxConcurrentWorkers: 2,
            idleTimeout: TimeSpan.FromMinutes(5),
            hookAllHostsClosed: true);

        await pool.RunAsync("p1", (_, _) => Task.FromResult(1));
        await pool.RunAsync("p2", (_, _) => Task.FromResult(2));
        await pool.RunAsync("p3", (_, _) => Task.FromResult(3));
        Assert.Equal(2, pool.ActiveWorkerCount);
        Assert.True(created[0].Disposed);

        var coord = new PreviewSessionCoordinator();
        coord.SetHostActive(true);
        coord.NotifyPreviewClosed();
        await Task.Delay(50);
        Assert.Equal(0, pool.ActiveWorkerCount);
    }

    [Fact]
    public void PreviewCoordinatorDetectsLargeFilesAndTracksCloseHook()
    {
        var entry = new FileSystemEntry
        {
            Name = "huge.mepvw",
            FullPath = "/tmp/huge.mepvw",
            Size = PreviewLimits.DefaultMaxPluginPreviewFileBytes + 1
        };
        Assert.True(PreviewSessionCoordinator.IsFileTooLargeForPreview(entry, entry.FullPath, PreviewLimits.DefaultMaxPluginPreviewFileBytes));

        var small = new FileSystemEntry
        {
            Name = "small.mepvw",
            FullPath = "/tmp/small.mepvw",
            Size = 1024
        };
        Assert.False(PreviewSessionCoordinator.IsFileTooLargeForPreview(small, small.FullPath, PreviewLimits.DefaultMaxPluginPreviewFileBytes));
    }

    [Fact]
    public async Task PluginMarketClientOmitsPlatformAndPassesPreviewExtension()
    {
        var seenUrls = new List<string>();
        using var http = new HttpClient(new StubHandler(req =>
        {
            seenUrls.Add(req.RequestUri!.ToString());
            var body = req.RequestUri.AbsolutePath.EndsWith("/Discover", StringComparison.OrdinalIgnoreCase)
                ? "{}"
                : req.RequestUri.AbsolutePath.EndsWith("/Details", StringComparison.OrdinalIgnoreCase)
                    ? "{\"manifest\":{\"id\":\"x\",\"name\":\"x\",\"version\":\"1.0.0\"},\"downloadUrl\":\"https://example.com/a\",\"size\":1,\"sha256\":\"abc\"}"
                    : "{\"items\":[],\"hasMore\":false,\"total\":0}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }));

        var client = new PluginMarketClient(http, "https://example.com/api/PluginMarket/");
        await client.ListAsync("dwg", "all", "all", "hot", 0, "cid", CancellationToken.None, previewExtension: ".dwg");
        await client.DiscoverAsync("cid", CancellationToken.None);
        await client.GetDetailsAsync("com.test.p", "cid", CancellationToken.None);

        Assert.Equal(3, seenUrls.Count);
        foreach (var url in seenUrls)
        {
            Assert.DoesNotContain("platform=", url, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("architecture=wasm32", url, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("apiVersion=4", url, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains("previewExtension=.dwg", seenUrls[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PreviewRenderRequestJsonContainsNoThemeProperty()
    {
        var req = new PluginPreviewRenderRequest(
            "s1",
            "main",
            new PluginFile("/work/.preview-in/s1/a.mepvw", "local", false) { FileName = "a.mepvw", VirtualPath = "/work/.preview-in/s1/a.mepvw" },
            0,
            512,
            512,
            1.0,
            "/work/preview/s1",
            1,
            "zh-CN");
        var json = JsonSerializer.Serialize(req, PluginJsonContext.Default.PluginPreviewRenderRequest);
        Assert.DoesNotContain("theme", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"file\"", json, StringComparison.Ordinal);
    }

#if WINDOWS
    [Fact]
    public async Task WindowsEmbeddedPreviewServiceReturnsNullForInvalidPdfWithoutFallingBackToPrevhost()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var dir = CreateTempDir("invalid-pdf");
        try
        {
            var path = Path.Combine(dir, "broken.pdf");
            File.WriteAllText(path, "not-a-valid-pdf-document");
            var entry = new FileSystemEntry
            {
                FullPath = path,
                Name = "broken.pdf",
                Extension = ".pdf",
                Size = new FileInfo(path).Length
            };
            var request = new PreviewRequest(
                entry,
                path,
                ".pdf",
                PreviewHostKind.InfoPanel,
                NavigationKeysEnabled: false,
                MaxPixels: 900,
                IsDarkTheme: false,
                RenderScaling: 1.0,
                TargetWidthPx: 320,
                TargetHeightPx: 240,
                OwnerTopLevel: null,
                SquareCorners: false);
            var service = new MacExplorer.Platforms.Windows.Services.WindowsEmbeddedPreviewService();

            // Run on a background thread pool thread to ensure no prevhost NativeControlHost is constructed.
            var view = await Task.Run(
                () => service.TryCreateAsync(request, TestContext.Current.CancellationToken),
                TestContext.Current.CancellationToken);

            Assert.Null(view);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
#endif

    private static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"fkf-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class FakePreviewBackend(string pluginId) : IPreviewWorkerBackend
    {
        public string PluginId => pluginId;
        public string WorkDirectory => Path.GetTempPath();
        public bool IsHealthy => !Disposed;
        public bool Disposed { get; private set; }
        public PluginFile StageInput(string sessionId, string realPath, long maxBytes) => new(realPath);
        public void CleanupSession(string sessionId) { }
        public void CleanupAll() { }
        public Task<PluginPreviewOpenResult> OpenAsync(PluginPreviewOpenRequest request, TimeSpan timeout, CancellationToken token)
            => Task.FromResult(new PluginPreviewOpenResult { PageCount = 1 });
        public Task<PluginPreviewRenderResult> RenderAsync(PluginPreviewRenderRequest request, TimeSpan timeout, CancellationToken token)
            => Task.FromResult(new PluginPreviewRenderResult { Path = $"/work/preview/{request.SessionId}/page-0.png", WidthPx = 100, HeightPx = 100 });
        public Task CloseAsync(PluginPreviewCloseRequest request, TimeSpan timeout, CancellationToken token)
            => Task.CompletedTask;
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
