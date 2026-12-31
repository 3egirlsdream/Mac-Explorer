using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services.Preview;
using Xunit;
#if WINDOWS
using Avalonia.Controls;
using MacExplorer.AwAUI.Platform.Windows;
#endif

namespace MacExplorer.AwAUI.Tests;

public sealed class WindowsShellPreviewTests
{
    private static readonly Guid DocxClsid = new("84f66100-ff7c-4fb4-b0c0-02cd7fb668fe");
    private static readonly Guid XlsxClsid = new("00020827-0000-0000-c000-000000000046");
    private static readonly Guid PdfClsid = new("dc6ef556-56a2-40d2-9072-702c78636d4b");
    private static readonly IntPtr FakeHostHwnd = new(0x1000);
    private static readonly IntPtr FakeContainerHwnd1 = new(0x2001);
    private static readonly IntPtr FakeContainerHwnd2 = new(0x2002);

    private sealed class FakeSession : IWindowsShellPreviewSession
    {
        public IntPtr ContainerHandle { get; }
        public Guid Clsid { get; }
        public string FilePath { get; }
        public IntPtr HostParentHwnd { get; }
        public bool NavigationKeysEnabled { get; }
        public bool Occluded { get; private set; }
        public int DisposeCount { get; private set; }
        public int RestoreFocusCount { get; private set; }
        public List<(double Width, double Height, double Scaling)> ViewportUpdates { get; } = [];

        public event Action<PreviewOutcome>? StateChanged;
        public event Action<Key>? KeyForwarded;

        public FakeSession(IntPtr containerHandle, Guid clsid, string path, IntPtr hostParentHwnd, bool navigationKeys, bool occluded)
        {
            ContainerHandle = containerHandle;
            Clsid = clsid;
            FilePath = path;
            HostParentHwnd = hostParentHwnd;
            NavigationKeysEnabled = navigationKeys;
            Occluded = occluded;
        }

        public void EmitState(PreviewOutcome outcome) => StateChanged?.Invoke(outcome);
        public void EmitKey(Key key) => KeyForwarded?.Invoke(key);

        public void SetOccluded(bool occluded) => Occluded = occluded;

        public void UpdateViewport(double widthDip, double heightDip, double renderScaling)
            => ViewportUpdates.Add((widthDip, heightDip, renderScaling));

        public void RestoreHostFocus() => RestoreFocusCount++;

        public void Dispose() => DisposeCount++;
    }

    private sealed class FakeBackend : IWindowsShellPreviewBackend
    {
        public bool IsSupported { get; set; } = true;
        public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Guid> Handlers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool ReturnNullSession { get; set; }
        public bool ThrowOnCreateSession { get; set; }
        public IntPtr NextContainerHwnd { get; set; } = FakeContainerHwnd1;
        public List<FakeSession> CreatedSessions { get; } = [];

        public bool FileExists(string path) => ExistingFiles.Contains(path);

        public bool TryResolveHandlerClsid(string displayExtension, out Guid clsid)
        {
            if (Handlers.TryGetValue(displayExtension, out clsid))
                return true;
            clsid = Guid.Empty;
            return false;
        }

        public IWindowsShellPreviewSession? TryCreateSession(
            Guid clsid,
            string path,
            IntPtr hostParentHwnd,
            bool navigationKeysEnabled,
            bool occluded)
        {
            if (ThrowOnCreateSession)
                throw new InvalidOperationException("Simulated COM activation failure");
            if (ReturnNullSession)
                return null;

            var session = new FakeSession(NextContainerHwnd, clsid, path, hostParentHwnd, navigationKeysEnabled, occluded);
            CreatedSessions.Add(session);
            return session;
        }
    }

    [Fact]
    public void CanPreview_RejectsPdfEvenWhenHandlerRegistered_AndAcceptsRegisteredNonPdf()
    {
        var backend = new FakeBackend();
        backend.Handlers[".pdf"] = PdfClsid;
        backend.Handlers[".docx"] = DocxClsid;
        backend.Handlers[".xlsx"] = XlsxClsid;
        backend.Handlers[".empty"] = Guid.Empty;

        Assert.False(AwWindowsShellPreview.CanPreview(@"C:\docs\manual.pdf", ".pdf", backend));
        Assert.False(AwWindowsShellPreview.CanPreview(@"C:\docs\manual.pdf", ".PDF", backend));
        Assert.False(AwWindowsShellPreview.CanPreview(@"C:\docs\manual.pdf", "", backend));
        Assert.False(AwWindowsShellPreview.CanPreview("", ".docx", backend));
        Assert.False(AwWindowsShellPreview.CanPreview(@"C:\docs\unknown.xyz", ".xyz", backend));
        Assert.False(AwWindowsShellPreview.CanPreview(@"C:\docs\bad.empty", ".empty", backend));

        Assert.True(AwWindowsShellPreview.CanPreview(@"C:\docs\report.docx", ".docx", backend));
        Assert.True(AwWindowsShellPreview.CanPreview(@"C:\docs\report.docx", ".DOCX", backend));
        Assert.True(AwWindowsShellPreview.CanPreview(@"C:\docs\report.docx", "docx", backend));
        Assert.True(AwWindowsShellPreview.CanPreview(@"C:\docs\sheet.xlsx", "", backend));

        backend.IsSupported = false;
        Assert.False(AwWindowsShellPreview.CanPreview(@"C:\docs\report.docx", ".docx", backend));
    }

    [Fact]
    public void Mount_HostsChildContainerInNativeViewHost_ForwardsKeysAndViewport_AndDisposesOnUnmount()
    {
        var backend = new FakeBackend();
        backend.ExistingFiles.Add(@"C:\docs\report.docx");
        backend.Handlers[".docx"] = DocxClsid;

        var failureCount = 0;
        var forwardedKeys = new List<Key>();

        var preview = new AwWindowsShellPreview(
            @"C:\docs\report.docx",
            ".docx",
            onFailure: () => failureCount++,
            onKey: k => forwardedKeys.Add(k),
            backend: backend,
            hostParentHwndProvider: () => FakeHostHwnd,
            uiDispatcher: static a => a());

        preview.MountForTest();

        var session = Assert.Single(backend.CreatedSessions);
        Assert.Equal(DocxClsid, session.Clsid);
        Assert.Equal(@"C:\docs\report.docx", session.FilePath);
        Assert.Equal(FakeHostHwnd, session.HostParentHwnd);
        Assert.True(session.NavigationKeysEnabled);
        Assert.Equal(WindowsShellPreviewLoadState.Loading, preview.StateForTest);

        var builtNode = preview.BuildForTest();
        var nativeHost = Assert.IsType<NativeViewHost>(builtNode);
        Assert.Equal("win-shell-preview-1", nativeHost.Key);
        Assert.Equal(FakeContainerHwnd1, preview.ActiveSessionForTest?.ContainerHandle);
        Assert.NotEqual(FakeHostHwnd, preview.ActiveSessionForTest?.ContainerHandle);

        session.EmitState(PreviewOutcome.Ready);
        Assert.Equal(WindowsShellPreviewLoadState.Ready, preview.StateForTest);
        Assert.Equal(0, failureCount);

        preview.UpdateViewport(640, 480, 1.5);
        Assert.Single(session.ViewportUpdates);
        Assert.Equal((640, 480, 1.5), session.ViewportUpdates[0]);

        preview.SetOccluded(true);
        Assert.True(session.Occluded);
        preview.SetOccluded(false);
        Assert.False(session.Occluded);

        session.EmitKey(Key.Escape);
        session.EmitKey(Key.Space);
        Assert.Equal([Key.Escape, Key.Space], forwardedKeys);

        preview.UnmountForTest();
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, session.RestoreFocusCount);
        Assert.Null(preview.ActiveSessionForTest);

        // Stale events after unmount must not trigger callbacks; Dispose is idempotent.
        session.EmitKey(Key.Tab);
        session.EmitState(PreviewOutcome.Unsupported);
        preview.Dispose();

        Assert.Equal([Key.Escape, Key.Space], forwardedKeys);
        Assert.Equal(0, failureCount);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public void AsyncHandlerFailureAndRpcDisconnect_DisposesSessionAndTriggersFallbackOnce()
    {
        var backend = new FakeBackend();
        backend.ExistingFiles.Add(@"C:\docs\broken.docx");
        backend.Handlers[".docx"] = DocxClsid;

        var failureCount = 0;
        var preview = new AwWindowsShellPreview(
            @"C:\docs\broken.docx",
            ".docx",
            onFailure: () => failureCount++,
            onKey: null,
            backend: backend,
            hostParentHwndProvider: () => FakeHostHwnd,
            uiDispatcher: static a => a());

        preview.MountForTest();
        var session = Assert.Single(backend.CreatedSessions);

        // Simulate prevhost.exe failing after initial ready state (RPC disconnect).
        session.EmitState(PreviewOutcome.Ready);
        Assert.Equal(WindowsShellPreviewLoadState.Ready, preview.StateForTest);

        session.EmitState(PreviewOutcome.Failed("preview.unavailable", "系统预览进程已断开", canRetry: false));
        Assert.Equal(WindowsShellPreviewLoadState.Failed, preview.StateForTest);
        Assert.Equal(1, failureCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Null(preview.ActiveSessionForTest);

        // Duplicate failure notifications must not re-fire fallback.
        session.EmitState(PreviewOutcome.Unsupported);
        Assert.Equal(1, failureCount);

        // Built node falls back to status Div instead of leaving a dead NativeViewHost.
        var fallbackNode = Assert.IsType<Div>(preview.BuildForTest());
        Assert.Equal("failed", fallbackNode.Attributes["data-status"]);
    }

    [Fact]
    public void StartupFailureModes_FallBackCleanlyWithoutLeakingSessions()
    {
        // 1. Missing file on disk
        var missingFileBackend = new FakeBackend();
        missingFileBackend.Handlers[".docx"] = DocxClsid;
        AssertStartupFails(missingFileBackend, @"C:\docs\missing.docx", ".docx", FakeHostHwnd);

        // 2. PDF must always fail in AwWindowsShellPreview (owned by WindowsPdfPages)
        var pdfBackend = new FakeBackend();
        pdfBackend.ExistingFiles.Add(@"C:\docs\a.pdf");
        pdfBackend.Handlers[".pdf"] = PdfClsid;
        AssertStartupFails(pdfBackend, @"C:\docs\a.pdf", ".pdf", FakeHostHwnd);

        // 3. Missing host parent HWND
        var noHostBackend = new FakeBackend();
        noHostBackend.ExistingFiles.Add(@"C:\docs\a.docx");
        noHostBackend.Handlers[".docx"] = DocxClsid;
        AssertStartupFails(noHostBackend, @"C:\docs\a.docx", ".docx", IntPtr.Zero);

        // 4. Native session creation returns null
        var nullSessionBackend = new FakeBackend { ReturnNullSession = true };
        nullSessionBackend.ExistingFiles.Add(@"C:\docs\a.docx");
        nullSessionBackend.Handlers[".docx"] = DocxClsid;
        AssertStartupFails(nullSessionBackend, @"C:\docs\a.docx", ".docx", FakeHostHwnd);

        // 5. Native session creation throws
        var throwingBackend = new FakeBackend { ThrowOnCreateSession = true };
        throwingBackend.ExistingFiles.Add(@"C:\docs\a.docx");
        throwingBackend.Handlers[".docx"] = DocxClsid;
        AssertStartupFails(throwingBackend, @"C:\docs\a.docx", ".docx", FakeHostHwnd);

        static void AssertStartupFails(FakeBackend backend, string path, string ext, IntPtr hostHwnd)
        {
            var failures = 0;
            var preview = new AwWindowsShellPreview(
                path,
                ext,
                onFailure: () => failures++,
                onKey: null,
                backend: backend,
                hostParentHwndProvider: () => hostHwnd,
                uiDispatcher: static a => a());

            preview.MountForTest();

            Assert.Equal(WindowsShellPreviewLoadState.Failed, preview.StateForTest);
            Assert.Equal(1, failures);
            Assert.Empty(backend.CreatedSessions);
            Assert.IsType<Div>(preview.BuildForTest());
            preview.UnmountForTest();
        }
    }

    [Fact]
    public void AdoptProps_PreservesLiveSessionOnSameSource_AndSwapsCleanlyOnSourceChange()
    {
        var backend = new FakeBackend { NextContainerHwnd = FakeContainerHwnd1 };
        backend.ExistingFiles.Add(@"C:\docs\a.docx");
        backend.ExistingFiles.Add(@"C:\docs\b.xlsx");
        backend.Handlers[".docx"] = DocxClsid;
        backend.Handlers[".xlsx"] = XlsxClsid;

        var keysFromFirstCallback = new List<Key>();
        var keysFromSecondCallback = new List<Key>();
        var secondFailures = 0;

        var preview = new AwWindowsShellPreview(
            @"C:\docs\a.docx",
            ".docx",
            onFailure: null,
            onKey: k => keysFromFirstCallback.Add(k),
            backend: backend,
            hostParentHwndProvider: () => FakeHostHwnd,
            uiDispatcher: static a => a());

        preview.MountForTest();
        var session1 = Assert.Single(backend.CreatedSessions);
        session1.EmitState(PreviewOutcome.Ready);

        // Re-render with same path/ext updates callbacks & occlusion without recreating session.
        var sameSourceNext = new AwWindowsShellPreview(
            @"C:\docs\a.docx",
            ".docx",
            onFailure: null,
            onKey: k => keysFromSecondCallback.Add(k),
            backend: backend,
            hostParentHwndProvider: () => FakeHostHwnd,
            uiDispatcher: static a => a())
        {
            IsOccluded = true
        };

        Assert.True(preview.CanAdoptPropsForTest(sameSourceNext));
        Assert.False(preview.PropsEqualForTest(sameSourceNext));
        preview.AdoptPropsForTest(sameSourceNext);

        Assert.Single(backend.CreatedSessions);
        Assert.Equal(0, session1.DisposeCount);
        Assert.True(session1.Occluded);

        session1.EmitKey(Key.Space);
        Assert.Empty(keysFromFirstCallback);
        Assert.Equal([Key.Space], keysFromSecondCallback);

        // Switch to a different file disposes session1 and mounts session2.
        backend.NextContainerHwnd = FakeContainerHwnd2;
        var nextFileProps = new AwWindowsShellPreview(
            @"C:\docs\b.xlsx",
            ".xlsx",
            onFailure: () => secondFailures++,
            onKey: k => keysFromSecondCallback.Add(k),
            backend: backend,
            hostParentHwndProvider: () => FakeHostHwnd,
            uiDispatcher: static a => a());

        preview.AdoptPropsForTest(nextFileProps);

        Assert.Equal(1, session1.DisposeCount);
        Assert.Equal(2, backend.CreatedSessions.Count);
        var session2 = backend.CreatedSessions[1];
        Assert.Equal(XlsxClsid, session2.Clsid);
        Assert.Equal(@"C:\docs\b.xlsx", session2.FilePath);

        var hostNode = Assert.IsType<NativeViewHost>(preview.BuildForTest());
        Assert.Equal("win-shell-preview-2", hostNode.Key);
        Assert.Equal(FakeContainerHwnd2, preview.ActiveSessionForTest?.ContainerHandle);

        // Late failure from disposed session1 must be ignored.
        session1.EmitState(PreviewOutcome.Unsupported);
        Assert.Equal(0, secondFailures);
        Assert.Equal(WindowsShellPreviewLoadState.Loading, preview.StateForTest);

        // Failure on session2 triggers fallback cleanly.
        session2.EmitState(PreviewOutcome.Unsupported);
        Assert.Equal(1, secondFailures);
        Assert.Equal(1, session2.DisposeCount);
        Assert.Equal(WindowsShellPreviewLoadState.Failed, preview.StateForTest);

        preview.UnmountForTest();
    }

    [Fact]
    public void UnmountBeforeQueuedFailureCallbackRuns_SuppressesStaleFallback()
    {
        var backend = new FakeBackend();
        backend.ExistingFiles.Add(@"C:\docs\slow.docx");
        backend.Handlers[".docx"] = DocxClsid;

        var pendingUiWork = new Queue<Action>();
        var failureCount = 0;

        var preview = new AwWindowsShellPreview(
            @"C:\docs\slow.docx",
            ".docx",
            onFailure: () => failureCount++,
            onKey: null,
            backend: backend,
            hostParentHwndProvider: () => FakeHostHwnd,
            uiDispatcher: pendingUiWork.Enqueue);

        preview.MountForTest();
        var session = Assert.Single(backend.CreatedSessions);

        // Queue an async failure onto the UI dispatcher, then unmount before the UI tick drains it.
        session.EmitState(PreviewOutcome.Unsupported);
        preview.UnmountForTest();

        while (pendingUiWork.Count > 0)
            pendingUiWork.Dequeue().Invoke();

        Assert.Equal(0, failureCount);
        Assert.Equal(1, session.DisposeCount);
    }

#if WINDOWS
    private sealed class StubEmbeddedPreviewView : INativeEmbeddedPreviewView
    {
        public Guid Clsid { get; }
        public string ResolvedPath { get; }
        public Control View { get; } = new();
        public bool IsReady => false;
        public bool RequiresBottomToolbarInset => true;
        public event Action<Key>? KeyForwarded { add { } remove { } }
        public event Action<PreviewOutcome>? StateChanged { add { } remove { } }
        public StubEmbeddedPreviewView(Guid clsid, string path) { Clsid = clsid; ResolvedPath = path; }
        public void SetOccluded(bool occluded) { }
        public void UpdateAppearance(bool isDark, double cornerRadius, PreviewScrollBarPalette? scrollbars = null) { }
        public void UpdateViewport(double widthDip, double heightDip, double renderScaling) { }
        public void RestoreHostFocus(TopLevel? topLevel) { }
        public void NavigateTo(int page, string? query) { }
        public void Play() { }
        public void Dispose() { }
    }

    [Fact]
    public async Task AwWindowsEmbeddedPreviewService_HandlesNonPdfRegistration_AndLeavesPdfToWindowsPdfPages()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\docs\report.docx",
            @"C:\docs\manual.pdf"
        };
        var handlers = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase)
        {
            [".docx"] = DocxClsid,
            [".pdf"] = PdfClsid
        };

        var service = new AwWindowsEmbeddedPreviewService(
            isWindows: () => true,
            fileExists: files.Contains,
            resolveClsid: ext => handlers.TryGetValue(ext, out var id) ? (true, id) : (false, Guid.Empty),
            createView: (clsid, req) => new StubEmbeddedPreviewView(clsid, req.ResolvedPath));

        // PDF is explicitly excluded even if registered.
        Assert.False(service.CanPreview(@"C:\docs\manual.pdf", ".pdf", PreviewHostKind.FullOverlay));
        Assert.True(service.CanPreview(@"C:\docs\report.docx", ".DOCX", PreviewHostKind.FullOverlay));
        Assert.False(service.CanPreview(@"C:\docs\unknown.bin", ".bin", PreviewHostKind.FullOverlay));

        var pdfReq = MakeRequest(@"C:\docs\manual.pdf", ".pdf");
        Assert.Null(await service.TryCreateAsync(pdfReq, CancellationToken.None));

        var missingReq = MakeRequest(@"C:\docs\missing.docx", ".docx");
        Assert.Null(await service.TryCreateAsync(missingReq, CancellationToken.None));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var docxReq = MakeRequest(@"C:\docs\report.docx", ".docx");
        Assert.Null(await service.TryCreateAsync(docxReq, cts.Token));

        var created = await service.TryCreateAsync(docxReq, CancellationToken.None);
        var stub = Assert.IsType<StubEmbeddedPreviewView>(created);
        Assert.Equal(DocxClsid, stub.Clsid);
        Assert.Equal(@"C:\docs\report.docx", stub.ResolvedPath);
    }

    private static PreviewRequest MakeRequest(string path, string ext)
        => new(
            Entry: new FileSystemEntry { Name = System.IO.Path.GetFileName(path), FullPath = path },
            ResolvedPath: path,
            DisplayExtension: ext,
            HostKind: PreviewHostKind.FullOverlay,
            NavigationKeysEnabled: true,
            MaxPixels: 2048,
            IsDarkTheme: false,
            RenderScaling: 1.0,
            TargetWidthPx: 640,
            TargetHeightPx: 480,
            OwnerTopLevel: null);
#endif
}
