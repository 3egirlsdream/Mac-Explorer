using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.PluginSdk;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls.PluginUi;

public sealed partial class PluginSurfaceRenderer
{
    private Div BuildFlex(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool defaultColumn,
        bool defaultWrap)
    {
        var dirProp = GetString(node, "direction", defaultColumn ? "column" : "row").ToLowerInvariant();
        var isCol = dirProp.StartsWith("column", StringComparison.Ordinal);
        var reverse = dirProp.EndsWith("reverse", StringComparison.Ordinal);
        var doWrap = GetBool(node, "wrap", defaultWrap);
        var gap = node.Style?.Gap ?? GetDouble(node, "gap", GetDouble(node, "spacing", 8));
        var colGap = node.Style?.ColumnGap ?? GetDouble(node, "columnGap", gap);
        var rowGap = node.Style?.RowGap ?? GetDouble(node, "rowGap", gap);

        var dir = isCol ? (reverse ? "column-reverse" : "column") : (reverse ? "row-reverse" : "row");
        var wrapCss = doWrap ? "flex-wrap:wrap;" : "";
        var justifyCss = MapJustifyCss(GetString(node, "justify", "start"));
        var alignCss = MapAlignItemsCss(GetString(node, "alignItems", isCol ? "stretch" : "center"));
        var gapCss = Math.Abs(colGap - rowGap) < 0.01
            ? $"gap:{FmtPx(gap)};"
            : $"column-gap:{FmtPx(colGap)};row-gap:{FmtPx(rowGap)};";

        var baseCss = isCol
            ? $"display:flex;flex-direction:{dir};width:100%;{alignCss}{justifyCss}{wrapCss}{gapCss}min-width:0;"
            : $"display:flex;flex-direction:{dir};{alignCss}{justifyCss}{wrapCss}{gapCss}min-width:0;";

        var el = new Div { Style = AppendStyle(baseCss, ResolvePaddingCss(node, null)) };
        if (node.Children != null)
        {
            foreach (var child in node.Children)
                el.Children.Add(WrapFlexChildIfNeeded(RenderNode(child, scope, bindingScope, null), child, isCol));
        }
        return WrapOptionalContainer(el, node, scope, bindingScope);
    }

    private Div BuildStack(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool horizontal)
    {
        var gap = node.Style?.Gap ?? GetDouble(node, "spacing", 8);
        var dir = horizontal ? "row" : "column";
        var align = horizontal ? "align-items:center;" : "align-items:stretch;";
        var width = horizontal ? "" : "width:100%;";
        var baseCss = $"display:flex;flex-direction:{dir};{align}{width}gap:{FmtPx(gap)};min-width:0;";

        var el = new Div { Style = AppendStyle(baseCss, ResolvePaddingCss(node, null)) };
        if (node.Children != null)
        {
            foreach (var child in node.Children)
                el.Children.Add(WrapFlexChildIfNeeded(RenderNode(child, scope, bindingScope, null), child, parentIsColumn: !horizontal));
        }
        return WrapOptionalContainer(el, node, scope, bindingScope);
    }

    private static Node WrapFlexChildIfNeeded(Node rendered, PluginUiV2Node child, bool parentIsColumn)
    {
        var sb = new StringBuilder();
        var hints = BuildFlexHintCss(child);
        var childType = (child.Type ?? "").ToLowerInvariant();
        if (hints.Length == 0 && !parentIsColumn && childType is "button" or "badge" or "chip" or "icon" or "progress" or "segmented" or "select" or "toggle" or "checkbox")
            hints = "flex-shrink:0;";
        if (hints.Length > 0) sb.Append(hints);

        var hasGrow = child.Style?.FlexGrow is > 0 || (TryGetDouble(child, "flexGrow", out var fg) && fg > 0);
        var hasExplicitWidth = child.Style?.Width is > 0 || TryGetDouble(child, "width", out _);
        var hasMaxWidth = child.Style?.MaxWidth is > 0 || TryGetDouble(child, "maxWidth", out _);
        var hAlign = (child.Style?.HorizontalAlignment ?? GetString(child, "horizontalAlignment", "")).ToLowerInvariant();
        var vAlign = (child.Style?.VerticalAlignment ?? GetString(child, "verticalAlignment", "")).ToLowerInvariant();

        if (parentIsColumn)
        {
            if (hAlign.Length > 0)
            {
                sb.Append(MapAlignSelfCss(hAlign));
                if (hAlign == "center" && hasMaxWidth && !hasExplicitWidth)
                    sb.Append("width:100%;box-sizing:border-box;");
                else if (hAlign is "left" or "start" or "center" or "right" or "end" && !hasExplicitWidth && !hasMaxWidth && rendered is ElementNode hEl)
                    StripFullWidthCss(hEl);
            }
        }
        else
        {
            if (hasGrow && !hasExplicitWidth && rendered is ElementNode growEl)
                StripFullWidthCss(growEl);
            if (vAlign.Length > 0)
                sb.Append(MapAlignSelfCss(vAlign));
            if (hAlign is "right" or "end")
                sb.Append("margin-left:auto;");
            else if (hAlign == "center")
                sb.Append("margin-left:auto;margin-right:auto;");
        }

        var extra = sb.ToString();
        if (extra.Length == 0) return rendered;

        if (rendered is ElementNode en)
        {
            en.Style = AppendStyle(en.Style, extra);
            return en;
        }

        var wrap = new Div { Style = AppendStyle("display:flex;flex-direction:column;min-width:0;", extra) };
        wrap.Children.Add(rendered);
        return wrap;
    }

    private static void StripFullWidthCss(ElementNode el)
    {
        var raw = el.Style.Text ?? string.Empty;
        if (!raw.Contains("width:100%", StringComparison.OrdinalIgnoreCase)) return;
        el.Style = raw
            .Replace("width:100%;", "", StringComparison.OrdinalIgnoreCase)
            .Replace("width:100%", "", StringComparison.OrdinalIgnoreCase);
    }

    private static string MapFlexMainJustifyCss(string v) => v.ToLowerInvariant() switch
    {
        "top" or "start" or "left" => "justify-content:flex-start;",
        "center" => "justify-content:center;",
        "bottom" or "end" or "right" => "justify-content:flex-end;",
        _ => ""
    };

    private static Node StretchFillChild(Node rendered, PluginUiV2Node child)
    {
        var hasExplicitHeight = child.Style?.Height is > 0 || TryGetDouble(child, "height", out _);
        if (hasExplicitHeight) return rendered;
        var childType = (child.Type ?? "").ToLowerInvariant();
        if (childType is "pane_header" or "pane_footer" or "divider" or "button" or "badge" or "chip" or "icon" or "toggle" or "checkbox" or "text_input" or "number_input" or "segmented" or "select")
            return rendered;
        if (rendered is ElementNode en)
        {
            en.Style = AppendStyle(en.Style, "flex:1;min-height:0;min-width:0;");
            return en;
        }
        return new Div
        {
            Style = "display:flex;flex-direction:column;flex:1;width:100%;min-height:0;min-width:0;",
            Children = { rendered }
        };
    }

    private Div BuildGrid(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var gap = node.Style?.Gap ?? GetDouble(node, "gap", GetDouble(node, "spacing", 8));
        var colGap = node.Style?.ColumnGap ?? GetDouble(node, "columnSpacing", GetDouble(node, "columnGap", gap));
        var rowGap = node.Style?.RowGap ?? GetDouble(node, "rowSpacing", GetDouble(node, "rowGap", gap));

        string colsCss;
        if (TryGetInt(node, "columns", out var numericCols) && numericCols > 0)
        {
            colsCss = $"repeat({numericCols}, minmax(0, 1fr))";
        }
        else
        {
            var rawCols = GetString(node, "columns", "");
            colsCss = string.IsNullOrWhiteSpace(rawCols) ? "minmax(0, 1fr)" : ParseGridTemplate(rawCols);
        }

        var rawRows = GetString(node, "rows", "");
        var rowTracks = string.IsNullOrWhiteSpace(rawRows) ? Array.Empty<string>() : SplitTracks(rawRows);
        var rowsCss = rowTracks.Length > 0 ? string.Join(" ", rowTracks.Select(ParseTrackSpec)) : "";
        var hasStarRow = rowTracks.Any(t => t.Contains('*') || t.EndsWith("fr", StringComparison.OrdinalIgnoreCase));

        var sb = new StringBuilder();
        sb.Append("display:grid;");
        sb.Append("grid-template-columns:").Append(colsCss).Append(';');
        if (rowsCss.Length > 0) sb.Append("grid-template-rows:").Append(rowsCss).Append(';');
        if (colGap > 0) sb.Append("column-gap:").Append(FmtPx(colGap)).Append(';');
        if (rowGap > 0) sb.Append("row-gap:").Append(FmtPx(rowGap)).Append(';');
        sb.Append("width:100%;min-width:0;");
        if (hasStarRow) sb.Append("flex:1;height:100%;min-height:0;");
        else sb.Append("align-items:stretch;");

        var el = new Div { Style = AppendStyle(sb.ToString(), ResolvePaddingCss(node, null)) };
        if (node.Children != null)
        {
            var hasExplicitCoords = node.Children.Any(c =>
                c.Style?.GridRow != null || c.Style?.GridCol != null ||
                TryGetInt(c, "row", out _) || TryGetInt(c, "col", out _));

            foreach (var child in node.Children)
            {
                var rendered = RenderNode(child, scope, bindingScope, null);
                if (!hasExplicitCoords && rowTracks.Length == 0)
                {
                    el.Children.Add(rendered);
                    continue;
                }

                var rowIdx = child.Style?.GridRow ?? (TryGetInt(child, "row", out var pr) ? pr : -1);
                var colIdx = child.Style?.GridCol ?? (TryGetInt(child, "col", out var pc) ? pc : -1);
                var rowSpan = Math.Max(1, child.Style?.GridRowSpan ?? (TryGetInt(child, "rowSpan", out var prs) ? prs : 1));
                var colSpan = Math.Max(1, child.Style?.GridColSpan ?? (TryGetInt(child, "colSpan", out var pcs) ? pcs : 1));

                var slotCss = new StringBuilder();
                if (rowIdx >= 0) slotCss.Append("grid-row:").Append(rowIdx + 1).Append(" / span ").Append(rowSpan).Append(';');
                if (colIdx >= 0) slotCss.Append("grid-column:").Append(colIdx + 1).Append(" / span ").Append(colSpan).Append(';');

                var rowIsStar = rowIdx >= 0 && rowIdx < rowTracks.Length &&
                    (rowTracks[rowIdx].Contains('*') || rowTracks[rowIdx].EndsWith("fr", StringComparison.OrdinalIgnoreCase));
                slotCss.Append("display:flex;flex-direction:column;min-width:0;");
                if (rowIsStar) slotCss.Append("height:100%;min-height:0;overflow:hidden;");

                var hAlign = (child.Style?.HorizontalAlignment ?? GetString(child, "horizontalAlignment", "")).ToLowerInvariant();
                if (hAlign.Length > 0)
                {
                    slotCss.Append(MapJustifySelfCss(hAlign));
                    var hasExplicitW = child.Style?.Width is > 0 || TryGetDouble(child, "width", out _)
                        || child.Style?.MaxWidth is > 0 || TryGetDouble(child, "maxWidth", out _);
                    if (hAlign is "left" or "start" or "center" or "right" or "end" && !hasExplicitW && rendered is ElementNode hEl)
                        StripFullWidthCss(hEl);
                }
                else
                {
                    slotCss.Append("align-items:stretch;");
                }

                var vAlign = (child.Style?.VerticalAlignment ?? GetString(child, "verticalAlignment", "")).ToLowerInvariant();
                if (vAlign.Length > 0)
                {
                    slotCss.Append(MapAlignSelfCss(vAlign));
                    slotCss.Append(MapFlexMainJustifyCss(vAlign));
                }
                else if (!rowIsStar && rowTracks.Length == 0
                    && string.Equals(child.Type, "text", StringComparison.OrdinalIgnoreCase))
                {
                    // Legacy Avalonia BuildText defaulted to VerticalAlignment.Center inside Grids.
                    slotCss.Append("justify-content:center;");
                }

                var slot = new Div { Style = slotCss.ToString() };
                slot.Children.Add(rowIsStar ? StretchFillChild(rendered, child) : rendered);
                el.Children.Add(slot);
            }
        }
        return WrapOptionalContainer(el, node, scope, bindingScope);
    }

    private Div BuildResponsiveGrid(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var gap = node.Style?.Gap ?? GetDouble(node, "gap", GetDouble(node, "spacing", 10));
        var colGap = node.Style?.ColumnGap ?? GetDouble(node, "columnGap", gap);
        var rowGap = node.Style?.RowGap ?? GetDouble(node, "rowGap", gap);
        var minItemW = Math.Max(60, GetDouble(node, "minItemWidth", 180));
        var minCols = Math.Max(1, TryGetInt(node, "minColumns", out var mc) ? mc : 1);
        var maxCols = Math.Max(minCols, TryGetInt(node, "maxColumns", out var xc) ? xc : 8);
        var fixedCols = TryGetInt(node, "columns", out var fc) ? fc : 0;
        var aspectRatio = GetDouble(node, "itemAspectRatio", 0);

        var colsCss = BuildResponsiveColumnsCss(fixedCols, minCols, maxCols, minItemW);
        var sb = new StringBuilder();
        sb.Append("display:grid;width:100%;min-width:0;");
        sb.Append("grid-template-columns:").Append(colsCss).Append(';');
        sb.Append("column-gap:").Append(FmtPx(colGap)).Append(";row-gap:").Append(FmtPx(rowGap)).Append(';');
        var el = new Div { Style = AppendStyle(sb.ToString(), ResolvePaddingCss(node, null)) };

        if (node.Children != null)
        {
            foreach (var child in node.Children)
            {
                var rendered = RenderNode(child, scope, bindingScope, null);
                if (aspectRatio > 0.05 && double.IsFinite(aspectRatio))
                {
                    var cell = new Div { Style = $"aspect-ratio:{FmtNum(aspectRatio)};min-width:0;min-height:0;overflow:hidden;display:flex;flex-direction:column;" };
                    cell.Children.Add(rendered);
                    el.Children.Add(cell);
                }
                else
                {
                    el.Children.Add(rendered);
                }
            }
        }
        return WrapOptionalContainer(el, node, scope, bindingScope);
    }

    private static string BuildResponsiveColumnsCss(int fixedCols, int minCols, int maxCols, double minItemW)
    {
        if (fixedCols > 0)
            return $"repeat({Math.Clamp(fixedCols, 1, 24)}, minmax(0, 1fr))";
        if (minCols > 1 && maxCols <= minCols)
            return $"repeat({minCols}, minmax(0, 1fr))";
        return $"repeat(auto-fill, minmax({FmtNum(minItemW)}px, 1fr))";
    }

    private Div BuildDock(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var children = (node.Children ?? []).Where(c => IsNodeVisible(c, bindingScope)).ToList();
        var lastChildFill = GetBool(node, "lastChildFill", true);

        var top = new List<PluginUiV2Node>();
        var bottom = new List<PluginUiV2Node>();
        var left = new List<PluginUiV2Node>();
        var right = new List<PluginUiV2Node>();
        var center = new List<PluginUiV2Node>();

        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            var rawDock = (child.Style?.Dock ?? GetString(child, "dock", "")).ToLowerInvariant();
            if (lastChildFill && i == children.Count - 1 && center.Count == 0 && rawDock.Length == 0)
            {
                center.Add(child);
                continue;
            }
            switch (rawDock)
            {
                case "top": top.Add(child); break;
                case "bottom": bottom.Add(child); break;
                case "left": left.Add(child); break;
                case "right": right.Add(child); break;
                default: center.Add(child); break;
            }
        }

        if (lastChildFill && center.Count == 0 && children.Count > 0)
        {
            var fill = children[^1];
            top.Remove(fill);
            bottom.Remove(fill);
            left.Remove(fill);
            right.Remove(fill);
            center.Add(fill);
        }

        var outer = new Div { Style = "display:flex;flex-direction:column;flex:1;width:100%;min-width:0;min-height:0;overflow:hidden;" };
        foreach (var t in top)
        {
            var slot = new Div { Style = "flex-shrink:0;width:100%;min-width:0;display:flex;flex-direction:column;" };
            slot.Children.Add(RenderNode(t, scope, bindingScope, null));
            outer.Children.Add(slot);
        }

        if (left.Count > 0 || right.Count > 0)
        {
            var midRow = new Div { Style = "display:flex;flex-direction:row;flex:1;width:100%;min-width:0;min-height:0;overflow:hidden;" };
            foreach (var l in left)
            {
                var slot = new Div { Style = "flex-shrink:0;min-height:0;display:flex;flex-direction:column;" };
                slot.Children.Add(RenderNode(l, scope, bindingScope, null));
                midRow.Children.Add(slot);
            }
            var midCenter = new Div { Style = "flex:1;min-width:0;min-height:0;overflow:hidden;display:flex;flex-direction:column;" };
            foreach (var c in center)
            {
                var r = RenderNode(c, scope, bindingScope, null);
                midCenter.Children.Add(center.Count == 1 ? StretchFillChild(r, c) : r);
            }
            midRow.Children.Add(midCenter);
            foreach (var r in right)
            {
                var slot = new Div { Style = "flex-shrink:0;min-height:0;display:flex;flex-direction:column;" };
                slot.Children.Add(RenderNode(r, scope, bindingScope, null));
                midRow.Children.Add(slot);
            }
            outer.Children.Add(midRow);
        }
        else if (center.Count > 0)
        {
            var midCenter = new Div { Style = "flex:1;width:100%;min-width:0;min-height:0;overflow:hidden;display:flex;flex-direction:column;" };
            foreach (var c in center)
            {
                var r = RenderNode(c, scope, bindingScope, null);
                midCenter.Children.Add(center.Count == 1 ? StretchFillChild(r, c) : r);
            }
            outer.Children.Add(midCenter);
        }

        foreach (var b in bottom)
        {
            var slot = new Div { Style = "flex-shrink:0;width:100%;min-width:0;display:flex;flex-direction:column;" };
            slot.Children.Add(RenderNode(b, scope, bindingScope, null));
            outer.Children.Add(slot);
        }

        return WrapOptionalContainer(outer, node, scope, bindingScope);
    }

    private Div BuildSplitPane(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var children = (node.Children ?? []).Where(c => IsNodeVisible(c, bindingScope)).ToArray();
        var orientation = GetString(node, "orientation", GetString(node, "direction", GetString(node, "axis", "horizontal")));
        var vertical = string.Equals(orientation, "vertical", StringComparison.OrdinalIgnoreCase);
        var workspaceStyle = string.Equals(GetString(node, "variant", "workspace"), "workspace", StringComparison.OrdinalIgnoreCase);
        var sizes = ReadSplitSizes(node);
        var minSizes = GetDoubleArray(node, "minSizes");
        var splitterSize = Math.Max(4, GetDouble(node, "splitterSize", workspaceStyle ? 6 : 6));
        var splitKey = StableNodeKey(node, "split", bindingScope);

        var dir = vertical ? "column" : "row";
        var containerRef = new Ref<Element>();
        var container = new Div
        {
            Ref = containerRef,
            Style = $"display:flex;flex-direction:{dir};flex:1;width:100%;height:100%;min-width:0;min-height:0;overflow:hidden;background:{(workspaceStyle ? "var(--workspace-content-bg)" : "transparent")};"
        };

        var hasCustom = _localSplitRatios.TryGetValue(splitKey, out var customRatios) && customRatios.Length == children.Length;
        var paneRefs = new Ref<Element>[children.Length];
        for (var i = 0; i < children.Length; i++)
        {
            paneRefs[i] = new Ref<Element>();
            var minPx = i < minSizes.Length ? Math.Max(0, minSizes[i]) : 160;
            string paneSizeCss;
            if (hasCustom)
            {
                var r = Math.Max(0.05, customRatios![i]);
                var minCss = vertical ? $"min-height:{FmtPx(minPx)};" : $"min-width:{FmtPx(minPx)};";
                paneSizeCss = $"flex:{r.ToString("0.####", CultureInfo.InvariantCulture)} 1 0;min-width:0;min-height:0;{minCss}";
            }
            else
            {
                var spec = i < sizes.Length ? sizes[i] : "*";
                paneSizeCss = BuildSplitTrackCss(spec, vertical, minPx);
            }

            var pane = new Div
            {
                Ref = paneRefs[i],
                Style = $"{paneSizeCss}background:var(--workspace-surface-bg);display:flex;flex-direction:column;overflow:hidden;"
            };
            pane.Children.Add(StretchFillChild(RenderNode(children[i], scope, bindingScope, null), children[i]));
            container.Children.Add(pane);

            if (i < children.Length - 1)
            {
                var leftIdx = i;
                var rightIdx = i + 1;
                var minLeft = leftIdx < minSizes.Length ? Math.Max(0, minSizes[leftIdx]) : 160;
                var minRight = rightIdx < minSizes.Length ? Math.Max(0, minSizes[rightIdx]) : 160;
                var dragging = false;
                var dragPointerId = -1L;
                double startCoord = 0;
                double startTotal = 0;
                double startLeftPx = 0;
                double startRightPx = 0;
                double[] baseSizesPx = [];

                var hairlineCss = vertical
                    ? "height:1px;width:100%;background:var(--workspace-divider);pointer-events:none;"
                    : "width:1px;height:100%;background:var(--workspace-divider);pointer-events:none;";
                var splitterCss = vertical
                    ? $"height:{FmtPx(splitterSize)};min-height:{FmtPx(splitterSize)};width:100%;display:flex;align-items:center;justify-content:center;background:transparent;cursor:ns-resize;flex-shrink:0;z-index:2;"
                    : $"width:{FmtPx(splitterSize)};min-width:{FmtPx(splitterSize)};height:100%;display:flex;align-items:center;justify-content:center;background:transparent;cursor:ew-resize;flex-shrink:0;z-index:2;";

                var splitter = new Div { Style = splitterCss };
                if (workspaceStyle)
                    splitter.Children.Add(new Div { Style = hairlineCss });

                splitter.OnPointerDown = e =>
                {
                    if (e.Button != PointerButtons.Left) return;
                    e.StopPropagation();
                    dragging = true;
                    dragPointerId = e.PointerId;
                    startCoord = vertical ? e.Position.Y : e.Position.X;
                    baseSizesPx = new double[children.Length];
                    for (var k = 0; k < children.Length; k++)
                    {
                        var rect = paneRefs[k].Current?.GetBoundingClientRect() ?? default;
                        baseSizesPx[k] = Math.Max(1, vertical ? rect.Height : rect.Width);
                    }
                    startLeftPx = baseSizesPx[leftIdx];
                    startRightPx = baseSizesPx[rightIdx];
                    startTotal = baseSizesPx.Sum();
                    e.CurrentTarget?.SetPointerCapture(e.PointerId);
                };
                splitter.OnPointerMove = e =>
                {
                    if (!dragging || e.PointerId != dragPointerId) return;
                    if ((e.Buttons & PointerButtons.Left) == 0)
                    {
                        dragging = false;
                        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                        dragPointerId = -1L;
                        return;
                    }
                    e.StopPropagation();
                    var delta = (vertical ? e.Position.Y : e.Position.X) - startCoord;
                    var pairSum = startLeftPx + startRightPx;
                    var maxLeft = Math.Max(minLeft, pairSum - minRight);
                    var nextLeft = Math.Clamp(startLeftPx + delta, minLeft, maxLeft);
                    var nextRight = Math.Max(minRight, pairSum - nextLeft);

                    var ratios = new double[children.Length];
                    for (var k = 0; k < children.Length; k++)
                    {
                        var px = k == leftIdx ? nextLeft : (k == rightIdx ? nextRight : baseSizesPx[k]);
                        ratios[k] = startTotal > 0 ? px / startTotal : 1.0 / Math.Max(1, children.Length);
                    }
                    _localSplitRatios[splitKey] = ratios;
                    TriggerRebuildImmediate();
                };
                splitter.OnPointerUp = e =>
                {
                    if (!dragging || e.PointerId != dragPointerId) return;
                    dragging = false;
                    e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                    dragPointerId = -1L;
                    e.StopPropagation();
                };
                splitter.OnPointerCancel = e =>
                {
                    if (!dragging || e.PointerId != dragPointerId) return;
                    dragging = false;
                    e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                    dragPointerId = -1L;
                };
                container.Children.Add(splitter);
            }
        }
        return WrapOptionalContainer(container, node, scope, bindingScope);
    }

    private static string BuildSplitTrackCss(string spec, bool vertical, double minPx)
    {
        spec = spec.Trim();
        var minCss = minPx > 0 ? (vertical ? $"min-height:{FmtPx(minPx)};" : $"min-width:{FmtPx(minPx)};") : "";
        if (spec.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            return $"flex:0 0 auto;min-width:0;min-height:0;{minCss}";
        if (spec.EndsWith('*'))
        {
            var num = spec[..^1].Trim();
            var w = string.IsNullOrEmpty(num) ? 1 : (double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 1);
            return $"flex:{FmtNum(w)} 1 0;min-width:0;min-height:0;{minCss}";
        }
        if (spec.EndsWith("fr", StringComparison.OrdinalIgnoreCase))
        {
            var num = spec[..^2].Trim();
            var w = double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 1;
            return $"flex:{FmtNum(w)} 1 0;min-width:0;min-height:0;{minCss}";
        }
        var rawPx = spec.EndsWith("px", StringComparison.OrdinalIgnoreCase) ? spec[..^2].Trim() : spec;
        if (double.TryParse(rawPx, NumberStyles.Float, CultureInfo.InvariantCulture, out var px) && px > 0)
        {
            return vertical
                ? $"height:{FmtPx(px)};flex:0 0 {FmtPx(px)};min-width:0;{minCss}"
                : $"width:{FmtPx(px)};flex:0 0 {FmtPx(px)};min-height:0;{minCss}";
        }
        return $"flex:1 1 0;min-width:0;min-height:0;{minCss}";
    }

    private static string[] ReadSplitSizes(PluginUiV2Node node)
    {
        if (node.Props == null || !node.Props.TryGetValue("sizes", out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
                list.Add(item.GetString() ?? "*");
            else if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var d))
                list.Add(d.ToString(CultureInfo.InvariantCulture));
        }
        return list.ToArray();
    }

    private Div BuildOverlay(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var clip = node.Style?.ClipToBounds ?? GetBool(node, "clipToBounds", true);
        var overflowCss = clip ? "overflow:hidden;" : "overflow:visible;";
        var el = new Div
        {
            Style = $"display:grid;grid-template-columns:minmax(0,1fr);grid-template-rows:minmax(0,1fr);flex:1;width:100%;min-width:0;min-height:0;{overflowCss}"
        };
        if (node.Children != null)
        {
            foreach (var child in node.Children)
            {
                var hAlign = (child.Style?.HorizontalAlignment ?? GetString(child, "horizontalAlignment", "")).ToLowerInvariant();
                var vAlign = (child.Style?.VerticalAlignment ?? GetString(child, "verticalAlignment", "")).ToLowerInvariant();
                var isFloatingH = hAlign is "left" or "start" or "center" or "right" or "end";
                var isFloatingV = vAlign is "top" or "start" or "center" or "bottom" or "end";
                var isFloating = isFloatingH || isFloatingV;

                var hCss = isFloatingH ? MapJustifySelfCss(hAlign) : "align-items:stretch;";
                var vCss = isFloatingV ? MapFlexMainJustifyCss(vAlign) : "justify-content:stretch;";
                var peCss = isFloating ? "pointer-events:none;" : "";

                var rendered = RenderNode(child, scope, bindingScope, null);
                var hasExplicitW = child.Style?.Width is > 0 || TryGetDouble(child, "width", out _);
                if (isFloatingH && !hasExplicitW && rendered is ElementNode floatEl)
                    StripFullWidthCss(floatEl);
                if (isFloating && rendered is ElementNode peEl)
                    peEl.Style = AppendStyle(peEl.Style, "pointer-events:auto;");

                var slot = new Div
                {
                    Style = $"grid-row:1;grid-column:1;display:flex;flex-direction:column;width:100%;height:100%;min-width:0;min-height:0;{hCss}{vCss}{peCss}{overflowCss}"
                };
                slot.Children.Add(!isFloatingV ? StretchFillChild(rendered, child) : rendered);
                el.Children.Add(slot);
            }
        }
        return WrapOptionalContainer(el, node, scope, bindingScope);
    }

    private Div BuildBox(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var gap = node.Style?.Gap ?? GetDouble(node, "spacing", GetDouble(node, "gap", 8));
        var padCss = ResolvePaddingCss(node, null);
        var radius = Math.Clamp(node.Style?.CornerRadius ?? GetDouble(node, "cornerRadius", 0), 0, 999);
        var clip = node.Style?.ClipToBounds ?? GetBool(node, "clipToBounds", false);
        var hasClick = HasEvent(node, "click");
        var boxKey = StableNodeKey(node, "box", bindingScope);
        var isHovered = string.Equals(_hoveredBoxKey, boxKey, StringComparison.Ordinal);
        var hoverBg = GetString(node, "hoverBackground", "");
        var hoverCss = !string.IsNullOrEmpty(hoverBg) && isHovered ? $"background:{ResolveColorCss(hoverBg)};" : "";

        var hasFixedHeight = node.Style?.Height is > 0 || TryGetDouble(node, "height", out _);
        var hasFixedWidth = node.Style?.Width is > 0 || TryGetDouble(node, "width", out _);
        var singleChildType = node.Children is { Length: 1 }
            ? (node.Children[0].Type ?? "").ToLowerInvariant()
            : "";
        var centerVertCss = hasFixedHeight && node.Children is { Length: 1 }
            && singleChildType is not ("image" or "canvas" or "zoom_viewport" or "compare_slider")
            ? "justify-content:center;"
            : "";
        var singleIconHAlign = node.Children is { Length: 1 }
            ? (node.Children[0].Style?.HorizontalAlignment ?? GetString(node.Children[0], "horizontalAlignment", "")).ToLowerInvariant()
            : "";
        var centerIconHorizCss = hasFixedWidth && singleChildType == "icon" && singleIconHAlign.Length == 0
            ? "align-items:center;"
            : "";

        var el = new Div
        {
            Style = $"display:flex;flex-direction:column;min-width:0;gap:{FmtPx(gap)};border-radius:{FmtPx(radius)};{centerVertCss}{centerIconHorizCss}{(clip ? "overflow:hidden;" : "")}{(hasClick ? "cursor:pointer;" : "")}{padCss}{hoverCss}"
        };
        if (hasClick)
            el.OnClick = _ => FireEvent(node, "click", null, null, bindingScope);

        if (!string.IsNullOrEmpty(hoverBg))
        {
            el.OnPointerEnter = _ =>
            {
                if (!string.Equals(_hoveredBoxKey, boxKey, StringComparison.Ordinal))
                {
                    _hoveredBoxKey = boxKey;
                    ScheduleRebuild();
                }
            };
            el.OnPointerLeave = _ =>
            {
                if (string.Equals(_hoveredBoxKey, boxKey, StringComparison.Ordinal))
                {
                    _hoveredBoxKey = null;
                    ScheduleRebuild();
                }
            };
        }

        if (node.Children != null)
        {
            var singleFill = node.Children.Length == 1
                && (node.Children[0].Type ?? "").ToLowerInvariant() is "image" or "canvas" or "zoom_viewport" or "compare_slider" or "grid" or "overlay";
            foreach (var c in node.Children)
            {
                var r = WrapFlexChildIfNeeded(RenderNode(c, scope, bindingScope, null), c, parentIsColumn: true);
                el.Children.Add(singleFill ? StretchFillChild(r, c) : r);
            }
        }
        return el;
    }

    private Div BuildCard(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var gap = node.Style?.Gap ?? GetDouble(node, "spacing", GetDouble(node, "gap", 8));
        var padCss = ResolvePaddingCss(node, "12px");
        var clip = node.Style?.ClipToBounds ?? GetBool(node, "clipToBounds", false);
        var card = new Div
        {
            Class = "settings-group",
            Style = $"display:flex;flex-direction:column;flex-shrink:0;min-width:0;gap:{FmtPx(gap)};{(clip ? "overflow:hidden;" : "overflow:visible;")}{padCss}"
        };
        if (node.Children != null)
        {
            foreach (var c in node.Children)
                card.Children.Add(WrapFlexChildIfNeeded(RenderNode(c, scope, bindingScope, null), c, parentIsColumn: true));
        }
        return card;
    }

    private Div BuildPane(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var gap = node.Style?.Gap ?? GetDouble(node, "spacing", GetDouble(node, "gap", 8));
        var padCss = ResolvePaddingCss(node, null);
        var pane = new Div
        {
            Style = $"display:flex;flex-direction:column;flex:1;width:100%;height:100%;min-width:0;min-height:0;overflow:hidden;background:var(--workspace-content-bg);gap:{FmtPx(gap)};{padCss}"
        };
        if (node.Children != null)
        {
            var single = node.Children.Length == 1;
            foreach (var c in node.Children)
            {
                var rendered = WrapFlexChildIfNeeded(RenderNode(c, scope, bindingScope, null), c, parentIsColumn: true);
                pane.Children.Add(single ? StretchFillChild(rendered, c) : rendered);
            }
        }
        return pane;
    }

    private Div BuildPaneBand(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool bottomBorder)
    {
        var hasBorder = GetBool(node, "border", true);
        var borderCss = !hasBorder
            ? ""
            : (bottomBorder ? "border-bottom:1px solid var(--workspace-divider);" : "border-top:1px solid var(--workspace-divider);");
        var padCss = ResolvePaddingCss(node, bottomBorder ? "10px 12px" : "10px");
        var gap = node.Style?.Gap ?? GetDouble(node, "spacing", GetDouble(node, "gap", 8));
        var band = new Div
        {
            Style = $"display:flex;flex-direction:column;flex-shrink:0;width:100%;min-width:0;gap:{FmtPx(gap)};background:var(--workspace-content-bg);{borderCss}{padCss}"
        };
        if (node.Children != null)
        {
            foreach (var c in node.Children)
                band.Children.Add(RenderNode(c, scope, bindingScope, null));
        }
        return band;
    }

    private Div BuildTabs(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var children = node.Children ?? [];
        var boundKey = GetBindingPath(node, "value") ?? GetBindingPath(node, "activeTab");
        var localKey = StableNodeKey(node, "tabs", bindingScope);

        string activeId;
        if (boundKey != null)
        {
            SubscribeKey(boundKey, scope, ScheduleRebuild);
            activeId = _model.Get(boundKey, bindingScope) is { ValueKind: JsonValueKind.String } s
                ? (s.GetString() ?? "")
                : GetString(node, "value", "");
        }
        else if (!_localTabs.TryGetValue(localKey, out activeId!))
        {
            activeId = GetString(node, "value", "");
        }

        var tabEntries = new List<(string Id, string Label, string? Icon, PluginUiV2Node Child)>(children.Length);
        for (var i = 0; i < children.Length; i++)
        {
            var child = children[i];
            var tabId = GetString(child, "tabId", child.Id is { Length: > 0 } cid ? cid : i.ToString(CultureInfo.InvariantCulture));
            var tabLabel = ResolveString(child, "tabTitle", bindingScope);
            if (string.IsNullOrEmpty(tabLabel)) tabLabel = ResolveString(child, "label", bindingScope);
            if (string.IsNullOrEmpty(tabLabel)) tabLabel = ResolveString(child, "title", bindingScope);
            if (string.IsNullOrEmpty(tabLabel)) tabLabel = ResolveString(child, "header", bindingScope);
            if (string.IsNullOrEmpty(tabLabel)) tabLabel = ResolveString(child, "name", bindingScope);
            if (string.IsNullOrEmpty(tabLabel)) tabLabel = $"Tab {i + 1}";
            var tabIcon = ResolveString(child, "tabIcon", bindingScope);
            if (string.IsNullOrEmpty(tabIcon)) tabIcon = ResolveString(child, "icon", bindingScope);
            tabEntries.Add((tabId, tabLabel, tabIcon, child));
        }

        if (tabEntries.Count > 0 && !tabEntries.Any(t => string.Equals(t.Id, activeId, StringComparison.Ordinal)))
            activeId = tabEntries[0].Id;

        var stretch = GetBool(node, "stretch", false);
        var hdrPad = FormatThicknessProp(node, "headerPadding", "0 0 8px 0");
        var wrapper = new Div { Style = "display:flex;flex-direction:column;flex:1;width:100%;min-height:0;min-width:0;overflow:hidden;" };
        var headerWrap = new Div { Style = $"flex-shrink:0;padding:{hdrPad};display:flex;flex-direction:row;align-items:center;" };
        var track = new Div
        {
            Class = "settings-pill-track",
            Style = $"display:flex;flex-direction:row;align-items:center;gap:3px;padding:2.5px;border-radius:8.5px;{(stretch ? "width:100%;" : "")}"
        };

        foreach (var entry in tabEntries)
        {
            var isActive = string.Equals(entry.Id, activeId, StringComparison.Ordinal);
            var captured = entry.Id;
            var btn = new Div
            {
                Class = isActive ? "settings-pill-item active" : "settings-pill-item",
                Style = $"display:flex;flex-direction:row;align-items:center;justify-content:center;gap:5px;padding:0 12px;height:26px;border-radius:6.5px;cursor:pointer;white-space:nowrap;{(stretch ? "flex:1 1 0;min-width:0;" : "flex-shrink:0;")}",
                OnClick = _ =>
                {
                    if (string.Equals(activeId, captured, StringComparison.Ordinal)) return;
                    if (boundKey != null) _model.TrySetString(boundKey, captured);
                    else _localTabs[localKey] = captured;
                    FireEvent(node, "change", ToJsonElement(captured), null, bindingScope);
                    TriggerRebuildImmediate();
                }
            };
            if (!string.IsNullOrEmpty(entry.Icon))
            {
                var icColor = isActive ? (ThemeStylesheet.IsDark ? "#F3F4F6" : "#1D1D1F") : (ThemeStylesheet.IsDark ? "#9CA3AF" : "#59606B");
                btn.Children.Add(FluentIcon.Create(MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve(entry.Icon), 12, icColor));
            }
            btn.Children.Add(new Span(entry.Label) { Style = "font-size:12px;line-height:1.2;white-space:nowrap;" });
            track.Children.Add(btn);
        }
        headerWrap.Children.Add(track);
        wrapper.Children.Add(headerWrap);

        var contentHost = new Div { Style = "flex:1;width:100%;height:100%;min-height:0;min-width:0;display:flex;flex-direction:column;overflow:hidden;" };
        foreach (var entry in tabEntries)
        {
            var isActive = string.Equals(entry.Id, activeId, StringComparison.Ordinal);
            if (!isActive) continue;
            contentHost.Children.Add(StretchFillChild(RenderNode(entry.Child, scope, bindingScope, null), entry.Child));
        }
        wrapper.Children.Add(contentHost);
        return WrapOptionalContainer(wrapper, node, scope, bindingScope);
    }

    private Div BuildExpander(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var title = ResolveString(node, "title", bindingScope) ?? "";
        SubscribeIfBound(node, "title", scope);
        var boundKey = GetBindingPath(node, "expanded");
        var localKey = StableNodeKey(node, "exp", bindingScope);

        bool expanded;
        if (boundKey != null && TryGetBinding(node, "expanded", out var expBind) && expBind != null)
        {
            SubscribeBinding(expBind, scope, ScheduleRebuild);
            expanded = EvalBool(expBind, bindingScope, defaultValue: true);
        }
        else if (!_localExpanders.TryGetValue(localKey, out expanded))
        {
            expanded = GetBool(node, "expanded", true);
        }

        var box = new Div { Style = "display:flex;flex-direction:column;width:100%;min-width:0;" };
        var hdr = new Div
        {
            Class = "btn ghost compact",
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-start;gap:6px;padding:4px 6px;width:100%;min-width:0;cursor:pointer;",
            OnClick = _ =>
            {
                var next = !expanded;
                if (boundKey != null) _model.TrySetBool(boundKey, next);
                else _localExpanders[localKey] = next;
                FireEvent(node, "change", ToJsonElement(next), null, bindingScope);
                TriggerRebuildImmediate();
            }
        };
        hdr.Children.Add(CreateTreeChevron(expanded));
        hdr.Children.Add(new Span(title) { Style = "font-size:12px;font-weight:600;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0;" });
        box.Children.Add(hdr);

        if (expanded && node.Children != null)
        {
            var gap = node.Style?.Gap ?? GetDouble(node, "spacing", 6);
            var body = new Div { Style = $"padding:6px 0 0 0;display:flex;flex-direction:column;gap:{FmtPx(gap)};width:100%;min-width:0;" };
            foreach (var c in node.Children)
                body.Children.Add(RenderNode(c, scope, bindingScope, null));
            box.Children.Add(body);
        }
        return WrapOptionalContainer(box, node, scope, bindingScope);
    }

    private Node BuildScroll(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var horizontal = GetBool(node, "horizontal", false);
        var gap = node.Style?.Gap ?? GetDouble(node, "spacing", GetDouble(node, "gap", 8));
        var padCss = ResolvePaddingCss(node, null);
        var scrollKey = StableNodeKey(node, "scroll", bindingScope);

        if (!_scrollControllers.TryGetValue(scrollKey, out var controller))
        {
            controller = new ScrollController();
            _scrollControllers[scrollKey] = controller;
        }

        if (TryGetAction(node, "load_more", out _))
        {
            var threshold = Math.Max(24, GetDouble(node, "loadMoreThreshold", 96));
            Action<ScrollEvent> onScrolled = _ =>
            {
                if (controller.MaxOffset.Y <= 1) return;
                var remaining = controller.MaxOffset.Y - controller.OffsetY;
                _scrollLoadMoreArmed.TryGetValue(scrollKey, out var triggered);
                if (remaining > threshold + 48)
                {
                    _scrollLoadMoreArmed[scrollKey] = false;
                    return;
                }
                if (remaining <= threshold && !triggered)
                {
                    _scrollLoadMoreArmed[scrollKey] = true;
                    FireEvent(node, "load_more", null, null, bindingScope);
                }
            };
            controller.Scrolled += onScrolled;
            scope.Add(new DisposableAction(() => controller.Scrolled -= onScrolled));
        }

        var inner = new Div
        {
            Style = $"flex:1;width:100%;min-height:0;min-width:0;overflow-y:auto;{(horizontal ? "overflow-x:auto;" : "overflow-x:hidden;")}display:flex;flex-direction:column;gap:{FmtPx(gap)};{padCss}"
        };
        if (node.Children != null)
        {
            foreach (var c in node.Children)
                inner.Children.Add(WrapFlexChildIfNeeded(RenderNode(c, scope, bindingScope, null), c, parentIsColumn: true));
        }
        return AppScrollArea.Wrap(inner, vertical: true, horizontal: horizontal, controller: controller, key: scrollKey);
    }

    private static Div BuildDivider(PluginUiV2Node node)
    {
        var vertical = string.Equals(GetString(node, "orientation", "horizontal"), "vertical", StringComparison.OrdinalIgnoreCase);
        var margin = FormatThicknessProp(node, "margin", vertical ? "2px 4px" : "4px 0");
        var css = vertical
            ? $"width:1px;align-self:stretch;background:var(--workspace-divider);margin:{margin};flex-shrink:0;"
            : $"height:1px;width:100%;background:var(--workspace-divider);margin:{margin};flex-shrink:0;";
        return new Div { Style = css };
    }

    private static Div BuildSpacer(PluginUiV2Node node)
    {
        var w = GetDouble(node, "width", 0);
        var h = GetDouble(node, "height", 0);
        var grow = node.Style?.FlexGrow ?? (TryGetDouble(node, "flexGrow", out var fg) ? fg : 1);
        var sb = new StringBuilder();
        sb.Append("flex:").Append(FmtNum(Math.Max(0, grow))).Append(" 1 0;");
        if (w > 0) sb.Append("min-width:").Append(FmtPx(w)).Append(';');
        if (h > 0) sb.Append("min-height:").Append(FmtPx(h)).Append(';');
        return new Div { Style = sb.ToString() };
    }

    private Div BuildEmptyState(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "title", scope);
        SubscribeIfBound(node, "description", scope);
        var pad = GetDouble(node, "padding", 24);
        var el = new Div
        {
            Style = $"display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;padding:{FmtPx(pad)};flex:1;width:100%;min-width:0;min-height:0;color:var(--text-muted);text-align:center;"
        };
        var iconKey = ResolveString(node, "icon", bindingScope);
        if (!string.IsNullOrEmpty(iconKey))
        {
            var boxSize = Math.Max(28, GetDouble(node, "iconBoxSize", 48));
            var iconSize = (float)Math.Max(14, GetDouble(node, "iconSize", 22));
            var iconBox = new Div { Style = $"width:{FmtPx(boxSize)};height:{FmtPx(boxSize)};border-radius:12px;background:var(--surface-muted);display:flex;align-items:center;justify-content:center;flex-shrink:0;" };
            iconBox.Children.Add(FluentIcon.Create(MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve(iconKey), iconSize, ResolveToneHex(GetString(node, "tone", "accent"))));
            el.Children.Add(iconBox);
        }
        el.Children.Add(new Span(ResolveString(node, "title", bindingScope) ?? "") { Style = "font-size:14px;font-weight:600;color:var(--text-primary);line-height:1.35;" });
        var desc = ResolveString(node, "description", bindingScope) ?? "";
        if (desc.Length > 0)
        {
            var maxW = Math.Max(180, GetDouble(node, "maxDescriptionWidth", 340));
            el.Children.Add(new Span(desc) { Style = $"font-size:12px;color:var(--text-muted);line-height:1.45;max-width:{FmtPx(maxW)};white-space:normal;" });
        }
        if (node.Children is { Length: > 0 })
        {
            var actions = new Div { Style = "display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;justify-content:center;gap:8px;margin-top:6px;" };
            foreach (var c in node.Children)
                actions.Children.Add(RenderNode(c, scope, bindingScope, null));
            el.Children.Add(actions);
        }
        return el;
    }

    private Div BuildDropZone(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var acceptExts = GetStringArray(node, "acceptExtensions")
            .Select(e => e.StartsWith('.') ? e.ToLowerInvariant() : "." + e.ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allowMultiple = GetBool(node, "allowMultiple", true);
        var allowDirs = GetBool(node, "allowDirectories", true);
        var dropKey = StableNodeKey(node, "drop", bindingScope);
        var isDragging = string.Equals(_dropHoverNodeKey, dropKey, StringComparison.Ordinal);

        var radius = Math.Clamp(node.Style?.CornerRadius ?? GetDouble(node, "cornerRadius", 10), 0, 999);
        var borderWidth = node.Style?.BorderWidth ?? 1.5;
        var padCss = ResolvePaddingCss(node, "16px");
        var borderColor = isDragging ? "var(--accent)" : "var(--workspace-divider)";
        var bgColor = isDragging ? "var(--interaction-selected)" : "var(--surface-muted)";

        var zone = new Div
        {
            Style = $"border:{FmtPx(borderWidth)} dashed {borderColor};border-radius:{FmtPx(radius)};background:{bgColor};display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;color:var(--text-muted);font-size:12px;min-width:0;overflow:hidden;{padCss}"
        };

        List<string> FilterPaths(IReadOnlyList<string> paths)
        {
            var accepted = new List<string>();
            foreach (var local in paths)
            {
                if (string.IsNullOrWhiteSpace(local)) continue;
                var isDir = Directory.Exists(local);
                if (isDir && !allowDirs) continue;
                if (!isDir && acceptExts.Count > 0 && !acceptExts.Contains(Path.GetExtension(local))) continue;
                accepted.Add(local);
                if (!allowMultiple) break;
            }
            return accepted;
        }

        void HandleDragOver(global::AwAUI.UI.DragEvent e)
        {
            var paths = FileDragService.ExtractPaths(e.Data);
            var ok = paths.Count == 0 ? e.Data.Files.Count > 0 : FilterPaths(paths).Count > 0;
            e.Effect = ok ? DragDropEffects.Copy : DragDropEffects.None;
            if (!ok) return;
            e.StopPropagation();
            e.PreventDefault();
            if (!string.Equals(_dropHoverNodeKey, dropKey, StringComparison.Ordinal))
            {
                _dropHoverNodeKey = dropKey;
                TriggerRebuildImmediate();
            }
        }

        zone.OnDragEnter = HandleDragOver;
        zone.OnDragOver = HandleDragOver;
        zone.OnDragLeave = _ =>
        {
            if (string.Equals(_dropHoverNodeKey, dropKey, StringComparison.Ordinal))
            {
                _dropHoverNodeKey = null;
                TriggerRebuildImmediate();
            }
        };
        zone.OnDrop = e =>
        {
            var wasHover = string.Equals(_dropHoverNodeKey, dropKey, StringComparison.Ordinal);
            _dropHoverNodeKey = null;
            var accepted = FilterPaths(FileDragService.ExtractPaths(e.Data));
            if (accepted.Count == 0)
            {
                if (wasHover) TriggerRebuildImmediate();
                return;
            }
            e.StopPropagation();
            e.PreventDefault();
            _onDropPaths?.Invoke(accepted.ToArray());

            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartArray();
                foreach (var p in accepted)
                {
                    var isDir = Directory.Exists(p);
                    long size = 0;
                    if (!isDir) { try { size = new FileInfo(p).Length; } catch { } }
                    w.WriteStartObject();
                    w.WriteString("path", p);
                    w.WriteString("name", Path.GetFileName(p));
                    w.WriteBoolean("isDirectory", isDir);
                    w.WriteNumber("size", size);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            using var doc = JsonDocument.Parse(ms.ToArray());
            var filesEl = doc.RootElement.Clone();
            var extra = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["files"] = filesEl };
            FireEvent(node, "drop", filesEl, extra, bindingScope);
            TriggerRebuildImmediate();
        };

        if (node.Children is { Length: > 0 })
        {
            foreach (var c in node.Children)
                zone.Children.Add(RenderNode(c, scope, bindingScope, null));
        }
        else
        {
            zone.Children.Add(new Span(GetString(node, "placeholder", GetString(node, "label", "拖入文件或文件夹到这里"))));
        }
        return zone;
    }

    private Div WrapOptionalContainer(
        Div inner,
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var style = node.Style;
        var hasPad = style?.Padding != null || (node.Props != null && node.Props.ContainsKey("padding"));
        var bg = style?.Background ?? GetString(node, "background", "");
        var borderColor = style?.BorderColor ?? GetString(node, "borderColor", "");
        var borderWidth = style?.BorderWidth ?? (TryGetDouble(node, "borderWidth", out var bw) ? bw : 0);
        var radius = style?.CornerRadius ?? GetDouble(node, "cornerRadius", 0);
        var shadow = style?.Shadow;
        var innerAlreadyPadded = (inner.Style.Text ?? string.Empty).Contains("padding:", StringComparison.OrdinalIgnoreCase);
        if ((!hasPad || innerAlreadyPadded) && string.IsNullOrEmpty(bg) && string.IsNullOrEmpty(borderColor) && borderWidth <= 0 && radius <= 0 && string.IsNullOrEmpty(shadow))
            return inner;

        var clip = style?.ClipToBounds ?? (radius > 0 && string.IsNullOrEmpty(shadow));
        var sb = new StringBuilder();
        sb.Append("display:flex;flex-direction:column;min-width:0;");
        if (!innerAlreadyPadded)
            sb.Append(ResolvePaddingCss(node, null));
        if (radius > 0) sb.Append("border-radius:").Append(FmtPx(Math.Clamp(radius, 0, 999))).Append(';');
        if (clip) sb.Append("overflow:hidden;");
        if (!string.IsNullOrEmpty(bg)) sb.Append("background:").Append(ResolveColorCss(bg)).Append(';');
        if (borderWidth > 0) sb.Append("border:").Append(FmtPx(Math.Clamp(borderWidth, 0, 24))).Append(" solid ").Append(string.IsNullOrEmpty(borderColor) ? "var(--workspace-divider)" : ResolveColorCss(borderColor)).Append(';');
        if (!string.IsNullOrEmpty(shadow))
        {
            var shCss = shadow.ToLowerInvariant() switch
            {
                "none" => "none",
                "sm" => "var(--shadow-control)",
                "surface" => "var(--shadow-settings)",
                "card" => "var(--shadow-card)",
                _ => ""
            };
            if (shCss.Length > 0) sb.Append("box-shadow:").Append(shCss).Append(';');
        }
        inner.Style = AppendStyle(inner.Style, "flex:1;min-height:0;");
        var wrapper = new Div { Style = sb.ToString() };
        wrapper.Children.Add(inner);
        return wrapper;
    }
}
