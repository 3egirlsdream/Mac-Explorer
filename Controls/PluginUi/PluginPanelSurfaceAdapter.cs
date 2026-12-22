using System.Text.Json;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Translates legacy dual-pane <see cref="PluginPanelSchema"/> definitions into unified A2UI v2 surfaces
/// using `split_pane` + `repeat` custom card templates + adaptive thumbnails + scroll `load_more`.
/// </summary>
public static class PluginPanelSurfaceAdapter
{
    public const string LeftSearchActionPrefix = "__panel_search:left:";
    public const string RightSearchActionPrefix = "__panel_search:right:";
    public const string LoadMoreActionPrefix = "__panel_load_more:";
    public const string CardActionPrefix = "__panel_action:";

    public static PluginSurfaceV2Schema BuildSurface(PluginPanelSchema schema, string fallbackTitle)
    {
        var data = BuildDataModel(schema);
        var panes = new List<PluginUiV2Node>();
        if (schema.LeftPane != null) panes.Add(BuildPaneNode("left", schema.LeftPane));
        if (schema.RightPane != null) panes.Add(BuildPaneNode("right", schema.RightPane));

        PluginUiV2Node bodyNode;
        if (panes.Count == 2)
        {
            bodyNode = new PluginUiV2Node
            {
                Id = "__panel_split",
                Type = "split_pane",
                Props = Props(("orientation", "horizontal"), ("variant", "workspace"), ("sizes", SerializeStringArray(["1.25*", "1*"])), ("minSizes", SerializeDoubleArray([320, 240]))),
                Children = panes.ToArray()
            };
        }
        else if (panes.Count == 1)
        {
            bodyNode = panes[0];
        }
        else
        {
            bodyNode = new PluginUiV2Node { Type = "empty_state", Props = Props(("title", ""), ("description", "")) };
        }

        var footerNode = new PluginUiV2Node
        {
            Type = "column",
            Props = Props(("spacing", 4)),
            Style = new PluginUiStyle { Margin = "0,8,0,0" },
            Visible = new PluginUiV2Binding
            {
                Any =
                [
                    new PluginUiV2Binding { Path = "__panel_busy" },
                    new PluginUiV2Binding { Path = "__panel_status", NotEmpty = true },
                    new PluginUiV2Binding { Path = "__panel_hint", NotEmpty = true }
                ]
            },
            Children =
            [
                new PluginUiV2Node
                {
                    Type = "progress",
                    Props = Props(("variant", "bar"), ("indeterminate", true), ("height", 3)),
                    Visible = new PluginUiV2Binding { Path = "__panel_busy" }
                },
                new PluginUiV2Node
                {
                    Type = "text",
                    Props = Props(("variant", "muted"), ("wrap", true)),
                    Bindings = new() { ["text"] = new PluginUiV2Binding { Path = "__panel_status" } },
                    Visible = new PluginUiV2Binding { Path = "__panel_status", NotEmpty = true }
                },
                new PluginUiV2Node
                {
                    Type = "text",
                    Props = Props(("variant", "caption"), ("wrap", true)),
                    Style = new PluginUiStyle { Opacity = 0.72 },
                    Bindings = new() { ["text"] = new PluginUiV2Binding { Path = "__panel_hint" } },
                    Visible = new PluginUiV2Binding { Path = "__panel_hint", NotEmpty = true }
                }
            ]
        };

        return new PluginSurfaceV2Schema
        {
            SurfaceId = "legacy-panel",
            Title = string.IsNullOrWhiteSpace(schema.Title) ? fallbackTitle : schema.Title,
            Subtitle = schema.Subtitle,
            Width = Math.Clamp(schema.Width > 0 ? schema.Width : 900, 520, 1280),
            Height = Math.Clamp(schema.Height > 0 ? schema.Height : 620, 420, 900),
            MinWidth = 520,
            MinHeight = 420,
            Resizable = true,
            ShowTitleBarDivider = true,
            ContentPadding = "16,12,16,14",
            HeaderActions = schema.HeaderActions ?? [],
            DataModel = data,
            Root = new PluginUiV2Node
            {
                Type = "grid",
                Props = Props(("rows", "*,Auto")),
                Children =
                [
                    bodyNode with { Style = new PluginUiStyle { GridRow = 0 } },
                    footerNode with { Style = new PluginUiStyle { GridRow = 1, Margin = "0,8,0,0" } }
                ]
            }
        };
    }

    public static Dictionary<string, JsonElement> BuildDataModel(PluginPanelSchema schema, bool busy = false)
    {
        var dm = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["__panel_busy"] = JsonSerializer.SerializeToElement(busy, PluginJsonContext.Default.Boolean),
            ["__panel_status"] = JsonSerializer.SerializeToElement(schema.StatusText ?? "", PluginJsonContext.Default.String),
            ["__panel_hint"] = JsonSerializer.SerializeToElement(schema.FooterHint ?? "", PluginJsonContext.Default.String)
        };
        PopulatePaneData(dm, "left", schema.LeftPane);
        PopulatePaneData(dm, "right", schema.RightPane);
        return dm;
    }

    private static void PopulatePaneData(Dictionary<string, JsonElement> dm, string side, PluginPanelPane? pane)
    {
        if (pane == null)
        {
            dm[$"__panel_{side}_items"] = EmptyArray();
            dm[$"__panel_{side}_title"] = JsonSerializer.SerializeToElement("", PluginJsonContext.Default.String);
            dm[$"__panel_{side}_query"] = JsonSerializer.SerializeToElement("", PluginJsonContext.Default.String);
            dm[$"__panel_{side}_hasFooter"] = JsonSerializer.SerializeToElement(false, PluginJsonContext.Default.Boolean);
            return;
        }
        dm[$"__panel_{side}_title"] = JsonSerializer.SerializeToElement(pane.Title ?? "", PluginJsonContext.Default.String);
        dm[$"__panel_{side}_query"] = JsonSerializer.SerializeToElement(pane.SearchQuery ?? "", PluginJsonContext.Default.String);
        dm[$"__panel_{side}_empty"] = JsonSerializer.SerializeToElement(pane.EmptyText ?? "", PluginJsonContext.Default.String);
        dm[$"__panel_{side}_hasFooter"] = JsonSerializer.SerializeToElement(pane.FooterAction != null, PluginJsonContext.Default.Boolean);
        dm[$"__panel_{side}_footerLabel"] = JsonSerializer.SerializeToElement(
            string.IsNullOrWhiteSpace(pane.FooterAction?.Label) ? LocalizationText.Get("继续滚动自动加载更多…") : pane.FooterAction.Label,
            PluginJsonContext.Default.String);
        dm[$"__panel_{side}_footerActionId"] = JsonSerializer.SerializeToElement(pane.FooterAction?.Id ?? "", PluginJsonContext.Default.String);
        dm[$"__panel_{side}_items"] = SerializeCards(pane.Items ?? []);
    }

    private static PluginUiV2Node BuildPaneNode(string side, PluginPanelPane pane)
    {
        var children = new List<PluginUiV2Node>
        {
            new PluginUiV2Node
            {
                Type = "text",
                Props = Props(("variant", "section")),
                Style = new PluginUiStyle { Margin = "4,0,0,0", GridRow = 0 },
                Bindings = new() { ["text"] = new PluginUiV2Binding { Path = $"__panel_{side}_title" } }
            }
        };

        if (!string.IsNullOrWhiteSpace(pane.SearchActionId))
        {
            var searchEventId = (side == "left" ? LeftSearchActionPrefix : RightSearchActionPrefix) + pane.SearchActionId;
            children.Add(new PluginUiV2Node
            {
                Type = "flex",
                Props = Props(("direction", "row"), ("gap", 8), ("alignItems", "center")),
                Style = new PluginUiStyle { GridRow = 1 },
                Children =
                [
                    new PluginUiV2Node
                    {
                        Id = $"__panel_{side}_search_input",
                        Type = "text_input",
                        Props = Props(("placeholder", pane.SearchPlaceholder ?? LocalizationText.Get("搜索…")), ("debounceMs", 0)),
                        Style = new PluginUiStyle { FlexGrow = 1 },
                        Bindings = new() { ["value"] = new PluginUiV2Binding { Path = $"__panel_{side}_query" } },
                        On = new() { ["submit"] = searchEventId }
                    },
                    new PluginUiV2Node
                    {
                        Type = "button",
                        Props = Props(("label", LocalizationText.Get("搜索")), ("style", "secondary"), ("compact", true)),
                        On = new() { ["click"] = searchEventId }
                    }
                ]
            });
        }

        var cardTemplate = new PluginUiV2Node
        {
            Type = "box",
            Style = new PluginUiStyle { Padding = "10,9", BorderColor = "WorkspaceDividerBrush", BorderWidth = 0 },
            Children =
            [
                new PluginUiV2Node
                {
                    Type = "flex",
                    Props = Props(("direction", "row"), ("gap", 10), ("alignItems", "center")),
                    Children =
                    [
                        new PluginUiV2Node
                        {
                            Type = "image",
                            Props = Props(("fit", "cover"), ("cornerRadius", 8), ("adaptiveThumbnail", true)),
                            Style = new PluginUiStyle { Width = 44, Height = 44, ClipToBounds = true },
                            Bindings = new() { ["path"] = new PluginUiV2Binding { Path = "$item.imagePath" } },
                            Visible = new PluginUiV2Binding { Path = "$item.imagePath", NotEmpty = true }
                        },
                        new PluginUiV2Node
                        {
                            Type = "column",
                            Props = Props(("spacing", 2)),
                            Style = new PluginUiStyle { FlexGrow = 1, VerticalAlignment = "center" },
                            Children =
                            [
                                new PluginUiV2Node
                                {
                                    Type = "flex",
                                    Props = Props(("direction", "row"), ("gap", 6), ("alignItems", "center")),
                                    Children =
                                    [
                                        new PluginUiV2Node
                                        {
                                            Type = "text",
                                            Style = new PluginUiStyle { FontWeight = "medium", FlexGrow = 1 },
                                            Bindings = new() { ["text"] = new PluginUiV2Binding { Path = "$item.title" } }
                                        },
                                        new PluginUiV2Node
                                        {
                                            Type = "badge",
                                            Props = Props(("variant", "pill"), ("tone", "neutral")),
                                            Bindings = new() { ["text"] = new PluginUiV2Binding { Path = "$item.badge" } },
                                            Visible = new PluginUiV2Binding { Path = "$item.badge", NotEmpty = true }
                                        }
                                    ]
                                },
                                new PluginUiV2Node
                                {
                                    Type = "text",
                                    Props = Props(("variant", "muted"), ("wrap", true), ("maxLines", 2)),
                                    Bindings = new() { ["text"] = new PluginUiV2Binding { Path = "$item.subtitle" } },
                                    Visible = new PluginUiV2Binding { Path = "$item.subtitle", NotEmpty = true }
                                }
                            ]
                        },
                        new PluginUiV2Node
                        {
                            Type = "row",
                            Props = Props(("spacing", 6)),
                            Style = new PluginUiStyle { VerticalAlignment = "center" },
                            Children =
                            [
                                new PluginUiV2Node
                                {
                                    Type = "button",
                                    Props = Props(("style", "secondary"), ("compact", true)),
                                    Bindings = new() { ["label"] = new PluginUiV2Binding { Path = "$item.secondaryLabel" } },
                                    Visible = new PluginUiV2Binding { Path = "$item.hasSecondary" },
                                    Enabled = new PluginUiV2Binding { Path = "$item.secondaryEnabled" },
                                    On = new() { ["click"] = CardActionPrefix + "secondary" }
                                },
                                new PluginUiV2Node
                                {
                                    Type = "button",
                                    Props = Props(("style", "primary"), ("compact", true)),
                                    Bindings = new() { ["label"] = new PluginUiV2Binding { Path = "$item.primaryLabel" } },
                                    Visible = new PluginUiV2Binding { Path = "$item.hasPrimary" },
                                    Enabled = new PluginUiV2Binding { Path = "$item.primaryEnabled" },
                                    On = new() { ["click"] = CardActionPrefix + "primary" }
                                }
                            ]
                        }
                    ]
                }
            ]
        };

        var repeatNode = new PluginUiV2Node
        {
            Type = "repeat",
            Props = Props(("layout", "column"), ("spacing", 2), ("keyField", "id"), ("emptyText", pane.EmptyText ?? "")),
            Bindings = new() { ["items"] = new PluginUiV2Binding { Path = $"__panel_{side}_items" } },
            Template = cardTemplate
        };

        var scrollChildren = new List<PluginUiV2Node> { repeatNode };
        var scrollNode = new PluginUiV2Node
        {
            Id = $"__panel_{side}_scroll",
            Type = "scroll",
            On = pane.FooterAction != null
                ? new() { ["load_more"] = LoadMoreActionPrefix + side }
                : null,
            Children =
            [
                new PluginUiV2Node
                {
                    Type = "column",
                    Props = Props(("spacing", 4)),
                    Style = new PluginUiStyle { Margin = "4,2,8,4" },
                    Children =
                    [
                        ..scrollChildren,
                        new PluginUiV2Node
                        {
                            Type = "button",
                            Props = Props(("style", "ghost"), ("compact", true)),
                            Style = new PluginUiStyle { HorizontalAlignment = "center", Margin = "0,4,0,2" },
                            Bindings = new() { ["label"] = new PluginUiV2Binding { Path = $"__panel_{side}_footerLabel" } },
                            Visible = new PluginUiV2Binding { Path = $"__panel_{side}_hasFooter" },
                            On = new() { ["click"] = LoadMoreActionPrefix + side }
                        }
                    ]
                }
            ]
        };

        children.Add(new PluginUiV2Node
        {
            Type = "card",
            Props = Props(("padding", "4,4,2,4")),
            Style = new PluginUiStyle { GridRow = string.IsNullOrWhiteSpace(pane.SearchActionId) ? 1 : 2, Margin = "0,0,0,4" },
            Children = [scrollNode]
        });

        return new PluginUiV2Node
        {
            Type = "grid",
            Props = Props(("rows", string.IsNullOrWhiteSpace(pane.SearchActionId) ? "Auto,*" : "Auto,Auto,*"), ("rowSpacing", 8)),
            Style = new PluginUiStyle { Padding = "0,0,4,0" },
            Children = children.ToArray()
        };
    }

    private static JsonElement SerializeCards(PluginPanelCard[] cards)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var c in cards)
            {
                w.WriteStartObject();
                w.WriteString("id", c.Id);
                w.WriteString("title", c.Title);
                w.WriteString("subtitle", c.Subtitle ?? "");
                w.WriteString("badge", c.Badge ?? "");
                w.WriteString("imagePath", c.ImagePath ?? "");
                w.WriteBoolean("hasPrimary", c.PrimaryAction != null);
                w.WriteString("primaryLabel", c.PrimaryAction?.Label ?? "");
                w.WriteBoolean("primaryEnabled", c.PrimaryAction?.Enabled ?? false);
                w.WriteBoolean("hasSecondary", c.SecondaryAction != null);
                w.WriteString("secondaryLabel", c.SecondaryAction?.Label ?? "");
                w.WriteBoolean("secondaryEnabled", c.SecondaryAction?.Enabled ?? false);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private static JsonElement EmptyArray()
    {
        using var doc = JsonDocument.Parse("[]");
        return doc.RootElement.Clone();
    }

    private static JsonElement SerializeStringArray(string[] arr)
        => JsonSerializer.SerializeToElement(arr, PluginJsonContext.Default.StringArray);

    private static JsonElement SerializeDoubleArray(double[] arr)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var d in arr) w.WriteNumberValue(d);
            w.WriteEndArray();
        }
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private static Dictionary<string, JsonElement> Props(params (string Key, object Value)[] pairs)
    {
        var dict = new Dictionary<string, JsonElement>(pairs.Length, StringComparer.Ordinal);
        foreach (var (k, v) in pairs)
        {
            dict[k] = v switch
            {
                string s => JsonSerializer.SerializeToElement(s, PluginJsonContext.Default.String),
                bool b => JsonSerializer.SerializeToElement(b, PluginJsonContext.Default.Boolean),
                int i => JsonSerializer.SerializeToElement(i, PluginJsonContext.Default.Int32),
                double d => JsonSerializer.SerializeToElement(d, PluginJsonContext.Default.Double),
                JsonElement je => je,
                _ => JsonSerializer.SerializeToElement(v.ToString() ?? "", PluginJsonContext.Default.String)
            };
        }
        return dict;
    }
}
