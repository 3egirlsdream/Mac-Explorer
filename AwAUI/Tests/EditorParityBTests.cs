using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Markdown;
using Xunit;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;

namespace MacExplorer.AwAUI.Tests;

public sealed class EditorParityBTests : IDisposable
{
    private readonly string _tempDir;

    public EditorParityBTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"fkfinder-editor-parity-b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private string TempFile(string name) => Path.Combine(_tempDir, name);

    private static AwKeyModifiers PrimaryAwModifier =>
        OperatingSystem.IsMacOS() ? AwKeyModifiers.Meta : AwKeyModifiers.Control;

    [Fact]
    public async Task OpenAndSave_PreservesUtf8BomAndCrlfLineEndings()
    {
        var path = TempFile("bom-crlf.md");
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var original = "# Title\r\nLine 1\r\nLine 2";
        await File.WriteAllBytesAsync(path, [.. utf8Bom.GetPreamble(), .. utf8Bom.GetBytes(original)]);

        using var session = new EditorSession();
        Assert.True(await session.OpenAsync(path));
        Assert.True(session.HasDocument);
        Assert.True(session.IsMarkdown);
        Assert.Equal(EditorViewMode.Split, session.Mode);
        Assert.Equal("utf-8 BOM", session.EncodingName);
        Assert.Equal("CRLF", session.LineEndingLabel);
        Assert.False(session.IsDirty);
        Assert.Equal(3, session.LineCount);

        // LF-normalized callback with identical content must not falsely mark dirty.
        session.UpdateTextFromEditor("# Title\nLine 1\nLine 2");
        Assert.False(session.IsDirty);

        // Editing with LF-normalized input from editor control preserves CRLF on save.
        session.UpdateTextFromEditor("# Title\nLine 1 edited\nLine 2");
        Assert.True(session.IsDirty);
        Assert.Contains("\r\n", session.Text);

        Assert.True(await session.SaveAsync());
        Assert.False(session.IsDirty);

        var savedBytes = await File.ReadAllBytesAsync(path);
        Assert.True(savedBytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
        var decoded = utf8Bom.GetString(savedBytes, 3, savedBytes.Length - 3);
        Assert.Equal("# Title\r\nLine 1 edited\r\nLine 2", decoded);
    }

    [Fact]
    public async Task OpenAndSave_PreservesUtf16LeBomEncoding()
    {
        var path = TempFile("unicode.txt");
        var utf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        var original = "你好，世界\nSecond line";
        await File.WriteAllBytesAsync(path, [.. utf16Le.GetPreamble(), .. utf16Le.GetBytes(original)]);

        using var session = new EditorSession();
        Assert.True(await session.OpenAsync(path));
        Assert.False(session.IsMarkdown);
        Assert.Equal(EditorViewMode.Source, session.Mode);
        Assert.Equal("utf-16 BOM", session.EncodingName);

        session.UpdateTextFromEditor("你好，世界\nUpdated");
        Assert.True(await session.SaveAsync());

        var savedBytes = await File.ReadAllBytesAsync(path);
        Assert.True(savedBytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }));
        Assert.Equal("你好，世界\nUpdated", utf16Le.GetString(savedBytes, 2, savedBytes.Length - 2));
    }

    [Fact]
    public async Task FailedRead_NeverBecomesEditableOrOverwritesDisk()
    {
        // 1. Missing file
        var missingPath = TempFile("does-not-exist.md");
        using (var missingSession = new EditorSession())
        {
            Assert.False(await missingSession.OpenAsync(missingPath));
            Assert.False(missingSession.HasDocument);
            Assert.True(missingSession.IsReadOnly);
            Assert.False(missingSession.CanSave);
            Assert.False(missingSession.CanSaveAs);
            Assert.False(string.IsNullOrEmpty(missingSession.ErrorMessage));

            missingSession.UpdateTextFromEditor("should be ignored");
            Assert.Equal(string.Empty, missingSession.Text);
            Assert.False(missingSession.ApplyFormat("Bold"));
            Assert.False(await missingSession.SaveAsync());
            Assert.False(File.Exists(missingPath));
        }

        // 2. Binary file containing NUL bytes
        var binaryPath = TempFile("binary.txt");
        var binaryPayload = new byte[] { 0x48, 0x65, 0x00, 0x6C, 0x6F };
        await File.WriteAllBytesAsync(binaryPath, binaryPayload);
        using (var binSession = new EditorSession())
        {
            Assert.False(await binSession.OpenAsync(binaryPath));
            Assert.False(binSession.HasDocument);
            Assert.True(binSession.IsReadOnly);
            Assert.False(await binSession.SaveAsync());
            Assert.Equal(binaryPayload, await File.ReadAllBytesAsync(binaryPath));
        }

        // 3. Invalid UTF-8 byte sequence
        var badUtf8Path = TempFile("bad-utf8.txt");
        var badBytes = new byte[] { 0xFF, 0xFE, 0x00 }; // invalid UTF-16 odd byte count
        await File.WriteAllBytesAsync(badUtf8Path, badBytes);
        using (var badSession = new EditorSession())
        {
            Assert.False(await badSession.OpenAsync(badUtf8Path));
            Assert.False(badSession.HasDocument);
            Assert.False(await badSession.SaveAsync());
            Assert.Equal(badBytes, await File.ReadAllBytesAsync(badUtf8Path));
        }
    }

    [Fact]
    public async Task ExternalModificationConflict_BlocksOverwriteAndAllowsSaveAsRecovery()
    {
        var originalPath = TempFile("notes.md");
        var copyPath = TempFile("notes-copy.md");
        await File.WriteAllTextAsync(originalPath, "v1");

        string? nextPickPath = copyPath;
        using var session = new EditorSession(
            savePathPicker: (_, _) => Task.FromResult<string?>(nextPickPath));

        Assert.True(await session.OpenAsync(originalPath));
        session.UpdateTextFromEditor("v2-from-editor");
        Assert.True(session.IsDirty);

        // External edit happens before save
        await File.WriteAllTextAsync(originalPath, "v2-from-external");

        Assert.False(await session.SaveAsync(saveAs: false));
        Assert.True(session.HasExternalConflict);
        Assert.False(string.IsNullOrEmpty(session.ErrorMessage));
        Assert.True(session.IsDirty);
        Assert.Equal("v2-from-external", await File.ReadAllTextAsync(originalPath));

        // Cancelling Save As leaves state intact with no error
        nextPickPath = null;
        Assert.False(await session.SaveAsync(saveAs: true));
        Assert.Null(session.ErrorMessage);
        Assert.True(session.IsDirty);

        // Choosing a valid Save As copy path recovers edits cleanly
        nextPickPath = copyPath;
        Assert.True(await session.SaveAsync(saveAs: true));
        Assert.False(session.HasExternalConflict);
        Assert.False(session.IsDirty);
        Assert.Equal(Path.GetFullPath(copyPath), session.FilePath);
        Assert.Equal("notes-copy.md", session.Title);
        Assert.Equal("v2-from-editor", await File.ReadAllTextAsync(copyPath));
        Assert.Equal("v2-from-external", await File.ReadAllTextAsync(originalPath));
    }

    [Fact]
    public async Task SaveAs_RejectsDifferentExtensionWithoutOverwriting()
    {
        var mdPath = TempFile("doc.md");
        var txtPath = TempFile("doc.txt");
        await File.WriteAllTextAsync(mdPath, "# Hello");

        using var session = new EditorSession(
            savePathPicker: (_, _) => Task.FromResult<string?>(txtPath));

        Assert.True(await session.OpenAsync(mdPath));
        session.UpdateTextFromEditor("# Hello changed");

        Assert.False(await session.SaveAsync(saveAs: true));
        Assert.False(string.IsNullOrEmpty(session.ErrorMessage));
        Assert.False(File.Exists(txtPath));
        Assert.True(session.IsDirty);
    }

    [Fact]
    public async Task UnsavedCloseGuard_SupportsCancelDiscardSaveAndSaveFailureAbort()
    {
        var path = TempFile("guard.md");
        await File.WriteAllTextAsync(path, "initial");

        // 1. Clean close completes immediately without prompt
        using (var clean = new EditorSession())
        {
            var closedRaised = false;
            clean.RequestClose += (_, _) => closedRaised = true;
            Assert.True(await clean.OpenAsync(path));
            Assert.True(clean.CanCloseImmediately);
            Assert.True(await clean.TryCloseAsync());
            Assert.True(closedRaised);
            Assert.True(clean.IsDisposed);
        }

        // 2. Dirty + Cancel keeps editor open; Dirty + Discard closes without saving
        using (var discardSession = new EditorSession())
        {
            Assert.True(await discardSession.OpenAsync(path));
            discardSession.UpdateTextFromEditor("unsaved-draft");
            Assert.False(discardSession.CanCloseImmediately);

            var cancelCloseTask = discardSession.TryCloseAsync();
            var coalescedTask = discardSession.TryCloseAsync();
            Assert.Same(cancelCloseTask, coalescedTask);
            Assert.True(discardSession.IsCloseConfirmVisible);
            Assert.True(discardSession.IsReadOnly);

            discardSession.ResolveCloseConfirm(EditorCloseChoice.Cancel);
            Assert.False(await cancelCloseTask);
            Assert.False(discardSession.IsCloseConfirmVisible);
            Assert.False(discardSession.IsDisposed);
            Assert.Equal("unsaved-draft", discardSession.Text);

            var discardTask = discardSession.TryCloseAsync();
            Assert.True(discardSession.IsCloseConfirmVisible);
            discardSession.ResolveCloseConfirm(EditorCloseChoice.Discard);
            Assert.True(await discardTask);
            Assert.True(discardSession.IsDisposed);
            Assert.Equal("initial", await File.ReadAllTextAsync(path));
        }

        // 3. Dirty + Save writes changes then closes
        using (var saveSession = new EditorSession())
        {
            Assert.True(await saveSession.OpenAsync(path));
            saveSession.UpdateTextFromEditor("saved-on-close");
            var closeTask = saveSession.TryCloseAsync();
            Assert.True(saveSession.IsCloseConfirmVisible);
            saveSession.ResolveCloseConfirm(EditorCloseChoice.Save);
            Assert.True(await closeTask);
            Assert.True(saveSession.IsDisposed);
            Assert.Equal("saved-on-close", await File.ReadAllTextAsync(path));
        }

        // 4. Dirty + Save aborts close if save fails due to external conflict
        using (var conflictCloseSession = new EditorSession())
        {
            Assert.True(await conflictCloseSession.OpenAsync(path));
            conflictCloseSession.UpdateTextFromEditor("local-unsaved");
            await File.WriteAllTextAsync(path, "external-edit");

            var closeTask = conflictCloseSession.TryCloseAsync();
            Assert.True(conflictCloseSession.IsCloseConfirmVisible);
            conflictCloseSession.ResolveCloseConfirm(EditorCloseChoice.Save);
            Assert.False(await closeTask);
            Assert.False(conflictCloseSession.IsDisposed);
            Assert.True(conflictCloseSession.HasExternalConflict);
            Assert.Equal("local-unsaved", conflictCloseSession.Text);
            Assert.Equal("external-edit", await File.ReadAllTextAsync(path));
        }
    }

    [Fact]
    public async Task FindPreviousNextMatchCaseAndReplaceAll_BehaveIdenticallyToAvaloniaEditor()
    {
        var path = TempFile("search.txt");
        await File.WriteAllTextAsync(path, "Alpha beta\nalpha gamma\nALPHA delta");

        using var session = new EditorSession();
        Assert.True(await session.OpenAsync(path));

        session.ShowSearch();
        Assert.True(session.IsSearchVisible);

        // Empty query shows prompt message
        session.FindQuery = "";
        Assert.False(session.Find(backwards: false));
        Assert.False(string.IsNullOrEmpty(session.SearchMessage));

        // Case-insensitive forward wrap-around: 3 matches
        session.FindQuery = "alpha";
        session.MatchCase = false;
        Assert.True(session.Find(backwards: false));
        Assert.Equal(0, session.SelectionStart);
        Assert.Equal(5, session.SelectionLength);
        Assert.Equal(1, session.CaretLine);

        Assert.True(session.Find(backwards: false));
        Assert.Equal(11, session.SelectionStart);
        Assert.Equal(2, session.CaretLine);

        Assert.True(session.Find(backwards: false));
        Assert.Equal(23, session.SelectionStart);
        Assert.Equal(3, session.CaretLine);

        // Wrap around to start
        Assert.True(session.Find(backwards: false));
        Assert.Equal(0, session.SelectionStart);

        // Backward wrap-around jumps to last match
        Assert.True(session.Find(backwards: true));
        Assert.Equal(23, session.SelectionStart);
        Assert.Equal(3, session.CaretLine);

        // Case-sensitive matches only lowercase "alpha"
        session.MatchCase = true;
        session.SetSelection(0, 0);
        Assert.True(session.Find(backwards: false));
        Assert.Equal(11, session.SelectionStart);
        Assert.True(session.Find(backwards: false));
        Assert.Equal(11, session.SelectionStart); // wraps back to only match

        // ReplaceCurrent replaces selected match
        session.ReplaceQuery = "omega";
        session.ReplaceCurrent();
        Assert.Equal("Alpha beta\nomega gamma\nALPHA delta", session.Text);

        // ReplaceAll case-insensitive replaces remaining two occurrences in one undoable edit
        session.MatchCase = false;
        session.FindQuery = "alpha";
        session.ReplaceQuery = "X";
        Assert.Equal(2, session.ReplaceAll());
        Assert.Equal("X beta\nomega gamma\nX delta", session.Text);

        // Single Undo restores pre-ReplaceAll state
        Assert.True(session.Undo());
        Assert.Equal("Alpha beta\nomega gamma\nALPHA delta", session.Text);
    }

    [Fact]
    public async Task MarkdownToolbarFormattingAndUndoRedo_MatchMarkdownEditingSemantics()
    {
        var path = TempFile("format.md");
        await File.WriteAllTextAsync(path, "hello world");

        using var session = new EditorSession();
        Assert.True(await session.OpenAsync(path));

        // Preview mode automatically switches back to Split when formatting
        session.SetMode(EditorViewMode.Preview);
        session.SetSelection(0, 5);
        Assert.True(session.ApplyFormat("Bold"));
        Assert.Equal(EditorViewMode.Split, session.Mode);
        Assert.Equal("**hello** world", session.Text);
        Assert.Equal("hello", session.SelectedText);

        // Undo brings back clean state
        Assert.True(session.Undo());
        Assert.Equal("hello world", session.Text);
        Assert.False(session.IsDirty);

        // Redo re-applies bold
        Assert.True(session.Redo());
        Assert.Equal("**hello** world", session.Text);
        Assert.True(session.IsDirty);

        // Link URL auto-detection
        session.UpdateTextFromEditor("https://example.com/a (b)");
        session.SetSelection(0, session.Text.Length);
        Assert.True(session.ApplyFormat("Link"));
        Assert.Equal("[链接文字](https://example.com/a%20%28b%29)", session.Text);
        Assert.Equal("链接文字", session.SelectedText);

        // Image path auto-detection
        session.UpdateTextFromEditor("docs/hero.png");
        session.SetSelection(0, session.Text.Length);
        Assert.True(session.ApplyFormat("Image"));
        Assert.Equal("![图片说明](docs/hero.png)", session.Text);

        // Inline code with embedded backticks uses double backtick + padding
        session.UpdateTextFromEditor("`x`");
        session.SetSelection(0, 3);
        Assert.True(session.ApplyFormat("Code"));
        Assert.Equal("`` `x` ``", session.Text);

        // Multi-line numbered prefix with existing prefixes stripped and CRLF trailing newline preserved
        session.UpdateTextFromEditor("  - first\n  > second\n");
        session.SetSelection(0, session.Text.Length);
        Assert.True(session.ApplyFormat("Numbered"));
        Assert.Equal("  1. first\n  2. second\n", session.Text);

        // Heading H2 replaces existing prefix
        session.SetSelection(0, 10);
        Assert.True(session.ApplyFormat("H2"));
        Assert.StartsWith("  ## first\n", session.Text);

        // CodeBlock fence expands beyond embedded triple backticks
        session.UpdateTextFromEditor("```js\n1\n```");
        session.SetSelection(0, session.Text.Length);
        Assert.True(session.ApplyFormat("CodeBlock"));
        Assert.StartsWith("````\n```js\n1\n```\n````", session.Text);

        // Table from TSV selection
        session.UpdateTextFromEditor("Name\tValue\nA\t1|2");
        session.SetSelection(0, session.Text.Length);
        Assert.True(session.ApplyFormat("Table"));
        Assert.Equal("| Name | Value |\n| --- | --- |\n| A | 1\\|2 |", session.Text);
    }

    [Fact]
    public async Task ShortcutsAndEscapeCascade_HonorShortcutServiceAndRecordingGuard()
    {
        var path = TempFile("keys.md");
        await File.WriteAllTextAsync(path, "hello");

        var shortcuts = new FakeShortcutService();
        using var session = new EditorSession(shortcuts: shortcuts);
        Assert.True(await session.OpenAsync(path));

        // Recording mode suppresses all shortcuts
        shortcuts.IsRecording = true;
        Assert.False(session.HandleKey("f", PrimaryAwModifier, inEditor: true));
        Assert.False(session.IsSearchVisible);
        shortcuts.IsRecording = false;

        // Cmd/Ctrl+B formats bold inside editor
        session.SetSelection(0, 5);
        Assert.True(session.HandleKey("b", PrimaryAwModifier, inEditor: true));
        Assert.Equal("**hello**", session.Text);

        // Cmd/Ctrl+F opens search; Cmd/Ctrl+G navigates next; Escape closes search first
        Assert.True(session.HandleKey("f", PrimaryAwModifier, inEditor: true));
        Assert.True(session.IsSearchVisible);
        session.FindQuery = "hello";
        Assert.True(session.HandleKey("g", PrimaryAwModifier, inEditor: true));
        Assert.Equal(2, session.SelectionStart);

        // Heading menu closes before search on Escape
        session.IsHeadingMenuOpen = true;
        Assert.True(session.HandleKey("Escape", AwKeyModifiers.None, inEditor: false));
        Assert.False(session.IsHeadingMenuOpen);
        Assert.True(session.IsSearchVisible);

        // Next Escape closes search bar
        Assert.True(session.HandleKey("Escape", AwKeyModifiers.None, inEditor: false));
        Assert.False(session.IsSearchVisible);

        // Cmd/Ctrl+S saves to disk
        Assert.True(session.HandleKey("s", PrimaryAwModifier, inEditor: true));
        // Wait briefly for fire-and-forget SaveAsync triggered by shortcut
        for (var i = 0; i < 40 && (session.IsSaving || session.IsDirty); i++)
            await Task.Delay(25);
        Assert.False(session.IsDirty);
        Assert.Equal("**hello**", await File.ReadAllTextAsync(path));

        // Dirty Escape opens close confirmation, second Escape cancels confirmation
        session.UpdateTextFromEditor("**hello**!");
        Assert.True(session.HandleKey("Escape", AwKeyModifiers.None, inEditor: false));
        for (var i = 0; i < 20 && !session.IsCloseConfirmVisible; i++)
            await Task.Delay(10);
        Assert.True(session.IsCloseConfirmVisible);

        Assert.True(session.HandleKey("Escape", AwKeyModifiers.None, inEditor: false));
        for (var i = 0; i < 20 && session.IsCloseConfirmVisible; i++)
            await Task.Delay(10);
        Assert.False(session.IsCloseConfirmVisible);
        Assert.False(session.IsDisposed);
    }

    [Fact]
    public async Task ViewPreservesOriginalConstructor_CloseGuardAndHostRetainedSession()
    {
        var path = TempFile("view.md");
        await File.WriteAllTextAsync(path, "# View Test");

        var closed = false;
        var view = new MarkdownEditorView(path, () => closed = true);
        Assert.True(await view.OpenAsync(path));
        Assert.False(view.HasUnsavedChanges);
        Assert.True(view.CanCloseImmediately);
        Assert.True(await view.TryCloseAsync());
        Assert.True(closed);

        // Host-retained session preserves unsaved edits & search state across recreated views
        using var retained = new EditorSession();
        Assert.True(await retained.OpenAsync(path));
        retained.UpdateTextFromEditor("# View Test\nDraft");
        retained.ShowSearch();
        retained.FindQuery = "Draft";

        var viewA = new MarkdownEditorView(path, () => { }, writeArchive: null, session: retained);
        var viewB = new MarkdownEditorView(path, () => { }, writeArchive: null, session: retained);
        Assert.Same(retained, viewA.Session);
        Assert.Same(retained, viewB.Session);
        Assert.False(viewA.DisposeSessionOnUnmount);
        Assert.True(viewB.HasUnsavedChanges);
        Assert.Equal("Draft", viewB.Session.FindQuery);
        Assert.Equal("# View Test\nDraft", viewB.Session.Text);
    }

    [Fact]
    public void DecodeDisplayPath_DecodesValidUtf8AndFallsBackOnInvalidPercent()
    {
        Assert.Equal("/tmp/中文 文档.md", EditorSession.DecodeDisplayPath("/tmp/%E4%B8%AD%E6%96%87%20%E6%96%87%E6%A1%A3.md"));
        Assert.Equal("/tmp/100%raw.md", EditorSession.DecodeDisplayPath("/tmp/100%raw.md"));
        Assert.Equal("/tmp/%FF%FE.md", EditorSession.DecodeDisplayPath("/tmp/%FF%FE.md"));
    }

    [Fact]
    public async Task ArchiveEntry_OpensAndWritesBackViaZipMutationService()
    {
        if (!OperatingSystem.IsMacOS()) return;

        var zipPath = TempFile("bundle.zip");
        const string entryKey = "docs/readme.md";
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry(entryKey);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            writer.Write("# Inside Zip\r\nLine 1");
        }

        var archiveUri = ArchivePathHelper.Build(zipPath, entryKey);
        var writeCount = 0;
        Task WriteArchive(byte[] expectedHash, byte[] bytes, CancellationToken ct)
        {
            writeCount++;
            return ZipMutationService.ReplaceTextAsync(zipPath, entryKey, expectedHash, bytes, MarkdownDocument.MaxReadBytes, ct, null);
        }

        using var session = new EditorSession();
        bool opened;
        try
        {
            opened = await session.OpenAsync(archiveUri, WriteArchive);
        }
        catch (DllNotFoundException)
        {
            return;
        }

        if (!opened && session.ErrorMessage?.Contains("libzip", StringComparison.OrdinalIgnoreCase) == true)
            return;

        Assert.True(opened, session.ErrorMessage);
        Assert.True(session.IsArchiveEntry);
        Assert.True(session.IsMarkdown);
        Assert.Equal("readme.md", session.Title);
        Assert.Equal("bundle.zip / docs/readme.md", session.DisplayPath);
        Assert.Equal("utf-8 BOM", session.EncodingName);

        session.UpdateTextFromEditor("# Inside Zip\nUpdated in zip");
        Assert.True(await session.SaveAsync());
        Assert.Equal(1, writeCount);
        Assert.False(session.IsDirty);

        // Verify updated bytes persisted back into the ZIP archive with UTF-8 BOM + CRLF preserved
        using var verifyZip = ZipFile.OpenRead(zipPath);
        var updatedEntry = verifyZip.GetEntry(entryKey);
        Assert.NotNull(updatedEntry);
        using var ms = new MemoryStream();
        await updatedEntry!.Open().CopyToAsync(ms);
        var actualBytes = ms.ToArray();
        Assert.True(actualBytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
        Assert.Equal("# Inside Zip\r\nUpdated in zip", Encoding.UTF8.GetString(actualBytes, 3, actualBytes.Length - 3));
    }

    private sealed class FakeShortcutService : IShortcutService
    {
        private readonly Dictionary<string, ShortcutBinding[]> _bindings = new(StringComparer.Ordinal);

        public FakeShortcutService()
        {
            var cmd = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            const KeyModifiers shift = KeyModifiers.Shift;
            Add(ShortcutIds.EditorSave, Key.S, cmd);
            Add(ShortcutIds.EditorSaveAs, Key.S, cmd | shift);
            Add(ShortcutIds.EditorClose, Key.W, cmd);
            Add(ShortcutIds.EditorFind, Key.F, cmd);
            Add(ShortcutIds.EditorFindNext, Key.G, cmd);
            Add(ShortcutIds.EditorFindPrevious, Key.G, cmd | shift);
            Add(ShortcutIds.EditorBold, Key.B, cmd);
            Add(ShortcutIds.EditorItalic, Key.I, cmd);
            Add(ShortcutIds.EditorLink, Key.K, cmd);
            Definitions = _bindings
                .Select(kv => new ShortcutDefinition(kv.Key, kv.Key, "Editor", ShortcutScope.Editor, kv.Value))
                .ToArray();
        }

        private void Add(string id, Key key, KeyModifiers mods) => _bindings[id] = [new ShortcutBinding(key, mods)];

        public event Action? Changed { add { } remove { } }
        public event Action? RecordingChanged { add { } remove { } }
        public IReadOnlyList<ShortcutDefinition> Definitions { get; }
        public bool HintsEnabled { get; set; } = true;
        public bool IsRecording { get; set; }
        public IReadOnlyList<ShortcutBinding> GetBindings(string id) => _bindings.TryGetValue(id, out var b) ? b : [];
        public string GetDisplay(string id) => GetBindings(id).FirstOrDefault()?.Display ?? string.Empty;
        public bool Matches(string id, KeyEventArgs e) => !IsRecording && GetBindings(id).Any(b => b.Matches(e));
        public bool TrySet(string id, ShortcutBinding binding, out string? error) { _bindings[id] = [binding]; error = null; return true; }
        public bool TrySet(string id, ShortcutBinding binding, out string? error, out ShortcutDefinition? conflict) { conflict = null; return TrySet(id, binding, out error); }
        public bool TrySetReplacingConflict(string id, ShortcutBinding binding, out string? error) => TrySet(id, binding, out error);
        public bool TryClear(string id, out string? error) { _bindings[id] = []; error = null; return true; }
        public bool TryReset(string id, out string? error) { error = null; return true; }
        public void ResetAll() { }
        public IDisposable BeginRecording(Action<Key, KeyModifiers> capture) => new DummyDisposable();
        public bool Capture(Key key, KeyModifiers modifiers) => false;

        private sealed class DummyDisposable : IDisposable { public void Dispose() { } }
    }
}
