using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Views;
using Xunit;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;

namespace MacExplorer.AwAUI.Tests;

public sealed class EditorSelectionTests : IDisposable
{
    private readonly string _tempDir;

    public EditorSelectionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"fkfinder-editor-selection-{Guid.NewGuid():N}");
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
    public async Task LineColumnAndOffsetConversion_HandlesLfCrlfCrTrailingNewlineAndClamping()
    {
        // Empty text
        Assert.Equal((1, 1), EditorSession.OffsetToLineColumn(string.Empty, 0));
        Assert.Equal(0, EditorSession.LineColumnToOffset(string.Empty, 3, 5));

        // CRLF text: "abc\r\ndef\r\n"
        const string crlf = "abc\r\ndef\r\n";
        Assert.Equal((1, 1), EditorSession.OffsetToLineColumn(crlf, 0));
        Assert.Equal((1, 4), EditorSession.OffsetToLineColumn(crlf, 3));
        Assert.Equal((1, 4), EditorSession.OffsetToLineColumn(crlf, 4)); // inside \r\n snaps to line 1 end
        Assert.Equal((2, 1), EditorSession.OffsetToLineColumn(crlf, 5));
        Assert.Equal((2, 4), EditorSession.OffsetToLineColumn(crlf, 8));
        Assert.Equal((3, 1), EditorSession.OffsetToLineColumn(crlf, 10));

        Assert.Equal(0, EditorSession.LineColumnToOffset(crlf, 1, 1));
        Assert.Equal(3, EditorSession.LineColumnToOffset(crlf, 1, 4));
        Assert.Equal(3, EditorSession.LineColumnToOffset(crlf, 1, 99)); // clamped before \r\n
        Assert.Equal(5, EditorSession.LineColumnToOffset(crlf, 2, 1));
        Assert.Equal(8, EditorSession.LineColumnToOffset(crlf, 2, 4));
        Assert.Equal(10, EditorSession.LineColumnToOffset(crlf, 3, 1));
        Assert.Equal(10, EditorSession.LineColumnToOffset(crlf, 99, 1)); // past last line clamps to end

        // Lone CR text: "ab\rcd"
        const string cr = "ab\rcd";
        Assert.Equal((1, 3), EditorSession.OffsetToLineColumn(cr, 2));
        Assert.Equal((2, 1), EditorSession.OffsetToLineColumn(cr, 3));
        Assert.Equal(3, EditorSession.LineColumnToOffset(cr, 2, 1));

        // Session caret line/col on CRLF file
        var path = TempFile("crlf-caret.md");
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("first\r\nsecond\r\nthird"));

        using var session = new EditorSession();
        Assert.True(await session.OpenAsync(path));
        Assert.Equal(3, session.LineCount);
        Assert.Equal("CRLF", session.LineEndingLabel);

        // Selecting "second" via 1-based line/column
        Assert.True(session.UpdateSelectionFromEditor(2, 1, 2, 7));
        Assert.Equal(7, session.SelectionStart);
        Assert.Equal(6, session.SelectionLength);
        Assert.Equal("second", session.SelectedText);
        Assert.Equal(2, session.CaretLine);
        Assert.Equal(7, session.CaretColumn);
        Assert.Equal((2, 1, 2, 7), session.GetSelectionLineColumns());

        // Mid-CRLF offset does not inflate column past line end
        session.SetSelection(6, 0); // between \r (5) and \n (6)
        Assert.Equal(1, session.CaretLine);
        Assert.Equal(6, session.CaretColumn);
    }

    [Fact]
    public async Task UpdateSelectionFromEditor_SupportsReversedSelectionAndAvoidsDuplicateNotifications()
    {
        var path = TempFile("reversed.md");
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("line1\r\nline2\r\nline3"));

        using var session = new EditorSession();
        Assert.True(await session.OpenAsync(path));

        var initialSelectionVersion = session.SelectionSyncVersion;
        var initialEditorVersion = session.EditorSyncVersion;
        var stateChanges = 0;
        session.StateChanged += () => stateChanges++;

        // Reversed drag from line 2 col 6 back to line 1 col 3
        Assert.True(session.UpdateSelectionFromEditor(2, 6, 1, 3));
        Assert.Equal(2, session.SelectionStart);
        Assert.Equal(10, session.SelectionLength);
        Assert.Equal("ne1\r\nline2", session.SelectedText);
        Assert.Equal(2, session.CaretOffset);
        Assert.Equal(1, session.CaretLine);
        Assert.Equal(3, session.CaretColumn);
        Assert.Equal(initialSelectionVersion, session.SelectionSyncVersion);
        Assert.Equal(initialEditorVersion, session.EditorSyncVersion);
        Assert.Equal(1, stateChanges);

        // Identical selection update is a no-op (no extra redraw/feedback)
        Assert.False(session.UpdateSelectionFromEditor(2, 6, 1, 3));
        Assert.Equal(1, stateChanges);
    }

    [Fact]
    public async Task SelectInEditorThenBold_WrapsSelectedTextOnCrlfAndSyncsSelectionWithoutFeedbackLoop()
    {
        var path = TempFile("bold-crlf.md");
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("Header\r\nhello world\r\nFooter"));

        using var session = new EditorSession();
        Assert.True(await session.OpenAsync(path));

        var bridge = new CodeEditorSelectionBridge(session);
        var props1 = bridge.GetEditorProps();
        var editor1 = new FakeCodeEditorTarget(bridge, props1.SyncVersion, echoSelectionChangedOnSet: true);
        bridge.HandleReady(editor1, editor1, props1.SyncVersion);

        Assert.Single(editor1.SetSelectionCalls);
        Assert.Equal((1, 1, 1, 1), editor1.SetSelectionCalls[0]);

        // User selects "world" on line 2 (columns 7..12) inside CodeEditor
        editor1.SimulateUserSelection(2, 7, 2, 12);
        Assert.Equal("world", session.SelectedText);
        Assert.Equal(2, session.CaretLine);
        Assert.Equal(12, session.CaretColumn);

        // Trigger Bold (like clicking toolbar button or Cmd+B)
        bridge.SyncSelectionFromEditor();
        Assert.True(session.ApplyFormat("Bold"));
        Assert.Equal("Header\r\nhello **world**\r\nFooter", session.Text);
        Assert.Equal("world", session.SelectedText);
        Assert.Equal((2, 9, 2, 14), session.GetSelectionLineColumns());

        // Pending selection must NOT touch old editor1 while sync version changed
        Assert.False(bridge.ApplyPendingSelection());
        Assert.Single(editor1.SetSelectionCalls);

        // Remount CodeEditor for the new EditorSyncVersion
        var props2 = bridge.GetEditorProps();
        Assert.NotEqual(props1.Key, props2.Key);
        Assert.Equal(session.Text, props2.Text);

        var editor2 = new FakeCodeEditorTarget(bridge, props2.SyncVersion, echoSelectionChangedOnSet: true);
        // Simulate noisy pre-OnReady default (1,1) event from newly mounted CodeEditor
        bridge.HandleCursorSelectionChanged(1, 1, 1, 1, props2.SyncVersion);
        Assert.Equal("world", session.SelectedText);

        // OnReady pushes bolded inner selection and reveals it without feedback loop
        var stateNotifications = 0;
        session.StateChanged += () => stateNotifications++;
        bridge.HandleReady(editor2, editor2, props2.SyncVersion);

        Assert.Single(editor2.SetSelectionCalls);
        Assert.Equal((2, 9, 2, 14), editor2.SetSelectionCalls[0]);
        Assert.Single(editor2.RevealCalls);
        Assert.Equal((2, 9, 2, 14), editor2.RevealCalls[0]);
        Assert.Equal("world", session.SelectedText);
        Assert.Equal(0, stateNotifications);
    }

    [Fact]
    public async Task FindPreviousAndNext_HandlesConsecutiveAdjacentAndOverlappingWordsAndSelectsInPlace()
    {
        var path = TempFile("adjacent.txt");
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("foofoo\r\naaa\r\nababa"));

        using var session = new EditorSession();
        Assert.True(await session.OpenAsync(path));

        var bridge = new CodeEditorSelectionBridge(session);
        var props = bridge.GetEditorProps();
        var editor = new FakeCodeEditorTarget(bridge, props.SyncVersion, echoSelectionChangedOnSet: true);
        bridge.HandleReady(editor, editor, props.SyncVersion);

        // 1. Consecutive adjacent "foofoo"
        session.FindQuery = "foo";
        Assert.True(session.Find(backwards: false));
        Assert.Equal(0, session.SelectionStart);
        Assert.Equal(3, session.SelectionLength);
        Assert.True(bridge.ApplyPendingSelection());
        Assert.Equal((1, 1, 1, 4), editor.CurrentSelection);

        Assert.True(session.Find(backwards: false));
        Assert.Equal(3, session.SelectionStart);
        Assert.True(bridge.ApplyPendingSelection());
        Assert.Equal((1, 4, 1, 7), editor.CurrentSelection);

        // Find previous from second adjacent "foo" returns first "foo" at index 0
        Assert.True(session.Find(backwards: true));
        Assert.Equal(0, session.SelectionStart);
        Assert.True(bridge.ApplyPendingSelection());
        Assert.Equal((1, 1, 1, 4), editor.CurrentSelection);

        // Find previous wraps back to second adjacent "foo"
        Assert.True(session.Find(backwards: true));
        Assert.Equal(3, session.SelectionStart);
        Assert.True(bridge.ApplyPendingSelection());
        Assert.Equal((1, 4, 1, 7), editor.CurrentSelection);

        // 2. Overlapping consecutive "aaa" with query "aa"
        session.FindQuery = "aa";
        session.SetSelection(0, 0);
        Assert.True(session.Find(backwards: true)); // wraps to last "aa" at index 9 ("aaa" starts at 8)
        Assert.Equal(9, session.SelectionStart);
        Assert.True(session.Find(backwards: true)); // must step to earlier overlapping "aa" at index 8, not get stuck!
        Assert.Equal(8, session.SelectionStart);
        Assert.True(bridge.ApplyPendingSelection());
        Assert.Equal((2, 1, 2, 3), editor.CurrentSelection);

        // 3. Overlapping "ababa" with query "aba" (starts at 13, matches at 13 and 15)
        session.FindQuery = "aba";
        session.SetSelection(15, 3);
        Assert.True(session.Find(backwards: true));
        Assert.Equal(13, session.SelectionStart);
        Assert.True(bridge.ApplyPendingSelection());
        Assert.Equal((3, 1, 3, 4), editor.CurrentSelection);

        // Find NEVER changed EditorSyncVersion or rebuilt CodeEditor Key
        Assert.Equal(props.Key, bridge.GetEditorProps().Key);
        Assert.Equal(props.Text, bridge.GetEditorProps().Text);
    }

    [Fact]
    public async Task SelectionReplace_ReplacesEditorSelectedMatchOnCrlfAndSelectsNextMatch()
    {
        var path = TempFile("replace-crlf.md");
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("foo bar\r\nfoo baz"));

        using var session = new EditorSession();
        Assert.True(await session.OpenAsync(path));

        var bridge = new CodeEditorSelectionBridge(session);
        var props1 = bridge.GetEditorProps();
        var editor1 = new FakeCodeEditorTarget(bridge, props1.SyncVersion, echoSelectionChangedOnSet: true);
        bridge.HandleReady(editor1, editor1, props1.SyncVersion);

        // User selects first "foo" directly in CodeEditor without clicking Find first
        editor1.SimulateUserSelection(1, 1, 1, 4);
        Assert.Equal("foo", session.SelectedText);

        session.FindQuery = "foo";
        session.ReplaceQuery = "one\ntwo";
        bridge.SyncSelectionFromEditor();
        Assert.True(session.ReplaceCurrent());

        // Replacement preserves CRLF and advances selection to the second "foo" (now on line 3)
        Assert.Equal("one\r\ntwo bar\r\nfoo baz", session.Text);
        Assert.Equal("foo", session.SelectedText);
        Assert.Equal((3, 1, 3, 4), session.GetSelectionLineColumns());

        // Remounted CodeEditor selects and reveals the next match on line 3
        var props2 = bridge.GetEditorProps();
        var editor2 = new FakeCodeEditorTarget(bridge, props2.SyncVersion, echoSelectionChangedOnSet: true);
        bridge.HandleReady(editor2, editor2, props2.SyncVersion);
        Assert.Equal((3, 1, 3, 4), editor2.CurrentSelection);
        Assert.Equal((3, 1, 3, 4), editor2.RevealCalls[^1]);

        // Replace last remaining match leaves caret immediately after replacement
        session.ReplaceQuery = "done";
        Assert.False(session.ReplaceCurrent());
        Assert.Equal("one\r\ntwo bar\r\ndone baz", session.Text);
        Assert.Equal(0, session.SelectionLength);
        Assert.Equal((3, 5, 3, 5), session.GetSelectionLineColumns());
    }

    [Fact]
    public async Task LiveTypingScrollingAndDetachedRemount_PreserveCursorAndNeverRebuildOnScrollOrSelection()
    {
        var path = TempFile("live-typing.md");
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("aa\r\nsecond"));

        using var session = new EditorSession();
        Assert.True(await session.OpenAsync(path));

        var bridge = new CodeEditorSelectionBridge(session);
        var propsInitial = bridge.GetEditorProps();
        var editor = new FakeCodeEditorTarget(bridge, propsInitial.SyncVersion, echoSelectionChangedOnSet: true);
        bridge.HandleReady(editor, editor, propsInitial.SyncVersion);

        // LF-normalized callback of unchanged CRLF text must not mark dirty or change props
        bridge.HandleTextChanged("aa\nsecond", propsInitial.SyncVersion);
        Assert.False(session.IsDirty);
        Assert.Equal(propsInitial, bridge.GetEditorProps());

        // Delete first 'a' (caret at line 1 col 1, whereas InferCaretOffsetAfterEdit would guess col 2)
        editor.CurrentSelection = (1, 1, 1, 1);
        bridge.HandleTextChanged("a\nsecond", propsInitial.SyncVersion);
        Assert.True(session.IsDirty);
        Assert.Equal("a\r\nsecond", session.Text);
        Assert.Equal(0, session.CaretOffset);
        Assert.Equal(1, session.CaretLine);
        Assert.Equal(1, session.CaretColumn);

        // Repeated Build calls during typing/selection/scrolling keep Key and Text identical (no rebuild)
        editor.SimulateUserSelection(2, 1, 2, 7);
        var propsDuringScroll = bridge.GetEditorProps();
        Assert.Equal(propsInitial.Key, propsDuringScroll.Key);
        Assert.Same(propsInitial.Text, propsDuringScroll.Text);
        Assert.False(bridge.ApplyPendingSelection());
        Assert.Single(editor.SetSelectionCalls); // only initial OnReady called SetSelection

        // Switching to Preview (Detach) and back to Source refreshes prop Text with live typing and restores selection
        bridge.Detach();
        var propsAfterReturn = bridge.GetEditorProps();
        Assert.Equal("a\r\nsecond", propsAfterReturn.Text);
        var remounted = new FakeCodeEditorTarget(bridge, propsAfterReturn.SyncVersion, echoSelectionChangedOnSet: true);
        bridge.HandleReady(remounted, remounted, propsAfterReturn.SyncVersion);
        Assert.Equal((2, 1, 2, 7), remounted.CurrentSelection);
    }

    [Fact]
    public async Task StaleEventsAndRapidFindRepeats_AreHandledSafely()
    {
        var path = TempFile("stale.md");
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("hit one\nhit two\nhit three"));

        using var session = new EditorSession();
        Assert.True(await session.OpenAsync(path));

        var bridge = new CodeEditorSelectionBridge(session);
        var props1 = bridge.GetEditorProps();
        var editor1 = new FakeCodeEditorTarget(bridge, props1.SyncVersion, echoSelectionChangedOnSet: true);
        bridge.HandleReady(editor1, editor1, props1.SyncVersion);

        // Rapid Find twice before UI thread applies pending selection must NOT revert to stale editor selection
        session.FindQuery = "hit";
        Assert.True(session.Find(backwards: false));
        bridge.SyncSelectionFromEditor(); // must skip while SelectionSyncVersion is ahead
        Assert.True(session.Find(backwards: false));
        Assert.Equal(8, session.SelectionStart);
        Assert.True(bridge.ApplyPendingSelection());
        Assert.Equal((2, 1, 2, 4), editor1.CurrentSelection);

        // Mutate text (EditorSyncVersion advances); late events from old syncVersion must be ignored
        Assert.True(session.ApplyFormat("Bold"));
        var expectedText = session.Text;
        var expectedStart = session.SelectionStart;
        var expectedLen = session.SelectionLength;

        bridge.HandleCursorSelectionChanged(1, 1, 1, 1, props1.SyncVersion);
        bridge.HandleTextChanged("corrupted-by-stale-editor", props1.SyncVersion);
        Assert.Equal(expectedText, session.Text);
        Assert.Equal(expectedStart, session.SelectionStart);
        Assert.Equal(expectedLen, session.SelectionLength);
    }

    [Fact]
    public async Task Shortcuts_FormatUndoRedoAndFindRespectEditorVsSearchInputFocus()
    {
        var path = TempFile("shortcuts.md");
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("alpha beta alpha"));

        using var session = new EditorSession();
        Assert.True(await session.OpenAsync(path));

        // Select "beta" via editor coordinates and format with Cmd/Ctrl+B
        Assert.True(session.UpdateSelectionFromEditor(1, 7, 1, 11));
        Assert.True(session.HandleKey("b", PrimaryAwModifier, inEditor: true, inSearchInput: false));
        Assert.Equal("alpha **beta** alpha", session.Text);
        Assert.Equal("beta", session.SelectedText);

        // Cmd/Ctrl+Z inside CodeEditor undoes formatting and restores selection
        Assert.True(session.HandleKey("z", PrimaryAwModifier, inEditor: true, inSearchInput: false));
        Assert.Equal("alpha beta alpha", session.Text);
        Assert.Equal("beta", session.SelectedText);

        // Cmd/Ctrl+Shift+Z redoes formatting
        Assert.True(session.HandleKey("z", PrimaryAwModifier | AwKeyModifiers.Shift, inEditor: true, inSearchInput: false));
        Assert.Equal("alpha **beta** alpha", session.Text);

        // Inside Find/Replace input: Cmd/Ctrl+B and Cmd/Ctrl+Z must NOT mutate the document
        session.ShowSearch();
        session.FindQuery = "alpha";
        Assert.False(session.HandleKey("b", PrimaryAwModifier, inEditor: false, inSearchInput: true));
        Assert.False(session.HandleKey("z", PrimaryAwModifier, inEditor: false, inSearchInput: true));
        Assert.Equal("alpha **beta** alpha", session.Text);

        // Inside Find/Replace input: Cmd/Ctrl+G and Cmd/Ctrl+Shift+G still navigate matches
        session.SetSelection(0, 0);
        Assert.True(session.HandleKey("g", PrimaryAwModifier, inEditor: false, inSearchInput: true));
        Assert.Equal(0, session.SelectionStart);
        Assert.True(session.HandleKey("g", PrimaryAwModifier, inEditor: false, inSearchInput: true));
        Assert.Equal(15, session.SelectionStart);
        Assert.True(session.HandleKey("g", PrimaryAwModifier | AwKeyModifiers.Shift, inEditor: false, inSearchInput: true));
        Assert.Equal(0, session.SelectionStart);

        // MarkdownEditorView keeps original constructor and exposes connected EditorBridge
        var view = new MarkdownEditorView(path, () => { });
        Assert.True(await view.OpenAsync(path));
        Assert.NotNull(view.EditorBridge);
        Assert.True(await view.TryCloseAsync());
    }

    private sealed class FakeCodeEditorTarget : ICodeEditorSelectionTarget
    {
        private readonly CodeEditorSelectionBridge _bridge;
        private readonly int _syncVersion;
        private readonly bool _echoSelectionChangedOnSet;

        public FakeCodeEditorTarget(CodeEditorSelectionBridge bridge, int syncVersion, bool echoSelectionChangedOnSet)
        {
            _bridge = bridge;
            _syncVersion = syncVersion;
            _echoSelectionChangedOnSet = echoSelectionChangedOnSet;
        }

        public (int StartLine, int StartColumn, int EndLine, int EndColumn)? CurrentSelection { get; set; } = (1, 1, 1, 1);
        public List<(int StartLine, int StartColumn, int EndLine, int EndColumn)> SetSelectionCalls { get; } = [];
        public List<(int StartLine, int StartColumn, int EndLine, int EndColumn)> RevealCalls { get; } = [];

        public bool IsSameTarget(object? rawTarget) => ReferenceEquals(this, rawTarget);

        public (int StartLine, int StartColumn, int EndLine, int EndColumn)? GetSelection() => CurrentSelection;

        public void SetSelection(int startLine, int startColumn, int endLine, int endColumn, string source)
        {
            CurrentSelection = (startLine, startColumn, endLine, endColumn);
            SetSelectionCalls.Add((startLine, startColumn, endLine, endColumn));
            if (_echoSelectionChangedOnSet)
                _bridge.HandleCursorSelectionChanged(startLine, startColumn, endLine, endColumn, _syncVersion);
        }

        public void RevealRangeInCenterIfOutsideViewport(int startLine, int startColumn, int endLine, int endColumn)
        {
            RevealCalls.Add((startLine, startColumn, endLine, endColumn));
        }

        public void SimulateUserSelection(int startLine, int startColumn, int endLine, int endColumn)
        {
            CurrentSelection = (startLine, startColumn, endLine, endColumn);
            _bridge.HandleCursorSelectionChanged(startLine, startColumn, endLine, endColumn, _syncVersion);
        }
    }
}
