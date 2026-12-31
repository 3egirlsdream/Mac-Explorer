using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Styles;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class GalleryContentTests : IDisposable
{
    // Valid 1x1 RGBA PNG for decoding real thumbnail bitmaps via IThumbnailService default implementation.
    private static readonly byte[] TinyPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private readonly string _tempDir;

    public GalleryContentTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"fkfinder-gallery-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task NotesTxt_DisplaysRealTextPreview_InsteadOfPlaceholder()
    {
        var path = WriteTempFile("notes.txt", "Hello FKFinder\nLine 2: real text preview");
        var entry = MakeEntry(path, ".txt");
        var view = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry
        };

        var root = await BuildUntilAsync(view, tree =>
            FindElements(tree).Any(el =>
                el.Key?.ToString() == $"hero-text:{path}"
                && GetAttr(el, "data-gallery-preview") == "text"));

        Assert.DoesNotContain(FindElements(root), el => el.Key?.ToString() == $"hero-placeholder:{path}");

        var textSpan = FindElements(root).FirstOrDefault(el => el.Key?.ToString() == $"gallery-text-span:{path}");
        Assert.NotNull(textSpan);
        Assert.Contains("white-space:pre-wrap", textSpan!.Style.Text, StringComparison.Ordinal);

        var renderedText = CollectText(textSpan);
        Assert.Contains("Hello FKFinder", renderedText, StringComparison.Ordinal);
        Assert.Contains("Line 2: real text preview", renderedText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("config.json", ".json", "{\"mode\":\"gallery\",\"ok\":true}")]
    [InlineData("Program.cs", ".cs", "public static class Sample { }")]
    [InlineData("README.md", ".md", "# Notes\nPlain text fallback for Markdown")]
    public async Task JsonCodeAndMarkdown_UseTextPreviewChain(string fileName, string ext, string content)
    {
        var path = WriteTempFile(fileName, content);
        var entry = MakeEntry(path, ext);
        var view = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry
        };

        var root = await BuildUntilAsync(view, tree =>
            FindElements(tree).Any(el =>
                el.Key?.ToString() == $"hero-text:{path}"
                && GetAttr(el, "data-gallery-preview") == "text"));

        var textSpan = FindElements(root).FirstOrDefault(el => el.Key?.ToString() == $"gallery-text-span:{path}");
        Assert.NotNull(textSpan);
        Assert.Contains(content.Split('\n')[0], CollectText(textSpan!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotesTxt_ActionBar_ExposesAllEightActions_AndWiresCallbacks()
    {
        var content = "Copyable gallery text content";
        var path = WriteTempFile("notes.txt", content);
        var entry = MakeEntry(path, ".txt");

        string? copiedText = null;
        FileSystemEntry? tagged = null;
        FileSystemEntry? opened = null;
        FileSystemEntry? previewed = null;
        var infoToggled = 0;
        FileSystemEntry? revealed = null;
        FileSystemEntry? copiedPath = null;
        FileSystemEntry? deleted = null;

        var view = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry,
            IsInfoPanelOpen = true,
            OnCopyText = t => copiedText = t,
            OnTag = e => tagged = e,
            OnOpen = e => opened = e,
            OnPreview = e => previewed = e,
            OnToggleInfoPanel = () => infoToggled++,
            OnReveal = e => revealed = e,
            OnCopyPath = e => copiedPath = e,
            OnDelete = e => deleted = e
        };

        var root = await BuildUntilAsync(view, tree =>
            FindElements(tree).Any(el => GetAttr(el, "data-action") == "copy-text"));

        // Rendering or selecting must never auto-open or auto-delete files.
        Assert.Null(opened);
        Assert.Null(deleted);
        Assert.True(File.Exists(path));

        var actionButtons = FindElements(root)
            .Where(el => !string.IsNullOrEmpty(GetAttr(el, "data-action")))
            .ToList();
        var actionIds = actionButtons.Select(el => GetAttr(el, "data-action")!).ToArray();

        Assert.Equal(
            ["copy-text", "tag", "open", "quick-look", "info", "reveal", "copy-path", "delete"],
            actionIds);

        var infoBtn = actionButtons.Single(el => GetAttr(el, "data-action") == "info");
        Assert.Contains("gallery-bar-btn", infoBtn.Class.Text, StringComparison.Ordinal);
        Assert.Contains("active", infoBtn.Class.Text, StringComparison.Ordinal);

        var deleteBtn = actionButtons.Single(el => GetAttr(el, "data-action") == "delete");
        Assert.Contains("danger-action", deleteBtn.Class.Text, StringComparison.Ordinal);

        foreach (var btn in actionButtons)
            ((Div)btn).OnClick?.Invoke(default!);

        Assert.Equal(content, copiedText);
        Assert.Same(entry, tagged);
        Assert.Same(entry, opened);
        Assert.Same(entry, previewed);
        Assert.Equal(1, infoToggled);
        Assert.Same(entry, revealed);
        Assert.Same(entry, copiedPath);
        Assert.Same(entry, deleted);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task NonImageDocument_Pdf_UsesThumbnailPreviewChain_ForHeroAndFilmstrip()
    {
        var path = WriteTempFile("report.pdf", "%PDF-1.4\n%%EOF");
        var entry = MakeEntry(path, ".pdf");
        var thumbSvc = new RecordingThumbnailService(returnBitmap: true);

        var view = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry,
            ThumbnailService = thumbSvc
        };

        var root = await BuildUntilAsync(view, tree =>
            FindElements(tree).Any(el =>
                el.Key?.ToString() == $"hero-doc:{path}"
                && GetAttr(el, "data-gallery-preview") == "document")
            && FindElements(tree).Any(el =>
                el.Key?.ToString() == $"gallery-tile-img:{path}"
                && GetAttr(el, "data-thumb-kind") == "bitmap"));

        Assert.Contains(thumbSvc.Requests, r => r.Path == path && r.MaxPixelSize == 1024);
        Assert.Contains(thumbSvc.Requests, r => r.Path == path && r.MaxPixelSize == 128);

        var tileImg = FindElements(root).Single(el => el.Key?.ToString() == $"gallery-tile-img:{path}");
        Assert.Equal("bitmap", GetAttr(tileImg, "data-thumb-kind"));
        Assert.Contains("object-fit:contain", tileImg.Style.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Filmstrip_RequestsRealThumbnailForTextFile_AndFallsBackToSnippetOnMiss()
    {
        var hitPath = WriteTempFile("hit-notes.txt", "Real thumbnail note");
        var hitEntry = MakeEntry(hitPath, ".txt");
        var hitThumbs = new RecordingThumbnailService(returnBitmap: true);

        var hitView = new FileGalleryView
        {
            Entries = [hitEntry],
            SelectedEntry = hitEntry,
            ThumbnailService = hitThumbs
        };

        var hitRoot = await BuildUntilAsync(hitView, tree =>
            FindElements(tree).Any(el =>
                el.Key?.ToString() == $"gallery-tile-img:{hitPath}"
                && GetAttr(el, "data-thumb-kind") == "bitmap"));

        Assert.Contains(hitThumbs.Requests, r => r.Path == hitPath && r.MaxPixelSize == 128);
        Assert.Contains(FindElements(hitRoot), el =>
            el.Key?.ToString() == $"gallery-tile-img:{hitPath}" && GetAttr(el, "data-thumb-kind") == "bitmap");

        var missPath = WriteTempFile("script.ts", "export const answer = 42;\nconsole.log(answer);");
        var missEntry = MakeEntry(missPath, ".ts");
        var missThumbs = new RecordingThumbnailService(returnBitmap: false);

        var missView = new FileGalleryView
        {
            Entries = [missEntry],
            SelectedEntry = missEntry,
            ThumbnailService = missThumbs
        };

        var missRoot = await BuildUntilAsync(missView, tree =>
            FindElements(tree).Any(el =>
                el.Key?.ToString() == $"gallery-tile-text:{missPath}"
                && GetAttr(el, "data-thumb-kind") == "text-snippet"));

        Assert.Contains(missThumbs.Requests, r => r.Path == missPath && r.MaxPixelSize == 128);
        var snippetEl = FindElements(missRoot).Single(el => el.Key?.ToString() == $"gallery-tile-text:{missPath}");
        Assert.Contains("export const answer = 42;", CollectText(snippetEl), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CloudOnlyAndDownloadingFiles_NeverReadDiskOrRequestThumbnails()
    {
        var cloudTxtPath = WriteTempFile("cloud-note.txt", "MUST NOT BE READ FROM CLOUD");
        var cloudPdfPath = WriteTempFile("downloading.pdf", "%PDF-1.4\n%%EOF");
        var cloudTxt = MakeEntry(cloudTxtPath, ".txt", isCloudOnly: true);
        var cloudPdf = MakeEntry(cloudPdfPath, ".pdf", isCloudDownloading: true);
        var thumbSvc = new RecordingThumbnailService(returnBitmap: true);

        var view = new FileGalleryView
        {
            Entries = [cloudTxt, cloudPdf],
            SelectedEntry = cloudTxt,
            ThumbnailService = thumbSvc,
            OnCopyText = _ => { }
        };

        var root1 = BuildTree(view);
        await Task.Delay(120);
        root1 = BuildTree(view);

        Assert.Empty(thumbSvc.Requests);
        Assert.Contains(FindElements(root1), el =>
            el.Key?.ToString() == $"hero-placeholder:{cloudTxtPath}"
            && GetAttr(el, "data-gallery-preview") == "placeholder");
        Assert.DoesNotContain(FindElements(root1), el => GetAttr(el, "data-action") == "copy-text");
        Assert.DoesNotContain("MUST NOT BE READ FROM CLOUD", CollectText(root1), StringComparison.Ordinal);

        view.SelectedEntry = cloudPdf;
        var root2 = BuildTree(view);
        await Task.Delay(120);
        root2 = BuildTree(view);

        Assert.Empty(thumbSvc.Requests);
        Assert.Contains(FindElements(root2), el =>
            el.Key?.ToString() == $"hero-placeholder:{cloudPdfPath}"
            && GetAttr(el, "data-gallery-preview") == "placeholder");
    }

    [Fact]
    public async Task TagButton_WithTagService_TogglesInlinePopupWithoutMainShellCallback()
    {
        var path = WriteTempFile("tagged.txt", "tag test");
        var entry = MakeEntry(path, ".txt");
        var tagSvc = new RecordingTagService();

        var view = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry,
            FileTagService = tagSvc
        };

        var initial = BuildTree(view);
        var tagBtn = FindElements(initial).Single(el => GetAttr(el, "data-action") == "tag");
        Assert.Contains("gallery-bar-btn", tagBtn.Class.Text, StringComparison.Ordinal);

        ((Div)tagBtn).OnClick?.Invoke(default!);

        var withPopup = await BuildUntilAsync(view, tree =>
            FindElements(tree).Any(el =>
                el.Key?.ToString() == "gallery-tag-popup"
                && GetAttr(el, "data-gallery-popup") == "tag")
            && tagSvc.SidebarQueries > 0);

        Assert.Contains(FindElements(withPopup), el => el.Key?.ToString() == "gallery-tag-popup");
        Assert.True(tagSvc.FileTagQueries > 0);
    }

    [Fact]
    public void DeleteAction_HiddenForReadOnlyOrVirtualEntries_AndSafeWhenUnwired()
    {
        var path = WriteTempFile("readonly.txt", "safe");
        var readOnlyEntry = MakeEntry(path, ".txt", isWritable: false);
        var roView = new FileGalleryView
        {
            Entries = [readOnlyEntry],
            SelectedEntry = readOnlyEntry
        };

        var roRoot = BuildTree(roView);
        Assert.DoesNotContain(FindElements(roRoot), el => GetAttr(el, "data-action") == "delete");

        var writableEntry = MakeEntry(path, ".txt", isWritable: true);
        var unwiredView = new FileGalleryView
        {
            Entries = [writableEntry],
            SelectedEntry = writableEntry
        };

        var unwiredRoot = BuildTree(unwiredView);
        var deleteBtn = FindElements(unwiredRoot).Single(el => GetAttr(el, "data-action") == "delete");
        ((Div)deleteBtn).OnClick?.Invoke(default!);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task NotesTxt_RendersFlatTransparentOnStage_WithoutWhiteCardOrShadow()
    {
        var path = WriteTempFile("notes.txt", "Project notes\nSecond line");
        var entry = MakeEntry(path, ".txt");
        var view = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry
        };

        var root = await BuildUntilAsync(view, tree =>
            FindElements(tree).Any(el =>
                el.Key?.ToString() == $"hero-text:{path}"
                && GetAttr(el, "data-gallery-preview") == "text"));

        var canvasWrap = FindElements(root).Single(el => el.Key?.ToString() == $"hero:{path}");
        Assert.Contains("padding:14px 16px 68px 16px;", canvasWrap.Style.Text, StringComparison.Ordinal);
        Assert.Contains("align-items:stretch;justify-content:flex-start;", canvasWrap.Style.Text, StringComparison.Ordinal);

        var heroText = FindElements(root).Single(el => el.Key?.ToString() == $"hero-text:{path}");
        Assert.Contains("background:transparent;", heroText.Style.Text, StringComparison.Ordinal);
        Assert.Contains("border:none;", heroText.Style.Text, StringComparison.Ordinal);
        Assert.Contains("border-radius:0;", heroText.Style.Text, StringComparison.Ordinal);
        Assert.Empty(FindNodes<DrawingSurface>(heroText));

        var scrollContent = FindElements(root).Single(el => el.Key?.ToString() == $"gallery-text-content:{path}");
        Assert.Contains("padding:8px;", scrollContent.Style.Text, StringComparison.Ordinal);
        Assert.Contains("background:transparent;", scrollContent.Style.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void NavChevrons_HiddenAtRest_AndVisibleOnlyOnHover()
    {
        var pathA = WriteTempFile("a.txt", "A");
        var pathB = WriteTempFile("b.txt", "B");
        var entryA = MakeEntry(pathA, ".txt");
        var entryB = MakeEntry(pathB, ".txt");

        var view = new FileGalleryView
        {
            Entries = [entryA, entryB],
            SelectedEntry = entryA
        };

        var atRest = BuildTree(view);
        Assert.DoesNotContain(FindElements(atRest), el => el.Key?.ToString() == "gallery-prev");
        var nextZone = FindElements(atRest).Single(el => el.Key?.ToString() == "gallery-next");
        Assert.Equal("false", GetAttr(nextZone, "data-step-visible"));
        Assert.DoesNotContain(FindElements(atRest), el => el.Key?.ToString() == "gallery-next-glass");

        ((Div)nextZone).OnPointerEnter?.Invoke(default!);
        var hovered = BuildTree(view);
        var nextZoneHovered = FindElements(hovered).Single(el => el.Key?.ToString() == "gallery-next");
        Assert.Equal("true", GetAttr(nextZoneHovered, "data-step-visible"));
        var nextGlass = FindElements(hovered).Single(el => el.Key?.ToString() == "gallery-next-glass");
        Assert.Contains("width:48px;height:64px;", nextGlass.Style.Text, StringComparison.Ordinal);

        ((Div)nextZoneHovered).OnPointerLeave?.Invoke(default!);
        var afterLeave = BuildTree(view);
        Assert.Equal("false", GetAttr(FindElements(afterLeave).Single(el => el.Key?.ToString() == "gallery-next"), "data-step-visible"));
        Assert.DoesNotContain(FindElements(afterLeave), el => el.Key?.ToString() == "gallery-next-glass");
    }

    [Fact]
    public void ActionBar_UsesLightShadow_AndDeleteIconTurnsRedOnlyOnHover()
    {
        var path = WriteTempFile("notes.txt", "Project notes");
        var entry = MakeEntry(path, ".txt");
        var view = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry
        };

        var restTree = BuildTree(view);
        var barGlass = FindNodes<AwBackdropGlassSurface>(restTree)
            .Single(g => g.Key?.ToString() == "gallery-action-bar-glass");
        Assert.Equal(ShadowPreset.WorkspacePanelCard, barGlass.OuterShadow);

        var expectedRest = ThemeStylesheet.IsDark ? "#E5E7EB" : "#1D1D1F";
        var expectedDangerHover = ThemeStylesheet.IsDark ? "#F87171" : "#BF3B43";

        var deleteBtn = FindElements(restTree).Single(el => GetAttr(el, "data-action") == "delete");
        Assert.Contains("width:30px;height:30px;", deleteBtn.Style.Text, StringComparison.Ordinal);
        Assert.Equal(expectedRest, GetAttr(deleteBtn, "data-icon-color"));

        ((Div)deleteBtn).OnPointerEnter?.Invoke(default!);
        var hoveredTree = BuildTree(view);
        var hoveredDelete = FindElements(hoveredTree).Single(el => GetAttr(el, "data-action") == "delete");
        Assert.Equal(expectedDangerHover, GetAttr(hoveredDelete, "data-icon-color"));

        ((Div)hoveredDelete).OnPointerLeave?.Invoke(default!);
        var leftTree = BuildTree(view);
        var leftDelete = FindElements(leftTree).Single(el => GetAttr(el, "data-action") == "delete");
        Assert.Equal(expectedRest, GetAttr(leftDelete, "data-icon-color"));
    }

    [Fact]
    public void Filmstrip_MatchesAvaloniaMetricsAndSpacing()
    {
        var pathA = WriteTempFile("a.txt", "A");
        var pathB = WriteTempFile("b.txt", "B");
        var entryA = MakeEntry(pathA, ".txt");
        var entryB = MakeEntry(pathB, ".txt");

        var view = new FileGalleryView
        {
            Entries = [entryA, entryB],
            SelectedEntry = entryA
        };

        var root = BuildTree(view);
        // Matches Views/FileListView.Gallery.cs (CellWidth=85, Frame=77x60, Stride=CellWidth+10=95)
        // and Assets/GalleryStyles.axaml (ListBox Padding="12,4,12,6", ListBoxItem Margin="3,0" Padding="2,4,2,2"):
        // strip horizontal inset = 12 + 3 = 15px, gap = 3 + 3 = 6px, option width = 85 + 2 + 2 = 89px.
        var strip = FindElements(root).Single(el => el.Key?.ToString() == "gallery-strip");
        Assert.Contains("gap:6px;", strip.Style.Text, StringComparison.Ordinal);
        Assert.Contains("padding:4px 15px 6px 15px;", strip.Style.Text, StringComparison.Ordinal);

        var cellA = FindElements(root).Single(el => el.Key?.ToString() == $"gallery-tile:{pathA}");
        Assert.Contains("width:89px;", cellA.Style.Text, StringComparison.Ordinal);
        Assert.Contains("padding:4px 2px 2px 2px;", cellA.Style.Text, StringComparison.Ordinal);

        var frameA = FindElements(root).Single(el => el.Key?.ToString() == $"gallery-tile-frame:{pathA}");
        Assert.Contains("width:77px;height:60px;", frameA.Style.Text, StringComparison.Ordinal);

        var metrics = FileGalleryView.CalculateFilmstripMetrics(108f);
        Assert.Equal(85, metrics.CellContentWidth);
        Assert.Equal(95, metrics.Stride);
    }

    [Fact]
    public void Escape_RespectsPriority_TagPopup_ThenZoom_ThenRequestExit_AndIgnoresModifiedEscape()
    {
        var imgPath = Path.Combine(_tempDir, "photo.png");
        File.WriteAllBytes(imgPath, TinyPngBytes);
        var entry = MakeEntry(imgPath, ".png");

        var exitCount = 0;
        var view = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry,
            FileTagService = new RecordingTagService(),
            OnRequestExit = () => exitCount++
        };

        // Prime initial selection state so subsequent keyboard toggles are preserved across rebuilds.
        BuildTree(view);

        Assert.True(view.DispatchKey("z"));
        Assert.True(view.DispatchKey("t"));

        var openTree = BuildTree(view);
        Assert.Contains(FindElements(openTree), el => el.Key?.ToString() == "gallery-tag-popup");
        Assert.Contains("active", FindElements(openTree).Single(el => GetAttr(el, "data-action") == "zoom").Class.Text, StringComparison.Ordinal);

        foreach (var mod in Enum.GetValues<KeyModifiers>())
        {
            if (mod == default) continue;
            Assert.False(view.DispatchKey("Escape", mod));
        }
        Assert.Equal(0, exitCount);

        // 1st Esc: dismiss tag popup first.
        Assert.True(view.DispatchKey("Escape"));
        var afterTagEsc = BuildTree(view);
        Assert.DoesNotContain(FindElements(afterTagEsc), el => el.Key?.ToString() == "gallery-tag-popup");
        Assert.Contains("active", FindElements(afterTagEsc).Single(el => GetAttr(el, "data-action") == "zoom").Class.Text, StringComparison.Ordinal);
        Assert.Equal(0, exitCount);

        // 2nd Esc: reset image zoom next.
        Assert.True(view.DispatchKey("Escape"));
        var afterZoomEsc = BuildTree(view);
        Assert.DoesNotContain("active", FindElements(afterZoomEsc).Single(el => GetAttr(el, "data-action") == "zoom").Class.Text, StringComparison.Ordinal);
        Assert.Equal(0, exitCount);

        // 3rd Esc: request exit back to Grid.
        Assert.True(view.DispatchKey("Escape"));
        Assert.Equal(1, exitCount);

        // Esc in empty directory still requests exit.
        var emptyView = new FileGalleryView
        {
            Entries = [],
            OnRequestExit = () => exitCount++
        };
        Assert.True(emptyView.DispatchKey("Escape"));
        Assert.Equal(2, exitCount);

        // Unwired OnRequestExit does not swallow Esc.
        var unwiredView = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry
        };
        BuildTree(unwiredView);
        Assert.False(unwiredView.DispatchKey("Escape"));
    }

    [Fact]
    public void KeyboardShortcuts_IgnoreModifiersExceptShiftR_AndHandleUnmodifiedKeys()
    {
        var imgPath = Path.Combine(_tempDir, "a.png");
        File.WriteAllBytes(imgPath, TinyPngBytes);
        var txtPath = WriteTempFile("b.txt", "hello");
        var imgEntry = MakeEntry(imgPath, ".png");
        var txtEntry = MakeEntry(txtPath, ".txt");

        FileSystemEntry? selected = null;
        FileSystemEntry? opened = null;
        FileSystemEntry? previewed = null;
        FileSystemEntry? tagged = null;
        var infoToggled = 0;

        var view = new FileGalleryView
        {
            Entries = [imgEntry, txtEntry],
            SelectedEntry = imgEntry,
            OnSelect = e => selected = e,
            OnOpen = e => opened = e,
            OnPreview = e => previewed = e,
            OnTag = e => tagged = e,
            OnToggleInfoPanel = () => infoToggled++
        };

        BuildTree(view);

        foreach (var mod in Enum.GetValues<KeyModifiers>())
        {
            if (mod == default) continue;
            Assert.False(view.DispatchKey("ArrowLeft", mod));
            Assert.False(view.DispatchKey("ArrowRight", mod));
            Assert.False(view.DispatchKey("Home", mod));
            Assert.False(view.DispatchKey("End", mod));
            Assert.False(view.DispatchKey("Enter", mod));
            Assert.False(view.DispatchKey("Escape", mod));
            Assert.False(view.DispatchKey("z", mod));
            Assert.False(view.DispatchKey("c", mod));
            Assert.False(view.DispatchKey("i", mod));
            Assert.False(view.DispatchKey("t", mod));
            Assert.False(view.DispatchKey(" ", mod));

            if (mod != KeyModifiers.Shift)
            {
                Assert.False(view.DispatchKey("r", mod));
                Assert.False(view.DispatchKey("r", mod | KeyModifiers.Shift));
            }
        }

        Assert.Null(selected);
        Assert.Null(opened);
        Assert.Null(previewed);
        Assert.Null(tagged);
        Assert.Equal(0, infoToggled);

        // Unmodified R (+90) and Shift+R (-90) on image.
        Assert.True(view.DispatchKey("r"));
        var rot90 = BuildTree(view);
        Assert.Contains("transform:rotate(90deg);", FindElements(rot90).Single(el => el.Key?.ToString() == $"hero-img-frame:{imgPath}").Style.Text, StringComparison.Ordinal);

        Assert.True(view.DispatchKey("r", KeyModifiers.Shift));
        var rot0 = BuildTree(view);
        Assert.DoesNotContain("transform:rotate(", FindElements(rot0).Single(el => el.Key?.ToString() == $"hero-img-frame:{imgPath}").Style.Text, StringComparison.Ordinal);

        Assert.True(view.DispatchKey("r", KeyModifiers.Shift));
        var rot270 = BuildTree(view);
        Assert.Contains("transform:rotate(270deg);", FindElements(rot270).Single(el => el.Key?.ToString() == $"hero-img-frame:{imgPath}").Style.Text, StringComparison.Ordinal);

        // Unmodified C toggles checkerboard on image.
        Assert.True(view.DispatchKey("c"));
        var noChecker = BuildTree(view);
        Assert.DoesNotContain("active", FindElements(noChecker).Single(el => GetAttr(el, "data-action") == "checkerboard").Class.Text, StringComparison.Ordinal);

        // Navigation & non-image shortcut gating.
        Assert.True(view.DispatchKey("ArrowRight"));
        Assert.Same(txtEntry, selected);
        BuildTree(view);

        Assert.False(view.DispatchKey("r"));
        Assert.False(view.DispatchKey("r", KeyModifiers.Shift));
        Assert.False(view.DispatchKey("z"));
        Assert.False(view.DispatchKey("c"));

        Assert.True(view.DispatchKey("Home"));
        Assert.Same(imgEntry, selected);
        Assert.True(view.DispatchKey("End"));
        Assert.Same(txtEntry, selected);
        Assert.True(view.DispatchKey("ArrowLeft"));
        Assert.Same(imgEntry, selected);
        Assert.True(view.DispatchKey("Enter"));
        Assert.Same(imgEntry, opened);
        Assert.True(view.DispatchKey(" "));
        Assert.Same(imgEntry, previewed);
        Assert.True(view.DispatchKey("i"));
        Assert.Equal(1, infoToggled);
        Assert.True(view.DispatchKey("t"));
        Assert.Same(imgEntry, tagged);
    }

    private string WriteTempFile(string fileName, string content)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllText(path, content, Encoding.UTF8);
        return path;
    }

    private static FileSystemEntry MakeEntry(
        string fullPath,
        string extension,
        bool isCloudOnly = false,
        bool isCloudDownloading = false,
        bool isWritable = true,
        bool isVirtual = false)
    {
        var info = File.Exists(fullPath) ? new FileInfo(fullPath) : null;
        return new FileSystemEntry
        {
            FullPath = fullPath,
            Name = Path.GetFileName(fullPath),
            Extension = extension,
            IsDirectory = false,
            IsReadable = true,
            IsWritable = isWritable,
            IsVirtual = isVirtual,
            IsCloudOnly = isCloudOnly,
            IsCloudDownloading = isCloudDownloading,
            Size = info?.Length ?? 0,
            LastModified = info?.LastWriteTimeUtc ?? DateTime.UtcNow,
            IconKey = extension == ".pdf" ? "file-pdf" : extension == ".png" ? "file-image" : "file-text"
        };
    }

    private static Node BuildTree(FileGalleryView view)
    {
        var method = typeof(FileGalleryView).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Build method not found on FileGalleryView");
        return (Node)method.Invoke(view, null)!;
    }

    private static async Task<Node> BuildUntilAsync(FileGalleryView view, Func<Node, bool> predicate, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        Node latest = BuildTree(view);
        while (!predicate(latest) && Environment.TickCount64 < deadline)
        {
            await Task.Delay(25);
            latest = BuildTree(view);
        }
        return latest;
    }

    private static List<ElementNode> FindElements(Node root)
    {
        var results = new List<ElementNode>();
        Walk(root, results);
        return results;
    }

    private static List<T> FindNodes<T>(Node root) where T : Node
    {
        var results = new List<T>();
        WalkNodes(root, results);
        return results;
    }

    private static void WalkNodes<T>(Node? node, List<T> results) where T : Node
    {
        if (node == null) return;
        if (node is T matched)
            results.Add(matched);

        if (node is ElementNode el)
        {
            for (var i = 0; i < el.Children.Count; i++)
                WalkNodes(el.Children[i], results);
            return;
        }

        var type = node.GetType();
        if (type.GetProperty("Child")?.GetValue(node) is Node child)
            WalkNodes(child, results);
        if (type.GetProperty("Content")?.GetValue(node) is Node content)
            WalkNodes(content, results);
        if (type.GetProperty("Children")?.GetValue(node) is IEnumerable<Node> children)
        {
            foreach (var c in children)
                WalkNodes(c, results);
        }
    }

    private static void Walk(Node? node, List<ElementNode> results)
    {
        if (node == null) return;
        if (node is ElementNode el)
        {
            results.Add(el);
            for (var i = 0; i < el.Children.Count; i++)
                Walk(el.Children[i], results);
            return;
        }

        var type = node.GetType();
        var walkedNested = false;
        if (type.GetProperty("Child")?.GetValue(node) is Node child)
        {
            walkedNested = true;
            Walk(child, results);
        }
        if (type.GetProperty("Content")?.GetValue(node) is Node content)
        {
            walkedNested = true;
            Walk(content, results);
        }
        if (type.GetProperty("Children")?.GetValue(node) is IEnumerable<Node> children)
        {
            walkedNested = true;
            foreach (var c in children)
                Walk(c, results);
        }
        if (!walkedNested && type.Name == "AppScrollArea"
            && type.GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic) is { } buildMethod
            && buildMethod.Invoke(node, null) is Node built)
        {
            Walk(built, results);
        }
    }

    private static string CollectText(Node? node)
    {
        var sb = new StringBuilder();
        CollectTextCore(node, sb);
        return sb.ToString();
    }

    private static void CollectTextCore(Node? node, StringBuilder sb)
    {
        if (node == null) return;
        var type = node.GetType();
        if (type.GetProperty("Text")?.GetValue(node) is string text && text.Length > 0)
            sb.Append(text);
        else if (type.GetProperty("Value")?.GetValue(node) is string val && val.Length > 0)
            sb.Append(val);

        if (node is ElementNode el)
        {
            for (var i = 0; i < el.Children.Count; i++)
                CollectTextCore(el.Children[i], sb);
            return;
        }

        if (type.GetProperty("Child")?.GetValue(node) is Node child)
            CollectTextCore(child, sb);
        if (type.GetProperty("Content")?.GetValue(node) is Node content)
            CollectTextCore(content, sb);
    }

    private static string? GetAttr(ElementNode el, string key)
    {
        try
        {
            return el.Attributes[key];
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    private sealed class RecordingThumbnailService(bool returnBitmap) : IThumbnailService
    {
        private readonly ConcurrentQueue<(string Path, int MaxPixelSize)> _requests = new();
        public IReadOnlyList<(string Path, int MaxPixelSize)> Requests => _requests.ToArray();

        public Task<ThumbnailResult?> GetThumbnailResultAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        {
            _requests.Enqueue((filePath, maxPixelSize));
            if (!returnBitmap)
                return Task.FromResult<ThumbnailResult?>(null);
            return Task.FromResult<ThumbnailResult?>(new ThumbnailResult(TinyPngBytes, string.Empty));
        }

        public Task<byte[]?> GetThumbnailAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        {
            _requests.Enqueue((filePath, maxPixelSize));
            return Task.FromResult<byte[]?>(returnBitmap ? TinyPngBytes : null);
        }

        public Task<byte[]?> GetFaceCropAsync(string filePath, float bx, float by, float bw, float bh, int maxPixelSize = 128, CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);

        public bool IsImageFile(string extension)
            => extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase);

        public void EvictFromCache(string filePath)
        {
        }
    }

    private sealed class RecordingTagService : IFileTagService
    {
        private int _fileTagQueries;
        private int _sidebarQueries;
        public int FileTagQueries => Volatile.Read(ref _fileTagQueries);
        public int SidebarQueries => Volatile.Read(ref _sidebarQueries);

        public event EventHandler? TagsChanged;
        public event EventHandler<TagRenamedEventArgs>? TagRenamed;

        public Task<FileTag> CreateTagAsync(string name, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<FileTag> CreateChildTagAsync(string name, string? parentName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task MoveTagAsync(FileTag tag, string? parentName, int index, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task RenameTagAsync(FileTag tag, string newName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task DeleteTagAsync(FileTag tag, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task SetTagColorAsync(FileTag tag, int colorId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task SetTagPinnedAsync(FileTag tag, bool pinned, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<FileTag>> GetFileTagsAsync(string filePath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _fileTagQueries);
            return Task.FromResult<IReadOnlyList<FileTag>>([]);
        }

        public Task<TagSyncResult> SetTagAsync(IReadOnlyList<string> filePaths, FileTag tag, bool applied, CancellationToken cancellationToken = default)
        {
            TagsChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(new TagSyncResult(filePaths.Count, 0));
        }

        public Task<TagSyncResult> MoveTagMembershipAsync(IReadOnlyList<string> filePaths, FileTag sourceTag, FileTag targetTag, CancellationToken cancellationToken = default)
            => Task.FromResult(new TagSyncResult(filePaths.Count, 0));
        public Task<TagSyncResult> RetryPendingAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TagSyncResult(0, 0));

        public Task<IReadOnlyList<FileTag>> GetSidebarTagsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _sidebarQueries);
            return Task.FromResult<IReadOnlyList<FileTag>>([]);
        }

        public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task ReplaceFileTagsAsync(string filePath, IReadOnlyList<string> tags, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task UpdatePathAsync(string oldPath, string newPath, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task CopyPathAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task DeletePathAsync(string path, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        internal void SuppressUnusedEventWarning() => TagRenamed?.Invoke(this, new TagRenamedEventArgs("", ""));
    }
}
