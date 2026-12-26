using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class FileListView
{
    private MillerColumnsView? _columnsView;
    private readonly FileNameTypeAhead _columnTypeAhead = new();
    private bool _columnTypeAheadShortcut;
    private int _columnRenameIndex = -1;
    private Canvas? _columnRenameHost;
    private int _columnLastClickedIndex = -1;
    private string? _columnLastClickedPath;
    private int _columnDropColumnIndex = -1;
    private string? _columnDropDirectory;
    private bool _syncingColumnsView;

    internal bool IsColumnViewVisible => ColumnHost.IsVisible;
    internal MillerColumnsView? ColumnsView => _columnsView;

    private void InitializeColumnsView()
    {
        AttachedToVisualTree += (_, _) =>
        {
            if (IsColumnViewVisible) SyncColumnsView();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsVisible && IsColumnViewVisible)
                SyncColumnsView();
        };
        DetachedFromVisualTree += (_, _) => ReleaseColumnsViewContent();
    }

    private void AttachColumnsView()
    {
        if (_columnsView == null)
        {
            _columnsView = new MillerColumnsView();
            ConfigureColumnsView(_columnsView);
            _columnsView.SetWorkspaceVisible(_workspaceVisible);
        }
        ColumnHost.Content = _columnsView;
    }

    private void ConfigureColumnsView(MillerColumnsView view)
    {
        view.CanExpandEntry = entry => ViewModel?.CanExpandColumnEntry(entry) ?? false;
        view.Images.ThumbnailProvider = ViewModel == null ? null : ViewModel.GetColumnThumbnailAsync;
        view.Images.ThumbnailPathProvider = ViewModel == null ? null : ViewModel.GetColumnThumbnailCachePathAsync;
        view.Images.FolderBitmapProvider = ViewModel == null ? null : ViewModel.GetFolderPhotoBitmapAsync;
        view.PortfolioCardsProvider = ViewModel == null ? null : ViewModel.GetPortfolioCardsAsync;
        view.FolderIconStyle = ViewModel?.PhotoCoverStyle ?? FolderPhotoCoverStyle.Default;

        view.EntryPointerPressed += OnColumnEntryPointerPressed;
        view.EntryDoubleClicked += OnColumnEntryDoubleClicked;
        view.ColumnBlankPressed += OnColumnBlankPressed;
        view.EntryPointerMoved += OnColumnEntryPointerMoved;
        view.EntryPointerReleased += OnColumnEntryPointerReleased;
        view.ColumnRetryRequested += OnColumnRetryRequested;
        view.SpringLoadRequested += OnColumnSpringLoadRequested;
        view.FoldedColumnClicked += OnFoldedColumnClicked;
        view.ColumnViewportChanged += PositionColumnRenameEditor;

        view.AddHandler(KeyDownEvent, (_, e) =>
        {
            _columnTypeAheadShortcut = (e.KeyModifiers & (KeyModifiers.Meta | KeyModifiers.Control | KeyModifiers.Alt)) != 0;
            if (_columnTypeAheadShortcut || e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End
                or Key.PageUp or Key.PageDown or Key.Escape or Key.Enter or Key.Space)
                _columnTypeAhead.Reset();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        view.AddHandler(KeyUpEvent, (_, _) => _columnTypeAheadShortcut = false, RoutingStrategies.Tunnel, handledEventsToo: true);
        view.AddHandler(PointerPressedEvent, (_, _) => _columnTypeAhead.Reset(), RoutingStrategies.Tunnel, handledEventsToo: true);
        view.TextInput += OnColumnTextInput;
    }

    private void UpdateColumnsViewPresentation()
    {
        var showColumns = ViewModel is { IsHomePage: false, ViewMode: ViewMode.Column };
        var wasColumns = IsColumnViewVisible;

        if (showColumns && !wasColumns)
        {
            CancelActiveRename();
            ResetDragState();
            _columnTypeAhead.Reset();
            AttachColumnsView();
        }

        ColumnHost.IsVisible = showColumns;

        if (showColumns)
        {
            SyncColumnsView();
            if (!wasColumns)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsColumnViewVisible && IsEffectivelyVisible && ViewModel != null)
                        _columnsView?.FocusColumn(ViewModel.ActiveColumnIndex, scrollIntoView: true);
                }, DispatcherPriority.Loaded);
            }
        }
        else if (wasColumns)
        {
            CancelActiveRename();
            ReleaseColumnsViewContent();
            ColumnHost.Content = null;
        }
    }

    private void SyncColumnsView()
    {
        if (_syncingColumnsView || !IsColumnViewVisible || _columnsView == null || ViewModel == null) return;
        _syncingColumnsView = true;
        try
        {
            ViewModel.EnsureRootColumnInitialized();
            _columnsView.CanExpandEntry = entry => ViewModel.CanExpandColumnEntry(entry);
            _columnsView.FolderIconStyle = ViewModel.PhotoCoverStyle;
            _columnsView.SyncColumnsAndDetail(
                ViewModel.MillerColumns,
                ViewModel.ActiveColumnIndex,
                ViewModel.PeekingColumnIndex,
                ViewModel,
                ViewModel.IsColumnInlinePreviewVisible);
            PositionColumnRenameEditor();
        }
        finally
        {
            _syncingColumnsView = false;
        }
    }

    private void OnMillerColumnsChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            SyncColumnsView();
        else
            Dispatcher.UIThread.Post(SyncColumnsView);
    }

    private void OnMillerColumnFocusRequested(int columnIndex)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsColumnViewVisible || _columnsView == null) return;
            _columnsView.FocusColumn(columnIndex, scrollIntoView: true);
            if (ViewModel?.SelectedEntries.FirstOrDefault() is { } selected
                && _columnsView.GetColumnList(columnIndex) is { } list)
            {
                list.KeyboardFocusPath = selected.FullPath;
                list.ScrollToEntry(selected);
            }
        }, DispatcherPriority.Loaded);
    }

    private void ReleaseColumnsViewContent()
    {
        _columnTypeAhead.Reset();
        _columnsView?.ReleaseResources();
    }

    private void OnColumnEntryPointerPressed(int columnIndex, FileSystemEntry entry, PointerPressedEventArgs e)
    {
        if (ViewModel == null || _columnsView == null) return;
        var list = _columnsView.GetColumnList(columnIndex);
        if (list == null) return;

        list.Focus();
        list.KeyboardFocusPath = entry.FullPath;
        var point = e.GetCurrentPoint(list);

        if (point.Properties.IsRightButtonPressed)
        {
            CancelSlowRename();
            DismissContextMenu();
            ViewModel.NotifyTransientInteractionStarted();
            _rightPressedEntry = entry;
            _rightPressedAnchor = list;
            if (!ViewModel.IsEntrySelected(entry) || ViewModel.ActiveColumnIndex != columnIndex)
                ViewModel.SelectSingleColumnEntry(columnIndex, entry);
            _columnsView.RefreshVisuals();
            e.Handled = true;
            return;
        }

        if (!point.Properties.IsLeftButtonPressed) return;

        _rightPressedEntry = null;
        _rightPressedAnchor = null;
        CancelSlowRename();
        DismissContextMenu();

        var modifiers = e.KeyModifiers;
        var hasCommandModifier = modifiers.HasFlag(KeyModifiers.Meta) || modifiers.HasFlag(KeyModifiers.Control);
        var hasShiftModifier = modifiers.HasFlag(KeyModifiers.Shift);
        var wasAlreadySingleSelected = !hasCommandModifier && !hasShiftModifier
            && ViewModel.ActiveColumnIndex == columnIndex
            && ViewModel.SelectedEntries.Count == 1
            && ViewModel.IsEntrySelected(entry);
        var suppressSlowRename = wasAlreadySingleSelected && ConsumeImmediateSlowRenameSuppression(entry);
        var preserveMultiSelectionForDrag = !hasCommandModifier && !hasShiftModifier
            && ViewModel.ActiveColumnIndex == columnIndex
            && ViewModel.SelectedEntries.Count > 1
            && ViewModel.IsEntrySelected(entry);

        if (!preserveMultiSelectionForDrag)
            ApplyColumnPointerSelection(columnIndex, entry, hasCommandModifier, hasShiftModifier);

        _columnsView.RefreshVisuals();

        ResetDragState();
        _dragStartPoint = e.GetPosition(this);
        _dragStartEntry = entry;
        _dragPointerEvent = e;
        _dragStartPreviewBitmap = list.GetEntryBitmap(entry);
        _dragStorageItemsTask = null;
        _dragStarted = false;
        _collapseSelectionOnRelease = preserveMultiSelectionForDrag;
        _pressedEntry = entry;
        _dragCaptureControl = list;
        list.PointerCaptureLost += OnItemPointerCaptureLost;
        e.Pointer.Capture(list);

        if (!ViewModel.IsBrowseOnly && wasAlreadySingleSelected && !suppressSlowRename
            && !entry.IsVirtual && !ViewModel.IsArchiveView)
            _ = ScheduleSlowRenameAsync(entry);

        e.Handled = true;
    }

    private void ApplyColumnPointerSelection(int columnIndex, FileSystemEntry entry, bool toggle, bool range)
    {
        if (ViewModel == null) return;
        var entries = ViewModel.GetEntriesForColumn(columnIndex);
        if (entries.Count == 0) return;

        if (range && _columnLastClickedIndex == columnIndex && _columnLastClickedPath != null)
        {
            var anchorIdx = FindIndex(entries, _columnLastClickedPath);
            var targetIdx = FindIndex(entries, entry.FullPath);
            if (anchorIdx >= 0 && targetIdx >= 0)
            {
                var start = Math.Min(anchorIdx, targetIdx);
                var end = Math.Max(anchorIdx, targetIdx);
                var selected = new List<FileSystemEntry>(end - start + 1);
                for (var i = start; i <= end; i++) selected.Add(entries[i]);
                ViewModel.SelectColumnEntries(columnIndex, selected, entry);
                return;
            }
        }

        if (toggle && ViewModel.ActiveColumnIndex == columnIndex)
        {
            var next = ViewModel.SelectedEntries.Where(e => entries.Any(c => c.FullPath == e.FullPath)).ToList();
            var existing = next.FirstOrDefault(e => string.Equals(e.FullPath, entry.FullPath, StringComparison.Ordinal));
            if (existing != null) next.Remove(existing);
            else next.Add(entry);
            _columnLastClickedIndex = columnIndex;
            _columnLastClickedPath = entry.FullPath;
            ViewModel.SelectColumnEntries(columnIndex, next, next.LastOrDefault());
            return;
        }

        _columnLastClickedIndex = columnIndex;
        _columnLastClickedPath = entry.FullPath;
        ViewModel.SelectSingleColumnEntry(columnIndex, entry);
    }

    private void OnColumnEntryDoubleClicked(int columnIndex, FileSystemEntry entry)
    {
        if (ViewModel == null) return;
        CancelSlowRename();
        if (ViewModel.CanExpandColumnEntry(entry))
        {
            _ = ViewModel.PromoteColumnFolderAsRootAsync(entry);
            return;
        }
        OpenEntryFromGesture(entry, doubleClick: true);
    }

    private void OnColumnBlankPressed(int columnIndex, PointerPressedEventArgs e)
    {
        if (ViewModel == null || _columnsView == null) return;
        var list = _columnsView.GetColumnList(columnIndex);
        if (list == null) return;

        CancelSlowRename();
        CancelActiveRename();
        DismissContextMenu();

        var point = e.GetCurrentPoint(list);
        if (point.Properties.IsRightButtonPressed)
        {
            ViewModel.FocusColumn(columnIndex, trimRight: false, clearSelection: true);
            ViewModel.NotifyTransientInteractionStarted();
            _rightPressedEntry = null;
            _rightPressedAnchor = list;
            e.Handled = true;
            return;
        }

        if (point.Properties.IsLeftButtonPressed)
        {
            list.Focus();
            ViewModel.FocusColumn(columnIndex, trimRight: true, clearSelection: true);
            e.Handled = true;
        }
    }

    private void OnColumnEntryPointerMoved(int columnIndex, PointerEventArgs e)
        => OnItemPointerMoved(this, e);

    private void OnColumnEntryPointerReleased(int columnIndex, PointerReleasedEventArgs e)
    {
        if (_dragStarted) return;
        if (_collapseSelectionOnRelease && !_dragStarted && _pressedEntry != null && ViewModel != null)
        {
            ViewModel.SelectSingleColumnEntry(columnIndex, _pressedEntry);
            _columnsView?.RefreshVisuals();
        }
        ResetDragState();
    }

    private void OnColumnRetryRequested(int columnIndex)
    {
        if (ViewModel != null)
            _ = ViewModel.RetryColumnDirectoryAsync(columnIndex);
    }

    private void OnColumnSpringLoadRequested(int columnIndex, FileSystemEntry folder)
    {
        if (ViewModel?.ViewMode == ViewMode.Column && ViewModel.CanExpandColumnEntry(folder))
            _ = ViewModel.OpenColumnForFolderAsync(columnIndex, folder);
    }

    private void OnFoldedColumnClicked(int columnIndex)
    {
        if (ViewModel == null) return;
        CancelSlowRename();
        CancelActiveRename();
        DismissContextMenu();
        ViewModel.FocusAndRevealColumn(columnIndex);
    }

    private void OnColumnTextInput(object? sender, TextInputEventArgs e)
    {
        if (!IsColumnViewVisible || _columnsView == null || ViewModel == null
            || _columnTypeAheadShortcut || Shortcuts.IsRecording
            || _renameEditor != null || HasOpenHeaderPopup || _openMenu?.IsOpen == true
            || string.IsNullOrWhiteSpace(e.Text) || e.Text.Any(char.IsControl))
            return;

        var colIndex = ViewModel.ActiveColumnIndex;
        var entries = ViewModel.GetEntriesForColumn(colIndex);
        if (entries.Count == 0) return;

        var currentPath = ViewModel.SelectedEntries.LastOrDefault()?.FullPath;
        var current = currentPath != null ? FindIndex(entries, currentPath) : -1;
        var next = _columnTypeAhead.Find(entries, current, e.Text, Environment.TickCount64);
        if (next >= 0)
        {
            SelectAndScrollColumnRow(colIndex, next, extendSelection: false, debounceExpand: true);
            e.Handled = true;
        }
    }

    private bool TryHandleColumnKeyDown(KeyEventArgs e)
    {
        if (!IsColumnViewVisible || _columnsView == null || ViewModel == null || e.Handled || IsTextInputSource(e.Source))
            return false;
        if ((e.KeyModifiers & (KeyModifiers.Meta | KeyModifiers.Control | KeyModifiers.Alt)) != 0)
            return false;

        var colIndex = ViewModel.ActiveColumnIndex;
        var entries = ViewModel.GetEntriesForColumn(colIndex);
        var list = _columnsView.GetColumnList(colIndex);

        if (e.Key == Key.Right && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            if (ViewModel.MoveColumnFocusRight())
            {
                e.Handled = true;
                return true;
            }
            return false;
        }

        if (e.Key == Key.Left && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            if (ViewModel.MoveColumnFocusLeft())
            {
                e.Handled = true;
                return true;
            }
            return false;
        }

        if (entries.Count == 0) return false;

        var currentPath = list?.KeyboardFocusPath ?? ViewModel.SelectedEntries.LastOrDefault()?.FullPath;
        var current = currentPath != null ? FindIndex(entries, currentPath) : -1;
        var page = Math.Max(1, (int)((list?.Viewport.Height ?? 280) / FastColumnList.RowHeight) - 1);

        var next = e.Key switch
        {
            Key.Up => current <= 0 ? 0 : current - 1,
            Key.Down => current < 0 ? 0 : Math.Min(entries.Count - 1, current + 1),
            Key.Home => 0,
            Key.End => entries.Count - 1,
            Key.PageUp => current < 0 ? 0 : Math.Max(0, current - page),
            Key.PageDown => current < 0 ? 0 : Math.Min(entries.Count - 1, current + page),
            _ => -1
        };

        if (next < 0) return false;
        SelectAndScrollColumnRow(colIndex, next, e.KeyModifiers.HasFlag(KeyModifiers.Shift), debounceExpand: true);
        e.Handled = true;
        return true;
    }

    private void SelectAndScrollColumnRow(int columnIndex, int rowIndex, bool extendSelection, bool debounceExpand)
    {
        if (ViewModel == null || _columnsView == null) return;
        var entries = ViewModel.GetEntriesForColumn(columnIndex);
        if (rowIndex < 0 || rowIndex >= entries.Count) return;

        CancelSlowRename();
        var entry = entries[rowIndex];
        var list = _columnsView.GetColumnList(columnIndex);
        if (list != null)
        {
            list.KeyboardFocusPath = entry.FullPath;
            list.Focus(NavigationMethod.Directional);
            list.ScrollToEntry(entry);
        }

        if (extendSelection && _columnLastClickedIndex == columnIndex && _columnLastClickedPath != null)
        {
            var anchorIdx = FindIndex(entries, _columnLastClickedPath);
            if (anchorIdx >= 0)
            {
                var start = Math.Min(anchorIdx, rowIndex);
                var end = Math.Max(anchorIdx, rowIndex);
                var selected = new List<FileSystemEntry>(end - start + 1);
                for (var i = start; i <= end; i++) selected.Add(entries[i]);
                ViewModel.SelectColumnEntries(columnIndex, selected, entry, debounceFolderExpand: false);
                _columnsView.RefreshVisuals();
                return;
            }
        }

        _columnLastClickedIndex = columnIndex;
        _columnLastClickedPath = entry.FullPath;
        ViewModel.SelectSingleColumnEntry(columnIndex, entry, debounceFolderExpand: debounceExpand);
        _columnsView.RefreshVisuals();
    }

    private bool BeginColumnRename(FileSystemEntry entry)
    {
        if (!IsColumnViewVisible || _columnsView == null || ViewModel == null) return false;
        var colIndex = ViewModel.FindColumnIndexForEntry(entry);
        if (colIndex < 0) return false;
        var slot = _columnsView.GetColumnSlot(colIndex);
        if (slot == null) return false;
        if (!slot.List.ScrollToEntry(entry)) return false;

        var editor = new TextBox
        {
            Text = entry.Name,
            MinWidth = 0,
            MinHeight = 0,
            TextAlignment = Avalonia.Media.TextAlignment.Left,
            TextWrapping = Avalonia.Media.TextWrapping.NoWrap,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        AppTypography.BindFontSize(editor, AppTypography.Body);
        editor.Bind(HeightProperty, editor.GetResourceObservable("TypographyInlineEditorHeight"));
        editor.Bind(TextBox.FontWeightProperty, editor.GetResourceObservable("FontWeightRegular"));
        editor.Classes.Add("inline-rename-editor");

        _renameEditor = editor;
        _activeRenamePath = entry.FullPath;
        _columnRenameIndex = colIndex;
        _columnRenameHost = slot.RenameOverlay;
        _columnsView.SetEditingPath(entry.FullPath);
        slot.RenameOverlay.Children.Add(editor);
        PositionColumnRenameEditor();
        slot.List.InvalidateVisual();
        BindRenameEditor(editor, entry);
        return true;
    }

    private void PositionColumnRenameEditor()
    {
        if (_renameEditor == null || _columnRenameHost == null || _renameEditor.Parent != _columnRenameHost
            || _activeRenamePath == null || _columnsView == null)
            return;

        var slot = _columnsView.GetColumnSlot(_columnRenameIndex);
        if (slot == null) { CancelActiveRename(); return; }

        var index = slot.List.IndexOfPath(_activeRenamePath);
        if (index < 0) { CancelActiveRename(); return; }

        var bounds = slot.List.NameEditorBounds(index);
        var origin = slot.List.TranslatePoint(default, _columnRenameHost) ?? default;
        Canvas.SetLeft(_renameEditor, origin.X + bounds.X);
        Canvas.SetTop(_renameEditor, origin.Y + bounds.Y + Math.Round((bounds.Height - _renameEditor.Height) / 2));
        _renameEditor.Width = Math.Max(60, bounds.Width);
    }

    private void ClearColumnRenameState(TextBox? editor)
    {
        if (editor != null && _columnRenameHost != null)
            _columnRenameHost.Children.Remove(editor);
        _columnRenameHost = null;
        var focusCol = _columnRenameIndex;
        _columnRenameIndex = -1;
        _columnsView?.SetEditingPath(null);
        _columnsView?.RefreshVisuals();
        if (IsColumnViewVisible && focusCol >= 0)
            _columnsView?.FocusColumn(focusCol, scrollIntoView: false);
    }

    private (FileSystemEntry? FolderTarget, string? TargetDirectory) ResolveColumnDropTarget(DragEventArgs e)
    {
        if (!IsColumnViewVisible || _columnsView == null) return (null, null);
        var (colIndex, entry, dirPath) = _columnsView.HitTestDropTarget(e);
        _columnDropColumnIndex = colIndex;
        _columnDropDirectory = dirPath;
        if (entry?.IsDirectory == true)
            return (entry, entry.FullPath);
        return (null, dirPath ?? ViewModel?.ActiveOperationDirectory);
    }

    private void UpdateColumnDropVisual(FileSystemEntry? folder)
    {
        if (IsColumnViewVisible && _columnsView != null)
            _columnsView.SetDropTargetHighlight(_columnDropColumnIndex, folder);
    }

    private void ClearColumnDropVisual()
    {
        _columnDropColumnIndex = -1;
        _columnDropDirectory = null;
        _columnsView?.ClearDropTargetHighlight();
    }

    private static int FindIndex(IReadOnlyList<FileSystemEntry> list, string fullPath)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].FullPath, fullPath, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }
}
