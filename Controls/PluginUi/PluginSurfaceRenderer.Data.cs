using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls.PluginUi;

public sealed partial class PluginSurfaceRenderer
{
    // ── Scoped Data Template Loop (`repeat`) ─────────────────────────────────

    private Node BuildRepeat(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "items", scope);

        var template = node.Template ?? (node.Children is { Length: > 0 } ? node.Children[0] : null);
        var layoutMode = GetString(node, "layout", "column").ToLowerInvariant();
        var gap = node.Style?.Gap ?? GetDouble(node, "gap", GetDouble(node, "spacing", 6));
        var colGap = node.Style?.ColumnGap ?? GetDouble(node, "columnGap", gap);
        var rowGap = node.Style?.RowGap ?? GetDouble(node, "rowGap", gap);
        var keyField = GetString(node, "keyField", "id");
        var scrollable = GetBool(node, "scrollable", false);
        var emptyText = GetString(node, "emptyText", "");
        var padCss = ResolvePaddingCss(node, null);
        var justifyCss = MapJustifyCss(GetString(node, "justify", "start"));
        var alignCss = MapAlignItemsCss(GetString(node, "alignItems", layoutMode == "row" ? "center" : "stretch"));
        var gapCss = Math.Abs(colGap - rowGap) < 0.01
            ? $"gap:{FmtPx(gap)};"
            : $"column-gap:{FmtPx(colGap)};row-gap:{FmtPx(rowGap)};";

        string listCss;
        if (layoutMode == "row")
        {
            listCss = $"display:flex;flex-direction:row;{alignCss}{justifyCss}{gapCss}min-width:0;";
        }
        else if (layoutMode == "wrap")
        {
            listCss = $"display:flex;flex-direction:row;flex-wrap:wrap;{alignCss}{justifyCss}{gapCss}width:100%;min-width:0;";
        }
        else if (layoutMode == "flex")
        {
            var isCol = GetString(node, "direction", "row").StartsWith("col", StringComparison.OrdinalIgnoreCase);
            var wrapCss = GetBool(node, "wrap", false) ? "flex-wrap:wrap;" : "";
            listCss = $"display:flex;flex-direction:{(isCol ? "column" : "row")};{wrapCss}{alignCss}{justifyCss}{gapCss}width:100%;min-width:0;";
        }
        else if (layoutMode == "responsive_grid")
        {
            var minW = Math.Max(60, GetDouble(node, "minItemWidth", 180));
            var minCols = Math.Max(1, TryGetInt(node, "minColumns", out var mc) ? mc : 1);
            var maxCols = Math.Max(minCols, TryGetInt(node, "maxColumns", out var xc) ? xc : 8);
            var fixedCols = TryGetInt(node, "columns", out var fc) ? fc : 0;
            listCss = $"display:grid;grid-template-columns:{BuildResponsiveColumnsCss(fixedCols, minCols, maxCols, minW)};column-gap:{FmtPx(colGap)};row-gap:{FmtPx(rowGap)};align-content:start;width:100%;min-width:0;";
        }
        else
        {
            listCss = $"display:flex;flex-direction:column;{alignCss}{justifyCss}{gapCss}width:100%;min-width:0;";
        }

        var aspectRatio = layoutMode == "responsive_grid" ? GetDouble(node, "itemAspectRatio", 0) : 0;
        var host = new Div { Style = AppendStyle(listCss, padCss) };
        var items = ResolveArray(node, "items", bindingScope);

        if (template == null || items.Count == 0)
        {
            if (!string.IsNullOrEmpty(emptyText))
            {
                host.Children.Add(new Span(emptyText)
                {
                    Style = "font-size:12px;color:var(--text-muted);text-align:center;padding:16px 12px;line-height:1.5;white-space:pre-wrap;width:100%;"
                });
            }
        }
        else
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var itemId = item.ValueKind == JsonValueKind.Object ? GetJsonString(item, keyField) : null;
                var itemScope = new MacExplorer.Controls.PluginUi.PluginBindingScope(item, i, items.Count, bindingScope, itemId);
                var rendered = RenderNode(template, scope, itemScope, null);
                if (aspectRatio > 0.05 && double.IsFinite(aspectRatio))
                {
                    var cell = new Div { Style = $"aspect-ratio:{FmtNum(aspectRatio)};min-width:0;min-height:0;overflow:hidden;display:flex;flex-direction:column;" };
                    cell.Children.Add(rendered);
                    host.Children.Add(cell);
                }
                else
                {
                    host.Children.Add(rendered);
                }
            }
        }

        if (!scrollable)
        {
            host.Style = AppendStyle(host.Style, "flex-shrink:0;");
            return WrapOptionalContainer(host, node, scope, bindingScope);
        }

        host.Style = AppendStyle(host.Style, $"flex:1;min-height:0;overflow-y:auto;{(layoutMode == "row" ? "overflow-x:auto;" : "overflow-x:hidden;")}");
        var scrollKey = StableNodeKey(node, "repeat-scroll", bindingScope);
        if (!_scrollControllers.TryGetValue(scrollKey, out var controller))
        {
            controller = new ScrollController();
            _scrollControllers[scrollKey] = controller;
        }
        return AppScrollArea.Wrap(host, vertical: true, horizontal: layoutMode == "row", controller: controller, key: scrollKey);
    }

    // ── Rich Interactive List (`list` — legacy variants + virtualized template) ──

    private Node BuildList(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "items", scope);
        SubscribeIfBound(node, "selectedId", scope);

        if (node.Template != null)
            return GetBool(node, "virtualized", false)
                ? BuildVirtualizedTemplateList(node, scope, bindingScope)
                : BuildRepeat(node, scope, bindingScope);

        var variant = GetString(node, "variant", "default").ToLowerInvariant();
        var isFiles = variant == "files";
        var checkable = GetBool(node, "checkable", false);
        var collapsibleGroups = GetBool(node, "collapsibleGroups", false);
        var emptyText = GetString(node, "emptyText", "");
        var keyField = GetString(node, "keyField", "id");
        var listKey = StableNodeKey(node, "list", bindingScope);
        var listState = GetOrCreateListState(listKey);

        var selectedBound = GetBindingPath(node, "selectedId");
        var selectedId = selectedBound != null
            ? (_model.Get(selectedBound, bindingScope) is { ValueKind: JsonValueKind.String } s ? (s.GetString() ?? "") : "")
            : (listState.SelectedId ?? GetString(node, "selectedId", ""));
        listState.SelectedId = selectedId;

        var defaultSpacing = variant switch { "repos" => 2, "files" => 1, "history" => 2, _ => 4 };
        var gap = GetDouble(node, "spacing", defaultSpacing);
        var defaultPad = variant switch { "repos" => "6px", "files" => "0 6px", "history" => "2px 6px", _ => "" };
        var padCss = ResolvePaddingCss(node, defaultPad.Length > 0 ? defaultPad : null);

        listState.ScrollController ??= new ScrollController();
        var scrollerCtrl = listState.ScrollController;
        if (TryGetAction(node, "load_more", out _))
        {
            Action<ScrollEvent> onScrolled = _ =>
            {
                if (scrollerCtrl.MaxOffset.Y <= 1) return;
                var remaining = scrollerCtrl.MaxOffset.Y - scrollerCtrl.OffsetY;
                if (remaining > 140) { listState.LoadMoreTriggered = false; return; }
                if (remaining <= 80 && !listState.LoadMoreTriggered)
                {
                    listState.LoadMoreTriggered = true;
                    FireEvent(node, "load_more", null, null, bindingScope);
                }
            };
            scrollerCtrl.Scrolled += onScrolled;
            scope.Add(new DisposableAction(() => scrollerCtrl.Scrolled -= onScrolled));
        }

        var scroller = new Div
        {
            Style = $"flex:1;width:100%;min-height:0;min-width:0;overflow-y:auto;overflow-x:hidden;display:flex;flex-direction:column;gap:{FmtPx(gap)};{padCss}"
        };

        var items = ResolveArray(node, "items", bindingScope);
        if (items.Count == 0)
        {
            if (!string.IsNullOrEmpty(emptyText))
            {
                scroller.Children.Add(new Span(emptyText)
                {
                    Style = "font-size:12px;color:var(--text-muted);text-align:center;padding:20px 12px;line-height:1.5;white-space:pre-wrap;width:100%;"
                });
            }
            return AppScrollArea.Wrap(scroller, vertical: true, horizontal: false, controller: scrollerCtrl, key: listKey);
        }

        Dictionary<string, int>? groupCounts = null;
        if (collapsibleGroups)
        {
            groupCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var it in items)
            {
                if (it.ValueKind != JsonValueKind.Object) continue;
                var g = GetJsonString(it, "group");
                if (!string.IsNullOrEmpty(g))
                    groupCounts[g] = groupCounts.GetValueOrDefault(g) + 1;
            }
        }

        string? lastGroup = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.ValueKind != JsonValueKind.Object) continue;

            var groupName = collapsibleGroups ? GetJsonString(item, "group") : null;
            var groupStateKey = !string.IsNullOrEmpty(groupName) ? $"{listKey}::grp::{groupName}" : "";
            var groupCollapsed = !string.IsNullOrEmpty(groupStateKey) && _localCollapsedGroups.Contains(groupStateKey);

            if (!string.IsNullOrEmpty(groupName) && !string.Equals(groupName, lastGroup, StringComparison.Ordinal))
            {
                lastGroup = groupName;
                var capturedGroupKey = groupStateKey;
                var count = groupCounts!.GetValueOrDefault(groupName);
                var grpHdr = new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:4px;padding:4px 4px 2px 4px;cursor:pointer;flex-shrink:0;",
                    OnClick = _ =>
                    {
                        if (!_localCollapsedGroups.Add(capturedGroupKey))
                            _localCollapsedGroups.Remove(capturedGroupKey);
                        TriggerRebuildImmediate();
                    }
                };
                grpHdr.Children.Add(CreateTreeChevron(!groupCollapsed));
                grpHdr.Children.Add(new Span($"{groupName} ({count})") { Style = "font-size:11px;font-weight:600;color:var(--text-muted);" });
                scroller.Children.Add(grpHdr);
            }
            if (groupCollapsed) continue;

            var itemId = GetJsonString(item, keyField) ?? "";
            var title = GetJsonString(item, "title") ?? "";
            var subtitle = GetJsonString(item, "subtitle");
            var detail = GetJsonString(item, "detail");
            var badge = GetJsonString(item, "badge");
            var badgeTone = GetJsonString(item, "badgeTone");
            var badgeColor = GetJsonString(item, "badgeColor");
            var rightText = GetJsonString(item, "rightText");
            var countBadge = GetJsonString(item, "countBadge");
            var countTone = GetJsonString(item, "countTone");
            var iconKey = GetJsonString(item, "icon");
            var tooltip = GetJsonString(item, "tooltip");
            var isChecked = item.TryGetProperty("checked", out var chkEl) && chkEl.ValueKind == JsonValueKind.True;
            var isPinned = item.TryGetProperty("pinned", out var pinEl) && pinEl.ValueKind == JsonValueKind.True;
            var cleanDot = item.TryGetProperty("cleanDot", out var dotEl) && dotEl.ValueKind == JsonValueKind.True;
            var isSelected = !string.IsNullOrEmpty(itemId) && string.Equals(itemId, selectedId, StringComparison.Ordinal);

            var rowPad = variant switch { "repos" => "8px 10px", "files" => "2px 6px", "history" => "7px 9px", _ => "6px 8px" };
            var rowRadius = isFiles ? 6 : 8;
            var rowBg = isSelected ? "background:var(--interaction-selected);" : "background:transparent;";
            var capturedId = itemId;
            var itemScope = new MacExplorer.Controls.PluginUi.PluginBindingScope(item, i, items.Count, bindingScope, itemId);

            var row = new Div
            {
                Style = $"display:flex;flex-direction:column;gap:2px;padding:{rowPad};border-radius:{rowRadius}px;cursor:pointer;flex-shrink:0;width:100%;min-width:0;min-height:{(isFiles ? "24px" : "0")};{rowBg}",
                OnClick = _ =>
                {
                    if (_lastSelectedListIds.TryGetValue(listKey, out var lastSel) && string.Equals(lastSel, capturedId, StringComparison.Ordinal))
                        return;
                    _lastSelectedListIds[listKey] = capturedId;
                    listState.SelectedId = capturedId;
                    if (selectedBound != null) _model.TrySetString(selectedBound, capturedId);
                    var extra = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["itemId"] = ToJsonElement(capturedId) };
                    FireEvent(node, "select", ToJsonElement(capturedId), extra, itemScope);
                    TriggerRebuildImmediate();
                }
            };
            if (!string.IsNullOrEmpty(tooltip)) row.Attributes["title"] = tooltip;

            if (node.ContextMenu is { Length: > 0 } cmItems)
            {
                row.OnPointerDown = e =>
                {
                    if (e.Button != PointerButtons.Right) return;
                    e.StopPropagation();
                    var entries = BuildPluginContextEntries(node, cmItems, itemScope);
                    OpenContextMenu(entries, e.Position);
                };
            }

            if (variant == "repos")
                row.Children.Add(BuildReposRow(title, subtitle, detail, countBadge, countTone, rightText, iconKey, isPinned, cleanDot));
            else if (variant == "history")
                row.Children.Add(BuildHistoryRow(title, subtitle, badge, rightText));
            else
                row.Children.Add(BuildDefaultOrFilesRow(node, item, itemId, title, subtitle, detail, badge, badgeTone, badgeColor, rightText, iconKey, checkable, isChecked, isSelected, isFiles, itemScope));

            scroller.Children.Add(row);
        }

        return AppScrollArea.Wrap(scroller, vertical: true, horizontal: false, controller: scrollerCtrl, key: listKey);
    }

    private Node BuildVirtualizedTemplateList(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var template = node.Template!;
        var keyField = GetString(node, "keyField", "id");
        var listKey = StableNodeKey(node, "vlist", bindingScope);
        var state = GetOrCreateListState(listKey);
        state.ScrollController ??= new ScrollController();
        var controller = state.ScrollController;

        var items = ResolveArray(node, "items", bindingScope);
        const double estRowH = 44;
        const int windowSize = 80;

        if (TryGetBinding(node, "scrollSeq", out var seqBind) && seqBind != null)
        {
            SubscribeBinding(seqBind, scope, ScheduleRebuild);
            var nextSeq = _model.EvaluateV2Double(seqBind, 0, bindingScope);
            if (Math.Abs(nextSeq - state.LastScrollSeq) > 1e-6)
            {
                state.LastScrollSeq = nextSeq;
                var targetId = TryGetBinding(node, "scrollToId", out var tidBind) && tidBind != null
                    ? _model.EvaluateV2String(tidBind, "", bindingScope)
                    : "";
                if (!string.IsNullOrWhiteSpace(targetId))
                    state.PendingScrollId = targetId;
            }
        }
        else if (TryGetBinding(node, "scrollToId", out var tidBind) && tidBind != null)
        {
            SubscribeBinding(tidBind, scope, ScheduleRebuild);
            var nextTarget = _model.EvaluateV2String(tidBind, "", bindingScope);
            if (!string.IsNullOrWhiteSpace(nextTarget) && !string.Equals(nextTarget, state.LastScrollToId, StringComparison.Ordinal))
            {
                state.LastScrollToId = nextTarget;
                state.PendingScrollId = nextTarget;
            }
        }

        if (!string.IsNullOrWhiteSpace(state.PendingScrollId))
        {
            var idx = items.FindIndex(it => it.ValueKind == JsonValueKind.Object &&
                string.Equals(GetJsonString(it, keyField), state.PendingScrollId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                state.WindowStart = Math.Max(0, Math.Min(idx - 10, Math.Max(0, items.Count - windowSize)));
                state.PendingScrollId = null;
                RunOnUi(() => controller.JumpTo(0, idx * estRowH));
            }
        }

        if (items.Count > windowSize)
        {
            Action<ScrollEvent> onScrolled = _ =>
            {
                var nextStart = Math.Clamp((int)(controller.OffsetY / estRowH) - 16, 0, Math.Max(0, items.Count - windowSize));
                if (Math.Abs(nextStart - state.WindowStart) >= 20)
                {
                    state.WindowStart = nextStart;
                    ScheduleRebuild();
                }
            };
            controller.Scrolled += onScrolled;
            scope.Add(new DisposableAction(() => controller.Scrolled -= onScrolled));
        }

        var start = items.Count > windowSize ? Math.Clamp(state.WindowStart, 0, Math.Max(0, items.Count - windowSize)) : 0;
        var end = Math.Min(items.Count, start + windowSize);
        var padTop = start * estRowH;
        var padBottom = Math.Max(0, (items.Count - end) * estRowH);

        var padCss = ResolvePaddingCss(node, null);
        var scroller = new Div
        {
            Style = $"flex:1;width:100%;min-height:0;min-width:0;overflow-y:auto;overflow-x:hidden;display:flex;flex-direction:column;{padCss}"
        };
        if (padTop > 0) scroller.Children.Add(new Div { Style = $"height:{FmtPx(padTop)};flex-shrink:0;" });
        for (var i = start; i < end; i++)
        {
            var item = items[i];
            var itemId = item.ValueKind == JsonValueKind.Object ? GetJsonString(item, keyField) : null;
            var itemScope = new MacExplorer.Controls.PluginUi.PluginBindingScope(item, i, items.Count, bindingScope, itemId);
            scroller.Children.Add(RenderNode(template, scope, itemScope, null));
        }
        if (padBottom > 0) scroller.Children.Add(new Div { Style = $"height:{FmtPx(padBottom)};flex-shrink:0;" });
        return AppScrollArea.Wrap(scroller, vertical: true, horizontal: false, controller: controller, key: listKey);
    }

    private ListLocalState GetOrCreateListState(string key)
    {
        if (!_listLocalStates.TryGetValue(key, out var st))
        {
            st = new ListLocalState();
            _listLocalStates[key] = st;
        }
        return st;
    }

    private static Div BuildReposRow(
        string title, string? subtitle, string? detail, string? countBadge, string? countTone,
        string? rightText, string? iconKey, bool isPinned, bool cleanDot)
    {
        var wrap = new Div { Style = "display:flex;flex-direction:column;gap:3px;width:100%;min-width:0;" };
        var top = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:5px;width:100%;min-width:0;" };
        if (isPinned)
            top.Children.Add(FluentIcon.Create(MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve("pin"), 11, ThemeStylesheet.IsDark ? "#60A5FA" : "#2463D4"));
        top.Children.Add(new Span(title) { Style = "flex:1 1 0;min-width:0;font-size:13px;font-weight:500;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
        if (!string.IsNullOrEmpty(countBadge))
            top.Children.Add(MakeSoftBadge(countBadge, countTone ?? "warning", isPill: true));
        else if (cleanDot)
            top.Children.Add(new Div { Style = "width:7px;height:7px;border-radius:999px;background:var(--success);flex-shrink:0;opacity:0.85;" });
        else if (!string.IsNullOrEmpty(rightText))
            top.Children.Add(new Span(rightText) { Style = "font-size:11px;color:var(--text-subtle);flex-shrink:0;white-space:nowrap;" });
        wrap.Children.Add(top);

        if (!string.IsNullOrEmpty(subtitle) || !string.IsNullOrEmpty(detail))
        {
            var sub = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:4px;width:100%;min-width:0;" };
            sub.Children.Add(FluentIcon.Create(MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve(iconKey ?? "git"), 11, ThemeStylesheet.IsDark ? "#9CA3AF" : "#59606B"));
            sub.Children.Add(new Span(subtitle ?? "") { Style = "flex:1 1 0;min-width:0;font-family:var(--font-mono);font-size:11.5px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
            if (!string.IsNullOrEmpty(detail))
                sub.Children.Add(new Span(detail) { Style = "font-family:var(--font-mono);font-size:11px;color:var(--text-subtle);flex-shrink:0;white-space:nowrap;" });
            wrap.Children.Add(sub);
        }
        return wrap;
    }

    private static Div BuildHistoryRow(string title, string? subtitle, string? badge, string? rightText)
    {
        var wrap = new Div { Style = "display:flex;flex-direction:column;gap:3px;width:100%;min-width:0;" };
        var top = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;width:100%;min-width:0;" };
        top.Children.Add(new Span(title) { Style = "flex:1 1 0;min-width:0;font-size:13px;font-weight:500;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
        var revText = !string.IsNullOrEmpty(badge) ? badge : rightText;
        if (!string.IsNullOrEmpty(revText))
            top.Children.Add(new Span(revText) { Style = "font-family:var(--font-mono);font-size:11.5px;color:var(--text-subtle);flex-shrink:0;white-space:nowrap;" });
        wrap.Children.Add(top);
        if (!string.IsNullOrEmpty(subtitle))
            wrap.Children.Add(new Span(subtitle) { Style = "font-size:11.5px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;width:100%;" });
        return wrap;
    }

    private Div BuildDefaultOrFilesRow(
        PluginUiV2Node node,
        JsonElement item,
        string itemId,
        string title,
        string? subtitle,
        string? detail,
        string? badge,
        string? badgeTone,
        string? badgeColor,
        string? rightText,
        string? iconKey,
        bool checkable,
        bool isChecked,
        bool isSelected,
        bool isFiles,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var row = new Div { Style = $"display:flex;flex-direction:row;align-items:center;gap:{(isFiles ? "5px" : "7px")};width:100%;min-width:0;" };
        if (checkable)
        {
            var capturedId = itemId;
            var chk = new Div
            {
                Style = $"width:{(isFiles ? "14px" : "16px")};height:{(isFiles ? "14px" : "16px")};border-radius:4px;flex-shrink:0;display:flex;align-items:center;justify-content:center;cursor:pointer;{(isChecked ? "background:var(--accent);color:#FFFFFF;" : "background:var(--checkbox-surface);")}",
                OnClick = e =>
                {
                    e.StopPropagation();
                    var next = !isChecked;
                    var p = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    {
                        ["itemId"] = ToJsonElement(capturedId),
                        ["checked"] = ToJsonElement(next)
                    };
                    FireEvent(node, "check", null, p, bindingScope);
                    TriggerRebuildImmediate();
                }
            };
            if (isChecked) chk.Children.Add(FluentIcon.Create(MacExplorer.Assets.Icons.Checkmark, isFiles ? 9 : 11, "#FFFFFF"));
            row.Children.Add(chk);
        }

        if (!string.IsNullOrEmpty(badge))
        {
            if (!string.IsNullOrEmpty(badgeTone) || isFiles)
            {
                row.Children.Add(MakeSoftBadge(badge, badgeTone ?? "neutral", isPill: false));
            }
            else if (!string.IsNullOrEmpty(badgeColor))
            {
                var b = new Div { Style = $"display:inline-flex;align-items:center;justify-content:center;min-width:18px;height:18px;padding:0 5px;border-radius:4px;background:{ResolveColorCss(badgeColor)};flex-shrink:0;" };
                b.Children.Add(new Span(badge) { Style = "font-family:var(--font-mono);font-size:10.5px;font-weight:600;color:#FFFFFF;line-height:1;" });
                row.Children.Add(b);
            }
            else
            {
                row.Children.Add(MakeSoftBadge(badge, "neutral", isPill: false));
            }
        }
        else if (!string.IsNullOrEmpty(iconKey))
        {
            row.Children.Add(FluentIcon.Create(MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve(iconKey), 13, ThemeStylesheet.IsDark ? "#9CA3AF" : "#59606B"));
        }

        var textCol = new Div { Style = $"flex:1 1 0;min-width:0;display:flex;flex-direction:column;gap:{(isFiles ? "1px" : "2px")};" };
        var titleRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:5px;min-width:0;" };
        titleRow.Children.Add(new Span(title) { Style = $"font-size:{(isFiles ? "12.5px" : "13px")};font-weight:{(!isFiles && isSelected ? "600" : "400")};color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0;" });
        if (!string.IsNullOrEmpty(detail))
            titleRow.Children.Add(new Span(detail) { Style = $"font-size:{(isFiles ? "11px" : "11.5px")};color:var(--text-subtle);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0;flex:1;" });
        textCol.Children.Add(titleRow);
        if (!string.IsNullOrEmpty(subtitle))
            textCol.Children.Add(new Span(subtitle) { Style = "font-size:11.5px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;width:100%;" });
        row.Children.Add(textCol);

        var rightStack = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;" };
        if (!string.IsNullOrEmpty(rightText))
        {
            var rt = new Div { Style = "padding:1px 6px;border-radius:5px;background:var(--surface-muted);flex-shrink:0;" };
            rt.Children.Add(new Span(rightText) { Style = "font-size:10.5px;color:var(--text-muted);white-space:nowrap;" });
            rightStack.Children.Add(rt);
        }
        if (item.TryGetProperty("actions", out var actsEl) && actsEl.ValueKind == JsonValueKind.Array)
        {
            var actWrap = new Div { Style = $"display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;opacity:{(isFiles && !isSelected ? "0.65" : "1")};" };
            foreach (var act in actsEl.EnumerateArray())
            {
                if (act.ValueKind != JsonValueKind.Object) continue;
                var actId = GetJsonString(act, "id") ?? "";
                var actIcon = GetJsonString(act, "icon");
                var actLabel = GetJsonString(act, "label") ?? "";
                var capturedItemId = itemId;
                var actBtn = GlobalControls.Button(
                    string.IsNullOrEmpty(actIcon) ? actLabel : null,
                    () =>
                    {
                        var targetAction = TryGetAction(node, "item_action", out var ia) ? ia : actId;
                        var p = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                        {
                            ["itemId"] = ToJsonElement(capturedItemId),
                            ["actionId"] = ToJsonElement(actId)
                        };
                        _onAction(targetAction, node.Id, "item_action", p);
                    },
                    "ghost",
                    compact: true,
                    iconPath: !string.IsNullOrEmpty(actIcon) ? MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve(actIcon) : null,
                    iconSize: isFiles ? 11 : 12,
                    title: actLabel,
                    isIconOnly: !string.IsNullOrEmpty(actIcon));
                actWrap.Children.Add(actBtn);
            }
            rightStack.Children.Add(actWrap);
        }
        row.Children.Add(rightStack);
        return row;
    }

    private static Div MakeSoftBadge(string text, string tone, bool isPill)
    {
        var (bg, fg, hasBorder) = ResolveSoftBadgeColors(tone, isPill ? "count" : "status");
        var radius = isPill ? "999px" : "4px";
        var pad = isPill ? "0 6px" : "0 5px";
        var borderCss = hasBorder ? "border:1px solid var(--border-color);" : "";
        var font = isPill ? "font-size:10.5px;font-weight:600;" : "font-family:var(--font-mono);font-size:10.5px;font-weight:600;";
        var el = new Div { Style = $"display:inline-flex;align-items:center;justify-content:center;min-width:18px;height:18px;padding:{pad};border-radius:{radius};background:{bg};{borderCss}flex-shrink:0;" };
        el.Children.Add(new Span(text) { Style = $"{font}color:{fg};white-space:nowrap;line-height:1;" });
        return el;
    }

    // ── Full Data Table & Excel Mode (`table`) ───────────────────────────────

    private sealed record TableColumnSpec(
        string Key,
        string Title,
        string WidthSpec,
        bool Sortable,
        string Align,
        PluginUiV2Node? CellTemplate);

    private Node BuildTable(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "columns", scope);
        SubscribeIfBound(node, "items", scope);
        SubscribeIfBound(node, "rows", scope);
        SubscribeIfBound(node, "sortKey", scope);
        SubscribeIfBound(node, "sortDirection", scope);
        SubscribeIfBound(node, "selectedId", scope);

        var tableKey = StableNodeKey(node, "table", bindingScope);
        if (!_tableStates.TryGetValue(tableKey, out var state))
        {
            state = new TableLocalState();
            _tableStates[tableKey] = state;
        }

        var colsRaw = ResolveArray(node, "columns", bindingScope);
        var columns = ParseTableColumnsFromList(colsRaw);
        if (columns.Count == 0)
            return new Span(GetString(node, "emptyText", "")) { Style = "font-size:12px;color:var(--text-muted);" };

        var colSig = string.Join("|", columns.Select(c => c.Key));
        if (!string.Equals(colSig, state.LastColumnsSignature, StringComparison.Ordinal))
        {
            state.LastColumnsSignature = colSig;
            state.CustomColumnWidths.Clear();
            state.SelAnchor = null;
            state.SelEnd = null;
            state.SortKey = "";
            state.SortDir = "asc";
        }

        var variant = GetString(node, "variant", "");
        var isExcel = string.Equals(variant, "excel", StringComparison.OrdinalIgnoreCase);
        var selectableText = GetBool(node, "selectableText", isExcel);
        var allowHScroll = string.Equals(GetString(node, "horizontalScroll", isExcel ? "auto" : "disabled"), "auto", StringComparison.OrdinalIgnoreCase);
        var highlightFirst = GetBool(node, "highlightFirstRow", true);
        var clientSort = GetBool(node, "clientSort", true);
        var keyField = GetString(node, "keyField", "id");

        var sortKeyBound = GetBindingPath(node, "sortKey");
        var sortDirBound = GetBindingPath(node, "sortDirection");
        var selectedBound = GetBindingPath(node, "selectedId");

        if (sortKeyBound != null) state.SortKey = _model.Get(sortKeyBound, bindingScope)?.GetString() ?? "";
        else if (string.IsNullOrEmpty(state.SortKey)) state.SortKey = GetString(node, "sortKey", "");
        if (sortDirBound != null) state.SortDir = _model.Get(sortDirBound, bindingScope)?.GetString() ?? "asc";
        else if (string.IsNullOrEmpty(state.SortDir)) state.SortDir = GetString(node, "sortDirection", "asc");
        if (selectedBound != null) state.SelectedId = _model.Get(selectedBound, bindingScope)?.GetString() ?? "";
        else if (string.IsNullOrEmpty(state.SelectedId)) state.SelectedId = GetString(node, "selectedId", "");

        var rows = ResolveArray(node, "items", bindingScope);
        if (rows.Count == 0) rows = ResolveArray(node, "rows", bindingScope);
        rows = rows.Where(it => it.ValueKind == JsonValueKind.Object).ToList();

        if (clientSort && !string.IsNullOrEmpty(state.SortKey))
        {
            var sk = state.SortKey;
            var desc = string.Equals(state.SortDir, "desc", StringComparison.OrdinalIgnoreCase);
            rows.Sort((a, b) =>
            {
                var va = a.TryGetProperty(sk, out var ea) ? FormatJson(ea) : "";
                var vb = b.TryGetProperty(sk, out var eb) ? FormatJson(eb) : "";
                if (double.TryParse(va, NumberStyles.Float, CultureInfo.InvariantCulture, out var da) &&
                    double.TryParse(vb, NumberStyles.Float, CultureInfo.InvariantCulture, out var db))
                    return desc ? db.CompareTo(da) : da.CompareTo(db);
                var cmp = string.Compare(va, vb, StringComparison.OrdinalIgnoreCase);
                return desc ? -cmp : cmp;
            });
        }

        state.MinDataCol = (columns.Count > 0 && columns[0].Key == "_row") ? 1 : 0;
        if (state.SelAnchor is { } sa && sa.Row >= rows.Count) { state.SelAnchor = null; state.SelEnd = null; }

        var widths = ResolveTableColumnPixelWidths(columns, state.ViewportWidth, isExcel ? 64 : 48, state.CustomColumnWidths);
        state.ResolvedWidths = widths;
        var gridColsCss = allowHScroll || state.CustomColumnWidths.Count > 0
            ? string.Join(" ", widths.Select(w => FmtPx(w)))
            : string.Join(" ", columns.Select(c => ParseTrackSpec(c.WidthSpec)));
        var totalW = widths.Sum();

        (int MinR, int MaxR, int MinC, int MaxC)? GetSelectionBounds()
        {
            if (!isExcel || state.SelAnchor is not { } a || state.SelEnd is not { } b) return null;
            if (rows.Count == 0 || columns.Count <= state.MinDataCol) return null;
            return (
                Math.Clamp(Math.Min(a.Row, b.Row), 0, rows.Count - 1),
                Math.Clamp(Math.Max(a.Row, b.Row), 0, rows.Count - 1),
                Math.Clamp(Math.Min(a.Col, b.Col), state.MinDataCol, columns.Count - 1),
                Math.Clamp(Math.Max(a.Col, b.Col), state.MinDataCol, columns.Count - 1));
        }

        string GetCellText(int r, int c)
        {
            if (r < 0 || r >= rows.Count || c < 0 || c >= columns.Count) return "";
            var rowEl = rows[r];
            return rowEl.TryGetProperty(columns[c].Key, out var ve) ? FormatJson(ve) : "";
        }

        string BuildSelectionTsv(int minR, int maxR, int minC, int maxC)
        {
            if (minR == maxR && minC == maxC) return GetCellText(minR, minC);
            var sb = new StringBuilder();
            for (var r = minR; r <= maxR; r++)
            {
                if (r > minR) sb.Append('\n');
                for (var c = minC; c <= maxC; c++)
                {
                    if (c > minC) sb.Append('\t');
                    sb.Append(EscapeTsvCell(GetCellText(r, c)));
                }
            }
            return sb.ToString();
        }

        string BuildSelectionMarkdown(int minR, int maxR, int minC, int maxC)
        {
            var sb = new StringBuilder();
            for (var r = minR; r <= maxR; r++)
            {
                sb.Append('|');
                for (var c = minC; c <= maxC; c++)
                {
                    var text = GetCellText(r, c).Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace("|", "\\|");
                    sb.Append(' ').Append(text).Append(" |");
                }
                sb.Append('\n');
                if (r == minR)
                {
                    sb.Append('|');
                    for (var c = minC; c <= maxC; c++) sb.Append(" --- |");
                    sb.Append('\n');
                }
            }
            return sb.ToString().TrimEnd();
        }

        void CopySelectionTsv()
        {
            if (GetSelectionBounds() is { } b)
                _onCopyText?.Invoke(BuildSelectionTsv(b.MinR, b.MaxR, b.MinC, b.MaxC));
        }

        double MeasureAutoFitWidth(int colIndex)
        {
            var col = columns[colIndex];
            var isRowNum = isExcel && colIndex == 0 && col.Key == "_row";
            var maxChars = EstimateDisplayChars(col.Title);
            var sample = Math.Min(rows.Count, 200);
            for (var r = 0; r < sample; r++)
                maxChars = Math.Max(maxChars, EstimateDisplayChars(GetCellText(r, colIndex)));
            var est = maxChars * (isRowNum ? 7.0 : 7.8) + (isRowNum ? 16 : 24);
            return Math.Clamp(Math.Ceiling(est), isRowNum ? 36 : 48, 560);
        }

        // Windowing for huge datasets (e.g., 5,000-row Excel) without losing any rows!
        const int rowHeight = 26;
        const int windowRows = 120;
        state.VScroll ??= new ScrollController();
        if (rows.Count > windowRows)
        {
            var vs = state.VScroll;
            Action<ScrollEvent> onVScroll = _ =>
            {
                var nextStart = Math.Clamp((int)(vs.OffsetY / rowHeight) - 24, 0, Math.Max(0, rows.Count - windowRows));
                if (Math.Abs(nextStart - state.WindowStart) >= 24)
                {
                    state.WindowStart = nextStart;
                    ScheduleRebuild();
                }
            };
            vs.Scrolled += onVScroll;
            scope.Add(new DisposableAction(() => vs.Scrolled -= onVScroll));
        }
        var winStart = rows.Count > windowRows ? Math.Clamp(state.WindowStart, 0, Math.Max(0, rows.Count - windowRows)) : 0;
        var winEnd = Math.Min(rows.Count, winStart + windowRows);

        var root = new Div
        {
            Ref = state.TableRef,
            Class = isExcel ? "" : "settings-group",
            TabIndex = isExcel ? 0 : -1,
            Style = $"display:flex;flex-direction:column;flex:1;width:100%;min-width:0;min-height:0;overflow:hidden;{(isExcel ? "background:var(--workspace-content-bg);" : "")}"
        };

        if (isExcel)
        {
            root.OnKeyDown = ke =>
            {
                var isCopy = (ke.Key is "c" or "C") && (ke.Modifiers.HasFlag(KeyModifiers.Control) || ke.Modifiers.HasFlag(KeyModifiers.Meta));
                if (isCopy && GetSelectionBounds() != null)
                {
                    CopySelectionTsv();
                    ke.StopPropagation();
                }
            };
        }

        var tableInner = new Div
        {
            Style = $"display:flex;flex-direction:column;min-height:0;{(allowHScroll ? $"width:{FmtPx(totalW)};" : "width:100%;")}"
        };

        // Header bar
        var headerBar = new Div
        {
            Style = $"display:grid;grid-template-columns:{gridColsCss};height:{(isExcel ? "28px" : "30px")};min-height:{(isExcel ? "28px" : "30px")};border-bottom:1px solid var(--workspace-divider);{(isExcel ? "background:var(--surface-muted);" : "padding:0 8px;")}align-items:center;flex-shrink:0;"
        };
        for (var i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            var isSorted = string.Equals(state.SortKey, col.Key, StringComparison.Ordinal);
            var arrow = isSorted ? (state.SortDir == "desc" ? " ↓" : " ↑") : "";
            var capturedColIdx = i;
            var capturedColKey = col.Key;

            var cell = new Div
            {
                Style = $"position:relative;height:100%;display:flex;flex-direction:row;align-items:center;justify-content:{(isExcel ? "center" : MapFlexAlign(col.Align))};padding:0 {(isExcel ? "6px" : "4px")};{(isExcel && i > 0 ? "border-left:1px solid var(--workspace-divider);" : "")}min-width:0;overflow:hidden;{(col.Sortable ? "cursor:pointer;" : "")}",
                OnClick = col.Sortable
                    ? _ =>
                    {
                        var nextDir = string.Equals(state.SortKey, capturedColKey, StringComparison.Ordinal) && state.SortDir == "asc" ? "desc" : "asc";
                        state.SortKey = capturedColKey;
                        state.SortDir = nextDir;
                        if (sortKeyBound != null) _model.TrySetString(sortKeyBound, capturedColKey);
                        if (sortDirBound != null) _model.TrySetString(sortDirBound, nextDir);
                        var extra = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                        {
                            ["sortColumn"] = ToJsonElement(capturedColKey),
                            ["sortDirection"] = ToJsonElement(nextDir)
                        };
                        FireEvent(node, "sort", null, extra, bindingScope);
                        TriggerRebuildImmediate();
                    }
                    : null
            };
            cell.Children.Add(new Span(col.Title + arrow)
            {
                Style = $"font-size:11.5px;font-weight:600;color:{(isSorted ? "var(--accent)" : "var(--text-muted)")};white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            });

            if (isExcel)
            {
                var resizing = false;
                var dragPid = -1L;
                double dragStartX = 0;
                double dragStartW = widths[capturedColIdx];
                var handle = new Div
                {
                    Style = "position:absolute;top:0;right:0;bottom:0;width:7px;cursor:ew-resize;background:transparent;",
                    OnPointerDown = e =>
                    {
                        if (e.Button != PointerButtons.Left) return;
                        e.StopPropagation();
                        if (e.ClickCount >= 2)
                        {
                            state.CustomColumnWidths[capturedColKey] = MeasureAutoFitWidth(capturedColIdx);
                            TriggerRebuildImmediate();
                            return;
                        }
                        resizing = true;
                        dragPid = e.PointerId;
                        dragStartX = e.Position.X;
                        dragStartW = widths[capturedColIdx];
                        e.CurrentTarget?.SetPointerCapture(e.PointerId);
                    },
                    OnPointerMove = e =>
                    {
                        if (!resizing || e.PointerId != dragPid) return;
                        e.StopPropagation();
                        var minW = (capturedColIdx == 0 && capturedColKey == "_row") ? 36 : 48;
                        state.CustomColumnWidths[capturedColKey] = Math.Clamp(Math.Round(dragStartW + (e.Position.X - dragStartX)), minW, 1200);
                        TriggerRebuildImmediate();
                    },
                    OnPointerUp = e =>
                    {
                        if (!resizing || e.PointerId != dragPid) return;
                        resizing = false;
                        dragPid = -1L;
                        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                        e.StopPropagation();
                    }
                };
                cell.Children.Add(handle);
            }
            headerBar.Children.Add(cell);
        }
        tableInner.Children.Add(headerBar);

        // Rows container (virtualized window over full row count)
        var selBounds = GetSelectionBounds();
        var bodyDiv = new Div
        {
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;overflow-y:auto;overflow-x:hidden;"
        };
        if (winStart > 0)
            bodyDiv.Children.Add(new Div { Style = $"height:{FmtPx(winStart * rowHeight)};flex-shrink:0;" });

        for (var r = winStart; r < winEnd; r++)
        {
            var rowEl = rows[r];
            var rowId = GetJsonString(rowEl, keyField) ?? "";
            var rowSelected = !isExcel && !string.IsNullOrEmpty(rowId) && string.Equals(rowId, state.SelectedId, StringComparison.Ordinal);
            var isFirstHeaderRow = isExcel && r == 0 && highlightFirst;
            var dataScope = new MacExplorer.Controls.PluginUi.PluginBindingScope(rowEl, r, rows.Count, bindingScope, rowId);
            var capturedRow = r;
            var capturedRowId = rowId;

            var rowDiv = new Div
            {
                Style = $"display:grid;grid-template-columns:{gridColsCss};min-height:{(isExcel ? "26px" : "28px")};align-items:stretch;flex-shrink:0;{(isExcel ? "" : "padding:0 8px;border-bottom:1px solid var(--dialog-divider);cursor:pointer;")}{(rowSelected ? "background:var(--interaction-selected);" : "")}",
                OnClick = !isExcel
                    ? _ =>
                    {
                        if (string.Equals(state.SelectedId, capturedRowId, StringComparison.Ordinal)) return;
                        state.SelectedId = capturedRowId;
                        if (selectedBound != null) _model.TrySetString(selectedBound, capturedRowId);
                        var extra = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["itemId"] = ToJsonElement(capturedRowId) };
                        FireEvent(node, "select", ToJsonElement(capturedRowId), extra, dataScope);
                        TriggerRebuildImmediate();
                    }
                    : null
            };

            for (var c = 0; c < columns.Count; c++)
            {
                var col = columns[c];
                var isRowNumCol = isExcel && c == 0 && col.Key == "_row";
                var cellText = rowEl.TryGetProperty(col.Key, out var ve) ? FormatJson(ve) : "";
                var capturedCol = c;

                Node cellContent;
                if (col.CellTemplate != null && !selectableText)
                {
                    cellContent = RenderNode(col.CellTemplate, scope, dataScope, null);
                }
                else
                {
                    cellContent = new Span(cellText)
                    {
                        Style = $"font-size:{(isRowNumCol ? "11px" : "12px")};font-weight:{(isFirstHeaderRow ? "600" : "400")};color:{(isRowNumCol ? "var(--text-muted)" : "var(--text-primary)")};text-align:{(isRowNumCol ? "center" : (isFirstHeaderRow ? "left" : MapTextAlignCss(col.Align)))};white-space:nowrap;overflow:hidden;text-overflow:ellipsis;width:100%;{(selectableText && !isExcel ? "user-select:text;" : "")}"
                    };
                }

                if (!isExcel)
                {
                    var slot = new Div
                    {
                        Style = $"display:flex;align-items:center;justify-content:{MapFlexAlign(col.Align)};padding:0 4px;min-width:0;overflow:hidden;"
                    };
                    if (!string.IsNullOrEmpty(cellText)) slot.Attributes["title"] = cellText;
                    slot.Children.Add(cellContent);
                    rowDiv.Children.Add(slot);
                    continue;
                }

                var inSel = !isRowNumCol && selBounds is { } b && r >= b.MinR && r <= b.MaxR && c >= b.MinC && c <= b.MaxC;
                string borderCss;
                string bgCss;
                if (isRowNumCol)
                {
                    bgCss = "background:var(--surface-muted);";
                    borderCss = "border-bottom:1px solid var(--workspace-divider);";
                }
                else if (inSel && selBounds is { } sb)
                {
                    bgCss = "background:var(--interaction-selected);";
                    var bt = r == sb.MinR ? "1.5px" : "0.5px";
                    var br = c == sb.MaxC ? "1.5px" : "0";
                    var bb = r == sb.MaxR ? "1.5px" : "0.5px";
                    var bl = c == sb.MinC ? "1.5px" : "0.5px";
                    borderCss = $"border-style:solid;border-color:var(--accent);border-width:{bt} {br} {bb} {bl};";
                }
                else
                {
                    bgCss = isFirstHeaderRow ? "background:var(--interaction-selected);" : "background:transparent;";
                    borderCss = $"{(c == 0 ? "" : "border-left:1px solid var(--workspace-divider);")}border-bottom:1px solid var(--workspace-divider);";
                }

                var excelCell = new Div
                {
                    Style = $"display:flex;align-items:center;justify-content:{(isRowNumCol ? "center" : MapFlexAlign(isFirstHeaderRow ? "left" : col.Align))};padding:0 {(isRowNumCol ? "4px" : "8px")};min-height:26px;min-width:0;overflow:hidden;box-sizing:border-box;{bgCss}{borderCss}{(isRowNumCol ? "cursor:pointer;" : "")}"
                };
                if (!string.IsNullOrEmpty(cellText)) excelCell.Attributes["title"] = cellText;
                excelCell.Children.Add(cellContent);

                if (isRowNumCol)
                {
                    excelCell.OnPointerDown = e =>
                    {
                        if (e.Button != PointerButtons.Left) return;
                        e.StopPropagation();
                        state.SelAnchor = (capturedRow, state.MinDataCol);
                        state.SelEnd = (capturedRow, Math.Max(state.MinDataCol, columns.Count - 1));
                        state.TableRef.Current?.Focus();
                        TriggerRebuildImmediate();
                    };
                }
                else
                {
                    excelCell.OnPointerDown = e =>
                    {
                        if (e.Button == PointerButtons.Right)
                        {
                            e.StopPropagation();
                            state.ContextRow = capturedRow;
                            var b = GetSelectionBounds();
                            var inside = b is { } sb && capturedRow >= sb.MinR && capturedRow <= sb.MaxR && capturedCol >= sb.MinC && capturedCol <= sb.MaxC;
                            if (!inside)
                            {
                                state.SelAnchor = (capturedRow, capturedCol);
                                state.SelEnd = (capturedRow, capturedCol);
                            }
                            var finalBounds = GetSelectionBounds();
                            if (finalBounds is { } fb)
                            {
                                var multi = fb.MaxR > fb.MinR || fb.MaxC > fb.MinC;
                                var copyLabel = multi
                                    ? LocalizationText.Get("plugin.table.cells", fb.MaxR - fb.MinR + 1, fb.MaxC - fb.MinC + 1)
                                    : LocalizationText.Get("plugin.table.copy");
                                var entries = new List<ContextMenuEntry>
                                {
                                    new(copyLabel, MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve("copy"), CopySelectionTsv),
                                };
                                if (multi)
                                    entries.Add(new(LocalizationText.Get("plugin.table.markdown"), null, () => _onCopyText?.Invoke(BuildSelectionMarkdown(fb.MinR, fb.MaxR, fb.MinC, fb.MaxC))));
                                entries.Add(new(LocalizationText.Get("plugin.table.row"), null, () =>
                                {
                                    if (state.ContextRow >= 0 && state.ContextRow < rows.Count && columns.Count > state.MinDataCol)
                                        _onCopyText?.Invoke(BuildSelectionTsv(state.ContextRow, state.ContextRow, state.MinDataCol, columns.Count - 1));
                                }));
                                OpenContextMenu(entries, e.Position);
                            }
                            return;
                        }

                        if (e.Button != PointerButtons.Left) return;
                        e.StopPropagation();
                        if (e.Modifiers.HasFlag(KeyModifiers.Shift) && state.SelAnchor != null)
                        {
                            state.SelEnd = (capturedRow, capturedCol);
                            state.IsDraggingCells = false;
                        }
                        else
                        {
                            state.SelAnchor = (capturedRow, capturedCol);
                            state.SelEnd = (capturedRow, capturedCol);
                            state.IsDraggingCells = true;
                            state.DragMoved = false;
                        }
                        state.TableRef.Current?.Focus();
                        TriggerRebuildImmediate();
                    };
                    excelCell.OnPointerEnter = _ =>
                    {
                        if (!state.IsDraggingCells) return;
                        var next = (capturedRow, capturedCol);
                        if (state.SelEnd != next)
                        {
                            state.DragMoved = true;
                            state.SelEnd = next;
                            TriggerRebuildImmediate();
                        }
                    };
                    excelCell.OnPointerUp = _ =>
                    {
                        if (!state.IsDraggingCells) return;
                        state.IsDraggingCells = false;
                        if (state.DragMoved && GetSelectionBounds() is { } b && (b.MaxR > b.MinR || b.MaxC > b.MinC))
                            CopySelectionTsv();
                    };
                }

                rowDiv.Children.Add(excelCell);
            }
            bodyDiv.Children.Add(rowDiv);
        }

        if (winEnd < rows.Count)
            bodyDiv.Children.Add(new Div { Style = $"height:{FmtPx((rows.Count - winEnd) * rowHeight)};flex-shrink:0;" });

        if (rows.Count == 0 && !string.IsNullOrEmpty(GetString(node, "emptyText", "")))
        {
            bodyDiv.Children.Add(new Span(GetString(node, "emptyText", ""))
            {
                Style = "font-size:12px;color:var(--text-muted);text-align:center;padding:18px 12px;width:100%;"
            });
        }

        tableInner.Children.Add(AppScrollArea.Wrap(bodyDiv, vertical: true, horizontal: false, controller: state.VScroll, key: $"{tableKey}:v"));

        if (allowHScroll)
        {
            state.HScroll ??= new ScrollController();
            var hHost = new Div { Style = "flex:1;width:100%;min-width:0;min-height:0;overflow-x:auto;overflow-y:hidden;display:flex;flex-direction:column;" };
            hHost.Children.Add(tableInner);
            root.Children.Add(AppScrollArea.Wrap(hHost, vertical: false, horizontal: true, controller: state.HScroll, key: $"{tableKey}:h"));
        }
        else
        {
            root.Children.Add(tableInner);
        }

        return root;
    }

    private static string MapFlexAlign(string align) => align.ToLowerInvariant() switch
    {
        "center" => "center",
        "right" or "end" => "flex-end",
        _ => "flex-start"
    };

    private static string EscapeTsvCell(string text)
        => text.IndexOfAny(['\t', '\r', '\n', '"']) < 0
            ? text
            : "\"" + text.Replace("\"", "\"\"") + "\"";

    private static double EstimateDisplayChars(string s)
    {
        double count = 0;
        foreach (var ch in s) count += ch >= '\u2E80' ? 1.8 : 1.0;
        return count;
    }

    private static double[] ResolveTableColumnPixelWidths(
        IReadOnlyList<TableColumnSpec> columns,
        double availableWidth,
        double minStarWidth,
        IReadOnlyDictionary<string, double>? overrides)
    {
        var widths = new double[columns.Count];
        var starWeights = new double[columns.Count];
        double fixedSum = 0;
        double starSum = 0;
        int starCount = 0;

        for (var i = 0; i < columns.Count; i++)
        {
            if (overrides != null && overrides.TryGetValue(columns[i].Key, out var customW) && customW > 0)
            {
                widths[i] = Math.Clamp(customW, 36.0, 1200.0);
                fixedSum += widths[i];
                continue;
            }
            var spec = (columns[i].WidthSpec ?? "*").Trim();
            if (spec.EndsWith('*'))
            {
                var weightText = spec[..^1];
                var weight = string.IsNullOrEmpty(weightText)
                    ? 1.0
                    : (double.TryParse(weightText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : 1.0);
                starWeights[i] = weight;
                starSum += weight;
                starCount++;
            }
            else if (double.TryParse(spec.EndsWith("px", StringComparison.OrdinalIgnoreCase) ? spec[..^2] : spec, NumberStyles.Float, CultureInfo.InvariantCulture, out var px) && px > 0)
            {
                widths[i] = Math.Max(24.0, px);
                fixedSum += widths[i];
            }
            else
            {
                widths[i] = 120.0;
                fixedSum += widths[i];
            }
        }

        if (starCount > 0 && starSum > 0)
        {
            var remaining = Math.Max(0, availableWidth - fixedSum);
            if (availableWidth <= 0 || remaining < starCount * minStarWidth)
            {
                for (var i = 0; i < columns.Count; i++)
                    if (starWeights[i] > 0)
                        widths[i] = Math.Max(minStarWidth, 120.0 * starWeights[i]);
            }
            else
            {
                double assigned = 0;
                for (var i = 0; i < columns.Count; i++)
                {
                    if (starWeights[i] <= 0) continue;
                    var w = Math.Floor(remaining * (starWeights[i] / starSum));
                    widths[i] = w;
                    assigned += w;
                }
                var leftover = Math.Floor(remaining - assigned);
                for (var i = 0; i < columns.Count && leftover >= 1; i++)
                {
                    if (starWeights[i] <= 0) continue;
                    widths[i] += 1;
                    leftover -= 1;
                }
            }
        }
        return widths;
    }

    private static List<TableColumnSpec> ParseTableColumnsFromList(List<JsonElement> rawCols)
    {
        var result = new List<TableColumnSpec>();
        foreach (var col in rawCols)
        {
            if (col.ValueKind != JsonValueKind.Object) continue;
            PluginUiV2Node? cellTemplate = null;
            if (col.TryGetProperty("template", out var tplEl) && tplEl.ValueKind == JsonValueKind.Object)
            {
                try { cellTemplate = tplEl.Deserialize(PluginJsonContext.Default.PluginUiV2Node); } catch { }
            }
            result.Add(new TableColumnSpec(
                Key: GetJsonString(col, "key") ?? "",
                Title: GetJsonString(col, "title") ?? GetJsonString(col, "label") ?? GetJsonString(col, "key") ?? "",
                WidthSpec: GetJsonString(col, "width") ?? "*",
                Sortable: col.TryGetProperty("sortable", out var s) && s.ValueKind == JsonValueKind.True,
                Align: GetJsonString(col, "align") ?? "left",
                CellTemplate: cellTemplate));
        }
        return result;
    }
}
