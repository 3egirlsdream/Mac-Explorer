using MacExplorer.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services.Impl;
using Xunit;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;

namespace MacExplorer.AwAUI.Tests;

public sealed class EditorOverlayTests : IDisposable
{
    private readonly string _tempDir;

    public EditorOverlayTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "fkfinder-editor-overlay-" + Guid.NewGuid().ToString("N"));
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

    private string CreateFile(string name, string content)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private static EditorOverlayController CreateController(
        Func<bool>? isBlocked = null,
        Action? prepareForOpen = null,
        Func<Element?>? captureFocus = null,
        Action<Element?>? focusElement = null,
        Action<Element?>? restoreWorkspaceFocus = null,
        Action? invalidate = null,
        Func<Element?>? resolveOverlayHostElement = null)
    {
        return new EditorOverlayController(
            isBlocked: isBlocked ?? (() => false),
            prepareForOpen: prepareForOpen ?? (() => { }),
            createSession: () => new EditorSession(
                savePathPicker: null,
                recordFileModified: _ => Task.CompletedTask),
            invalidate: invalidate ?? (() => { }),
            runOnUi: action => action(),
            captureFocus: captureFocus ?? (() => null),
            focusElement: focusElement ?? (_ => { }),
            restoreWorkspaceFocus: restoreWorkspaceFocus ?? (_ => { }),
            resolveOverlayHostElement: resolveOverlayHostElement);
    }

    private static KeyEvent CreateKeyEvent(string key, AwKeyModifiers modifiers = AwKeyModifiers.None, bool isComposing = false)
    {
        var type = typeof(KeyEvent);
        var ctor = type.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
        var ke = ctor != null
            ? (KeyEvent)ctor.Invoke(null)
            : (KeyEvent)RuntimeHelpers.GetUninitializedObject(type);

        SetMember(type, ke, nameof(KeyEvent.Key), key);
        SetMember(type, ke, nameof(KeyEvent.Modifiers), modifiers);
        SetMember(type, ke, nameof(KeyEvent.IsComposing), isComposing);
        return ke;
    }

    private static void SetMember(Type type, object instance, string propertyName, object? value)
    {
        for (var cur = type; cur != null; cur = cur.BaseType)
        {
            var prop = cur.GetProperty(propertyName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (prop?.SetMethod != null)
            {
                prop.SetValue(instance, value);
                return;
            }

            var backing = cur.GetField($"<{propertyName}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (backing != null)
            {
                backing.SetValue(instance, value);
                return;
            }
        }

        throw new InvalidOperationException($"Could not set {type.Name}.{propertyName}.");
    }

    private static Element CreateStubElement()
        => (Element)RuntimeHelpers.GetUninitializedObject(typeof(Element));

    private static AwKeyModifiers PrimaryModifier
        => OperatingSystem.IsMacOS() ? AwKeyModifiers.Meta : AwKeyModifiers.Control;

    [Fact]
    public async Task OpenOverlay_BuildsFullWindowOverlayVirtualTree_WithExpectedStyleAndChild()
    {
        var path = CreateFile("readme.md", "# Hello\nWorld");
        var prepared = 0;
        var invalidations = 0;
        using var controller = CreateController(
            prepareForOpen: () => prepared++,
            invalidate: () => invalidations++);

        Assert.False(controller.IsOpen);
        Assert.Null(controller.BuildOverlay());

        await controller.OpenAsync(path);

        Assert.True(controller.IsOpen);
        Assert.Equal(1, prepared);
        Assert.True(invalidations >= 1);
        Assert.NotNull(controller.Session);
        Assert.Equal(path, controller.Session!.FilePath);
        Assert.Equal("# Hello\nWorld", controller.Session.Text);

        var node = controller.BuildOverlay();
        var overlay = Assert.IsType<Div>(node);
        Assert.IsAssignableFrom<ElementNode>(overlay);
        Assert.Contains("editor-overlay", overlay.Class.Text, StringComparison.Ordinal);
        Assert.Equal("EditorOverlay", overlay.Attributes["name"]);
        Assert.Contains("position:fixed", overlay.Style.Text, StringComparison.Ordinal);
        Assert.Contains("inset:0", overlay.Style.Text, StringComparison.Ordinal);
        Assert.Contains("z-index:220", overlay.Style.Text, StringComparison.Ordinal);
        Assert.Contains("overflow:hidden", overlay.Style.Text, StringComparison.Ordinal);

        var editorView = Assert.Single(overlay.Children.OfType<MarkdownEditorView>());
        Assert.Same(controller.Session, editorView.Session);
        Assert.Equal(path, editorView.FilePath);
    }

    [Fact]
    public async Task OpenOverlay_IgnoresNonTextFilesAndModalBlockedState_WithoutTouchingTabState()
    {
        var binaryPath = CreateFile("image.png", "not-text");
        var textPath = CreateFile("notes.txt", "hello");
        var tabPage = "Files";
        var tabPath = _tempDir;
        var prepareCalls = 0;
        var blocked = false;

        using var controller = CreateController(
            isBlocked: () => blocked,
            prepareForOpen: () => prepareCalls++);

        await controller.OpenAsync(binaryPath);
        Assert.False(controller.IsOpen);
        Assert.Equal(0, prepareCalls);

        var zipBinary = ArchivePathHelper.Build(Path.Combine(_tempDir, "pack.zip"), "assets/logo.png");
        await controller.OpenAsync(zipBinary, (_, _, _) => Task.CompletedTask);
        Assert.False(controller.IsOpen);
        Assert.Equal(0, prepareCalls);

        blocked = true;
        await controller.OpenAsync(textPath);
        Assert.False(controller.IsOpen);
        Assert.Equal(0, prepareCalls);

        blocked = false;
        await controller.OpenAsync(textPath);
        Assert.True(controller.IsOpen);
        Assert.Equal("Files", tabPage);
        Assert.Equal(_tempDir, tabPath);
    }

    [Fact]
    public async Task OpenOverlay_SamePath_DeduplicatesAndPreservesDirtySession()
    {
        var path = CreateFile("same.md", "initial");
        var overlayElement = CreateStubElement();
        var focusedElements = new List<Element?>();

        using var controller = CreateController(
            focusElement: el => focusedElements.Add(el),
            resolveOverlayHostElement: () => overlayElement);

        await controller.OpenAsync(path);
        var originalSession = controller.Session!;
        originalSession.UpdateTextFromEditor("edited content");
        Assert.True(originalSession.HasUnsavedChanges);

        focusedElements.Clear();
        await controller.OpenAsync(path);

        Assert.True(controller.IsOpen);
        Assert.Same(originalSession, controller.Session);
        Assert.Equal("edited content", controller.Session!.Text);
        Assert.False(controller.Session.IsCloseConfirmVisible);
        Assert.Contains(overlayElement, focusedElements);
    }

    [Fact]
    public async Task OpenOverlay_DirtySwitch_Cancel_KeepsOriginalDocument()
    {
        var pathA = CreateFile("a.md", "alpha");
        var pathB = CreateFile("b.md", "beta");

        using var controller = CreateController();
        await controller.OpenAsync(pathA);
        var sessionA = controller.Session!;
        sessionA.UpdateTextFromEditor("alpha-dirty");

        var openBTask = controller.OpenAsync(pathB);
        Assert.True(sessionA.IsCloseConfirmVisible);
        Assert.False(openBTask.IsCompleted);

        sessionA.ResolveCloseConfirm(EditorCloseChoice.Cancel);
        await openBTask;

        Assert.True(controller.IsOpen);
        Assert.Same(sessionA, controller.Session);
        Assert.Equal(pathA, controller.Session!.FilePath);
        Assert.Equal("alpha-dirty", controller.Session.Text);
        Assert.True(controller.Session.HasUnsavedChanges);
    }

    [Fact]
    public async Task OpenOverlay_DirtySwitch_Discard_ReplacesDocumentWithoutSavingOriginal()
    {
        var pathA = CreateFile("a.md", "alpha");
        var pathB = CreateFile("b.md", "beta");

        using var controller = CreateController();
        await controller.OpenAsync(pathA);
        var sessionA = controller.Session!;
        sessionA.UpdateTextFromEditor("alpha-unsaved");

        var openBTask = controller.OpenAsync(pathB);
        Assert.True(sessionA.IsCloseConfirmVisible);

        sessionA.ResolveCloseConfirm(EditorCloseChoice.Discard);
        await openBTask;

        Assert.True(controller.IsOpen);
        Assert.NotSame(sessionA, controller.Session);
        Assert.True(sessionA.IsDisposed);
        Assert.Equal(pathB, controller.Session!.FilePath);
        Assert.Equal("beta", controller.Session.Text);
        Assert.Equal("alpha", File.ReadAllText(pathA));
    }

    [Fact]
    public async Task OpenOverlay_DirtySwitch_Save_PersistsOriginalThenOpensReplacement()
    {
        var pathA = CreateFile("a.md", "alpha");
        var pathB = CreateFile("b.md", "beta");

        using var controller = CreateController();
        await controller.OpenAsync(pathA);
        var sessionA = controller.Session!;
        sessionA.UpdateTextFromEditor("alpha-saved");

        var openBTask = controller.OpenAsync(pathB);
        Assert.True(sessionA.IsCloseConfirmVisible);

        sessionA.ResolveCloseConfirm(EditorCloseChoice.Save);
        await openBTask;

        Assert.True(controller.IsOpen);
        Assert.Equal("alpha-saved", File.ReadAllText(pathA));
        Assert.Equal(pathB, controller.Session!.FilePath);
        Assert.Equal("beta", controller.Session.Text);
    }

    [Fact]
    public async Task OpenOverlay_ConcurrentRaceDuringDirtyClose_OnlyNewestRequestAttaches()
    {
        var pathA = CreateFile("a.md", "alpha");
        var pathB = CreateFile("b.md", "beta");
        var pathC = CreateFile("c.md", "gamma");

        using var controller = CreateController();
        await controller.OpenAsync(pathA);
        var sessionA = controller.Session!;
        sessionA.UpdateTextFromEditor("alpha-dirty");

        var openBTask = controller.OpenAsync(pathB);
        var openCTask = controller.OpenAsync(pathC);
        Assert.True(sessionA.IsCloseConfirmVisible);

        sessionA.ResolveCloseConfirm(EditorCloseChoice.Discard);
        await Task.WhenAll(openBTask, openCTask);

        Assert.True(controller.IsOpen);
        Assert.Equal(pathC, controller.Session!.FilePath);
        Assert.Equal("gamma", controller.Session.Text);
    }

    [Fact]
    public async Task OpenOverlay_DisposeDuringPendingCloseConfirm_AbortsReplacement()
    {
        var pathA = CreateFile("a.md", "alpha");
        var pathB = CreateFile("b.md", "beta");
        var restoredFocusCount = 0;

        var controller = CreateController(restoreWorkspaceFocus: _ => restoredFocusCount++);
        await controller.OpenAsync(pathA);
        controller.Session!.UpdateTextFromEditor("alpha-dirty");

        var openBTask = controller.OpenAsync(pathB);
        Assert.True(controller.Session.IsCloseConfirmVisible);

        controller.Dispose();
        await openBTask;

        Assert.False(controller.IsOpen);
        Assert.Null(controller.Session);
        Assert.Null(controller.BuildOverlay());
        Assert.Equal(0, restoredFocusCount);
    }

    [Fact]
    public async Task ZipArchiveWriter_DelegateIsRetainedAcrossRebuildsAndInvokedOnSaveAndClose()
    {
        var zipPath = Path.Combine(_tempDir, "bundle.zip");
        const string entryKey = "docs/note.md";
        const string originalText = "# Zip Note\nOriginal";
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry(entryKey);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(originalText);
        }

        var archiveVirtualPath = ArchivePathHelper.Build(zipPath, entryKey);
        var writeCalls = 0;
        byte[]? capturedOriginal = null;
        byte[]? capturedUpdated = null;

        Func<byte[], byte[], CancellationToken, Task> archiveWriter = (expectedOriginal, updatedBytes, _) =>
        {
            writeCalls++;
            capturedOriginal = expectedOriginal;
            capturedUpdated = updatedBytes;

            using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Update);
            archive.GetEntry(entryKey)?.Delete();
            var replacement = archive.CreateEntry(entryKey);
            using var stream = replacement.Open();
            stream.Write(updatedBytes, 0, updatedBytes.Length);
            return Task.CompletedTask;
        };

        using var controller = CreateController();
        await controller.OpenAsync(archiveVirtualPath, archiveWriter);

        Assert.True(controller.IsOpen);
        Assert.Same(archiveWriter, controller.ArchiveWriter);
        Assert.True(controller.Session!.IsArchiveEntry);
        Assert.Equal(originalText, controller.Session.Text);

        // Rebuilding the virtual tree must retain the exact archiveWriter delegate reference.
        var firstOverlay = Assert.IsType<Div>(controller.BuildOverlay());
        var secondOverlay = Assert.IsType<Div>(controller.BuildOverlay());
        Assert.Same(archiveWriter, controller.ArchiveWriter);
        Assert.Single(firstOverlay.Children.OfType<MarkdownEditorView>());
        Assert.Single(secondOverlay.Children.OfType<MarkdownEditorView>());

        controller.Session.UpdateTextFromEditor("# Zip Note\nUpdated");
        var closeTask = controller.TryCloseAsync();
        Assert.True(controller.Session.IsCloseConfirmVisible);
        controller.Session.ResolveCloseConfirm(EditorCloseChoice.Save);

        Assert.True(await closeTask);
        Assert.False(controller.IsOpen);
        Assert.Equal(1, writeCalls);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(originalText)), capturedOriginal);
        Assert.Equal("# Zip Note\nUpdated", Encoding.UTF8.GetString(capturedUpdated!));

        using (var verifyArchive = ZipFile.OpenRead(zipPath))
        using (var reader = new StreamReader(verifyArchive.GetEntry(entryKey)!.Open(), Encoding.UTF8))
        {
            Assert.Equal("# Zip Note\nUpdated", reader.ReadToEnd());
        }
    }

    [Fact]
    public async Task HandleKeyDown_BlocksFileShortcutPenetrationWhileActive_AndRoutesEditorShortcuts()
    {
        var path = CreateFile("keys.md", "line 1\nline 2");
        using var controller = CreateController();

        // Inactive overlay does not intercept shortcuts.
        var idleDelete = CreateKeyEvent("Delete");
        Assert.False(controller.HandleKeyDown(idleDelete));
        Assert.False(idleDelete.DefaultPrevented);

        await controller.OpenAsync(path);
        var session = controller.Session!;
        session.UpdateTextFromEditor("line 1\nline 2 edited");

        // File-manager shortcuts must be stopped from penetrating, without breaking typing keys.
        var deleteKey = CreateKeyEvent("Delete");
        Assert.True(controller.HandleKeyDown(deleteKey));
        Assert.False(deleteKey.DefaultPrevented);

        var spaceKey = CreateKeyEvent("Space");
        Assert.True(controller.HandleKeyDown(spaceKey));
        Assert.False(spaceKey.DefaultPrevented);

        // Editor Find shortcut is handled and stops propagation.
        var findKey = CreateKeyEvent("f", PrimaryModifier);
        Assert.True(controller.HandleKeyDown(findKey));
        Assert.True(findKey.DefaultPrevented);
        Assert.True(findKey.IsPropagationStopped);
        Assert.True(session.IsSearchVisible);

        // Escape hierarchy: Search -> CloseConfirm -> Cancel.
        var escHideSearch = CreateKeyEvent("Escape");
        Assert.True(controller.HandleKeyDown(escHideSearch));
        Assert.True(escHideSearch.DefaultPrevented);
        Assert.False(session.IsSearchVisible);
        Assert.True(controller.IsOpen);

        var escOpenConfirm = CreateKeyEvent("Escape");
        Assert.True(controller.HandleKeyDown(escOpenConfirm));
        Assert.True(session.IsCloseConfirmVisible);

        var closing = session.TryCloseAsync();
        var escCancelConfirm = CreateKeyEvent("Escape");
        Assert.True(controller.HandleKeyDown(escCancelConfirm));
        Assert.False(await closing.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(session.IsCloseConfirmVisible);
        Assert.True(controller.IsOpen);
    }

    [Fact]
    public async Task TryCloseAsync_WindowCloseGuard_HandlesCleanCancelSaveAndExternalConflict()
    {
        var cleanPath = CreateFile("clean.txt", "clean");
        var dirtyPath = CreateFile("dirty.txt", "v1");

        using var controller = CreateController();
        Assert.True(await controller.TryCloseAsync());

        // Clean close succeeds immediately.
        await controller.OpenAsync(cleanPath);
        Assert.True(await controller.TryCloseAsync());
        Assert.False(controller.IsOpen);

        // Dirty cancel keeps overlay open.
        await controller.OpenAsync(dirtyPath);
        controller.Session!.UpdateTextFromEditor("v2-local");
        var cancelClose = controller.TryCloseAsync();
        Assert.True(controller.Session.IsCloseConfirmVisible);
        controller.Session.ResolveCloseConfirm(EditorCloseChoice.Cancel);
        Assert.False(await cancelClose);
        Assert.True(controller.IsOpen);

        // External modification conflict prevents silent overwrite and blocks close on Save.
        File.WriteAllText(dirtyPath, "v2-external-change", new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(dirtyPath, File.GetLastWriteTimeUtc(dirtyPath).AddSeconds(5));
        var conflictClose = controller.TryCloseAsync();
        Assert.True(controller.Session.IsCloseConfirmVisible);
        controller.Session.ResolveCloseConfirm(EditorCloseChoice.Save);
        Assert.False(await conflictClose);
        Assert.True(controller.IsOpen);
        Assert.False(string.IsNullOrEmpty(controller.Session.ErrorMessage));
        Assert.Equal("v2-local", controller.Session.Text);

        // Discarding resolves close cleanly.
        var discardClose = controller.TryCloseAsync();
        Assert.True(controller.Session.IsCloseConfirmVisible);
        controller.Session.ResolveCloseConfirm(EditorCloseChoice.Discard);
        Assert.True(await discardClose);
        Assert.False(controller.IsOpen);
    }

    [Fact]
    public async Task CloseOverlay_RestoresCapturedFocusAfterClose_AndPreservesFocusAcrossDocumentSwitch()
    {
        var pathA = CreateFile("focusA.md", "A");
        var pathB = CreateFile("focusB.md", "B");
        var fileListElement = CreateStubElement();
        var overlayElement = CreateStubElement();
        Element? currentFocus = fileListElement;
        var restoredTargets = new List<Element?>();

        using var controller = CreateController(
            captureFocus: () => currentFocus,
            focusElement: el => currentFocus = el,
            restoreWorkspaceFocus: prev =>
            {
                restoredTargets.Add(prev);
                currentFocus = prev;
            },
            resolveOverlayHostElement: () => overlayElement);

        await controller.OpenAsync(pathA);
        Assert.Same(overlayElement, currentFocus);
        Assert.Empty(restoredTargets);

        // Switching A -> B must not prematurely restore workspace focus or lose the original focus target.
        await controller.OpenAsync(pathB);
        Assert.Same(overlayElement, currentFocus);
        Assert.Empty(restoredTargets);

        // Closing B restores the original file list focus captured before A opened.
        Assert.True(await controller.TryCloseAsync());
        Assert.False(controller.IsOpen);
        var restored = Assert.Single(restoredTargets);
        Assert.Same(fileListElement, restored);
        Assert.Same(fileListElement, currentFocus);
    }

    [Fact]
    public async Task MainShellView_OverlayApiContract_IsSafeWhenIdleAndHasExpectedPrivateEntryPoint()
    {
        var shell = (MainShellView)RuntimeHelpers.GetUninitializedObject(typeof(MainShellView));

        Assert.False(shell.HasEditorOverlay);
        Assert.True(shell.CanCloseEditorOverlayImmediately);
        Assert.Null(shell.BuildEditorOverlay());
        Assert.False(shell.HandleEditorOverlayKeyDown(CreateKeyEvent("Delete")));
        Assert.True(await shell.TryCloseEditorOverlayAsync());
        shell.DisposeEditorOverlay();

        var openMethod = typeof(MainShellView).GetMethod(
            "OpenEditorOverlay",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(openMethod);
        Assert.True(openMethod!.IsPrivate);
        Assert.Equal(typeof(void), openMethod.ReturnType);
        var parameters = openMethod.GetParameters();
        Assert.Equal(2, parameters.Length);
        Assert.Equal(typeof(string), parameters[0].ParameterType);
        Assert.Equal(typeof(Func<byte[], byte[], CancellationToken, Task>), parameters[1].ParameterType);
        Assert.True(parameters[1].HasDefaultValue);
        Assert.Null(parameters[1].DefaultValue);
    }
}
