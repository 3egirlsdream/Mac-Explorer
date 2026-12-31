using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Services.Preview;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class WinPdfPagesTests
{
    private static readonly byte[] SmallValidPng = CreateValidPng(8, 10);

    [Fact]
    public async Task LazyRender_PrioritizesVisiblePages_PrefetchesEdgeOnly_AndSkipsFarPages()
    {
        var pump = new TestUiPump();
        var session = new FakePdfSession(pageCount: 20, pngFactory: (_, _) => SmallValidPng);
        var factory = new FakePdfSessionFactory(session);

        using var controller = new WindowsPdfPreviewController(
            "/fake/doc.pdf",
            factory,
            pump.Post,
            maxMemoryPages: 6,
            maxMemoryBytes: 32 * 1024 * 1024);

        var reportedCodes = new List<int>();
        controller.LoadResultReported += code => reportedCodes.Add(code);
        controller.Start();

        await pump.PumpUntilAsync(() => controller.State == WindowsPdfLoadState.Ready);
        Assert.Equal(1, Assert.Single(reportedCodes));
        Assert.Equal(20, controller.PageCount);

        // Viewport 900x1100 shows page 0 (~1061px tall at 820px width) and top of page 1.
        // Desired window = [0, 3) => visible [0, 2) + 1-page edge prefetch [2].
        controller.UpdateViewport(viewportWidth: 900, viewportHeight: 1100, offsetY: 0, renderScaling: 1.0);

        await pump.PumpUntilAsync(() => controller.LoadedPageCount == 3);
        Assert.Equal(0, controller.VisibleFirst);
        Assert.Equal(2, controller.VisibleLastExclusive);

        Assert.NotNull(controller.Pages[0].ImageSource);
        Assert.NotNull(controller.Pages[1].ImageSource);
        Assert.NotNull(controller.Pages[2].ImageSource);
        for (var i = 3; i < 20; i++)
            Assert.Null(controller.Pages[i].ImageSource);

        var rendered = session.RenderedPages.ToArray();
        Assert.Equal(new[] { 0, 1, 2 }, rendered);

        controller.Dispose();
        await controller.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        session.AssertSingleThreadedAndCleanlyDisposed(factory.OpenThreadId);
    }

    [Fact]
    public async Task ScrollAway_EvictsOffscreenPages_CancelsStaleRender_AndRerendersOnReturn()
    {
        var pump = new TestUiPump();
        var page1Entered = new ManualResetEventSlim(false);
        var page1Canceled = new ManualResetEventSlim(false);
        var blockPage1Once = 1;

        var session = new FakePdfSession(
            pageCount: 15,
            pngFactory: (pageIndex, token) =>
            {
                if (pageIndex == 1 && Interlocked.Exchange(ref blockPage1Once, 0) == 1)
                {
                    page1Entered.Set();
                    try
                    {
                        Task.Delay(TimeSpan.FromSeconds(10), token).GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        page1Canceled.Set();
                        throw;
                    }
                }
                return SmallValidPng;
            });
        var factory = new FakePdfSessionFactory(session);

        using var controller = new WindowsPdfPreviewController(
            "/fake/scroll.pdf",
            factory,
            pump.Post,
            maxMemoryPages: 6,
            maxMemoryBytes: 32 * 1024 * 1024);

        controller.Start();
        await pump.PumpUntilAsync(() => controller.State == WindowsPdfLoadState.Ready);

        // Start at top: page 0 renders quickly, then page 1 blocks inside RenderPagePng.
        controller.UpdateViewport(viewportWidth: 900, viewportHeight: 1100, offsetY: 0, renderScaling: 1.0);
        await pump.PumpUntilAsync(() => controller.Pages[0].ImageSource != null);
        Assert.True(page1Entered.Wait(TimeSpan.FromSeconds(5)));

        // Jump far down to page 10 while page 1 is actively rendering.
        var page10Top = PdfContinuousLayout.PageTop(controller.AspectRatios, 900, 10);
        controller.UpdateViewport(viewportWidth: 900, viewportHeight: 1100, offsetY: page10Top, renderScaling: 1.0);

        // Page 0 must be evicted immediately and page 1's in-flight render must be canceled.
        Assert.Null(controller.Pages[0].ImageSource);
        Assert.True(page1Canceled.Wait(TimeSpan.FromSeconds(5)));

        // New visible + edge window around page 10 renders cleanly.
        await pump.PumpUntilAsync(() =>
            controller.Pages[10].ImageSource != null && controller.Pages[9].ImageSource != null);
        Assert.Null(controller.Pages[0].ImageSource);
        Assert.Null(controller.Pages[1].ImageSource);

        // Scroll back to top: previously evicted page 0 and canceled page 1 render cleanly.
        controller.UpdateViewport(viewportWidth: 900, viewportHeight: 1100, offsetY: 0, renderScaling: 1.0);
        await pump.PumpUntilAsync(() =>
            controller.Pages[0].ImageSource != null && controller.Pages[1].ImageSource != null);

        controller.Dispose();
        await controller.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        session.AssertSingleThreadedAndCleanlyDisposed(factory.OpenThreadId);
    }

    [Fact]
    public async Task MemoryBudget_EnforcesPageCountAndDecodedRgbaByteCaps()
    {
        var pump = new TestUiPump();
        // 100x100 PNG => 40,000 decoded RGBA bytes per page.
        var bigHeaderPng = CreateValidPng(100, 100);
        Assert.Equal(40_000L, WindowsPdfPreviewController.EstimateDecodedMemoryBytes(bigHeaderPng));

        // Short aspect ratio (0.2) so many pages fit in viewport at once.
        var session = new FakePdfSession(
            pageCount: 10,
            pageSizeFactory: _ => (800.0, 160.0),
            pngFactory: (_, _) => bigHeaderPng);
        var factory = new FakePdfSessionFactory(session);

        // Cap at 80,000 bytes => at most 2 pages in memory simultaneously.
        using var controller = new WindowsPdfPreviewController(
            "/fake/budget.pdf",
            factory,
            pump.Post,
            maxMemoryPages: 6,
            maxMemoryBytes: 80_000L);

        controller.Start();
        await pump.PumpUntilAsync(() => controller.State == WindowsPdfLoadState.Ready);

        // Wait until all 10 pages' aspect ratios are applied so 5 pages fit in the viewport at once.
        await pump.PumpUntilAsync(() => controller.AspectRatios.All(a => Math.Abs(a - 0.2) < 0.001));

        controller.UpdateViewport(viewportWidth: 900, viewportHeight: 900, offsetY: 0, renderScaling: 1.0);
        await pump.PumpUntilAsync(() => controller.Pages[4].ImageSource != null);

        Assert.True(controller.LoadedPageCount <= 2, $"Expected <= 2 pages cached, got {controller.LoadedPageCount}");
        Assert.True(controller.LoadedMemoryBytes <= 80_000L, $"Expected <= 80000 bytes, got {controller.LoadedMemoryBytes}");
        Assert.True(controller.LoadedPageCount >= 1);
        Assert.True(session.RenderedPages.Count >= 5);

        controller.Dispose();
        await controller.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        session.AssertSingleThreadedAndCleanlyDisposed(factory.OpenThreadId);
    }

    [Fact]
    public async Task DisposeDuringInFlightRender_CancelsAndDisposesStrictlyOnSingleWorkerThreadWithoutOverlap()
    {
        var pump = new TestUiPump();
        var renderEntered = new ManualResetEventSlim(false);
        var renderObservedCancel = new ManualResetEventSlim(false);

        var session = new FakePdfSession(
            pageCount: 5,
            pngFactory: (_, token) =>
            {
                renderEntered.Set();
                try
                {
                    Task.Delay(TimeSpan.FromSeconds(10), token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    renderObservedCancel.Set();
                    // Simulate slight native unwind work before returning.
                    Thread.Sleep(20);
                    throw;
                }
                return SmallValidPng;
            });
        var factory = new FakePdfSessionFactory(session);

        var controller = new WindowsPdfPreviewController("/fake/cancel.pdf", factory, pump.Post);
        controller.Start();
        await pump.PumpUntilAsync(() => controller.State == WindowsPdfLoadState.Ready);

        controller.UpdateViewport(900, 1000, 0, 1.0);
        Assert.True(renderEntered.Wait(TimeSpan.FromSeconds(5)));

        // Dispose from caller thread while worker is inside RenderPagePng.
        controller.Dispose();
        controller.Dispose(); // Idempotent second dispose.

        Assert.True(renderObservedCancel.Wait(TimeSpan.FromSeconds(5)));
        await controller.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, controller.LoadedPageCount);
        Assert.Equal(0, controller.LoadedMemoryBytes);
        session.AssertSingleThreadedAndCleanlyDisposed(factory.OpenThreadId);
    }

    [Fact]
    public async Task DisposeDuringInFlightOpen_CancelsAndDisposesLateSessionOnWorkerThread()
    {
        var pump = new TestUiPump();
        var openEntered = new ManualResetEventSlim(false);
        var lateSession = new FakePdfSession(pageCount: 3, pngFactory: (_, _) => SmallValidPng);
        var factory = new FakePdfSessionFactory(
            openOverride: (string path, CancellationToken token, out bool locked) =>
            {
                locked = false;
                openEntered.Set();
                while (!token.IsCancellationRequested)
                    Thread.Sleep(5);
                // Return a session even after cancel to verify worker still disposes it safely on its thread.
                return lateSession;
            });

        var controller = new WindowsPdfPreviewController("/fake/slow-open.pdf", factory, pump.Post);
        controller.Start();
        Assert.True(openEntered.Wait(TimeSpan.FromSeconds(5)));

        controller.Dispose();
        await controller.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(5));

        lateSession.AssertSingleThreadedAndCleanlyDisposed(factory.OpenThreadId);
    }

    [Fact]
    public async Task PasswordProtectedPdf_ReportsCode2_AndRendersExplicitPasswordPrompt()
    {
        var pump = new TestUiPump();
        var factory = new FakePdfSessionFactory(
            openOverride: (string _, CancellationToken _, out bool locked) =>
            {
                locked = true;
                return null;
            });

        var reported = new List<int>();
        using var view = new WindowsPdfPages("/fake/locked.pdf", factory, pump.Post)
        {
            OnLoadResult = code => reported.Add(code)
        };

        view.MountForTest();
        await pump.PumpUntilAsync(() => view.ControllerForTest?.State == WindowsPdfLoadState.PasswordProtected);

        Assert.Equal(2, Assert.Single(reported));

        var node = Assert.IsType<Div>(view.BuildForTest());
        Assert.Equal("password-protected", node.Attributes["data-status"]);
        Assert.Contains("加密", node.Attributes["aria-label"]);

        view.UnmountForTest();
        await view.WorkerCompletionForTest.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task OpenFailure_ReportsCode0_AndRendersExplicitFailureMessage()
    {
        var pump = new TestUiPump();
        var factory = new FakePdfSessionFactory(
            openOverride: (string _, CancellationToken _, out bool locked) =>
            {
                locked = false;
                return null;
            });

        var reported = new List<int>();
        using var view = new WindowsPdfPages("/fake/corrupt.pdf", factory, pump.Post)
        {
            OnLoadResult = code => reported.Add(code)
        };

        view.MountForTest();
        await pump.PumpUntilAsync(() => view.ControllerForTest?.State == WindowsPdfLoadState.Failed);

        Assert.Equal(0, Assert.Single(reported));

        var node = Assert.IsType<Div>(view.BuildForTest());
        Assert.Equal("failed", node.Attributes["data-status"]);
        Assert.Contains("无法打开", node.Attributes["aria-label"]);

        view.UnmountForTest();
        await view.WorkerCompletionForTest.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task PerPageRenderFailure_IsIsolatedAndRecoverableViaRetry()
    {
        var pump = new TestUiPump();
        var failPage1Once = 1;
        var session = new FakePdfSession(
            pageCount: 4,
            pngFactory: (pageIndex, _) =>
            {
                if (pageIndex == 1 && Interlocked.Exchange(ref failPage1Once, 0) == 1)
                    return null;
                return SmallValidPng;
            });
        var factory = new FakePdfSessionFactory(session);

        using var view = new WindowsPdfPages("/fake/partial-fail.pdf", factory, pump.Post);
        view.MountForTest();
        await pump.PumpUntilAsync(() => view.ControllerForTest?.State == WindowsPdfLoadState.Ready);

        view.UpdateViewport(900, 1200, 1.0);
        await pump.PumpUntilAsync(() =>
            view.ControllerForTest!.Pages[0].ImageSource != null
            && view.ControllerForTest.Pages[1].Failed);

        Assert.NotNull(view.ControllerForTest!.Pages[0].ImageSource);
        Assert.Null(view.ControllerForTest.Pages[1].ImageSource);
        Assert.True(view.ControllerForTest.Pages[1].Failed);

        var stackBeforeRetry = Assert.IsType<Div>(view.BuildPageStackForTest());
        var failedCard = stackBeforeRetry.Children.OfType<Div>()
            .Single(c => c.Attributes["data-page-index"] == "1");
        Assert.Equal("true", failedCard.Attributes["data-page-failed"]);

        // Retry page 1 -> recovers cleanly.
        view.ControllerForTest.RetryPage(1);
        await pump.PumpUntilAsync(() => view.ControllerForTest.Pages[1].ImageSource != null);
        Assert.False(view.ControllerForTest.Pages[1].Failed);

        view.UnmountForTest();
        await view.WorkerCompletionForTest.WaitAsync(TimeSpan.FromSeconds(5));
        session.AssertSingleThreadedAndCleanlyDisposed(factory.OpenThreadId);
    }

    [Fact]
    public async Task ComponentBuild_CentersPageCardsWithPdfContinuousLayoutGeometry_AndPopulatesImageSources()
    {
        // Also verify public single-arg constructor contract exists and constructs safely.
        using var publicView = new WindowsPdfPages("/fake/public-ctor.pdf");
        Assert.Equal("/fake/public-ctor.pdf", publicView.FilePath);

        var pump = new TestUiPump();
        // Mix portrait (600x800 => 4/3) and landscape (800x400 => 0.5) pages.
        var session = new FakePdfSession(
            pageCount: 12,
            pageSizeFactory: i => i == 1 ? (800.0, 400.0) : (600.0, 800.0),
            pngFactory: (_, _) => SmallValidPng);
        var factory = new FakePdfSessionFactory(session);

        using var view = new WindowsPdfPages("/fake/layout.pdf", factory, pump.Post);
        view.MountForTest();
        await pump.PumpUntilAsync(() => view.ControllerForTest?.State == WindowsPdfLoadState.Ready);

        // Wait for first pages' aspect ratios to be probed.
        await pump.PumpUntilAsync(() =>
            Math.Abs(view.ControllerForTest!.AspectRatios[0] - (800.0 / 600.0)) < 0.001
            && Math.Abs(view.ControllerForTest.AspectRatios[1] - 0.5) < 0.001);

        // Narrow viewport (648px) => PageWidth = 648 - 48 = 600px.
        view.UpdateViewport(648, 1200, 1.0);
        await pump.PumpUntilAsync(() =>
            view.ControllerForTest!.Pages[0].ImageSource != null
            && view.ControllerForTest.Pages[1].ImageSource != null);

        var stack = Assert.IsType<Div>(view.BuildPageStackForTest());
        Assert.Contains("align-items:center", stack.Style.Text);
        Assert.Contains("padding:18px 0 18px 0", stack.Style.Text);

        var cards = stack.Children.OfType<Div>()
            .Where(d => d.Class.Text == "win-pdf-page-card")
            .ToList();
        Assert.True(cards.Count >= 2);
        Assert.True(cards.Count < 12, "Virtualization should materialize only nearby pages plus spacers.");

        // Page 0: 600px wide, 600 * (800/600) = 800px tall, 24px horizontal margin, 16px vertical gap, 10px radius.
        var card0 = cards.Single(c => c.Attributes["data-page-index"] == "0");
        Assert.Contains("width:600px;", card0.Style.Text);
        Assert.Contains("height:800px;", card0.Style.Text);
        Assert.Contains("margin:0 24px 16px 24px;", card0.Style.Text);
        Assert.Contains("border-radius:10px;", card0.Style.Text);
        var img0 = Assert.Single(card0.Children.OfType<Image>());
        Assert.NotNull(img0.Source);

        // Page 1 (landscape 2:1): 600px wide, 300px tall.
        var card1 = cards.Single(c => c.Attributes["data-page-index"] == "1");
        Assert.Contains("width:600px;", card1.Style.Text);
        Assert.Contains("height:300px;", card1.Style.Text);
        var img1 = Assert.Single(card1.Children.OfType<Image>());
        Assert.NotNull(img1.Source);

        // Wide viewport (1200px) clamps width to MaxPageWidth (820px).
        view.UpdateViewport(1200, 1200, 2.0);
        var wideStack = Assert.IsType<Div>(view.BuildPageStackForTest());
        var wideCard0 = wideStack.Children.OfType<Div>().First(c => c.Class.Text == "win-pdf-page-card");
        Assert.Contains("width:820px;", wideCard0.Style.Text);

        // Unmount releases cached pages and disposes session on worker thread.
        var controller = view.ControllerForTest!;
        view.UnmountForTest();
        await view.WorkerCompletionForTest.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, controller.LoadedPageCount);
        Assert.Equal(0, controller.LoadedMemoryBytes);
        session.AssertSingleThreadedAndCleanlyDisposed(factory.OpenThreadId);
    }

    [Fact]
    public void TargetMaxEdge_RespectsViewportWidthScalingAndBounds()
    {
        var edge1x = WindowsPdfPreviewController.ComputeTargetMaxEdge(900, 700, 1.0);
        var edge2x = WindowsPdfPreviewController.ComputeTargetMaxEdge(900, 700, 2.0);
        var edgeTiny = WindowsPdfPreviewController.ComputeTargetMaxEdge(200, 200, 1.0);

        Assert.True(edge1x >= 820);
        Assert.True(edge2x > edge1x);
        Assert.Equal(640, edgeTiny);
    }

    // ── Test Doubles & Helpers ──

    private sealed class TestUiPump
    {
        private readonly ConcurrentQueue<Action> _queue = new();
        private readonly SemaphoreSlim _signal = new(0);

        public void Post(Action action)
        {
            _queue.Enqueue(action);
            _signal.Release();
        }

        public async Task PumpUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (true)
            {
                while (_queue.TryDequeue(out var action))
                    action();

                if (predicate())
                    return;

                var remaining = (int)(deadline - Environment.TickCount64);
                if (remaining <= 0)
                    throw new TimeoutException("Timed out waiting for expected UI controller state.");

                await _signal.WaitAsync(Math.Min(remaining, 50)).ConfigureAwait(false);
            }
        }
    }

    private sealed class FakePdfSessionFactory : IWindowsPdfSessionFactory
    {
        private readonly FakePdfSession? _session;
        private readonly OpenDelegate? _openOverride;

        public delegate IWindowsPdfSession? OpenDelegate(string path, CancellationToken token, out bool isPasswordProtected);

        public FakePdfSessionFactory(FakePdfSession session)
        {
            _session = session;
        }

        public FakePdfSessionFactory(OpenDelegate openOverride)
        {
            _openOverride = openOverride;
        }

        public bool IsPlatformSupported => true;
        public int OpenThreadId { get; private set; } = -1;

        public IWindowsPdfSession? TryOpen(string path, CancellationToken token, out bool isPasswordProtected)
        {
            OpenThreadId = Environment.CurrentManagedThreadId;
            if (_openOverride != null)
                return _openOverride(path, token, out isPasswordProtected);
            isPasswordProtected = false;
            return _session;
        }
    }

    private sealed class FakePdfSession : IWindowsPdfSession
    {
        private readonly Func<int, (double W, double H)> _pageSizeFactory;
        private readonly Func<int, CancellationToken, byte[]?> _pngFactory;
        private readonly ConcurrentQueue<int> _renderedPages = new();
        private readonly ConcurrentBag<int> _threadIds = new();
        private int _activeCalls;
        private int _maxConcurrentCalls;
        private int _disposeCount;

        public FakePdfSession(
            int pageCount,
            Func<int, (double W, double H)>? pageSizeFactory = null,
            Func<int, CancellationToken, byte[]?>? pngFactory = null)
        {
            PageCount = pageCount;
            _pageSizeFactory = pageSizeFactory ?? (_ => (612.0, 792.0));
            _pngFactory = pngFactory ?? ((_, _) => SmallValidPng);
        }

        public int PageCount { get; }
        public IReadOnlyCollection<int> RenderedPages => _renderedPages;
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public bool TryGetPageSize(int pageIndex, out double width, out double height)
        {
            EnterSingleThreadGuard();
            try
            {
                var (w, h) = _pageSizeFactory(pageIndex);
                width = w;
                height = h;
                return true;
            }
            finally
            {
                ExitSingleThreadGuard();
            }
        }

        public byte[]? RenderPagePng(int pageIndex, int maxEdgePx, CancellationToken token)
        {
            EnterSingleThreadGuard();
            try
            {
                _renderedPages.Enqueue(pageIndex);
                return _pngFactory(pageIndex, token);
            }
            finally
            {
                ExitSingleThreadGuard();
            }
        }

        public void Dispose()
        {
            EnterSingleThreadGuard();
            try
            {
                Interlocked.Increment(ref _disposeCount);
            }
            finally
            {
                ExitSingleThreadGuard();
            }
        }

        public void AssertSingleThreadedAndCleanlyDisposed(int expectedThreadId)
        {
            Assert.Equal(1, DisposeCount);
            Assert.Equal(1, Volatile.Read(ref _maxConcurrentCalls));
            Assert.True(expectedThreadId >= 0);
            foreach (var tid in _threadIds)
                Assert.Equal(expectedThreadId, tid);
        }

        private void EnterSingleThreadGuard()
        {
            _threadIds.Add(Environment.CurrentManagedThreadId);
            var concurrent = Interlocked.Increment(ref _activeCalls);
            while (true)
            {
                var prev = Volatile.Read(ref _maxConcurrentCalls);
                if (concurrent <= prev) break;
                if (Interlocked.CompareExchange(ref _maxConcurrentCalls, concurrent, prev) == prev)
                    break;
            }
        }

        private void ExitSingleThreadGuard()
        {
            Interlocked.Decrement(ref _activeCalls);
        }
    }

    private static byte[] CreateValidPng(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // 8-bit depth
        ihdr[9] = 2; // RGB
        WriteChunk(ms, "IHDR"u8, ihdr);

        using (var raw = new MemoryStream())
        {
            var row = new byte[1 + width * 3];
            for (var y = 0; y < height; y++)
                raw.Write(row, 0, row.Length);

            using var compressed = new MemoryStream();
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(raw.GetBuffer(), 0, (int)raw.Length);

            WriteChunk(ms, "IDAT"u8, compressed.ToArray());
        }

        WriteChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        output.Write(lenBuf);
        output.Write(type);
        output.Write(data);

        var crc = ComputeCrc32(type, data);
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, crc);
        output.Write(lenBuf);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        return ~crc;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            crc ^= span[i];
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return crc;
    }
}
