using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[CollectionDefinition("ContentMatchNavigationParity", DisableParallelization = true)]
public sealed class ContentMatchNavigationParityCollection;

[Collection("ContentMatchNavigationParity")]
public sealed class ContentMatchNavigationParityTests
{
    // Minimal valid 1x1 RGBA PNG for synthetic PDF page render responses (zero real file I/O).
    private static readonly byte[] TinyPngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];

    // ── Windows PDF Scroll Target Lifecycle ──

    [Fact]
    public async Task WindowsPdfPages_NavigateBeforeReady_ScrollsToTargetPageWhenReadyAndLayoutAvailable()
    {
        const int pageCount = 12;
        const double viewportWidth = 800;
        const double viewportHeight = 600;
        var ui = new ManualUiQueue();
        var session = new FakeWindowsPdfSession(pageCount);
        var factory = new FakeWindowsPdfSessionFactory(session);
        var scrollTarget = new FakePdfScrollTarget { IsLayoutReady = false };

        using var pages = new WindowsPdfPages(
            "/virtual/report.pdf",
            factory,
            uiDispatcher: ui.Enqueue,
            scrollTarget: scrollTarget);

        // Navigate before mount / before PDF open completes.
        pages.NavigateTo(6, "budget");
        Assert.Equal(6, pages.PendingNavigatePageForTest);

        pages.MountForTest();
        await WaitUntilAsync(() =>
        {
            ui.Drain();
            return pages.ControllerForTest?.State == WindowsPdfLoadState.Ready;
        });

        // Layout is not ready yet: pending target must be retained without premature scrolling.
        Assert.Equal(6, pages.PendingNavigatePageForTest);
        Assert.Empty(scrollTarget.ScrollCalls);

        // Simulate DOM layout completing with full document content height.
        var totalHeight = PdfContinuousLayout.PageTop(
            pages.ControllerForTest!.AspectRatios,
            viewportWidth,
            pageCount) - PdfContinuousLayout.VerticalInset;
        scrollTarget.SetLayout(viewportWidth, viewportHeight, totalHeight, offsetY: 0, isLayoutReady: true);

        pages.SyncViewportFromDomForTest();
        ui.Drain();

        var expectedOffset = PdfContinuousLayout.PageTop(
            pages.ControllerForTest.AspectRatios,
            viewportWidth,
            5) - PdfContinuousLayout.VerticalInset;

        Assert.Null(pages.PendingNavigatePageForTest);
        Assert.Equal(6, pages.StickyNavigatePageForTest);
        Assert.NotEmpty(scrollTarget.ScrollCalls);
        Assert.Equal(expectedOffset, scrollTarget.OffsetY, precision: 2);
        Assert.Equal(expectedOffset, pages.LastAppliedScrollOffsetYForTest, precision: 2);
        Assert.InRange(5, pages.ControllerForTest.VisibleFirst, pages.ControllerForTest.VisibleLastExclusive - 1);

        // Verify materialized stack includes target page 6 (index 5) and top spacer.
        var stack = pages.BuildPageStackForTest();
        Assert.NotNull(stack);
        Assert.True(FindNodes(stack!, n => n is Div d && d.Key == "win-pdf-top-spacer").Count == 1);
        Assert.True(FindNodes(stack!, n => n is Div d && d.Attributes["data-page-index"] == "5").Count == 1);

        // Verify Build wires AppScrollArea with the page view's ScrollController.
        var built = pages.BuildForTest();
        var scrollInner = FindNodes(built, n => n is Div d && d.Key == "win-pdf-scroll-inner")
            .OfType<Div>()
            .Single();
        Assert.Same(pages.ScrollControllerForTest, scrollInner.ScrollController);

        pages.UnmountForTest();
        await pages.WorkerCompletionForTest.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WindowsPdfPages_MultipleSwitchesAndPage1Reset_AppliesTargetsAndClampsRange()
    {
        const int pageCount = 10;
        const double viewportWidth = 800;
        const double viewportHeight = 600;
        var ui = new ManualUiQueue();
        var session = new FakeWindowsPdfSession(pageCount);
        var factory = new FakeWindowsPdfSessionFactory(session);
        var scrollTarget = new FakePdfScrollTarget();

        using var pages = new WindowsPdfPages(
            "/virtual/manual.pdf",
            factory,
            uiDispatcher: ui.Enqueue,
            scrollTarget: scrollTarget);

        pages.MountForTest();
        await WaitUntilAsync(() =>
        {
            ui.Drain();
            return pages.ControllerForTest?.State == WindowsPdfLoadState.Ready;
        });

        var totalHeight = PdfContinuousLayout.PageTop(
            pages.ControllerForTest!.AspectRatios,
            viewportWidth,
            pageCount) - PdfContinuousLayout.VerticalInset;
        scrollTarget.SetLayout(viewportWidth, viewportHeight, totalHeight, offsetY: 0, isLayoutReady: true);
        pages.SyncViewportFromDomForTest();

        // Jump to page 4.
        pages.NavigateTo(4);
        var expectedPage4 = PdfContinuousLayout.PageTop(pages.ControllerForTest.AspectRatios, viewportWidth, 3)
            - PdfContinuousLayout.VerticalInset;
        Assert.Equal(expectedPage4, scrollTarget.OffsetY, precision: 2);
        Assert.Equal(4, pages.StickyNavigatePageForTest);

        // Switch to page 8.
        pages.NavigateTo(8);
        var expectedPage8 = PdfContinuousLayout.PageTop(pages.ControllerForTest.AspectRatios, viewportWidth, 7)
            - PdfContinuousLayout.VerticalInset;
        Assert.Equal(expectedPage8, scrollTarget.OffsetY, precision: 2);
        Assert.Equal(8, pages.StickyNavigatePageForTest);

        // Clamp out-of-range page 999 to last page / maxScrollY.
        pages.NavigateTo(999);
        var maxScroll = Math.Max(0.0, totalHeight - viewportHeight);
        Assert.Equal(pageCount, pages.StickyNavigatePageForTest);
        Assert.InRange(scrollTarget.OffsetY, 0.0, maxScroll + 0.01);
        Assert.True(scrollTarget.OffsetY > expectedPage8);

        // Reset to page 1 (and verify page <= 0 also resets to 0).
        pages.NavigateTo(1);
        Assert.Equal(0.0, scrollTarget.OffsetY, precision: 2);
        Assert.Equal(1, pages.StickyNavigatePageForTest);
        Assert.Equal(0, pages.ControllerForTest.VisibleFirst);

        pages.NavigateTo(0);
        Assert.Equal(0.0, scrollTarget.OffsetY, precision: 2);
        Assert.Equal(1, pages.StickyNavigatePageForTest);

        pages.UnmountForTest();
        await pages.WorkerCompletionForTest.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WindowsPdfPages_RapidNavigateBeforeLayout_OnlyAppliesLatestGeneration()
    {
        const int pageCount = 12;
        const double viewportWidth = 800;
        const double viewportHeight = 600;
        var ui = new ManualUiQueue();
        var session = new FakeWindowsPdfSession(pageCount);
        var factory = new FakeWindowsPdfSessionFactory(session);
        var scrollTarget = new FakePdfScrollTarget { IsLayoutReady = false };

        using var pages = new WindowsPdfPages(
            "/virtual/rapid.pdf",
            factory,
            uiDispatcher: ui.Enqueue,
            scrollTarget: scrollTarget);

        pages.MountForTest();
        await WaitUntilAsync(() =>
        {
            ui.Drain();
            return pages.ControllerForTest?.State == WindowsPdfLoadState.Ready;
        });

        pages.NavigateTo(3);
        pages.NavigateTo(9);
        pages.NavigateTo(5);
        Assert.Equal(5, pages.PendingNavigatePageForTest);
        Assert.Empty(scrollTarget.ScrollCalls);

        var totalHeight = PdfContinuousLayout.PageTop(
            pages.ControllerForTest!.AspectRatios,
            viewportWidth,
            pageCount) - PdfContinuousLayout.VerticalInset;
        scrollTarget.SetLayout(viewportWidth, viewportHeight, totalHeight, offsetY: 0, isLayoutReady: true);
        ui.Drain();

        var expectedPage5 = PdfContinuousLayout.PageTop(pages.ControllerForTest.AspectRatios, viewportWidth, 4)
            - PdfContinuousLayout.VerticalInset;
        Assert.Single(scrollTarget.ScrollCalls);
        Assert.Equal(expectedPage5, scrollTarget.ScrollCalls[0], precision: 2);
        Assert.Equal(5, pages.StickyNavigatePageForTest);

        pages.UnmountForTest();
        await pages.WorkerCompletionForTest.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WindowsPdfPages_AspectProbeRealignsStickyTarget_AndUserScrollRelinquishesSticky()
    {
        const int pageCount = 8;
        const double viewportWidth = 800;
        const double viewportHeight = 600;
        var ui = new ManualUiQueue();
        using var allowAspectProbe = new ManualResetEventSlim(false);
        var session = new FakeWindowsPdfSession(
            pageCount,
            pageWidth: 800,
            pageHeight: 400, // 0.5 aspect ratio (landscape) vs default ~1.294
            aspectProbeGate: allowAspectProbe);
        var factory = new FakeWindowsPdfSessionFactory(session);
        var scrollTarget = new FakePdfScrollTarget();

        using var pages = new WindowsPdfPages(
            "/virtual/landscape.pdf",
            factory,
            uiDispatcher: ui.Enqueue,
            scrollTarget: scrollTarget);

        try
        {
            pages.MountForTest();
            await WaitUntilAsync(() =>
            {
                ui.Drain();
                return pages.ControllerForTest?.State == WindowsPdfLoadState.Ready;
            });

            var initialTotal = PdfContinuousLayout.PageTop(
                pages.ControllerForTest!.AspectRatios,
                viewportWidth,
                pageCount) - PdfContinuousLayout.VerticalInset;
            scrollTarget.SetLayout(viewportWidth, viewportHeight, initialTotal, offsetY: 0, isLayoutReady: true);

            pages.NavigateTo(6);
            var defaultOffset = scrollTarget.OffsetY;
            Assert.True(defaultOffset > 0);
            Assert.Equal(6, pages.StickyNavigatePageForTest);

            // Allow aspect probing to report true 0.5 aspect ratios and update content height.
            allowAspectProbe.Set();
            await WaitUntilAsync(() =>
            {
                var updatedTotal = PdfContinuousLayout.PageTop(
                    pages.ControllerForTest.AspectRatios,
                    viewportWidth,
                    pageCount) - PdfContinuousLayout.VerticalInset;
                scrollTarget.ContentHeight = updatedTotal;
                ui.Drain();
                return pages.ControllerForTest.AspectRatios.Take(5).All(r => Math.Abs(r - 0.5) < 0.01);
            });

            var realignedExpected = PdfContinuousLayout.PageTop(
                pages.ControllerForTest.AspectRatios,
                viewportWidth,
                5) - PdfContinuousLayout.VerticalInset;
            Assert.True(realignedExpected < defaultOffset);
            Assert.Equal(realignedExpected, scrollTarget.OffsetY, precision: 2);

            // Once the user manually scrolls elsewhere, sticky alignment is relinquished.
            scrollTarget.OffsetY = 120;
            pages.SyncViewportFromDomForTest();
            Assert.Null(pages.StickyNavigatePageForTest);
            Assert.Equal(120, scrollTarget.OffsetY, precision: 2);
        }
        finally
        {
            allowAspectProbe.Set();
            pages.UnmountForTest();
            await pages.WorkerCompletionForTest.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task WindowsPdfPages_DisposeBeforeLateCallbacks_IgnoresScrollAndLoadCallbacks()
    {
        var ui = new ManualUiQueue();
        using var openedSignal = new ManualResetEventSlim(false);
        var session = new FakeWindowsPdfSession(pageCount: 6);
        var factory = new FakeWindowsPdfSessionFactory(session, onOpened: () => openedSignal.Set());
        var scrollTarget = new FakePdfScrollTarget();
        scrollTarget.SetLayout(800, 600, 6000, offsetY: 0, isLayoutReady: true);

        var loadResults = new List<int>();
        var pages = new WindowsPdfPages(
            "/virtual/late.pdf",
            factory,
            uiDispatcher: ui.Enqueue,
            scrollTarget: scrollTarget)
        {
            OnLoadResult = code => loadResults.Add(code)
        };

        pages.NavigateTo(4);
        pages.MountForTest();

        // Wait until worker opens the PDF and enqueues its Ready UI callback (in addition to mount sync),
        // then dispose BEFORE draining so the queued callbacks arrive late.
        Assert.True(openedSignal.Wait(TimeSpan.FromSeconds(4)));
        await WaitUntilAsync(() => ui.Count >= 2);
        pages.UnmountForTest();

        // Drain all queued late callbacks after dispose: must be completely ignored.
        ui.Drain();
        await pages.WorkerCompletionForTest.WaitAsync(TimeSpan.FromSeconds(5));
        ui.Drain();

        Assert.Empty(loadResults);
        Assert.Empty(scrollTarget.ScrollCalls);
        Assert.Null(pages.PendingNavigatePageForTest);
    }

    // ── DocumentPreviewHost & macOS PDF Native Parity ──

    [Fact]
    public void DocumentPreviewHost_NavigateBeforeBuild_QueuesAndClearsOnSourceChangeOrDispose()
    {
        using var host = new AwDocumentPreviewHost("/virtual/first.pdf", isPdf: true);
        host.NavigateTo(4, "needle");
        Assert.Equal((4, "needle"), host.PendingNavigateForTest);

        // Changing source via AdoptProps must clear stale pending navigation.
        using var next = new AwDocumentPreviewHost("/virtual/second.pdf", isPdf: true);
        host.AdoptPropsForTest(next);
        Assert.Null(host.PendingNavigateForTest);
        Assert.Equal("/virtual/second.pdf", host.FilePathForTest);

        host.NavigateTo(2, "second");
        Assert.Equal((2, "second"), host.PendingNavigateForTest);

        // Dispose clears pending navigation and ignores late NavigateTo calls.
        host.Dispose();
        Assert.Null(host.PendingNavigateForTest);
        host.NavigateTo(9, "late");
        Assert.Null(host.PendingNavigateForTest);
    }

    [Fact]
    public void ContentMatchView_MacPdf_PreservesNativeHostAndGuardsLateLoadResult()
    {
        var ui = new ManualUiQueue();
        var readCalls = 0;
        var env = new ContentMatchEnvironment(
            IsMacOS: true,
            IsWindows: false,
            FileExists: _ => true,
            CanUseWindowsShellPreview: (_, _) => false,
            ReadTextAsync: (_, _) =>
            {
                Interlocked.Increment(ref readCalls);
                return Task.FromResult("should never be read");
            },
            PostToUi: ui.Enqueue);

        var entry = CreateEntry("/virtual/invoice.pdf", "invoice.pdf");
        var initialMatch = new DocumentMatch("Invoice total due", new DocumentLocation("page", 7));

        var view = AwContentMatchView.CreateForTest(entry, "Invoice", initialMatch, env);
        Assert.Equal(ContentMatchPreviewMode.Pdf, view.ModeForTest);

        view.MountForTest();
        var built = view.BuildForTest();
        Assert.Equal("pdf", ((Div)built).Attributes["data-content-match-mode"]);
        Assert.NotNull(view.DocHostForTest);
        Assert.True(view.DocHostForTest!.IsPdfForTest);
        Assert.Equal("/virtual/invoice.pdf", view.DocHostForTest.FilePathForTest);

        // Ready load result dispatches NavigateTo(7, "Invoice") once.
        view.TriggerPdfLoadResultForTest(1);
        ui.Drain();
        Assert.True(view.HasNavigatedPdfForTest);
        Assert.Equal((7, "Invoice"), view.DocHostForTest.PendingNavigateForTest);
        Assert.Equal(0, readCalls);
        view.UnmountForTest();

        // Late callback after cancel/unmount must NOT invoke NavigateTo.
        var lateUi = new ManualUiQueue();
        var lateEnv = env with { PostToUi = lateUi.Enqueue };
        var lateView = AwContentMatchView.CreateForTest(entry, "Invoice", initialMatch, lateEnv);
        lateView.MountForTest();
        _ = lateView.BuildForTest();
        var docHost = lateView.DocHostForTest!;
        lateView.TriggerPdfLoadResultForTest(1);
        lateView.CancelLoading();
        lateView.UnmountForTest();
        lateUi.Drain();

        Assert.Null(docHost.PendingNavigateForTest);
    }

    // ── ContentMatchView Modal Lifecycle, Office/RTF Native Hosting & Unsafe Binary Safety ──

    [Fact]
    public void ContentMatchView_NonTextNonPdf_KeepsFullModalInitialMatchAndTaskLifecycle()
    {
        AwModalHost.CloseAll();
        try
        {
            var readCalls = 0;
            var env = new ContentMatchEnvironment(
                IsMacOS: false,
                IsWindows: false,
                FileExists: _ => false,
                CanUseWindowsShellPreview: (_, _) => false,
                ReadTextAsync: (_, _) =>
                {
                    Interlocked.Increment(ref readCalls);
                    return Task.FromResult("forbidden");
                });

            // Case 1: Dismiss via AwModalHost.DismissTop() completes returned Task.
            var rtfEntry = CreateEntry("/virtual/notes.rtf", "notes.rtf");
            var rtfMatch = new DocumentMatch("Quarterly review snippet", new DocumentLocation("page", 2));
            var dismissTask = AwContentMatchView.ShowAsyncForTest(rtfEntry, "review", rtfMatch, registerCloser: null, env);

            Assert.False(dismissTask.IsCompleted);
            Assert.True(AwModalHost.HasOpenModal);
            var top = AwModalHost.GetTopEntry();
            Assert.NotNull(top);
            Assert.Equal(LocalizationText.Get("content.matches"), top!.Title);
            Assert.Equal("notes.rtf", top.Subtitle);
            Assert.Equal(1040, top.Width);
            Assert.Equal(626, top.FixedHeight);
            Assert.False(top.ScrollBody);

            var modalView = Assert.IsType<AwContentMatchView>(top.ContentFactory(() => { }));
            Assert.Equal(rtfMatch, modalView.ActiveMatchForTest);
            Assert.Equal("review", modalView.KeywordForTest);
            Assert.Equal(ContentMatchPreviewMode.IndexedSnippetFallback, modalView.ModeForTest);

            AwModalHost.DismissTop();
            Assert.True(dismissTask.IsCompletedSuccessfully);
            Assert.False(AwModalHost.HasOpenModal);

            // Case 2: Close via registerCloser completes returned Task and closes modal.
            Action<object?>? closer = null;
            var binEntry = CreateEntry("/virtual/archive.bin", "archive.bin");
            var closeTask = AwContentMatchView.ShowAsyncForTest(binEntry, "magic", initialMatch: null, c => closer = c, env);

            Assert.False(closeTask.IsCompleted);
            Assert.NotNull(closer);
            Assert.True(AwModalHost.HasOpenModal);

            closer!(null);
            Assert.True(closeTask.IsCompletedSuccessfully);
            Assert.False(AwModalHost.HasOpenModal);
            Assert.Equal(0, readCalls);
        }
        finally
        {
            AwModalHost.CloseAll();
        }
    }

    [Fact]
    public void ContentMatchView_UnsafeBinaryWithSnippet_NeverReadsFileAndDisplaysSnippetAndLocation()
    {
        var readCalls = 0;
        var fileExistsCalls = 0;
        var env = new ContentMatchEnvironment(
            IsMacOS: true,
            IsWindows: false,
            FileExists: _ =>
            {
                Interlocked.Increment(ref fileExistsCalls);
                return true;
            },
            CanUseWindowsShellPreview: (_, _) => true,
            ReadTextAsync: (_, _) =>
            {
                Interlocked.Increment(ref readCalls);
                throw new InvalidOperationException("Binary files must never be read");
            });

        var entry = CreateEntry("/virtual/dump.bin", "dump.bin");
        var match = new DocumentMatch("indexed binary metadata hit", new DocumentLocation("page", 3));

        var view = AwContentMatchView.CreateForTest(entry, "metadata", match, env);
        view.MountForTest();
        var root = Assert.IsType<Div>(view.BuildForTest());

        Assert.Equal(ContentMatchPreviewMode.IndexedSnippetFallback, view.ModeForTest);
        Assert.Equal("snippet-fallback", root.Attributes["data-content-match-mode"]);
        Assert.Contains(match.Location.DisplayName, root.Attributes["title"] ?? string.Empty);
        Assert.Equal(0, readCalls);
        Assert.Equal(0, fileExistsCalls);

        var fallbackBody = FindNodes(root, n => n is Div d && d.Attributes["data-has-snippet"] == "true")
            .OfType<Div>()
            .Single();
        Assert.Equal(match.Location.DisplayName, fallbackBody.Attributes["data-location"]);

        view.UnmountForTest();
    }

    [Fact]
    public void ContentMatchView_UnsafeBinaryWithoutSnippet_NeverReadsFileAndShowsUnavailable()
    {
        var readCalls = 0;
        var env = new ContentMatchEnvironment(
            IsMacOS: true,
            IsWindows: false,
            FileExists: _ => true,
            CanUseWindowsShellPreview: (_, _) => false,
            ReadTextAsync: (_, _) =>
            {
                Interlocked.Increment(ref readCalls);
                throw new InvalidOperationException("Unsupported files must never be read");
            });

        var entry = CreateEntry("/virtual/raw.dat", "raw.dat");
        var view = AwContentMatchView.CreateForTest(entry, "token", initialMatch: null, env);
        view.MountForTest();
        var root = Assert.IsType<Div>(view.BuildForTest());

        Assert.Equal(ContentMatchPreviewMode.Unavailable, view.ModeForTest);
        Assert.Equal("unavailable", root.Attributes["data-content-match-mode"]);
        Assert.Equal(0, readCalls);
        Assert.Single(FindNodes(root, n => n is Div d && d.Attributes["data-has-snippet"] == "false"));

        view.UnmountForTest();
    }

    [Fact]
    public void ContentMatchView_MacOfficeAndRtf_HostsNativeDocumentAndFallsBackSafelyOnLoadFailure()
    {
        var ui = new ManualUiQueue();
        var readCalls = 0;
        var env = new ContentMatchEnvironment(
            IsMacOS: true,
            IsWindows: false,
            FileExists: _ => true,
            CanUseWindowsShellPreview: (_, _) => false,
            ReadTextAsync: (_, _) =>
            {
                Interlocked.Increment(ref readCalls);
                throw new InvalidOperationException("Office/RTF must never fall back to raw text read");
            },
            PostToUi: ui.Enqueue);

        var entry = CreateEntry("/virtual/proposal.rtf", "proposal.rtf");
        var match = new DocumentMatch("Executive summary clause", new DocumentLocation("page", 4));

        var view = AwContentMatchView.CreateForTest(entry, "summary", match, env);
        Assert.Equal(ContentMatchPreviewMode.NativeDocumentMac, view.ModeForTest);

        view.MountForTest();
        var root = Assert.IsType<Div>(view.BuildForTest());
        Assert.Equal("native-document-mac", root.Attributes["data-content-match-mode"]);
        Assert.NotNull(view.DocHostForTest);
        Assert.False(view.DocHostForTest!.IsPdfForTest);
        Assert.Equal("/virtual/proposal.rtf", view.DocHostForTest.FilePathForTest);

        // Native load failure transitions safely to indexed snippet fallback without reading the file.
        view.TriggerNativeDocumentLoadResultForTest(0);
        ui.Drain();

        Assert.Equal(ContentMatchPreviewMode.IndexedSnippetFallback, view.ModeForTest);
        Assert.Null(view.DocHostForTest);
        var fallbackRoot = Assert.IsType<Div>(view.BuildForTest());
        Assert.Equal("snippet-fallback", fallbackRoot.Attributes["data-content-match-mode"]);
        Assert.Equal(0, readCalls);

        view.UnmountForTest();
    }

    [Fact]
    public void ContentMatchView_WindowsOfficeAndRtf_UsesShellPreviewWhenAvailableAndFallsBackSafely()
    {
        var ui = new ManualUiQueue();
        var readCalls = 0;
        var fakeBackend = new FakeWindowsShellBackend(supportedExtensions: [".docx"]);

        var env = new ContentMatchEnvironment(
            IsMacOS: false,
            IsWindows: true,
            FileExists: _ => true,
            CanUseWindowsShellPreview: (path, ext) => AwWindowsShellPreview.CanPreview(path, ext, fakeBackend),
            ReadTextAsync: (_, _) =>
            {
                Interlocked.Increment(ref readCalls);
                throw new InvalidOperationException("Windows Office/RTF must never read full file as text");
            },
            PostToUi: ui.Enqueue,
            CreateWindowsShellPreview: (path, ext, onFailure) =>
                new AwWindowsShellPreview(path, ext, onFailure, onKey: null, fakeBackend, () => new IntPtr(0x1234), ui.Enqueue));

        // 1. Supported .docx uses AwWindowsShellPreview; runtime failure falls back to indexed snippet.
        var docxEntry = CreateEntry("/virtual/spec.docx", "spec.docx");
        var docxMatch = new DocumentMatch("Architecture milestone section", new DocumentLocation("page", 2));
        var docxView = AwContentMatchView.CreateForTest(docxEntry, "milestone", docxMatch, env);

        Assert.Equal(ContentMatchPreviewMode.NativeDocumentWindows, docxView.ModeForTest);
        docxView.MountForTest();
        var docxRoot = Assert.IsType<Div>(docxView.BuildForTest());
        Assert.Equal("native-document-windows", docxRoot.Attributes["data-content-match-mode"]);
        Assert.NotNull(docxView.WindowsShellHostForTest);
        Assert.False(docxView.WindowsShellHostForTest!.NavigationKeys);
        Assert.True(docxView.WindowsShellHostForTest.SquareCorners);

        docxView.TriggerNativeDocumentFailureForTest();
        ui.Drain();
        Assert.Equal(ContentMatchPreviewMode.IndexedSnippetFallback, docxView.ModeForTest);
        Assert.Null(docxView.WindowsShellHostForTest);
        docxView.UnmountForTest();

        // 2. Unsupported .rtf (no registered handler) skips shell host and shows indexed snippet directly.
        var rtfEntry = CreateEntry("/virtual/memo.rtf", "memo.rtf");
        var rtfMatch = new DocumentMatch("Confidential memo excerpt", new DocumentLocation("line", 10));
        var rtfView = AwContentMatchView.CreateForTest(rtfEntry, "memo", rtfMatch, env);

        Assert.Equal(ContentMatchPreviewMode.IndexedSnippetFallback, rtfView.ModeForTest);
        rtfView.MountForTest();
        var rtfRoot = Assert.IsType<Div>(rtfView.BuildForTest());
        Assert.Equal("snippet-fallback", rtfRoot.Attributes["data-content-match-mode"]);
        Assert.Null(rtfView.WindowsShellHostForTest);
        rtfView.UnmountForTest();

        Assert.Equal(0, readCalls);
    }

    [Fact]
    public async Task ContentMatchView_TextTooLargeAndCancellation_HandlesExcerptFallbackAndLateCallbacks()
    {
        // 1. Bounded text reader overflow falls back to indexed snippet.
        var ui1 = new ManualUiQueue();
        var envTooLarge = new ContentMatchEnvironment(
            IsMacOS: true,
            IsWindows: false,
            FileExists: _ => true,
            CanUseWindowsShellPreview: (_, _) => false,
            ReadTextAsync: (_, _) => Task.FromException<string>(new TextPreviewTooLargeException()),
            PostToUi: ui1.Enqueue);

        var txtEntry = CreateEntry("/virtual/huge.txt", "huge.txt");
        var txtMatch = new DocumentMatch("line 5000 matched keyword", new DocumentLocation("line", 5000));
        var view1 = AwContentMatchView.CreateForTest(txtEntry, "keyword", txtMatch, envTooLarge);
        view1.MountForTest();

        await WaitUntilAsync(() => ui1.Count > 0);
        ui1.Drain();

        Assert.False(view1.IsLoadingForTest);
        Assert.True(view1.IsExcerptOnlyForTest);
        var built1 = Assert.IsType<Div>(view1.BuildForTest());
        Assert.Equal("text-excerpt", built1.Attributes["data-content-match-mode"]);
        Assert.Contains(txtMatch.Location.DisplayName, built1.Attributes["title"] ?? string.Empty);
        view1.UnmountForTest();

        // 2. Cancelling / unmounting while ReadTextAsync is in flight cancels token and ignores late completion.
        var ui2 = new ManualUiQueue();
        var readGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedToken = default;
        var envSlow = envTooLarge with
        {
            ReadTextAsync = (_, ct) =>
            {
                observedToken = ct;
                return readGate.Task;
            },
            PostToUi = ui2.Enqueue
        };

        var view2 = AwContentMatchView.CreateForTest(txtEntry, "keyword", txtMatch, envSlow);
        view2.MountForTest();
        Assert.True(view2.IsLoadingForTest);

        view2.CancelLoading();
        view2.UnmountForTest();
        Assert.True(observedToken.IsCancellationRequested);

        // Complete late after unmount: state must not flip and no exception may escape.
        readGate.TrySetResult("late content line");
        await Task.Delay(25);
        ui2.Drain();
        Assert.True(view2.IsLoadingForTest);
        Assert.Null(view2.ErrorForTest);

        // 3. Cancelling / unmounting AFTER ReadTextAsync enqueued its UI callback ignores the late UI callback.
        var ui3 = new ManualUiQueue();
        var envImmediate = envTooLarge with
        {
            ReadTextAsync = (_, _) => Task.FromResult("line 1\nline 2 keyword"),
            PostToUi = ui3.Enqueue
        };
        var view3 = AwContentMatchView.CreateForTest(txtEntry, "keyword", txtMatch, envImmediate);
        view3.MountForTest();
        await WaitUntilAsync(() => ui3.Count > 0);
        view3.CancelLoading();
        view3.UnmountForTest();
        ui3.Drain();
        Assert.True(view3.IsLoadingForTest);
        Assert.Null(view3.ErrorForTest);
    }

    // ── Helpers & Fakes ──

    private static FileSystemEntry CreateEntry(string fullPath, string name) => new()
    {
        FullPath = fullPath,
        Name = name,
        Extension = System.IO.Path.GetExtension(name)
    };

    [Fact]
    public async Task ContentMatchView_UsesContinuousReadOnlyEditorAndPreciseExplicitMatch()
    {
        var rows = Enumerable.Range(1, 2000).Select(n => n == 1777 ? "😀 found KEYWORD here" : $"line {n}");
        var document = string.Join("\r\n", rows) + "\r\n";
        var ui = new ManualUiQueue();
        var env = new ContentMatchEnvironment(true, false, _ => true, (_, _) => false,
            (_, _) => Task.FromResult(document), ui.Enqueue);
        var entry = CreateEntry("/virtual/long.txt", "long.txt");
        var match = new DocumentMatch("keyword", new DocumentLocation("line", 1777));
        var view = AwContentMatchView.CreateForTest(entry, "keyword", match, env);
        view.MountForTest();
        try
        {
            await WaitUntilAsync(() => ui.Count > 0);
            ui.Drain();
            var editor = Assert.IsType<global::AwA.Arc.CodeEditor>(Assert.Single(FindNodes(view.BuildForTest(), n => n is global::AwA.Arc.CodeEditor)));
            Assert.True(editor.IsReadOnly);
            Assert.True(editor.ShowLineNumbers);
            Assert.False(editor.WordWrap);
            Assert.False(editor.ShowMinimap);
            Assert.Equal(document, editor.Text);
            Assert.Equal(1777, view.TargetLineNumberForTest);
            Assert.Equal(new ContentMatchSelection(1777, 10, 1777, 17), view.InitialSelectionForTest);
        }
        finally { view.UnmountForTest(); }
    }

    [Fact]
    public void ContentMatchView_NoKeywordSelectsWholeClampedRowAndExcerptWrapsAcrossLines()
    {
        var match = new DocumentMatch("unknown", new DocumentLocation("line", 999));
        var selection = AwContentMatchView.ComputeInitialSelection("first\r\nlast", false, match, "missing", out var line);
        Assert.Equal(2, line);
        Assert.Equal(new ContentMatchSelection(2, 1, 2, 5), selection);
        selection = AwContentMatchView.ComputeInitialSelection("before\nKEYWORD after", true, match, "keyword", out line);
        Assert.Null(line);
        Assert.Equal(new ContentMatchSelection(2, 1, 2, 8), selection);
        Assert.Null(AwContentMatchView.ComputeInitialSelection("excerpt", true, match, "absent", out _));
    }

    private static List<Node> FindNodes(Node root, Func<Node, bool> predicate)
    {
        var results = new List<Node>();
        Visit(root);
        return results;

        void Visit(Node node)
        {
            if (predicate(node))
                results.Add(node);
            if (node is ElementNode en)
            {
                foreach (var child in en.Children)
                    Visit(child);
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Condition was not met within timeout.");
            await Task.Delay(10);
        }
    }

    private sealed class ManualUiQueue
    {
        private readonly ConcurrentQueue<Action> _queue = new();

        public int Count => _queue.Count;

        public void Enqueue(Action action) => _queue.Enqueue(action);

        public void Drain()
        {
            while (_queue.TryDequeue(out var action))
                action();
        }
    }

    private sealed class FakePdfScrollTarget : IWindowsPdfScrollTarget
    {
        public double ViewportWidth { get; set; }
        public double ViewportHeight { get; set; }
        public double ContentHeight { get; set; }
        public double OffsetY { get; set; }
        public bool IsLayoutReady { get; set; }
        public List<double> ScrollCalls { get; } = [];

        public void SetLayout(double width, double height, double contentHeight, double offsetY, bool isLayoutReady)
        {
            ViewportWidth = width;
            ViewportHeight = height;
            ContentHeight = contentHeight;
            OffsetY = offsetY;
            IsLayoutReady = isLayoutReady;
        }

        public bool TryGetMetrics(out WindowsPdfScrollMetrics metrics)
        {
            if (!IsLayoutReady || ViewportWidth <= 1 || ViewportHeight <= 1)
            {
                metrics = default;
                return false;
            }

            metrics = new WindowsPdfScrollMetrics(
                ViewportWidth,
                ViewportHeight,
                ContentHeight,
                OffsetY,
                IsLayoutReady);
            return true;
        }

        public bool TryScrollToY(double offsetY)
        {
            if (!IsLayoutReady)
                return false;
            var maxScroll = Math.Max(0, ContentHeight - ViewportHeight);
            var clamped = Math.Clamp(offsetY, 0, maxScroll);
            OffsetY = clamped;
            ScrollCalls.Add(clamped);
            return true;
        }
    }

    private sealed class FakeWindowsPdfSessionFactory(
        IWindowsPdfSession session,
        Action? onOpened = null) : IWindowsPdfSessionFactory
    {
        public bool IsPlatformSupported => true;

        public IWindowsPdfSession? TryOpen(string path, CancellationToken token, out bool isPasswordProtected)
        {
            isPasswordProtected = false;
            if (token.IsCancellationRequested)
                return null;
            onOpened?.Invoke();
            return session;
        }
    }

    private sealed class FakeWindowsPdfSession(
        int pageCount,
        double pageWidth = 612,
        double pageHeight = 792,
        ManualResetEventSlim? aspectProbeGate = null) : IWindowsPdfSession
    {
        public int PageCount => pageCount;

        public bool TryGetPageSize(int pageIndex, out double width, out double height)
        {
            aspectProbeGate?.Wait(TimeSpan.FromSeconds(4));
            width = pageWidth;
            height = pageHeight;
            return pageIndex >= 0 && pageIndex < pageCount;
        }

        public byte[]? RenderPagePng(int pageIndex, int maxEdgePx, CancellationToken token)
            => token.IsCancellationRequested ? null : TinyPngBytes;

        public void Dispose() { }
    }

    private sealed class FakeWindowsShellBackend(IEnumerable<string> supportedExtensions) : IWindowsShellPreviewBackend
    {
        private readonly HashSet<string> _supported = new(supportedExtensions, StringComparer.OrdinalIgnoreCase);

        public bool IsSupported => true;

        public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path);

        public bool TryResolveHandlerClsid(string displayExtension, out Guid clsid)
        {
            if (_supported.Contains(displayExtension))
            {
                clsid = new Guid("11111111-2222-3333-4444-555555555555");
                return true;
            }
            clsid = Guid.Empty;
            return false;
        }

        public IWindowsShellPreviewSession? TryCreateSession(
            Guid clsid,
            string path,
            IntPtr hostParentHwnd,
            bool navigationKeysEnabled,
            bool occluded) => new FakeWindowsShellSession();
    }

    private sealed class FakeWindowsShellSession : IWindowsShellPreviewSession
    {
        public IntPtr ContainerHandle { get; } = new(0x2345);
        public event Action<PreviewOutcome>? StateChanged { add { } remove { } }
        public event Action<Key>? KeyForwarded { add { } remove { } }
        public void SetOccluded(bool occluded) { }
        public void UpdateViewport(double widthDip, double heightDip, double renderScaling) { }
        public void RestoreHostFocus() { }
        public void Dispose() { }
    }
}
