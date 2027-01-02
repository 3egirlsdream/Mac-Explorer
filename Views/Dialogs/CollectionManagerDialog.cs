using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Views.Dialogs;

/// <summary>
/// Compact macOS settings-style collection/tag hierarchy manager rendered inside AwModalHost.
/// Supports expand/collapse, root &amp; child creation, inline rename, 7 Apple Finder colors + custom hex,
/// move up/down, indent/outdent, pin toggle, and metadata-only deletion with confirmation.
/// </summary>
public static class CollectionManagerDialog
{
    internal static void EnsureStyles() => CollectionManagerContent.EnsureStyles();
    public static long Show(IFileTagService? tagService, Action? onChanged = null)
    {
        return AwModalHost.Show(
            Loc("collections.manager.title", "管理收藏夹"),
            _ => new CollectionManagerContent(tagService, onChanged),
            width: 460,
            maxHeight: 600);
    }

    public static Node BuildContentForTest(IFileTagService? tagService)
        => new CollectionManagerContent(tagService, null);

    private static string Loc(string key, string fallback)
    {
        var text = LocalizationText.Get(key);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? fallback
            : text;
    }

    private sealed class CollectionManagerContent : global::AwAUI.UI.Component
    {
        private const string StyleSheetName = "macexplorer.collection-manager";
        private static bool _stylesRegistered;

        private readonly IFileTagService? _tagService;
        private readonly Action? _onChanged;
        private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _customHexOverrides = new(StringComparer.OrdinalIgnoreCase);

        private FileTag[] _tags = [];
        private string _searchQuery = string.Empty;
        private string? _selectedName;
        private string? _editingTargetName;
        private bool _isCreating;
        private string? _draftParentName;
        private string _draftText = string.Empty;
        private string _hexDraft = string.Empty;
        private bool _showColorBar;
        private bool _busy;
        private string? _errorMessage;
        private bool _loaded;
        private bool _refreshQueued;
        private EventHandler? _tagsChangedHandler;
        private Action<bool>? _themeChangedHandler;

        public CollectionManagerContent(IFileTagService? tagService, Action? onChanged)
        {
            _tagService = tagService;
            _onChanged = onChanged;
            EnsureStyles();
        }

        internal static void EnsureStyles()
        {
            if (_stylesRegistered) return;
            _stylesRegistered = true;
            AppStyleSheets.RegisterOrUpdate("""
.cm-root {
  display: flex;
  flex-direction: column;
  padding: 12px 16px 14px 16px;
  gap: 10px;
  min-height: 300px;
  max-height: 540px;
  box-sizing: border-box;
}
.cm-search-bar {
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 6px;
  height: 30px;
  padding: 0 10px;
  border-radius: 8px;
  background: var(--dialog-group-bg);
  box-shadow: var(--shadow-control);
  flex-shrink: 0;
}
.cm-inline-input {
  flex: 1;
  min-width: 0;
  height: 24px;
  padding: 0 4px;
  border: none;
  outline: none;
  background: transparent;
  color: var(--text-primary);
  font-size: 13px;
  caret-color: var(--input-caret);
}
.cm-tree-scroll {
  flex: 1;
  min-height: 180px;
  max-height: 340px;
  overflow-y: auto;
  overflow-x: hidden;
  padding: 4px;
  border-radius: var(--radius-lg);
  background: var(--dialog-group-bg);
  box-shadow: var(--shadow-settings);
  display: flex;
  flex-direction: column;
  gap: 1px;
}
.cm-row {
  display: flex;
  flex-direction: row;
  align-items: center;
  min-height: 32px;
  padding: 2px 6px;
  border-radius: 7px;
  gap: 4px;
  box-sizing: border-box;
  cursor: pointer;
  transition: background-color 90ms ease;
}
.cm-row:hover {
  background: var(--interaction-hover);
}
.cm-row.selected {
  background: var(--interaction-selected);
}
.cm-chevron-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 18px;
  height: 22px;
  border-radius: 4px;
  background: transparent;
  flex-shrink: 0;
  cursor: pointer;
}
.cm-chevron-btn:hover {
  background: var(--interaction-hover);
}
.cm-chevron-spacer {
  width: 18px;
  height: 22px;
  flex-shrink: 0;
}
.cm-row-label {
  flex: 1;
  min-width: 0;
  font-size: 13px;
  color: var(--text-primary);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.cm-row-count {
  font-size: 11px;
  color: var(--text-muted);
  margin: 0 4px 0 2px;
  flex-shrink: 0;
}
.cm-row-actions {
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 1px;
  flex-shrink: 0;
}
.cm-icon-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 22px;
  height: 22px;
  border-radius: 5px;
  background: transparent;
  cursor: pointer;
  flex-shrink: 0;
  transition: background-color 90ms ease;
}
.cm-icon-btn:hover {
  background: var(--interaction-hover);
}
.cm-icon-btn.disabled {
  opacity: 0.35;
  cursor: default;
}
.cm-color-dot {
  width: 14px;
  height: 14px;
  border-radius: 999px;
  flex-shrink: 0;
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  transition: transform 90ms ease;
}
.cm-color-dot:hover {
  transform: scale(1.12);
}
.cm-color-bar {
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
  padding: 8px 12px;
  border-radius: var(--radius-lg);
  background: var(--dialog-group-bg);
  box-shadow: var(--shadow-settings);
  flex-wrap: wrap;
}
.cm-hex-box {
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 4px;
  height: 24px;
  padding: 0 6px;
  border-radius: 6px;
  background: var(--interaction-hover);
  margin-left: auto;
}
.cm-hex-input {
  width: 68px;
  height: 22px;
  border: none;
  outline: none;
  background: transparent;
  font-family: var(--font-mono);
  font-size: 11.5px;
  color: var(--text-primary);
  caret-color: var(--input-caret);
}
.cm-footer {
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
  padding-top: 8px;
  border-top: 1px solid var(--dialog-divider);
  flex-shrink: 0;
}
.cm-footer-group {
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 4px;
}
.cm-error {
  font-size: 11.5px;
  color: var(--danger);
  padding: 0 4px;
  line-height: 1.4;
}
.cm-hint {
  font-size: 11px;
  color: var(--text-muted);
  padding: 0 4px;
  line-height: 1.3;
}
.cm-empty {
  padding: 28px 12px;
  text-align: center;
  font-size: 12.5px;
  color: var(--text-muted);
}
""", StyleSheetName);
        }

        protected override void OnMount()
        {
            base.OnMount();
            _themeChangedHandler = _ => Invalidate();
            ThemeStylesheet.Changed += _themeChangedHandler;

            if (_tagService != null)
            {
                _tagsChangedHandler = (_, _) => QueueRefresh();
                _tagService.TagsChanged += _tagsChangedHandler;
                if (!_loaded)
                {
                    _loaded = true;
                    FireAndForget(RefreshAsync());
                }
            }
        }

        protected override void OnUnmount()
        {
            if (_tagService != null && _tagsChangedHandler != null)
                _tagService.TagsChanged -= _tagsChangedHandler;
            _tagsChangedHandler = null;

            if (_themeChangedHandler != null)
                ThemeStylesheet.Changed -= _themeChangedHandler;
            _themeChangedHandler = null;

            base.OnUnmount();
        }

        private void QueueRefresh()
        {
            if (_refreshQueued || IsEditingInline) return;
            _refreshQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _refreshQueued = false;
                if (IsMounted && !IsEditingInline)
                    FireAndForget(RefreshAsync());
            });
        }

        private bool IsEditingInline => _isCreating || _editingTargetName != null;

        private FileTag? SelectedTag =>
            _selectedName == null
                ? null
                : _tags.FirstOrDefault(t => SameName(t.Name, _selectedName));

        private async Task RefreshAsync()
        {
            if (_tagService == null) return;
            try
            {
                var loaded = await _tagService.GetSidebarTagsAsync().ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    _tags = loaded.ToArray();
                    if (_isCreating && _draftParentName != null && !_tags.Any(t => SameName(t.Name, _draftParentName)))
                        _draftParentName = null;
                    if (_editingTargetName != null && !_tags.Any(t => SameName(t.Name, _editingTargetName)))
                        _editingTargetName = null;
                    if (_selectedName == null || !_tags.Any(t => SameName(t.Name, _selectedName)))
                        _selectedName = FileTagTree.Build(_tags).FirstOrDefault()?.Tag.Name;
                    SyncHexDraftFromSelection();
                    if (IsMounted) Invalidate();
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => ShowError(ex.Message));
            }
        }

        protected override Node Build()
        {
            var dark = ThemeStylesheet.IsDark;
            var muted = dark ? "#9CA3AF" : "#6B7280";
            var root = new Div { Class = "cm-root" };

            if (_tagService == null)
            {
                var emptyBox = new Div { Class = "cm-tree-scroll" };
                emptyBox.Children.Add(new Div { Class = "cm-empty", Children = { new Span("标签服务不可用") } });
                root.Children.Add(emptyBox);
                return root;
            }

            // Search / filter bar
            var searchBar = new Div { Class = "cm-search-bar" };
            searchBar.Children.Add(FluentIcon.Create(AppIcons.Search, 14, muted));
            searchBar.Children.Add(new global::AwAUI.UI.Input
            {
                Class = "cm-inline-input",
                Placeholder = Loc("collections.search_placeholder", "搜索收藏夹…"),
                Value = _searchQuery,
                OnInput = e =>
                {
                    _searchQuery = e.Value ?? string.Empty;
                    Invalidate();
                }
            });
            if (!string.IsNullOrEmpty(_searchQuery))
            {
                var clearBtn = CreateIconButton(AppIcons.Close, 10, muted, "清空", () =>
                {
                    _searchQuery = string.Empty;
                    Invalidate();
                });
                searchBar.Children.Add(clearBtn);
            }
            root.Children.Add(searchBar);

            // Hierarchical tree list
            var treeScroll = new Div { Class = "cm-tree-scroll" };
            var allRoots = FileTagTree.Build(_tags);
            var query = _searchQuery.Trim();
            var roots = string.IsNullOrEmpty(query) ? allRoots : FilterNodes(allRoots, query);

            if (_isCreating && _draftParentName == null)
                treeScroll.Children.Add(BuildDraftRow(0, dark));

            foreach (var node in roots)
                AppendNodeRows(treeScroll, node, 0, forceExpand: !string.IsNullOrEmpty(query), dark, muted);

            if (treeScroll.Children.Count == 0)
            {
                var emptyText = string.IsNullOrEmpty(query)
                    ? Loc("tags.empty", "暂无收藏夹")
                    : Loc("collections.no_match", "没有匹配的收藏夹");
                treeScroll.Children.Add(new Div { Class = "cm-empty", Children = { new Span(emptyText) } });
            }
            root.Children.Add(AppScrollArea.Wrap(
                treeScroll,
                hostStyle: "position:relative;flex:1;min-height:180px;max-height:340px;display:flex;flex-direction:column;overflow:visible;",
                key: "cm-tree-scroll-area"));

            // Color picker bar for selected custom tag
            var selected = SelectedTag;
            if (_showColorBar && selected is { IsCustom: true })
                root.Children.Add(BuildColorPickerBar(selected, dark, muted));

            // Error / hint
            if (!string.IsNullOrEmpty(_errorMessage))
                root.Children.Add(new Span(_errorMessage) { Class = "cm-error" });
            else
                root.Children.Add(new Span("删除收藏夹仅移除标签分类，不会删除磁盘文件。") { Class = "cm-hint" });

            // Footer actions
            var footer = new Div { Class = "cm-footer" };
            var leftActions = new Div { Class = "cm-footer-group" };
            leftActions.Children.Add(GlobalControls.Button(
                Loc("collections.new", "新建收藏夹"),
                () => BeginCreate(null),
                "ghost",
                compact: true,
                iconPath: AppIcons.Plus,
                iconSize: 12,
                enabled: !IsEditingInline && !_busy));
            leftActions.Children.Add(GlobalControls.Button(
                Loc("collections.new_child", "新建子项"),
                () =>
                {
                    if (SelectedTag is { } parent) BeginCreate(parent.Name);
                },
                "ghost",
                compact: true,
                iconPath: AppIcons.StarAdd,
                iconSize: 12,
                enabled: !IsEditingInline && !_busy && SelectedTag != null));
            footer.Children.Add(leftActions);

            var rightActions = new Div { Class = "cm-footer-group" };
            if (selected is { IsCustom: true })
            {
                var canUp = CanMoveSibling(selected, -1);
                var canDown = CanMoveSibling(selected, 1);
                var canIndent = CanIndent(selected);
                var canOutdent = selected.ParentName != null;

                rightActions.Children.Add(CreateIconButton(AppIcons.ChevronUp, 12, muted, "上移",
                    () => FireAndForget(MoveSiblingAsync(selected, -1)), enabled: canUp && !_busy && !IsEditingInline));
                rightActions.Children.Add(CreateIconButton(AppIcons.ChevronDown, 12, muted, "下移",
                    () => FireAndForget(MoveSiblingAsync(selected, 1)), enabled: canDown && !_busy && !IsEditingInline));
                rightActions.Children.Add(CreateIconButton(AppIcons.ChevronRight, 12, muted, "缩进为子级",
                    () => FireAndForget(IndentAsync(selected)), enabled: canIndent && !_busy && !IsEditingInline));
                rightActions.Children.Add(CreateIconButton(AppIcons.ChevronRight, 12, muted, "移至上一级",
                    () => FireAndForget(OutdentAsync(selected)), enabled: canOutdent && !_busy && !IsEditingInline, flipX: true));

                var colorDotBtn = new Div
                {
                    Class = "cm-icon-btn",
                    OnClick = _ =>
                    {
                        _showColorBar = !_showColorBar;
                        SyncHexDraftFromSelection();
                        Invalidate();
                    }
                };
                colorDotBtn.Attributes["title"] = "设置颜色";
                colorDotBtn.Children.Add(new Div
                {
                    Style = $"width:11px;height:11px;border-radius:999px;background:{ResolveDisplayColor(selected)};box-shadow:inset 0 0 0 1px rgba(0,0,0,0.16);"
                });
                rightActions.Children.Add(colorDotBtn);
            }
            footer.Children.Add(rightActions);
            root.Children.Add(footer);

            return root;
        }

        private void AppendNodeRows(Div container, FileTagNode node, int depth, bool forceExpand, bool dark, string muted)
        {
            var tag = node.Tag;
            var hasDraftChild = _isCreating && SameName(_draftParentName, tag.Name);
            var isExpanded = forceExpand || hasDraftChild || _expanded.Contains(tag.Name);
            var isSelected = SameName(_selectedName, tag.Name);
            var isEditing = !_isCreating && SameName(_editingTargetName, tag.Name);
            var indent = Math.Min(depth * 18, 90);

            var row = new Div
            {
                Class = isSelected ? "cm-row selected" : "cm-row",
                Style = $"padding-left:{6 + indent}px;",
                OnClick = _ =>
                {
                    if (isEditing) return;
                    SelectTag(tag.Name);
                }
            };

            // Expand / collapse chevron
            if (node.Children.Count > 0 || hasDraftChild)
            {
                var chevron = new Div
                {
                    Class = "cm-chevron-btn",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        ToggleExpand(tag.Name);
                    }
                };
                chevron.Children.Add(FluentIcon.Create(
                    isExpanded ? AppIcons.ChevronDown : AppIcons.ChevronRight,
                    FluentIcon.TreeChevronSize,
                    FluentIcon.ResolveTreeChevronHex(dark)));
                row.Children.Add(chevron);
            }
            else
            {
                row.Children.Add(new Div { Class = "cm-chevron-spacer" });
            }

            // Color dot / tag icon
            var displayHex = ResolveDisplayColor(tag);
            if (tag.ColorId != 0 || _customHexOverrides.ContainsKey(tag.Name))
            {
                var dot = new Div
                {
                    Class = "cm-color-dot",
                    Style = $"width:11px;height:11px;margin:0 2px;background:{displayHex};box-shadow:inset 0 0 0 1px {(dark ? "rgba(255,255,255,0.22)" : "rgba(0,0,0,0.12)")};",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        SelectTag(tag.Name);
                        if (tag.IsCustom)
                        {
                            _showColorBar = true;
                            SyncHexDraftFromSelection();
                            Invalidate();
                        }
                    }
                };
                dot.Attributes["title"] = tag.IsCustom ? "点击修改颜色" : tag.DisplayName;
                row.Children.Add(dot);
            }
            else
            {
                row.Children.Add(FluentIcon.Create(FileTagTree.IconGeometry(node), 14, muted));
            }

            if (isEditing)
            {
                row.Children.Add(BuildInlineEditor(tag.DisplayName, "重命名收藏夹"));
                row.Children.Add(CreateIconButton(AppIcons.Checkmark, 12, dark ? "#34D399" : "#20A844", "保存",
                    () => FireAndForget(CommitInlineEditAsync())));
                row.Children.Add(CreateIconButton(AppIcons.Close, 10, muted, "取消", CancelInlineEdit));
            }
            else
            {
                var label = new Span(tag.DisplayName)
                {
                    Class = "cm-row-label",
                    OnDoubleClick = e =>
                    {
                        e.StopPropagation();
                        BeginRename(tag);
                    }
                };
                label.Attributes["title"] = tag.DisplayName;
                row.Children.Add(label);

                var actions = new Div { Class = "cm-row-actions" };
                actions.Children.Add(CreateIconButton(
                    tag.IsPinned ? AppIcons.PinOff : AppIcons.Pin,
                    12,
                    tag.IsPinned ? (dark ? "#8AB4FF" : "#2463D4") : muted,
                    tag.IsPinned ? "取消固定到首页" : "固定到首页",
                    () => FireAndForget(TogglePinAsync(tag)),
                    enabled: !_busy && !IsEditingInline));
                actions.Children.Add(CreateIconButton(AppIcons.Plus, 12, muted, "添加子收藏夹",
                    () => BeginCreate(tag.Name),
                    enabled: !_busy && !IsEditingInline));
                actions.Children.Add(CreateIconButton(AppIcons.Edit, 12, muted, "重命名",
                    () => BeginRename(tag),
                    enabled: !_busy && !IsEditingInline));
                if (tag.IsCustom)
                {
                    actions.Children.Add(CreateIconButton(AppIcons.Delete, 12, dark ? "#F87171" : "#E52636", "删除收藏夹",
                        () => FireAndForget(ConfirmAndDeleteAsync(tag)),
                        enabled: !_busy && !IsEditingInline));
                }
                row.Children.Add(actions);

                if (tag.ItemCount > 0)
                    row.Children.Add(new Span(tag.ItemCount.ToString(CultureInfo.InvariantCulture)) { Class = "cm-row-count" });
            }

            container.Children.Add(row);

            if (isExpanded)
            {
                if (hasDraftChild)
                    container.Children.Add(BuildDraftRow(depth + 1, dark));
                foreach (var child in node.Children)
                    AppendNodeRows(container, child, depth + 1, forceExpand, dark, muted);
            }
        }

        private Div BuildDraftRow(int depth, bool dark)
        {
            var muted = dark ? "#9CA3AF" : "#6B7280";
            var indent = Math.Min(depth * 18, 90);
            var row = new Div
            {
                Class = "cm-row selected",
                Style = $"padding-left:{6 + indent}px;"
            };
            row.Children.Add(new Div { Class = "cm-chevron-spacer" });
            row.Children.Add(FluentIcon.Create(AppIcons.Tag, 14, muted));
            row.Children.Add(BuildInlineEditor(string.Empty, _draftParentName == null ? "新收藏夹名称" : "子收藏夹名称"));
            row.Children.Add(CreateIconButton(AppIcons.Checkmark, 12, dark ? "#34D399" : "#20A844", "创建",
                () => FireAndForget(CommitInlineEditAsync())));
            row.Children.Add(CreateIconButton(AppIcons.Close, 10, muted, "取消", CancelInlineEdit));
            return row;
        }

        private global::AwAUI.UI.Input BuildInlineEditor(string initialValue, string placeholder)
        {
            return new global::AwAUI.UI.Input
            {
                Class = "cm-inline-input",
                Value = string.IsNullOrEmpty(_draftText) ? initialValue : _draftText,
                Placeholder = placeholder,
                OnInput = e =>
                {
                    _draftText = e.Value ?? string.Empty;
                    _errorMessage = null;
                },
                OnSubmit = e =>
                {
                    _draftText = e.Value ?? _draftText;
                    FireAndForget(CommitInlineEditAsync());
                },
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Escape")
                        CancelInlineEdit();
                }
            };
        }

        private Div BuildColorPickerBar(FileTag tag, bool dark, string muted)
        {
            var bar = new Div { Class = "cm-color-bar" };
            bar.Children.Add(new Span("颜色") { Style = "font-size:12px;color:var(--text-secondary);flex-shrink:0;" });

            // None / reset dot
            var resetSelected = tag.ColorId == 0 && !_customHexOverrides.ContainsKey(tag.Name);
            var resetRing = resetSelected
                ? $"box-shadow:0 0 0 2px {(dark ? "#1B1D21" : "#FFFFFF")}, 0 0 0 3.5px var(--accent);"
                : $"box-shadow:inset 0 0 0 1px {(dark ? "rgba(255,255,255,0.28)" : "rgba(0,0,0,0.22)")};";
            var resetDot = new Div
            {
                Class = "cm-color-dot",
                Style = $"background:transparent;{resetRing}",
                OnClick = _ => FireAndForget(ApplyColorIdAsync(tag, 0))
            };
            resetDot.Attributes["title"] = "无颜色";
            bar.Children.Add(resetDot);

            foreach (var color in FileTagCatalog.FinderColors)
            {
                var captured = color;
                var isActive = tag.ColorId == color.ColorId && !_customHexOverrides.ContainsKey(tag.Name);
                var ring = isActive
                    ? $"box-shadow:0 0 0 2px {(dark ? "#1B1D21" : "#FFFFFF")}, 0 0 0 3.5px {color.ColorHex};"
                    : $"box-shadow:inset 0 0 0 1px {(dark ? "rgba(255,255,255,0.16)" : "rgba(0,0,0,0.12)")};";
                var dot = new Div
                {
                    Class = "cm-color-dot",
                    Style = $"background:{color.ColorHex};{ring}",
                    OnClick = _ => FireAndForget(ApplyColorIdAsync(tag, captured.ColorId))
                };
                dot.Attributes["title"] = color.Name;
                if (isActive)
                    dot.Children.Add(FluentIcon.Create(AppIcons.Checkmark, 9, "#FFFFFF"));
                bar.Children.Add(dot);
            }

            // Custom hex input
            var hexWrap = new Div { Class = "cm-hex-box" };
            var swatchHex = TryNormalizeHex(_hexDraft) ?? ResolveDisplayColor(tag);
            hexWrap.Children.Add(new Div
            {
                Style = $"width:10px;height:10px;border-radius:999px;background:{swatchHex};flex-shrink:0;"
            });
            hexWrap.Children.Add(new global::AwAUI.UI.Input
            {
                Class = "cm-hex-input",
                Placeholder = "#RRGGBB",
                Value = _hexDraft,
                OnInput = e => _hexDraft = e.Value ?? string.Empty,
                OnSubmit = e =>
                {
                    _hexDraft = e.Value ?? _hexDraft;
                    FireAndForget(ApplyCustomHexAsync(tag, _hexDraft));
                }
            });
            hexWrap.Children.Add(CreateIconButton(AppIcons.Checkmark, 11, muted, "应用自定义色值",
                () => FireAndForget(ApplyCustomHexAsync(tag, _hexDraft))));
            bar.Children.Add(hexWrap);

            return bar;
        }

        private void SelectTag(string name)
        {
            if (SameName(_selectedName, name)) return;
            _selectedName = name;
            _errorMessage = null;
            SyncHexDraftFromSelection();
            Invalidate();
        }

        private void SyncHexDraftFromSelection()
        {
            if (SelectedTag is { } tag)
                _hexDraft = ResolveDisplayColor(tag);
            else
                _hexDraft = string.Empty;
        }

        private string ResolveDisplayColor(FileTag tag)
            => _customHexOverrides.TryGetValue(tag.Name, out var hex)
                ? hex
                : (tag.ColorId != 0 ? FileTagCatalog.ColorHex(tag.ColorId) : FileTagCatalog.CustomTagColor);

        private void ToggleExpand(string name)
        {
            if (!_expanded.Remove(name))
                _expanded.Add(name);
            Invalidate();
        }

        private void BeginCreate(string? parentName)
        {
            _isCreating = true;
            _editingTargetName = null;
            _draftParentName = parentName;
            _draftText = string.Empty;
            _errorMessage = null;
            if (parentName != null)
                ExpandAncestors(parentName, includeSelf: true);
            Invalidate();
        }

        private void BeginRename(FileTag tag)
        {
            _isCreating = false;
            _draftParentName = null;
            _selectedName = tag.Name;
            _editingTargetName = tag.Name;
            _draftText = tag.DisplayName;
            _errorMessage = null;
            ExpandAncestors(tag.Name, includeSelf: false);
            Invalidate();
        }

        private void CancelInlineEdit()
        {
            _isCreating = false;
            _editingTargetName = null;
            _draftParentName = null;
            _draftText = string.Empty;
            _errorMessage = null;
            Invalidate();
        }

        private void ExpandAncestors(string name, bool includeSelf)
        {
            if (includeSelf) _expanded.Add(name);
            var current = _tags.FirstOrDefault(t => SameName(t.Name, name));
            var guard = 0;
            while (current?.ParentName != null && guard++ < 64)
            {
                _expanded.Add(current.ParentName);
                current = _tags.FirstOrDefault(t => SameName(t.Name, current.ParentName));
            }
        }

        private async Task CommitInlineEditAsync()
        {
            if (_tagService == null || _busy) return;
            var text = _draftText.Trim();
            if (_isCreating)
            {
                if (string.IsNullOrEmpty(text))
                {
                    CancelInlineEdit();
                    return;
                }
                var parent = _draftParentName;
                await GuardAsync(async () =>
                {
                    var created = await _tagService.CreateChildTagAsync(text, parent).ConfigureAwait(false);
                    Dispatcher.UIThread.Post(() =>
                    {
                        _isCreating = false;
                        _draftParentName = null;
                        _draftText = string.Empty;
                        _selectedName = created.Name;
                        if (parent != null) ExpandAncestors(parent, includeSelf: true);
                    });
                    await RefreshAsync().ConfigureAwait(false);
                    NotifyChanged();
                });
                return;
            }

            var target = _editingTargetName == null
                ? null
                : _tags.FirstOrDefault(t => SameName(t.Name, _editingTargetName));
            if (target == null || string.IsNullOrEmpty(text) || string.Equals(text, target.DisplayName, StringComparison.Ordinal))
            {
                CancelInlineEdit();
                return;
            }

            await GuardAsync(async () =>
            {
                await _tagService.RenameTagAsync(target, text).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_customHexOverrides.Remove(target.Name, out var oldHex))
                        _customHexOverrides[text] = oldHex;
                    _editingTargetName = null;
                    _draftText = string.Empty;
                    if (target.IsCustom) _selectedName = text;
                });
                await RefreshAsync().ConfigureAwait(false);
                NotifyChanged();
            });
        }

        private async Task ApplyColorIdAsync(FileTag tag, int colorId)
        {
            if (_tagService == null || !tag.IsCustom) return;
            await GuardAsync(async () =>
            {
                await _tagService.SetTagColorAsync(tag, colorId).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    _customHexOverrides.Remove(tag.Name);
                    _hexDraft = colorId == 0 ? FileTagCatalog.CustomTagColor : FileTagCatalog.ColorHex(colorId);
                });
                await RefreshAsync().ConfigureAwait(false);
                NotifyChanged();
            });
        }

        private async Task ApplyCustomHexAsync(FileTag tag, string rawHex)
        {
            if (_tagService == null || !tag.IsCustom) return;
            var normalized = TryNormalizeHex(rawHex);
            if (normalized == null)
            {
                ShowError("请输入有效的十六进制颜色，例如 #3B82F6。");
                return;
            }
            var nearestColorId = FindNearestFinderColorId(normalized);
            await GuardAsync(async () =>
            {
                await _tagService.SetTagColorAsync(tag, nearestColorId).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    _customHexOverrides[tag.Name] = normalized;
                    _hexDraft = normalized;
                });
                await RefreshAsync().ConfigureAwait(false);
                NotifyChanged();
            });
        }

        private async Task TogglePinAsync(FileTag tag)
        {
            if (_tagService == null) return;
            await GuardAsync(async () =>
            {
                await _tagService.SetTagPinnedAsync(tag, !tag.IsPinned).ConfigureAwait(false);
                await RefreshAsync().ConfigureAwait(false);
                NotifyChanged();
            });
        }

        private async Task ConfirmAndDeleteAsync(FileTag tag)
        {
            if (_tagService == null || !tag.IsCustom || _busy) return;
            var childCount = FileTagTree.Descendants(_tags, tag.Name).Count(t => t.IsCustom);
            var message = childCount > 0
                ? $"确定删除收藏夹“{tag.DisplayName}”及其 {childCount} 个子项？仅移除标签分类，不会删除磁盘文件。"
                : $"确定删除收藏夹“{tag.DisplayName}”？仅移除标签分类，不会删除磁盘文件。";
            var confirmed = await AwCoreDialogs.ConfirmAsync("删除收藏夹", message, "删除", isDanger: true);
            if (!confirmed) return;

            await GuardAsync(async () =>
            {
                await _tagService.DeleteTagAsync(tag).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    _customHexOverrides.Remove(tag.Name);
                    if (SameName(_selectedName, tag.Name))
                        _selectedName = null;
                });
                await RefreshAsync().ConfigureAwait(false);
                NotifyChanged();
            });
        }

        private bool CanMoveSibling(FileTag tag, int delta)
        {
            var siblings = GetSiblings(tag.ParentName);
            var idx = siblings.FindIndex(n => SameName(n.Tag.Name, tag.Name));
            if (idx < 0) return false;
            var next = idx + delta;
            return next >= 0 && next < siblings.Count;
        }

        private bool CanIndent(FileTag tag)
        {
            var siblings = GetSiblings(tag.ParentName);
            var idx = siblings.FindIndex(n => SameName(n.Tag.Name, tag.Name));
            return idx > 0;
        }

        private List<FileTagNode> GetSiblings(string? parentName)
        {
            var roots = FileTagTree.Build(_tags);
            if (parentName == null)
                return roots.ToList();
            return (FindNode(roots, parentName)?.Children ?? []).ToList();
        }

        private async Task MoveSiblingAsync(FileTag tag, int delta)
        {
            if (_tagService == null) return;
            var siblings = GetSiblings(tag.ParentName);
            var idx = siblings.FindIndex(n => SameName(n.Tag.Name, tag.Name));
            var targetIdx = idx + delta;
            if (idx < 0 || targetIdx < 0 || targetIdx >= siblings.Count) return;

            await GuardAsync(async () =>
            {
                await _tagService.MoveTagAsync(tag, tag.ParentName, targetIdx).ConfigureAwait(false);
                await RefreshAsync().ConfigureAwait(false);
                NotifyChanged();
            });
        }

        private async Task IndentAsync(FileTag tag)
        {
            if (_tagService == null) return;
            var siblings = GetSiblings(tag.ParentName);
            var idx = siblings.FindIndex(n => SameName(n.Tag.Name, tag.Name));
            if (idx <= 0) return;

            var newParent = siblings[idx - 1];
            await GuardAsync(async () =>
            {
                await _tagService.MoveTagAsync(tag, newParent.Tag.Name, newParent.Children.Count).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => _expanded.Add(newParent.Tag.Name));
                await RefreshAsync().ConfigureAwait(false);
                NotifyChanged();
            });
        }

        private async Task OutdentAsync(FileTag tag)
        {
            if (_tagService == null || tag.ParentName == null) return;
            var parent = _tags.FirstOrDefault(t => SameName(t.Name, tag.ParentName));
            if (parent == null) return;

            var grandSiblings = GetSiblings(parent.ParentName);
            var parentIdx = grandSiblings.FindIndex(n => SameName(n.Tag.Name, parent.Name));
            var insertIdx = parentIdx >= 0 ? parentIdx + 1 : grandSiblings.Count;

            await GuardAsync(async () =>
            {
                await _tagService.MoveTagAsync(tag, parent.ParentName, insertIdx).ConfigureAwait(false);
                await RefreshAsync().ConfigureAwait(false);
                NotifyChanged();
            });
        }

        private async Task GuardAsync(Func<Task> action)
        {
            if (_busy) return;
            _busy = true;
            _errorMessage = null;
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => ShowError(ex.Message));
            }
            finally
            {
                _busy = false;
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsMounted) Invalidate();
                });
            }
        }

        private void ShowError(string message)
        {
            _errorMessage = message;
            if (IsMounted) Invalidate();
        }

        private void NotifyChanged()
        {
            if (_onChanged != null)
                Dispatcher.UIThread.Post(_onChanged);
        }

        private static IReadOnlyList<FileTagNode> FilterNodes(IReadOnlyList<FileTagNode> nodes, string query)
        {
            var result = new List<FileTagNode>();
            foreach (var node in nodes)
            {
                var selfMatch = node.Tag.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || node.Tag.Name.Contains(query, StringComparison.OrdinalIgnoreCase);
                var filteredChildren = FilterNodes(node.Children, query);
                if (selfMatch)
                    result.Add(node);
                else if (filteredChildren.Count > 0)
                    result.Add(new FileTagNode(node.Tag, filteredChildren));
            }
            return result;
        }

        private static FileTagNode? FindNode(IReadOnlyList<FileTagNode> nodes, string name)
        {
            foreach (var node in nodes)
            {
                if (SameName(node.Tag.Name, name)) return node;
                if (FindNode(node.Children, name) is { } found) return found;
            }
            return null;
        }

        private static Div CreateIconButton(string iconPath, float size, string color, string tooltip, Action onClick, bool enabled = true, bool flipX = false)
        {
            var btn = new Div
            {
                Class = enabled ? "cm-icon-btn" : "cm-icon-btn disabled",
                OnClick = enabled
                    ? e =>
                    {
                        e.StopPropagation();
                        onClick();
                    }
                    : null
            };
            btn.Attributes["title"] = tooltip;
            var icon = FluentIcon.Create(iconPath, size, color);
            if (flipX)
                btn.Children.Add(new Div { Style = "display:flex;align-items:center;justify-content:center;transform:scaleX(-1);", Children = { icon } });
            else
                btn.Children.Add(icon);
            return btn;
        }

        private static bool SameName(string? a, string? b)
            => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static string? TryNormalizeHex(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Trim().TrimStart('#');
            if (s.Length == 3 && s.All(Uri.IsHexDigit))
                s = $"{s[0]}{s[0]}{s[1]}{s[1]}{s[2]}{s[2]}";
            if (s.Length != 6 || !s.All(Uri.IsHexDigit))
                return null;
            return "#" + s.ToUpperInvariant();
        }

        private static int FindNearestFinderColorId(string normalizedHex)
        {
            var (r, g, b) = ParseRgb(normalizedHex);
            var bestId = 1;
            var bestDist = int.MaxValue;
            foreach (var color in FileTagCatalog.FinderColors)
            {
                var (cr, cg, cb) = ParseRgb(color.ColorHex);
                var dr = r - cr;
                var dg = g - cg;
                var db = b - cb;
                var dist = dr * dr + dg * dg + db * db;
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestId = color.ColorId;
                }
            }
            return bestId;
        }

        private static (int R, int G, int B) ParseRgb(string hex)
        {
            var clean = hex.TrimStart('#');
            return (
                int.Parse(clean[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                int.Parse(clean[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                int.Parse(clean[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }

        private static void FireAndForget(Task task)
        {
            GC.KeepAlive(task);
        }
    }
}
