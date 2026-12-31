using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using MacExplorer.AwAUI.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Markdown;
using Microsoft.Extensions.DependencyInjection;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;

namespace MacExplorer.AwAUI.Views;

/// <summary>User response to the unsaved-changes close confirmation overlay.</summary>
public enum EditorCloseChoice
{
    Cancel,
    Discard,
    Save
}

/// <summary>Markdown editor layout mode matching Views/MarkdownEditorView.axaml.</summary>
public enum EditorViewMode
{
    Source,
    Split,
    Preview
}

/// <summary>
/// Full stateful document &amp; editing session for <see cref="MarkdownEditorView"/>.
/// Encapsulates <see cref="MarkdownDocument"/> I/O (encoding/BOM/newline preservation, optimistic external
/// conflict detection, archive writeback, failed-read protection), undo/redo history, Markdown formatting
/// mutations, wrap-around search/replace, shortcut dispatch, and unsaved-changes close protection.
/// Can be retained by the host shell across tab switches or view rebuilds without losing edits.
/// </summary>
public sealed partial class EditorSession : IDisposable
{
    private const int MaxUndoHistory = 200;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly Regex LinePrefixRegex = new(
        @"^(?<indent>[ \t]*)(?:#{1,6}[ \t]+|>[ \t]?|[-+*][ \t]+\[[ xX]\][ \t]+|[-+*][ \t]+|[0-9]+[.)][ \t]+)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly string[] ImageExtensions =
        [".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".bmp"];

    private readonly record struct EditSnapshot(string Text, int SelectionStart, int SelectionLength, int CaretOffset);

    private readonly IShortcutService? _shortcuts;
    private readonly ILocalizationService? _language;
    private readonly Func<FilePickerSaveOptions, CancellationToken, Task<string?>>? _savePathPicker;
    private readonly Func<string, Task>? _recordFileModified;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly List<EditSnapshot> _undoStack = [];
    private readonly List<EditSnapshot> _redoStack = [];

    private MarkdownDocument? _document;
    private Func<byte[], byte[], CancellationToken, Task>? _writeArchive;
    private Task<bool>? _saveTask;
    private Task<bool>? _closeTask;
    private TaskCompletionSource<EditorCloseChoice>? _closeChoice;
    private bool _hasOpenedOnce;

    public event Action? StateChanged;
    public event EventHandler? RequestClose;

    public EditorSession()
        : this(null, null, null, null)
    {
    }

    public EditorSession(
        Func<FilePickerSaveOptions, CancellationToken, Task<string?>>? savePathPicker,
        Func<string, Task>? recordFileModified = null)
        : this(null, null, savePathPicker, recordFileModified)
    {
    }

    internal EditorSession(
        IShortcutService? shortcuts,
        ILocalizationService? language = null,
        Func<FilePickerSaveOptions, CancellationToken, Task<string?>>? savePathPicker = null,
        Func<string, Task>? recordFileModified = null)
    {
        _shortcuts = shortcuts;
        _language = language ?? LocalizationService.Current;
        _savePathPicker = savePathPicker;
        _recordFileModified = recordFileModified;
        _lifetimeToken = _lifetime.Token;
        Title = LocalizationText.Get("ui.272");
    }

    public string RequestedPath { get; private set; } = string.Empty;
    public string? FilePath => _document?.FilePath;
    public bool HasDocument => _document != null;
    public bool HasOpenedOnce => _hasOpenedOnce;
    public bool IsArchiveEntry => _document?.IsArchiveEntry ?? _writeArchive != null;
    public string Title { get; private set; }
    public string DisplayPath { get; private set; } = string.Empty;
    public bool IsMarkdown { get; private set; } = true;
    public bool IsLoading { get; private set; }
    public bool IsSaving { get; private set; }
    public bool IsDirty { get; private set; }
    public bool IsDisposed { get; private set; }
    public bool IsInputBlocked { get; private set; }
    public bool IsCloseConfirmVisible { get; private set; }
    public bool IsReadOnly => IsDisposed || _document == null || IsLoading || IsCloseConfirmVisible || IsInputBlocked;
    public bool CanEdit => !IsReadOnly;
    public bool CanSave => !IsDisposed && !IsSaving && _document != null;
    public bool CanSaveAs => !IsDisposed && !IsSaving && _document != null;
    public bool CanUndo => CanEdit && _undoStack.Count > 0;
    public bool CanRedo => CanEdit && _redoStack.Count > 0;

    public string Text { get; private set; } = string.Empty;
    public string NewLine => _document?.NewLine ?? "\n";
    public string EncodingName => _document?.EncodingName ?? string.Empty;
    public string LineEndingLabel => NewLine == "\r\n" ? "CRLF" : NewLine == "\r" ? "CR" : "LF";

    public int SelectionStart { get; private set; }
    public int SelectionLength { get; private set; }
    public int CaretOffset { get; private set; }
    public string SelectedText =>
        SelectionLength > 0 && SelectionStart >= 0 && SelectionStart + SelectionLength <= Text.Length
            ? Text.Substring(SelectionStart, SelectionLength)
            : string.Empty;

    public int LineCount { get; private set; } = 1;
    public int CaretLine { get; private set; } = 1;
    public int CaretColumn { get; private set; } = 1;

    public EditorViewMode Mode { get; private set; } = EditorViewMode.Source;
    public double SplitRatio { get; set; } = 0.5;
    public string? ErrorMessage { get; private set; }
    public bool HasExternalConflict { get; private set; }

    public bool IsSearchVisible { get; private set; }
    public string FindQuery { get; set; } = string.Empty;
    public string ReplaceQuery { get; set; } = string.Empty;
    public bool MatchCase { get; set; }
    public string SearchMessage { get; private set; } = string.Empty;
    public bool IsHeadingMenuOpen { get; set; }

    /// <summary>
    /// Incremented whenever <see cref="Text"/> changes programmatically (open, format, undo, redo, replace)
    /// so UI code editor instances know when to re-sync their text buffer without disrupting live typing.
    /// </summary>
    public int EditorSyncVersion { get; private set; }

    /// <summary>
    /// Incremented whenever selection/caret changes programmatically (open, find, format, undo, redo, replace,
    /// or explicit <see cref="SetSelection"/>) so UI code editor instances know when to push selection back
    /// without creating a feedback loop on user-driven cursor moves.
    /// </summary>
    public int SelectionSyncVersion { get; private set; }

    /// <summary>Incremented whenever preview-relevant content or mode changes.</summary>
    public int PreviewRefreshVersion { get; private set; }

    public bool HasUnsavedChanges =>
        !IsDisposed && _document != null && !string.Equals(Text, _document.Text, StringComparison.Ordinal);

    public bool CanCloseImmediately => IsDisposed || (!IsSaving && !HasUnsavedChanges);

    public Task<bool> OpenAsync(string path) => OpenAsync(path, null);

    public async Task<bool> OpenAsync(string path, Func<byte[], byte[], CancellationToken, Task>? writeArchive)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        _hasOpenedOnce = true;
        IsLoading = true;
        RequestedPath = path;
        _writeArchive = writeArchive;
        _document = null;
        Text = string.Empty;
        IsDirty = false;
        ErrorMessage = null;
        HasExternalConflict = false;
        IsSearchVisible = false;
        SearchMessage = string.Empty;
        IsHeadingMenuOpen = false;
        _undoStack.Clear();
        _redoStack.Clear();
        SelectionStart = 0;
        SelectionLength = 0;
        CaretOffset = 0;
        RecomputeLineAndCaret();

        var (archivePath, key) = ArchivePathHelper.Parse(path);
        var fileName = writeArchive == null ? Path.GetFileName(path) : Path.GetFileName(key);
        Title = DecodeDisplayPath(fileName);
        DisplayPath = DecodeDisplayPath(writeArchive == null ? path : $"{Path.GetFileName(archivePath)} / {key}");
        IsMarkdown = MarkdownDocument.IsMarkdown(fileName);
        Mode = IsMarkdown ? EditorViewMode.Split : EditorViewMode.Source;
        NotifyStateChanged();

        try
        {
            var document = writeArchive == null
                ? await MarkdownDocument.OpenTextAsync(path, _lifetimeToken).ConfigureAwait(false)
                : await MarkdownDocument.OpenArchiveAsync(path, writeArchive, _lifetimeToken).ConfigureAwait(false);
            if (IsDisposed) return false;
            _document = document;
            Text = document.Text;
            IsDirty = false;
            SelectionStart = 0;
            SelectionLength = 0;
            CaretOffset = 0;
            RecomputeLineAndCaret();
            EditorSyncVersion++;
            SelectionSyncVersion++;
            PreviewRefreshVersion++;
            return true;
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            // A failed read must never become an editable empty document.
            if (!IsDisposed)
                ShowError(LocalizationText.Get("打开失败：{0}", ex.Message));
            return false;
        }
        finally
        {
            IsLoading = false;
            if (!IsDisposed) NotifyStateChanged();
        }
    }

    public static string DecodeDisplayPath(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.Contains('%')) return path;
        try
        {
            return PercentEscapes().Replace(path, match =>
            {
                if (match.Length == 1) throw new FormatException();
                var bytes = Convert.FromHexString(match.Value.Replace("%", string.Empty, StringComparison.Ordinal));
                return StrictUtf8.GetString(bytes);
            });
        }
        catch (FormatException) { return path; }
        catch (DecoderFallbackException) { return path; }
    }

    [GeneratedRegex(@"(?:%[0-9a-fA-F]{2})+|%")]
    private static partial Regex PercentEscapes();

    public void ShowError(string message)
    {
        ErrorMessage = message;
        NotifyStateChanged();
    }

    public void ClearError()
    {
        if (ErrorMessage == null && !HasExternalConflict) return;
        ErrorMessage = null;
        HasExternalConflict = false;
        NotifyStateChanged();
    }

    public void SetMode(EditorViewMode mode)
    {
        if (!IsMarkdown && mode != EditorViewMode.Source)
            mode = EditorViewMode.Source;
        if (Mode == mode) return;
        Mode = mode;
        IsHeadingMenuOpen = false;
        if (mode != EditorViewMode.Source)
            PreviewRefreshVersion++;
        NotifyStateChanged();
    }

    public void SetMode(string mode)
    {
        var parsed = mode switch
        {
            "Split" => EditorViewMode.Split,
            "Preview" => EditorViewMode.Preview,
            _ => EditorViewMode.Source
        };
        SetMode(parsed);
    }

    public void SetSelection(int start, int length)
    {
        if (IsDisposed) return;
        var clampedStart = Math.Clamp(start, 0, Text.Length);
        var clampedLength = Math.Clamp(length, 0, Text.Length - clampedStart);
        SelectionStart = clampedStart;
        SelectionLength = clampedLength;
        CaretOffset = clampedStart + clampedLength;
        RecomputeLineAndCaret();
        SelectionSyncVersion++;
        NotifyStateChanged();
    }

    /// <summary>
    /// Updates selection/caret from the underlying editor control using 1-based line/column coordinates.
    /// Handles LF, CRLF, CR, and reversed selections without incrementing <see cref="SelectionSyncVersion"/>.
    /// </summary>
    public bool UpdateSelectionFromEditor(int startLine, int startColumn, int endLine, int endColumn)
    {
        if (IsDisposed || _document == null) return false;
        var anchor = LineColumnToOffset(Text, startLine, startColumn);
        var active = LineColumnToOffset(Text, endLine, endColumn);
        var start = Math.Min(anchor, active);
        var length = Math.Abs(active - anchor);
        var caret = active;

        if (SelectionStart == start && SelectionLength == length && CaretOffset == caret)
            return false;

        SelectionStart = start;
        SelectionLength = length;
        CaretOffset = caret;
        RecomputeLineAndCaret();
        NotifyStateChanged();
        return true;
    }

    public (int StartLine, int StartColumn, int EndLine, int EndColumn) GetSelectionLineColumns()
    {
        var (startLine, startColumn) = OffsetToLineColumn(Text, SelectionStart);
        if (SelectionLength <= 0)
            return (startLine, startColumn, startLine, startColumn);
        var (endLine, endColumn) = OffsetToLineColumn(Text, SelectionStart + SelectionLength);
        return (startLine, startColumn, endLine, endColumn);
    }

    public static (int Line, int Column) OffsetToLineColumn(string text, int offset)
    {
        if (string.IsNullOrEmpty(text))
            return (1, 1);

        var target = Math.Clamp(offset, 0, text.Length);
        var line = 1;
        var lineStart = 0;
        var i = 0;

        while (i < target)
        {
            var ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    if (i + 1 == target)
                        return (line, i - lineStart + 1);
                    i += 2;
                }
                else
                {
                    i++;
                }
                line++;
                lineStart = i;
            }
            else if (ch == '\n')
            {
                i++;
                line++;
                lineStart = i;
            }
            else
            {
                i++;
            }
        }

        return (line, target - lineStart + 1);
    }

    public static int LineColumnToOffset(string text, int lineNumber, int column)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var targetLine = Math.Max(1, lineNumber);
        var targetColumn = Math.Max(1, column);
        var line = 1;
        var lineStart = 0;
        var i = 0;

        while (i < text.Length && line < targetLine)
        {
            var ch = text[i];
            if (ch == '\r')
            {
                i += i + 1 < text.Length && text[i + 1] == '\n' ? 2 : 1;
                line++;
                lineStart = i;
            }
            else if (ch == '\n')
            {
                i++;
                line++;
                lineStart = i;
            }
            else
            {
                i++;
            }
        }

        if (line < targetLine)
            return text.Length;

        var lineEnd = lineStart;
        while (lineEnd < text.Length && text[lineEnd] != '\r' && text[lineEnd] != '\n')
            lineEnd++;

        return Math.Min(lineStart + (targetColumn - 1), lineEnd);
    }

    /// <summary>
    /// Updates document text from interactive typing in the underlying editor control.
    /// Preserves the document's detected line endings when the control emits LF-normalized text,
    /// infers the caret position from the edit delta, and records an undo snapshot.
    /// </summary>
    public void UpdateTextFromEditor(string? nextText)
    {
        if (!CanEdit || _document == null) return;
        var incoming = nextText ?? string.Empty;
        if (!string.Equals(incoming, Text, StringComparison.Ordinal))
        {
            if (_document.NewLine != "\n" && (incoming.Contains('\n') || incoming.Contains('\r')))
                incoming = incoming.ReplaceLineEndings(_document.NewLine);
            else if (_document.NewLine == "\n" && incoming.Contains('\r'))
                incoming = incoming.ReplaceLineEndings("\n");
        }

        if (string.Equals(incoming, Text, StringComparison.Ordinal))
            return;

        PushUndoSnapshot();
        var nextCaret = InferCaretOffsetAfterEdit(Text, incoming);
        Text = incoming;
        SelectionStart = nextCaret;
        SelectionLength = 0;
        CaretOffset = nextCaret;
        IsDirty = !string.Equals(Text, _document.Text, StringComparison.Ordinal);
        RecomputeLineAndCaret();
        PreviewRefreshVersion++;
        NotifyStateChanged();
    }

    public bool Undo()
    {
        if (!CanUndo || _document == null) return false;
        _redoStack.Add(new EditSnapshot(Text, SelectionStart, SelectionLength, CaretOffset));
        var previous = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        RestoreSnapshot(previous);
        return true;
    }

    public bool Redo()
    {
        if (!CanRedo || _document == null) return false;
        _undoStack.Add(new EditSnapshot(Text, SelectionStart, SelectionLength, CaretOffset));
        var next = _redoStack[^1];
        _redoStack.RemoveAt(_redoStack.Count - 1);
        RestoreSnapshot(next);
        return true;
    }

    private void RestoreSnapshot(EditSnapshot snapshot)
    {
        Text = snapshot.Text;
        SelectionStart = Math.Clamp(snapshot.SelectionStart, 0, Text.Length);
        SelectionLength = Math.Clamp(snapshot.SelectionLength, 0, Text.Length - SelectionStart);
        CaretOffset = Math.Clamp(snapshot.CaretOffset, 0, Text.Length);
        IsDirty = _document != null && !string.Equals(Text, _document.Text, StringComparison.Ordinal);
        RecomputeLineAndCaret();
        EditorSyncVersion++;
        SelectionSyncVersion++;
        PreviewRefreshVersion++;
        NotifyStateChanged();
    }

    private void PushUndoSnapshot()
    {
        _undoStack.Add(new EditSnapshot(Text, SelectionStart, SelectionLength, CaretOffset));
        if (_undoStack.Count > MaxUndoHistory)
            _undoStack.RemoveAt(0);
        _redoStack.Clear();
    }

    private static int InferCaretOffsetAfterEdit(string previous, string next)
    {
        var prefix = 0;
        var minLen = Math.Min(previous.Length, next.Length);
        while (prefix < minLen && previous[prefix] == next[prefix])
            prefix++;

        var oldTail = previous.Length - 1;
        var newTail = next.Length - 1;
        while (oldTail >= prefix && newTail >= prefix && previous[oldTail] == next[newTail])
        {
            oldTail--;
            newTail--;
        }
        return Math.Clamp(newTail + 1, 0, next.Length);
    }

    public Task<bool> SaveAsync(bool saveAs = false)
    {
        if (IsDisposed || _document == null) return Task.FromResult(false);
        if (IsSaving) return _saveTask ?? Task.FromResult(false);
        IsSaving = true;
        _saveTask = SaveCoreAsync(saveAs);
        return _saveTask;
    }

    private async Task<bool> SaveCoreAsync(bool saveAs)
    {
        var document = _document!;
        var text = Text;
        ErrorMessage = null;
        HasExternalConflict = false;
        NotifyStateChanged();

        try
        {
            MarkdownDocument saved;
            if (saveAs)
            {
                var extension = Path.GetExtension(document.Name);
                var options = new FilePickerSaveOptions
                {
                    Title = LocalizationText.Get("ui.286"),
                    SuggestedFileName = document.Name,
                    DefaultExtension = extension.TrimStart('.'),
                    ShowOverwritePrompt = true,
                    FileTypeChoices = extension.Length == 0
                        ? null
                        : [new FilePickerFileType(extension) { Patterns = ["*" + extension] }]
                };

                var targetPath = _savePathPicker != null
                    ? await _savePathPicker(options, _lifetimeToken).ConfigureAwait(false)
                    : await PickSavePathAsync(options, _lifetimeToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(targetPath))
                    return false;

                saved = await document.SaveCopyAsync(targetPath, text, _lifetimeToken).ConfigureAwait(false);
            }
            else
            {
                saved = await document.SaveAsync(text, _lifetimeToken).ConfigureAwait(false);
            }

            if (!saved.IsArchiveEntry)
            {
                if (_recordFileModified != null)
                {
                    await _recordFileModified(saved.FilePath).ConfigureAwait(false);
                }
                else if (App.Services?.GetService(typeof(HomeWorkspaceService)) is HomeWorkspaceService homeWorkspace)
                {
                    await homeWorkspace.RecordFileModifiedAsync(saved.FilePath).ConfigureAwait(false);
                }
            }

            if (IsDisposed) return true;
            _document = saved;
            // Edits made while disk I/O was in flight remain dirty; only the captured text was saved.
            IsDirty = !string.Equals(Text, saved.Text, StringComparison.Ordinal);
            if (!saved.IsArchiveEntry)
            {
                _writeArchive = null;
                RequestedPath = saved.FilePath;
                Title = DecodeDisplayPath(saved.Name);
                DisplayPath = DecodeDisplayPath(saved.FilePath);
            }
            PreviewRefreshVersion++;
            return true;
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                HasExternalConflict = ex is MarkdownFileChangedException;
                ShowError(LocalizationText.Get("保存失败：{0}", ex.Message));
            }
            return false;
        }
        finally
        {
            IsSaving = false;
            if (!IsDisposed) NotifyStateChanged();
        }
    }

    private static async Task<string?> PickSavePathAsync(FilePickerSaveOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var awProvider = AwHostBridge.StorageProvider;
        if (awProvider == null)
            throw new IOException(LocalizationText.Get("当前环境不支持选择保存位置。"));

        var storage = new AwStorageProviderAdapter(awProvider);
        if (!storage.CanSave)
            throw new IOException(LocalizationText.Get("当前环境不支持选择保存位置。"));

        var file = await storage.SaveAuthorizedFilePickerAsync(options).ConfigureAwait(false);
        if (file == null) return null;
        using (file)
        {
            return file.TryGetLocalPath()
                ?? throw new IOException(LocalizationText.Get("请选择本地文件路径。"));
        }
    }

    public Task<bool> TryCloseAsync()
    {
        if (IsDisposed) return Task.FromResult(true);
        if (_closeTask is { IsCompleted: false }) return _closeTask;
        return _closeTask = CloseCoreAsync();
    }

    public void ResolveCloseConfirm(EditorCloseChoice choice)
    {
        _closeChoice?.TrySetResult(choice);
    }

    private async Task<bool> CloseCoreAsync()
    {
        IsHeadingMenuOpen = false;
        if (_saveTask is { IsCompleted: false } && !await _saveTask.ConfigureAwait(false))
            return false;
        if (IsDisposed) return true;

        if (_document != null && !string.Equals(Text, _document.Text, StringComparison.Ordinal))
        {
            _closeChoice = new TaskCompletionSource<EditorCloseChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
            IsInputBlocked = true;
            IsCloseConfirmVisible = true;
            NotifyStateChanged();

            EditorCloseChoice choice;
            try
            {
                choice = await _closeChoice.Task.ConfigureAwait(false);
            }
            finally
            {
                _closeChoice = null;
                IsCloseConfirmVisible = false;
                IsInputBlocked = false;
                if (!IsDisposed) NotifyStateChanged();
            }

            if (IsDisposed) return true;
            if (choice == EditorCloseChoice.Cancel) return false;
            if (choice == EditorCloseChoice.Save)
            {
                // Do not accept further input between "save and close" and its completion.
                IsInputBlocked = true;
                NotifyStateChanged();
                try
                {
                    if (!await SaveAsync().ConfigureAwait(false))
                        return false;
                }
                finally
                {
                    IsInputBlocked = false;
                    if (!IsDisposed) NotifyStateChanged();
                }
            }
        }

        Dispose();
        RequestClose?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void ShowSearch()
    {
        if (IsDisposed || _document == null || IsCloseConfirmVisible) return;
        if (Mode == EditorViewMode.Preview)
            SetMode(EditorViewMode.Split);
        IsSearchVisible = true;
        IsHeadingMenuOpen = false;
        NotifyStateChanged();
    }

    public void HideSearch()
    {
        if (!IsSearchVisible) return;
        IsSearchVisible = false;
        NotifyStateChanged();
    }

    private StringComparison SearchComparison =>
        MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    public bool Find(bool backwards)
    {
        if (IsDisposed || _document == null) return false;
        var query = FindQuery ?? string.Empty;
        if (query.Length == 0)
        {
            SearchMessage = LocalizationText.Get("请输入查找内容");
            NotifyStateChanged();
            return false;
        }

        var text = Text;
        int index;
        if (backwards)
        {
            var start = SelectionStart > 0
                ? Math.Min(SelectionStart + query.Length - 2, text.Length - 1)
                : -1;
            index = start >= 0 ? text.LastIndexOf(query, start, SearchComparison) : -1;
            if (index < 0) index = text.LastIndexOf(query, SearchComparison);
        }
        else
        {
            index = text.IndexOf(query, Math.Min(SelectionStart + SelectionLength, text.Length), SearchComparison);
            if (index < 0) index = text.IndexOf(query, SearchComparison);
        }

        if (index < 0)
        {
            SearchMessage = LocalizationText.Get("未找到");
            NotifyStateChanged();
            return false;
        }

        SelectionStart = index;
        SelectionLength = query.Length;
        CaretOffset = index + query.Length;
        RecomputeLineAndCaret();
        SelectionSyncVersion++;
        SearchMessage = LocalizationText.Get("已定位（到末尾后循环查找）");
        NotifyStateChanged();
        return true;
    }

    public bool ReplaceCurrent()
    {
        if (!CanEdit || _document == null) return false;
        var query = FindQuery ?? string.Empty;
        if (query.Length == 0) return false;

        if (string.Equals(SelectedText, query, SearchComparison))
        {
            var replacement = (ReplaceQuery ?? string.Empty).ReplaceLineEndings(_document.NewLine);
            ReplaceSelectionCore(replacement);
        }
        return Find(backwards: false);
    }

    public int ReplaceAll()
    {
        if (!CanEdit || _document == null) return 0;
        var query = FindQuery ?? string.Empty;
        if (query.Length == 0) return 0;

        var text = Text;
        var count = 0;
        for (var offset = 0; offset <= text.Length - query.Length;)
        {
            var match = text.IndexOf(query, offset, SearchComparison);
            if (match < 0) break;
            count++;
            offset = match + query.Length;
        }

        if (count > 0)
        {
            var replacement = (ReplaceQuery ?? string.Empty).ReplaceLineEndings(_document.NewLine);
            var replaced = text.Replace(query, replacement, SearchComparison);
            ApplyTextMutation(0, text.Length, replaced, 0, 0);
        }

        SearchMessage = LocalizationText.Get("已替换 {0} 处", count);
        NotifyStateChanged();
        return count;
    }

    public bool ApplyFormat(string action)
    {
        if (!CanEdit || _document == null) return false;
        IsHeadingMenuOpen = false;
        if (Mode == EditorViewMode.Preview)
            SetMode(EditorViewMode.Split);

        var newLine = _document.NewLine;
        switch (action)
        {
            case "Bold": Wrap("**", "**", "粗体文字"); return true;
            case "Italic": Wrap("*", "*", "斜体文字"); return true;
            case "Strike": Wrap("~~", "~~", "删除线文字"); return true;
            case "Code": InsertInlineCode(); return true;
            case "Link": InsertLink(image: false); return true;
            case "Image": InsertLink(image: true); return true;
            case "Quote": PrefixLines("> "); return true;
            case "Bullet": PrefixLines("- "); return true;
            case "Numbered": PrefixLines("1. "); return true;
            case "Task": PrefixLines("- [ ] "); return true;
            case "H1":
            case "H2":
            case "H3":
            case "H4":
            case "H5":
            case "H6":
                PrefixLines(new string('#', action[1] - '0') + " ");
                return true;
            case "CodeBlock": InsertCodeBlock(newLine); return true;
            case "Table": InsertTable(newLine); return true;
            case "Rule": ReplaceSelectionCore(newLine + "---" + newLine); return true;
            default: return false;
        }
    }

    private void Wrap(string prefix, string suffix, string placeholder)
    {
        var selected = SelectionLength == 0 ? placeholder : SelectedText;
        var start = SelectionStart;
        ApplyTextMutation(start, SelectionLength, prefix + selected + suffix, start + prefix.Length, selected.Length);
    }

    private void ReplaceSelectionCore(string replacement)
    {
        var start = SelectionStart;
        ApplyTextMutation(start, SelectionLength, replacement, start + replacement.Length, 0);
    }

    private void ApplyTextMutation(int start, int length, string replacement, int nextSelectionStart, int nextSelectionLength)
    {
        if (_document == null) return;
        PushUndoSnapshot();
        var clampedStart = Math.Clamp(start, 0, Text.Length);
        var clampedLength = Math.Clamp(length, 0, Text.Length - clampedStart);
        var updated = string.Concat(Text.AsSpan(0, clampedStart), replacement, Text.AsSpan(clampedStart + clampedLength));
        Text = updated;
        SelectionStart = Math.Clamp(nextSelectionStart, 0, Text.Length);
        SelectionLength = Math.Clamp(nextSelectionLength, 0, Text.Length - SelectionStart);
        CaretOffset = SelectionStart + SelectionLength;
        IsDirty = !string.Equals(Text, _document.Text, StringComparison.Ordinal);
        RecomputeLineAndCaret();
        EditorSyncVersion++;
        SelectionSyncVersion++;
        PreviewRefreshVersion++;
        NotifyStateChanged();
    }

    private void InsertLink(bool image)
    {
        var selected = SelectedText;
        var trimmed = selected.Trim();
        var isTarget = !trimmed.Contains('\n') && !trimmed.Contains('\r') &&
            (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "mailto"
             || image && ImageExtensions.Contains(Path.GetExtension(trimmed), StringComparer.OrdinalIgnoreCase));
        var label = selected.Length > 0 && !isTarget ? selected : image ? "图片说明" : "链接文字";
        var target = isTarget
            ? trimmed.Replace('\\', '/').Replace(" ", "%20").Replace("(", "%28").Replace(")", "%29")
            : image ? "image.png" : "https://";
        var prefix = image ? "![" : "[";
        var start = SelectionStart;
        var replacement = $"{prefix}{label}]({target})";
        var selectLabel = selected.Length == 0 || isTarget;
        ApplyTextMutation(
            start,
            SelectionLength,
            replacement,
            start + (selectLabel ? prefix.Length : prefix.Length + label.Length + 2),
            selectLabel ? label.Length : target.Length);
    }

    private void PrefixLines(string prefix)
    {
        var text = Text;
        var selStart = Math.Clamp(SelectionStart, 0, text.Length);
        var selEnd = Math.Clamp(SelectionStart + SelectionLength, selStart, text.Length);

        var lineStart = FindLineStart(text, selStart);
        var lastOffset = selEnd;
        if (selEnd > selStart && selEnd == FindLineStart(text, selEnd))
        {
            lastOffset = selEnd >= 2 && text[selEnd - 2] == '\r' && text[selEnd - 1] == '\n'
                ? selEnd - 2
                : selEnd - 1;
        }
        var blockEnd = FindLineEnd(text, lastOffset);

        var block = text.Substring(lineStart, blockEnd - lineStart);
        var sb = new StringBuilder(block.Length + 32);
        var number = 1;
        var pos = 0;
        while (true)
        {
            var eolStart = pos;
            while (eolStart < block.Length && block[eolStart] != '\r' && block[eolStart] != '\n')
                eolStart++;

            var line = block.Substring(pos, eolStart - pos);
            var clean = LinePrefixRegex.Replace(line, "${indent}", 1);
            var indentLength = 0;
            while (indentLength < clean.Length && (clean[indentLength] == ' ' || clean[indentLength] == '\t'))
                indentLength++;
            var marker = prefix == "1. " ? $"{number++}. " : prefix;
            sb.Append(clean, 0, indentLength);
            sb.Append(marker);
            sb.Append(clean, indentLength, clean.Length - indentLength);

            if (eolStart >= block.Length)
                break;

            if (block[eolStart] == '\r' && eolStart + 1 < block.Length && block[eolStart + 1] == '\n')
            {
                sb.Append("\r\n");
                pos = eolStart + 2;
            }
            else
            {
                sb.Append(block[eolStart]);
                pos = eolStart + 1;
            }
        }

        var replacement = sb.ToString();
        ApplyTextMutation(lineStart, blockEnd - lineStart, replacement, lineStart, replacement.Length);
    }

    private static int FindLineStart(string text, int offset)
    {
        var i = Math.Clamp(offset, 0, text.Length);
        while (i > 0 && text[i - 1] != '\n' && text[i - 1] != '\r')
            i--;
        return i;
    }

    private static int FindLineEnd(string text, int offset)
    {
        var i = Math.Clamp(offset, 0, text.Length);
        while (i < text.Length && text[i] != '\r' && text[i] != '\n')
            i++;
        return i;
    }

    private void InsertInlineCode()
    {
        var selected = SelectionLength > 0 ? SelectedText : "code";
        var delimiter = new string('`', BacktickDelimiterLength(selected, 1));
        var needsPadding = selected.StartsWith('`') || selected.EndsWith('`') ||
            (selected.StartsWith(' ') && selected.EndsWith(' ') && selected.Any(c => c != ' '));
        var padding = needsPadding ? " " : string.Empty;
        Wrap(delimiter + padding, padding + delimiter, "code");
    }

    private static int BacktickDelimiterLength(string text, int minimum)
    {
        var length = minimum;
        var run = 0;
        foreach (var ch in text)
        {
            run = ch == '`' ? run + 1 : 0;
            length = Math.Max(length, run + 1);
        }
        return length;
    }

    private void InsertCodeBlock(string newLine)
    {
        var selected = SelectionLength > 0 ? SelectedText : "代码";
        var fence = new string('`', BacktickDelimiterLength(selected, 3));
        Wrap(fence + newLine, newLine + fence, "代码");
    }

    private void InsertTable(string newLine)
    {
        var selected = SelectedText.ReplaceLineEndings("\n");
        var delimiter = selected.Contains('\t') ? '\t' : selected.Contains('|') ? '|' : '\0';
        var rows = selected.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (delimiter == '\0' || rows.Length < 2)
        {
            ReplaceSelectionCore($"| 标题 1 | 标题 2 |{newLine}| --- | --- |{newLine}| 内容 | 内容 |{newLine}");
            return;
        }

        var cells = rows.Select(row => (delimiter == '|' ? row.Trim().Trim('|') : row)
            .Split(delimiter).Select(cell => cell.Trim().Replace("|", "\\|")).ToArray()).ToArray();
        var columns = cells.Max(row => row.Length);
        string FormatRow(string[] row) => "| " + string.Join(" | ", Enumerable.Range(0, columns)
            .Select(i => i < row.Length ? row[i] : string.Empty)) + " |";
        var lines = new List<string> { FormatRow(cells[0]), FormatRow(Enumerable.Repeat("---", columns).ToArray()) };
        lines.AddRange(cells.Skip(1).Select(FormatRow));
        ReplaceSelectionCore(string.Join(newLine, lines));
    }

    /// <summary>
    /// Handles editor-scoped keyboard shortcuts (matching Views/MarkdownEditorView.axaml.cs
    /// <c>HandleWindowKeyDown</c> and <c>OnEditorKeyDown</c>) including custom <see cref="IShortcutService"/>
    /// remaps, Escape hierarchy, and safe handling while typing inside the editor.
    /// </summary>
    public bool HandleKey(string key, AwKeyModifiers modifiers, bool inEditor)
        => HandleKey(key, modifiers, inEditor, inSearchInput: false);

    internal bool HandleKey(string key, AwKeyModifiers modifiers, bool inEditor, bool inSearchInput)
    {
        if (IsDisposed) return false;
        var shortcuts = _shortcuts ?? App.Services?.GetService<IShortcutService>();
        if (shortcuts?.IsRecording == true) return false;
        if (!ShortcutDispatcher.TryMapKey(key, out var mappedKey)) return false;
        var mappedMods = ShortcutDispatcher.MapModifiers(modifiers);

        if (mappedKey == Key.Escape && mappedMods == KeyModifiers.None)
        {
            if (IsCloseConfirmVisible)
            {
                ResolveCloseConfirm(EditorCloseChoice.Cancel);
                return true;
            }
            if (IsHeadingMenuOpen)
            {
                IsHeadingMenuOpen = false;
                NotifyStateChanged();
                return true;
            }
            if (IsSearchVisible)
            {
                HideSearch();
                return true;
            }
            _ = TryCloseAsync();
            return true;
        }

        if (IsCloseConfirmVisible)
            return true;

        var args = new KeyEventArgs { Key = mappedKey, KeyModifiers = mappedMods };
        var primaryMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var hasPrimary = mappedMods.HasFlag(primaryMod);
        var allowUnmodified = (!inEditor && !inSearchInput) || hasPrimary || mappedMods.HasFlag(KeyModifiers.Alt)
            || mappedKey is >= Key.F1 and <= Key.F12;

        if (allowUnmodified && MatchesShortcut(shortcuts, ShortcutIds.EditorSaveAs, args))
        {
            _ = SaveAsync(saveAs: true);
            return true;
        }
        if (allowUnmodified && MatchesShortcut(shortcuts, ShortcutIds.EditorSave, args))
        {
            _ = SaveAsync(saveAs: false);
            return true;
        }
        if (allowUnmodified && MatchesShortcut(shortcuts, ShortcutIds.EditorClose, args))
        {
            _ = TryCloseAsync();
            return true;
        }
        if (allowUnmodified && MatchesShortcut(shortcuts, ShortcutIds.EditorFind, args))
        {
            ShowSearch();
            return true;
        }
        if (IsSearchVisible && allowUnmodified && MatchesShortcut(shortcuts, ShortcutIds.EditorFindPrevious, args))
        {
            Find(backwards: true);
            return true;
        }
        if (IsSearchVisible && allowUnmodified && MatchesShortcut(shortcuts, ShortcutIds.EditorFindNext, args))
        {
            Find(backwards: false);
            return true;
        }
        if (IsMarkdown && inEditor && !inSearchInput && allowUnmodified)
        {
            if (MatchesShortcut(shortcuts, ShortcutIds.EditorBold, args)) { ApplyFormat("Bold"); return true; }
            if (MatchesShortcut(shortcuts, ShortcutIds.EditorItalic, args)) { ApplyFormat("Italic"); return true; }
            if (MatchesShortcut(shortcuts, ShortcutIds.EditorLink, args)) { ApplyFormat("Link"); return true; }
        }

        // Document Undo / Redo (skipped inside Find/Replace inputs so native input undo stays intact).
        if (hasPrimary && !inSearchInput && (mappedMods & ~(primaryMod | KeyModifiers.Shift)) == KeyModifiers.None)
        {
            if (mappedKey == Key.Z)
            {
                if (mappedMods.HasFlag(KeyModifiers.Shift)) Redo();
                else Undo();
                return true;
            }
            if (mappedKey == Key.Y && !OperatingSystem.IsMacOS() && !mappedMods.HasFlag(KeyModifiers.Shift))
            {
                Redo();
                return true;
            }
        }

        return false;
    }

    private static bool MatchesShortcut(IShortcutService? shortcuts, string id, KeyEventArgs args)
    {
        if (shortcuts != null)
        {
            var defs = shortcuts.Definitions;
            for (var i = 0; i < defs.Count; i++)
            {
                if (string.Equals(defs[i].Id, id, StringComparison.Ordinal))
                    return shortcuts.Matches(id, args);
            }
        }

        var cmd = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        const KeyModifiers shift = KeyModifiers.Shift;
        return id switch
        {
            ShortcutIds.EditorSave => args.Key == Key.S && args.KeyModifiers == cmd,
            ShortcutIds.EditorSaveAs => args.Key == Key.S && args.KeyModifiers == (cmd | shift),
            ShortcutIds.EditorClose => args.Key == Key.W && args.KeyModifiers == cmd,
            ShortcutIds.EditorFind => args.Key == Key.F && args.KeyModifiers == cmd,
            ShortcutIds.EditorFindNext => args.Key == Key.G && args.KeyModifiers == cmd,
            ShortcutIds.EditorFindPrevious => args.Key == Key.G && args.KeyModifiers == (cmd | shift),
            ShortcutIds.EditorBold => args.Key == Key.B && args.KeyModifiers == cmd,
            ShortcutIds.EditorItalic => args.Key == Key.I && args.KeyModifiers == cmd,
            ShortcutIds.EditorLink => args.Key == Key.K && args.KeyModifiers == cmd,
            _ => false
        };
    }

    public string GetStatusText()
    {
        if (_document != null)
        {
            var state = LocalizationText.Get(IsSaving ? "正在保存…" : IsDirty ? "未保存" : "已保存");
            var lines = LocalizationText.Get("{0} 行", LineCount.ToString("N0", _language?.Culture));
            return $"{state}  ·  {_document.EncodingName}  ·  {LineEndingLabel}  ·  {lines}";
        }
        return IsLoading
            ? LocalizationText.Get("正在读取…")
            : LocalizationText.Get("未打开可编辑的文档");
    }

    public string GetCaretText() =>
        LocalizationText.Get("第 {0} 行，第 {1} 列", CaretLine, CaretColumn);

    private void RecomputeLineAndCaret()
    {
        var text = Text;
        var caret = Math.Clamp(CaretOffset, 0, text.Length);
        if (caret > 0 && caret < text.Length && text[caret - 1] == '\r' && text[caret] == '\n')
            caret--;
        var lineCount = 1;
        var caretLine = 1;
        var lastLineStart = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                lineCount++;
                if (i < caret)
                {
                    caretLine++;
                    lastLineStart = i + 1;
                }
            }
            else if (ch == '\n')
            {
                lineCount++;
                if (i < caret)
                {
                    caretLine++;
                    lastLineStart = i + 1;
                }
            }
        }

        LineCount = lineCount;
        CaretLine = caretLine;
        CaretColumn = Math.Max(1, caret - lastLineStart + 1);
    }

    private void NotifyStateChanged() => StateChanged?.Invoke();

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        try { _lifetime.Cancel(); } catch { }
        _lifetime.Dispose();
        _closeChoice?.TrySetResult(EditorCloseChoice.Cancel);
        _closeChoice = null;
        _document = null;
        _undoStack.Clear();
        _redoStack.Clear();
        Text = string.Empty;
        IsDirty = false;
        IsCloseConfirmVisible = false;
        IsInputBlocked = false;
        IsHeadingMenuOpen = false;
    }
}
