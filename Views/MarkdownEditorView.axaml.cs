using System.Text;
using System.Text.RegularExpressions;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit.Document;
using MacExplorer.Services.Markdown;

namespace MacExplorer.Views;

public partial class MarkdownEditorView : UserControl, IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ILocalizationService? _language;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private MarkdownDocument? _document;
    private Task<bool>? _saveTask;
    private Task<bool>? _closeTask;
    private ContextMenu? _headingMenu;
    private TaskCompletionSource<CloseChoice>? _closeChoice;
    private bool _loading;
    private bool _saving;
    private bool _dirty;
    private bool _disposed;
    private bool _isMarkdown = true;
    private string _mode = "Source";

    private enum CloseChoice { Cancel, Discard, Save }
    public event EventHandler? RequestClose;
    public string? FilePath => _document?.FilePath;

    public MarkdownEditorView()
    {
        Styles.Add(new Assets.MarkdownEditorButtonStyles());
        _language = LocalizationService.Current;
        if (_language != null) _language.LanguageChanged += OnInterfaceLanguageChanged;
        _lifetimeToken = _lifetime.Token;
        InitializeComponent();
        Editor.Options.ConvertTabsToSpaces = true;
        Editor.Options.LineHeightFactor = 1.4;
        Editor.TextArea.LeftMargins.Add(new EditorLineNumberMargin());
        Editor.TextArea.TextView.Classes.Add("editor-text");
        Editor.Options.IndentationSize = 4;
        Editor.TextArea.IndentationStrategy = new MarkdownIndentationStrategy();
        Editor.TextChanged += OnTextChanged;
        Editor.TextArea.Caret.PositionChanged += OnCaretChanged;
        Editor.ContextMenu = CreateEditorMenu();
        _refreshTimer.Tick += OnRefresh;
        KeyDown += OnEditorKeyDown;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) => { e.DragEffects = DragDropEffects.None; e.Handled = true; });
        AddHandler(DragDrop.DropEvent, (_, e) => e.Handled = true);
        ActualThemeVariantChanged += OnThemeChanged;
        ApplyHighlighting();
        SetMode("Source");
    }

    public Task OpenAsync(string path) => OpenAsync(path, null);

    internal async Task OpenAsync(string path, Func<byte[], byte[], CancellationToken, Task>? writeArchive)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _loading = true;
        var (archivePath, key) = ArchivePathHelper.Parse(path);
        var fileName = writeArchive == null ? Path.GetFileName(path) : Path.GetFileName(key);
        TitleText.Text = DecodeDisplayPath(fileName);
        PathText.Text = DecodeDisplayPath(writeArchive == null ? path : $"{Path.GetFileName(archivePath)} / {key}");
        _isMarkdown = MarkdownDocument.IsMarkdown(fileName);
        MarkdownToolbar.IsVisible = _isMarkdown;
        TextFindButton.IsVisible = !_isMarkdown;
        Editor.Options.ConvertTabsToSpaces = _isMarkdown;
        Editor.TextArea.IndentationStrategy = _isMarkdown ? new MarkdownIndentationStrategy() : null;
        ApplyHighlighting();
        SetMode(_isMarkdown ? "Split" : "Source");
        ErrorBanner.IsVisible = false;
        UpdateChrome();
        try
        {
            var document = writeArchive == null
                ? await MarkdownDocument.OpenTextAsync(path, _lifetimeToken)
                : await MarkdownDocument.OpenArchiveAsync(path, writeArchive, _lifetimeToken);
            if (_disposed) return;
            _document = document;
            Editor.Document = new TextDocument(document.Text);
            _dirty = false;
            Editor.IsReadOnly = false;
            RefreshPreview();
            Editor.Focus();
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_disposed) ShowError(LocalizationText.Get("打开失败：{0}", ex.Message));
            // A failed read never becomes an editable empty document.
        }
        finally
        {
            _loading = false;
            if (!_disposed) UpdateChrome();
        }
    }

    private static string DecodeDisplayPath(string path)
    {
        if (!path.Contains('%')) return path;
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

    // Called from the main window's tunnel handler. Normal typing, Enter and Escape
    // continue to the editor/IME before the editor's bubble handler gets a chance to act.
    public void HandleWindowKeyDown(KeyEventArgs e)
    {
        if (_disposed || ConfirmOverlay.IsVisible) return;
        var shortcuts = Services.Impl.ShortcutService.Resolve();
        if (shortcuts.IsRecording) return;
        var inEditor = IsEditorInput(e.Source);
        var hasPrimary = e.KeyModifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);
        var allowUnmodified = !inEditor || hasPrimary || e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            || e.Key is >= Key.F1 and <= Key.F12;

        if (allowUnmodified && shortcuts.Matches(Services.ShortcutIds.EditorSaveAs, e))
        {
            e.Handled = true;
            _ = SaveAsync(saveAs: true);
            return;
        }
        if (allowUnmodified && shortcuts.Matches(Services.ShortcutIds.EditorSave, e))
        {
            e.Handled = true;
            _ = SaveAsync(saveAs: false);
            return;
        }
        if (allowUnmodified && shortcuts.Matches(Services.ShortcutIds.EditorClose, e))
        {
            e.Handled = true;
            _ = TryCloseAsync();
            return;
        }
        if (allowUnmodified && shortcuts.Matches(Services.ShortcutIds.EditorFind, e))
        {
            e.Handled = true;
            ShowSearch();
            return;
        }
        if (SearchBar.IsVisible && allowUnmodified && shortcuts.Matches(Services.ShortcutIds.EditorFindPrevious, e))
        {
            e.Handled = true;
            Find(backwards: true);
            return;
        }
        if (SearchBar.IsVisible && allowUnmodified && shortcuts.Matches(Services.ShortcutIds.EditorFindNext, e))
        {
            e.Handled = true;
            Find(backwards: false);
            return;
        }
        if (_isMarkdown && inEditor && allowUnmodified)
        {
            if (shortcuts.Matches(Services.ShortcutIds.EditorBold, e)) { e.Handled = true; ApplyFormat("Bold"); return; }
            if (shortcuts.Matches(Services.ShortcutIds.EditorItalic, e)) { e.Handled = true; ApplyFormat("Italic"); return; }
            if (shortcuts.Matches(Services.ShortcutIds.EditorLink, e)) { e.Handled = true; ApplyFormat("Link"); return; }
        }

        if (!hasPrimary || !inEditor) return;
        switch (e.Key)
        {
            case Key.Z:
                e.Handled = true;
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) Editor.Redo(); else Editor.Undo();
                break;
            case Key.Y when !OperatingSystem.IsMacOS():
                e.Handled = true;
                Editor.Redo();
                break;
            case Key.A:
                e.Handled = true;
                Editor.SelectAll();
                break;
            case Key.C:
                e.Handled = true;
                Editor.Copy();
                break;
            case Key.X:
                e.Handled = true;
                Editor.Cut();
                break;
            case Key.V:
                e.Handled = true;
                Editor.Paste();
                break;
        }
    }

    private bool IsEditorInput(object? source)
    {
        for (var visual = source as Visual; visual != null; visual = visual.GetVisualParent())
            if (ReferenceEquals(visual, Editor)) return true;
        return false;
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (ConfirmOverlay.IsVisible) _closeChoice?.TrySetResult(CloseChoice.Cancel);
            else if (SearchBar.IsVisible) HideSearch();
            else _ = TryCloseAsync();
        }
        // Do not let unhandled shortcuts reach the file manager (including its demo shortcut).
        e.Handled = true;
    }

    public Task<bool> SaveAsync(bool saveAs = false)
    {
        if (_disposed || _document == null) return Task.FromResult(false);
        if (_saving) return _saveTask ?? Task.FromResult(false);
        _saving = true;
        _saveTask = SaveCoreAsync(saveAs);
        return _saveTask;
    }

    private async Task<bool> SaveCoreAsync(bool saveAs)
    {
        var document = _document!;
        var text = Editor.Text;
        ErrorBanner.IsVisible = false;
        UpdateChrome();
        try
        {
            MarkdownDocument saved;
            if (saveAs)
            {
                var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
                if (storage?.CanSave != true) throw new IOException(LocalizationText.Get("当前环境不支持选择保存位置。"));
                var extension = Path.GetExtension(document.Name);
                var file = await storage.SaveAuthorizedFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = LocalizationText.Get("ui.286"),
                    SuggestedFileName = document.Name,
                    DefaultExtension = extension.TrimStart('.'),
                    ShowOverwritePrompt = true,
                    FileTypeChoices = extension.Length == 0 ? null : [new FilePickerFileType(extension) { Patterns = ["*" + extension] }]
                });
                if (file == null) return false;
                using (file)
                {
                    var path = file.TryGetLocalPath() ?? throw new IOException(LocalizationText.Get("请选择本地文件路径。"));
                    saved = await document.SaveCopyAsync(path, text, _lifetimeToken);
                }
            }
            else saved = await document.SaveAsync(text, _lifetimeToken);
            if (!saved.IsArchiveEntry && App.Services?.GetService(typeof(HomeWorkspaceService)) is HomeWorkspaceService homeWorkspace)
                await homeWorkspace.RecordFileModifiedAsync(saved.FilePath);
            if (_disposed) return true;
            _document = saved;
            // Edits made while disk I/O was in flight remain dirty; only the captured text was saved.
            _dirty = !string.Equals(Editor.Text, saved.Text, StringComparison.Ordinal);
            if (!saved.IsArchiveEntry)
            {
                TitleText.Text = DecodeDisplayPath(saved.Name);
                PathText.Text = DecodeDisplayPath(saved.FilePath);
            }
            RefreshPreview();
            return true;
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            if (!_disposed) ShowError(LocalizationText.Get("保存失败：{0}", ex.Message));
            return false;
        }
        finally
        {
            _saving = false;
            if (!_disposed) UpdateChrome();
        }
    }

    public Task<bool> TryCloseAsync()
    {
        if (_disposed) return Task.FromResult(true);
        if (_closeTask is { IsCompleted: false }) return _closeTask;
        return _closeTask = CloseCoreAsync();
    }

    private async Task<bool> CloseCoreAsync()
    {
        Editor.ContextMenu?.Close();
        _headingMenu?.Close();
        if (_saveTask is { IsCompleted: false } && !await _saveTask) return false;
        if (_disposed) return true;
        if (_document != null && !string.Equals(Editor.Text, _document.Text, StringComparison.Ordinal))
        {
            _closeChoice = new TaskCompletionSource<CloseChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
            EditorLayout.IsEnabled = false;
            ConfirmOverlay.IsVisible = true;
            CancelCloseButton.Focus();
            CloseChoice choice;
            try { choice = await _closeChoice.Task; }
            finally
            {
                _closeChoice = null;
                ConfirmOverlay.IsVisible = false;
                EditorLayout.IsEnabled = true;
            }
            if (_disposed) return true;
            if (choice == CloseChoice.Cancel) { Editor.Focus(); return false; }
            if (choice == CloseChoice.Save)
            {
                // Do not accept further input between "save and close" and its completion.
                EditorLayout.IsEnabled = false;
                try { if (!await SaveAsync()) return false; }
                finally { if (!_disposed) EditorLayout.IsEnabled = true; }
            }
        }
        Dispose();
        IsVisible = false;
        RequestClose?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorBanner.IsVisible = true;
    }

    private void OnTextChanged(object? sender, EventArgs e)
    {
        if (_disposed || _loading || _document == null) return;
        _dirty = true;
        UpdateChrome();
        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    private void OnRefresh(object? sender, EventArgs e)
    {
        _refreshTimer.Stop();
        if (_disposed || _document == null) return;
        RefreshPreview();
        UpdateChrome();
    }

    private void RefreshPreview()
    {
        if (_document == null || _disposed) return;
        var text = Editor.Text;
        _dirty = !string.Equals(text, _document.Text, StringComparison.Ordinal);
        if (_mode != "Source") Preview.SetDocument(text, _document.FilePath);
    }

    private void UpdateChrome()
    {
        SaveButton.IsEnabled = !_saving && _document != null;
        SaveButton.Classes.Set("dirty", _dirty);
        DirtyIndicator.IsVisible = _dirty;
        SaveAsButton.IsEnabled = !_saving && _document != null;
        FormatTools.IsEnabled = _document != null;
        TextFindButton.IsEnabled = _document != null;
        if (_document != null)
        {
            var lineEnding = _document.NewLine == "\r\n" ? "CRLF" : _document.NewLine == "\r" ? "CR" : "LF";
            StatusText.Text = $"{LocalizationText.Get(_saving ? "正在保存…" : _dirty ? "未保存" : "已保存")}  ·  {_document.EncodingName}  ·  {lineEnding}  ·  {LocalizationText.Get("{0} 行", Editor.Document.LineCount.ToString("N0", _language?.Culture))}";
        }
        else StatusText.Text = _loading ? LocalizationText.Get("正在读取…") : LocalizationText.Get("未打开可编辑的文档");
        OnCaretChanged(this, EventArgs.Empty);
    }

    private void OnCaretChanged(object? sender, EventArgs e) =>
        CaretText.Text = LocalizationText.Get("第 {0} 行，第 {1} 列", Editor.TextArea.Caret.Line, Editor.TextArea.Caret.Column);

    private void SetMode(string mode)
    {
        _mode = mode;
        SourcePane.IsVisible = mode != "Preview";
        PreviewPane.IsVisible = mode != "Source";
        Divider.IsVisible = DividerLine.IsVisible = mode == "Split";
        SourcePane.Classes.Set("split", mode == "Split");
        Grid.SetColumnSpan(SourcePane, mode == "Source" ? 3 : 1);
        Grid.SetColumn(PreviewPane, mode == "Preview" ? 0 : 2);
        Grid.SetColumnSpan(PreviewPane, mode == "Preview" ? 3 : 1);
        SourceMode.IsChecked = mode == "Source";
        SplitMode.IsChecked = mode == "Split";
        PreviewMode.IsChecked = mode == "Preview";
        RefreshPreview();
    }

    private void ApplyFormat(string action)
    {
        if (_document == null || _disposed || ConfirmOverlay.IsVisible) return;
        if (_mode == "Preview") SetMode("Split");
        MarkdownEditing.Apply(Editor, action, _document.NewLine);
    }

    private ContextMenu CreateEditorMenu()
    {
        var menu = new ContextMenu();
        void Item(string title, Action action)
        {
            var item = new MenuItem { Header = LocalizationText.Get(title) };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Item("撤销", () => Editor.Undo());
        Item("重做", () => Editor.Redo());
        menu.Items.Add(new Separator());
        Item("剪切", Editor.Cut);
        Item("复制", Editor.Copy);
        Item("粘贴", Editor.Paste);
        Item("全选", Editor.SelectAll);
        menu.Items.Add(new Separator());
        Item("行内代码", () => ApplyFormat("Code"));
        Item("删除线", () => ApplyFormat("Strike"));
        Item("分隔线", () => ApplyFormat("Rule"));
        return menu;
    }

    private void ShowSearch()
    {
        if (_document == null) return;
        if (_mode == "Preview") SetMode("Split");
        SearchBar.IsVisible = true;
        FindText.Focus();
        FindText.SelectAll();
    }

    private void HideSearch()
    {
        SearchBar.IsVisible = false;
        Editor.Focus();
    }

    private StringComparison SearchComparison => MatchCase.IsChecked == true
        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private void Find(bool backwards)
    {
        var query = FindText.Text ?? string.Empty;
        var text = Editor.Text;
        if (query.Length == 0) { SearchMessage.Text = LocalizationText.Get("请输入查找内容"); return; }
        int index;
        if (backwards)
        {
            var start = Math.Min(Editor.SelectionStart - 1, text.Length - 1);
            index = start >= 0 ? text.LastIndexOf(query, start, SearchComparison) : -1;
            if (index < 0) index = text.LastIndexOf(query, SearchComparison);
        }
        else
        {
            index = text.IndexOf(query, Math.Min(Editor.SelectionStart + Editor.SelectionLength, text.Length), SearchComparison);
            if (index < 0) index = text.IndexOf(query, SearchComparison);
        }
        if (index < 0) { SearchMessage.Text = LocalizationText.Get("未找到"); return; }
        Editor.CaretOffset = index + query.Length;
        Editor.SelectionStart = index;
        Editor.SelectionLength = query.Length;
        Editor.ScrollToLine(Editor.Document.GetLineByOffset(index).LineNumber);
        SearchMessage.Text = LocalizationText.Get("已定位（到末尾后循环查找）");
    }

    private void OnReplace(object? sender, RoutedEventArgs e)
    {
        if (_document == null || Editor.IsReadOnly) return;
        var query = FindText.Text ?? string.Empty;
        if (query.Length == 0) return;
        if (string.Equals(Editor.SelectedText, query, SearchComparison))
            MarkdownEditing.ReplaceSelection(Editor, (ReplaceText.Text ?? string.Empty).ReplaceLineEndings(_document.NewLine));
        Find(false);
    }

    private void OnReplaceAll(object? sender, RoutedEventArgs e)
    {
        if (_document == null || Editor.IsReadOnly) return;
        var query = FindText.Text ?? string.Empty;
        if (query.Length == 0) return;
        var text = Editor.Text;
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
            var replacement = (ReplaceText.Text ?? string.Empty).ReplaceLineEndings(_document.NewLine);
            Editor.Document.Replace(0, text.Length, text.Replace(query, replacement, SearchComparison));
        }
        SearchMessage.Text = LocalizationText.Get("已替换 {0} 处", count);
    }

    private void OnInterfaceLanguageChanged()
    {
        if (_disposed) return;
        UpdateChrome();
        Editor.ContextMenu?.Close();
        Editor.ContextMenu = CreateEditorMenu();
        _headingMenu?.Close();
        _headingMenu = null;
        RefreshPreview();
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyHighlighting();
    private void ApplyHighlighting() => Editor.SyntaxHighlighting =
        _isMarkdown ? MarkdownHighlighting.Create(ActualThemeVariant == ThemeVariant.Dark) : null;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_language != null) _language.LanguageChanged -= OnInterfaceLanguageChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _refreshTimer.Stop();
        _refreshTimer.Tick -= OnRefresh;
        Editor.TextChanged -= OnTextChanged;
        Editor.TextArea.Caret.PositionChanged -= OnCaretChanged;
        ActualThemeVariantChanged -= OnThemeChanged;
        _closeChoice?.TrySetResult(CloseChoice.Cancel);
        Preview.Clear();
        Editor.ContextMenu?.Close();
        _headingMenu?.Close();
        _headingMenu = null;
        Editor.Document = new TextDocument();
        _document = null;
    }

    private async void OnSave(object? sender, RoutedEventArgs e) => await SaveAsync();
    private async void OnSaveAs(object? sender, RoutedEventArgs e) => await SaveAsync(true);
    private async void OnClose(object? sender, RoutedEventArgs e) => await TryCloseAsync();
    private void OnUndo(object? sender, RoutedEventArgs e) => Editor.Undo();
    private void OnRedo(object? sender, RoutedEventArgs e) => Editor.Redo();
    private void OnFormat(object? sender, RoutedEventArgs e) { if (sender is Button { Tag: string action }) ApplyFormat(action); }
    private void OnMode(object? sender, RoutedEventArgs e) { if (sender is ToggleButton { Tag: string mode }) SetMode(mode); }
    private void OnFind(object? sender, RoutedEventArgs e) => ShowSearch();
    private void OnHideSearch(object? sender, RoutedEventArgs e) => HideSearch();
    private void OnFindNext(object? sender, RoutedEventArgs e) => Find(false);
    private void OnFindPrevious(object? sender, RoutedEventArgs e) => Find(true);
    private void OnCancelClose(object? sender, RoutedEventArgs e) => _closeChoice?.TrySetResult(CloseChoice.Cancel);
    private void OnDiscardClose(object? sender, RoutedEventArgs e) => _closeChoice?.TrySetResult(CloseChoice.Discard);
    private void OnSaveAndClose(object? sender, RoutedEventArgs e) => _closeChoice?.TrySetResult(CloseChoice.Save);
    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Find(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
    }

    private void OnHeadingMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        _headingMenu?.Close();
        var menu = new ContextMenu();
        _headingMenu = menu;
        for (var level = 1; level <= 6; level++)
        {
            var action = $"H{level}";
            var item = new MenuItem { Header = LocalizationText.Get("{0} 级标题", level) };
            item.Click += (_, _) => ApplyFormat(action);
            menu.Items.Add(item);
        }
        menu.Open(button);
    }
}
