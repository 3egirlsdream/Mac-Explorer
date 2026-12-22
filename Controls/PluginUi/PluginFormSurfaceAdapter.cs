using System.Globalization;
using System.Text.Json;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Translates legacy <see cref="PluginFormSchema"/> definitions into unified A2UI v2 surfaces
/// while preserving all behaviors (required validation, password masking, aspectRatioGroup,
/// compact macOS settings sections, and submit/cancel footer actions).
/// </summary>
public static class PluginFormSurfaceAdapter
{
    public const string SubmitActionId = "__form_submit";
    public const string CancelActionId = "__form_cancel";
    public const string ErrorKey = "__form_error";

    public static PluginSurfaceV2Schema BuildSurface(PluginFormSchema schema, out IReadOnlyList<PluginFormField> flatFields)
    {
        var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [ErrorKey] = JsonSerializer.SerializeToElement("", PluginJsonContext.Default.String)
        };
        var collectedFields = new List<PluginFormField>();

        var sections = schema.Sections is { Length: > 0 }
            ? schema.Sections
            : [new PluginFormSection { Fields = schema.Fields ?? [] }];

        var sectionNodes = new List<PluginUiV2Node>();
        if (!string.IsNullOrWhiteSpace(schema.Subtitle))
        {
            sectionNodes.Add(new PluginUiV2Node
            {
                Type = "text",
                Props = Props(("text", schema.Subtitle), ("variant", "muted"), ("wrap", true)),
                Style = new PluginUiStyle { Margin = "2,0,2,2" }
            });
        }

        foreach (var section in sections)
        {
            if (section.Fields is not { Length: > 0 }) continue;
            var groupChildren = new List<PluginUiV2Node>();
            if (!string.IsNullOrWhiteSpace(section.Title))
            {
                groupChildren.Add(new PluginUiV2Node
                {
                    Type = "text",
                    Props = Props(("text", section.Title), ("variant", "section")),
                    Style = new PluginUiStyle { Margin = "4,2,0,2" }
                });
            }

            var rowNodes = new List<PluginUiV2Node>();
            for (int i = 0; i < section.Fields.Length; i++)
            {
                var field = section.Fields[i];
                if (!string.IsNullOrEmpty(field.Id))
                {
                    collectedFields.Add(field);
                    data[field.Id] = ResolveInitialValue(field, schema.InitialValues);
                }

                rowNodes.Add(BuildFieldNode(field));
                if (i < section.Fields.Length - 1)
                {
                    rowNodes.Add(new PluginUiV2Node { Type = "divider", Props = Props(("margin", "12,0")) });
                }
            }

            groupChildren.Add(new PluginUiV2Node
            {
                Type = "card",
                Props = Props(("padding", "0"), ("spacing", 0)),
                Children = rowNodes.ToArray()
            });

            if (!string.IsNullOrWhiteSpace(section.Description))
            {
                groupChildren.Add(new PluginUiV2Node
                {
                    Type = "text",
                    Props = Props(("text", section.Description), ("variant", "muted"), ("wrap", true)),
                    Style = new PluginUiStyle { Margin = "4,2,4,0" }
                });
            }

            sectionNodes.Add(new PluginUiV2Node
            {
                Type = "column",
                Props = Props(("spacing", 4)),
                Children = groupChildren.ToArray()
            });
        }

        var errorNode = new PluginUiV2Node
        {
            Type = "text",
            Props = Props(("wrap", true), ("tone", "danger")),
            Style = new PluginUiStyle { Margin = "4,4,4,0" },
            Bindings = new() { ["text"] = new PluginUiV2Binding { Path = ErrorKey } },
            Visible = new PluginUiV2Binding { Path = ErrorKey, NotEmpty = true }
        };

        var footerNode = new PluginUiV2Node
        {
            Type = "flex",
            Props = Props(("direction", "row"), ("justify", "end"), ("gap", 8)),
            Style = new PluginUiStyle { Margin = "0,12,0,0" },
            Children =
            [
                new PluginUiV2Node
                {
                    Id = "__form_btn_cancel",
                    Type = "button",
                    Props = Props(("label", string.IsNullOrWhiteSpace(schema.CancelLabel) ? LocalizationText.Get("取消") : schema.CancelLabel), ("style", "secondary"), ("compact", true)),
                    On = new() { ["click"] = CancelActionId }
                },
                new PluginUiV2Node
                {
                    Id = "__form_btn_submit",
                    Type = "button",
                    Props = Props(("label", string.IsNullOrWhiteSpace(schema.SubmitLabel) ? LocalizationText.Get("确定") : schema.SubmitLabel), ("style", "primary"), ("compact", true)),
                    On = new() { ["click"] = SubmitActionId }
                }
            ]
        };

        var root = new PluginUiV2Node
        {
            Type = "grid",
            Props = Props(("rows", "*,Auto,Auto")),
            Children =
            [
                new PluginUiV2Node
                {
                    Type = "scroll",
                    Style = new PluginUiStyle { GridRow = 0, MaxHeight = 532 },
                    Children =
                    [
                        new PluginUiV2Node
                        {
                            Type = "column",
                            Props = Props(("spacing", 10)),
                            Style = new PluginUiStyle { Margin = "2" },
                            Children = sectionNodes.ToArray()
                        }
                    ]
                },
                errorNode with { Style = new PluginUiStyle { GridRow = 1, Margin = "4,6,4,0" } },
                footerNode with { Style = new PluginUiStyle { GridRow = 2, Margin = "0,12,0,0" } }
            ]
        };

        flatFields = collectedFields;
        return new PluginSurfaceV2Schema
        {
            SurfaceId = "form",
            Title = string.IsNullOrWhiteSpace(schema.Title) ? LocalizationText.Get("插件配置") : schema.Title,
            Width = 460,
            MinWidth = 380,
            MaxWidth = 560,
            MaxHeight = 680,
            SizeToContent = "height",
            Resizable = false,
            ShowTitleBarDivider = true,
            ContentPadding = "16,12,16,16",
            DataModel = data,
            Shortcuts =
            [
                new PluginSurfaceShortcut { Key = "Escape", ActionId = CancelActionId }
            ],
            Root = root
        };
    }

    public static bool TryCollectAndValidate(
        IReadOnlyList<PluginFormField> fields,
        Dictionary<string, JsonElement> snapshot,
        out Dictionary<string, JsonElement> result,
        out string? errorMessage)
    {
        result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (string.IsNullOrEmpty(field.Id)) continue;
            var val = snapshot.TryGetValue(field.Id, out var raw) ? raw : default;
            if (field.Required)
            {
                if (val.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
                    (val.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(val.GetString())))
                {
                    errorMessage = LocalizationText.Get("请填写必填项：{0}", field.Label);
                    return false;
                }
            }
            if (val.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                result[field.Id] = val.Clone();
        }
        errorMessage = null;
        return true;
    }

    private static PluginUiV2Node BuildFieldNode(PluginFormField field)
    {
        var type = (field.Type ?? "text").ToLowerInvariant();
        if (type == "note")
        {
            return new PluginUiV2Node
            {
                Type = "text",
                Props = Props(("text", string.IsNullOrEmpty(field.Description) ? field.Label : field.Description), ("variant", "muted"), ("wrap", true)),
                Style = new PluginUiStyle { Padding = "12,10" }
            };
        }

        var labelStack = new PluginUiV2Node
        {
            Type = "column",
            Props = Props(("spacing", 2)),
            Style = new PluginUiStyle { VerticalAlignment = "center", FlexGrow = 1 },
            Children = string.IsNullOrWhiteSpace(field.Description)
                ? [new PluginUiV2Node { Type = "text", Props = Props(("text", field.Required ? field.Label + " *" : field.Label), ("wrap", true)) }]
                : [
                    new PluginUiV2Node { Type = "text", Props = Props(("text", field.Required ? field.Label + " *" : field.Label), ("wrap", true)) },
                    new PluginUiV2Node { Type = "text", Props = Props(("text", field.Description), ("variant", "muted"), ("wrap", true)) }
                ]
        };

        if (type == "multiline")
        {
            return new PluginUiV2Node
            {
                Type = "column",
                Props = Props(("spacing", 6)),
                Style = new PluginUiStyle { Padding = "12,10" },
                Children =
                [
                    labelStack,
                    new PluginUiV2Node
                    {
                        Id = field.Id,
                        Type = "text_input",
                        Props = Props(("multiline", true), ("inline", true), ("readOnly", field.ReadOnly), ("placeholder", field.Placeholder ?? ""), ("minHeight", 76), ("maxHeight", 180)),
                        Bindings = new() { ["value"] = new PluginUiV2Binding { Path = field.Id } }
                    }
                ]
            };
        }

        PluginUiV2Node editor = type switch
        {
            "password" => new PluginUiV2Node
            {
                Id = field.Id,
                Type = "text_input",
                Props = Props(("variant", "password"), ("inline", true), ("secret", true), ("readOnly", field.ReadOnly), ("placeholder", field.Placeholder ?? "")),
                Style = new PluginUiStyle { Width = 210 },
                Bindings = new() { ["value"] = new PluginUiV2Binding { Path = field.Id } }
            },
            "number" => new PluginUiV2Node
            {
                Id = field.Id,
                Type = "number_input",
                Props = BuildNumberProps(field),
                Bindings = new() { ["value"] = new PluginUiV2Binding { Path = field.Id } }
            },
            "toggle" => new PluginUiV2Node
            {
                Id = field.Id,
                Type = "toggle",
                Props = Props(("readOnly", field.ReadOnly)),
                Bindings = new() { ["value"] = new PluginUiV2Binding { Path = field.Id } }
            },
            "checkbox" => new PluginUiV2Node
            {
                Id = field.Id,
                Type = "checkbox",
                Props = Props(("readOnly", field.ReadOnly)),
                Bindings = new() { ["value"] = new PluginUiV2Binding { Path = field.Id } }
            },
            "select" => new PluginUiV2Node
            {
                Id = field.Id,
                Type = "select",
                Props = Props(("options", SerializeOptions(field.Options))),
                Style = new PluginUiStyle { Width = 180 },
                Bindings = new() { ["value"] = new PluginUiV2Binding { Path = field.Id } }
            },
            "segmented" => new PluginUiV2Node
            {
                Id = field.Id,
                Type = "segmented",
                Props = Props(("options", SerializeOptions(field.Options))),
                Bindings = new() { ["value"] = new PluginUiV2Binding { Path = field.Id } }
            },
            _ => new PluginUiV2Node
            {
                Id = field.Id,
                Type = "text_input",
                Props = Props(("inline", true), ("secret", field.Secret), ("readOnly", field.ReadOnly), ("placeholder", field.Placeholder ?? "")),
                Style = new PluginUiStyle { Width = 210 },
                Bindings = new() { ["value"] = new PluginUiV2Binding { Path = field.Id } }
            }
        };

        return new PluginUiV2Node
        {
            Type = "flex",
            Props = Props(("direction", "row"), ("alignItems", "center"), ("gap", 12)),
            Style = new PluginUiStyle { Padding = "12,8", MinHeight = 42 },
            Children = [labelStack, editor]
        };
    }

    private static Dictionary<string, JsonElement> BuildNumberProps(PluginFormField field)
    {
        var d = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["min"] = JsonSerializer.SerializeToElement(field.Min ?? -1_000_000d, PluginJsonContext.Default.Double),
            ["max"] = JsonSerializer.SerializeToElement(field.Max ?? 1_000_000d, PluginJsonContext.Default.Double),
            ["step"] = JsonSerializer.SerializeToElement(field.Step ?? 1d, PluginJsonContext.Default.Double),
            ["readOnly"] = JsonSerializer.SerializeToElement(field.ReadOnly, PluginJsonContext.Default.Boolean),
            ["width"] = JsonSerializer.SerializeToElement(128d, PluginJsonContext.Default.Double)
        };
        if (!string.IsNullOrWhiteSpace(field.Suffix))
            d["suffix"] = JsonSerializer.SerializeToElement(field.Suffix, PluginJsonContext.Default.String);
        if (!string.IsNullOrWhiteSpace(field.AspectRatioGroup))
            d["aspectRatioGroup"] = JsonSerializer.SerializeToElement(field.AspectRatioGroup, PluginJsonContext.Default.String);
        return d;
    }

    private static JsonElement ResolveInitialValue(PluginFormField field, Dictionary<string, JsonElement>? initialValues)
    {
        JsonElement? raw = null;
        if (initialValues != null && initialValues.TryGetValue(field.Id, out var iv)) raw = iv;
        else if (field.Default != null) raw = field.Default;

        var type = (field.Type ?? "text").ToLowerInvariant();
        if (type is "toggle" or "checkbox")
        {
            bool b = raw is { ValueKind: JsonValueKind.True } ||
                     (raw is { ValueKind: JsonValueKind.String } bs && bool.TryParse(bs.GetString(), out var pb) && pb);
            return JsonSerializer.SerializeToElement(b, PluginJsonContext.Default.Boolean);
        }
        if (type == "number")
        {
            double d = raw switch
            {
                { ValueKind: JsonValueKind.Number } n when n.TryGetDouble(out var nd) => nd,
                { ValueKind: JsonValueKind.String } s when double.TryParse(s.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sd) => sd,
                _ => field.Min ?? 0
            };
            return (field.Step ?? 1) >= 1
                ? JsonSerializer.SerializeToElement((int)Math.Round(d), PluginJsonContext.Default.Int32)
                : JsonSerializer.SerializeToElement(d, PluginJsonContext.Default.Double);
        }
        if (type is "select" or "segmented")
        {
            string str = raw is { ValueKind: JsonValueKind.String } s ? (s.GetString() ?? "") : "";
            if (string.IsNullOrEmpty(str) && field.Options is { Length: > 0 })
                str = field.Options[0].Value;
            return JsonSerializer.SerializeToElement(str, PluginJsonContext.Default.String);
        }
        return JsonSerializer.SerializeToElement(raw switch
        {
            { ValueKind: JsonValueKind.String } s => s.GetString() ?? "",
            { ValueKind: JsonValueKind.Number } n => n.ToString(),
            _ => ""
        }, PluginJsonContext.Default.String);
    }

    private static JsonElement SerializeOptions(PluginSelectOption[]? options)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var o in options ?? [])
            {
                w.WriteStartObject();
                w.WriteString("value", o.Value);
                w.WriteString("label", o.Label);
                if (!string.IsNullOrEmpty(o.Description)) w.WriteString("description", o.Description);
                w.WriteEndObject();
            }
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
