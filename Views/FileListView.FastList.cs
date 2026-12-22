using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using MacExplorer.Controls;

namespace MacExplorer.Views;

public partial class FileListView
{
    private readonly FileNameTypeAhead _typeAhead = new();
    private bool _typeAheadShortcut;
    private string? _fastFocusedPath;
    private IReadOnlyList<FileSystemEntry>? _fastSourceEntries;
    private IReadOnlyList<FileGroup>? _fastSourceGroups;
    private IReadOnlyList<FileTreeRow>? _fastSourceTreeRows;
    private ViewMode? _fastSourceMode;
    private bool _fastSourceUsesTree;
    private string? _fastRowsPath;
    private bool FastListActive => FastList.IsVisible;

    private void InitializeFastFileList()
    {
        BindTypeAhead(FastList);
        FastList.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(FastList).Properties.IsLeftButtonPressed
                && ViewModel?.ViewMode == ViewMode.Tree
                && FastList.TreeDisclosureIndexAt(e.GetPosition(FastList)) is var treeIndex and >= 0)
            {
                var state = FastList.TreeRowAt(treeIndex)!.Value;
                if (state.HasError) _ = ViewModel.RetryTreeDirectoryAsync(state.Entry);
                else _ = ViewModel.ToggleTreeDirectoryAsync(state.Entry);
                e.Handled = true;
                return;
            }
            if (e.Handled || FastList.EntryAt(e.GetPosition(FastList), contentOnly: FastList.IsGrid) is not { } entry) return;
            _fastFocusedPath = entry.FullPath;
            if (e.ClickCount == 2 && e.GetCurrentPoint(FastList).Properties.IsLeftButtonPressed)
            {
                OpenEntryFromGesture(entry);
                e.Handled = true;
                return;
            }
            HandleEntryPointerPressed(FastList, entry, e);
        };
        FastList.PointerMoved += OnItemPointerMoved;
        FastList.PointerReleased += OnItemPointerReleased;
        FastList.ViewportChanged += PositionFastRenameEditor;
    }

    private void BindTypeAhead(Control list)
    {
        list.AddHandler(KeyDownEvent, (_, e) =>
        {
            var hasModifier = (e.KeyModifiers & (KeyModifiers.Meta | KeyModifiers.Control | KeyModifiers.Alt)) != 0;
            var matchesUnmodifiedShortcut = !hasModifier && Shortcuts.Definitions.Any(d =>
                d.IsEditable && (d.Scope & ShortcutScope.Browser) != 0
                && d.Id is not (ShortcutIds.Rename or ShortcutIds.Open or ShortcutIds.Preview or ShortcutIds.Delete or ShortcutIds.UpKey)
                && Shortcuts.Matches(d.Id, e));
            _typeAheadShortcut = hasModifier || matchesUnmodifiedShortcut;
            if (_typeAheadShortcut || e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End
                or Key.PageUp or Key.PageDown or Key.Escape or Key.Enter or Key.Space)
                _typeAhead.Reset();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        list.AddHandler(KeyUpEvent, (_, _) => _typeAheadShortcut = false, RoutingStrategies.Tunnel, handledEventsToo: true);
        list.AddHandler(PointerPressedEvent, (_, _) => _typeAhead.Reset(), RoutingStrategies.Tunnel, handledEventsToo: true);
        list.LostFocus += (_, _) =>
        {
            _typeAhead.Reset();
            _typeAheadShortcut = false;
        };
        list.TextInput += (_, e) =>
        {
            var sourceRows = IsGalleryVisible ? GetGalleryRows() : FastList.Rows;
            if (!list.IsKeyboardFocusWithin || !list.IsEffectivelyVisible || _typeAheadShortcut || Shortcuts.IsRecording
                || _renameEditor != null || HasOpenHeaderPopup || _openMenu?.IsOpen == true
                || ViewModel is not { IsDirectoryLoading: false } vm
                || (!IsGalleryVisible && (_fastRowsPath != vm.CurrentPath || FastList.IsLoading))
                || sourceRows.Count == 0
                || string.IsNullOrWhiteSpace(e.Text) || e.Text.Any(char.IsControl)) return;

            var current = IsGalleryVisible ? GalleryStrip.SelectedIndex : CurrentFastRowIndex();
            var index = _typeAhead.Find(sourceRows, current, e.Text, Environment.TickCount64);
            if (index >= 0)
            {
                if (IsGalleryVisible) SelectGalleryItem(index);
                else FocusFastRow(index);
            }
            e.Handled = true;
        };
    }

    internal void RequestFileListFocus()
    {
        if (TopLevel.GetTopLevel(this) is MainWindow owner)
            owner.RequestFileListFocus(this);
        else
            Dispatcher.UIThread.Post(() => TryFocusFileItems(), DispatcherPriority.Input);
    }

    internal bool TryFocusFileItems()
    {
        if (VisualRoot == null || !IsEffectivelyVisible || !IsEffectivelyEnabled
            || HasOpenHeaderPopup || _openMenu?.IsOpen == true || _renameEditor != null)
            return false;
        if (IsColumnViewVisible && _columnsView != null && ViewModel != null)
            return _columnsView.FocusColumn(ViewModel.ActiveColumnIndex, scrollIntoView: false);
        if (IsGalleryVisible && GalleryStrip.IsEffectivelyVisible)
            return GalleryStrip.Focus();
        if (FastListActive && FastList.IsEffectivelyVisible)
        {
            if (ViewModel?.SelectedEntries.LastOrDefault() is { } selected
                && !ViewModel.SelectedEntries.Any(entry => entry.FullPath == _fastFocusedPath))
                _fastFocusedPath = FastList.KeyboardFocusPath = selected.FullPath;
            return FastList.Focus();
        }
        return Focus();
    }

    private int CurrentFastRowIndex()
    {
        var current = _fastFocusedPath == null ? -1 : FastList.IndexOfPath(_fastFocusedPath);
        return current < 0 && ViewModel?.SelectedEntries.LastOrDefault() is { } selected
            ? FastList.IndexOf(selected) : current;
    }

    private void SyncFastListRows(bool force = false)
    {
        if (!FastListActive || ViewModel is not { } vm)
        {
            _fastSourceEntries = null;
            _fastSourceGroups = null;
            _fastSourceTreeRows = null;
            _fastSourceMode = null;
            _fastSourceUsesTree = false;
            _fastRowsPath = null;
            if (FastList.Rows.Count > 0) FastList.SetRows([]);
            UpdateFastListLoading();
            return;
        }
        var groups = vm.GroupField == GroupField.None ? null : vm.Groups;
        var useTree = vm.ViewMode == ViewMode.Tree && vm.IsTreeExpansionEnabled;
        var entriesChanged = force || !ReferenceEquals(_fastSourceEntries, vm.Entries);
        var treeChanged = useTree && !ReferenceEquals(_fastSourceTreeRows, vm.TreeRows);
        var modeChanged = _fastSourceMode != vm.ViewMode;
        var rowsStructureChanged = entriesChanged || treeChanged || _fastSourceUsesTree != useTree
            || !ReferenceEquals(_fastSourceGroups, groups);
        if (rowsStructureChanged)
        {
            _fastSourceEntries = vm.Entries;
            _fastSourceGroups = groups;
            _fastSourceTreeRows = useTree ? vm.TreeRows : null;
            _fastSourceMode = vm.ViewMode;
            _fastSourceUsesTree = useTree;
            if (entriesChanged) _fastRowsPath = vm.CurrentPath;
            if (useTree)
                FastList.SetTreeRows(vm.TreeRows,
                    vm.TreeGroups.Select(group => new FastFileListGroup(group.Name, group.VisibleCount, group.DirectCount)).ToArray());
            else if (groups == null) FastList.SetRows(vm.Entries);
            else FastList.SetRows(groups.SelectMany(group => group.Entries).ToArray(),
                groups.Select(group => new FastFileListGroup(group.Name, group.Entries.Count)).ToArray());
            QueueGalleryRefresh();
        }
        else if (modeChanged)
        {
            _fastSourceMode = vm.ViewMode;
            QueueGalleryRefresh();
        }
        UpdateFastListLoading();
        PositionFastRenameEditor();
    }

    private void UpdateFastListLoading()
    {
        var vm = ViewModel;
        var loading = vm != null && (vm.IsDirectoryLoading
            || vm.IsLoading && (vm.Entries.Count == 0 || _fastRowsPath != vm.CurrentPath));
        if (FastListActive && loading && !FastList.IsLoading)
        {
            CancelActiveRename();
            if (_fastRowsPath != vm?.CurrentPath) vm?.ClearSelection();
        }
        FastList.IsLoading = loading;
        FileScroll.IsHitTestVisible = !(vm?.IsDirectoryLoading == true || FastListActive && loading);
    }

    private FileSystemEntry? EntryAtPointer(PointerEventArgs e)
        => FastListActive && (IsWithinVisual(e.Source as Visual, FastList)
            || e.Source?.GetType().FullName == "Avalonia.Controls.Primitives.LightDismissOverlayLayer")
            ? FastList.EntryAt(e.GetPosition(FastList))
            : null;

    private void HandleFastListNavigation(KeyEventArgs e)
    {
        if (!FastListActive || IsGalleryVisible || FastList.IsLoading || ViewModel == null || e.Handled || IsTextInputSource(e.Source)
            || (e.KeyModifiers & (KeyModifiers.Meta | KeyModifiers.Control | KeyModifiers.Alt)) != 0
            || FastList.Rows.Count == 0) return;
        var current = CurrentFastRowIndex();
        if (ViewModel.ViewMode == ViewMode.Tree && current >= 0 && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            var row = FastList.TreeRowAt(current);
            if (row is { } treeRow && e.Key == Key.Right)
            {
                if (treeRow.CanExpand && !treeRow.IsExpanded) _ = ViewModel.ExpandTreeDirectoryAsync(treeRow.Entry);
                else if (treeRow.IsExpanded && current + 1 < FastList.Rows.Count
                         && FastList.TreeRowAt(current + 1)?.Depth > treeRow.Depth)
                    FocusFastRow(current + 1);
                e.Handled = true;
                return;
            }
            if (row is { } leftRow && e.Key == Key.Left)
            {
                if (leftRow.IsExpanded) ViewModel.CollapseTreeDirectory(leftRow.Entry);
                else
                    for (var i = current - 1; i >= 0; i--)
                        if (FastList.TreeRowAt(i)?.Depth == leftRow.Depth - 1)
                        {
                            FocusFastRow(i);
                            break;
                        }
                e.Handled = true;
                return;
            }
        }
        var page = Math.Max(1, (int)(FastList.Viewport.Height / FastList.ItemHeight) - 1);
        var next = e.Key switch
        {
            Key.Up => current < 0 ? 0 : FastList.MoveVertical(current, -1),
            Key.Down => current < 0 ? 0 : FastList.MoveVertical(current, 1),
            Key.Left when FastList.IsGrid => current < 0 ? 0 : current - 1,
            Key.Right when FastList.IsGrid => current < 0 ? 0 : current + 1,
            Key.Home => 0,
            Key.End => FastList.Rows.Count - 1,
            Key.PageUp => current < 0 ? 0 : FastList.MoveVertical(current, -page),
            Key.PageDown => current < 0 ? 0 : FastList.MoveVertical(current, page),
            _ => -1
        };
        if (e.Key is not (Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
            && !(FastList.IsGrid && e.Key is Key.Left or Key.Right)) return;
        FocusFastRow(Math.Clamp(next, 0, FastList.Rows.Count - 1), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        e.Handled = true;
    }

    private void FocusFastRow(int index, bool extendSelection = false)
    {
        if (ViewModel == null || index < 0 || index >= FastList.Rows.Count) return;
        CancelSlowRename();
        var entry = FastList.Rows[index];
        _fastFocusedPath = entry.FullPath;
        FastList.KeyboardFocusPath = entry.FullPath;
        FastList.Focus(NavigationMethod.Directional);
        ViewModel.SelectEntry(entry, shiftKey: extendSelection);
        FastList.ScrollToEntry(entry);
        FastList.InvalidateVisual();
    }

    private void BeginFastRename(FileSystemEntry entry)
    {
        if (!FastList.ScrollToEntry(entry)) return;
        if (FastListHost.Offset.X > 0)
            FastListHost.Offset = new Vector(0, FastListHost.Offset.Y);
        var isGrid = FastList.IsGrid;
        var editor = new TextBox
        {
            Text = entry.Name,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(5, 0),
            AcceptsReturn = false,
            TextAlignment = isGrid ? TextAlignment.Center : TextAlignment.Left,
            TextWrapping = isGrid ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(editor, isGrid ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden);
        ScrollViewer.SetVerticalScrollBarVisibility(editor, isGrid ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Disabled);
        AppTypography.BindFontSize(editor, isGrid ? AppTypography.Label : AppTypography.Body);
        if (!isGrid)
            editor.Bind(HeightProperty, editor.GetResourceObservable("TypographyInlineEditorHeight"));
        editor.Bind(TextBox.FontWeightProperty, editor.GetResourceObservable("FontWeightRegular"));
        editor.Classes.Add("inline-rename-editor");
        editor.Classes.Set("bordered", isGrid);
        editor.TextChanged += (_, _) =>
        {
            if (ReferenceEquals(_renameEditor, editor))
                PositionFastRenameEditor();
        };
        editor.TemplateApplied += (_, e) =>
        {
            if (!ReferenceEquals(_renameEditor, editor)) return;
            _renameTextPresenter = e.NameScope.Find<TextPresenter>("PART_TextPresenter");
            if (_renameTextPresenter != null)
            {
                _renameTextPresenter.PropertyChanged += (_, args) =>
                {
                    if (args.Property == TextPresenter.PreeditTextProperty && ReferenceEquals(_renameEditor, editor))
                        PositionFastRenameEditor();
                };
            }
            PositionFastRenameEditor();
        };
        _renameEditor = editor;
        _renameTextPresenter = null;
        _activeRenamePath = entry.FullPath;
        FastList.EditingPath = entry.FullPath;
        FastRenameOverlay.Children.Add(editor);
        PositionFastRenameEditor();
        FastList.InvalidateVisual();
        BindRenameEditor(editor, entry);
    }

    private void PositionFastRenameEditor()
    {
        if (_renameEditor?.Parent != FastRenameOverlay || _activeRenamePath == null) return;
        var index = FastList.IndexOfPath(_activeRenamePath);
        if (index < 0)
        {
            CancelActiveRename();
            return;
        }
        var bounds = FastList.NameBounds(index);
        var origin = FastList.TranslatePoint(default, FastRenameOverlay) ?? default;
        var rowBounds = FastList.RowBounds(index);
        var liveText = GetLiveRenameText(_renameEditor, _renameTextPresenter);
        var baseHeight = ResolveInlineEditorHeight(_renameEditor);

        if (FastList.IsGrid)
        {
            var left = origin.X + rowBounds.X;
            var top = origin.Y + bounds.Y;
            var width = rowBounds.Width;
            var padX = Math.Max(10, _renameEditor.Padding.Left + _renameEditor.Padding.Right);
            var borderX = Math.Max(2, _renameEditor.BorderThickness.Left + _renameEditor.BorderThickness.Right);
            var innerWidth = Math.Max(1, width - padX - borderX - 2);
            var viewportBottom = ResolveRenameViewportBottom(origin.Y);
            var maxHeight = Math.Max(baseHeight, Math.Min(baseHeight * 5, viewportBottom - origin.Y - 8));
            var height = Math.Min(maxHeight, MeasureRenameTextHeight(_renameEditor, liveText, innerWidth, baseHeight));
            if (height > baseHeight && top + height > viewportBottom - 8)
                top = Math.Max(origin.Y + 4, viewportBottom - height - 8);

            Canvas.SetLeft(_renameEditor, left);
            Canvas.SetTop(_renameEditor, top);
            _renameEditor.Width = width;
            _renameEditor.Height = height;
            return;
        }

        var listLeft = origin.X + bounds.X;
        var listTop = origin.Y + rowBounds.Y + Math.Round((FastFileList.RowHeight - baseHeight) / 2);
        var columnWidth = FastList.NameEditorColumnWidth(index);
        var viewportRight = ResolveRenameViewportRight(origin.X);
        var maxWidth = double.IsFinite(viewportRight)
            ? Math.Max(1, viewportRight - listLeft - 8)
            : Math.Max(72, columnWidth);
        var padHorizontal = Math.Max(10, _renameEditor.Padding.Left + _renameEditor.Padding.Right);
        var textWidth = MeasureRenameTextWidth(_renameEditor, liveText);
        // Reserve horizontal padding, optional focus border (2px), and caret breathing room.
        var desiredWidth = Math.Max(72, textWidth + padHorizontal + 18);
        var finalWidth = Math.Min(desiredWidth, maxWidth);
        var overflowsColumn = finalWidth > columnWidth + 1;

        _renameEditor.Classes.Set("bordered", overflowsColumn);
        Canvas.SetLeft(_renameEditor, listLeft);
        Canvas.SetTop(_renameEditor, listTop);
        _renameEditor.Width = finalWidth;
    }

    private double ResolveInlineEditorHeight(TextBox editor)
    {
        if (editor.TryFindResource("TypographyInlineEditorHeight", ActualThemeVariant, out var value)
            && value is double height and > 0)
            return height;
        return double.IsFinite(editor.Height) && editor.Height > 0 ? editor.Height : 22;
    }

    private double ResolveRenameViewportRight(double originX)
    {
        var right = double.PositiveInfinity;
        if (FastList.Bounds.Width > 0)
            right = Math.Min(right, originX + FastList.Bounds.Width);
        if (FastRenameOverlay.Bounds.Width > 0)
            right = Math.Min(right, FastRenameOverlay.Bounds.Width);
        return right;
    }

    private double ResolveRenameViewportBottom(double originY)
    {
        var bottom = double.PositiveInfinity;
        if (FastList.Bounds.Height > 0)
            bottom = Math.Min(bottom, originY + FastList.Bounds.Height);
        if (FastRenameOverlay.Bounds.Height > 0)
            bottom = Math.Min(bottom, FastRenameOverlay.Bounds.Height);
        return double.IsFinite(bottom) ? bottom : originY + 600;
    }

    private static string GetLiveRenameText(TextBox editor, TextPresenter? presenter)
    {
        var text = editor.Text ?? string.Empty;
        var preedit = presenter?.PreeditText;
        if (string.IsNullOrEmpty(preedit)) return text;
        var start = Math.Clamp(Math.Min(editor.SelectionStart, editor.SelectionEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(editor.SelectionStart, editor.SelectionEnd), start, text.Length);
        return string.Concat(text.AsSpan(0, start), preedit, text.AsSpan(end));
    }

    private Typeface ResolveRenameTypeface(TextBox editor)
    {
        var fontFamily = editor.FontFamily == FontFamily.Default ? FastList.FontFamily : editor.FontFamily;
        return new Typeface(fontFamily, editor.FontStyle, editor.FontWeight, editor.FontStretch);
    }

    private double ResolveRenameFontSize(TextBox editor)
    {
        if (editor.FontSize > 0) return editor.FontSize;
        var fallback = FastList.IsGrid ? FastList.DetailFontSize : FastList.FontSize;
        return fallback > 0 ? fallback : (FastList.IsGrid ? 12 : 13);
    }

    private double MeasureRenameTextWidth(TextBox editor, string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        using var layout = new TextLayout(text, ResolveRenameTypeface(editor), ResolveRenameFontSize(editor),
            Brushes.Black, textWrapping: TextWrapping.NoWrap);
        return Math.Ceiling(layout.WidthIncludingTrailingWhitespace);
    }

    private double MeasureRenameTextHeight(TextBox editor, string text, double maxTextWidth, double minHeight)
    {
        var sample = string.IsNullOrEmpty(text) ? "A" : text;
        using var layout = new TextLayout(sample, ResolveRenameTypeface(editor), ResolveRenameFontSize(editor),
            Brushes.Black, textWrapping: TextWrapping.Wrap, maxWidth: Math.Max(1, maxTextWidth));
        if (layout.TextLines.Count <= 1) return minHeight;
        var verticalChrome = editor.Padding.Top + editor.Padding.Bottom
            + Math.Max(2, editor.BorderThickness.Top + editor.BorderThickness.Bottom) + 6;
        return Math.Max(minHeight, Math.Ceiling(layout.Height) + verticalChrome);
    }
}
