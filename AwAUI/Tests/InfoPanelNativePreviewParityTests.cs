using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services.Preview;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class InfoPanelNativePreviewParityTests
{
    private static readonly Guid RtfClsid = new("b801ca65-a1fc-11d0-85ad-444553540000");
    private static readonly Guid DocxClsid = new("84f66100-ff7c-4fb4-b0c0-02cd7fb668fe");
    private static readonly Guid XlsxClsid = new("00020827-0000-0000-c000-000000000046");
    private static readonly Guid PptxClsid = new("65235197-874b-4a07-bdc5-e65ea825b718");
    private static readonly Guid PdfClsid = new("dc6ef556-56a2-40d2-9072-702c78636d4b");
    private static readonly IntPtr FakeHostHwnd = new(0x1000);
    private static readonly IntPtr FakeContainerHwnd = new(0x2001);

    private static string MockPath(string fileName)
        => Path.Combine(Path.GetTempPath(), "fkfinder-mock-infopanel-native", fileName);

    private static FileSystemEntry MakeEntry(
        string fileName,
        long size = 4096,
        DateTime? lastModified = null,
        bool isDirectory = false,
        bool isVirtual = false,
        bool isCloudOnly = false,
        string? fullPathOverride = null)
    {
        var ext = isDirectory ? string.Empty : Path.GetExtension(fileName);
        return new FileSystemEntry
        {
            Name = fileName,
            FullPath = fullPathOverride ?? MockPath(fileName),
            Extension = ext,
            Size = size,
            LastModified = lastModified ?? new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc),
            IsDirectory = isDirectory,
            IsVirtual = isVirtual,
            IsCloudOnly = isCloudOnly,
            IconKey = isDirectory ? "folder" : "file-doc"
        };
    }

    private sealed class FakeShellSession : IWindowsShellPreviewSession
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

        public FakeShellSession(
            IntPtr containerHandle,
            Guid clsid,
            string path,
            IntPtr hostParentHwnd,
            bool navigationKeysEnabled,
            bool occluded)
        {
            ContainerHandle = containerHandle;
            Clsid = clsid;
            FilePath = path;
            HostParentHwnd = hostParentHwnd;
            NavigationKeysEnabled = navigationKeysEnabled;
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

    private sealed class FakeShellBackend : IWindowsShellPreviewBackend
    {
        public bool IsSupported { get; set; } = true;
        public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Guid> Handlers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<FakeShellSession> CreatedSessions { get; } = [];
        public List<string> QueriedExtensions { get; } = [];

        public bool FileExists(string path) => ExistingFiles.Contains(path);

        public bool TryResolveHandlerClsid(string displayExtension, out Guid clsid)
        {
            QueriedExtensions.Add(displayExtension);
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
            var session = new FakeShellSession(
                FakeContainerHwnd,
                clsid,
                path,
                hostParentHwnd,
                navigationKeysEnabled,
                occluded);
            CreatedSessions.Add(session);
            return session;
        }
    }

    private sealed class FakePdfSessionFactory : IWindowsPdfSessionFactory
    {
        public bool IsPlatformSupported { get; set; } = true;
        public bool ReturnPasswordProtected { get; set; }
        public int OpenCallCount { get; private set; }

        public IWindowsPdfSession? TryOpen(string path, CancellationToken token, out bool isPasswordProtected)
        {
            OpenCallCount++;
            isPasswordProtected = ReturnPasswordProtected;
            return null;
        }
    }

    private sealed class FakeNativeHandle : IInfoPanelNativePreviewHandle
    {
        public InfoPanelNativePreviewKind Kind => Request.Kind;
        public InfoPanelNativePreviewRequest Request { get; }
        public Node ViewNode { get; }
        public PreviewOutcome? InitialOutcome { get; }
        public int DisposeCount { get; private set; }
        public bool LastOccluded { get; private set; }
        public int OccludeCallCount { get; private set; }
        public List<(bool IsDark, double CornerRadius)> AppearanceUpdates { get; } = [];
        public List<(double Width, double Height, double Scaling)> ViewportUpdates { get; } = [];

        public event Action<PreviewOutcome>? OutcomeChanged;

        public FakeNativeHandle(InfoPanelNativePreviewRequest request, PreviewOutcome? initialOutcome = null)
        {
            Request = request;
            InitialOutcome = initialOutcome;
            LastOccluded = request.IsOccluded;
            var stub = new Div { Class = "fake-native-preview-node" };
            stub.Attributes["data-path"] = request.FilePath;
            stub.Attributes["data-kind"] = request.Kind.ToString();
            ViewNode = stub;
        }

        public void EmitOutcome(PreviewOutcome outcome) => OutcomeChanged?.Invoke(outcome);

        public void SetOccluded(bool occluded)
        {
            LastOccluded = occluded;
            OccludeCallCount++;
        }

        public void UpdateAppearance(bool isDark, double cornerRadius)
            => AppearanceUpdates.Add((isDark, cornerRadius));

        public void UpdateViewport(double widthDip, double heightDip, double renderScaling)
            => ViewportUpdates.Add((widthDip, heightDip, renderScaling));

        public void Dispose() => DisposeCount++;
    }

    private sealed class ScriptedNativeProvider : IInfoPanelNativePreviewProvider
    {
        public Func<FileSystemEntry, string, PreviewHostKind, bool> PotentialPredicate { get; set; } = static (_, _, _) => true;
        public Func<FileSystemEntry, string, string, PreviewHostKind, CancellationToken, Task<InfoPanelNativePreviewKind>> ProbeHandler { get; set; }
            = static (_, _, _, _, _) => Task.FromResult(InfoPanelNativePreviewKind.None);
        public Func<InfoPanelNativePreviewRequest, IInfoPanelNativePreviewHandle?>? CreateHandler { get; set; }

        public List<(string Path, PreviewHostKind HostKind)> ProbeCalls { get; } = [];
        public List<InfoPanelNativePreviewRequest> CreateRequests { get; } = [];
        public List<FakeNativeHandle> CreatedFakeHandles { get; } = [];

        public bool HasPotentialCandidate(FileSystemEntry entry, string displayExtension, PreviewHostKind hostKind)
            => PotentialPredicate(entry, displayExtension, hostKind);

        public Task<InfoPanelNativePreviewKind> ProbeAsync(
            FileSystemEntry entry,
            string filePath,
            string displayExtension,
            PreviewHostKind hostKind,
            CancellationToken cancellationToken)
        {
            ProbeCalls.Add((filePath, hostKind));
            return ProbeHandler(entry, filePath, displayExtension, hostKind, cancellationToken);
        }

        public IInfoPanelNativePreviewHandle? TryCreate(InfoPanelNativePreviewRequest request)
        {
            CreateRequests.Add(request);
            if (CreateHandler != null)
                return CreateHandler(request);
            var handle = new FakeNativeHandle(request);
            CreatedFakeHandles.Add(handle);
            return handle;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
                break;
            await Task.Delay(5);
        }
        Assert.True(condition(), "Timed out waiting for expected asynchronous preview state.");
    }

    private static IEnumerable<Node> WalkTree(Node root)
    {
        yield return root;
        if (root is ElementNode element)
        {
            foreach (var child in element.Children)
            {
                foreach (var nested in WalkTree(child))
                    yield return nested;
            }
        }

        if (root is AwBackdropGlassSurface { Child: { } glassChild }
            && (root is not ElementNode elementWithChild || !elementWithChild.Children.Contains(glassChild)))
        {
            foreach (var nested in WalkTree(glassChild))
                yield return nested;
        }
    }

    private static Div? FindDivByClass(Node root, string classToken)
        => WalkTree(root).OfType<Div>().FirstOrDefault(d =>
            d.Class.Text != null && d.Class.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(classToken));

    private static string? GetPreviewState(Node root)
        => FindDivByClass(root, "info-preview-surface")?.Attributes["data-preview-state"];

    private static InfoPanelView CreateTestPanel(
        FileSystemEntry? entry,
        IInfoPanelNativePreviewProvider provider,
        bool embedded = false,
        Action<Action>? uiPost = null,
        Action<FileSystemEntry>? pluginFallbackObserver = null,
        Action<string>? onFindPreviewPlugin = null)
    {
        var view = new InfoPanelView(
            entry,
            embedded: embedded,
            onFindPreviewPlugin: onFindPreviewPlugin);
        view.ConfigureForTesting(
            uiPost: uiPost ?? (static a => a()),
            hashCalculator: static (_, _, _) => Task.FromResult<string?>(null),
            imageExists: static (_, _) => Task.FromResult(false),
            textSnippetLoader: static (_, _) => Task.FromResult<string?>(null));
        view.ConfigureNativePreviewForTesting(
            nativePreviewProvider: provider,
            pluginFallbackObserver: pluginFallbackObserver);
        return view;
    }

    [Fact]
    public async Task WindowsProvider_RoutesRtfAndOfficeToShellWithNavKeysDisabled_AndPdfToWindowsPdfNeverShell()
    {
        var shellBackend = new FakeShellBackend();
        shellBackend.Handlers[".rtf"] = RtfClsid;
        shellBackend.Handlers[".doc"] = DocxClsid;
        shellBackend.Handlers[".docx"] = DocxClsid;
        shellBackend.Handlers[".xls"] = XlsxClsid;
        shellBackend.Handlers[".xlsx"] = XlsxClsid;
        shellBackend.Handlers[".ppt"] = PptxClsid;
        shellBackend.Handlers[".pptx"] = PptxClsid;
        shellBackend.Handlers[".pdf"] = PdfClsid; // Must still route to WindowsPdf, NEVER Shell!

        var existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in new[] { "note.rtf", "legacy.doc", "report.docx", "sheet.xls", "budget.xlsx", "deck.ppt", "slides.pptx", "manual.pdf", "unknown.bin" })
        {
            var p = MockPath(file);
            existingPaths.Add(p);
            shellBackend.ExistingFiles.Add(p);
        }

        var provider = new InfoPanelNativePreviewProvider(
            isWindows: static () => true,
            isMacOS: static () => false,
            fileExists: existingPaths.Contains,
            canPreviewWindowsShell: (p, ext) => AwWindowsShellPreview.CanPreview(p, ext, shellBackend),
            createWindowsShell: req => new WindowsShellNativePreviewHandle(
                req,
                shellBackend,
                hostParentHwndProvider: () => FakeHostHwnd,
                uiDispatcher: static a => a()));

        foreach (var hostKind in new[] { PreviewHostKind.InfoPanel, PreviewHostKind.ColumnInline })
        {
            foreach (var name in new[] { "note.rtf", "legacy.doc", "report.docx", "sheet.xls", "budget.xlsx", "deck.ppt", "slides.pptx" })
            {
                var entry = MakeEntry(name);
                var kind = await provider.ProbeAsync(entry, entry.FullPath, entry.Extension, hostKind, CancellationToken.None);
                Assert.Equal(InfoPanelNativePreviewKind.WindowsShell, kind);
            }

            var pdfEntry = MakeEntry("manual.pdf");
            var pdfKind = await provider.ProbeAsync(pdfEntry, pdfEntry.FullPath, ".pdf", hostKind, CancellationToken.None);
            Assert.Equal(InfoPanelNativePreviewKind.WindowsPdf, pdfKind);

            var unknownEntry = MakeEntry("unknown.bin");
            var unknownKind = await provider.ProbeAsync(unknownEntry, unknownEntry.FullPath, ".bin", hostKind, CancellationToken.None);
            Assert.Equal(InfoPanelNativePreviewKind.None, unknownKind);

            var missingEntry = MakeEntry("missing.docx");
            var missingKind = await provider.ProbeAsync(missingEntry, missingEntry.FullPath, ".docx", hostKind, CancellationToken.None);
            Assert.Equal(InfoPanelNativePreviewKind.None, missingKind);

            var dirEntry = MakeEntry("folder.docx", isDirectory: true);
            var dirKind = await provider.ProbeAsync(dirEntry, dirEntry.FullPath, ".docx", hostKind, CancellationToken.None);
            Assert.Equal(InfoPanelNativePreviewKind.None, dirKind);
        }

        // PDF must never query Windows Shell IPreviewHandler.
        Assert.DoesNotContain(".pdf", shellBackend.QueriedExtensions, StringComparer.OrdinalIgnoreCase);

        // Creating a WindowsShellNativePreviewHandle with NavigationKeysEnabled=false propagates false into AwWindowsShellPreview & session.
        var rtfEntry = MakeEntry("note.rtf");
        var shellReq = new InfoPanelNativePreviewRequest(
            rtfEntry, rtfEntry.FullPath, ".rtf", PreviewHostKind.InfoPanel,
            InfoPanelNativePreviewKind.WindowsShell, NavigationKeysEnabled: false,
            IsOccluded: false, IsExpanded: false, IsDarkTheme: false, CornerRadius: 10, MaxPixels: 900);

        using var handle = Assert.IsType<WindowsShellNativePreviewHandle>(provider.TryCreate(shellReq));
        Assert.False(handle.PreviewComponent.NavigationKeys);
        handle.PreviewComponent.MountForTest();

        var session = Assert.Single(shellBackend.CreatedSessions);
        Assert.Equal(RtfClsid, session.Clsid);
        Assert.False(session.NavigationKeysEnabled);

        handle.Dispose();
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, session.RestoreFocusCount);
    }

    [Fact]
    public async Task MacProvider_MatchesLegacyMacEmbeddedPreviewCapabilities_WithoutExtraUnrequestedFormats()
    {
        var existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[]
                 {
                     "manual.pdf", "note.rtf", "report.docx", "sheet.xlsx", "slides.pptx",
                     "memo.pages", "budget.numbers", "deck.key", "doc.odt", "calc.ods", "show.odp",
                     "clip.mp4", "movie.mov", "scene.usdz", "mail.eml", "archive.bin"
                 })
        {
            existingPaths.Add(MockPath(name));
        }

        var provider = new InfoPanelNativePreviewProvider(
            isWindows: static () => false,
            isMacOS: static () => true,
            fileExists: existingPaths.Contains,
            canPreviewWindowsShell: static (_, _) => false);

        foreach (var hostKind in new[] { PreviewHostKind.InfoPanel, PreviewHostKind.ColumnInline })
        {
            var pdf = MakeEntry("manual.pdf");
            Assert.Equal(InfoPanelNativePreviewKind.MacPdf, await provider.ProbeAsync(pdf, pdf.FullPath, ".pdf", hostKind, CancellationToken.None));

            foreach (var docName in new[] { "note.rtf", "report.docx", "sheet.xlsx", "slides.pptx", "memo.pages", "budget.numbers", "deck.key", "doc.odt", "calc.ods", "show.odp" })
            {
                var doc = MakeEntry(docName);
                Assert.Equal(InfoPanelNativePreviewKind.MacDocument, await provider.ProbeAsync(doc, doc.FullPath, doc.Extension, hostKind, CancellationToken.None));
            }

            foreach (var videoName in new[] { "clip.mp4", "movie.mov" })
            {
                var vid = MakeEntry(videoName);
                Assert.Equal(InfoPanelNativePreviewKind.MacVideo, await provider.ProbeAsync(vid, vid.FullPath, vid.Extension, hostKind, CancellationToken.None));
            }

            // Extra Quick Look formats NOT supported by legacy MacEmbeddedPreviewService must not be added.
            foreach (var unsupportedName in new[] { "scene.usdz", "mail.eml", "archive.bin" })
            {
                var unsupported = MakeEntry(unsupportedName);
                Assert.False(provider.HasPotentialCandidate(unsupported, unsupported.Extension, hostKind));
                Assert.Equal(InfoPanelNativePreviewKind.None, await provider.ProbeAsync(unsupported, unsupported.FullPath, unsupported.Extension, hostKind, CancellationToken.None));
            }
        }

        // Gallery excludes native video in MacEmbeddedPreviewService.
        var galleryVideo = MakeEntry("clip.mp4");
        Assert.False(provider.HasPotentialCandidate(galleryVideo, ".mp4", PreviewHostKind.Gallery));
        Assert.Equal(InfoPanelNativePreviewKind.None, await provider.ProbeAsync(galleryVideo, galleryVideo.FullPath, ".mp4", PreviewHostKind.Gallery, CancellationToken.None));

        // MacDocumentNativePreviewHandle disables navigation keys; MacVideoNativePreviewHandle disables AutoPlay and tracks occlusion.
        var docEntry = MakeEntry("report.docx");
        var docReq = new InfoPanelNativePreviewRequest(
            docEntry, docEntry.FullPath, ".docx", PreviewHostKind.InfoPanel,
            InfoPanelNativePreviewKind.MacDocument, NavigationKeysEnabled: false,
            IsOccluded: false, IsExpanded: false, IsDarkTheme: false, CornerRadius: 10, MaxPixels: 900);
        using var macDocHandle = new MacDocumentNativePreviewHandle(docReq);
        Assert.False(macDocHandle.HostComponent.NavigationKeys);

        var videoEntry = MakeEntry("clip.mp4");
        var videoReq = new InfoPanelNativePreviewRequest(
            videoEntry, videoEntry.FullPath, ".mp4", PreviewHostKind.ColumnInline,
            InfoPanelNativePreviewKind.MacVideo, NavigationKeysEnabled: false,
            IsOccluded: false, IsExpanded: false, IsDarkTheme: false, CornerRadius: 10, MaxPixels: 900);
        using var macVideoHandle = new MacVideoNativePreviewHandle(videoReq);
        Assert.False(macVideoHandle.HostComponent.AutoPlay);
        Assert.True(macVideoHandle.HostComponent.Active);
        macVideoHandle.SetOccluded(true);
        Assert.False(macVideoHandle.HostComponent.Active);
        macVideoHandle.SetOccluded(false);
        Assert.True(macVideoHandle.HostComponent.Active);
    }

    [Fact]
    public async Task InfoPanelAndColumnInline_MountWindowsShellPreview_WithNavigationKeysDisabled_AndCleanDispose()
    {
        foreach (var embedded in new[] { false, true })
        {
            var expectedHostKind = embedded ? PreviewHostKind.ColumnInline : PreviewHostKind.InfoPanel;
            var rtfEntry = MakeEntry(embedded ? "inline-note.rtf" : "panel-note.rtf");

            var shellBackend = new FakeShellBackend();
            shellBackend.ExistingFiles.Add(rtfEntry.FullPath);
            shellBackend.Handlers[".rtf"] = RtfClsid;

            var provider = new InfoPanelNativePreviewProvider(
                isWindows: static () => true,
                isMacOS: static () => false,
                fileExists: shellBackend.FileExists,
                canPreviewWindowsShell: (p, ext) => AwWindowsShellPreview.CanPreview(p, ext, shellBackend),
                createWindowsShell: req => new WindowsShellNativePreviewHandle(
                    req,
                    shellBackend,
                    hostParentHwndProvider: () => FakeHostHwnd,
                    uiDispatcher: static a => a()));

            var pluginFallbackCalls = 0;
            var panel = CreateTestPanel(
                rtfEntry,
                provider,
                embedded: embedded,
                pluginFallbackObserver: _ => pluginFallbackCalls++,
                onFindPreviewPlugin: _ => { });

            panel.MountForTesting();
            await WaitUntilAsync(() => panel.ActiveNativePreviewHandleForTesting != null);

            var handle = Assert.IsType<WindowsShellNativePreviewHandle>(panel.ActiveNativePreviewHandleForTesting);
            Assert.Equal(expectedHostKind, handle.Request.HostKind);
            Assert.False(handle.Request.NavigationKeysEnabled);
            Assert.False(handle.PreviewComponent.NavigationKeys);
            Assert.Equal(0, pluginFallbackCalls);

            // Simulate mounting AwWindowsShellPreview as AwAUI does when building the tree.
            handle.PreviewComponent.MountForTest();
            var session = Assert.Single(shellBackend.CreatedSessions);
            Assert.False(session.NavigationKeysEnabled);
            Assert.Equal(RtfClsid, session.Clsid);

            var tree = panel.BuildForTesting();
            Assert.Equal("native", GetPreviewState(tree));
            var hostWrap = FindDivByClass(tree, "info-native-preview-host");
            Assert.NotNull(hostWrap);
            Assert.Equal("WindowsShell", hostWrap!.Attributes["data-native-preview-kind"]);
            Assert.Equal(expectedHostKind.ToString(), hostWrap.Attributes["data-native-host-kind"]);
            Assert.Equal("false", hostWrap.Attributes["data-native-nav-keys"]);
            Assert.True(string.IsNullOrEmpty(hostWrap.Attributes["tabindex"])); // Never steals keyboard focus from the file list.
            Assert.Null(FindDivByClass(tree, "info-preview-unsupported-feedback"));

            panel.UnmountForTesting();
            Assert.Null(panel.ActiveNativePreviewHandleForTesting);
            Assert.Equal(1, session.DisposeCount);
            Assert.Equal(1, session.RestoreFocusCount);
        }
    }

    [Fact]
    public async Task SelectionSwitchAndIneligibleTargets_DisposePreviousNativeHandle_AndSkipProbing()
    {
        var provider = new ScriptedNativeProvider
        {
            ProbeHandler = (_, path, ext, _, _) => Task.FromResult(
                ext is ".rtf" or ".docx" ? InfoPanelNativePreviewKind.WindowsShell : InfoPanelNativePreviewKind.None)
        };

        var entryA = MakeEntry("a.rtf", size: 100);
        var panel = CreateTestPanel(entryA, provider);
        panel.MountForTesting();
        await WaitUntilAsync(() => provider.CreatedFakeHandles.Count == 1);
        var handleA = provider.CreatedFakeHandles[0];
        Assert.Equal(0, handleA.DisposeCount);

        // 1. Switch to different file B -> disposes A, mounts B.
        var entryB = MakeEntry("b.docx", size: 200);
        panel.AdoptPropsForTesting(new InfoPanelView(entryB));
        Assert.Equal(1, handleA.DisposeCount);
        await WaitUntilAsync(() => provider.CreatedFakeHandles.Count == 2);
        var handleB = provider.CreatedFakeHandles[1];
        Assert.Equal(entryB.FullPath, handleB.Request.FilePath);

        // 2. Same path B with updated Size/LastModified -> identity changed -> disposes B, creates B2.
        var entryBModified = MakeEntry("b.docx", size: 256, lastModified: new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        panel.AdoptPropsForTesting(new InfoPanelView(entryBModified));
        Assert.Equal(1, handleB.DisposeCount);
        await WaitUntilAsync(() => provider.CreatedFakeHandles.Count == 3);
        var handleB2 = provider.CreatedFakeHandles[2];
        Assert.Equal(0, handleB2.DisposeCount);

        var probeCountBeforeIneligible = provider.ProbeCalls.Count;

        // 3. Switch to directory -> disposes B2, zero probes.
        panel.AdoptPropsForTesting(new InfoPanelView(MakeEntry("Folder", isDirectory: true)));
        Assert.Equal(1, handleB2.DisposeCount);
        Assert.Null(panel.ActiveNativePreviewHandleForTesting);
        Assert.Equal(probeCountBeforeIneligible, provider.ProbeCalls.Count);

        // 4. Switch to cloud-only, virtual, remote, built-in image, built-in text, and null -> zero native probes.
        panel.AdoptPropsForTesting(new InfoPanelView(MakeEntry("cloud.docx", isCloudOnly: true)));
        panel.AdoptPropsForTesting(new InfoPanelView(MakeEntry("virtual.docx", isVirtual: true)));
        panel.AdoptPropsForTesting(new InfoPanelView(MakeEntry("remote.docx", fullPathOverride: "sftp://host/remote.docx")));
        panel.AdoptPropsForTesting(new InfoPanelView(MakeEntry("photo.png")));
        panel.AdoptPropsForTesting(new InfoPanelView(MakeEntry("readme.txt")));
        panel.AdoptPropsForTesting(new InfoPanelView(null));

        Assert.Equal(probeCountBeforeIneligible, provider.ProbeCalls.Count);
        Assert.Null(panel.ActiveNativePreviewHandleForTesting);

        panel.UnmountForTesting();
    }

    [Fact]
    public async Task SelectionRace_StaleAsyncProbeAndLateOutcome_AreRejectedByRequestIdentity()
    {
        var probeA = new TaskCompletionSource<InfoPanelNativePreviewKind>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeB = new TaskCompletionSource<InfoPanelNativePreviewKind>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeC = new TaskCompletionSource<InfoPanelNativePreviewKind>(TaskCreationOptions.RunContinuationsAsynchronously);

        var entryA = MakeEntry("slow-a.docx");
        var entryB = MakeEntry("fast-b.xlsx");
        var entryC = MakeEntry("final-c.rtf");

        var pendingUiQueue = new Queue<Action>();
        var pluginFallbacks = new List<string>();

        var provider = new ScriptedNativeProvider
        {
            ProbeHandler = (_, path, _, _, _) =>
            {
                if (string.Equals(path, entryA.FullPath, StringComparison.Ordinal)) return probeA.Task;
                if (string.Equals(path, entryB.FullPath, StringComparison.Ordinal)) return probeB.Task;
                if (string.Equals(path, entryC.FullPath, StringComparison.Ordinal)) return probeC.Task;
                return Task.FromResult(InfoPanelNativePreviewKind.None);
            }
        };

        var panel = CreateTestPanel(
            entryA,
            provider,
            uiPost: a => lockAndEnqueue(pendingUiQueue, a),
            pluginFallbackObserver: e => pluginFallbacks.Add(e.FullPath));

        static void lockAndEnqueue(Queue<Action> q, Action a)
        {
            lock (q) q.Enqueue(a);
        }

        static void DrainUi(Queue<Action> q)
        {
            while (true)
            {
                Action? next;
                lock (q)
                {
                    if (q.Count == 0) return;
                    next = q.Dequeue();
                }
                next();
            }
        }

        panel.MountForTesting();
        Assert.True(panel.IsNativePreviewProbingForTesting);
        Assert.Equal("loading", GetPreviewState(panel.BuildForTesting()));

        // Rapidly switch from A to B while A's probe is still pending.
        panel.AdoptPropsForTesting(new InfoPanelView(entryB));
        probeB.SetResult(InfoPanelNativePreviewKind.WindowsShell);
        await WaitUntilAsync(() =>
        {
            DrainUi(pendingUiQueue);
            return panel.ActiveNativePreviewHandleForTesting != null;
        });

        var handleB = Assert.IsType<FakeNativeHandle>(panel.ActiveNativePreviewHandleForTesting);
        Assert.Equal(entryB.FullPath, handleB.Request.FilePath);

        // Now resolve A's stale probe: must NOT create a handle for A or disturb B!
        probeA.SetResult(InfoPanelNativePreviewKind.WindowsShell);
        await Task.Delay(25);
        DrainUi(pendingUiQueue);

        Assert.Single(provider.CreatedFakeHandles);
        Assert.Same(handleB, panel.ActiveNativePreviewHandleForTesting);
        Assert.Equal(0, handleB.DisposeCount);

        // Queue a failure from B, then immediately switch to C before the queued UI callback runs.
        handleB.EmitOutcome(PreviewOutcome.Failed("preview.unavailable", "disconnect"));
        panel.AdoptPropsForTesting(new InfoPanelView(entryC));
        Assert.Equal(1, handleB.DisposeCount);

        probeC.SetResult(InfoPanelNativePreviewKind.WindowsShell);
        await WaitUntilAsync(() =>
        {
            DrainUi(pendingUiQueue);
            return panel.ActiveNativePreviewHandleForTesting != null;
        });

        // Stale failure from B must have been dropped; C is active and zero plugin fallback occurred.
        var handleC = Assert.IsType<FakeNativeHandle>(panel.ActiveNativePreviewHandleForTesting);
        Assert.Equal(entryC.FullPath, handleC.Request.FilePath);
        Assert.Equal(0, handleC.DisposeCount);
        Assert.Empty(pluginFallbacks);

        panel.UnmountForTesting();
        Assert.Equal(1, handleC.DisposeCount);
    }

    [Fact]
    public async Task AsyncShellFailureAndCreateNull_DisposeHandleAndFallBackToPluginThenIcon()
    {
        var brokenDoc = MakeEntry("broken.docx");
        var shellBackend = new FakeShellBackend();
        shellBackend.ExistingFiles.Add(brokenDoc.FullPath);
        shellBackend.Handlers[".docx"] = DocxClsid;

        var provider = new InfoPanelNativePreviewProvider(
            isWindows: static () => true,
            isMacOS: static () => false,
            fileExists: shellBackend.FileExists,
            canPreviewWindowsShell: (p, ext) => AwWindowsShellPreview.CanPreview(p, ext, shellBackend),
            createWindowsShell: req => new WindowsShellNativePreviewHandle(
                req,
                shellBackend,
                hostParentHwndProvider: () => FakeHostHwnd,
                uiDispatcher: static a => a()));

        var pluginFallbackPaths = new List<string>();
        var panel = CreateTestPanel(
            brokenDoc,
            provider,
            pluginFallbackObserver: e => pluginFallbackPaths.Add(e.FullPath),
            onFindPreviewPlugin: _ => { });

        panel.MountForTesting();
        await WaitUntilAsync(() => panel.ActiveNativePreviewHandleForTesting != null);

        var handle = Assert.IsType<WindowsShellNativePreviewHandle>(panel.ActiveNativePreviewHandleForTesting);
        handle.PreviewComponent.MountForTest();
        var session = Assert.Single(shellBackend.CreatedSessions);

        // Simulate prevhost.exe becoming ready, then suffering an RPC disconnect.
        session.EmitState(PreviewOutcome.Ready);
        Assert.Empty(pluginFallbackPaths);

        session.EmitState(PreviewOutcome.Failed("preview.unavailable", "系统预览进程已断开", canRetry: false));
        Assert.Null(panel.ActiveNativePreviewHandleForTesting);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal([brokenDoc.FullPath], pluginFallbackPaths);

        var fallbackTree = panel.BuildForTesting();
        Assert.Equal("fallback", GetPreviewState(fallbackTree));
        Assert.Null(FindDivByClass(fallbackTree, "info-native-preview-host"));
        var unsupportedBanner = FindDivByClass(fallbackTree, "info-preview-unsupported-feedback");
        Assert.NotNull(unsupportedBanner);
        Assert.Equal("unsupported", unsupportedBanner!.Attributes["data-fallback-reason"]);

        // Duplicate late failure must not trigger another fallback.
        session.EmitState(PreviewOutcome.Unsupported);
        Assert.Single(pluginFallbackPaths);
        panel.UnmountForTesting();

        // Also verify TryCreate returning null or throwing cleanly triggers fallback without crashing.
        var nullCreateFallbacks = new List<string>();
        var failingProvider = new ScriptedNativeProvider
        {
            ProbeHandler = static (_, _, _, _, _) => Task.FromResult(InfoPanelNativePreviewKind.WindowsShell),
            CreateHandler = static _ => throw new InvalidOperationException("Simulated native init failure")
        };
        var panel2 = CreateTestPanel(
            brokenDoc,
            failingProvider,
            pluginFallbackObserver: e => nullCreateFallbacks.Add(e.FullPath),
            onFindPreviewPlugin: _ => { });
        panel2.MountForTesting();
        await WaitUntilAsync(() => nullCreateFallbacks.Count == 1);
        Assert.Null(panel2.ActiveNativePreviewHandleForTesting);
        var panel2Tree = panel2.BuildForTesting();
        Assert.Equal("fallback", GetPreviewState(panel2Tree));
        Assert.NotNull(FindDivByClass(panel2Tree, "info-preview-unsupported-feedback"));
        panel2.UnmountForTesting();
    }

    [Fact]
    public async Task EncryptedPdf_TerminalError_DisposesHandleAndShowsLockedMessage_WithoutPluginOrShellFallback()
    {
        var lockedPdf = MakeEntry("secret.pdf");
        var pdfFactory = new FakePdfSessionFactory { ReturnPasswordProtected = true };
        var shellBackend = new FakeShellBackend();
        shellBackend.ExistingFiles.Add(lockedPdf.FullPath);
        shellBackend.Handlers[".pdf"] = PdfClsid;

        var provider = new InfoPanelNativePreviewProvider(
            isWindows: static () => true,
            isMacOS: static () => false,
            fileExists: p => string.Equals(p, lockedPdf.FullPath, StringComparison.OrdinalIgnoreCase),
            canPreviewWindowsShell: (p, ext) => AwWindowsShellPreview.CanPreview(p, ext, shellBackend),
            createWindowsPdf: req => new WindowsPdfNativePreviewHandle(req, pdfFactory, uiDispatcher: static a => a()));

        var pluginFallbacks = 0;
        var panel = CreateTestPanel(
            lockedPdf,
            provider,
            pluginFallbackObserver: _ => pluginFallbacks++,
            onFindPreviewPlugin: _ => { });

        panel.MountForTesting();
        await WaitUntilAsync(() => panel.ActiveNativePreviewHandleForTesting != null);

        var pdfHandle = Assert.IsType<WindowsPdfNativePreviewHandle>(panel.ActiveNativePreviewHandleForTesting);
        pdfHandle.PagesComponent.MountForTest();
        await WaitUntilAsync(() => panel.IsNativePreviewTerminalErrorForTesting);

        Assert.Null(panel.ActiveNativePreviewHandleForTesting);
        Assert.Equal("此 PDF 已加密，请解锁后预览", panel.NativeTerminalErrorMessageForTesting);
        Assert.Equal(0, pluginFallbacks);
        Assert.Empty(shellBackend.QueriedExtensions);
        Assert.Empty(shellBackend.CreatedSessions);

        var tree = panel.BuildForTesting();
        Assert.Equal("terminal-error", GetPreviewState(tree));
        Assert.Null(FindDivByClass(tree, "info-native-preview-host"));
        var terminalBanner = FindDivByClass(tree, "info-preview-terminal-feedback");
        Assert.NotNull(terminalBanner);
        Assert.Equal("此 PDF 已加密，请解锁后预览", terminalBanner!.Attributes["data-terminal-message"]);
        Assert.Null(FindDivByClass(tree, "info-preview-unsupported-feedback"));

        panel.UnmountForTesting();
    }

    [Fact]
    public async Task UnreadableNonLockedPdf_FallsBackToPluginAndIcon_NeverToWindowsShell()
    {
        var corruptPdf = MakeEntry("corrupt.pdf");
        var pdfFactory = new FakePdfSessionFactory { ReturnPasswordProtected = false };
        var shellBackend = new FakeShellBackend();
        shellBackend.ExistingFiles.Add(corruptPdf.FullPath);
        shellBackend.Handlers[".pdf"] = PdfClsid;

        var provider = new InfoPanelNativePreviewProvider(
            isWindows: static () => true,
            isMacOS: static () => false,
            fileExists: p => string.Equals(p, corruptPdf.FullPath, StringComparison.OrdinalIgnoreCase),
            canPreviewWindowsShell: (p, ext) => AwWindowsShellPreview.CanPreview(p, ext, shellBackend),
            createWindowsPdf: req => new WindowsPdfNativePreviewHandle(req, pdfFactory, uiDispatcher: static a => a()));

        var pluginFallbackPaths = new List<string>();
        var panel = CreateTestPanel(
            corruptPdf,
            provider,
            pluginFallbackObserver: e => pluginFallbackPaths.Add(e.FullPath),
            onFindPreviewPlugin: _ => { });

        panel.MountForTesting();
        await WaitUntilAsync(() => panel.ActiveNativePreviewHandleForTesting != null);

        var pdfHandle = Assert.IsType<WindowsPdfNativePreviewHandle>(panel.ActiveNativePreviewHandleForTesting);
        pdfHandle.PagesComponent.MountForTest();
        await WaitUntilAsync(() => pluginFallbackPaths.Count == 1);

        Assert.Null(panel.ActiveNativePreviewHandleForTesting);
        Assert.False(panel.IsNativePreviewTerminalErrorForTesting);
        Assert.Equal([corruptPdf.FullPath], pluginFallbackPaths);
        Assert.Empty(shellBackend.QueriedExtensions);
        Assert.Empty(shellBackend.CreatedSessions);

        panel.UnmountForTesting();
    }

    [Fact]
    public async Task MillerProductionInlinePanel_PropagatesOcclusionAndDisableToActualPreviewHandle()
    {
        var entry = MakeEntry("embedded.docx");
        var provider = new ScriptedNativeProvider
        {
            ProbeHandler = static (_, _, _, _, _) => Task.FromResult(InfoPanelNativePreviewKind.WindowsShell)
        };
        var miller = new MillerColumnsView
        {
            Columns = [new MillerColumnState { Index = 0, DirectoryPath = "/virtual", Entries = [entry] }],
            SelectedEntry = entry,
            IsInlineDetailVisible = true,
            ReducedMotionOverrideForTesting = true,
            CheckUiThreadAccessForTesting = () => true
        };
        miller.SetViewportWidthForTesting(1000);
        var build = typeof(MillerColumnsView).GetMethod("Build", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var panel = Assert.Single(WalkTree((Node)build.Invoke(miller, null)!).OfType<InfoPanelView>());
        panel.ConfigureForTesting(uiPost: static a => a(), hashCalculator: static (_, _, _) => Task.FromResult<string?>(null),
            imageExists: static (_, _) => Task.FromResult(false), textSnippetLoader: static (_, _) => Task.FromResult<string?>(null));
        panel.ConfigureNativePreviewForTesting(provider);
        panel.MountForTesting();
        try
        {
            await WaitUntilAsync(() => provider.CreatedFakeHandles.Count == 1);
            var handle = Assert.Single(provider.CreatedFakeHandles);
            handle.EmitOutcome(PreviewOutcome.Ready);
            Assert.Equal(PreviewHostKind.ColumnInline, handle.Request.HostKind);
            miller.SetInlinePreviewVisibility(true, true);
            Assert.True(handle.LastOccluded);
            Assert.Equal(0, handle.DisposeCount);
            miller.SetInlinePreviewVisibility(true, false);
            Assert.False(handle.LastOccluded);
            Assert.Same(handle, panel.ActiveNativePreviewHandleForTesting);
            miller.SetInlinePreviewVisibility(false, true);
            Assert.Equal(1, handle.DisposeCount);
            Assert.Null(panel.ActiveNativePreviewHandleForTesting);
            miller.SetInlinePreviewVisibility(true, false);
            await WaitUntilAsync(() => provider.CreatedFakeHandles.Count == 2);
            Assert.NotSame(handle, panel.ActiveNativePreviewHandleForTesting);
        }
        finally { panel.UnmountForTesting(); }
    }

    [Fact]
    public async Task HideUnmountLivePreviewDisableOcclusionAndExpand_EnforceStrictLifecycle()
    {
        var docEntry = MakeEntry("spec.docx");
        var provider = new ScriptedNativeProvider
        {
            ProbeHandler = static (_, _, _, _, _) => Task.FromResult(InfoPanelNativePreviewKind.WindowsShell)
        };

        var panel = CreateTestPanel(docEntry, provider);
        panel.MountForTesting();
        await WaitUntilAsync(() => provider.CreatedFakeHandles.Count == 1);

        var handle1 = provider.CreatedFakeHandles[0];
        handle1.EmitOutcome(PreviewOutcome.Ready);
        Assert.True(panel.IsNativePreviewReadyForTesting);

        // 1. Occlusion hides/shows without recreating session.
        panel.SetOccluded(true);
        Assert.True(handle1.LastOccluded);
        Assert.Equal(0, handle1.DisposeCount);
        Assert.Equal("true", FindDivByClass(panel.BuildForTesting(), "info-native-preview-host")!.Attributes["data-native-occluded"]);

        panel.SetOccluded(false);
        Assert.False(handle1.LastOccluded);
        Assert.Equal(0, handle1.DisposeCount);

        // 2. Expanding/collapsing InfoPanel keeps live native preview alive (no recreation).
        panel.TogglePreviewExpandedForTesting();
        Assert.Same(handle1, panel.ActiveNativePreviewHandleForTesting);
        Assert.Equal(0, handle1.DisposeCount);
        Assert.Single(provider.CreatedFakeHandles);

        // 3. Disabling live preview (inactive split pane) tears down & disposes native handle immediately.
        panel.SetLivePreviewEnabled(false);
        Assert.Null(panel.ActiveNativePreviewHandleForTesting);
        Assert.Equal(1, handle1.DisposeCount);
        Assert.Equal("inactive-pane", GetPreviewState(panel.BuildForTesting()));

        // 4. Re-enabling live preview creates a fresh native handle.
        panel.SetLivePreviewEnabled(true);
        await WaitUntilAsync(() => provider.CreatedFakeHandles.Count == 2);
        var handle2 = provider.CreatedFakeHandles[1];
        Assert.Same(handle2, panel.ActiveNativePreviewHandleForTesting);
        Assert.Equal(0, handle2.DisposeCount);

        // 5. Switching host kind InfoPanel -> ColumnInline disposes old handle and binds ColumnInline.
        panel.AdoptPropsForTesting(new InfoPanelView(docEntry, embedded: true));
        Assert.Equal(1, handle2.DisposeCount);
        await WaitUntilAsync(() => provider.CreatedFakeHandles.Count == 3);
        var handle3 = provider.CreatedFakeHandles[2];
        Assert.Equal(PreviewHostKind.ColumnInline, handle3.Request.HostKind);
        Assert.False(handle3.Request.NavigationKeysEnabled);

        // 6. Unmount disposes active handle cleanly and ignores subsequent late outcomes.
        panel.UnmountForTesting();
        Assert.Null(panel.ActiveNativePreviewHandleForTesting);
        Assert.Equal(1, handle3.DisposeCount);
        handle3.EmitOutcome(PreviewOutcome.Failed("preview.unavailable", "late"));
        Assert.Null(panel.ActiveNativePreviewHandleForTesting);
    }

    [Fact]
    public async Task UnmountWhileProbePending_CancelsProbeAndSuppressesPostUnmountAttach()
    {
        var slowEntry = MakeEntry("slow.rtf");
        var probeTcs = new TaskCompletionSource<InfoPanelNativePreviewKind>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedToken = default;

        var provider = new ScriptedNativeProvider
        {
            ProbeHandler = (_, _, _, _, ct) =>
            {
                observedToken = ct;
                return probeTcs.Task;
            }
        };

        var queuedUi = new Queue<Action>();
        var pluginFallbacks = 0;
        var panel = CreateTestPanel(
            slowEntry,
            provider,
            uiPost: a => { lock (queuedUi) queuedUi.Enqueue(a); },
            pluginFallbackObserver: _ => pluginFallbacks++);

        panel.MountForTesting();
        await WaitUntilAsync(() => provider.ProbeCalls.Count == 1);

        panel.UnmountForTesting();
        Assert.True(observedToken.IsCancellationRequested);

        // Even if the probe ignores cancellation and returns a valid kind, post-unmount attach must never happen.
        probeTcs.SetResult(InfoPanelNativePreviewKind.WindowsShell);
        await Task.Delay(25);
        while (true)
        {
            Action? next;
            lock (queuedUi)
            {
                if (queuedUi.Count == 0) break;
                next = queuedUi.Dequeue();
            }
            next();
        }

        Assert.Empty(provider.CreateRequests);
        Assert.Empty(provider.CreatedFakeHandles);
        Assert.Equal(0, pluginFallbacks);
    }
}
