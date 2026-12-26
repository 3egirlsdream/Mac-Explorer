using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Controls.PluginUi;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Plugins.Capabilities;
using MacExplorer.Views;
using MacExplorer.Views.Dialogs;
using SkiaSharp;
using Xunit;

namespace MacExplorer.Tests;

public sealed class PluginSurfaceV2EngineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "macexplorer-a2ui-v2-tests-" + Guid.NewGuid().ToString("N"));

    public PluginSurfaceV2EngineTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        PluginRemoteImageLoader.DownloadOverride = null;
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private static JsonElement J(object? value) => value switch
    {
        null => JsonDocument.Parse("null").RootElement.Clone(),
        string s => JsonSerializer.SerializeToElement(s, PluginJsonContext.Default.String),
        bool b => JsonSerializer.SerializeToElement(b, PluginJsonContext.Default.Boolean),
        int i => JsonSerializer.SerializeToElement(i, PluginJsonContext.Default.Int32),
        double d => JsonSerializer.SerializeToElement(d, PluginJsonContext.Default.Double),
        JsonElement el => el.Clone(),
        _ => JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone()
    };

    private static Dictionary<string, JsonElement> Props(params (string Key, object? Value)[] pairs)
    {
        var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (k, v) in pairs) dict[k] = J(v);
        return dict;
    }

    private static Bitmap CreateSolidBitmap(int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp)) canvas.Clear(color);
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var ms = new MemoryStream(data.ToArray());
        return new Bitmap(ms);
    }

    // ── 1. Safe Expression Engine ───────────────────────────────────────────

    [Fact]
    public void SafeExpressionEvaluatesArithmeticTernaryAndWhitelistedFunctions()
    {
        var values = new Dictionary<string, JsonElement>
        {
            ["width"] = J(100.0),
            ["scale"] = J(1.5),
            ["count"] = J(3),
            ["name"] = J("  Hello  ")
        };

        Assert.True(PluginSafeExpression.TryCompile("round(width * scale) + 10", out var expr1));
        Assert.Equal(160.0, expr1!.Evaluate(p => values.TryGetValue(p, out var v) ? v : null)?.GetDouble());
        Assert.Contains("width", expr1.Dependencies);
        Assert.Contains("scale", expr1.Dependencies);

        Assert.True(PluginSafeExpression.TryCompile("count > 0 ? concat('N=', string(count)) : 'empty'", out var expr2));
        Assert.Equal("N=3", expr2!.Evaluate(p => values.TryGetValue(p, out var v) ? v : null)?.GetString());

        Assert.True(PluginSafeExpression.TryCompile("width / 0", out var divZero));
        Assert.Null(divZero!.Evaluate(p => values.TryGetValue(p, out var v) ? v : null));

        Assert.True(PluginSafeExpression.TryCompile("trim(name)", out var trimmed));
        Assert.Equal("Hello", trimmed!.Evaluate(p => values.TryGetValue(p, out var v) ? v : null)?.GetString());
    }

    [Fact]
    public void SafeExpressionRejectsExcessiveDepthUnknownFunctionsAndLongInput()
    {
        // Depth > 16
        var deep = string.Concat(Enumerable.Repeat("(", 20)) + "1" + string.Concat(Enumerable.Repeat(")", 20));
        Assert.False(PluginSafeExpression.TryCompile(deep, out _));

        // Length > 512
        var tooLong = string.Join(" + ", Enumerable.Repeat("1", 200));
        Assert.False(PluginSafeExpression.TryCompile(tooLong, out _));

        // Unknown function / pseudo-JS call rejected cleanly
        Assert.False(PluginSafeExpression.TryCompile("eval('1+1')", out _));
        Assert.False(PluginSafeExpression.TryCompile("window.alert(1)", out _));
    }

    // ── 2. DataModel v2 Scopes, Operators & Zero-IPC Local Actions ──────────

    [Fact]
    public void DataModelSupportsBracketPathsScopesOperatorsAndLocalActions()
    {
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["items"] = J(new[] { new { id = "a", title = "Alpha" }, new { id = "b", title = "Beta" } }),
            ["count"] = J(2),
            ["active"] = J(false),
            ["tags"] = J(new[] { "rust" })
        });

        Assert.Equal("Beta", model.Get("items[1].title")?.GetString());

        var parentScope = new PluginBindingScope(J(new { group = "Core" }), 0, 1);
        var childScope = new PluginBindingScope(J(new { name = "ItemA", score = 85 }), 0, 2, parentScope, "item-a");

        Assert.Equal("0: ItemA (Core)", model.EvaluateV2Element(new PluginUiV2Binding { Template = "{$index}: {$item.name} ({$parent.group})" }, childScope)?.GetString());
        Assert.True(model.EvaluateV2Bool(new PluginUiV2Binding { Path = "$item.score", Gte = 80 }, childScope));
        Assert.False(model.EvaluateV2Bool(new PluginUiV2Binding { Path = "$item.score", Lt = 50 }, childScope));
        Assert.True(model.EvaluateV2Bool(new PluginUiV2Binding { Path = "$item.name", NotEmpty = true }, childScope));
        Assert.True(model.EvaluateV2Bool(new PluginUiV2Binding
        {
            Any =
            [
                new PluginUiV2Binding { Path = "$item.score", Lt = 10 },
                new PluginUiV2Binding { Path = "$item.name", NotEqualsValue = J("Other") }
            ]
        }, childScope));

        var mapped = model.EvaluateV2Element(new PluginUiV2Binding
        {
            Path = "$item.name",
            Map = new Dictionary<string, JsonElement> { ["ItemA"] = J("#22C55E") },
            Fallback = J("#666666")
        }, childScope);
        Assert.Equal("#22C55E", mapped?.GetString());

        // Zero-IPC local actions
        model.ExecuteLocalActions(
        [
            new PluginLocalAction { Op = "toggle", Key = "active" },
            new PluginLocalAction { Op = "increment", Key = "count", Value = J(3) },
            new PluginLocalAction { Op = "append", Key = "tags", Value = J("wasm") },
            new PluginLocalAction { Op = "set", Key = "selectedName", ValueFrom = "$item.name" }
        ], scope: childScope);

        Assert.True(model.Get("active")?.GetBoolean());
        Assert.Equal(5.0, model.Get("count")?.GetDouble());
        Assert.Equal(2, model.Get("tags")!.Value.GetArrayLength());
        Assert.Equal("ItemA", model.Get("selectedName")?.GetString());

        model.ExecuteLocalActions([new PluginLocalAction { Op = "remove", Key = "tags", Value = J("rust") }]);
        Assert.Equal(1, model.Get("tags")!.Value.GetArrayLength());
        Assert.Equal("wasm", model.Get("tags")!.Value[0].GetString());

        model.ExecuteLocalActions([new PluginLocalAction { Op = "clear", Key = "selectedName" }]);
        Assert.Null(model.Get("selectedName"));
    }

    // ── 3. Flex & ResponsiveGrid Layout Panels ──────────────────────────────

    [AvaloniaFact]
    public void FlexPanelAndResponsiveGridArrangeChildrenAccurately()
    {
        var flex = new PluginFlexPanel
        {
            Orientation = Orientation.Horizontal,
            Justify = "space-between",
            ColumnGap = 10
        };
        var left = new Border { Width = 80, Height = 30 };
        var right = new Border { Width = 60, Height = 30 };
        flex.Children.Add(left);
        flex.Children.Add(right);

        flex.Measure(new Size(300, 100));
        flex.Arrange(new Rect(0, 0, 300, 100));
        Assert.Equal(0, left.Bounds.Left, 1);
        Assert.Equal(240, right.Bounds.Left, 1);

        // FlexGrow fills remaining space
        var growPanel = new PluginFlexPanel { Orientation = Orientation.Horizontal, ColumnGap = 10 };
        var fixedChild = new Border { Width = 100, Height = 20 };
        var growChild = new Border { Height = 20 };
        PluginFlexPanel.SetFlexGrow(growChild, 1);
        growPanel.Children.Add(fixedChild);
        growPanel.Children.Add(growChild);
        growPanel.Measure(new Size(410, 50));
        growPanel.Arrange(new Rect(0, 0, 410, 50));
        Assert.Equal(300, growChild.Bounds.Width, 1);

        // ResponsiveGrid adapts column count dynamically
        var grid = new PluginResponsiveGrid { MinItemWidth = 150, MinColumns = 1, MaxColumns = 4, ColumnGap = 10 };
        Assert.Equal(1, grid.ComputeColumns(200));
        Assert.Equal(2, grid.ComputeColumns(320));
        Assert.Equal(4, grid.ComputeColumns(1000));
    }

    // ── 4. Scoped repeat, PatchNodes, Tabs & Controls ───────────────────────

    [AvaloniaFact]
    public void RendererHandlesRepeatReuseTabsExpanderAndPatchNodes()
    {
        using var theme = new FastListTestTheme();
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["tab"] = J("a"),
            ["items"] = J(new[] { new { id = "1", name = "One" }, new { id = "2", name = "Two" } })
        });
        using var renderer = new PluginSurfaceRenderer(model, p => p, (_, _, _, _) => { });

        var root = new PluginUiV2Node
        {
            Id = "root",
            Type = "column",
            Children =
            [
                new PluginUiV2Node
                {
                    Id = "tabs",
                    Type = "tabs",
                    Bindings = new Dictionary<string, PluginUiV2Binding> { ["value"] = new() { Path = "tab" } },
                    Children =
                    [
                        new PluginUiV2Node { Id = "tab_a", Type = "box", Props = Props(("tabId", "a"), ("tabTitle", "A")), Children = [new PluginUiV2Node { Id = "lbl_a", Type = "text", Props = Props(("text", "Pane A")) }] },
                        new PluginUiV2Node { Id = "tab_b", Type = "box", Props = Props(("tabId", "b"), ("tabTitle", "B")), Children = [new PluginUiV2Node { Id = "lbl_b", Type = "text", Props = Props(("text", "Pane B")) }] }
                    ]
                },
                new PluginUiV2Node
                {
                    Id = "rep",
                    Type = "repeat",
                    Props = Props(("keyField", "id")),
                    Bindings = new Dictionary<string, PluginUiV2Binding> { ["items"] = new() { Path = "items" } },
                    Template = new PluginUiV2Node
                    {
                        Id = "item_card",
                        Type = "text",
                        Bindings = new Dictionary<string, PluginUiV2Binding> { ["text"] = new() { Path = "$item.name" } }
                    }
                },
                new PluginUiV2Node
                {
                    Id = "exp",
                    Type = "expander",
                    Props = Props(("title", "More"), ("expanded", true)),
                    Children = [new PluginUiV2Node { Id = "exp_child", Type = "text", Props = Props(("text", "Detail")) }]
                },
                new PluginUiV2Node { Id = "slot", Type = "column", Children = [new PluginUiV2Node { Id = "child_1", Type = "text", Props = Props(("text", "Initial")) }] }
            ]
        };

        var control = renderer.RenderV2(root);
        control.Measure(new Size(600, 600));
        control.Arrange(new Rect(0, 0, 600, 600));

        // Tab switching via DataModel keeps sibling repeat untouched
        Assert.True(renderer.Registry.TryGet("tab_a", out var tabA));
        Assert.True(renderer.Registry.TryGet("tab_b", out var tabB));
        Assert.True(tabA!.Control.IsVisible);
        Assert.False(tabB!.Control.IsVisible);
        model.SetString("tab", "b");
        Assert.False(tabA.Control.IsVisible);
        Assert.True(tabB.Control.IsVisible);

        // Repeat reuses unchanged item control when only second item changes
        var repeatTextBlocks = control.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text is "One" or "Two").ToList();
        Assert.Equal(2, repeatTextBlocks.Count);
        var firstRef = repeatTextBlocks.First(t => t.Text == "One");
        model.Set("items", J(new[] { new { id = "1", name = "One" }, new { id = "2", name = "Two Updated" } }));
        var afterTextBlocks = control.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text is "One" or "Two Updated").ToList();
        Assert.Same(firstRef, afterTextBlocks.First(t => t.Text == "One"));

        // patchNodes: update, appendChild, insertChild, remove, clearChildren
        Assert.True(renderer.Registry.TryGet("child_1", out var c1));
        renderer.ApplyPatches([new PluginNodePatch { Op = "update", TargetId = "child_1", Node = new PluginUiV2Node { Id = "child_1", Type = "text", Props = Props(("text", "Updated")) } }]);
        Assert.True(renderer.Registry.TryGet("child_1", out var c1Updated));
        Assert.Equal("Updated", Assert.IsType<TextBlock>(c1Updated!.Control).Text);

        renderer.ApplyPatches([new PluginNodePatch { Op = "appendChild", TargetId = "slot", Node = new PluginUiV2Node { Id = "child_2", Type = "text", Props = Props(("text", "Appended")) } }]);
        Assert.True(renderer.Registry.TryGet("child_2", out _));

        renderer.ApplyPatches([new PluginNodePatch { Op = "insertChild", TargetId = "slot", Index = 0, Node = new PluginUiV2Node { Id = "child_0", Type = "text", Props = Props(("text", "Inserted")) } }]);
        Assert.True(renderer.Registry.TryGet("child_0", out _));

        renderer.ApplyPatches([new PluginNodePatch { Op = "remove", TargetId = "child_2" }]);
        Assert.False(renderer.Registry.TryGet("child_2", out _));

        renderer.ApplyPatches([new PluginNodePatch { Op = "clearChildren", TargetId = "slot" }]);
        Assert.False(renderer.Registry.TryGet("child_0", out _));
        Assert.False(renderer.Registry.TryGet("child_1", out _));
    }

    // ── 5. Media: Live Skia Canvas & Permission-Gated Remote Images ─────────

    [AvaloniaFact]
    public void LiveCanvasRendersRotatedTiledLayersAndSupportsPointerBinding()
    {
        using var theme = new FastListTestTheme();
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["px"] = J(0.25),
            ["py"] = J(0.5)
        });
        using var renderer = new PluginSurfaceRenderer(model, p => p, (_, _, _, _) => { });

        var canvasNode = new PluginUiV2Node
        {
            Id = "wm_canvas",
            Type = "canvas",
            Style = new PluginUiStyle { Width = 240, Height = 160 },
            Props = Props(
                ("width", 240),
                ("height", 160),
                ("backgroundColor", "#FFFFFFFF"),
                ("checkerboard", true),
                ("bindX", "px"),
                ("bindY", "py"),
                ("layers", new object[]
                {
                    new { type = "rect", x = 0, y = 0, width = 240, height = 160, fill = "#FF112233" },
                    new { type = "gradient", x = 10, y = 10, width = 220, height = 140, colors = new[] { "#FFFF0000", "#FF0000FF" } },
                    new { type = "text", text = "WM", x = 120, y = 80, fontSize = 20, color = "#FFFFFFFF", rotation = -25.0, anchor = "center", blendMode = "screen", tile = true, tileSpacingX = 80, tileSpacingY = 60 },
                    new { type = "line", x1 = 0, y1 = 0, x2 = 240, y2 = 160, color = "#88FFFFFF", strokeWidth = 2 }
                }))
        };

        var rendered = renderer.RenderV2(canvasNode);
        var liveCanvas = rendered as PluginLiveCanvas ?? rendered.GetVisualDescendants().OfType<PluginLiveCanvas>().First();
        liveCanvas.Measure(new Size(240, 160));
        liveCanvas.Arrange(new Rect(0, 0, 240, 160));
        liveCanvas.RenderNow();

        // Direct Skia renderer check with rotation/tile/anchor/blendMode produces valid PNG bytes
        var outPath = Path.Combine(_root, "canvas-out.png");
        PluginCanvasRenderer.Render(J(new
        {
            width = 240,
            height = 160,
            output = outPath,
            format = "png",
            quality = 90,
            backgroundColor = "#FFFFFFFF",
            layers = new object[]
            {
                new { type = "rect", x = 0, y = 0, width = 240, height = 160, fill = "#FF224466" },
                new { type = "text", text = "OK", x = 120, y = 80, fontSize = 24, color = "#FFFFFFFF", rotation = -30.0, anchor = "center", tile = true, tileSpacingX = 90, tileSpacingY = 70, blendMode = "multiply" }
            }
        }), (p, _) => p);
        Assert.True(File.Exists(outPath));
        Assert.True(new FileInfo(outPath).Length > 200);
    }

    [AvaloniaFact]
    public async Task RemoteImageLoaderRespectsNetworkPermissionAndCancellation()
    {
        using var theme = new FastListTestTheme();
        int downloads = 0;
        PluginRemoteImageLoader.DownloadOverride = (url, maxEdge, ct) =>
        {
            Interlocked.Increment(ref downloads);
            return Task.FromResult<Bitmap?>(CreateSolidBitmap(32, 32, SKColors.CornflowerBlue));
        };

        var node = new PluginUiV2Node
        {
            Id = "remote_img",
            Type = "image",
            Props = Props(("imageUrl", "https://example.com/cover.png"))
        };

        // Blocked when network permission is false
        using (var blockedRenderer = new PluginSurfaceRenderer(new PluginDataModel(), p => p, (_, _, _, _) => { }, allowNetworkImages: false))
        {
            blockedRenderer.RenderV2(node);
            await Task.Delay(50);
            Assert.Equal(0, downloads);
        }

        // Allowed when network permission is true
        using (var allowedRenderer = new PluginSurfaceRenderer(new PluginDataModel(), p => p, (_, _, _, _) => { }, allowNetworkImages: true))
        {
            allowedRenderer.RenderV2(node);
            await Task.Delay(80);
            Assert.Equal(1, downloads);
            allowedRenderer.SetActive(false);
        }

        // Non-http(s) URLs rejected
        Assert.False(PluginRemoteImageLoader.IsAllowedUrl("file:///etc/passwd"));
        Assert.False(PluginRemoteImageLoader.IsAllowedUrl("ftp://example.com/a.png"));
        Assert.False(PluginRemoteImageLoader.IsAllowedUrl("javascript:alert(1)"));
        Assert.True(PluginRemoteImageLoader.IsAllowedUrl("http://example.com/a.png"));
        Assert.True(PluginRemoteImageLoader.IsAllowedUrl("https://cdn.example.com/a.png"));
    }

    // ── 6. Controls: Icon, Progress, ColorPicker, NumberInput Aspect Sync ───

    [AvaloniaFact]
    public void RendererBuildsNewControlsAndSynchronizesAspectRatioGroup()
    {
        using var theme = new FastListTestTheme();
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["w"] = J(800.0),
            ["h"] = J(400.0),
            ["color"] = J("#3366FF")
        });
        using var renderer = new PluginSurfaceRenderer(model, p => p, (_, _, _, _) => { });

        var tree = new PluginUiV2Node
        {
            Id = "controls_root",
            Type = "column",
            Children =
            [
                new PluginUiV2Node { Id = "ic", Type = "icon", Props = Props(("icon", "code"), ("size", 18)) },
                new PluginUiV2Node { Id = "pb", Type = "progress", Props = Props(("variant", "bar"), ("value", 42)) },
                new PluginUiV2Node { Id = "pr", Type = "progress", Props = Props(("variant", "ring"), ("value", 65)) },
                new PluginUiV2Node { Id = "cp", Type = "color_picker", Bindings = new Dictionary<string, PluginUiV2Binding> { ["value"] = new() { Path = "color" } } },
                new PluginUiV2Node { Id = "nw", Type = "number_input", Props = Props(("value", 800), ("min", 1), ("max", 10000), ("aspectRatioGroup", "dim"), ("suffix", "px")), Bindings = new Dictionary<string, PluginUiV2Binding> { ["value"] = new() { Path = "w" } } },
                new PluginUiV2Node { Id = "nh", Type = "number_input", Props = Props(("value", 400), ("min", 1), ("max", 10000), ("aspectRatioGroup", "dim"), ("suffix", "px")), Bindings = new Dictionary<string, PluginUiV2Binding> { ["value"] = new() { Path = "h" } } },
                new PluginUiV2Node { Id = "cb", Type = "checkbox", Props = Props(("label", "Enable"), ("checked", true)) },
                new PluginUiV2Node { Id = "chip", Type = "chip", Props = Props(("label", "Rust"), ("count", "3")) },
                new PluginUiV2Node { Id = "md", Type = "markdown", Props = Props(("text", "# Hello")) },
                new PluginUiV2Node { Id = "code", Type = "code_block", Props = Props(("code", "dotnet build"), ("copyable", true)) }
            ]
        };

        var root = renderer.RenderV2(tree);
        Assert.NotNull(root.GetVisualDescendants().OfType<AnimatedProgressBar>().FirstOrDefault());
        Assert.NotNull(root.GetVisualDescendants().OfType<AnimatedProgressRing>().FirstOrDefault());
        Assert.Contains(root.GetVisualDescendants().OfType<AppButton>(), b => b.Flyout is Flyout { Content: ColorPalette });
        Assert.NotNull(root.GetVisualDescendants().OfType<MarkdownPreviewView>().FirstOrDefault());

        var nums = root.GetVisualDescendants().OfType<NumericUpDown>().ToList();
        Assert.Equal(2, nums.Count);
        nums[0].Value = 1600m;
        Assert.Equal(800m, nums[1].Value);
    }

    // ── 7. Legacy Dialog Adapters ───────────────────────────────────────────

    [AvaloniaFact]
    public void LegacyAdaptersProduceExpectedV2SurfacesWithoutRedundantCloseButton()
    {
        using var theme = new FastListTestTheme();

        // Form adapter validation & aspect ratio fields
        var form = new PluginFormSchema
        {
            Title = "导出设置",
            Fields =
            [
                new PluginFormField { Id = "name", Type = "text", Label = "名称", Required = true, Default = J("") },
                new PluginFormField { Id = "width", Type = "number", Label = "宽", Min = 1, Max = 4000, Default = J(1000) }
            ]
        };
        var formSurface = PluginFormSurfaceAdapter.BuildSurface(form, out var flatFields);
        Assert.NotNull(formSurface.Root);
        var model = new PluginDataModel(formSurface.DataModel);
        Assert.False(PluginFormSurfaceAdapter.TryCollectAndValidate(flatFields, model.Snapshot(), out _, out var err));
        Assert.NotNull(err);
        model.SetString("name", "cover");
        Assert.True(PluginFormSurfaceAdapter.TryCollectAndValidate(flatFields, model.Snapshot(), out var collected, out _));
        Assert.Equal("cover", collected["name"].GetString());

        // Panel adapter dual-pane structure
        var panel = new PluginPanelSchema
        {
            Title = "轻影水印",
            LeftPane = new PluginPanelPane { Title = "模板" },
            RightPane = new PluginPanelPane { Title = "参数" }
        };
        var panelSurface = PluginPanelSurfaceAdapter.BuildSurface(panel, "fallback");
        Assert.NotNull(panelSurface.Root);
        Assert.Equal("轻影水印", panelSurface.Title);

        // Result dialog omits bottom "关闭" button per AGENTS.md
        var resultDialog = new PluginResultDialog(new PluginResultViewSchema
        {
            Title = "结果",
            Summary = "完成",
            CopyAllText = "内容详情"
        });
        var buttonTexts = resultDialog.GetVisualDescendants().OfType<Button>()
            .Select(b => b.Content?.ToString() ?? "")
            .ToList();
        Assert.DoesNotContain("关闭", buttonTexts);
    }

    // ── 8. API v4 Package, Contracts, Snapshot Cache & HOST-BUG-03 ──────────

    [Fact]
    public void PluginPackageAndSnapshotCacheSupportApiV4AndRejectInvalidTargets()
    {
        string WriteTempPlugin(int apiVersion, string runtime = "wasm-wasip1", string arch = "wasm32")
        {
            var dir = Path.Combine(_root, "pkg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "plugin.wasm"), [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
            File.WriteAllText(Path.Combine(dir, "plugin.json"), JsonSerializer.Serialize(new
            {
                id = "com.example.v4",
                name = "V4 Test",
                version = "1.0.0",
                apiVersion,
                runtime,
                architecture = arch,
                entry = "plugin.wasm",
                commands = new[] { new { id = "open", title = "Open", match = new { target = "any" } } }
            }));
            return dir;
        }

        // Accepts v3 and v4
        Assert.Equal(3, PluginPackage.ReadManifest(WriteTempPlugin(3)).ApiVersion);
        Assert.Equal(4, PluginPackage.ReadManifest(WriteTempPlugin(4)).ApiVersion);

        // Rejects v5 and non-wasm v4
        Assert.Throws<InvalidDataException>(() => PluginPackage.ReadManifest(WriteTempPlugin(5)));
        Assert.Throws<InvalidDataException>(() => PluginPackage.ReadManifest(WriteTempPlugin(4, arch: "arm64")));

        // Capabilities & JSON round-trip (NativeAOT source gen)
        var capsJson = JsonSerializer.Serialize(PluginUiV2Capabilities.Current, PluginJsonContext.Default.PluginUiV2Capabilities);
        var caps = JsonSerializer.Deserialize(capsJson, PluginJsonContext.Default.PluginUiV2Capabilities);
        Assert.NotNull(caps);
        Assert.Equal(4, caps!.ApiVersion);
        Assert.Equal(2, caps.A2UiVersion);
        Assert.Contains("canvas", caps.Components);
        Assert.Contains("repeat", caps.Components);

        // SurfaceSnapshotCache round-trip for v2
        var storage = new PluginStorageService(Path.Combine(_root, "cache.db"));
        var cache = new PluginSurfaceSnapshotCache(storage);
        var schema = new PluginSurfaceV2Schema
        {
            SurfaceId = "workspace",
            Title = "V2 Workspace",
            Root = new PluginUiV2Node { Id = "r", Type = "flex", Props = Props(("direction", "row")) }
        };
        Assert.True(cache.SaveV2("com.example.v4", "workspace", "zh-CN", "abc123", schema));
        Assert.True(cache.TryGetV2("com.example.v4", "workspace", "zh-CN", "abc123", out var loaded));
        Assert.NotNull(loaded?.Root);
        Assert.Equal("flex", loaded!.Root!.Type);
        Assert.False(cache.TryGet("com.example.v4", "workspace", "zh-CN", "abc123", out _));

        // HOST-BUG-03 additive fields on PluginFile
        var pf = new PluginFile("/work/photo.png", "/real/photo.png", false)
        {
            FileName = "photo.png",
            VirtualPath = "/work/photo.png"
        };
        var pfJson = JsonSerializer.Serialize(pf, PluginJsonContext.Default.PluginFile);
        var pfBack = JsonSerializer.Deserialize(pfJson, PluginJsonContext.Default.PluginFile);
        Assert.Equal("photo.png", pfBack!.FileName);
        Assert.Equal("/work/photo.png", pfBack.VirtualPath);
    }

    // ── 9. Screenshot Bug Regressions (Flex, NumberInput, CJK Badge, Busy) ──

    [AvaloniaFact]
    public void ScreenshotRegressionsFlexOverlapNumberWidthCjkBadgeAndBusyFeedback()
    {
        using var theme = new FastListTestTheme();
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["dirLabel"] = J("执行目录：/Users/jiangxinji/Documents/Very/Long/Workspace/Path/FKFinder"),
            ["timeout"] = J(120),
            ["isBusy"] = J(false),
            ["activeAction"] = J(""),
            ["rebuildButtonLabel"] = J("重新编译并启动"),
            ["deps"] = J(new[]
            {
                new { id = "sdk", title = ".NET SDK", detail = "SDK: 10.0.404", badge = "就绪", badgeTone = "success" },
                new { id = "svn", title = "modified.cs", detail = "", badge = "M", badgeTone = "warning" }
            })
        });
        using var renderer = new PluginSurfaceRenderer(model, p => p, (_, _, _, _) => { });

        var tree = new PluginUiV2Node
        {
            Id = "root",
            Type = "column",
            Props = Props(("spacing", 10)),
            Children =
            [
                // 1) Flex row with long grow(1) label + trailing button must not crush or overlap button.
                new PluginUiV2Node
                {
                    Id = "cmd_header",
                    Type = "flex",
                    Props = Props(("direction", "row"), ("gap", 8), ("alignItems", "center")),
                    Children =
                    [
                        new PluginUiV2Node { Id = "dir_lbl", Type = "text", Style = new PluginUiStyle { FlexGrow = 1 }, Bindings = new() { ["text"] = new() { Path = "dirLabel" } } },
                        new PluginUiV2Node { Id = "term_btn", Type = "button", Props = Props(("label", "终端启动"), ("style", "secondary")) }
                    ]
                },
                // 2) number_input with narrow requested width + suffix must keep full inner NumericUpDown width.
                new PluginUiV2Node
                {
                    Id = "timeout_input",
                    Type = "number_input",
                    Style = new PluginUiStyle { Width = 96 },
                    Props = Props(("min", 10), ("max", 600), ("step", 10), ("suffix", "秒")),
                    Bindings = new() { ["value"] = new() { Path = "timeout" } }
                },
                // 3) files list CJK badge ("就绪") must auto-size beyond 16px; ASCII "M" stays compact 16px.
                new PluginUiV2Node
                {
                    Id = "dep_list",
                    Type = "list",
                    Props = Props(("variant", "files")),
                    Bindings = new() { ["items"] = new() { Path = "deps" } }
                },
                // 4) Run buttons switch label & disable immediately via zero-IPC localOn.
                new PluginUiV2Node
                {
                    Id = "run_direct",
                    Type = "button",
                    Props = Props(("label", "直接启动"), ("style", "primary")),
                    Bindings = new() { ["label"] = new() { Expr = "activeAction == 'direct' ? '启动中…' : '直接启动'" } },
                    Enabled = new() { Path = "isBusy", Negate = true },
                    LocalOn = new()
                    {
                        ["click"] =
                        [
                            new PluginLocalAction { Op = "set", Key = "isBusy", Value = J(true) },
                            new PluginLocalAction { Op = "set", Key = "activeAction", Value = J("direct") }
                        ]
                    }
                },
                new PluginUiV2Node
                {
                    Id = "run_rebuild",
                    Type = "button",
                    Props = Props(("label", "重新编译并启动"), ("style", "secondary")),
                    Bindings = new() { ["label"] = new() { Expr = "activeAction == 'rebuild' ? '编译启动中…' : rebuildButtonLabel" } },
                    Enabled = new() { Path = "isBusy", Negate = true }
                }
            ]
        };

        var root = renderer.RenderV2(tree);
        var hostWindow = new Window { Width = 320, Height = 600, Content = root };
        hostWindow.Show();
        hostWindow.UpdateLayout();

        // Check flex row non-overlap
        Assert.True(renderer.Registry.TryGet("dir_lbl", out var dirEntry));
        Assert.True(renderer.Registry.TryGet("term_btn", out var termEntry));
        Assert.True(dirEntry!.Control.Bounds.Right <= termEntry!.Control.Bounds.Left + 0.5,
            $"Expected dir_lbl.Right ({dirEntry.Control.Bounds.Right}) <= term_btn.Left ({termEntry.Control.Bounds.Left})");
        Assert.True(termEntry.Control.Bounds.Width >= 50,
            $"Expected term_btn.Width >= 50, got {termEntry.Control.Bounds.Width} (Desired={termEntry.Control.DesiredSize.Width})");

        // Check number_input width not crushed by outer wrapper
        var numInput = root.GetVisualDescendants().OfType<NumericUpDown>().Single();
        Assert.True(numInput.Width >= 116);
        Assert.True(numInput.MinWidth >= 116);

        // Check CJK badge "就绪" auto-sizes while ASCII badge "M" stays 16px
        var badgeBorders = root.GetVisualDescendants().OfType<Border>()
            .Where(b => b.Child is TextBlock tb && tb.Text is "就绪" or "M")
            .ToList();
        var cjkBadge = badgeBorders.Single(b => ((TextBlock)b.Child!).Text == "就绪");
        var asciiBadge = badgeBorders.Single(b => ((TextBlock)b.Child!).Text == "M");
        Assert.True(double.IsNaN(cjkBadge.Width));
        Assert.Equal(16, asciiBadge.Width);

        // Check zero-IPC localOn busy state updates label & disables buttons
        Assert.True(renderer.Registry.TryGet("run_direct", out var directEntry));
        Assert.True(renderer.Registry.TryGet("run_rebuild", out var rebuildEntry));
        var directBtn = Assert.IsType<AppButton>(directEntry!.Control);
        var rebuildBtn = Assert.IsType<AppButton>(rebuildEntry!.Control);
        Assert.Equal("直接启动", ((TextBlock)directBtn.Content!).Text);
        Assert.True(directBtn.IsEnabled);

        directBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("启动中…", ((TextBlock)directBtn.Content!).Text);
        Assert.False(directBtn.IsEnabled);
        Assert.False(rebuildBtn.IsEnabled);

        model.SetString("activeAction", "");
        model.SetBool("isBusy", false);
        Assert.Equal("直接启动", ((TextBlock)directBtn.Content!).Text);
        Assert.True(directBtn.IsEnabled);
        Assert.True(rebuildBtn.IsEnabled);
    }

    [AvaloniaFact]
    public void RendererResolvesScopedClickPayloadBindingsAndOmitsUnresolvedFields()
    {
        using var theme = new FastListTestTheme();
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["items"] = J(new[]
            {
                new { id = "a", index = 3, pageIndex = 7 },
                new { id = "b", index = 5, pageIndex = 9 }
            })
        });
        (string ActionId, Dictionary<string, JsonElement>? Payload)? received = null;
        using var renderer = new PluginSurfaceRenderer(model, p => p, (actionId, _, _, payload) =>
            received = (actionId, payload));

        var tree = new PluginUiV2Node
        {
            Id = "root",
            Type = "column",
            Children =
            [
                new PluginUiV2Node
                {
                    Id = "items",
                    Type = "repeat",
                    Props = Props(("layout", "column"), ("keyField", "id")),
                    Bindings = new() { ["items"] = new() { Path = "items" } },
                    Template = new PluginUiV2Node
                    {
                        Id = "item_card",
                        Type = "box",
                        On = new() { ["click"] = "select_item" },
                        Props = Props(
                            ("cursor", "hand"),
                            ("payload", new Dictionary<string, object?>
                            {
                                ["itemIndex"] = new Dictionary<string, string> { ["$bind"] = "$item.index" },
                                ["pageIndex"] = new Dictionary<string, string> { ["$expr"] = "$item.pageIndex + 1" },
                                ["label"] = new Dictionary<string, string> { ["$bind"] = "$item.id" },
                                ["kind"] = "repeated",
                                ["nested"] = new Dictionary<string, object?>
                                {
                                    ["inner"] = new Dictionary<string, string> { ["$bind"] = "$item.index" },
                                    ["missing"] = new Dictionary<string, string> { ["$bind"] = "$item.notFound" }
                                },
                                ["values"] = new object[]
                                {
                                    new Dictionary<string, string> { ["$bind"] = "$item.index" },
                                    new Dictionary<string, string> { ["$bind"] = "$item.notFound" }
                                }
                            })),
                        Children =
                        [
                            new PluginUiV2Node
                            {
                                Id = "item_label",
                                Type = "text",
                                Bindings = new() { ["text"] = new() { Path = "$item.id" } }
                            }
                        ]
                    }
                }
            ]
        };

        var root = renderer.RenderV2(tree);
        var window = new Window { Width = 320, Height = 360, Content = root };
        window.Show();
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var labelB = root.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "b");
        var cardB = labelB.GetVisualAncestors().OfType<Border>().First();
        using var pointer = new Avalonia.Input.Pointer(
            Avalonia.Input.Pointer.GetNextFreeId(),
            Avalonia.Input.PointerType.Mouse,
            true);
        var point = labelB.TranslatePoint(default, window)!.Value;
        labelB.RaiseEvent(new Avalonia.Input.PointerPressedEventArgs(
            labelB,
            pointer,
            window,
            point,
            0,
            new Avalonia.Input.PointerPointProperties(
                Avalonia.Input.RawInputModifiers.LeftMouseButton,
                Avalonia.Input.PointerUpdateKind.LeftButtonPressed),
            Avalonia.Input.KeyModifiers.None));

        Assert.NotNull(received);
        Assert.Equal("select_item", received!.Value.ActionId);
        var payload = Assert.IsType<Dictionary<string, JsonElement>>(received.Value.Payload);
        Assert.Equal(5, payload["itemIndex"].GetInt32());
        Assert.Equal(10, payload["pageIndex"].GetInt32());
        Assert.Equal("b", payload["label"].GetString());
        Assert.Equal("repeated", payload["kind"].GetString());
        Assert.Equal("b", payload["itemId"].GetString());
        Assert.Equal(5, payload["nested"].GetProperty("inner").GetInt32());
        Assert.False(payload["nested"].TryGetProperty("missing", out _));
        Assert.Equal(5, Assert.Single(payload["values"].EnumerateArray()).GetInt32());
        Assert.True(cardB.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void ExcelTable_OnlyRealizesViewportAndSharesOneMenu()
    {
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["rows"] = JsonSerializer.SerializeToElement(Enumerable.Range(0, 10000).Select(i => new { id = i.ToString(), value = i }))
        });
        using var renderer = new PluginSurfaceRenderer(model, _ => null, (_, _, _, _) => { });
        var root = renderer.RenderV2(new PluginUiV2Node
        {
            Id = "large_sheet", Type = "table",
            Props = new()
            {
                ["variant"] = JsonSerializer.SerializeToElement("excel"),
                ["columns"] = JsonSerializer.SerializeToElement(new[] { new { key = "value", title = "Value" } })
            },
            Bindings = new() { ["items"] = new() { Path = "rows" } }
        });
        var window = new Window { Width = 500, Height = 300 };
        window.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        window.Content = root;
        try
        {
            window.Show();
            window.UpdateLayout();
            var list = Assert.Single(root.GetVisualDescendants().OfType<ListBox>());
            Assert.Equal(10000, list.ItemCount);
            Assert.False(list.Items[0] is Control);
            Assert.Equal(3, list.ContextMenu!.Items.Count);
            foreach (var index in new[] { 0, 9000, 99 })
            {
                list.ScrollIntoView(index);
                for (var pass = 0; pass < 3; pass++)
                {
                    window.UpdateLayout();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                }
                var count = list.GetRealizedContainers().Count();
                Assert.True(count is > 0 and <= 64, $"Row {index}, realized {count}, bounds {list.Bounds}");
                Assert.NotNull(list.ContainerFromIndex(index));
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ExcelTable_AlignsHeaderAndRowColumnsExactlyAcrossLongNoWrapCells()
    {
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["cols"] = JsonDocument.Parse("""
                [
                  {"key":"_row","title":"","width":"44","sortable":false,"align":"center"},
                  {"key":"c0","title":"A","width":"*","sortable":true,"align":"right"},
                  {"key":"c1","title":"B","width":"*","sortable":true,"align":"left"},
                  {"key":"c2","title":"C","width":"*","sortable":true,"align":"left"},
                  {"key":"c3","title":"D","width":"*","sortable":true,"align":"left"},
                  {"key":"c4","title":"E","width":"*","sortable":true,"align":"left"},
                  {"key":"c5","title":"F","width":"*","sortable":true,"align":"left"}
                ]
                """).RootElement.Clone(),
            ["rows"] = JsonDocument.Parse("""
                [
                  {"id":"r0","_row":"1","c0":"序号","c1":"所属部门","c2":"专利提案","c3":"提交人","c4":"通过","c5":"评价"},
                  {"id":"r1","_row":"2","c0":"1","c1":"共享平台产品部","c2":"共享平台产品部-一种高效的海量数据下复杂单据检查规则的方案与设备","c3":"邱翔、高巍峰、王健","c4":"是","c5":""},
                  {"id":"r2","_row":"3","c0":"11","c1":"企业绩效产品部","c2":"企业绩效产品部-一种基于 LLM 的智能问数方法","c3":"胥勇杰","c4":"否","c5":"常规框架方案，未体现具体创新细节，专利技术创新不足"}
                ]
                """).RootElement.Clone()
        });

        using var renderer = new PluginSurfaceRenderer(model, _ => null, (_, _, _, _) => { });
        var tableNode = new PluginUiV2Node
        {
            Id = "sheet_table",
            Type = "table",
            Props = new Dictionary<string, JsonElement>
            {
                ["variant"] = JsonSerializer.SerializeToElement("excel"),
                ["selectableText"] = JsonSerializer.SerializeToElement(true),
                ["horizontalScroll"] = JsonSerializer.SerializeToElement("auto"),
                ["keyField"] = JsonSerializer.SerializeToElement("id")
            },
            Bindings = new Dictionary<string, PluginUiV2Binding>
            {
                ["columns"] = new() { Path = "cols" },
                ["items"] = new() { Path = "rows" }
            }
        };

        var root = renderer.RenderV2(tableNode);
        var window = new Window { Width = 1000, Height = 400 };
        window.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        window.Content = root;
        window.Show();
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var grids = root.GetVisualDescendants().OfType<Grid>().Where(g => g.ColumnDefinitions.Count == 7).ToList();
        Assert.True(grids.Count >= 4, $"Expected header + 3 row grids, found {grids.Count}");
        var headerWidths = grids[0].ColumnDefinitions.Select(c => c.ActualWidth).ToArray();
        for (int i = 1; i < grids.Count; i++)
        {
            var rowWidths = grids[i].ColumnDefinitions.Select(c => c.ActualWidth).ToArray();
            for (int c = 0; c < 7; c++)
                Assert.InRange(Math.Abs(headerWidths[c] - rowWidths[c]), 0.0, 0.5);
        }
        Assert.Equal(44.0, headerWidths[0], precision: 1);
        window.Close();
    }

    [AvaloniaFact]
    public void ClickableBox_WithTransparentBackground_IsHitTestableAndSwitchesSelection()
    {
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["activeSlide"] = JsonSerializer.SerializeToElement(0),
            ["slides"] = JsonDocument.Parse("""[{"id":"slide:0","index":0},{"id":"slide:1","index":1}]""").RootElement.Clone()
        });

        string? clickedAction = null;
        Dictionary<string, JsonElement>? clickedPayload = null;
        using var renderer = new PluginSurfaceRenderer(model, _ => null, (action, _, _, payload) =>
        {
            clickedAction = action;
            clickedPayload = payload;
        });

        var tree = new PluginUiV2Node
        {
            Id = "rail",
            Type = "repeat",
            Props = new Dictionary<string, JsonElement> { ["layout"] = JsonSerializer.SerializeToElement("column"), ["keyField"] = JsonSerializer.SerializeToElement("id") },
            Bindings = new Dictionary<string, PluginUiV2Binding> { ["items"] = new() { Path = "slides" } },
            Template = new PluginUiV2Node
            {
                Id = "thumb_card",
                Type = "box",
                Bindings = new Dictionary<string, PluginUiV2Binding>
                {
                    ["background"] = new() { Expr = "$item.index == activeSlide ? 'InteractionSelectedBrush' : 'transparent'" }
                },
                On = new Dictionary<string, string> { ["click"] = "ppt_select_slide" },
                Props = new Dictionary<string, JsonElement>
                {
                    ["padding"] = JsonSerializer.SerializeToElement("8"),
                    ["payload"] = JsonDocument.Parse("""{"slideIndex":{"$bind":"$item.index"}}""").RootElement.Clone()
                },
                Children =
                [
                    new PluginUiV2Node
                    {
                        Id = "thumb_img",
                        Type = "image",
                        Props = new Dictionary<string, JsonElement> { ["width"] = JsonSerializer.SerializeToElement(140), ["height"] = JsonSerializer.SerializeToElement(80) }
                    }
                ]
            }
        };

        var root = renderer.RenderV2(tree);
        var window = new Window { Width = 300, Height = 300 };
        window.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        window.Resources["InteractionSelectedBrush"] = Avalonia.Media.Brushes.LightBlue;
        window.Content = root;
        window.Show();
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var cards = root.GetVisualDescendants().OfType<Border>().Where(b => b.Cursor?.ToString() == "Hand").ToList();
        Assert.Equal(2, cards.Count);
        Assert.Same(Avalonia.Media.Brushes.Transparent, cards[1].Background);

        var center = cards[1].TranslatePoint(new Point(70, 40), window)!.Value;
        Avalonia.Headless.HeadlessWindowExtensions.MouseDown(window, center, Avalonia.Input.MouseButton.Left);
        Avalonia.Headless.HeadlessWindowExtensions.MouseUp(window, center, Avalonia.Input.MouseButton.Left);

        Assert.Equal("ppt_select_slide", clickedAction);
        Assert.Equal(1, clickedPayload!["slideIndex"].GetInt32());

        model.SetInt("activeSlide", 1);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Same(Avalonia.Media.Brushes.Transparent, cards[0].Background);
        Assert.NotSame(Avalonia.Media.Brushes.Transparent, cards[1].Background);
        window.Close();
    }

    [AvaloniaFact]
    public void VirtualizedList_ScrollToIdAndScrollSeq_ScrollsToTargetAndRepeats()
    {
        var itemsJson = "[" + string.Join(",", Enumerable.Range(0, 12).Select(i => $"{{\"id\":\"sp-{i}\",\"label\":\"Page {i + 1}\"}}")) + "]";
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["pages"] = JsonDocument.Parse(itemsJson).RootElement.Clone(),
            ["scrollTargetId"] = JsonSerializer.SerializeToElement("sp-0"),
            ["scrollSeq"] = JsonSerializer.SerializeToElement(0)
        });

        using var renderer = new PluginSurfaceRenderer(model, _ => null, (_, _, _, _) => { });
        var listNode = new PluginUiV2Node
        {
            Id = "scroll_pages",
            Type = "list",
            Props = new Dictionary<string, JsonElement>
            {
                ["virtualized"] = JsonSerializer.SerializeToElement(true),
                ["selectable"] = JsonSerializer.SerializeToElement(false),
                ["keyField"] = JsonSerializer.SerializeToElement("id")
            },
            Bindings = new Dictionary<string, PluginUiV2Binding>
            {
                ["items"] = new() { Path = "pages" },
                ["scrollToId"] = new() { Path = "scrollTargetId" },
                ["scrollSeq"] = new() { Path = "scrollSeq" }
            },
            Template = new PluginUiV2Node
            {
                Id = "page_card",
                Type = "box",
                Props = new Dictionary<string, JsonElement> { ["height"] = JsonSerializer.SerializeToElement(200) },
                Children =
                [
                    new PluginUiV2Node
                    {
                        Id = "page_label",
                        Type = "text",
                        Bindings = new Dictionary<string, PluginUiV2Binding> { ["text"] = new() { Path = "$item.label" } }
                    }
                ]
            }
        };

        var root = renderer.RenderV2(listNode);
        var window = new Window { Width = 400, Height = 300 };
        window.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        window.Content = root;
        window.Show();
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var sv = root.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.Equal(0.0, sv.Offset.Y, precision: 1);

        model.ApplyPatch(new Dictionary<string, JsonElement>
        {
            ["scrollTargetId"] = JsonSerializer.SerializeToElement("sp-5"),
            ["scrollSeq"] = JsonSerializer.SerializeToElement(1)
        });
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(sv.Offset.Y > 800, $"Expected scroll offset near page 6 (1000px), got {sv.Offset.Y}");

        // Scroll away manually and re-trigger the exact same target ID via scrollSeq
        sv.Offset = new Vector(0, 0);
        window.UpdateLayout();
        model.SetInt("scrollSeq", 2);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(sv.Offset.Y > 800, $"Expected repeat jump via scrollSeq, got {sv.Offset.Y}");
        window.Close();
    }

    [AvaloniaFact]
    public void ExcelTable_SupportsColumnResizeDoubleClickAutoFitAndDragSelectAutoCopy()
    {
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["cols"] = JsonDocument.Parse("""
                [
                  {"key":"_row","title":"","width":"44","sortable":false,"align":"center"},
                  {"key":"c0","title":"A","width":"*","sortable":true,"align":"left"},
                  {"key":"c1","title":"B","width":"*","sortable":true,"align":"left"}
                ]
                """).RootElement.Clone(),
            ["rows"] = JsonDocument.Parse("""
                [
                  {"id":"r0","_row":"1","c0":"部门","c1":"负责人"},
                  {"id":"r1","_row":"2","c0":"企业绩效产品部超长名称测试","c1":"张三"},
                  {"id":"r2","_row":"3","c0":"司库产品部","c1":"李四"}
                ]
                """).RootElement.Clone()
        });

        string? copied = null;
        using var renderer = new PluginSurfaceRenderer(model, _ => null, (_, _, _, _) => { }, onCopyText: t => copied = t);
        var tableNode = new PluginUiV2Node
        {
            Id = "excel_tbl",
            Type = "table",
            Props = new Dictionary<string, JsonElement>
            {
                ["variant"] = JsonSerializer.SerializeToElement("excel"),
                ["selectableText"] = JsonSerializer.SerializeToElement(true),
                ["horizontalScroll"] = JsonSerializer.SerializeToElement("auto"),
                ["keyField"] = JsonSerializer.SerializeToElement("id")
            },
            Bindings = new Dictionary<string, PluginUiV2Binding>
            {
                ["columns"] = new() { Path = "cols" },
                ["items"] = new() { Path = "rows" }
            }
        };

        var root = renderer.RenderV2(tableNode);
        var window = new Window { Width = 600, Height = 300 };
        window.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        window.Content = root;
        window.Show();
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var grids = root.GetVisualDescendants().OfType<Grid>().Where(g => g.ColumnDefinitions.Count == 3).ToList();
        Assert.Equal(4, grids.Count);
        var headerGrid = grids[0];
        double initialCol1W = headerGrid.ColumnDefinitions[1].ActualWidth;

        // Drag resize handle on column A wider
        var handles = headerGrid.GetVisualDescendants().OfType<Border>()
            .Where(b => b.IsHitTestVisible && b.Cursor?.ToString() == "SizeWestEast").ToList();
        Assert.Equal(3, handles.Count);
        var handlePt = handles[1].TranslatePoint(new Point(3, 12), window)!.Value;
        Avalonia.Headless.HeadlessWindowExtensions.MouseDown(window, handlePt, Avalonia.Input.MouseButton.Left);
        Avalonia.Headless.HeadlessWindowExtensions.MouseMove(window, handlePt + new Vector(60, 0));
        Avalonia.Headless.HeadlessWindowExtensions.MouseUp(window, handlePt + new Vector(60, 0), Avalonia.Input.MouseButton.Left);
        window.UpdateLayout();
        Assert.True(headerGrid.ColumnDefinitions[1].ActualWidth > initialCol1W + 40,
            $"Expected resized col width > {initialCol1W + 40}, got {headerGrid.ColumnDefinitions[1].ActualWidth}");
        Assert.Equal(headerGrid.ColumnDefinitions[1].ActualWidth, grids[1].ColumnDefinitions[1].ActualWidth, precision: 1);

        // Double-click resize handle on column A to auto-fit content width
        double afterDragW = headerGrid.ColumnDefinitions[1].ActualWidth;
        var dblPt = handles[1].TranslatePoint(new Point(3, 12), window)!.Value;
        Avalonia.Headless.HeadlessWindowExtensions.MouseDown(window, dblPt, Avalonia.Input.MouseButton.Left);
        Avalonia.Headless.HeadlessWindowExtensions.MouseUp(window, dblPt, Avalonia.Input.MouseButton.Left);
        Avalonia.Headless.HeadlessWindowExtensions.MouseDown(window, dblPt, Avalonia.Input.MouseButton.Left);
        Avalonia.Headless.HeadlessWindowExtensions.MouseUp(window, dblPt, Avalonia.Input.MouseButton.Left);
        window.UpdateLayout();
        Assert.NotEqual(afterDragW, headerGrid.ColumnDefinitions[1].ActualWidth);
        Assert.Equal(headerGrid.ColumnDefinitions[1].ActualWidth, grids[1].ColumnDefinitions[1].ActualWidth, precision: 1);

        // Drag multi-cell selection across (0,1)->(1,2) and verify auto TSV copy
        var row0Col1 = grids[1].Children.OfType<Border>().First(b => Grid.GetColumn(b) == 1);
        var row1Col2 = grids[2].Children.OfType<Border>().First(b => Grid.GetColumn(b) == 2);
        var pStart = row0Col1.TranslatePoint(new Point(16, 12), window)!.Value;
        var pEnd = row1Col2.TranslatePoint(new Point(16, 12), window)!.Value;
        Avalonia.Headless.HeadlessWindowExtensions.MouseDown(window, pStart, Avalonia.Input.MouseButton.Left);
        Avalonia.Headless.HeadlessWindowExtensions.MouseMove(window, pEnd);
        Avalonia.Headless.HeadlessWindowExtensions.MouseUp(window, pEnd, Avalonia.Input.MouseButton.Left);
        Assert.Equal("部门\t负责人\n企业绩效产品部超长名称测试\t张三", copied);
        window.Close();
    }
}
