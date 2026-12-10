using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using MacExplorer.Services.Preview;

namespace MacExplorer.Views;

internal partial class DiffPreviewView : UserControl
{
    private readonly Pane _before;
    private readonly Pane _after;
    private bool _syncingScroll;
    private bool _gitStyle;

    public DiffPreviewView()
    {
        InitializeComponent();
        _before = ConfigurePane(Editor);
        _after = ConfigurePane(AfterEditor);
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
    }

    private Pane ConfigurePane(TextEditor editor)
    {
        var pane = new Pane(this, editor);
        editor.Options.CutCopyWholeLine = false;
        editor.Options.AllowScrollBelowDocument = false;
        editor.Options.LineHeightFactor = 1.45;
        editor.TextArea.TextView.LineTransformers.Add(pane);
        editor.TextArea.TextView.BackgroundRenderers.Add(pane);
        editor.TextArea.LeftMargins.Add(pane.Gutter);
        // The default command normalizes newlines; projected rows also contain alignment padding.
        editor.TextArea.CommandBindings.Insert(0, new RoutedCommandBinding(ApplicationCommands.Copy,
            (_, _) => CopyOriginalText(pane), (_, e) => { e.CanExecute = editor.SelectionLength > 0; e.Handled = true; }));
        return pane;
    }

    internal void SetDocument(DiffPreviewDocument document)
    {
        _syncingScroll = true;
        try
        {
            SetGitStyle(false);
            var comparison = document.Comparison;
            var sideBySide = comparison != null;
            BeforeHeader.IsVisible = AfterHeader.IsVisible = Divider.IsVisible = AfterEditor.IsVisible = sideBySide;
            Grid.SetColumnSpan(Editor, sideBySide ? 1 : 3);
            _before.SetLines(comparison?.Before, null, document.Lines);
            _after.SetLines(comparison?.After, null, []);
            Editor.Document = new TextDocument(comparison == null ? document.Text : DiffComparison.Project(comparison.Before));
            AfterEditor.Document = new TextDocument(comparison == null ? "" : DiffComparison.Project(comparison.After));
            Editor.ScrollToHome();
            AfterEditor.ScrollToHome();
        }
        finally { _syncingScroll = false; }
    }

    internal void SetGitDocument(DiffPreviewDocument document, bool unified)
    {
        _syncingScroll = true;
        try
        {
            SetGitStyle(true);
            if (!unified && document.Comparison is { } rawComparison)
            {
                var comparison = rawComparison.WithoutFileHeaders();
                if (comparison.Before.Length == 0) comparison = rawComparison;
                BeforeHeader.IsVisible = AfterHeader.IsVisible = Divider.IsVisible = AfterEditor.IsVisible = true;
                Grid.SetColumnSpan(Editor, 1);
                _before.SetLines(comparison.Before, null, document.Lines);
                _after.SetLines(comparison.After, null, []);
                Editor.Document = new TextDocument(DiffComparison.Project(comparison.Before));
                AfterEditor.Document = new TextDocument(DiffComparison.Project(comparison.After));
            }
            else
            {
                var unifiedLines = DiffComparison.CreateUnified(document.Text, document.Lines, hideFileHeaders: true);
                BeforeHeader.IsVisible = AfterHeader.IsVisible = Divider.IsVisible = AfterEditor.IsVisible = false;
                Grid.SetColumnSpan(Editor, 3);
                _before.SetLines(null, unifiedLines, document.Lines);
                _after.SetLines(null, null, []);
                Editor.Document = new TextDocument(unifiedLines != null
                    ? DiffComparison.ProjectUnified(unifiedLines)
                    : document.Text);
                AfterEditor.Document = new TextDocument();
            }
            Editor.ScrollToHome();
            AfterEditor.ScrollToHome();
        }
        finally { _syncingScroll = false; }
    }

    private void SetGitStyle(bool enabled)
    {
        if (_gitStyle == enabled) return;
        _gitStyle = enabled;
        Editor.Classes.Set("git-compact", enabled);
        AfterEditor.Classes.Set("git-compact", enabled);
    }

    internal void SetLabels(string before, string after)
    {
        BeforeLabel.Text = before;
        AfterLabel.Text = after;
    }

    internal void Clear()
    {
        _syncingScroll = true;
        try
        {
            _before.SetLines(null, null, []);
            _after.SetLines(null, null, []);
            Editor.Document = new TextDocument();
            AfterEditor.Document = new TextDocument();
        }
        finally { _syncingScroll = false; }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnThemeChanged;
        Editor.TextArea.TextView.ScrollOffsetChanged += OnBeforeScroll;
        AfterEditor.TextArea.TextView.ScrollOffsetChanged += OnAfterScroll;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeChanged;
        Editor.TextArea.TextView.ScrollOffsetChanged -= OnBeforeScroll;
        AfterEditor.TextArea.TextView.ScrollOffsetChanged -= OnAfterScroll;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnBeforeScroll(object? sender, EventArgs e) => SyncScroll(Editor, AfterEditor);
    private void OnAfterScroll(object? sender, EventArgs e) => SyncScroll(AfterEditor, Editor);

    private void SyncScroll(TextEditor source, TextEditor target)
    {
        if (_syncingScroll || _before.Lines == null) return;
        _syncingScroll = true;
        try
        {
            var scroll = (IScrollable)target.TextArea.TextView;
            scroll.Offset = new Vector(scroll.Offset.X, source.TextArea.TextView.VerticalOffset);
        }
        finally { _syncingScroll = false; }
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        foreach (var pane in new[] { _before, _after })
        {
            pane.Editor.TextArea.TextView.Redraw();
            pane.Gutter.InvalidateVisual();
        }
    }

    private async void CopyOriginalText(Pane pane)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var editor = pane.Editor;
        var text = editor.SelectedText;
        if (pane.Lines is { } lines)
        {
            var start = editor.Document.GetLocation(editor.SelectionStart);
            var end = editor.Document.GetLocation(editor.SelectionStart + editor.SelectionLength);
            text = DiffComparison.Copy(lines, start.Line - 1, start.Column - 1, end.Line - 1, end.Column - 1);
        }
        else if (pane.UnifiedLines is { } unified)
        {
            var start = editor.Document.GetLocation(editor.SelectionStart);
            var end = editor.Document.GetLocation(editor.SelectionStart + editor.SelectionLength);
            text = DiffComparison.CopyUnified(unified, start.Line - 1, start.Column - 1, end.Line - 1, end.Column - 1);
        }
        try { await clipboard.SetTextAsync(text); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Diff preview copy failed: {ex}"); }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.KeyModifiers != command) return;
        var editor = AfterEditor.IsKeyboardFocusWithin ? AfterEditor : Editor;
        if (e.Key == Key.C) { editor.Copy(); e.Handled = true; }
        else if (e.Key == Key.A) { editor.SelectAll(); e.Handled = true; }
    }

    private IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

    private sealed class Pane : DocumentColorizingTransformer, IBackgroundRenderer
    {
        private readonly DiffPreviewView _owner;
        private DiffLineKind[] _rawKinds = [];
        internal TextEditor Editor { get; }
        internal DiffPaneLine?[]? Lines { get; private set; }
        internal DiffUnifiedLine[]? UnifiedLines { get; private set; }
        internal NumberMargin Gutter { get; }
        public KnownLayer Layer => KnownLayer.Background;

        internal Pane(DiffPreviewView owner, TextEditor editor)
        {
            _owner = owner;
            Editor = editor;
            Gutter = new NumberMargin(owner, this) { Margin = new Thickness(0, 0, 8, 0) };
        }

        internal void SetLines(DiffPaneLine?[]? lines, DiffUnifiedLine[]? unifiedLines, DiffLineKind[] rawKinds)
        {
            Lines = lines;
            UnifiedLines = unifiedLines;
            _rawKinds = rawKinds;
            Gutter.IsVisible = lines != null || unifiedLines != null;
            Gutter.InvalidateMeasure();
            Gutter.InvalidateVisual();
        }

        internal DiffLineKind Kind(int index)
        {
            if (Lines != null)
                return index >= 0 && index < Lines.Length ? Lines[index]?.Kind ?? DiffLineKind.Context : DiffLineKind.Context;
            if (UnifiedLines != null)
                return index >= 0 && index < UnifiedLines.Length ? UnifiedLines[index].Kind : DiffLineKind.Context;
            return index >= 0 && index < _rawKinds.Length ? _rawKinds[index] : DiffLineKind.Context;
        }

        internal bool IsEmptyPadding(int index) => Lines != null && index >= 0 && index < Lines.Length && Lines[index] == null;

        protected override void ColorizeLine(DocumentLine line)
        {
            if (line.Length == 0) return;
            var kind = Kind(line.LineNumber - 1);
            var key = _owner._gitStyle
                ? kind switch
                {
                    DiffLineKind.Hunk or DiffLineKind.Header => "TextMutedBrush",
                    _ => "TextPrimaryBrush"
                }
                : kind switch
                {
                    DiffLineKind.Added => "SuccessBrush",
                    DiffLineKind.Removed => "DangerBrush",
                    DiffLineKind.Header or DiffLineKind.Hunk => "AccentBrush",
                    _ => "TextPrimaryBrush"
                };
            if (_owner.Brush(key) is { } brush)
                ChangeLinePart(line.Offset, line.EndOffset, element => element.TextRunProperties.SetForegroundBrush(brush));
        }

        public void Draw(TextView textView, DrawingContext context)
        {
            if (!textView.VisualLinesValid) return;
            if (!_owner._gitStyle && Lines == null) return;
            var count = Lines?.Length ?? UnifiedLines?.Length ?? _rawKinds.Length;
            foreach (var visual in textView.VisualLines)
            {
                var index = visual.FirstDocumentLine.LineNumber - 1;
                if (index < 0 || index >= count) continue;
                var kind = Kind(index);
                var rect = new Rect(0, visual.VisualTop - textView.VerticalOffset, textView.Bounds.Width, visual.Height);
                if (_owner._gitStyle)
                {
                    var bgKey = kind switch
                    {
                        DiffLineKind.Added => "DiffAddedBgBrush",
                        DiffLineKind.Removed => "DiffRemovedBgBrush",
                        DiffLineKind.Hunk => "DiffHunkBgBrush",
                        _ => IsEmptyPadding(index) ? "DiffEmptyBgBrush" : null
                    };
                    if (bgKey != null && _owner.Brush(bgKey) is { } bg)
                        context.FillRectangle(bg, rect);
                }
                else
                {
                    var key = kind switch
                    {
                        DiffLineKind.Added => "SuccessBrush",
                        DiffLineKind.Removed => "DangerBrush",
                        _ => IsEmptyPadding(index) ? "TextMutedBrush" : null
                    };
                    if (key == null || _owner.Brush(key) is not { } brush) continue;
                    using var opacity = context.PushOpacity(0.08);
                    context.FillRectangle(brush, rect);
                }
            }
        }
    }
}
