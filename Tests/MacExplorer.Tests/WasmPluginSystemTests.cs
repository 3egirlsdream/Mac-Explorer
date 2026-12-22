using System.IO.Compression;
using System.Net;
using System.Text.Json;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Plugins;
using SkiaSharp;
using Xunit;

namespace MacExplorer.Tests;

public sealed class WasmPluginSystemTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "macexplorer-wasm-tests-" + Guid.NewGuid().ToString("N"));
    private CancellationToken Token => TestContext.Current.CancellationToken;
    private static string WatermarkProjectRoot =>
        Environment.GetEnvironmentVariable("MACEXPLORER_WATERMARK_ROOT")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "Projects", "Watermark.Win");
    private static string WatermarkPackagePath =>
        Path.Combine(WatermarkProjectRoot, "Watermark.WasmPlugin", "artifacts", "Watermark.WasmPlugin-2.0.0.mexplug");

    public WasmPluginSystemTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task BuiltInFileConversionRunsInsideWamrWasmSandbox()
    {
        await using var manager = new PluginManager(Path.Combine(_root, "work"));
        await manager.InitializeAsync(Token);

        var builtIn = Assert.Single(manager.Plugins, p => p.Manifest.Id == PluginManager.BuiltInId);
        Assert.Equal(3, builtIn.Manifest.ApiVersion);
        Assert.Equal("wasm-wasip1", builtIn.Manifest.Runtime);
        Assert.Equal("wasm32", builtIn.Manifest.Architecture);
        Assert.True(builtIn.IsBuiltIn);

        var csvPath = Path.Combine(_root, "sample.csv");
        await File.WriteAllTextAsync(csvPath, "name,score\nAlice,95\nBob,88\n", Token);

        var files = new[] { new PluginFile(csvPath) };
        await using var session = await manager.StartAsync(PluginManager.BuiltInId, "to-json", files, Token);
        Assert.True(session.IsWasm);

        var inv = new PluginInvocation("inv-1", "to-json", files, session.WorkDirectory);
        var prep = await session.PrepareAsync(inv, TimeSpan.FromSeconds(15), Token);
        Assert.Null(prep.Configuration);

        var result = await session.ExecuteAsync(inv, TimeSpan.FromSeconds(30), Token);
        var committed = await PluginOutputCommitter.CommitAsync(result.Outputs, files, session.WorkDirectory, Token);
        var jsonFile = Assert.Single(committed);
        Assert.Equal("sample.json", Path.GetFileName(jsonFile));
        var content = await File.ReadAllTextAsync(jsonFile, Token);
        Assert.Contains("Alice", content);
        Assert.Contains("95", content);
    }

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task PluginWorkerRunsWasmUnderMacOsHardenedRuntimeWithoutJitEntitlement()
    {
        if (!OperatingSystem.IsMacOS()) return;

        var sourceWorker = WasmPluginSession.ResolveWorkerExecutable();
        Assert.True(File.Exists(sourceWorker), $"Worker executable not found at {sourceWorker}");

        var hardenedWorker = Path.Combine(_root, "MacExplorer.PluginWorker.hardened");
        File.Copy(sourceWorker, hardenedWorker, overwrite: true);

        using (var sign = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "/usr/bin/codesign",
            ArgumentList = { "--force", "--sign", "-", "--options", "runtime", hardenedWorker },
            RedirectStandardError = true,
            UseShellExecute = false
        }))
        {
            Assert.NotNull(sign);
            await sign!.WaitForExitAsync(Token);
            var err = await sign.StandardError.ReadToEndAsync(Token);
            Assert.True(sign.ExitCode == 0, $"codesign --options runtime failed: {err}");
        }

        var storage = new PluginStorageService(Path.Combine(_root, "hr-kv.db"));
        var store = new PluginStore(
            installedRoot: Path.Combine(_root, "hr-installed"),
            dataRoot: Path.Combine(_root, "hr-data"),
            storage: storage);
        var builtIn = Assert.Single(store.LoadAll([]), p => p.Manifest.Id == PluginManager.BuiltInId);

        var csvPath = Path.Combine(_root, "hr-sample.csv");
        await File.WriteAllTextAsync(csvPath, "k,v\nok,1\n", Token);
        var files = new[] { new PluginFile(csvPath) };

        await using var session = new WasmPluginSession(
            builtIn,
            files,
            Path.Combine(_root, "hr-session"),
            storage,
            workerExecutable: hardenedWorker);

        var inv = new PluginInvocation("inv-hr", "to-json", files, Path.Combine(_root, "hr-session"));
        var result = await session.ExecuteAsync(inv, TimeSpan.FromSeconds(30), Token);
        var outFile = Assert.Single(result.Outputs);
        var text = await File.ReadAllTextAsync(outFile.Path, Token);
        Assert.Contains("\"ok\"", text);
    }

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task WatermarkWasmPluginInstallsRendersRealPhotoAndDrivesDeclarativePanel()
    {
        var watermarkPkg = WatermarkPackagePath;
        Assert.SkipWhen(!File.Exists(watermarkPkg), "Watermark.WasmPlugin package not built; set MACEXPLORER_WATERMARK_ROOT to enable this integration test.");

        await using var manager = new PluginManager(Path.Combine(_root, "work"));
        await manager.InitializeAsync(Token);

        var installed = await manager.InstallAsync(watermarkPkg, "local", Token);
        Assert.Equal("com.thankful.litograph", installed.Manifest.Id);
        Assert.Equal(3, installed.Manifest.ApiVersion);
        Assert.Equal("wasm-wasip1", installed.Manifest.Runtime);
        Assert.False(installed.IsBuiltIn);

        // Create a test JPEG photo (or copy fixture photo with real EXIF if available)
        var photoPath = Path.Combine(_root, "DSC_0001.jpg");
        var fixture = Path.Combine(AppContext.BaseDirectory, "TestData", "gps-ocr-fixture.jpg");
        if (File.Exists(fixture))
        {
            File.Copy(fixture, photoPath, overwrite: true);
        }
        else
        {
            using var bmp = new SKBitmap(640, 480);
            using (var c = new SKCanvas(bmp)) c.Clear(SKColors.SteelBlue);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Jpeg, 90);
            await using var fs = File.Create(photoPath);
            data.SaveTo(fs);
        }

        int origW, origH;
        using (var origBmp = SKBitmap.Decode(photoPath))
        {
            origW = origBmp.Width;
            origH = origBmp.Height;
        }

        var files = new[] { new PluginFile(photoPath) };
        await using (var session = await manager.StartAsync("com.thankful.litograph", "generate", files, Token))
        {
            Assert.True(session.IsWasm);

            // 0. CheckAccessAsync must deserialize string enum status cleanly
            var access = await session.CheckAccessAsync(
                new PluginAccessRequest(new PluginInvocation("wm-access", "generate", files, session.WorkDirectory), manager.Storage.GetTrial("com.thankful.litograph")),
                TimeSpan.FromSeconds(15), Token);
            Assert.Equal(PluginAccessStatus.TrialAvailable, access.Status);

            // 1. Direct headless render with built-in minimal-gallery template
            var directInv = new PluginInvocation("wm-direct", "generate", files, session.WorkDirectory, new()
            {
                ["templateId"] = JsonSerializer.SerializeToElement("minimal-gallery", PluginJsonContext.Default.String)
            });
            var prep = await session.PrepareAsync(directInv, TimeSpan.FromSeconds(15), Token);
            Assert.Null(prep.Panel);

            var res = await session.ExecuteAsync(directInv, TimeSpan.FromSeconds(30), Token);
            Assert.Empty(res.Warnings);
            var committed = await PluginOutputCommitter.CommitAsync(res.Outputs, files, session.WorkDirectory, Token);
            var outPath = Assert.Single(committed);
            Assert.EndsWith(".jpg", outPath, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("DSC_0001_", Path.GetFileName(outPath));

            using var rendered = SKBitmap.Decode(outPath);
            Assert.NotNull(rendered);
            Assert.True(rendered.Width > origW, $"Expected watermarked width ({rendered.Width}) > original ({origW})");
            Assert.True(rendered.Height > origH, $"Expected watermarked height ({rendered.Height}) > original ({origH})");

            // 2. Real Watermark.Win config.json copied into plugin's isolated /data/templates/
            var realTemplateCfg = Path.Combine(WatermarkProjectRoot, "artifacts", "design-qa", "watermark-template-v2-concepts", "01-minimal-gallery", "config.json");
            if (File.Exists(realTemplateCfg))
            {
                var tplDir = Path.Combine(session.DataDirectory, "templates", "real-gallery");
                Directory.CreateDirectory(tplDir);
                File.Copy(realTemplateCfg, Path.Combine(tplDir, "config.json"), overwrite: true);

                var realInv = new PluginInvocation("wm-real", "generate", files, session.WorkDirectory, new()
                {
                    ["templateId"] = JsonSerializer.SerializeToElement("real-gallery", PluginJsonContext.Default.String)
                });
                var realRes = await session.ExecuteAsync(realInv, TimeSpan.FromSeconds(30), Token);
                Assert.Single(realRes.Outputs);
                Assert.True(new FileInfo(realRes.Outputs[0].Path).Length > 1000);
            }

            // 3. Interactive panel action ("open_account" -> declarative form modal)
            var uiResp = await session.InvokeUiActionAsync(new PluginPanelActionRequest
            {
                Invocation = new PluginInvocation("wm-ui", "generate", files, session.WorkDirectory),
                ActionId = "open_account"
            }, TimeSpan.FromSeconds(15), Token);
            Assert.NotNull(uiResp.LeftPane);
            Assert.NotNull(uiResp.RightPane);
            Assert.NotNull(uiResp.FormModal);
            Assert.Equal("submit_login", uiResp.FormModalSubmitActionId);
        }

        // 4. Clean uninstall does not touch built-in FileConversion
        await manager.UninstallAsync("com.thankful.litograph", clearData: true, Token);
        Assert.DoesNotContain(manager.Plugins, p => p.Manifest.Id == "com.thankful.litograph");
        Assert.Contains(manager.Plugins, p => p.Manifest.Id == PluginManager.BuiltInId);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task HostApiDispatcherEnforcesPermissionsAndPathContainment()
    {
        var work = Path.Combine(_root, "work");
        var data = Path.Combine(_root, "data");
        var inputDir = Path.Combine(_root, "user");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(inputDir);
        var selected = Path.Combine(inputDir, "a.txt");
        var sibling = Path.Combine(inputDir, "secret.txt");
        await File.WriteAllTextAsync(selected, "hello", Token);
        await File.WriteAllTextAsync(sibling, "top-secret", Token);

        var storage = new PluginStorageService(Path.Combine(_root, "kv.db"));
        var restrictedManifest = new PluginManifest
        {
            Id = "test.restricted",
            Name = "Restricted",
            Version = "1.0.0",
            ApiVersion = 3,
            Runtime = "wasm-wasip1",
            Architecture = "wasm32",
            Entry = "p.wasm",
            Permissions = [PluginPermissions.FilesRead, PluginPermissions.Storage]
        };

        var mounts = new[] { new VirtualMountInfo("/in/0", selected, work, false, true, "a.txt") };
        var dispatcher = new PluginHostApiDispatcher(restrictedManifest, work, data, mounts, storage);

        // Undeclared permissions must be rejected
        var netResp = await dispatcher.HandleAsync(
            new HostCallRequest("http.request", JsonDocument.Parse("""{"url":"https://example.com"}""").RootElement), Token);
        Assert.False(netResp.Ok);
        Assert.Contains("network", netResp.Error);

        var cbResp = await dispatcher.HandleAsync(
            new HostCallRequest("clipboard.writeText", JsonDocument.Parse("""{"text":"hi"}""").RootElement), Token);
        Assert.False(cbResp.Ok);
        Assert.Contains("clipboard", cbResp.Error);

        // Path traversal & sibling escape must be blocked
        Assert.Throws<UnauthorizedAccessException>(() => dispatcher.ResolveVirtualPath("/work/../user/secret.txt", false));
        Assert.Throws<UnauthorizedAccessException>(() => dispatcher.ResolveVirtualPath("/in/0/secret.txt", false));
        Assert.Throws<UnauthorizedAccessException>(() => dispatcher.ResolveVirtualPath("/in/1/a.txt", false));
        Assert.Throws<UnauthorizedAccessException>(() => dispatcher.ResolveVirtualPath("/etc/passwd", false));
        Assert.Throws<UnauthorizedAccessException>(() => dispatcher.ResolveVirtualPath("/in/0/a.txt", forWrite: true));

        // Selected file read is permitted
        Assert.Equal(Path.GetFullPath(selected), dispatcher.ResolveVirtualPath("/in/0/a.txt", false));

        // Per-plugin KV & Secret isolation
        storage.SetKv("plugin.a", "k", "val-a");
        storage.SetKv("plugin.b", "k", "val-b");
        Assert.Equal("val-a", storage.GetKv("plugin.a", "k"));
        Assert.Equal("val-b", storage.GetKv("plugin.b", "k"));
        storage.SetSecret("plugin.a", "token", "sec-a");
        Assert.Null(storage.GetSecret("plugin.b", "token"));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void PluginStoreRejectsMachOBinariesInsideWasmPackage()
    {
        var pkg = Path.Combine(_root, "bad-macho.mexplug");
        using (var archive = ZipFile.Open(pkg, ZipArchiveMode.Create))
        {
            using (var m = archive.CreateEntry("plugin.json").Open())
            {
                var manifest = new PluginManifest
                {
                    Id = "test.macho",
                    Name = "MachO",
                    Version = "1.0.0",
                    ApiVersion = 3,
                    Runtime = "wasm-wasip1",
                    Architecture = "wasm32",
                    Entry = "plugin.wasm",
                    Commands = [new() { Id = "run", Title = "Run", Match = new() { AnyFile = true } }]
                };
                JsonSerializer.Serialize(m, manifest, PluginJsonContext.Default.PluginManifest);
            }
            using (var w = archive.CreateEntry("plugin.wasm").Open())
                w.Write([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
            using (var evil = archive.CreateEntry("evil-helper").Open())
                evil.Write([0xCF, 0xFA, 0xED, 0xFE, 0x00, 0x00, 0x00, 0x00]); // 64-bit Mach-O magic
        }

        var store = new PluginStore(
            installedRoot: Path.Combine(_root, "installed"),
            dataRoot: Path.Combine(_root, "data"),
            storage: new PluginStorageService(Path.Combine(_root, "store.db")));

        var ex = Assert.Throws<InvalidDataException>(() => store.InstallPackage(pkg));
        Assert.Contains("Mach-O", ex.Message);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void PluginMatchSupportsDirectoriesAndMixedSelections()
    {
        var folderA = Path.Combine(_root, "folderA");
        var fileA = Path.Combine(_root, "a.txt");
        var dirMatch = new PluginMatch { Target = "directories", MinSelection = 1, MaxSelection = 5 };
        Assert.True(dirMatch.Matches([new PluginFile(folderA, "local", IsDirectory: true)]));
        Assert.False(dirMatch.Matches([new PluginFile(fileA, "local", IsDirectory: false)]));

        var anyMatch = new PluginMatch { Target = "any", MinSelection = 1, MaxSelection = 5 };
        Assert.True(anyMatch.Matches([
            new PluginFile(folderA, "local", IsDirectory: true),
            new PluginFile(fileA, "local", IsDirectory: false)
        ]));
    }

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task PluginMarketClientListsDownloadsVerifiesSha256AndInstallsWasmPackage()
    {
        var watermarkPkg = WatermarkPackagePath;
        Assert.SkipWhen(!File.Exists(watermarkPkg), "Watermark.WasmPlugin package not built; set MACEXPLORER_WATERMARK_ROOT to enable this integration test.");

        var pkgBytes = await File.ReadAllBytesAsync(watermarkPkg, Token);
        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pkgBytes));

        await using var manager = new PluginManager(Path.Combine(_root, "work"));
        await manager.InitializeAsync(Token);
        var inspected = manager.InspectPackage(watermarkPkg);

        var marketItem = new PluginMarketItem(inspected.Manifest, "http://127.0.0.1/dl/wm.mexplug", pkgBytes.Length, sha256);
        var pageJson = JsonSerializer.Serialize(new PluginMarketPage([marketItem], false), PluginMarketJsonContext.Default.PluginMarketPage);

        string? requestedListUri = null;
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/List", StringComparison.Ordinal))
            {
                requestedListUri = req.RequestUri.Query;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(pageJson, System.Text.Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(pkgBytes)
            };
        });

        using var http = new HttpClient(handler);
        var client = new PluginMarketClient(http, "http://127.0.0.1/api/PluginMarket/");

        var page = await client.ListAsync("水印", 0, Token);
        Assert.Contains("architecture=wasm32", requestedListUri);
        Assert.Contains("apiVersion=4", requestedListUri);
        Assert.Contains("page=0", requestedListUri);
        var listed = Assert.Single(page.Items);
        Assert.Equal("com.thankful.litograph", listed.Manifest.Id);

        // Tampered SHA-256 must be rejected before installation
        var tampered = listed with { Sha256 = new string('0', 64) };
        await Assert.ThrowsAsync<InvalidDataException>(() => client.InstallAsync(tampered, manager, null, Token));
        Assert.DoesNotContain(manager.Plugins, p => p.Manifest.Id == "com.thankful.litograph");

        // Non-HTTPS non-loopback URL must be rejected
        Assert.Throws<InvalidDataException>(() => PluginMarketClient.RequireHttps("http://evil.example.com/p.mexplug"));

        // Valid download verifies SHA-256 and installs with Source = "market"
        var installed = await client.InstallAsync(listed, manager, new Progress<double?>(_ => { }), Token);
        Assert.Equal("com.thankful.litograph", installed.Manifest.Id);
        Assert.Equal("market", installed.Source);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void PluginMarketHttpHandlerEnablesStandardResponseDecompression()
    {
        using var handler = PluginMarketClient.CreateHttpMessageHandler();

        Assert.True(handler.AutomaticDecompression.HasFlag(DecompressionMethods.GZip));
        Assert.True(handler.AutomaticDecompression.HasFlag(DecompressionMethods.Brotli));
        Assert.True(handler.AutomaticDecompression.HasFlag(DecompressionMethods.Deflate));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task PluginMarketClientSupportsDiscoverMetadataLikesAndDedicatedPluginsPage()
    {
        Assert.Equal("plugins", MacExplorer.Views.SettingsView.NormalizePageKey("plugins"));
        Assert.Equal("integrations", MacExplorer.Views.SettingsView.NormalizePageKey("send"));

        var manifest = new PluginManifest
        {
            Id = "com.macexplorer.demo",
            Name = "演示插件",
            Version = "1.2.0",
            ApiVersion = 3,
            Runtime = "wasm-wasip1",
            Architecture = "wasm32",
            Entry = "demo.wasm",
            Category = "media",
            Summary = "图片一键压缩",
            Tags = ["图片", "压缩"],
            Homepage = "https://macexplorer.top/developers/",
            Changelog = "新增批量压缩",
            Developer = PluginMarketClient.OfficialCommunityName,
            Commands = [new PluginCommand { Id = "run", Title = "压缩" }]
        };
        var item = new PluginMarketItem(
            manifest,
            "https://cdn.thankful.top/plugins/demo.mexplug",
            4096,
            new string('a', 64),
            PublisherName: PluginMarketClient.OfficialCommunityName,
            IsOfficial: true,
            Verified: true,
            ReviewStatus: "official",
            Category: "media",
            Summary: "图片一键压缩",
            InstallCount: 6500,
            WeeklyInstallCount: 1200,
            LikeCount: 168,
            Liked: false,
            IsFeatured: true);

        var discoverJson = JsonSerializer.Serialize(
            new PluginMarketDiscoverResponse("2026-12-16", item, [item], [item], [new("all", 1), new("media", 1)], 1),
            PluginMarketJsonContext.Default.PluginMarketDiscoverResponse);
        var likeJson = JsonSerializer.Serialize(
            new PluginMarketLikeResponse("com.macexplorer.demo", true, 169),
            PluginMarketJsonContext.Default.PluginMarketLikeResponse);

        var handler = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Discover", StringComparison.Ordinal))
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(discoverJson, System.Text.Encoding.UTF8, "application/json")
                };
            if (path.EndsWith("/Like", StringComparison.Ordinal))
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(likeJson, System.Text.Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var client = new PluginMarketClient(http, "http://127.0.0.1/api/PluginMarket/");
        var discover = await client.DiscoverAsync("cid-test-1234", Token);
        Assert.NotNull(discover.Featured);
        Assert.True(discover.Featured!.IsOfficial);
        Assert.Equal("MacExplorer社区", discover.Featured.EffectivePublisher);
        Assert.Equal("6.5k", PluginMarketClient.FormatCount(discover.Featured.InstallCount));
        Assert.Equal("图片与音视频", PluginMarketClient.CategoryLabel(discover.Featured.EffectiveCategory));

        var liked = await client.ToggleLikeAsync("com.macexplorer.demo", "cid-test-1234", Token);
        Assert.True(liked.Liked);
        Assert.Equal(169, liked.LikeCount);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void CanvasRendererSvgLayerAppliesOpacityAndArgbTint()
    {
        var svg = "<svg xmlns='http://www.w3.org/2000/svg' width='200' height='100' viewBox='0 0 200 100'><rect x='0' y='0' width='200' height='100' fill='#DC2626'/></svg>";
        var outTint = Path.Combine(_root, "svg_tint.png");
        var outOpacity = Path.Combine(_root, "svg_opacity.png");

        string Resolve(string vpath, bool _) => vpath == "/work/tint.png" ? outTint : outOpacity;

        var payloadTint = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            width = 200,
            height = 100,
            backgroundColor = "#FFFFFFFF",
            format = "png",
            output = "/work/tint.png",
            layers = new object[]
            {
                new { type = "svg", svgText = svg, x = 0, y = 0, width = 200, height = 100, tintColor = "#38DC2626" }
            }
        })).RootElement;
        MacExplorer.Services.Plugins.Capabilities.PluginCanvasRenderer.Render(payloadTint, Resolve);

        var payloadOpacity = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            width = 200,
            height = 100,
            backgroundColor = "#FFFFFFFF",
            format = "png",
            output = "/work/opacity.png",
            layers = new object[]
            {
                new { type = "svg", svgText = svg, x = 0, y = 0, width = 200, height = 100, opacity = 0.22 }
            }
        })).RootElement;
        MacExplorer.Services.Plugins.Capabilities.PluginCanvasRenderer.Render(payloadOpacity, Resolve);

        using var bmpTint = SkiaSharp.SKBitmap.Decode(outTint);
        var pxTint = bmpTint.GetPixel(100, 50);
        // 22% (#38 = 56/255) of #DC2626 over white -> ~(247, 207, 207), definitely NOT solid red (220, 38, 38)
        Assert.InRange(pxTint.Red, 240, 252);
        Assert.InRange(pxTint.Green, 198, 216);
        Assert.InRange(pxTint.Blue, 198, 216);

        using var bmpOpacity = SkiaSharp.SKBitmap.Decode(outOpacity);
        var pxOpacity = bmpOpacity.GetPixel(100, 50);
        Assert.InRange(pxOpacity.Red, 240, 252);
        Assert.InRange(pxOpacity.Green, 198, 216);
        Assert.InRange(pxOpacity.Blue, 198, 216);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void CanvasRendererSvgLayerHandlesSelfReferentialCurrentColorWithoutStackOverflow()
    {
        var iconSvg = """<svg xmlns="http://www.w3.org/2000/svg" width="1em" height="1em" viewBox="0 0 100 100"><path fill="currentColor" d="M10 10h80v80H10z" color="currentColor"/></svg>""";
        var inheritedCssSvg = """<svg xmlns="http://www.w3.org/2000/svg" width="100" height="100" viewBox="0 0 100 100" color="#1D4ED8"><style>path { color: currentColor !important; }</style><path fill="currentColor" d="M0 0h100v100H0z"/></svg>""";

        var svgPath = Path.Combine(_root, "ico_gis_arrow.svg");
        File.WriteAllText(svgPath, iconSvg);
        var outFromFile = Path.Combine(_root, "ico_gis_arrow.png");
        var outFromCss = Path.Combine(_root, "ico_css_inherited.png");

        string Resolve(string vpath, bool _) => vpath switch
        {
            "/work/ico_gis_arrow.svg" => svgPath,
            "/work/ico_gis_arrow.png" => outFromFile,
            "/work/ico_css_inherited.png" => outFromCss,
            _ => throw new InvalidOperationException(vpath)
        };

        var payloadFile = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            width = 64,
            height = 64,
            backgroundColor = "#00000000",
            format = "png",
            output = "/work/ico_gis_arrow.png",
            layers = new object[]
            {
                new { type = "svg", path = "/work/ico_gis_arrow.svg", x = 0, y = 0, width = 64, height = 64 }
            }
        })).RootElement;
        MacExplorer.Services.Plugins.Capabilities.PluginCanvasRenderer.Render(payloadFile, Resolve);

        using var bmpFile = SkiaSharp.SKBitmap.Decode(outFromFile);
        var centerFile = bmpFile.GetPixel(32, 32);
        Assert.Equal(255, centerFile.Alpha);
        Assert.Equal(0, centerFile.Red);
        Assert.Equal(0, centerFile.Green);
        Assert.Equal(0, centerFile.Blue);

        var payloadCss = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            width = 64,
            height = 64,
            backgroundColor = "#00000000",
            format = "png",
            output = "/work/ico_css_inherited.png",
            layers = new object[]
            {
                new { type = "svg", svgText = inheritedCssSvg, x = 0, y = 0, width = 64, height = 64 }
            }
        })).RootElement;
        MacExplorer.Services.Plugins.Capabilities.PluginCanvasRenderer.Render(payloadCss, Resolve);

        using var bmpCss = SkiaSharp.SKBitmap.Decode(outFromCss);
        var centerCss = bmpCss.GetPixel(32, 32);
        Assert.Equal(new SkiaSharp.SKColor(0x1D, 0x4E, 0xD8, 0xFF), centerCss);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void PluginInstallDownsamplesOversizedIconToUnderTenKilobytes()
    {
        // Build a noisy 256x256 PNG that is guaranteed > 25 KB
        byte[] oversizedPng;
        using (var bmp = new SkiaSharp.SKBitmap(256, 256, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul))
        {
            var rng = new Random(42);
            for (int y = 0; y < 256; y++)
            for (int x = 0; x < 256; x++)
                bmp.SetPixel(x, y, new SkiaSharp.SKColor((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256), 255));
            using var img = SkiaSharp.SKImage.FromBitmap(bmp);
            using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            oversizedPng = data.ToArray();
        }
        Assert.True(oversizedPng.Length > 25 * 1024, $"Expected oversized PNG > 25 KB, got {oversizedPng.Length}");

        // Direct optimizer test
        Assert.True(PluginIconOptimizer.TryDownsampleToLimit(oversizedPng, PluginIconOptimizer.MaxMenuIconBytes, out var compact, ".png"));
        Assert.InRange(compact.Length, 1, PluginIconOptimizer.MaxMenuIconBytes);
        using (var decoded = SkiaSharp.SKBitmap.Decode(compact))
            Assert.NotNull(decoded);

        // Full PluginStore.InstallPackage test
        var pkg = Path.Combine(_root, "big-icon.mexplug");
        using (var archive = ZipFile.Open(pkg, ZipArchiveMode.Create))
        {
            using (var m = archive.CreateEntry("plugin.json").Open())
            {
                var manifest = new PluginManifest
                {
                    Id = "test.bigicon",
                    Name = "BigIcon",
                    Version = "1.0.0",
                    ApiVersion = 3,
                    Runtime = "wasm-wasip1",
                    Architecture = "wasm32",
                    Entry = "plugin.wasm",
                    IconFile = "icon.png",
                    Commands = [new() { Id = "run", Title = "Run", Match = new() { AnyFile = true } }]
                };
                JsonSerializer.Serialize(m, manifest, PluginJsonContext.Default.PluginManifest);
            }
            using (var w = archive.CreateEntry("plugin.wasm").Open())
                w.Write([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
            using (var ic = archive.CreateEntry("icon.png").Open())
                ic.Write(oversizedPng);
        }

        var store = new PluginStore(
            installedRoot: Path.Combine(_root, "installed"),
            dataRoot: Path.Combine(_root, "data"),
            storage: new PluginStorageService(Path.Combine(_root, "store.db")));

        var installed = store.InstallPackage(pkg, "market");
        var installedIcon = Path.Combine(installed.Directory, "icon.png");
        Assert.True(File.Exists(installedIcon));
        var finalLen = new FileInfo(installedIcon).Length;
        Assert.InRange(finalLen, 1, PluginIconOptimizer.MaxMenuIconBytes);
    }

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task PluginWorkerExecutesWasmWithHostCallsAndUnicodePathsOnCurrentPlatform()
    {
        var worker = WasmPluginSession.ResolveWorkerExecutable();
        Assert.True(File.Exists(worker), $"Built-in WAMR worker not found at {worker}");

        var unicodeRoot = Path.Combine(_root, "图片测试目录");
        var pluginDir = Path.Combine(unicodeRoot, "插件包");
        var workDir = Path.Combine(unicodeRoot, "工作区");
        var dataDir = Path.Combine(unicodeRoot, "数据目录");
        var inputDir = Path.Combine(unicodeRoot, "输入图片");
        Directory.CreateDirectory(pluginDir);
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(inputDir);

        var inputFile = Path.Combine(inputDir, "测试照片.txt");
        await File.WriteAllTextAsync(inputFile, "hello-wasm-windows", Token);

        var wasmPath = Path.Combine(pluginDir, "probe.wasm");
        await File.WriteAllBytesAsync(wasmPath, BuildMinimalHostCallProbeWasm(), Token);

        var manifest = new PluginManifest
        {
            Id = "test.windows.probe",
            Name = "Windows Probe",
            Version = "1.0.0",
            ApiVersion = 3,
            Runtime = "wasm-wasip1",
            Architecture = "wasm32",
            Entry = "probe.wasm",
            Permissions = [PluginPermissions.FilesRead, PluginPermissions.Storage, PluginPermissions.ToolsHash],
            Commands = [new() { Id = "run", Title = "Run", Match = new() { AnyFile = true } }]
        };
        var descriptor = new StoredPluginDescriptor(manifest, pluginDir, wasmPath, dataDir, "local", "00", false, true);
        var storage = new PluginStorageService(Path.Combine(unicodeRoot, "probe.db"));

        var logs = new List<string>();
        var progresses = new List<PluginProgress>();
        var files = new[] { new PluginFile(inputFile) };

        await using var session = new WasmPluginSession(
            descriptor,
            files,
            workDir,
            storage,
            onProgress: p => progresses.Add(p),
            onLog: l => logs.Add(l));

        var inv = new PluginInvocation("inv-win-1", "run", files, workDir);
        var result = await session.ExecuteAsync(inv, TimeSpan.FromSeconds(15), Token);

        Assert.Contains("wasm-ok", result.Warnings);
        Assert.Equal("pong", storage.GetKv(manifest.Id, "ping"));
        Assert.Contains(logs, l => l.Contains("probe-log-中文", StringComparison.Ordinal));
        Assert.Contains(progresses, p => p.Message == "probe-progress");

        // Also verify PluginOutputCommitter handles nested work subdirectory paths on Windows (backslash relative paths).
        var nestedWorkFile = Path.Combine(workDir, "sub", "out.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(nestedWorkFile)!);
        await File.WriteAllTextAsync(nestedWorkFile, "committed-output", Token);
        var committed = await PluginOutputCommitter.CommitAsync(
            [new PluginOutput(nestedWorkFile, "测试输出.txt") { SourcePath = inputFile }],
            files,
            workDir,
            Token);
        var committedPath = Assert.Single(committed);
        Assert.True(File.Exists(committedPath));
        Assert.Equal("committed-output", await File.ReadAllTextAsync(committedPath, Token));
    }

    private static byte[] BuildMinimalHostCallProbeWasm()
    {
        static void WriteUleb(List<byte> buf, uint value)
        {
            do
            {
                byte b = (byte)(value & 0x7F);
                value >>= 7;
                if (value != 0) b |= 0x80;
                buf.Add(b);
            } while (value != 0);
        }

        static void WriteSleb(List<byte> buf, int value)
        {
            bool more = true;
            while (more)
            {
                byte b = (byte)(value & 0x7F);
                value >>= 7;
                if ((value == 0 && (b & 0x40) == 0) || (value == -1 && (b & 0x40) != 0))
                    more = false;
                else
                    b |= 0x80;
                buf.Add(b);
            }
        }

        static void WriteStr(List<byte> buf, string text)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            WriteUleb(buf, (uint)bytes.Length);
            buf.AddRange(bytes);
        }

        static void WriteSection(List<byte> wasm, byte id, List<byte> payload)
        {
            wasm.Add(id);
            WriteUleb(wasm, (uint)payload.Count);
            wasm.AddRange(payload);
        }

        // Pack UTF-8 static strings into linear memory starting at offset 64.
        var dataBlob = new List<byte>();
        (int Ptr, int Len) AddData(string s)
        {
            int ptr = 64 + dataBlob.Count;
            var bytes = System.Text.Encoding.UTF8.GetBytes(s);
            dataBlob.AddRange(bytes);
            return (ptr, bytes.Length);
        }

        var logMsg = AddData("probe-log-中文");
        var progJson = AddData("""{"fraction":0.5,"message":"probe-progress"}""");
        var opSet = AddData("storage.set");
        var payloadSet = AddData("""{"key":"ping","value":"pong"}""");
        var opHash = AddData("hash.file");
        var payloadHash = AddData("""{"path":"/in/0/测试照片.txt","algorithm":"sha256"}""");
        var respJson = AddData("""{"ok":true,"result":{"outputs":[],"warnings":["wasm-ok"]}}""");

        var wasm = new List<byte> { 0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00 };

        // Type section (6 types)
        var types = new List<byte>();
        WriteUleb(types, 6);
        types.AddRange([0x60, 4, 0x7F, 0x7F, 0x7F, 0x7F, 1, 0x7F]); // 0: (i32,i32,i32,i32)->i32
        types.AddRange([0x60, 2, 0x7F, 0x7F, 1, 0x7F]);             // 1: (i32,i32)->i32
        types.AddRange([0x60, 2, 0x7F, 0x7F, 0]);                   // 2: (i32,i32)->()
        types.AddRange([0x60, 3, 0x7F, 0x7F, 0x7F, 0]);             // 3: (i32,i32,i32)->()
        types.AddRange([0x60, 1, 0x7F, 1, 0x7F]);                   // 4: (i32)->i32
        types.AddRange([0x60, 4, 0x7F, 0x7F, 0x7F, 0x7F, 1, 0x7E]); // 5: (i32,i32,i32,i32)->i64
        WriteSection(wasm, 1, types);

        // Import section (4 host functions: idx 0..3)
        var imports = new List<byte>();
        WriteUleb(imports, 4);
        void AddImport(string name, uint typeIdx)
        {
            WriteStr(imports, "macexplorer");
            WriteStr(imports, name);
            imports.Add(0x00); // func
            WriteUleb(imports, typeIdx);
        }
        AddImport("host_call", 0);
        AddImport("host_read_response", 1);
        AddImport("host_progress", 2);
        AddImport("host_log", 3);
        WriteSection(wasm, 2, imports);

        // Function section (3 defined functions: idx 4=mep_alloc, 5=mep_free, 6=mep_invoke)
        WriteSection(wasm, 3, [3, 4, 2, 5]);

        // Memory section: 1 memory, min 1 page
        WriteSection(wasm, 5, [1, 0x00, 1]);

        // Global section: 1 mutable i32 bump pointer initialized to 4096
        var globals = new List<byte>();
        WriteUleb(globals, 1);
        globals.Add(0x7F); // i32
        globals.Add(0x01); // mutable
        globals.Add(0x41); WriteSleb(globals, 4096);
        globals.Add(0x0B);
        WriteSection(wasm, 6, globals);

        // Export section
        var exports = new List<byte>();
        WriteUleb(exports, 4);
        void AddExport(string name, byte kind, uint idx)
        {
            WriteStr(exports, name);
            exports.Add(kind);
            WriteUleb(exports, idx);
        }
        AddExport("memory", 0x02, 0);
        AddExport("mep_alloc", 0x00, 4);
        AddExport("mep_free", 0x00, 5);
        AddExport("mep_invoke", 0x00, 6);
        WriteSection(wasm, 7, exports);

        // Code section
        static byte[] WrapBody(List<byte> body)
        {
            var res = new List<byte>();
            WriteUleb(res, (uint)body.Count);
            res.AddRange(body);
            return [.. res];
        }

        // Func 4: mep_alloc(size: i32) -> i32
        var allocBody = new List<byte>();
        allocBody.AddRange([1, 1, 0x7F]); // 1 local of i32 (local 1 = ptr)
        allocBody.AddRange([0x23, 0]);    // global.get 0
        allocBody.AddRange([0x22, 1]);    // local.tee 1
        allocBody.AddRange([0x20, 0]);    // local.get 0
        allocBody.Add(0x6A);              // i32.add
        allocBody.AddRange([0x24, 0]);    // global.set 0
        allocBody.AddRange([0x20, 1]);    // local.get 1
        allocBody.Add(0x0B);              // end

        // Func 5: mep_free(ptr: i32, size: i32)
        var freeBody = new List<byte> { 0, 0x0B };

        // Func 6: mep_invoke(a, alen, r, rlen) -> i64
        var invokeBody = new List<byte>();
        invokeBody.AddRange([1, 1, 0x7F]); // local 4: i32 (host_call result len)
        // host_log(0, logMsg.Ptr, logMsg.Len)
        invokeBody.Add(0x41); WriteSleb(invokeBody, 0);
        invokeBody.Add(0x41); WriteSleb(invokeBody, logMsg.Ptr);
        invokeBody.Add(0x41); WriteSleb(invokeBody, logMsg.Len);
        invokeBody.AddRange([0x10, 3]);
        // host_progress(progJson.Ptr, progJson.Len)
        invokeBody.Add(0x41); WriteSleb(invokeBody, progJson.Ptr);
        invokeBody.Add(0x41); WriteSleb(invokeBody, progJson.Len);
        invokeBody.AddRange([0x10, 2]);
        // host_call("storage.set", payloadSet)
        invokeBody.Add(0x41); WriteSleb(invokeBody, opSet.Ptr);
        invokeBody.Add(0x41); WriteSleb(invokeBody, opSet.Len);
        invokeBody.Add(0x41); WriteSleb(invokeBody, payloadSet.Ptr);
        invokeBody.Add(0x41); WriteSleb(invokeBody, payloadSet.Len);
        invokeBody.AddRange([0x10, 0]);
        invokeBody.Add(0x1A); // drop
        // host_call("hash.file", payloadHash) -> local 4; host_read_response(2048, local 4)
        invokeBody.Add(0x41); WriteSleb(invokeBody, opHash.Ptr);
        invokeBody.Add(0x41); WriteSleb(invokeBody, opHash.Len);
        invokeBody.Add(0x41); WriteSleb(invokeBody, payloadHash.Ptr);
        invokeBody.Add(0x41); WriteSleb(invokeBody, payloadHash.Len);
        invokeBody.AddRange([0x10, 0]);
        invokeBody.AddRange([0x21, 4]); // local.set 4
        invokeBody.Add(0x41); WriteSleb(invokeBody, 2048);
        invokeBody.AddRange([0x20, 4]); // local.get 4
        invokeBody.AddRange([0x10, 1]); // call host_read_response
        invokeBody.Add(0x1A); // drop
        // return ((i64)respJson.Ptr << 32) | (i64)respJson.Len
        ulong packed = ((ulong)(uint)respJson.Ptr << 32) | (uint)respJson.Len;
        invokeBody.Add(0x42); // i64.const (SLEB128)
        long s = unchecked((long)packed);
        bool more = true;
        while (more)
        {
            byte b = (byte)(s & 0x7F);
            s >>= 7;
            if ((s == 0 && (b & 0x40) == 0) || (s == -1 && (b & 0x40) != 0)) more = false;
            else b |= 0x80;
            invokeBody.Add(b);
        }
        invokeBody.Add(0x0B);

        var code = new List<byte>();
        WriteUleb(code, 3);
        code.AddRange(WrapBody(allocBody));
        code.AddRange(WrapBody(freeBody));
        code.AddRange(WrapBody(invokeBody));
        WriteSection(wasm, 10, code);

        // Data section: 1 active segment at offset 64
        var data = new List<byte>();
        WriteUleb(data, 1);
        data.Add(0x00); // memory 0
        data.Add(0x41); WriteSleb(data, 64);
        data.Add(0x0B);
        WriteUleb(data, (uint)dataBlob.Count);
        data.AddRange(dataBlob);
        WriteSection(wasm, 11, data);

        return [.. wasm];
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = responder(request);
            resp.RequestMessage = request;
            return Task.FromResult(resp);
        }
    }
}
