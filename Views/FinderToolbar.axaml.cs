using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using AppIcons = MacExplorer.Assets.Icons;
using TwoTone = MacExplorer.Assets.MenuTwoToneIcons;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// 1:1 AwAUI migration of Views/FinderToolbar.axaml + FinderToolbar.axaml.cs.
/// Zero bottom divider line; two-tone Fluent icons; animated 5-mode segmented control;
/// floating New, 336px 2-column Sort & Group, and modular Bento More popovers.
/// </summary>
public sealed class FinderToolbarView : ReactiveViewComponent
{
    private FileListViewModel? _viewModel;
    private FileListViewModel? _trackedViewModel;
    private FileListColumnLayoutService? _trackedColumnService;
    private readonly Action<bool> _themeChanged;

    private string? _openDropdown; // "new" | "sort" | "more" | null
    private global::AwAUI.Rect? _anchorRect;
    private readonly Ref<Element> _toolbarRootRef = new();
    private readonly Ref<Element> _leftRef = new();
    private readonly Ref<Element> _rightRef = new();
    private readonly Ref<Element> _newBtnRef = new();
    private readonly Ref<Element> _sortBtnRef = new();
    private readonly Ref<Element> _moreBtnRef = new();
    private readonly Ref<Element> _tagAreaRef = new();
    private readonly Ref<Element> _tagOverflowBtnRef = new();
    private readonly Ref<Element> _activeDropdownPopupRef = new();
    private bool _pendingAnchorSnap;
    private bool _pendingTagReflowSnap;
    private float _lastTagAreaWidth;
    private IReadOnlyList<FileTagNode> _hiddenTagNodes = [];
    private bool _showTagsInMore;
    private string? _expandedTagGroupName;
    private string? _hoveredKey;
    private bool _newItemsRequested;
    private string? _lastForcedDropdown;
    private FileListColumns _fallbackVisibleColumns = FileListColumns.DefaultVisible;

    public FileListViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value)) return;
            _viewModel = value;
            _newItemsRequested = false;
            SyncTracking();
            ScheduleInvalidate();
        }
    }

    public bool IsInfoPanelOpen { get; set; }
    public bool IsRemoteEditVisible { get; set; }
    public string? ForceOpenDropdown { get; set; }

    public Action? OnToggleInfoPanel { get; set; }
    public Action? OnRemoteEditClick { get; set; }
    public Action? OnNavigateHome { get; set; }
    public Action? OnCut { get; set; }
    public Action? OnCopy { get; set; }
    public Action? OnPaste { get; set; }
    public Action? OnDelete { get; set; }
    public Action? OnNewFolder { get; set; }
    public Action<string>? OnNewFile { get; set; }
    public Action<ViewMode>? OnViewModeChanged { get; set; }
    public Action? OnBatchRename { get; set; }
    internal bool CanBatchRenameSelection => _viewModel?.CanBatchRename == true && !_viewModel.IsRemoteView;
    public Action? OnManageCollections { get; set; }
    public Action? OnConnectServer { get; set; }
    public Action<string>? OnTagFilterClick { get; set; }
    public Action<string, bool>? OnColumnToggled { get; set; }
    public Action<FinderToolbarView?>? OnBind { get; set; }
    public Action? OnBeforeOpenDropdown { get; set; }
    public Func<global::AwAUI.Point, bool>? OnExternalTriggerClick { get; set; }

    public bool HasOpenDropdown => !string.IsNullOrEmpty(ActiveDropdown);
    public bool IsAnyDropdownOpen => HasOpenDropdown;
    private string? ActiveDropdown => !string.IsNullOrEmpty(ForceOpenDropdown) ? ForceOpenDropdown : _openDropdown;

    public FinderToolbarView(FileListViewModel? viewModel = null)
    {
        _viewModel = viewModel;
        _themeChanged = _ => ScheduleInvalidate();
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other) => other is FinderToolbarView;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not FinderToolbarView next) return false;
        return ReferenceEquals(_viewModel, next._viewModel)
            && IsInfoPanelOpen == next.IsInfoPanelOpen
            && IsRemoteEditVisible == next.IsRemoteEditVisible
            && string.Equals(ForceOpenDropdown, next.ForceOpenDropdown, StringComparison.Ordinal);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not FinderToolbarView next) return;
        IsInfoPanelOpen = next.IsInfoPanelOpen;
        IsRemoteEditVisible = next.IsRemoteEditVisible;
        ForceOpenDropdown = next.ForceOpenDropdown;
        OnToggleInfoPanel = next.OnToggleInfoPanel;
        OnRemoteEditClick = next.OnRemoteEditClick;
        OnNavigateHome = next.OnNavigateHome;
        OnCut = next.OnCut;
        OnCopy = next.OnCopy;
        OnPaste = next.OnPaste;
        OnDelete = next.OnDelete;
        OnNewFolder = next.OnNewFolder;
        OnNewFile = next.OnNewFile;
        OnViewModeChanged = next.OnViewModeChanged;
        OnBatchRename = next.OnBatchRename;
        OnManageCollections = next.OnManageCollections;
        OnConnectServer = next.OnConnectServer;
        OnTagFilterClick = next.OnTagFilterClick;
        OnColumnToggled = next.OnColumnToggled;
        OnBind = next.OnBind;
        OnBeforeOpenDropdown = next.OnBeforeOpenDropdown;
        OnExternalTriggerClick = next.OnExternalTriggerClick;
        if (!ReferenceEquals(_viewModel, next._viewModel))
        {
            _viewModel = next._viewModel;
            _newItemsRequested = false;
            SyncTracking();
            EnsureNewItemsLoaded();
        }
        if (IsMounted) Invalidate();
    }

    public bool TryHandleTriggerClick(global::AwAUI.Point windowPos)
    {
        if (GlobalControls.IsPointInElement(_newBtnRef.Current, windowPos))
        {
            ToggleDropdown("new", _newBtnRef.Current?.GetBoundingClientRect());
            return true;
        }
        if (GlobalControls.IsPointInElement(_sortBtnRef.Current, windowPos))
        {
            ToggleDropdown("sort", _sortBtnRef.Current?.GetBoundingClientRect());
            return true;
        }
        if (GlobalControls.IsPointInElement(_moreBtnRef.Current, windowPos))
        {
            ToggleDropdown("more", _moreBtnRef.Current?.GetBoundingClientRect());
            return true;
        }
        if (GlobalControls.IsPointInElement(_tagOverflowBtnRef.Current, windowPos))
        {
            ToggleDropdown("tags-overflow", _tagOverflowBtnRef.Current?.GetBoundingClientRect());
            return true;
        }
        return false;
    }

    public void OpenDropdown(string kind)
    {
        OnBeforeOpenDropdown?.Invoke();
        if (kind == "new") EnsureNewItemsLoaded();
        _openDropdown = kind;
        _anchorRect = null;
        ScheduleInvalidate();
    }

    public void CloseDropdowns()
    {
        if (_openDropdown == null) return;
        _openDropdown = null;
        _anchorRect = null;
        _expandedTagGroupName = null;
        _hoveredKey = null;
        ScheduleInvalidate();
    }

    protected override void OnMount()
    {
        base.OnMount();
        OnBind?.Invoke(this);
        ThemeStylesheet.Changed += _themeChanged;
        SyncTracking();
        EnsureNewItemsLoaded();
    }

    protected override void OnUnmount()
    {
        OnBind?.Invoke(null);
        ThemeStylesheet.Changed -= _themeChanged;
        DetachColumnLayout();
        base.OnUnmount();
    }

    private void SyncTracking()
    {
        if (ReferenceEquals(_trackedViewModel, _viewModel)) return;
        UntrackAll();
        DetachColumnLayout();
        _trackedViewModel = _viewModel;
        if (_trackedViewModel != null)
        {
            Track(_trackedViewModel);
            TrackCollection(_trackedViewModel.SelectedEntries);
            TrackCollection(_trackedViewModel.SidebarTags);
            _trackedColumnService = _trackedViewModel.ColumnLayoutService;
            _trackedColumnService.LayoutChanged += OnColumnLayoutChanged;
        }
    }

    private void DetachColumnLayout()
    {
        if (_trackedColumnService != null)
        {
            _trackedColumnService.LayoutChanged -= OnColumnLayoutChanged;
            _trackedColumnService = null;
        }
    }

    private void OnColumnLayoutChanged(object? sender, EventArgs e) => ScheduleInvalidate();

    protected override void OnSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or ""
            or nameof(FileListViewModel.ViewMode)
            or nameof(FileListViewModel.SortField)
            or nameof(FileListViewModel.SortAscending)
            or nameof(FileListViewModel.SortPriority)
            or nameof(FileListViewModel.GroupField)
            or nameof(FileListViewModel.IsInfoPanelVisible)
            or nameof(FileListViewModel.IsColumnInlinePreviewVisible)
            or nameof(FileListViewModel.CanCreateItems)
            or nameof(FileListViewModel.CanBatchRename)
            or nameof(FileListViewModel.IsTrashActive)
            or nameof(FileListViewModel.NewItemActions)
            or nameof(FileListViewModel.ShowToolbarTags)
            or nameof(FileListViewModel.IsArchiveView)
            or nameof(FileListViewModel.CanModifyArchive)
            or nameof(FileListViewModel.HasPasteableContent)
            or nameof(FileListViewModel.CurrentPath)
            or nameof(FileListViewModel.CurrentTag)
            or nameof(FileListViewModel.CutPaths))
        {
            ScheduleInvalidate();
        }
    }

    private void EnsureNewItemsLoaded()
    {
        if (_newItemsRequested || _viewModel == null) return;
        _newItemsRequested = true;
        RunAsync(_viewModel.LoadNewItemActionsAsync());
    }

    private void RunAsync(Task task)
    {
        _ = ObserveTaskAsync(task);
    }

    private static async Task ObserveTaskAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FinderToolbar] {ex.Message}");
        }
    }

    private void ToggleDropdown(string kind, global::AwAUI.Rect? anchor = null)
    {
        if (_openDropdown == kind)
        {
            _openDropdown = null;
            _anchorRect = null;
        }
        else
        {
            OnBeforeOpenDropdown?.Invoke();
            if (kind == "new") EnsureNewItemsLoaded();
            _openDropdown = kind;
            _anchorRect = anchor is { Width: > 0, Height: > 0 } ? anchor : null;
        }
        _hoveredKey = null;
        Invalidate();
    }

    private (float Width, float Height) GetViewportSize()
    {
        var vp = Root?.ViewportSize ?? default;
        return (vp.Width > 0 ? vp.Width : 1280f, vp.Height > 0 ? vp.Height : 800f);
    }

    private static string ResolvePopupGlassStyle()
        => "position:relative;z-index:1;width:100%;border-radius:12px;background:transparent;border:none;backdrop-filter:none;box-shadow:none;box-sizing:border-box;";

    private static Div WrapPopupWithOuterShadow(Div innerPopup, string posStyle, float width, bool dark, int zIndex = 520)
        => AwBackdropGlassSurface.CreatePopupHost(
            innerPopup,
            $"{posStyle}width:{width:0.#}px;z-index:{zIndex};",
            cornerRadius: 12f,
            isDarkOverride: dark);

    private static float MeasureTagButtonWidth(string displayName)
    {
        var textW = 0f;
        foreach (var ch in displayName)
        {
            if (ch >= '\u2E80') textW += 12.2f;
            else if (ch is ' ' or '.' or ',' or ':' or ';' or '!' or 'i' or 'l' or 'I') textW += 3.8f;
            else if (ch is >= 'A' and <= 'Z' or 'm' or 'w' or 'M' or 'W') textW += 7.8f;
            else textW += 6.7f;
        }
        var clampedText = MathF.Min(128f, textW);
        return Math.Clamp(clampedText + 35f, 52f, 163f);
    }

    private float MeasureAvailableTagAreaWidth()
    {
        var rootW = _toolbarRootRef.Current?.GetBoundingClientRect().Width ?? 0f;
        if (rootW > 0f)
        {
            var leftW = _leftRef.Current?.GetBoundingClientRect().Width ?? 0f;
            var rightW = _rightRef.Current?.GetBoundingClientRect().Width ?? 0f;
            if (leftW <= 0f) leftW = 260f;
            if (rightW <= 0f) rightW = 310f;
            // Subtract 24px horizontal root padding + 8px inter-cluster gaps + 4px slack.
            return MathF.Max(0f, rootW - leftW - rightW - 36f);
        }

        var measuredAreaW = _tagAreaRef.Current?.GetBoundingClientRect().Width ?? 0f;
        if (measuredAreaW > 0f)
            return measuredAreaW;

        if (IsMounted)
            return 0f;

        var (vpW, _) = GetViewportSize();
        // Unmounted fallback (e.g. unit tests before layout pass).
        return MathF.Max(0f, vpW - 248f - 260f - 310f - 40f);
    }

    private void ScheduleTagReflowSnap()
    {
        if (!IsMounted || _pendingTagReflowSnap) return;
        _pendingTagReflowSnap = true;
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _pendingTagReflowSnap = false;
            if (!IsMounted) return;
            var measured = MeasureAvailableTagAreaWidth();
            if (MathF.Abs(measured - _lastTagAreaWidth) > 2f)
                Invalidate();
        }, global::Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private global::AwAUI.Rect? ResolveTriggerRect(Ref<Element> triggerRef)
    {
        var live = triggerRef.Current?.GetBoundingClientRect();
        if (live is { Width: > 0, Height: > 0 })
            return live;
        if (_anchorRect is { Width: > 0, Height: > 0 } cached)
            return cached;
        return null;
    }

    private void ScheduleAnchorSnap()
    {
        if (_pendingAnchorSnap) return;
        _pendingAnchorSnap = true;
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _pendingAnchorSnap = false;
            if (IsMounted && !string.IsNullOrEmpty(ActiveDropdown))
                Invalidate();
        }, global::Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void HandleViewMode(ViewMode mode)
    {
        _viewModel?.SetViewMode(mode);
        OnViewModeChanged?.Invoke(mode);
        Invalidate();
    }

    private void HandleInfoToggle()
    {
        if (OnToggleInfoPanel != null)
        {
            OnToggleInfoPanel();
        }
        else
        {
            _viewModel?.ToggleInfoPanel();
        }
        Invalidate();
    }

    private void HandleNavigateHome()
    {
        if (OnNavigateHome != null)
        {
            OnNavigateHome();
        }
        else if (_viewModel != null)
        {
            RunAsync(_viewModel.NavigateToAsync(VirtualPath.Home));
        }
    }

    private void HandleCut()
    {
        if (OnCut != null) OnCut();
        else _viewModel?.CutSelected();
    }

    private void HandleCopy()
    {
        if (OnCopy != null) OnCopy();
        else _viewModel?.CopySelected();
    }

    private void HandlePaste()
    {
        if (OnPaste != null) OnPaste();
        else if (_viewModel != null) RunAsync(_viewModel.PasteAsync());
    }

    private void HandleDelete()
    {
        if (OnDelete != null) OnDelete();
        else _viewModel?.ShowDeleteConfirmDialog();
    }

    private void HandleSortField(SortField field)
    {
        if (_viewModel != null)
        {
            _viewModel.SetSort(field, _viewModel.SortAscending);
            Invalidate();
        }
    }

    private void HandleSortDirection(bool ascending)
    {
        if (_viewModel != null && _viewModel.SortAscending != ascending)
        {
            _viewModel.SetSort(_viewModel.SortField, ascending);
            Invalidate();
        }
    }

    private void HandleSortPriority(SortPriority priority)
    {
        if (_viewModel != null && _viewModel.SortPriority != priority)
        {
            _viewModel.SortPriority = priority;
            Invalidate();
        }
    }

    private void HandleGroupField(GroupField group)
    {
        if (_viewModel != null && _viewModel.GroupField != group)
        {
            _viewModel.GroupField = group;
            Invalidate();
        }
    }

    private void HandleColumnToggle(FileListColumn column)
    {
        var svc = _viewModel?.ColumnLayoutService;
        if (svc != null)
        {
            var next = !svc.IsVisible(column);
            svc.SetVisible(column, next);
            OnColumnToggled?.Invoke(column.ToString(), next);
        }
        else if (column != FileListColumn.Name)
        {
            var flag = (FileListColumns)(1 << (int)column);
            var currentlyVisible = (_fallbackVisibleColumns & flag) != 0;
            var next = !currentlyVisible;
            _fallbackVisibleColumns = (next
                ? (_fallbackVisibleColumns | flag)
                : (_fallbackVisibleColumns & ~flag)) | FileListColumns.Name;
            OnColumnToggled?.Invoke(column.ToString(), next);
        }
        // Intentionally KEEP MoreDropdown open!
        Invalidate();
    }

    private void HandleNewItemClick(ContextMenuAction action)
    {
        CloseDropdowns();
        if (action.Execute != null)
        {
            RunAsync(action.Execute());
        }
        else if (action.Tag == null)
        {
            if (OnNewFolder != null) OnNewFolder();
            else if (_viewModel != null) RunAsync(_viewModel.CreateNewFolderAsync());
        }
        else if (action.Tag is string ext)
        {
            if (OnNewFile != null) OnNewFile(ext);
            else if (_viewModel != null) RunAsync(_viewModel.CreateNewFileAsync(ext));
        }
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var fl = _viewModel;
        var activeDrop = ActiveDropdown;
        if (!string.IsNullOrEmpty(ForceOpenDropdown) && _lastForcedDropdown != ForceOpenDropdown)
        {
            _lastForcedDropdown = ForceOpenDropdown;
            if (ForceOpenDropdown == "new") EnsureNewItemsLoaded();
        }

        var hasSelection = fl?.SelectedEntries.Count > 0;
        var isArchive = fl?.IsArchiveView == true;
        var canModify = !isArchive || fl?.CanModifyArchive == true;
        var canCreate = fl == null || fl.CanCreateItems;
        var canCut = hasSelection && !isArchive;
        var canCopy = fl?.CanCopySelection == true;
        var canPaste = canModify && fl?.HasPasteableContent == true;
        var canDelete = hasSelection && canModify;
        var canBatchRename = CanBatchRenameSelection;

        var infoActive = fl != null
            ? (fl.ViewMode == ViewMode.Column ? fl.IsColumnInlinePreviewVisible : fl.IsInfoPanelVisible)
            : IsInfoPanelOpen;

        var root = new Div
        {
            Ref = _toolbarRootRef,
            Class = "finder-toolbar",
            Style = "height:40px;min-height:40px;max-height:40px;padding:0 12px;background:transparent;border:none;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:4px;position:relative;z-index:60;box-sizing:border-box;"
        };

        // ── Left cluster ──
        var left = new Div
        {
            Key = "tb-left",
            Ref = _leftRef,
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;"
        };

        var iconPrimary = dark ? "#ECEEF2" : "#374151";
        var iconAccent = dark ? "#59DBFE" : "#0284C7";
        var monoPrimary = dark ? "#ECEEF2" : "#374151";

        // ⊕ 新建
        left.Children.Add(BuildLabeledButton(
            "tb-new",
            "新建",
            FluentIcon.CreateTwoTone(TwoTone.ToolbarNew.Primary, TwoTone.ToolbarNew.Accent, 16, iconPrimary, iconAccent),
            enabled: canCreate,
            active: activeDrop == "new",
            tooltip: "新建",
            onClick: e => ToggleDropdown("new", _newBtnRef.Current?.GetBoundingClientRect() ?? e.CurrentTarget?.GetBoundingClientRect()),
            elementRef: _newBtnRef));

        left.Children.Add(BuildVerticalDivider());

        // Clipboard + Delete/Home icon-only buttons (all 32x32 squares)
        var cutPair = TwoTone.Paths[AppIcons.Cut];
        var copyPair = TwoTone.Paths[AppIcons.Copy];
        var pastePair = TwoTone.Paths[AppIcons.Paste];

        left.Children.Add(BuildIconButton(
            "tb-cut",
            FluentIcon.CreateTwoTone(cutPair.Primary, cutPair.Accent, 16, iconPrimary, iconAccent),
            enabled: canCut,
            active: false,
            tooltip: "剪切",
            onClick: _ => HandleCut()));

        left.Children.Add(BuildIconButton(
            "tb-copy",
            FluentIcon.CreateTwoTone(copyPair.Primary, copyPair.Accent, 16, iconPrimary, iconAccent),
            enabled: canCopy,
            active: false,
            tooltip: "复制",
            onClick: _ => HandleCopy()));

        left.Children.Add(BuildIconButton(
            "tb-paste",
            FluentIcon.CreateTwoTone(pastePair.Primary, pastePair.Accent, 16, iconPrimary, iconAccent),
            enabled: canPaste,
            active: false,
            tooltip: "粘贴",
            onClick: _ => HandlePaste()));

        left.Children.Add(BuildIconButton(
            "tb-delete",
            FluentIcon.CreatePathIcon(AppIcons.Delete, 12, monoPrimary),
            enabled: canDelete,
            active: false,
            tooltip: fl?.DeleteSelectionDescription ?? "移到废纸篓",
            onClick: _ => HandleDelete()));

        left.Children.Add(BuildIconButton(
            "tb-home",
            FluentIcon.CreatePathIcon(AppIcons.Workbench, 12, monoPrimary),
            enabled: true,
            active: false,
            tooltip: "工作台",
            onClick: _ => HandleNavigateHome()));

        root.Children.Add(left);

        // ── Center flexible spacer / inline tag toolbar with exact reflow & overflow (1:1 with Controls/TagToolbar.cs) ──
        IReadOnlyList<FileTagNode> tagNodes = fl is { ShowToolbarTags: true, IsArchiveView: false } && fl.SidebarTags.Count > 0
            ? FileTagTree.BuildForToolbar(fl.SidebarTags)
            : [];
        _hiddenTagNodes = [];
        _showTagsInMore = false;
        if (fl != null && tagNodes.Count > 0)
        {
            const float tagGap = 2f;
            const float overflowBtnWidth = 28f;
            var areaW = MeasureAvailableTagAreaWidth();
            var rootMeasured = (_toolbarRootRef.Current?.GetBoundingClientRect().Width ?? 0f) > 0f;
            var needsReflowSnap = IsMounted && (!rootMeasured || MathF.Abs(areaW - _lastTagAreaWidth) > 2f);
            _lastTagAreaWidth = areaW;
            if (needsReflowSnap)
                ScheduleTagReflowSnap();

            // Subtract 1px divider + 4px gap + 8px horizontal padding = 13px
            var availWidth = MathF.Max(0f, areaW - 13f);
            var tagWidths = new float[tagNodes.Count];
            var totalWidth = 0f;
            for (var i = 0; i < tagNodes.Count; i++)
            {
                tagWidths[i] = MeasureTagButtonWidth(tagNodes[i].Tag.DisplayName);
                totalWidth += tagWidths[i];
                if (i > 0) totalWidth += tagGap;
            }

            var hasOverflow = totalWidth > availWidth;
            var remaining = availWidth - (hasOverflow ? overflowBtnWidth + tagGap : 0f);
            var visibleCount = 0;
            for (var i = 0; i < tagNodes.Count; i++)
            {
                if (tagWidths[i] > remaining) break;
                remaining -= tagWidths[i] + tagGap;
                visibleCount++;
            }

            var hiddenTags = visibleCount < tagNodes.Count
                ? tagNodes.Skip(visibleCount).ToArray()
                : [];
            _hiddenTagNodes = hiddenTags;

            if (visibleCount == 0 && availWidth < overflowBtnWidth + 4f)
            {
                // Very narrow window: collapse entire tag strip into More panel tools grid.
                _showTagsInMore = true;
                root.Children.Add(new Div { Key = "tb-center", Ref = _tagAreaRef, Style = "flex:1;min-width:0;" });
            }
            else
            {
                var tagArea = new Div
                {
                    Key = "tb-center",
                    Ref = _tagAreaRef,
                    Style = "flex:1;min-width:0;display:flex;flex-direction:row;align-items:center;gap:4px;overflow:hidden;padding:0 4px;"
                };
                tagArea.Children.Add(BuildVerticalDivider());

                var tagStrip = new Div
                {
                    Style = "flex:1;min-width:0;display:flex;flex-direction:row;align-items:center;gap:2px;overflow:hidden;"
                };
                var currentTagName = fl.CurrentTag?.Name;
                for (var i = 0; i < visibleCount; i++)
                {
                    var node = tagNodes[i];
                    var t = node.Tag;
                    var key = $"tag-{t.Name}";
                    var isTagActive = string.Equals(currentTagName, t.Name, StringComparison.OrdinalIgnoreCase);
                    var isTagHovered = _hoveredKey == key;
                    var tagBg = isTagActive
                        ? "var(--interaction-selected)"
                        : isTagHovered
                            ? "var(--interaction-hover)"
                            : "transparent";
                    var tagIconColor = t.ColorId != 0 && !string.IsNullOrWhiteSpace(t.ColorHex)
                        ? t.ColorHex
                        : (dark ? "#B8BEC8" : "#4A505A");

                    var btn = new Div
                    {
                        Class = isTagActive ? "tag-toolbar-item active" : "tag-toolbar-item",
                        Style = $"width:{tagWidths[i]:0.#}px;height:28px;padding:0 8px;border-radius:7px;background:{tagBg};display:inline-flex;flex-direction:row;align-items:center;justify-content:center;gap:6px;white-space:nowrap;flex-shrink:0;cursor:pointer;box-sizing:border-box;transition:background-color 110ms ease;",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            if (OnTagFilterClick != null) OnTagFilterClick(t.Name);
                            else RunAsync(fl.NavigateToTagAsync(t));
                        },
                        OnPointerEnter = _ => { _hoveredKey = key; Invalidate(); },
                        OnPointerLeave = _ => { if (_hoveredKey == key) { _hoveredKey = null; Invalidate(); } }
                    };
                    btn.Attributes["title"] = t.DisplayName;
                    btn.Children.Add(FluentIcon.CreatePathIcon(FileTagTree.IconGeometry(node), 12, tagIconColor));
                    btn.Children.Add(new Span(t.DisplayName)
                    {
                        Style = "font-size:12px;color:var(--text-primary);max-width:128px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                    });
                    tagStrip.Children.Add(btn);
                }
                tagArea.Children.Add(tagStrip);

                if (hiddenTags.Length > 0)
                {
                    var overflowActive = activeDrop == "tags-overflow";
                    var overflowBtn = BuildIconButton(
                        "tb-tags-more",
                        FluentIcon.CreatePathIcon(AppIcons.MoreHorizontal, 12, monoPrimary),
                        enabled: true,
                        active: overflowActive,
                        tooltip: "更多收藏夹",
                        onClick: e => ToggleDropdown("tags-overflow", _tagOverflowBtnRef.Current?.GetBoundingClientRect() ?? e.CurrentTarget?.GetBoundingClientRect()),
                        elementRef: _tagOverflowBtnRef);
                    overflowBtn.Class = "tag-toolbar-more";
                    var overflowBg = overflowActive
                        ? (_hoveredKey == "tb-tags-more" ? "var(--interaction-selected-hover)" : "var(--interaction-selected)")
                        : (_hoveredKey == "tb-tags-more" ? "var(--interaction-hover)" : "transparent");
                    overflowBtn.Style = $"width:28px;height:28px;border-radius:7px;display:inline-flex;align-items:center;justify-content:center;background:{overflowBg};cursor:pointer;flex-shrink:0;transition:background-color 110ms ease;";
                    tagArea.Children.Add(overflowBtn);
                }

                root.Children.Add(tagArea);
            }
        }
        else
        {
            root.Children.Add(new Div { Key = "tb-center", Style = "flex:1;min-width:0;" });
        }

        var showRemoteEdit = IsRemoteEditVisible && OnRemoteEditClick != null;

        // ── Right cluster ──
        var right = new Div
        {
            Key = "tb-right",
            Ref = _rightRef,
            Style = showRemoteEdit
                ? "display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;"
                : "display:flex;flex-direction:row;align-items:center;gap:4px;padding-right:8px;flex-shrink:0;"
        };

        // 5-mode animated segmented control (164×32, sliding white thumb)
        right.Children.Add(BuildViewModeSegmented(fl?.ViewMode ?? ViewMode.List, dark));

        right.Children.Add(BuildVerticalDivider());

        // ↑↓ 排序
        right.Children.Add(BuildLabeledButton(
            "tb-sort",
            "排序",
            FluentIcon.CreateTwoTone(TwoTone.ToolbarSortUpDown.Primary, TwoTone.ToolbarSortUpDown.Accent, 16, iconPrimary, iconAccent),
            enabled: true,
            active: activeDrop == "sort",
            tooltip: "排序与分组",
            onClick: e => ToggleDropdown("sort", _sortBtnRef.Current?.GetBoundingClientRect() ?? e.CurrentTarget?.GetBoundingClientRect()),
            elementRef: _sortBtnRef,
            horizontalPadding: 12));

        // Remote edit sync button (visible when browsing remote files)
        if (showRemoteEdit)
        {
            right.Children.Add(BuildLabeledButton(
                "tb-remote-edit",
                "编辑同步",
                FluentIcon.CreatePathIcon(AppIcons.Refresh, 12, monoPrimary),
                enabled: true,
                active: false,
                tooltip: "查看远程文件编辑同步状态",
                onClick: _ => OnRemoteEditClick!.Invoke()));
        }

        // Info panel icon-only toggle button (32x32 square with open/closed active state)
        var infoBtn = BuildIconButton(
            "tb-info",
            FluentIcon.CreateTwoTone(TwoTone.ToolbarInfoPane.Primary, TwoTone.ToolbarInfoPane.Accent, 16, iconPrimary, iconAccent),
            enabled: true,
            active: infoActive,
            tooltip: infoActive ? "关闭信息" : "信息",
            onClick: _ => HandleInfoToggle());
        infoBtn.Attributes["aria-pressed"] = infoActive ? "true" : "false";
        infoBtn.Style = $"{infoBtn.Style.Text}margin-left:4px;";
        right.Children.Add(infoBtn);

        // More (⋯)
        right.Children.Add(BuildIconButton(
            "tb-more",
            FluentIcon.CreatePathIcon(AppIcons.MoreHorizontal, 12, monoPrimary),
            enabled: true,
            active: activeDrop == "more",
            tooltip: "更多",
            onClick: e => ToggleDropdown("more", _moreBtnRef.Current?.GetBoundingClientRect() ?? e.CurrentTarget?.GetBoundingClientRect()),
            elementRef: _moreBtnRef));

        root.Children.Add(right);

        // ── Floating popovers ──
        if (!string.IsNullOrEmpty(activeDrop))
        {
            root.Children.Add(new LightDismissWatcher
            {
                Key = $"toolbar-dropdown-dismiss:{activeDrop}",
                SurfaceGetter = () => _activeDropdownPopupRef.Current,
                IgnoreRightClick = true,
                OnOutsidePointerDown = e => TryHandleTriggerClick(e.Position) || OnExternalTriggerClick?.Invoke(e.Position) == true,
                OnDismiss = CloseDropdowns
            });

            if (activeDrop == "new")
                root.Children.Add(BuildNewDropdown(dark));
            else if (activeDrop == "sort")
                root.Children.Add(BuildSortDropdown(dark));
            else if (activeDrop == "more")
                root.Children.Add(BuildMoreDropdown(dark, canBatchRename));
            else if (activeDrop == "tags-overflow")
                root.Children.Add(BuildTagsOverflowDropdown(_hiddenTagNodes.Count > 0 ? _hiddenTagNodes : tagNodes, "收藏夹", _tagOverflowBtnRef.Current?.GetBoundingClientRect() ?? _anchorRect, dark));
        }

        return root;
    }

    private static Div BuildVerticalDivider() => new()
    {
        Style = "width:1px;height:20px;margin:0 4px;background:var(--workspace-divider);flex-shrink:0;"
    };

    private Div BuildLabeledButton(
        string key,
        string label,
        Node icon,
        bool enabled,
        bool active,
        string tooltip,
        Action<PointerEvent> onClick,
        Ref<Element>? elementRef = null,
        int horizontalPadding = 10)
    {
        var hovered = _hoveredKey == key && enabled;
        var bg = active
            ? (hovered ? "var(--interaction-selected-hover)" : "var(--interaction-selected)")
            : hovered
                ? "var(--interaction-hover)"
                : "transparent";
        var fg = active ? "var(--accent)" : "var(--text-primary)";
        var opacity = enabled ? "1" : "0.45";
        var cursor = enabled ? "pointer" : "default";

        var btn = new Div
        {
            Ref = elementRef,
            Style = $"height:32px;padding:0 {horizontalPadding}px;border-radius:8px;display:inline-flex;flex-direction:row;align-items:center;justify-content:center;gap:4px;background:{bg};color:{fg};font-size:12px;opacity:{opacity};cursor:{cursor};flex-shrink:0;white-space:nowrap;transition:background-color 110ms ease;",
            OnClick = e =>
            {
                e.StopPropagation();
                if (enabled) onClick(e);
            },
            OnPointerEnter = _ => { if (enabled) { _hoveredKey = key; Invalidate(); } },
            OnPointerLeave = _ => { if (_hoveredKey == key) { _hoveredKey = null; Invalidate(); } }
        };
        btn.Attributes["title"] = tooltip;
        btn.Children.Add(icon);
        btn.Children.Add(new Span(label));
        return btn;
    }

    private Div BuildIconButton(
        string key,
        Node icon,
        bool enabled,
        bool active,
        string tooltip,
        Action<PointerEvent> onClick,
        Ref<Element>? elementRef = null,
        int width = 32)
    {
        var hovered = _hoveredKey == key && enabled;
        var bg = active
            ? (hovered ? "var(--interaction-selected-hover)" : "var(--interaction-selected)")
            : hovered
                ? "var(--interaction-hover)"
                : "transparent";
        var opacity = enabled ? "1" : "0.45";
        var cursor = enabled ? "pointer" : "default";

        var btn = new Div
        {
            Ref = elementRef,
            Style = $"width:{width}px;height:32px;border-radius:8px;display:inline-flex;align-items:center;justify-content:center;background:{bg};opacity:{opacity};cursor:{cursor};flex-shrink:0;transition:background-color 110ms ease;",
            OnClick = e =>
            {
                e.StopPropagation();
                if (enabled) onClick(e);
            },
            OnPointerEnter = _ => { if (enabled) { _hoveredKey = key; Invalidate(); } },
            OnPointerLeave = _ => { if (_hoveredKey == key) { _hoveredKey = null; Invalidate(); } }
        };
        btn.Attributes["title"] = tooltip;
        btn.Children.Add(icon);
        return btn;
    }

    private Div BuildViewModeSegmented(ViewMode mode, bool dark)
    {
        var activeIndex = mode switch
        {
            ViewMode.Grid => 0,
            ViewMode.List => 1,
            ViewMode.Tree => 2,
            ViewMode.Column => 3,
            ViewMode.Gallery => 4,
            _ => 1
        };

        var track = new Div
        {
            Class = "view-mode-segmented five",
            Style = "width:164px;height:32px;padding:2px;box-sizing:border-box;border-radius:8px;background:var(--view-mode-bg);display:flex;flex-direction:row;align-items:center;position:relative;flex-shrink:0;"
        };

        // Smooth sliding white pill thumb
        var thumbShadow = dark
            ? "0 1px 3px 0 rgba(0,0,0,0.40)"
            : "0 1px 3px 0 rgba(0,0,0,0.125)";
        var thumbTransition = MotionHelpers.PrefersReducedMotion
            ? "none"
            : $"transform {MotionHelpers.ToolbarSlideDurationMs}ms {MotionHelpers.ToolbarThumbCss}";
        track.Children.Add(new Div
        {
            Class = "view-mode-slider-thumb",
            Style = $"position:absolute;top:2px;left:2px;width:32px;height:28px;border-radius:6px;background:var(--view-mode-selected);box-shadow:{thumbShadow};transform:translateX({activeIndex * 32}px);transition:{thumbTransition};pointer-events:none;z-index:0;"
        });

        (ViewMode Mode, string Icon, string Tip)[] modes =
        [
            (ViewMode.Grid, AppIcons.Grid, "网格视图"),
            (ViewMode.List, AppIcons.List, "列表视图"),
            (ViewMode.Tree, AppIcons.ListTree, "树形视图"),
            (ViewMode.Column, AppIcons.Columns, "分栏视图"),
            (ViewMode.Gallery, AppIcons.Gallery, "画廊视图")
        ];

        for (var i = 0; i < modes.Length; i++)
        {
            var (m, iconPath, tip) = modes[i];
            var isSelected = m == mode;
            var iconColor = isSelected
                ? (dark ? "#ECEEF2" : "#1D1D1F")
                : (dark ? "#A4AAB5" : "#59606B");

            var btn = new Div
            {
                Style = "width:32px;height:28px;border-radius:6px;display:inline-flex;align-items:center;justify-content:center;background:transparent;cursor:pointer;position:relative;z-index:1;flex-shrink:0;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    HandleViewMode(m);
                }
            };
            btn.Attributes["title"] = tip;
            btn.Children.Add(FluentIcon.CreatePathIcon(iconPath, 12, iconColor));
            track.Children.Add(btn);
        }

        return track;
    }

    private Div BuildNewDropdown(bool dark)
    {
        var (vpW, _) = GetViewportSize();
        var anchorRect = ResolveTriggerRect(_newBtnRef);
        string posStyle;
        if (anchorRect is { } anchor)
        {
            var left = Math.Clamp(anchor.Left, 12f, Math.Max(12f, vpW - 222f));
            var top = anchor.Bottom + 4f;
            posStyle = $"position:fixed;top:{top:0.#}px;left:{left:0.#}px;";
        }
        else
        {
            ScheduleAnchorSnap();
            posStyle = "position:fixed;top:126px;left:260px;";
        }

        var popup = new Div
        {
            Ref = _activeDropdownPopupRef,
            Class = "toolbar-popup",
            Style = $"padding:6px;{ResolvePopupGlassStyle()}display:flex;flex-direction:column;gap:1px;",
            OnClick = e => e.StopPropagation()
        };

        var actions = _viewModel?.NewItemActions;
        if (actions is { Count: > 0 })
        {
            for (var i = 0; i < actions.Count; i++)
            {
                var action = actions[i];
                if (action.IsSeparator)
                {
                    popup.Children.Add(new Div
                    {
                        Style = "height:1px;margin:4px 8px;background:var(--dialog-divider);"
                    });
                    continue;
                }

                var key = $"new-{i}";
                var hovered = _hoveredKey == key && action.IsEnabled;
                var bg = hovered ? "var(--interaction-hover)" : "transparent";
                var opacity = action.IsEnabled ? "1" : "0.45";

                var item = new Div
                {
                    Style = $"min-height:30px;padding:0 10px;border-radius:8px;display:flex;flex-direction:row;align-items:center;gap:8px;background:{bg};color:var(--text-primary);font-size:12.5px;opacity:{opacity};cursor:{(action.IsEnabled ? "pointer" : "default")};white-space:nowrap;",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        if (action.IsEnabled) HandleNewItemClick(action);
                    },
                    OnPointerEnter = _ => { if (action.IsEnabled) { _hoveredKey = key; Invalidate(); } },
                    OnPointerLeave = _ => { if (_hoveredKey == key) { _hoveredKey = null; Invalidate(); } }
                };

                if (action.IconImage is Avalonia.Media.Imaging.Bitmap bmp && bmp.NativeBitmap != null)
                {
                    item.Children.Add(new Image
                    {
                        Source = ImageSource.FromBitmap(bmp.NativeBitmap),
                        Width = 18,
                        Height = 18,
                        Style = "width:18px;height:18px;flex-shrink:0;"
                    });
                }
                else
                {
                    var fallbackIcon = action.Tag == null ? AppIcons.NewFolder : AppIcons.FileText;
                    item.Children.Add(FluentIcon.Create(fallbackIcon, 15, dark ? "#B8BEC8" : "#4A505A"));
                }

                item.Children.Add(new Span(action.Label) { Style = "flex:1;" });
                if (!string.IsNullOrEmpty(action.ShortcutText))
                {
                    item.Children.Add(new Span(action.ShortcutText)
                    {
                        Style = "font-size:11px;color:var(--text-subtle);margin-left:12px;"
                    });
                }
                popup.Children.Add(item);
            }
        }
        else
        {
            // Fallback wired to OnNewFolder / OnNewFile when ViewModel lacks new-item actions
            (string Label, string Icon, string? Extension)[] fallback =
            [
                ("新建文件夹", AppIcons.NewFolder, null),
                ("新建文本文件", AppIcons.FileText, ".txt"),
                ("新建 Markdown", AppIcons.FileMarkdown, ".md")
            ];
            for (var i = 0; i < fallback.Length; i++)
            {
                var (label, icon, ext) = fallback[i];
                var key = $"new-fb-{i}";
                var hovered = _hoveredKey == key;
                var bg = hovered ? "var(--interaction-hover)" : "transparent";
                var item = new Div
                {
                    Style = $"min-height:30px;padding:0 10px;border-radius:8px;display:flex;flex-direction:row;align-items:center;gap:8px;background:{bg};color:var(--text-primary);font-size:12.5px;cursor:pointer;white-space:nowrap;",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        CloseDropdowns();
                        if (ext == null)
                        {
                            if (OnNewFolder != null) OnNewFolder();
                            else if (_viewModel != null) RunAsync(_viewModel.CreateNewFolderAsync());
                        }
                        else
                        {
                            if (OnNewFile != null) OnNewFile(ext);
                            else if (_viewModel != null) RunAsync(_viewModel.CreateNewFileAsync(ext));
                        }
                    },
                    OnPointerEnter = _ => { _hoveredKey = key; Invalidate(); },
                    OnPointerLeave = _ => { if (_hoveredKey == key) { _hoveredKey = null; Invalidate(); } }
                };
                item.Children.Add(FluentIcon.Create(icon, 15, dark ? "#B8BEC8" : "#4A505A"));
                item.Children.Add(new Span(label));
                popup.Children.Add(item);
            }
        }

        return WrapPopupWithOuterShadow(popup, posStyle, 210f, dark);
    }

    private Div BuildSortDropdown(bool dark)
    {
        var fl = _viewModel;
        var activeSort = fl?.SortField ?? SortField.Name;
        var activeGroup = fl?.GroupField ?? GroupField.None;
        var ascending = fl?.SortAscending ?? true;
        var activePriority = fl?.SortPriority ?? SortPriority.Folders;
        var accentHex = dark ? "#8AB4FF" : "#2463D4";

        var (vpW, _) = GetViewportSize();
        var anchorRect = ResolveTriggerRect(_sortBtnRef);
        string posStyle;
        if (anchorRect is { } anchor)
        {
            var left = Math.Clamp(anchor.Right - 336f, 12f, Math.Max(12f, vpW - 348f));
            var top = anchor.Bottom + 4f;
            posStyle = $"position:fixed;top:{top:0.#}px;left:{left:0.#}px;";
        }
        else
        {
            ScheduleAnchorSnap();
            posStyle = "position:fixed;top:126px;right:84px;";
        }

        var popup = new Div
        {
            Ref = _activeDropdownPopupRef,
            Class = "toolbar-popup sort-popover",
            Style = $"padding:11px 12px 8px 12px;{ResolvePopupGlassStyle()}display:flex;flex-direction:column;gap:10px;",
            OnClick = e => e.StopPropagation()
        };

        // Top 2-column grid (排序方式 | 1px divider | 分组方式)
        var twoCol = new Div
        {
            Style = "display:grid;grid-template-columns:minmax(0, 1fr) 1px minmax(0, 1fr);gap:8px;align-items:stretch;"
        };

        var sortCol = new Div { Style = "display:flex;flex-direction:column;gap:2px;" };
        sortCol.Children.Add(new Span("排序方式")
        {
            Style = "font-size:11px;font-weight:600;color:var(--text-subtle);padding:0 6px 4px 6px;"
        });
        (SortField Field, string Label)[] sortItems =
        [
            (SortField.Name, "名称"),
            (SortField.Modified, "修改日期"),
            (SortField.Size, "大小"),
            (SortField.Type, "种类")
        ];
        foreach (var (field, label) in sortItems)
        {
            var f = field;
            sortCol.Children.Add(BuildSortOptionRow(
                $"sf-{f}",
                label,
                selected: activeSort == f,
                accentHex: accentHex,
                onClick: () => HandleSortField(f)));
        }
        twoCol.Children.Add(sortCol);

        // 1px vertical divider
        twoCol.Children.Add(new Div { Style = "width:1px;background:var(--dialog-divider);margin:2px 0;" });

        var groupCol = new Div { Style = "display:flex;flex-direction:column;gap:2px;" };
        groupCol.Children.Add(new Span("分组方式")
        {
            Style = "font-size:11px;font-weight:600;color:var(--text-subtle);padding:0 6px 4px 6px;"
        });
        (GroupField Field, string Label)[] groupItems =
        [
            (GroupField.None, "无"),
            (GroupField.Type, "种类"),
            (GroupField.Modified, "修改日期"),
            (GroupField.Size, "大小")
        ];
        foreach (var (field, label) in groupItems)
        {
            var g = field;
            groupCol.Children.Add(BuildSortOptionRow(
                $"gf-{g}",
                label,
                selected: activeGroup == g,
                accentHex: accentHex,
                onClick: () => HandleGroupField(g)));
        }
        twoCol.Children.Add(groupCol);
        popup.Children.Add(twoCol);

        // Segmented 升序 / 降序
        var dirTrack = new Div
        {
            Class = "segmented-control",
            Style = "display:grid;grid-template-columns:repeat(2, minmax(0, 1fr));gap:2px;padding:2px;border-radius:8px;background:var(--view-mode-bg);"
        };
        dirTrack.Children.Add(BuildSortSegment("升序", AppIcons.SortAsc, ascending, dark, () => HandleSortDirection(true)));
        dirTrack.Children.Add(BuildSortSegment("降序", AppIcons.SortDesc, !ascending, dark, () => HandleSortDirection(false)));
        popup.Children.Add(dirTrack);

        // 优先显示 segmented (文件 / 文件夹 / 无)
        var prioWrap = new Div { Style = "display:flex;flex-direction:column;gap:4px;" };
        prioWrap.Children.Add(new Span("优先显示")
        {
            Style = "font-size:11px;font-weight:600;color:var(--text-subtle);padding:0 6px;"
        });
        var prioTrack = new Div
        {
            Class = "segmented-control",
            Style = "display:grid;grid-template-columns:repeat(3, minmax(0, 1fr));gap:2px;padding:2px;border-radius:8px;background:var(--view-mode-bg);"
        };
        prioTrack.Children.Add(BuildSortSegment("文件", null, activePriority == SortPriority.Files, dark, () => HandleSortPriority(SortPriority.Files)));
        prioTrack.Children.Add(BuildSortSegment("文件夹", null, activePriority == SortPriority.Folders, dark, () => HandleSortPriority(SortPriority.Folders)));
        prioTrack.Children.Add(BuildSortSegment("无", null, activePriority == SortPriority.None, dark, () => HandleSortPriority(SortPriority.None)));
        prioWrap.Children.Add(prioTrack);
        popup.Children.Add(prioWrap);

        return WrapPopupWithOuterShadow(popup, posStyle, 336f, dark);
    }

    private Div BuildSortOptionRow(string key, string label, bool selected, string accentHex, Action onClick)
    {
        var hovered = _hoveredKey == key;
        var bg = selected
            ? (hovered ? "var(--interaction-selected-hover)" : "var(--interaction-selected)")
            : (hovered ? "var(--interaction-hover)" : "transparent");
        var fg = selected ? "var(--accent)" : "var(--text-primary)";
        var weight = selected ? "600" : "400";

        var row = new Div
        {
            Style = $"height:28px;padding:0 8px;border-radius:7px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;background:{bg};color:{fg};font-size:12px;font-weight:{weight};cursor:pointer;transition:background-color 110ms ease;",
            OnClick = e =>
            {
                e.StopPropagation();
                onClick();
            },
            OnPointerEnter = _ => { _hoveredKey = key; Invalidate(); },
            OnPointerLeave = _ => { if (_hoveredKey == key) { _hoveredKey = null; Invalidate(); } }
        };
        row.Children.Add(new Span(label) { Style = "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
        if (selected)
        {
            row.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Checkmark, 12, accentHex));
        }
        return row;
    }

    private static Div BuildSortSegment(string label, string? iconPath, bool active, bool dark, Action onClick)
    {
        var bg = active ? "var(--view-mode-selected)" : "transparent";
        var shadow = active ? "var(--shadow-pill-active)" : "none";
        var fg = active ? "var(--accent)" : "var(--text-secondary)";
        var weight = active ? "600" : "400";
        var iconHex = active
            ? (dark ? "#8AB4FF" : "#2463D4")
            : (dark ? "#A4AAB5" : "#59606B");

        var btn = new Div
        {
            Class = active ? "segment-btn active" : "segment-btn",
            Style = $"height:26px;border-radius:6px;display:inline-flex;flex-direction:row;align-items:center;justify-content:center;gap:5px;padding:0 6px;background:{bg};box-shadow:{shadow};color:{fg};font-size:12px;font-weight:{weight};cursor:pointer;white-space:nowrap;",
            OnClick = e =>
            {
                e.StopPropagation();
                onClick();
            }
        };
        if (!string.IsNullOrEmpty(iconPath))
        {
            btn.Children.Add(FluentIcon.CreatePathIcon(iconPath, 12, iconHex));
        }
        btn.Children.Add(new Span(label));
        return btn;
    }

    private Div BuildMoreDropdown(bool dark, bool canBatchRename)
    {
        var fl = _viewModel;
        var showColumns = fl == null || fl.ViewMode is ViewMode.List or ViewMode.Tree;
        var visibleCols = fl?.ColumnLayoutService.VisibleColumns ?? _fallbackVisibleColumns;
        var accentHex = dark ? "#8AB4FF" : "#2463D4";

        var (vpW, _) = GetViewportSize();
        var anchorRect = ResolveTriggerRect(_moreBtnRef);
        string posStyle;
        if (anchorRect is { } anchor)
        {
            var left = Math.Clamp(anchor.Right - 300f, 12f, Math.Max(12f, vpW - 312f));
            var top = anchor.Bottom + 4f;
            posStyle = $"position:fixed;top:{top:0.#}px;left:{left:0.#}px;";
        }
        else
        {
            ScheduleAnchorSnap();
            posStyle = "position:fixed;top:126px;right:16px;";
        }

        var popup = new Div
        {
            Ref = _activeDropdownPopupRef,
            Class = "toolbar-popup more-panel",
            Style = $"padding:11px 12px;{ResolvePopupGlassStyle()}display:flex;flex-direction:column;gap:12px;",
            OnClick = e => e.StopPropagation()
        };

        // ── 显示列 (List / Tree only) ──
        if (showColumns)
        {
            var colSection = new Div { Style = "display:flex;flex-direction:column;gap:6px;" };
            colSection.Children.Add(new Span("显示列")
            {
                Style = "font-size:11px;font-weight:600;color:var(--text-subtle);padding:0 2px;"
            });

            var row1 = new Div { Style = "display:grid;grid-template-columns:102px minmax(0, 1fr) minmax(0, 1fr);gap:6px;" };
            row1.Children.Add(BuildColumnChip(FileListColumn.Modified, "修改日期", (visibleCols & FileListColumns.Modified) != 0, accentHex));
            row1.Children.Add(BuildColumnChip(FileListColumn.Size, "大小", (visibleCols & FileListColumns.Size) != 0, accentHex));
            row1.Children.Add(BuildColumnChip(FileListColumn.Type, "种类", (visibleCols & FileListColumns.Type) != 0, accentHex));
            colSection.Children.Add(row1);

            var row2 = new Div { Style = "display:grid;grid-template-columns:repeat(2, minmax(0, 1fr));gap:6px;" };
            row2.Children.Add(BuildColumnChip(FileListColumn.Created, "创建时间", (visibleCols & FileListColumns.Created) != 0, accentHex));
            row2.Children.Add(BuildColumnChip(FileListColumn.Extension, "扩展名", (visibleCols & FileListColumns.Extension) != 0, accentHex));
            colSection.Children.Add(row2);

            popup.Children.Add(colSection);
        }

        // ── 工具 Bento grid ──
        var toolsSection = new Div { Style = "display:flex;flex-direction:column;gap:6px;" };
        toolsSection.Children.Add(new Span("工具")
        {
            Style = "font-size:11px;font-weight:600;color:var(--text-subtle);padding:0 2px;"
        });

        var toolsGrid = new Div
        {
            Style = "display:grid;grid-template-columns:repeat(2, minmax(0, 1fr));gap:6px;"
        };

        if (_showTagsInMore && _hiddenTagNodes.Count > 0)
        {
            var tagPair = TwoTone.Paths[AppIcons.Tag];
            toolsGrid.Children.Add(BuildToolTile(
                "tool-tags-overflow",
                "更多收藏夹",
                FluentIcon.CreateTwoTone(tagPair.Primary, tagPair.Accent, 16, dark ? "#ECEEF2" : "#374151", dark ? "#59DBFE" : "#0284C7"),
                enabled: true,
                fullWidth: false,
                trailingChevron: false,
                onClick: () =>
                {
                    _openDropdown = "tags-overflow";
                    _anchorRect = _moreBtnRef.Current?.GetBoundingClientRect();
                    _hoveredKey = null;
                    Invalidate();
                }));
        }

        toolsGrid.Children.Add(BuildToolTile(
            "tool-collections",
            "管理收藏夹",
            FluentIcon.Create(AppIcons.StarOutline, 14, dark ? "#B8BEC8" : "#4A505A"),
            enabled: true,
            fullWidth: false,
            trailingChevron: false,
            onClick: () =>
            {
                CloseDropdowns();
                OnManageCollections?.Invoke();
            }));

        var renamePair = TwoTone.Paths[AppIcons.Rename];
        toolsGrid.Children.Add(BuildToolTile(
            "tool-rename",
            "批量重命名",
            FluentIcon.CreateTwoTone(renamePair.Primary, renamePair.Accent, 16, dark ? "#ECEEF2" : "#374151", dark ? "#59DBFE" : "#0284C7"),
            enabled: canBatchRename,
            fullWidth: false,
            trailingChevron: false,
            onClick: () =>
            {
                // The popover may have been rendered before selection/navigation changed.
                if (!CanBatchRenameSelection) return;
                CloseDropdowns();
                if (OnBatchRename != null) OnBatchRename();
                else _viewModel?.RaiseRequestBatchRename();
            }));

        var serverFullWidth = !(_showTagsInMore && _hiddenTagNodes.Count > 0);
        toolsGrid.Children.Add(BuildToolTile(
            "tool-server",
            "连接远程服务器",
            FluentIcon.Create(AppIcons.ExternalDrive, 14, dark ? "#B8BEC8" : "#4A505A"),
            enabled: true,
            fullWidth: serverFullWidth,
            trailingChevron: serverFullWidth,
            onClick: () =>
            {
                CloseDropdowns();
                OnConnectServer?.Invoke();
            }));

        toolsSection.Children.Add(toolsGrid);
        popup.Children.Add(toolsSection);

        return WrapPopupWithOuterShadow(popup, posStyle, 300f, dark);
    }

    private Div BuildTagsOverflowDropdown(
        IReadOnlyList<FileTagNode> nodes,
        string title,
        global::AwAUI.Rect? anchorRect,
        bool dark)
    {
        const float popupWidth = 240f;
        var (vpW, _) = GetViewportSize();
        string posStyle;
        if (anchorRect is { Width: > 0, Height: > 0 } anchor)
        {
            var left = Math.Clamp(anchor.Left, 12f, Math.Max(12f, vpW - popupWidth - 12f));
            var top = anchor.Bottom + 4f;
            posStyle = $"position:fixed;top:{top:0.#}px;left:{left:0.#}px;";
        }
        else
        {
            ScheduleAnchorSnap();
            posStyle = $"position:fixed;top:126px;right:{Math.Max(16f, 240f):0.#}px;";
        }

        var popup = new Div
        {
            Ref = _activeDropdownPopupRef,
            Class = "toolbar-popup tags-overflow-popup",
            Style = $"padding:6px;{ResolvePopupGlassStyle()}display:flex;flex-direction:column;gap:2px;",
            OnClick = e => e.StopPropagation()
        };

        // TagMenuHeader: title left + 管理 action right
        var header = new Div
        {
            Style = "height:28px;padding:0 6px 0 8px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;"
        };
        header.Children.Add(new Span(title)
        {
            Style = "font-size:12px;font-weight:600;color:var(--text-secondary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });
        var manageKey = "tag-ov-manage";
        var manageBtn = new Div
        {
            Style = $"height:22px;padding:0 8px;border-radius:5px;font-size:11.5px;color:var(--accent);background:{(_hoveredKey == manageKey ? "var(--interaction-hover)" : "transparent")};display:inline-flex;align-items:center;cursor:pointer;white-space:nowrap;",
            OnClick = e =>
            {
                e.StopPropagation();
                CloseDropdowns();
                OnManageCollections?.Invoke();
            },
            OnPointerEnter = _ => { _hoveredKey = manageKey; Invalidate(); },
            OnPointerLeave = _ => { if (_hoveredKey == manageKey) { _hoveredKey = null; Invalidate(); } }
        };
        manageBtn.Children.Add(new Span("管理"));
        header.Children.Add(manageBtn);
        popup.Children.Add(header);

        popup.Children.Add(new Div { Style = "height:1px;margin:2px 6px;background:var(--dialog-divider);" });

        var list = new Div
        {
            Style = "display:flex;flex-direction:column;gap:1px;max-height:320px;overflow-y:auto;"
        };

        void AppendNodes(IReadOnlyList<FileTagNode> items, int depth)
        {
            foreach (var node in items)
            {
                var t = node.Tag;
                var key = $"tag-ov-{depth}-{t.Name}";
                var hovered = _hoveredKey == key;
                var hasChildren = node.Children.Count > 0;
                var expanded = hasChildren && string.Equals(_expandedTagGroupName, t.Name, StringComparison.OrdinalIgnoreCase);
                var iconHex = t.ColorId != 0 && !string.IsNullOrWhiteSpace(t.ColorHex)
                    ? t.ColorHex
                    : (dark ? "#B8BEC8" : "#4A505A");
                var row = new Div
                {
                    Style = $"min-height:30px;padding:0 10px 0 {10 + depth * 14}px;border-radius:8px;display:flex;flex-direction:row;align-items:center;gap:8px;background:{(hovered ? "var(--interaction-hover)" : "transparent")};color:var(--text-primary);font-size:12.5px;cursor:pointer;white-space:nowrap;",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        CloseDropdowns();
                        if (OnTagFilterClick != null) OnTagFilterClick(t.Name);
                        else if (_viewModel != null) RunAsync(_viewModel.NavigateToTagAsync(t));
                    },
                    OnPointerEnter = _ => { _hoveredKey = key; Invalidate(); },
                    OnPointerLeave = _ => { if (_hoveredKey == key) { _hoveredKey = null; Invalidate(); } }
                };
                row.Attributes["title"] = t.DisplayName;
                row.Children.Add(FluentIcon.CreatePathIcon(FileTagTree.IconGeometry(node), 14, iconHex));
                row.Children.Add(new Span(t.DisplayName)
                {
                    Style = "flex:1;min-width:0;max-width:200px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                if (hasChildren)
                {
                    var expandBtn = new Div
                    {
                        Style = "width:18px;height:18px;border-radius:4px;display:inline-flex;align-items:center;justify-content:center;flex-shrink:0;",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            _expandedTagGroupName = expanded ? null : t.Name;
                            Invalidate();
                        }
                    };
                    var chev = FluentIcon.CreatePathIcon(AppIcons.ChevronRight, 10, dark ? "#8E98A8" : "#737A86");
                    if (expanded) chev.Style = "width:10px;height:10px;transform:rotate(90deg);";
                    expandBtn.Children.Add(chev);
                    row.Children.Add(expandBtn);
                }
                list.Children.Add(row);
                if (expanded)
                    AppendNodes(node.Children, depth + 1);
            }
        }

        AppendNodes(nodes, 0);
        popup.Children.Add(list);
        return WrapPopupWithOuterShadow(popup, posStyle, popupWidth, dark);
    }

    private Div BuildColumnChip(FileListColumn column, string label, bool isChecked, string accentHex)
    {
        var key = $"col-{column}";
        var hovered = _hoveredKey == key;
        var bg = isChecked
            ? (hovered ? "var(--interaction-selected-hover)" : "var(--interaction-selected)")
            : (hovered ? "var(--more-tile-hover)" : "var(--more-tile-bg)");
        var fg = isChecked ? "var(--accent)" : (hovered ? "var(--text-primary)" : "var(--text-secondary)");
        var weight = isChecked ? "600" : "500";

        var chip = new Div
        {
            Style = $"height:32px;padding:0 10px;border-radius:7px;background:{bg};color:{fg};font-size:12px;font-weight:{weight};display:inline-flex;flex-direction:row;align-items:center;justify-content:center;gap:5px;cursor:pointer;white-space:nowrap;transition:background-color 110ms ease;",
            OnClick = e =>
            {
                e.StopPropagation();
                HandleColumnToggle(column);
            },
            OnPointerEnter = _ => { _hoveredKey = key; Invalidate(); },
            OnPointerLeave = _ => { if (_hoveredKey == key) { _hoveredKey = null; Invalidate(); } }
        };
        if (isChecked)
        {
            chip.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Checkmark, 10, accentHex));
        }
        chip.Children.Add(new Span(label));
        return chip;
    }

    private Div BuildToolTile(
        string key,
        string label,
        Node icon,
        bool enabled,
        bool fullWidth,
        bool trailingChevron,
        Action onClick)
    {
        var hovered = _hoveredKey == key && enabled;
        var bg = hovered ? "var(--more-tile-hover)" : "var(--more-tile-bg)";
        var fg = enabled ? "var(--text-primary)" : "var(--text-subtle)";
        var spanStyle = fullWidth ? "grid-column:1 / span 2;" : "";
        var opacity = enabled ? "1" : "0.52";
        var cursor = enabled ? "pointer" : "default";

        var tile = new Div
        {
            Style = $"{spanStyle}height:38px;padding:0 11px;border-radius:7px;background:{bg};color:{fg};font-size:12px;font-weight:500;opacity:{opacity};display:flex;flex-direction:row;align-items:center;gap:8px;cursor:{cursor};box-sizing:border-box;transition:background-color 110ms ease;",
            OnClick = e =>
            {
                e.StopPropagation();
                if (enabled) onClick();
            },
            OnPointerEnter = _ => { if (enabled) { _hoveredKey = key; Invalidate(); } },
            OnPointerLeave = _ => { if (_hoveredKey == key) { _hoveredKey = null; Invalidate(); } }
        };
        tile.Children.Add(icon);
        tile.Children.Add(new Span(label)
        {
            Style = "flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });
        if (trailingChevron)
        {
            tile.Children.Add(FluentIcon.CreatePathIcon(
                AppIcons.ChevronRight,
                10,
                ThemeStylesheet.IsDark ? "#8E98A8" : "#737A86"));
        }
        return tile;
    }
}
