using System.Text.Json;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Translates legacy read-only <see cref="PluginResultViewSchema"/> dialogs into unified A2UI v2 surfaces.
/// Honors the repo convention: no redundant bottom "Close" button (title bar close &amp; Escape suffice).
/// </summary>
public static class PluginResultSurfaceAdapter
{
    public static PluginSurfaceV2Schema BuildSurface(PluginResultViewSchema schema)
    {
        var bodyChildren = new List<PluginUiV2Node>();
        if (!string.IsNullOrWhiteSpace(schema.Summary))
        {
            bodyChildren.Add(new PluginUiV2Node
            {
                Type = "text",
                Props = Props(("text", schema.Summary), ("wrap", true)),
                Style = new PluginUiStyle { Margin = "2,0,2,2" }
            });
        }

        if (schema.Items is { Length: > 0 })
        {
            var rows = new List<PluginUiV2Node>();
            for (int i = 0; i < schema.Items.Length; i++)
            {
                var item = schema.Items[i];
                var rowChildren = new List<PluginUiV2Node>
                {
                    new PluginUiV2Node
                    {
                        Type = "text",
                        Props = Props(("text", item.Label), ("variant", "muted")),
                        Style = new PluginUiStyle { VerticalAlignment = "center" }
                    },
                    new PluginUiV2Node
                    {
                        Type = "text",
                        Props = Props(("text", item.Value), ("selectable", true), ("wrap", true), ("textAlign", "right")),
                        Style = new PluginUiStyle { FlexGrow = 1, VerticalAlignment = "center" }
                    }
                };
                if (item.Copyable && !string.IsNullOrEmpty(item.Value))
                {
                    rowChildren.Add(new PluginUiV2Node
                    {
                        Type = "button",
                        Props = Props(("label", LocalizationText.Get("复制")), ("style", "ghost"), ("compact", true), ("copyText", item.Value))
                    });
                }

                rows.Add(new PluginUiV2Node
                {
                    Type = "flex",
                    Props = Props(("direction", "row"), ("gap", 10), ("alignItems", "center")),
                    Style = new PluginUiStyle { Padding = "12,9" },
                    Children = rowChildren.ToArray()
                });
                if (i < schema.Items.Length - 1)
                    rows.Add(new PluginUiV2Node { Type = "divider", Props = Props(("margin", "12,0")) });
            }
            bodyChildren.Add(new PluginUiV2Node
            {
                Type = "card",
                Props = Props(("padding", "0"), ("spacing", 0)),
                Children = rows.ToArray()
            });
        }

        var footerButtons = new List<PluginUiV2Node>();
        if (!string.IsNullOrWhiteSpace(schema.CopyAllText))
        {
            footerButtons.Add(new PluginUiV2Node
            {
                Type = "button",
                Props = Props(("label", LocalizationText.Get("复制全部")), ("style", "secondary"), ("compact", true), ("copyText", schema.CopyAllText))
            });
        }
        if (!string.IsNullOrWhiteSpace(schema.OpenUrl) &&
            Uri.TryCreate(schema.OpenUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https")
        {
            footerButtons.Add(new PluginUiV2Node
            {
                Type = "button",
                Props = Props(
                    ("label", string.IsNullOrWhiteSpace(schema.OpenUrlLabel) ? LocalizationText.Get("在浏览器中打开") : schema.OpenUrlLabel),
                    ("style", "primary"),
                    ("compact", true),
                    ("openUrl", uri.ToString()))
            });
        }

        var gridChildren = new List<PluginUiV2Node>
        {
            new PluginUiV2Node
            {
                Type = "scroll",
                Style = new PluginUiStyle { GridRow = 0, MaxHeight = 512 },
                Children =
                [
                    new PluginUiV2Node
                    {
                        Type = "column",
                        Props = Props(("spacing", 10)),
                        Style = new PluginUiStyle { Margin = "2" },
                        Children = bodyChildren.ToArray()
                    }
                ]
            }
        };

        if (footerButtons.Count > 0)
        {
            gridChildren.Add(new PluginUiV2Node
            {
                Type = "flex",
                Props = Props(("direction", "row"), ("justify", "end"), ("gap", 8)),
                Style = new PluginUiStyle { GridRow = 1, Margin = "0,12,0,0" },
                Children = footerButtons.ToArray()
            });
        }

        return new PluginSurfaceV2Schema
        {
            SurfaceId = "result",
            Title = string.IsNullOrWhiteSpace(schema.Title) ? LocalizationText.Get("处理结果") : schema.Title,
            Width = 480,
            MinWidth = 380,
            MaxWidth = 640,
            MaxHeight = 640,
            SizeToContent = "height",
            Resizable = false,
            ShowTitleBarDivider = true,
            ContentPadding = "16,12,16,16",
            Root = new PluginUiV2Node
            {
                Type = "grid",
                Props = Props(("rows", footerButtons.Count > 0 ? "*,Auto" : "*")),
                Children = gridChildren.ToArray()
            }
        };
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
                _ => JsonSerializer.SerializeToElement(v.ToString() ?? "", PluginJsonContext.Default.String)
            };
        }
        return dict;
    }
}
