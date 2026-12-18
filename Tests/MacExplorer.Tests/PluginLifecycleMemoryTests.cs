using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MacExplorer.Controls.PluginUi;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Plugins.Capabilities;
using MacExplorer.Views;
using SkiaSharp;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Plugin")]
public sealed class PluginLifecycleMemoryTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "macexplorer-plugin-memory-" + Guid.NewGuid().ToString("N"));
    private CancellationToken Token => TestContext.Current.CancellationToken;

    public PluginLifecycleMemoryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public async Task ServiceSessionEvictsImmediatelyOnTimeoutCancellationAndDisposeFailure()
    {
        await using var manager = CreateManager();
        await manager.InitializeAsync(Token);

        await Assert.ThrowsAsync<TimeoutException>(() => manager.InvokeServiceAsync<int>(
            PluginManager.BuiltInId,
            (_, _) => Task.FromException<int>(new TimeoutException("timeout")),
            Token));
        Assert.Equal(0, manager.ServiceSessionCount);
        Assert.False(BuiltInBackgroundRunning(manager));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.InvokeServiceAsync<int>(
            PluginManager.BuiltInId,
            (_, _) => Task.FromException<int>(new OperationCanceledException()),
            Token));
        Assert.Equal(1, manager.ServiceSessionCount);
        Assert.True(BuiltInBackgroundRunning(manager));

        await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.InvokeServiceAsync<int>(
            PluginManager.BuiltInId,
            (_, _) => Task.FromException<int>(new ObjectDisposedException("worker")),
            Token));
        Assert.Equal(0, manager.ServiceSessionCount);
        Assert.False(BuiltInBackgroundRunning(manager));
    }

    [Fact]
    public async Task ReplacingUnhealthyServiceSessionDoesNotLetOldDisposeRemoveReplacement()
    {
        await using var manager = CreateManager();
        await manager.InitializeAsync(Token);

        Assert.Equal(1, await manager.InvokeServiceAsync(
            PluginManager.BuiltInId,
            (session, _) =>
            {
                session.Cancel();
                return Task.FromResult(1);
            },
            Token));
        Assert.Equal(1, manager.ServiceSessionCount);

        Assert.Equal(2, await manager.InvokeServiceAsync(
            PluginManager.BuiltInId,
            (_, _) => Task.FromResult(2),
            Token));
        Assert.Equal(1, manager.ServiceSessionCount);
        Assert.True(BuiltInBackgroundRunning(manager));
    }

    [Fact]
    public async Task CancelingAfterDispatchDoesNotEvictHealthyServiceSession()
    {
        await using var manager = CreateManager();
        await manager.InitializeAsync(Token);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = manager.InvokeServiceAsync(
            PluginManager.BuiltInId,
            async (_, _) =>
            {
                firstEntered.TrySetResult();
                return await releaseFirst.Task.ConfigureAwait(false);
            },
            Token);
        await firstEntered.Task.WaitAsync(Token);

        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var second = manager.InvokeServiceAsync(
            PluginManager.BuiltInId,
            async (_, ct) =>
            {
                secondEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return 0;
            },
            cancel.Token);
        await secondEntered.Task.WaitAsync(Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        Assert.Equal(1, manager.ServiceSessionCount);
        Assert.True(BuiltInBackgroundRunning(manager));
        releaseFirst.TrySetResult(7);
        Assert.Equal(7, await first);
    }

    [Fact]
    public async Task IdleServiceReaperSkipsActiveCallsThenDisposesWhenIdle()
    {
        await using var manager = CreateManager();
        await manager.InitializeAsync(Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var call = manager.InvokeServiceAsync(
            PluginManager.BuiltInId,
            async (_, _) =>
            {
                entered.TrySetResult();
                return await release.Task.ConfigureAwait(false);
            },
            Token);
        await entered.Task.WaitAsync(Token);

        Assert.Equal(0, await manager.ReapIdleServiceSessionsAsync(DateTime.UtcNow.AddDays(1)));
        Assert.Equal(1, manager.ServiceSessionCount);

        release.TrySetResult(7);
        Assert.Equal(7, await call);
        Assert.Equal(1, await manager.ReapIdleServiceSessionsAsync(DateTime.UtcNow.AddDays(1)));
        Assert.Equal(0, manager.ServiceSessionCount);
    }

    [Fact]
    public async Task IdleServiceTimerReclaimsUnusedWorker()
    {
        var storage = new PluginStorageService(Path.Combine(_root, "timer.db"));
        var store = new PluginStore(
            installedRoot: Path.Combine(_root, "timer-installed"),
            dataRoot: Path.Combine(_root, "timer-data"),
            storage: storage);
        await using var manager = new PluginManager(
            Path.Combine(_root, "timer-work"),
            store,
            serviceIdleTimeout: TimeSpan.FromMilliseconds(80),
            serviceReapInterval: TimeSpan.FromMilliseconds(30));
        await manager.InitializeAsync(Token);

        Assert.Equal(1, await manager.InvokeServiceAsync(
            PluginManager.BuiltInId,
            (_, _) => Task.FromResult(1),
            Token));
        Assert.Equal(1, manager.ServiceSessionCount);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (manager.ServiceSessionCount != 0 && DateTime.UtcNow < deadline)
            await Task.Delay(25, Token);
        Assert.Equal(0, manager.ServiceSessionCount);
    }

    [Fact]
    public async Task InstallRejectsRunningSurfaceBeforeOverwritingInstalledFiles()
    {
        using var env = new PluginTestEnvironment();
        var pkg = Path.Combine(PluginTestEnvironment.Repository,
            "Tests", "MacExplorer.Tests", "Fixtures", "Plugins", "com.macexplorer.image-compare.mexplug");
        Assert.True(File.Exists(pkg), $"Missing fixture: {pkg}");
        const string pluginId = "com.macexplorer.image-compare";

        await env.Manager.InstallAsync(pkg, "market", Token);
        var installedDirectory = Path.Combine(env.Root, ".work", ".installed", pluginId);
        var marker = Path.Combine(installedDirectory, "keep-on-rejected-update.txt");
        await File.WriteAllTextAsync(marker, "old", Token);

        await using (var session = await env.Manager.OpenSurfaceSessionAsync(pluginId, [], Token))
        {
            Assert.Equal(1, env.Manager.SurfaceSessionCount);
            await Assert.ThrowsAsync<InvalidOperationException>(() => env.Manager.InstallAsync(pkg, "market", Token));
            Assert.True(File.Exists(marker));
        }

        Assert.Equal(0, env.Manager.SurfaceSessionCount);
        await env.Manager.InstallAsync(pkg, "market", Token);
        Assert.False(File.Exists(marker));

        Assert.Equal(1, await env.Manager.InvokeServiceAsync(
            pluginId,
            (_, _) => Task.FromResult(1),
            Token));
        Assert.Equal(1, env.Manager.ServiceSessionCount);
        var background = Assert.Single(env.Manager.Plugins, p => p.Manifest.Id == pluginId);
        Assert.True(background.BackgroundRunning);
        Assert.False(background.Running);
        await env.Manager.InstallAsync(pkg, "market", Token);
        Assert.Equal(0, env.Manager.ServiceSessionCount);
        Assert.False(Assert.Single(env.Manager.Plugins, p => p.Manifest.Id == pluginId).BackgroundRunning);
    }

    [Fact]
    public async Task RejectedConcurrentInstallDoesNotClearExistingUpdateLock()
    {
        using var env = new PluginTestEnvironment();
        var pkg = Path.Combine(PluginTestEnvironment.Repository,
            "Tests", "MacExplorer.Tests", "Fixtures", "Plugins", "com.macexplorer.image-compare.mexplug");
        Assert.True(File.Exists(pkg), $"Missing fixture: {pkg}");
        const string pluginId = "com.macexplorer.image-compare";
        var field = typeof(PluginManager).GetField(
            "_pendingInstalls",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var pending = Assert.IsType<HashSet<string>>(field!.GetValue(env.Manager));

        pending.Add(pluginId);
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => env.Manager.InstallAsync(pkg, "market", Token));
            Assert.Contains("正在更新", error.Message);
            Assert.Contains(pluginId, pending);
        }
        finally
        {
            pending.Remove(pluginId);
        }

        var installed = await env.Manager.InstallAsync(pkg, "market", Token);
        Assert.Equal(pluginId, installed.Manifest.Id);
    }

    [Fact]
    public void CanvasRenderRejectsPixelBudgetBeforeAllocatingOutput()
    {
        var output = Path.Combine(_root, "should-not-exist.jpg");
        bool resolved = false;
        var payload = JsonDocument.Parse("""
        {
          "width": 10000,
          "height": 7000,
          "output": "/work/out.jpg",
          "format": "jpg",
          "layers": []
        }
        """).RootElement;

        var ex = Assert.Throws<InvalidDataException>(() => PluginCanvasRenderer.Render(
            payload,
            (_, _) => { resolved = true; return output; },
            Token));
        Assert.Contains("总像素", ex.Message);
        Assert.False(resolved);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void CanvasDecodeScaleAccountsForOrientationAndFit()
    {
        float cover = PluginCanvasRenderer.ComputeDecodeScale(
            4000, 3000, SKEncodedOrigin.RightTop, 400, 1200, "cover");
        float fill = PluginCanvasRenderer.ComputeDecodeScale(
            4000, 3000, SKEncodedOrigin.RightTop, 400, 1200, "fill");
        float contain = PluginCanvasRenderer.ComputeDecodeScale(
            4000, 3000, SKEncodedOrigin.RightTop, 400, 1200, "contain");

        Assert.InRange(cover, 0.299f, 0.301f);
        Assert.InRange(fill, 0.299f, 0.301f);
        Assert.InRange(contain, 0.132f, 0.134f);
    }

    [Fact]
    public void CanvasRendererKeepsOrientedCoverPhotoUprightWithoutCanvasDownsampleClamp()
    {
        var source = Path.Combine(_root, "oriented.jpg");
        var output = Path.Combine(_root, "oriented-out.png");
        WriteOrientedRedBlueJpeg(source, 400, 300, orientation: 6);
        var payload = JsonDocument.Parse("""
        {
          "width": 40,
          "height": 120,
          "backgroundColor": "#000000",
          "format": "png",
          "output": "/work/out.png",
          "layers": [
            { "type": "image", "path": "/in/photo.jpg", "x": 0, "y": 0, "width": 40, "height": 120, "fit": "cover" }
          ]
        }
        """).RootElement;

        PluginCanvasRenderer.Render(
            payload,
            (path, _) => path == "/in/photo.jpg" ? source : output,
            Token);

        using var rendered = SKBitmap.Decode(output);
        Assert.NotNull(rendered);
        Assert.True(rendered!.GetPixel(20, 20).Red > 200);
        Assert.True(rendered.GetPixel(20, 100).Blue > 200);
    }

    [Fact]
    public async Task DifferenceBitmapUsesBoundedAsyncDecodeAndHonorsCancellation()
    {
        var a = Path.Combine(_root, "diff-a.png");
        var b = Path.Combine(_root, "diff-b.png");
        WriteNoisyPng(a, 96, 64, 1);
        WriteNoisyPng(b, 96, 64, 2);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PluginVisualImage.CreateDifferenceBitmapAsync(a, b, token: canceled.Token));

        var smallPixels = PluginVisualImage.ComputeDifferencePixels(a, b, 3, Token);
        Assert.NotNull(smallPixels);
        Assert.Equal(96, smallPixels!.Value.Width);
        Assert.Equal(64, smallPixels.Value.Height);

        var wideA = Path.Combine(_root, "wide-a.png");
        var wideB = Path.Combine(_root, "wide-b.png");
        WriteSolidPng(wideA, 4096, 16, SKColors.Red);
        WriteSolidPng(wideB, 4096, 16, SKColors.Blue);
        var pixels = PluginVisualImage.ComputeDifferencePixels(wideA, wideB, 3, Token);
        Assert.NotNull(pixels);
        Assert.Equal(2048, pixels!.Value.Width);
        Assert.Equal(8, pixels.Value.Height);
        Assert.Equal(2048 * 8 * 4, pixels.Value.Pixels.Length);

        var tallA = Path.Combine(_root, "tall-a.png");
        var tallB = Path.Combine(_root, "tall-b.png");
        WriteSolidPng(tallA, 4096, 1000, SKColors.Red);
        WriteSolidPng(tallB, 4096, 1000, SKColors.Blue);
        var detail = PluginVisualImage.ComputeDifferencePixels(tallA, tallB, 3, Token);
        Assert.NotNull(detail);
        Assert.Equal(2048, detail!.Value.Width);
        Assert.Equal(500, detail.Value.Height);
    }

    [Fact]
    public void DataModelSnapshotCanFilterTopLevelKeysWithoutDeepCloningValues()
    {
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["opacity"] = JsonSerializer.SerializeToElement(50.0, PluginJsonContext.Default.Double),
            ["largeItems"] = JsonSerializer.SerializeToElement(new[] { 1, 2, 3 })
        });

        var filtered = model.Snapshot(["opacity"]);
        Assert.Single(filtered);
        Assert.Equal(50, filtered["opacity"].GetDouble());
        Assert.Empty(model.Snapshot([]));

        var full = model.Snapshot();
        Assert.Equal(2, full.Count);
        model.SetDouble("opacity", 75);
        Assert.Equal(50, full["opacity"].GetDouble());
    }

    [Fact]
    public async Task DecorationCacheIsBoundedAndClearsUnderMemoryPressure()
    {
        using var env = new PluginTestEnvironment();
        using var coordinator = new PluginContributionCoordinator(env.Manager);
        var result = new PluginDecorateDirectoryResult
        {
            Items = new Dictionary<string, PluginFileBadge>(StringComparer.Ordinal)
            {
                ["README.md"] = new("M", "#FF0000")
            }
        };

        for (int i = 0; i < 700; i++)
            coordinator.CacheDecorationResult($"plugin|/dir/{i}|root", result, TimeSpan.FromMinutes(1));
        Assert.InRange(coordinator.DecorationCacheCount, 1, 512);

        ((IIdleMemoryCache)coordinator).TrimMemory(DateTime.UtcNow);
        Assert.Equal(0, coordinator.DecorationCacheCount);
    }

    [Fact]
    public void DecorationCacheThirtySecondSweepRetainsFreshEntries()
    {
        using var env = new PluginTestEnvironment();
        using var coordinator = new PluginContributionCoordinator(env.Manager);
        var result = new PluginDecorateDirectoryResult
        {
            Items = new Dictionary<string, PluginFileBadge>(StringComparer.Ordinal)
            {
                ["README.md"] = new("M", "#FF0000")
            }
        };
        var baseline = DateTime.UtcNow.AddSeconds(1);

        coordinator.CacheDecorationResult("plugin|/dir/one|root", result, TimeSpan.FromMinutes(5), baseline);
        coordinator.CacheDecorationResult("plugin|/dir/two|root", result, TimeSpan.FromMinutes(5), baseline.AddSeconds(31));

        Assert.Equal(2, coordinator.DecorationCacheCount);
    }

    [Fact]
    public void DecorationCacheEnforcesTotalByteBudgetAndSkipsOversizedResults()
    {
        using var env = new PluginTestEnvironment();
        using var coordinator = new PluginContributionCoordinator(env.Manager, maxDecorationCacheBytes: 4096);
        var result = new PluginDecorateDirectoryResult
        {
            Items = new Dictionary<string, PluginFileBadge>(StringComparer.Ordinal)
            {
                ["README.md"] = new("M", "#FF0000", new string('t', 300))
            }
        };

        for (int i = 0; i < 20; i++)
            Assert.True(coordinator.CacheDecorationResult($"plugin|/dir/{i}|root", result, TimeSpan.FromMinutes(1)));

        Assert.InRange(coordinator.DecorationCacheCount, 1, 9);
        Assert.InRange(coordinator.DecorationCacheBytes, 1, 4096);

        var oversized = new PluginDecorateDirectoryResult
        {
            Items = new Dictionary<string, PluginFileBadge>(StringComparer.Ordinal)
            {
                ["large"] = new("L", "#00FF00", new string('x', 4096))
            }
        };
        var countBeforeOversized = coordinator.DecorationCacheCount;
        Assert.False(coordinator.CacheDecorationResult("plugin|/oversized|root", oversized, TimeSpan.FromMinutes(1)));
        Assert.Equal(countBeforeOversized, coordinator.DecorationCacheCount);
        Assert.True(coordinator.DecorationCacheBytes <= 4096);
    }

    [AvaloniaFact]
    public void OwnedBitmapCacheEnforcesLimitAndReleasesAfterTrim()
    {
        var cache = new PluginBitmapCache(4, maxEntries: 10);
        var firstVisual = new PluginVisualImage();
        var secondVisual = new PluginVisualImage();
        var first = new Bitmap(new MemoryStream(Png));
        var second = new Bitmap(new MemoryStream(Png));

        Assert.True(cache.BindOrAdd(firstVisual, "one", first));
        Assert.Same(first, firstVisual.Source);
        Assert.False(cache.BindOrAdd(secondVisual, "two", second));
        Assert.Equal(1, cache.Count);
        Assert.Null(secondVisual.Source);
        AssertBitmapPlatformAttached(first, attached: true);
        AssertBitmapPlatformAttached(second, attached: false);

        cache.ClearVisual(firstVisual);
        Assert.Null(firstVisual.Source);
        Assert.Equal(1, cache.Count);
        cache.TrimMemory(DateTime.UtcNow.AddTicks(1));
        Assert.Equal(0, cache.Count);
        AssertBitmapPlatformAttached(first, attached: false);

        cache.Dispose();
        Assert.Null(secondVisual.Source);
        AssertBitmapPlatformAttached(second, attached: false);
    }

    [AvaloniaFact]
    public void SameKeyReloadReusesResidentBitmapWithoutDuplicatingIt()
    {
        var cache = new PluginBitmapCache(8, maxEntries: 1);
        var firstVisual = new PluginVisualImage();
        var secondVisual = new PluginVisualImage();
        var oldBitmap = new Bitmap(new MemoryStream(Png));
        var otherBitmap = new Bitmap(new MemoryStream(Png));
        var replacement = new Bitmap(new MemoryStream(Png));

        cache.BindOrAdd(firstVisual, "shared", oldBitmap);
        cache.BindOrAdd(secondVisual, "other", otherBitmap);
        cache.BindOrAdd(secondVisual, "shared", replacement);
        Assert.Equal(1, cache.Count);
        Assert.Same(oldBitmap, secondVisual.Source);
        AssertBitmapPlatformAttached(otherBitmap, attached: false);
        AssertBitmapPlatformAttached(replacement, attached: false);

        cache.ClearVisual(firstVisual);
        AssertBitmapPlatformAttached(oldBitmap, attached: true);
        Assert.Equal(1, cache.Count);
        cache.ClearVisual(secondVisual);
        cache.TrimMemory(DateTime.UtcNow.AddTicks(1));
        AssertBitmapPlatformAttached(oldBitmap, attached: false);
        Assert.Equal(0, cache.Count);

        cache.Dispose();
        AssertBitmapPlatformAttached(replacement, attached: false);
    }

    [AvaloniaFact]
    public async Task SurfaceRendererReleasesAndReloadsImageBindingsWhenInactive()
    {
        var path = Path.Combine(_root, "inactive-surface.png");
        WriteSolidPng(path, 16, 12, SKColors.Blue);
        using var renderer = new PluginSurfaceRenderer(
            new PluginDataModel(),
            candidate => candidate,
            (_, _, _, _) => { },
            active: true);
        var visual = Assert.IsType<PluginVisualImage>(renderer.Render(new PluginUiNode
        {
            Id = "preview",
            Type = "image",
            Props = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(path, PluginJsonContext.Default.String)
            }
        }));

        await WaitForImageAsync(visual);
        Assert.NotNull(visual.Source);
        renderer.SetActive(false);
        Assert.Null(visual.Source);

        renderer.SetActive(true);
        await WaitForImageAsync(visual);
        Assert.NotNull(visual.Source);
    }

    [AvaloniaFact]
    public async Task HiddenPluginSurfaceWithoutRefreshTimerReplaysDeferredBroadcast()
    {
        var manifest = new PluginManifest
        {
            Id = "com.test.deferred-refresh",
            Name = "Deferred Refresh",
            Version = "1.0.0",
            ApiVersion = 1
        };
        var descriptor = new StoredPluginDescriptor(
            manifest,
            _root,
            WasmEntryPath: null,
            Path.Combine(_root, "refresh-data"),
            "local",
            "",
            IsBuiltIn: false,
            Enabled: true);
        var storage = new PluginStorageService(Path.Combine(_root, "refresh.db"));
        await using var session = new PluginSession(
            descriptor,
            [],
            Path.Combine(_root, "refresh-work"),
            storage,
            () => Task.CompletedTask);
        var view = new PluginSurfaceView(
            session,
            new PluginInvocation("inv", "cmd", [], session.WorkDirectory),
            new PluginSurfaceSchema(),
            ownsSession: false,
            showEmbeddedHeader: false,
            CancellationToken.None);
        try
        {
            view.UpdateActivity(false);
            view.IsVisible = false;
            view.NotifySurfaceRefresh(manifest.Id, "main");
            Dispatcher.UIThread.RunJobs();
            Assert.True(view.HasPendingBroadcastRefresh);

            view.UpdateActivity(true);
            view.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(view.HasPendingBroadcastRefresh);
        }
        finally { view.Dispose(); }
    }

    [Fact]
    public void DataModelRejectsOversizedValuesAndBoundsOutboundSnapshots()
    {
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["small"] = JsonSerializer.SerializeToElement("ok", PluginJsonContext.Default.String)
        });

        Assert.False(model.TrySet(
            "huge",
            JsonSerializer.SerializeToElement(
                new string('x', PluginDataModel.MaxValueBytes),
                PluginJsonContext.Default.String)));
        Assert.True(model.TrySnapshot(["small"], 128, out var snapshot, out var bytes));
        Assert.Single(snapshot);
        Assert.InRange(bytes, 1, 128);
        Assert.False(model.TrySnapshot(["small"], 2, out var empty, out _));
        Assert.Empty(empty);

        var chunk = new string('a', 1_900_000);
        int accepted = 0;
        for (int i = 0; i < 8; i++)
        {
            if (!model.TrySet(
                    $"chunk-{i}",
                    JsonSerializer.SerializeToElement(chunk, PluginJsonContext.Default.String)))
                break;
            accepted++;
        }
        Assert.InRange(accepted, 1, 4);

        var patch = new Dictionary<string, JsonElement>
        {
            ["too-large"] = JsonSerializer.SerializeToElement(
                new string('p', PluginDataModel.MaxValueBytes),
                PluginJsonContext.Default.String)
        };
        Assert.Throws<InvalidDataException>(() => model.ApplyPatch(patch));
        Assert.Null(model.Get("too-large"));
    }

    [Fact]
    public async Task BoundedLineReaderRejectsOrTruncatesOversizedLines()
    {
        var input = "alpha\r\n" + new string('b', 40) + "\nnext";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var bounded = new BoundedLineReader(reader, 32);
        Assert.Equal("alpha", await bounded.ReadLineAsync(Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => bounded.ReadLineAsync(Token).AsTask());

        await using var truncatedStream = new MemoryStream(Encoding.UTF8.GetBytes(input));
        using var truncatedReader = new StreamReader(truncatedStream, Encoding.UTF8);
        var truncated = new BoundedLineReader(truncatedReader, 5, truncateOverflow: true);
        Assert.Equal("alpha", await truncated.ReadLineAsync(Token));
        Assert.Equal("bbbbb…", await truncated.ReadLineAsync(Token));
        Assert.Equal("next", await truncated.ReadLineAsync(Token));
        Assert.Null(await truncated.ReadLineAsync(Token));
    }

    [Fact]
    public async Task ManagerLogsAreBoundedPerLineAndPerPlugin()
    {
        await using var manager = new PluginManager(Path.Combine(_root, "log-work"));
        await manager.InitializeAsync(Token);
        await manager.RecordErrorAsync(PluginManager.BuiltInId, new string('x', 20_000));
        var single = Assert.Single(manager.GetLogs(PluginManager.BuiltInId));
        Assert.True(single.Length < 3000);

        for (int i = 0; i < 600; i++)
            await manager.RecordErrorAsync(PluginManager.BuiltInId, new string('y', 1500));
        var logs = manager.GetLogs(PluginManager.BuiltInId);
        Assert.InRange(logs.Length, 1, 500);
        Assert.True(logs.Sum(line => line.Length) <= 256 * 1024);
    }

    [Fact]
    public async Task IdleServiceSessionsObserveCrossPluginLruLimit()
    {
        await using var manager = new PluginManager(Path.Combine(_root, "lru-work"), maxServiceSessions: 3);
        await manager.InitializeAsync(Token);
        var field = typeof(PluginManager).GetField("_descriptors", BindingFlags.Instance | BindingFlags.NonPublic);
        var descriptors = Assert.IsType<Dictionary<string, StoredPluginDescriptor>>(field!.GetValue(manager));
        for (int i = 0; i < 4; i++)
        {
            var id = $"com.test.service-{i}";
            descriptors[id] = new StoredPluginDescriptor(
                new PluginManifest { Id = id, Name = id, Version = "1.0.0", ApiVersion = 3 },
                _root,
                WasmEntryPath: null,
                Path.Combine(_root, "service-data-" + i),
                "local",
                "",
                IsBuiltIn: false,
                Enabled: true);
            Assert.Equal(1, await manager.InvokeServiceAsync(id, (_, _) => Task.FromResult(1), Token));
        }
        Assert.Equal(3, manager.ServiceSessionCount);
    }

    [Fact]
    public async Task StuckPluginSessionDisposalStillCompletesWithinBound()
    {
        var descriptor = new StoredPluginDescriptor(
            new PluginManifest
            {
                Id = "com.test.stuck-dispose",
                Name = "Stuck Dispose",
                Version = "1.0.0",
                ApiVersion = 3
            },
            _root,
            WasmEntryPath: null,
            Path.Combine(_root, "stuck-data"),
            "local",
            "",
            IsBuiltIn: false,
            Enabled: true);
        int released = 0;
        var session = new PluginSession(
            descriptor,
            [],
            Path.Combine(_root, "stuck-work"),
            new PluginStorageService(Path.Combine(_root, "stuck.db")),
            () =>
            {
                Interlocked.Increment(ref released);
                return Task.CompletedTask;
            });
        typeof(PluginSession)
            .GetField("_activeCalls", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, 1);

        var stopwatch = Stopwatch.StartNew();
        await session.DisposeAsync();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(1, released);
    }

    [Fact]
    public void DifferenceDecodeRejectsSourcesAboveSharedEncodedLimit()
    {
        var small = Path.Combine(_root, "small.png");
        WriteSolidPng(small, 8, 8, SKColors.Red);
        var oversized = Path.Combine(_root, "oversized.png");
        using (var stream = File.Create(oversized))
            stream.SetLength(BoundedImageDecoder.MaxEncodedBytes + 1);

        Assert.Null(PluginVisualImage.ComputeDifferencePixels(oversized, small, 3, Token));
    }

    [Fact]
    public async Task OpenSurfaceSessionReusesIdleWarmServiceWorkerAndReclaimsOnDispose()
    {
        using var env = new PluginTestEnvironment();
        var pkg = Path.Combine(PluginTestEnvironment.Repository,
            "Tests", "MacExplorer.Tests", "Fixtures", "Plugins", "com.macexplorer.image-compare.mexplug");
        Assert.SkipWhen(!File.Exists(pkg), $"Missing fixture: {pkg}");
        const string pluginId = "com.macexplorer.image-compare";

        await env.Manager.InstallAsync(pkg, "market", Token);
        await env.Manager.PrewarmServiceSessionAsync(pluginId, Token);
        Assert.Equal(1, env.Manager.ServiceSessionCount);
        Assert.Equal(0, env.Manager.SurfaceSessionCount);

        await using (var surfaceSession = await env.Manager.OpenSurfaceSessionAsync(pluginId, [], Token))
        {
            Assert.True(surfaceSession.IsWasmInitialized);
            Assert.Equal(0, env.Manager.ServiceSessionCount);
            Assert.Equal(1, env.Manager.SurfaceSessionCount);
        }

        Assert.Equal(0, env.Manager.SurfaceSessionCount);
        await env.Manager.InstallAsync(pkg, "market", Token);
    }

    [Fact]
    public async Task OpeningOrPrewarmingPluginSessionDoesNotRebuildSidebarItems()
    {
        using var env = new PluginTestEnvironment();
        var pkg = Path.Combine(PluginTestEnvironment.Repository,
            "Tests", "MacExplorer.Tests", "Fixtures", "Plugins", "com.macexplorer.svn-workspace.mexplug");
        Assert.SkipWhen(!File.Exists(pkg), $"Missing fixture: {pkg}");
        const string pluginId = "com.macexplorer.svn-workspace";

        await env.Manager.InstallAsync(pkg, "local", Token);
        using var coordinator = new PluginContributionCoordinator(env.Manager);
        var initialItems = coordinator.GetSidebarItems();
        var initialSvn = Assert.Single(initialItems);

        int sidebarChangedCount = 0;
        coordinator.SidebarItemsChanged += () => Interlocked.Increment(ref sidebarChangedCount);

        // Pre-warming and opening/closing a surface session flips BackgroundRunning,
        // which must NOT clear/rebuild sidebar items or fire SidebarItemsChanged.
        await env.Manager.PrewarmServiceSessionAsync(pluginId, Token);
        await using (var session = await env.Manager.OpenSurfaceSessionAsync(pluginId, [], Token))
        {
            Assert.Equal(0, sidebarChangedCount);
            Assert.Same(initialSvn, Assert.Single(coordinator.GetSidebarItems()));
        }

        Assert.Equal(0, sidebarChangedCount);
        Assert.Same(initialSvn, Assert.Single(coordinator.GetSidebarItems()));

        // Disabling the plugin DOES change sidebar contributions and must notify.
        await env.Manager.SetEnabledAsync(pluginId, false, Token);
        Assert.Equal(1, sidebarChangedCount);
        Assert.Empty(coordinator.GetSidebarItems());
    }

    [Fact]
    public void SurfaceSnapshotCacheValidatesSha256SizeCapAndInvalidatesOnCleanup()
    {
        var storage = new PluginStorageService(Path.Combine(_root, "snapshots.db"));
        var cache = new PluginSurfaceSnapshotCache(storage, maxMemoryEntries: 4, maxSnapshotBytes: 8 * 1024);

        var schema = new PluginSurfaceSchema
        {
            SurfaceId = "workspace",
            Title = "SVN 工作区",
            Root = new PluginUiNode
            {
                Type = "text",
                Props = new() { ["text"] = JsonSerializer.SerializeToElement("ok", PluginJsonContext.Default.String) }
            },
            DataModel = new()
            {
                ["status"] = JsonSerializer.SerializeToElement("clean", PluginJsonContext.Default.String)
            }
        };

        Assert.True(cache.Save("com.test.svn", "workspace", "zh-CN", "sha-v1", schema));
        Assert.True(cache.TryGet("com.test.svn", "workspace", "zh-CN", "sha-v1", out var fromMemory));
        Assert.Equal("SVN 工作区", fromMemory!.Title);

        // Reload through a fresh cache instance backed by the same SQLite store (simulating app restart).
        var freshCache = new PluginSurfaceSnapshotCache(storage, maxMemoryEntries: 4, maxSnapshotBytes: 8 * 1024);
        Assert.True(freshCache.TryGet("com.test.svn", "workspace", "zh-CN", "sha-v1", out var fromDisk));
        Assert.Equal("clean", fromDisk!.DataModel!["status"].GetString());

        // Mismatched plugin SHA-256 invalidates stale snapshot automatically.
        Assert.False(freshCache.TryGet("com.test.svn", "workspace", "zh-CN", "sha-v2", out _));
        Assert.False(freshCache.TryGet("com.test.svn", "workspace", "zh-CN", "sha-v1", out _));

        // Oversized schema is rejected cleanly.
        var hugeSchema = schema with
        {
            DataModel = new()
            {
                ["blob"] = JsonSerializer.SerializeToElement(new string('x', 16 * 1024), PluginJsonContext.Default.String)
            }
        };
        Assert.False(freshCache.Save("com.test.svn", "workspace", "zh-CN", "sha-v2", hugeSchema));

        // Explicit plugin invalidation clears both memory and disk.
        Assert.True(freshCache.Save("com.test.svn", "workspace", "zh-CN", "sha-v2", schema));
        freshCache.InvalidatePlugin("com.test.svn");
        Assert.Equal(0, freshCache.MemoryEntryCount);
        Assert.False(freshCache.TryGet("com.test.svn", "workspace", "zh-CN", "sha-v2", out _));
    }

    [AvaloniaFact]
    public async Task PluginSurfaceViewHydratesInPlaceWithoutRebuildingUnchangedRoot()
    {
        var storage = new PluginStorageService(Path.Combine(_root, "hydrate.db"));
        var descriptor = new StoredPluginDescriptor(
            new PluginManifest { Id = "com.test.hydrate", Name = "Hydrate Plugin" },
            _root,
            null,
            _root,
            "local",
            "sha-1",
            IsBuiltIn: false,
            Enabled: true);
        await using var session = new PluginSession(
            descriptor,
            [],
            Path.Combine(_root, "hydrate-work"),
            storage,
            () => Task.CompletedTask);
        var rootNode = new PluginUiNode
        {
            Type = "text",
            Bindings = new() { ["text"] = new PluginUiBinding { Path = "label" } }
        };
        var snapshot = new PluginSurfaceSchema
        {
            SurfaceId = "workspace",
            Title = "Cached Title",
            Root = rootNode,
            DataModel = new()
            {
                ["label"] = JsonSerializer.SerializeToElement("stale", PluginJsonContext.Default.String),
                ["oldKey"] = JsonSerializer.SerializeToElement("drop-me", PluginJsonContext.Default.String)
            }
        };

        using var view = PluginSurfaceView.CreateHydrating(
            "com.test.hydrate", "Hydrate Plugin", null, snapshot, showEmbeddedHeader: true, Token);
        Assert.True(view.IsHydrating);
        Assert.False(view.HasLiveSession);
        Assert.Equal(1, view.RootRebuildCount);

        var liveSchemaSameRoot = new PluginSurfaceSchema
        {
            SurfaceId = "workspace",
            Title = "Live Title",
            Root = rootNode,
            DataModel = new()
            {
                ["label"] = JsonSerializer.SerializeToElement("fresh", PluginJsonContext.Default.String)
            }
        };
        var invocation = new PluginInvocation("inv-1", "workspace", [], session.WorkDirectory);
        view.AttachLiveSession(session, invocation, liveSchemaSameRoot, ownsSession: false);

        Assert.False(view.IsHydrating);
        Assert.True(view.HasLiveSession);
        Assert.Equal("Live Title", view.CurrentTitle);
        Assert.Equal(1, view.RootRebuildCount); // Unchanged Root must NOT tear down & rebuild the visual tree!

        var liveSchemaDifferentRoot = liveSchemaSameRoot with
        {
            Root = new PluginUiNode
            {
                Type = "column",
                Children = [rootNode]
            }
        };
        view.AttachLiveSession(session, invocation, liveSchemaDifferentRoot, ownsSession: false);
        Assert.Equal(2, view.RootRebuildCount);
    }

    private static bool BuiltInBackgroundRunning(PluginManager manager)
        => Assert.Single(manager.Plugins, p => p.Manifest.Id == PluginManager.BuiltInId).BackgroundRunning;

    private async Task WaitForImageAsync(PluginVisualImage visual)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (visual.Source == null && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20, Token);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(visual.Source);
    }

    private static void AssertBitmapPlatformAttached(Bitmap bitmap, bool attached)
    {
        var property = typeof(Bitmap).GetProperty(
            "PlatformImpl",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(property);
        var platform = property!.GetValue(bitmap);
        if (attached)
        {
            Assert.NotNull(platform);
            return;
        }
        if (platform == null) return;
        var alive = platform.GetType().GetProperty("IsAlive", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(alive);
        Assert.False((bool)alive!.GetValue(platform)!);
    }

    private PluginManager CreateManager() =>
        new(Path.Combine(_root, "work-" + Guid.NewGuid().ToString("N")));

    private static void WriteSolidPng(string path, int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(color);
        WritePng(bitmap, path);
    }

    private static void WriteOrientedRedBlueJpeg(string path, int width, int height, int orientation)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        using (var red = new SKPaint { Color = SKColors.Red })
        using (var blue = new SKPaint { Color = SKColors.Blue })
        {
            canvas.DrawRect(new SKRect(0, 0, width / 2f, height), red);
            canvas.DrawRect(new SKRect(width / 2f, 0, width, height), blue);
        }
        using var jpeg = bitmap.Encode(SKEncodedImageFormat.Jpeg, 100);
        var bytes = jpeg.ToArray();
        byte[] exif = [0xff, 0xe1, 0, 34, 69, 120, 105, 102, 0, 0, 73, 73, 42, 0, 8, 0, 0, 0,
            1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0, 0, 0, 0, 0];
        File.WriteAllBytes(path, [.. bytes[..2], .. exif, .. bytes[2..]]);
    }

    private static void WriteNoisyPng(string path, int width, int height, int seed)
    {
        using var bitmap = new SKBitmap(width, height);
        var random = new Random(seed);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            bitmap.SetPixel(x, y, new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), 255));
        WritePng(bitmap, path);
    }

    private static void WritePng(SKBitmap bitmap, string path)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        data.SaveTo(stream);
    }
}
