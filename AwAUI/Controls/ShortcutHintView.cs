using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using global::AwAUI.UI;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.AwAUI.Controls;

internal sealed record ShortcutHintItem(string Id, string DisplayLabel, string KeysDisplay, bool IsEditable);

internal sealed record ShortcutHintGroup(string Key, string Title, IReadOnlyList<ShortcutHintItem> Items);

internal static class ShortcutHintView
{
    internal const string OverlayElementName = "ShortcutHint";

    internal static double ComputeCardWidth(double viewportWidth)
    {
        var safeWidth = double.IsFinite(viewportWidth) && viewportWidth > 0 ? viewportWidth : 1280d;
        return Math.Min(960d, Math.Max(200d, safeWidth - 40d));
    }

    internal static double ComputeMaxHeight(double viewportHeight)
    {
        var safeHeight = double.IsFinite(viewportHeight) && viewportHeight > 0 ? viewportHeight : 800d;
        return Math.Max(100d, safeHeight - 48d);
    }

    internal static int ComputeColumns(double cardWidth)
        => cardWidth >= 860d ? 3 : cardWidth >= 580d ? 2 : 1;

    internal static IReadOnlyList<ShortcutHintGroup> CollectGroups(
        IShortcutService shortcuts,
        ShortcutScope activeScope,
        Func<ShortcutDefinition, bool>? definitionFilter = null)
    {
        if (activeScope == 0)
            return [];

        var groups = new List<ShortcutHintGroup>();
        var byGroupKey = new Dictionary<string, List<ShortcutHintItem>>(StringComparer.Ordinal);
        var groupOrder = new List<string>();

        foreach (var definition in shortcuts.Definitions)
        {
            if ((definition.Scope & activeScope) == 0)
                continue;
            if (definitionFilter != null && !definitionFilter(definition))
                continue;

            var bindings = shortcuts.GetBindings(definition.Id);
            if (bindings.Count == 0)
                continue;

            var displayLabel = definition.Context == null
                ? definition.DisplayName
                : $"{definition.DisplayName} · {definition.DisplayContext}";
            var keysDisplay = string.Join(" / ", bindings.Select(static b => b.Display));

            if (!byGroupKey.TryGetValue(definition.Group, out var list))
            {
                list = [];
                byGroupKey[definition.Group] = list;
                groupOrder.Add(definition.Group);
            }

            list.Add(new ShortcutHintItem(definition.Id, displayLabel, keysDisplay, definition.IsEditable));
        }

        foreach (var groupKey in groupOrder)
        {
            var items = byGroupKey[groupKey];
            if (items.Count == 0)
                continue;
            groups.Add(new ShortcutHintGroup(groupKey, LocalizationText.Get(groupKey), items));
        }

        return groups;
    }

    internal static Node? Build(
        IReadOnlyList<ShortcutHintGroup> groups,
        double viewportWidth,
        double viewportHeight,
        double opacity,
        double offsetY,
        bool isHitTestVisible)
    {
        if (groups.Count == 0)
            return null;

        var cardWidth = ComputeCardWidth(viewportWidth);
        var maxHeight = ComputeMaxHeight(viewportHeight);
        var columnCount = ComputeColumns(cardWidth);

        var columns = new List<ShortcutHintGroup>[columnCount];
        for (var i = 0; i < columnCount; i++)
            columns[i] = [];

        var heights = new int[columnCount];
        foreach (var group in groups)
        {
            var targetIndex = 0;
            for (var i = 1; i < heights.Length; i++)
            {
                if (heights[i] < heights[targetIndex])
                    targetIndex = i;
            }
            columns[targetIndex].Add(group);
            heights[targetIndex] += group.Items.Count + 2;
        }

        var columnsGrid = new Div
        {
            Class = "shortcut-hint-columns",
            Style = "display:flex;flex-direction:row;align-items:flex-start;gap:24px;width:100%;"
        };

        for (var i = 0; i < columnCount; i++)
        {
            var columnNode = new Div
            {
                Class = "shortcut-hint-column",
                Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:14px;"
            };

            foreach (var group in columns[i])
                columnNode.Children.Add(BuildGroup(group));

            columnsGrid.Children.Add(columnNode);
        }

        var widthStr = cardWidth.ToString("0.##", CultureInfo.InvariantCulture);
        var maxHeightStr = maxHeight.ToString("0.##", CultureInfo.InvariantCulture);
        var opacityStr = Math.Clamp(opacity, 0d, 1d).ToString("0.###", CultureInfo.InvariantCulture);
        var offsetYStr = offsetY.ToString("0.##", CultureInfo.InvariantCulture);
        var pointerEvents = isHitTestVisible ? "auto" : "none";

        var card = new Div
        {
            Class = "shortcut-hint",
            Style =
                $"width:{widthStr}px;max-height:{maxHeightStr}px;padding:16px;margin:12px;" +
                "border-radius:var(--radius-lg);background:var(--popup-glass-bg-readable);" +
                "backdrop-filter:blur(var(--popup-glass-blur));border:1px solid var(--popup-glass-rim);" +
                "box-shadow:var(--shadow-popup);overflow-y:auto;overflow-x:hidden;box-sizing:border-box;" +
                $"opacity:{opacityStr};transform:translateY({offsetYStr}px);pointer-events:{pointerEvents};"
        };
        card.Attributes["name"] = OverlayElementName;
        card.Children.Add(columnsGrid);

        var host = new Div
        {
            Class = "shortcut-hint-host",
            Style = "position:fixed;inset:0;z-index:240;display:flex;align-items:center;justify-content:center;pointer-events:none;"
        };
        host.Children.Add(card);
        return host;
    }

    private static Div BuildGroup(ShortcutHintGroup group)
    {
        var section = new Div
        {
            Class = "shortcut-group",
            Style = "display:flex;flex-direction:column;gap:3px;"
        };

        var title = new Div
        {
            Class = "shortcut-group-title",
            Style = "font-size:var(--font-size-caption);font-weight:600;color:var(--text-muted);line-height:var(--line-height-caption);margin-bottom:4px;"
        };
        title.Children.Add(group.Title);
        section.Children.Add(title);

        foreach (var item in group.Items)
            section.Children.Add(BuildRow(item));

        return section;
    }

    private static Div BuildRow(ShortcutHintItem item)
    {
        var row = new Div
        {
            Class = item.IsEditable ? "shortcut-row" : "shortcut-row readonly",
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;min-height:25px;"
        };

        var name = new Div
        {
            Class = "shortcut-name",
            Style = "flex:1;min-width:0;font-size:var(--font-size-label);color:var(--text-primary);line-height:var(--line-height-label);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
        };
        name.Attributes["title"] = item.DisplayLabel;
        name.Children.Add(item.DisplayLabel);

        var keys = new Div
        {
            Class = "shortcut-keys",
            Style = "flex-shrink:0;font-family:var(--font-shortcut);font-size:var(--font-size-body);font-weight:400;color:var(--text-primary);line-height:var(--line-height-body);white-space:nowrap;"
        };
        keys.Children.Add(item.KeysDisplay);

        row.Children.Add(name);
        row.Children.Add(keys);
        return row;
    }
}
