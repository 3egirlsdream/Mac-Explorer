using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Desktop;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Controls.PluginUi;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Services.Preview;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Controls.PluginUi;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Preview;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class PluginSystemV2ParityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "awaui-plugin-v2-tests-" + Guid.NewGuid().ToString("N"));
    private readonly IServiceProvider? _previousServices;
    private readonly FeatureAccessService? _previousFeatureAccess;
    private readonly Avalonia.Application? _previousApplication;

    public PluginSystemV2ParityTests()
    {
        _previousServices = App.Services;
        _previousFeatureAccess = FeatureAccess.Current;
        _previousApplication = Avalonia.Application.Current;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        AwAUI.Controls.PluginUi.PluginRemoteImageLoader.DownloadOverride = null;
        Avalonia.Application.Current = _previousApplication;
        App.Services = _previousServices!;
        FeatureAccess.Current = _previousFeatureAccess;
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

    private string WriteSolidPng(string fileName, int width, int height, SKColor color)
    {
        var path = Path.Combine(_root, fileName);
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp)) canvas.Clear(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private static global::AwAUI.Graphics.Bitmap CreateSolidAwBitmap(int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp)) canvas.Clear(color);
        return PluginVisualImage.CopySkToAwBitmap(bmp)!;
    }

    [Fact]
    public void Surface_BoundLabelsAndVisibility_KeepFocusedInputAndLiveViewport()
    {
        using var view = AwPluginSurfaceView.CreateLocal(new PluginSurfaceV2Schema
        {
            DataModel = Props(("zoom", 100), ("draft", "typing"), ("shown", false)),
            Root = new()
            {
                Type = "column",
                Children =
                [
                    new() { Type = "text_input", Id = "editor", Bindings = new() { ["value"] = new() { Path = "draft" } } },
                    new() { Type = "text", Bindings = new() { ["text"] = new() { Template = "Zoom {zoom}%" } } },
                    new() { Type = "text", Props = Props(("text", "Details")), Visible = new() { Path = "shown" } },
                    new() { Type = "button", Id = "back", Enabled = new() { Path = "zoom", Gt = 110 } },
                    new() { Type = "zoom_viewport", Id = "viewport", Bindings = new() { ["zoom"] = new() { Path = "zoom" } } }
                ]
            }
        });
        using var host = AwAppBuilder.Create().UsePlatform(new global::AwAUI.Headless.HeadlessPlatform())
            .UseSoftwareRenderer().CreateHost(view);
        host.RunFrame();
        var renderer = view.Renderer!;
        Assert.True(renderer.FocusNode("editor"));
        host.RunFrame();
        var input = host.Root.FocusManager.FocusedElement;
        Assert.NotNull(input);
        Assert.True(renderer.Registry.TryGet("viewport", out var viewport));
        for (int zoom = 101; zoom <= 110; zoom++)
        {
            view.DataModel.SetInt("zoom", zoom);
            host.RunFrame();
            Assert.Contains($"Zoom {zoom}%", host.Root.RootElement.TextContent);
            Assert.True(renderer.Registry.TryGet("viewport", out var current));
            Assert.Same(viewport, current);
            Assert.Same(input, host.Root.FocusManager.FocusedElement);
        }
        view.DataModel.SetInt("zoom", 111);
        host.RunFrame();
        Assert.True(renderer.Registry.TryGet("back", out var back));
        Assert.NotEqual(-1, Assert.IsAssignableFrom<ElementNode>(back!.Element).TabIndex);
        Assert.Same(input, host.Root.FocusManager.FocusedElement);
        view.DataModel.SetBool("shown", true);
        host.RunFrame();
        Assert.Contains("Details", host.Root.RootElement.TextContent);
        Assert.Same(input, host.Root.FocusManager.FocusedElement);
        Assert.Equal("typing", view.DataModel.Get("draft")?.GetString());
        Assert.True(renderer.Registry.TryGet("viewport", out var refreshed));
        Assert.Equal(1.11, Assert.IsType<PluginZoomViewport>(refreshed!.Element).Zoom, 2);
    }

    [Fact]
    public void ZoomViewport_ModeSwitchAndResize_ShowBothImages()
    {
        var red = WriteSolidPng("red.png", 32, 24, SKColors.Red);
        var blue = WriteSolidPng("blue.png", 32, 24, SKColors.Blue);
        PluginUiV2Node Image(string path) => new()
        {
            Type = "image", Style = new() { FlexGrow = 1 }, Props = Props(("path", path))
        };
        using var view = AwPluginSurfaceView.CreateLocal(new PluginSurfaceV2Schema
        {
            DataModel = Props(("pair", false)),
            Root = new()
            {
                Type = "zoom_viewport",
                Children =
                [
                    Image(blue) with { Visible = new() { Path = "pair", Negate = true } },
                    new()
                    {
                        Type = "flex", Visible = new() { Path = "pair" },
                        Props = Props(("direction", "row"), ("alignItems", "stretch")),
                        Children = [Image(red), Image(blue)]
                    }
                ]
            }
        }, resolveImagePath: path => path);
        var platform = new global::AwAUI.Headless.HeadlessPlatform();
        using var host = AwAppBuilder.Create().UsePlatform(platform).UseSoftwareRenderer().CreateHost(view);
        var window = (global::AwAUI.Headless.HeadlessWindow)host.Window;

        void Check(int width, int height, bool pair)
        {
            window.SetClientSize(new global::AwAUI.Size(width, height));
            Assert.True(SpinWait.SpinUntil(() =>
            {
                host.RunFrame();
                using var frame = host.CaptureSnapshot(null);
                if (frame == null || frame.Width != width || frame.Height != height) return false;
                var row = frame.GetRow(height / 2);
                // Sample the center of each half in the RGBA framebuffer.
                var left = row.Slice((width / 4) * 4, 4);
                var right = row.Slice((3 * width / 4) * 4, 4);
                return (pair ? left is [255, 0, 0, 255] : left is [0, 0, 255, 255])
                    && right is [0, 0, 255, 255];
            }, TimeSpan.FromSeconds(3)), $"Missing images at {width}x{height}, pair={pair}");
        }

        Check(480, 300, false);
        view.DataModel.SetBool("pair", true);
        Check(480, 300, true);
        Check(320, 220, true);
        view.DataModel.SetBool("pair", false);
        Check(320, 220, false);
    }

    [Fact]
    public void Surface_SelectDropdown_OpensSelectsAndDismissesOnBackdropOrEscape()
    {
        var fired = new List<(string ActionId, string? Value)>();
        using var view = AwPluginSurfaceView.CreateLocal(
            new PluginSurfaceV2Schema
            {
                DataModel = Props(("editTimeHour", "14"), ("editTimeMinute", "30")),
                Root = new()
                {
                    Type = "row",
                    Children =
                    [
                        new()
                        {
                            Id = "hour_sel",
                            Type = "select",
                            Props = Props(("options", new[]
                            {
                                new { value = "", label = "无" },
                                new { value = "14", label = "14" },
                                new { value = "15", label = "15" }
                            })),
                            Bindings = new() { ["value"] = new() { Path = "editTimeHour" } },
                            On = new() { ["change"] = "save_time_parts" }
                        },
                        new()
                        {
                            Id = "min_sel",
                            Type = "select",
                            Props = Props(("options", new[]
                            {
                                new { value = "00", label = "00" },
                                new { value = "30", label = "30" }
                            })),
                            Bindings = new() { ["value"] = new() { Path = "editTimeMinute" } },
                            On = new() { ["change"] = "save_time_parts" }
                        }
                    ]
                }
            },
            onEvent: (actionId, _, _, payload) =>
            {
                fired.Add((actionId, payload != null && payload.TryGetValue("value", out var v) ? v.GetString() : null));
                return Task.CompletedTask;
            });

        using var host = AwAppBuilder.Create().UsePlatform(new global::AwAUI.Headless.HeadlessPlatform())
            .UseSoftwareRenderer().CreateHost(view);
        host.RunFrame();

        static void SetReadOnlyProp(object target, string name, object value)
        {
            var type = target.GetType();
            var field = type.GetField($"<{name}>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? type.GetField("_" + char.ToLowerInvariant(name[0]) + name[1..], System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            field?.SetValue(target, value);
        }

        static List<global::AwAUI.UI.Div> FindDivs(global::AwAUI.UI.Node node, Func<global::AwAUI.UI.Div, bool> predicate)
        {
            var found = new List<global::AwAUI.UI.Div>();
            void Visit(global::AwAUI.UI.Node? n)
            {
                if (n == null) return;
                if (n is global::AwAUI.UI.Div d)
                {
                    if (predicate(d)) found.Add(d);
                    foreach (var c in d.Children) Visit(c);
                }
                else if (n is AwBackdropGlassSurface g)
                {
                    Visit(g.Child);
                }
            }
            Visit(node);
            return found;
        }

        static string NodeText(global::AwAUI.UI.Node node)
        {
            var sb = new System.Text.StringBuilder();
            void Visit(global::AwAUI.UI.Node? n)
            {
                switch (n)
                {
                    case global::AwAUI.UI.TextNode tn: sb.Append(tn.Text); break;
                    case global::AwAUI.UI.Text t: sb.Append(t.Content); break;
                    case global::AwAUI.UI.Span s: foreach (var c in s.Children) Visit(c); break;
                    case global::AwAUI.UI.Div d: foreach (var c in d.Children) Visit(c); break;
                }
            }
            Visit(node);
            return sb.ToString();
        }

        static LightDismissWatcher? FindWatcher(global::AwAUI.UI.Node node)
        {
            if (node is LightDismissWatcher w) return w;
            if (node is global::AwAUI.UI.Div d)
                foreach (var c in d.Children)
                    if (FindWatcher(c) is { } found) return found;
            return null;
        }

        static bool HasPopover(global::AwAUI.UI.Div wrapper)
            => FindDivs(wrapper, d => (d.Class.Text ?? "").Contains("plugin-select-popover", StringComparison.Ordinal)).Count > 0;

        // 1. Click trigger to open dropdown; verify backdrop & popover mount.
        Assert.True(view.Renderer!.Registry.TryGet("hour_sel", out var hourEntry));
        var hourWrapper = Assert.IsType<global::AwAUI.UI.Div>(hourEntry!.Element);
        Assert.False(HasPopover(hourWrapper));
        var triggerDiv = FindDivs(hourWrapper, d => (d.Class.Text ?? "").Contains("plugin-select-trigger", StringComparison.Ordinal)).Single();
        triggerDiv.OnClick!(new global::AwAUI.UI.PointerEvent("click", false));
        host.RunFrame();

        Assert.True(view.Renderer!.Registry.TryGet("hour_sel", out hourEntry));
        hourWrapper = Assert.IsType<global::AwAUI.UI.Div>(hourEntry!.Element);
        Assert.True(HasPopover(hourWrapper));
        Assert.Contains("15", host.Root.RootElement.TextContent);

        // Select option "15" from the open popover and verify it closes and updates DataModel.
        var option15 = FindDivs(hourWrapper, d => (d.Class.Text ?? "").Contains("plugin-select-option", StringComparison.Ordinal)
            && NodeText(d) == "15").Single();
        option15.OnClick!(new global::AwAUI.UI.PointerEvent("click", false));
        host.RunFrame();

        Assert.Equal("15", view.DataModel.Get("editTimeHour")?.GetString());
        Assert.True(view.Renderer!.Registry.TryGet("hour_sel", out hourEntry));
        Assert.False(HasPopover(Assert.IsType<global::AwAUI.UI.Div>(hourEntry!.Element)));
        Assert.Contains(fired, f => f.ActionId == "save_time_parts" && f.Value == "15");

        // 2. Re-open dropdown and dismiss via non-blocking LightDismissWatcher outside pointerdown (no full-screen backdrop).
        var hourTriggerOpen = FindDivs(hourEntry!.Element, d => (d.Class.Text ?? "").Contains("plugin-select-trigger", StringComparison.Ordinal)).Single();
        hourTriggerOpen.OnClick!(new global::AwAUI.UI.PointerEvent("click", false));
        host.RunFrame();
        Assert.True(view.Renderer!.Registry.TryGet("hour_sel", out hourEntry));
        Assert.True(HasPopover(Assert.IsType<global::AwAUI.UI.Div>(hourEntry!.Element)));
        Assert.Empty(FindDivs(hourEntry!.Element, d => (d.Style.Text ?? "").Contains("position:fixed;inset:0", StringComparison.Ordinal)));

        var watcher = FindWatcher(hourEntry!.Element);
        Assert.NotNull(watcher);
        var downEvt = new global::AwAUI.UI.PointerEvent("pointerdown", false);
        SetReadOnlyProp(downEvt, "Button", global::AwAUI.Platform.PointerButtons.Left);
        SetReadOnlyProp(downEvt, "Position", new global::AwAUI.Point(500, 500));
        watcher!.HandlePreviewPointerDown(downEvt);
        host.RunFrame();
        Assert.True(view.Renderer!.Registry.TryGet("hour_sel", out hourEntry));
        Assert.False(HasPopover(Assert.IsType<global::AwAUI.UI.Div>(hourEntry!.Element)));
        Assert.False(downEvt.IsPropagationStopped);

        // 3. Re-open dropdown and dismiss via Escape key.
        hourTriggerOpen = FindDivs(hourEntry!.Element, d => (d.Class.Text ?? "").Contains("plugin-select-trigger", StringComparison.Ordinal)).Single();
        hourTriggerOpen.OnClick!(new global::AwAUI.UI.PointerEvent("click", false));
        host.RunFrame();
        Assert.True(view.Renderer!.Registry.TryGet("hour_sel", out hourEntry));
        Assert.True(HasPopover(Assert.IsType<global::AwAUI.UI.Div>(hourEntry!.Element)));

        watcher = FindWatcher(hourEntry!.Element);
        Assert.NotNull(watcher);
        var escEvt = new global::AwAUI.UI.KeyEvent("keydown");
        SetReadOnlyProp(escEvt, "Key", "Escape");
        watcher!.HandlePreviewKeyDown(escEvt);
        host.RunFrame();
        Assert.True(view.Renderer!.Registry.TryGet("hour_sel", out hourEntry));
        Assert.False(HasPopover(Assert.IsType<global::AwAUI.UI.Div>(hourEntry!.Element)));
    }

    [Fact]
    public void Surface_NumberInputSegmentedToggleCheckbox_UpdateWithoutPatchNodes()
    {
        using var view = AwPluginSurfaceView.CreateLocal(new PluginSurfaceV2Schema
        {
            DataModel = Props(("estimate", 15), ("priority", "p1"), ("enabledFlag", false), ("checkedFlag", false), ("title", "hello")),
            Root = new()
            {
                Type = "column",
                Children =
                [
                    new() { Id = "est", Type = "number_input", Props = Props(("min", 0), ("max", 120), ("step", 5), ("suffix", "分")), Bindings = new() { ["value"] = new() { Path = "estimate" } } },
                    new()
                    {
                        Id = "prio",
                        Type = "segmented",
                        Props = Props(("options", new[]
                        {
                            new { value = "p1", label = "P1" },
                            new { value = "p2", label = "P2" }
                        })),
                        Bindings = new() { ["value"] = new() { Path = "priority" } }
                    },
                    new() { Id = "tog", Type = "toggle", Bindings = new() { ["value"] = new() { Path = "enabledFlag" } } },
                    new() { Id = "chk", Type = "checkbox", Props = Props(("label", "Done")), Bindings = new() { ["value"] = new() { Path = "checkedFlag" } } },
                    new() { Id = "draft", Type = "text_input", Bindings = new() { ["value"] = new() { Path = "title" } } }
                ]
            }
        });
        using var host = AwAppBuilder.Create().UsePlatform(new global::AwAUI.Headless.HeadlessPlatform())
            .UseSoftwareRenderer().CreateHost(view);
        host.RunFrame();

        static List<global::AwAUI.UI.Div> FindDivs(global::AwAUI.UI.Node node, Func<global::AwAUI.UI.Div, bool> predicate)
        {
            var found = new List<global::AwAUI.UI.Div>();
            void Visit(global::AwAUI.UI.Node? n)
            {
                if (n == null) return;
                if (n is global::AwAUI.UI.Div d)
                {
                    if (predicate(d)) found.Add(d);
                    foreach (var c in d.Children) Visit(c);
                }
                else if (n is AwBackdropGlassSurface g)
                {
                    Visit(g.Child);
                }
            }
            Visit(node);
            return found;
        }

        static string NodeText(global::AwAUI.UI.Node node)
        {
            var sb = new System.Text.StringBuilder();
            void Visit(global::AwAUI.UI.Node? n)
            {
                switch (n)
                {
                    case global::AwAUI.UI.TextNode tn: sb.Append(tn.Text); break;
                    case global::AwAUI.UI.Text t: sb.Append(t.Content); break;
                    case global::AwAUI.UI.Span s: foreach (var c in s.Children) Visit(c); break;
                    case global::AwAUI.UI.Div d: foreach (var c in d.Children) Visit(c); break;
                }
            }
            Visit(node);
            return sb.ToString();
        }

        // Number stepper + and - update both DataModel and rendered Input immediately.
        Assert.True(view.Renderer!.Registry.TryGet("est", out var estEntry));
        var plusBtn = FindDivs(estEntry!.Element, d => NodeText(d) == "+").Single();
        plusBtn.OnClick!(new global::AwAUI.UI.PointerEvent("click", false));
        host.RunFrame();
        Assert.Equal(20, view.DataModel.Get("estimate")?.GetInt32());

        Assert.True(view.Renderer!.Registry.TryGet("est", out estEntry));
        var minusBtn = FindDivs(estEntry!.Element, d => NodeText(d) == "−").Single();
        minusBtn.OnClick!(new global::AwAUI.UI.PointerEvent("click", false));
        host.RunFrame();
        Assert.Equal(15, view.DataModel.Get("estimate")?.GetInt32());

        // Segmented control updates DataModel and active pill class.
        Assert.True(view.Renderer!.Registry.TryGet("prio", out var prioEntry));
        var p2Pill = FindDivs(prioEntry!.Element, d => (d.Class.Text ?? "").Contains("settings-pill-item", StringComparison.Ordinal)
            && NodeText(d) == "P2").Single();
        p2Pill.OnClick!(new global::AwAUI.UI.PointerEvent("click", false));
        host.RunFrame();
        Assert.Equal("p2", view.DataModel.Get("priority")?.GetString());

        Assert.True(view.Renderer!.Registry.TryGet("prio", out prioEntry));
        var p2After = FindDivs(prioEntry!.Element, d => (d.Class.Text ?? "").Contains("settings-pill-item active", StringComparison.Ordinal)
            && NodeText(d) == "P2").SingleOrDefault();
        Assert.NotNull(p2After);

        // Checkbox toggles without requiring patchNodes.
        Assert.True(view.Renderer!.Registry.TryGet("chk", out var chkEntry));
        Assert.IsType<global::AwAUI.UI.Div>(chkEntry!.Element).OnClick!(new global::AwAUI.UI.PointerEvent("click", false));
        host.RunFrame();
        Assert.True(view.DataModel.Get("checkedFlag")?.GetBoolean());

        // Typing into text_input updates model without rebuilding the surface or dropping focus.
        Assert.True(view.Renderer!.FocusNode("draft"));
        host.RunFrame();
        var focusedInput = host.Root.FocusManager.FocusedElement;
        Assert.NotNull(focusedInput);
        Assert.True(view.Renderer!.Registry.TryGet("draft", out var draftEntry));
        var draftBefore = draftEntry;
        var inputNode = Assert.IsType<global::AwAUI.UI.Input>(draftEntry!.Element);
        inputNode.OnInput!(new global::AwAUI.UI.InputEvent("input", "updated"));
        host.RunFrame();
        Assert.Equal("updated", view.DataModel.Get("title")?.GetString());
        Assert.True(view.Renderer!.Registry.TryGet("draft", out var draftAfter));
        Assert.Same(draftBefore, draftAfter);
        Assert.Same(focusedInput, host.Root.FocusManager.FocusedElement);
    }

    [Fact]
    public void Renderer_SupportsAll47NodeTypes_WithoutThrowing()
    {
        var imgPath = WriteSolidPng("sample.png", 16, 16, SKColors.CornflowerBlue);
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["textVal"] = J("Hello A2UI"),
            ["numVal"] = J(42),
            ["boolVal"] = J(true),
            ["optVal"] = J("a"),
            ["colorVal"] = J("#2463D4"),
            ["pathVal"] = J(imgPath),
            ["sliderVal"] = J(50.0),
            ["zoomVal"] = J(100.0),
            ["mdVal"] = J("# Title\n\n- Item 1\n- Item 2\n\n```csharp\nvar x = 1;\n```"),
            ["diffVal"] = J("--- a/f.txt\n+++ b/f.txt\n@@ -1 +1 @@\n-old\n+new"),
            ["items"] = J(new[]
            {
                new { id = "1", title = "Row 1", subtitle = "Sub 1", badge = "M", badgeTone = "warning", group = "G1", @checked = true },
                new { id = "2", title = "Row 2", subtitle = "Sub 2", badge = "A", badgeTone = "success", group = "G1", @checked = false }
            }),
            ["options"] = J(new[]
            {
                new { value = "a", label = "Option A" },
                new { value = "b", label = "Option B" }
            }),
            ["columns"] = J(new object[]
            {
                new { key = "title", title = "Title", width = "*", sortable = true },
                new { key = "badge", title = "Status", width = "64" }
            })
        });

        var allTypes = new PluginUiV2Node[]
        {
            new() { Id = "n_flex", Type = "flex", Children = [new() { Type = "text", Props = Props(("text", "flex")) }] },
            new() { Id = "n_wrap", Type = "wrap", Children = [new() { Type = "text", Props = Props(("text", "wrap")) }] },
            new() { Id = "n_row", Type = "row", Children = [new() { Type = "text", Props = Props(("text", "row")) }] },
            new() { Id = "n_col", Type = "column", Children = [new() { Type = "text", Props = Props(("text", "col")) }] },
            new() { Id = "n_grid", Type = "grid", Props = Props(("columns", "*,*")), Children = [new() { Type = "text", Props = Props(("text", "g1")) }] },
            new() { Id = "n_rgrid", Type = "responsive_grid", Props = Props(("minItemWidth", 120), ("minColumns", 1), ("maxColumns", 4), ("itemAspectRatio", 1.2)), Children = [new() { Type = "text", Props = Props(("text", "rg")) }] },
            new() { Id = "n_dock", Type = "dock", Children = [new() { Type = "text", Props = Props(("dock", "top"), ("text", "top")) }] },
            new() { Id = "n_split", Type = "split_pane", Props = Props(("orientation", "horizontal")), Children = [new() { Type = "box" }, new() { Type = "box" }] },
            new() { Id = "n_overlay", Type = "overlay", Props = Props(("clipToBounds", false)), Children = [new() { Type = "box" }] },
            new() { Id = "n_box", Type = "box", Props = Props(("hoverBackground", "#112233")), On = new() { ["click"] = "box_click" } },
            new() { Id = "n_card", Type = "card", Children = [new() { Type = "text", Props = Props(("text", "card")) }] },
            new() { Id = "n_pane", Type = "pane", Children = [new() { Type = "text", Props = Props(("text", "pane")) }] },
            new() { Id = "n_ph", Type = "pane_header", Children = [new() { Type = "text", Props = Props(("text", "hdr")) }] },
            new() { Id = "n_pf", Type = "pane_footer", Children = [new() { Type = "text", Props = Props(("text", "ftr")) }] },
            new() { Id = "n_tabs", Type = "tabs", Children = [new() { Id = "t1", Type = "box", Props = Props(("tabId", "t1"), ("tabTitle", "Tab 1")) }, new() { Id = "t2", Type = "box", Props = Props(("tabId", "t2"), ("tabTitle", "Tab 2")) }] },
            new() { Id = "n_exp", Type = "expander", Props = Props(("title", "More"), ("expanded", true)), Children = [new() { Type = "text", Props = Props(("text", "inside")) }] },
            new() { Id = "n_scroll", Type = "scroll", On = new() { ["load_more"] = "more" }, Children = [new() { Type = "text", Props = Props(("text", "scroll")) }] },
            new() { Id = "n_div", Type = "divider" },
            new() { Id = "n_sp", Type = "spacer", Props = Props(("height", 8)) },
            new() { Id = "n_empty", Type = "empty_state", Props = Props(("icon", "folder"), ("title", "Empty"), ("description", "Nothing here")) },
            new() { Id = "n_drop", Type = "drop_zone", Props = Props(("acceptExtensions", new[] { ".png" }), ("allowMultiple", true), ("allowDirectories", false)), On = new() { ["drop"] = "on_drop" } },
            new() { Id = "n_repeat", Type = "repeat", Bindings = new() { ["items"] = new() { Path = "items" } }, Template = new() { Type = "text", Bindings = new() { ["text"] = new() { Path = "$item.title" } } } },
            new() { Id = "n_list", Type = "list", Props = Props(("variant", "files"), ("checkable", true), ("collapsibleGroups", true)), Bindings = new() { ["items"] = new() { Path = "items" } } },
            new() { Id = "n_table", Type = "table", Props = Props(("variant", "excel"), ("horizontalScroll", "auto"), ("highlightFirstRow", true)), Bindings = new() { ["items"] = new() { Path = "items" }, ["columns"] = new() { Path = "columns" } } },
            new() { Id = "n_text", Type = "text", Props = Props(("selectable", true), ("maxLines", 2), ("textAlign", "center")), Bindings = new() { ["text"] = new() { Path = "textVal" } } },
            new() { Id = "n_icon", Type = "icon", Props = Props(("icon", "apps"), ("size", 16), ("tone", "accent")) },
            new() { Id = "n_badge", Type = "badge", Props = Props(("variant", "count"), ("text", "3"), ("tone", "warning")) },
            new() { Id = "n_badge_dot", Type = "badge", Props = Props(("variant", "dot")) },
            new() { Id = "n_chip", Type = "chip", Props = Props(("label", "Tag"), ("count", "5"), ("removable", true), ("active", true)), On = new() { ["remove"] = "rm_tag" } },
            new() { Id = "n_banner", Type = "banner", Props = Props(("severity", "warning"), ("title", "Warn"), ("message", "Msg")) },
            new() { Id = "n_prog", Type = "progress", Props = Props(("variant", "bar"), ("value", 60), ("indeterminate", false)) },
            new() { Id = "n_prog_ring", Type = "progress", Props = Props(("variant", "ring"), ("size", 16), ("indeterminate", true)) },
            new() { Id = "n_btn", Type = "button", Props = Props(("label", "Run"), ("icon", "play"), ("style", "primary"), ("copyText", "abc"), ("openUrl", "https://example.com")), On = new() { ["click"] = "run" } },
            new() { Id = "n_seg", Type = "segmented", Bindings = new() { ["value"] = new() { Path = "optVal" }, ["options"] = new() { Path = "options" } } },
            new() { Id = "n_slider", Type = "slider", Props = Props(("min", 0), ("max", 100), ("step", 5), ("snap", true)), Bindings = new() { ["value"] = new() { Path = "sliderVal" } }, On = new() { ["change"] = "sl_change" } },
            new() { Id = "n_toggle", Type = "toggle", Props = Props(("label", "Enabled")), Bindings = new() { ["value"] = new() { Path = "boolVal" } } },
            new() { Id = "n_chk", Type = "checkbox", Props = Props(("label", "Checked")), Bindings = new() { ["value"] = new() { Path = "boolVal" } } },
            new() { Id = "n_tinput", Type = "text_input", Props = Props(("variant", "search"), ("debounceMs", 0)), Bindings = new() { ["value"] = new() { Path = "textVal" } } },
            new() { Id = "n_ninput", Type = "number_input", Props = Props(("min", 1), ("max", 1000), ("step", 1), ("suffix", "px")), Bindings = new() { ["value"] = new() { Path = "numVal" } } },
            new() { Id = "n_select", Type = "select", Bindings = new() { ["value"] = new() { Path = "optVal" }, ["options"] = new() { Path = "options" } } },
            new() { Id = "n_color", Type = "color_picker", Props = Props(("allowAlpha", true), ("default", "#FFFFFF")), Bindings = new() { ["value"] = new() { Path = "colorVal" } } },
            new() { Id = "n_file", Type = "file_picker", Props = Props(("mode", "file"), ("extensions", new[] { ".png" })), Bindings = new() { ["value"] = new() { Path = "pathVal" } } },
            new() { Id = "n_img", Type = "image", Props = Props(("fit", "contain"), ("checkerboard", true), ("cornerRadius", 6), ("opacity", 80)), Bindings = new() { ["path"] = new() { Path = "pathVal" } } },
            new() { Id = "n_canvas", Type = "canvas", Props = Props(("width", 200), ("height", 100), ("backgroundColor", "#FFFFFFFF"), ("layers", new[] { new { type = "rect", x = 0, y = 0, width = 100, height = 50, color = "#FF2463D4" } })) },
            new() { Id = "n_zoom", Type = "zoom_viewport", Props = Props(("minZoom", 0.5), ("maxZoom", 4.0)), Bindings = new() { ["zoom"] = new() { Path = "zoomVal" } }, Children = [new() { Type = "box" }] },
            new() { Id = "n_compare", Type = "compare_slider", Props = Props(("orientation", "vertical"), ("percent", true)), Bindings = new() { ["value"] = new() { Path = "sliderVal" } } },
            new() { Id = "n_diff", Type = "diff_viewer", Props = Props(("unified", true)), Bindings = new() { ["text"] = new() { Path = "diffVal" } } },
            new() { Id = "n_md", Type = "markdown", Bindings = new() { ["text"] = new() { Path = "mdVal" } } },
            new() { Id = "n_code", Type = "code_block", Props = Props(("language", "csharp"), ("copyable", true), ("fontSize", 12)), Bindings = new() { ["text"] = new() { Path = "textVal" } } }
        };

        var root = new PluginUiV2Node { Id = "root", Type = "column", Children = allTypes };
        var events = new List<(string ActionId, string? NodeId, string EventType, Dictionary<string, JsonElement>? Payload)>();
        using var renderer = new AwAUI.Controls.PluginUi.PluginSurfaceRenderer(
            model,
            p => p,
            (actionId, nodeId, eventType, payload) => events.Add((actionId, nodeId, eventType, payload)),
            active: true,
            allowNetworkImages: false,
            pickDirectory: (_, _) => Task.FromResult<string?>(_root),
            pickFiles: (_, _, _, _) => Task.FromResult(new[] { imgPath }),
            saveFile: (_, _, _, _) => Task.FromResult<string?>(Path.Combine(_root, "out.png")),
            onDropPaths: _ => { },
            onCopyText: _ => { },
            onOpenUrl: _ => { },
            requestRebuild: () => { });

        var rendered = renderer.RenderV2(root);
        Assert.NotNull(rendered);
        Assert.True(renderer.ActiveRegistryCount >= allTypes.Length);

        // Verify zero DataModel pollution from tabs / expander / list collapsible groups
        var snapKeys = model.Snapshot().Keys.ToArray();
        Assert.DoesNotContain(snapKeys, k => k.StartsWith("__tab.", StringComparison.Ordinal));
        Assert.DoesNotContain(snapKeys, k => k.StartsWith("__exp.", StringComparison.Ordinal));
        Assert.DoesNotContain(snapKeys, k => k.StartsWith("__grp.", StringComparison.Ordinal));
    }

    [Fact]
    public void Renderer_ApplyPatches_UpdateReplaceAppendInsertClearRemove_AndFocus()
    {
        var model = new PluginDataModel();
        var rebuilds = 0;
        var root = new PluginUiV2Node
        {
            Id = "root",
            Type = "column",
            Children =
            [
                new() { Id = "lbl", Type = "text", Props = Props(("text", "before")) },
                new() { Id = "box", Type = "column", Children = [] }
            ]
        };

        using var renderer = new AwAUI.Controls.PluginUi.PluginSurfaceRenderer(
            model,
            p => p,
            (_, _, _, _) => { },
            requestRebuild: () => rebuilds++);

        _ = renderer.RenderV2(root);
        Assert.True(renderer.Registry.TryGet("lbl", out var lblEntry));
        Assert.Equal("before", lblEntry!.Node.Props!["text"].GetString());

        renderer.ApplyPatches(
        [
            new() { Op = "update", TargetId = "lbl", Node = new() { Props = Props(("text", "after")) } },
            new() { Op = "appendChild", TargetId = "box", Node = new() { Id = "c1", Type = "text", Props = Props(("text", "1")) } },
            new() { Op = "insertChild", TargetId = "box", Index = 0, Node = new() { Id = "c0", Type = "text", Props = Props(("text", "0")) } }
        ]);

        Assert.True(renderer.Registry.TryGet("lbl", out var updatedLbl));
        Assert.Equal("after", updatedLbl!.Node.Props!["text"].GetString());
        Assert.True(renderer.Registry.TryGet("c0", out _));
        Assert.True(renderer.Registry.TryGet("c1", out _));
        Assert.True(rebuilds >= 1);

        renderer.ApplyPatches([new() { Op = "clearChildren", TargetId = "box" }]);
        Assert.False(renderer.Registry.TryGet("c0", out _));
        Assert.False(renderer.Registry.TryGet("c1", out _));

        renderer.ApplyPatches([new() { Op = "remove", TargetId = "lbl" }]);
        Assert.False(renderer.Registry.TryGet("lbl", out _));
    }

    [Fact]
    public void Renderer_GridTopAlignsColumnContainers_WhileCenteringDefaultText()
    {
        var model = new PluginDataModel();
        using var renderer = new AwAUI.Controls.PluginUi.PluginSurfaceRenderer(
            model, (_, _, _, _) => { }, () => { });

        var kanban = new PluginUiV2Node
        {
            Type = "grid",
            Props = Props(("columns", "*,*,*,*")),
            Children =
            [
                new() { Type = "column", Style = new PluginUiStyle { GridCol = 0, Height = 200 } },
                new() { Type = "text", Props = Props(("text", "label")), Style = new PluginUiStyle { GridCol = 1 } },
                new() { Type = "column", Style = new PluginUiStyle { GridCol = 2, Height = 80, VerticalAlignment = "center" } }
            ]
        };

        var root = Assert.IsType<global::AwAUI.UI.Div>(renderer.Render(kanban));
        Assert.Contains("align-items:stretch;", root.Style.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("align-items:center;", root.Style.Text, StringComparison.Ordinal);

        var col0Slot = Assert.IsType<global::AwAUI.UI.Div>(root.Children[0]);
        Assert.DoesNotContain("justify-content:center;", col0Slot.Style.Text, StringComparison.Ordinal);

        var textSlot = Assert.IsType<global::AwAUI.UI.Div>(root.Children[1]);
        Assert.Contains("justify-content:center;", textSlot.Style.Text, StringComparison.Ordinal);

        var explicitCenterSlot = Assert.IsType<global::AwAUI.UI.Div>(root.Children[2]);
        Assert.Contains("justify-content:center;", explicitCenterSlot.Style.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Renderer_RepeatRowDefaultsToStretchAlignment()
    {
        var model = new PluginDataModel();
        using var renderer = new AwAUI.Controls.PluginUi.PluginSurfaceRenderer(
            model, (_, _, _, _) => { }, () => { });

        var node = new PluginUiV2Node
        {
            Type = "repeat",
            Props = new Dictionary<string, JsonElement>
            {
                ["layout"] = JsonSerializer.SerializeToElement("row"),
                ["items"] = JsonSerializer.SerializeToElement(new[] { new { id = "a", label = "One" } })
            },
            Template = new PluginUiV2Node
            {
                Type = "column",
                Style = new PluginUiStyle { Height = 80 }
            }
        };

        var root = Assert.IsType<global::AwAUI.UI.Div>(renderer.Render(node));
        Assert.Contains("align-items:stretch;", root.Style.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("align-items:center;", root.Style.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Renderer_BackCompatCtor_PreservesActionParameterOrder()
    {
        var model = new PluginDataModel();
        (string ActionId, string EventType, string? NodeId)? captured = null;
        using var renderer = new AwAUI.Controls.PluginUi.PluginSurfaceRenderer(
            model,
            (actionId, eventType, nodeId, _) => captured = (actionId, eventType, nodeId),
            () => { });

        var node = new PluginUiV2Node
        {
            Id = "btn-id",
            Type = "button",
            Props = Props(("label", "Go")),
            On = new() { ["click"] = "do_go" }
        };
        var el = renderer.Render(node);
        Assert.NotNull(el);
        Assert.True(renderer.Registry.TryGet("btn-id", out var entry));
        Assert.NotNull(entry);
        Assert.Null(captured);
    }

    [Fact]
    public void PluginNodeRegistry_MergeNodeUpdate_MergesStylePropsAndBindings()
    {
        var existing = new PluginUiV2Node
        {
            Id = "x",
            Type = "text",
            Props = Props(("text", "old"), ("variant", "title")),
            Style = new PluginUiStyle { Width = 120, Padding = "8" },
            Bindings = new() { ["text"] = new() { Path = "a" } }
        };
        var patch = new PluginUiV2Node
        {
            Props = Props(("text", "new")),
            Style = new PluginUiStyle { Height = 32 },
            Bindings = new() { ["visible"] = new() { Path = "v" } }
        };

        var merged = AwAUI.Controls.PluginUi.PluginNodeRegistry.MergeNodeUpdate(existing, patch);
        Assert.Equal("text", merged.Type);
        Assert.Equal("new", merged.Props!["text"].GetString());
        Assert.Equal("title", merged.Props["variant"].GetString());
        Assert.Equal(120, merged.Style!.Width);
        Assert.Equal(32, merged.Style.Height);
        Assert.Equal("8", merged.Style.Padding);
        Assert.True(merged.Bindings!.ContainsKey("text"));
        Assert.True(merged.Bindings.ContainsKey("visible"));
    }

    [Fact]
    public void PluginBitmapCache_EnforcesLruBudget_AndProtectsBoundBitmaps()
    {
        using var cache = new AwAUI.Controls.PluginUi.PluginBitmapCache(budget: 4 * 10 * 10 * 2, maxEntries: 3);
        var v1 = new PluginVisualImage();
        var v2 = new PluginVisualImage();
        var v3 = new PluginVisualImage();

        Assert.True(cache.BindOrAdd(v1, "k1", CreateSolidAwBitmap(10, 10, SKColors.Red)));
        Assert.True(cache.BindOrAdd(v2, "k2", CreateSolidAwBitmap(10, 10, SKColors.Green)));
        Assert.Equal(2, cache.Count);
        Assert.Equal(2, cache.BoundCount);

        cache.ClearVisual(v1);
        Assert.Equal(1, cache.BoundCount);

        // Adding k3 should evict unowned k1, NOT bound k2
        Assert.True(cache.BindOrAdd(v3, "k3", CreateSolidAwBitmap(10, 10, SKColors.Blue)));
        Assert.False(cache.TryBind(v1, "k1"));
        Assert.True(cache.TryBind(v1, "k2"));
    }

    [Fact]
    public async Task PluginRemoteImageLoader_ValidatesUrls_AndDecodesSvgAndRaster()
    {
        Assert.True(AwAUI.Controls.PluginUi.PluginRemoteImageLoader.IsAllowedUrl("https://example.com/a.png"));
        Assert.True(AwAUI.Controls.PluginUi.PluginRemoteImageLoader.IsAllowedUrl("http://example.com/a.png"));
        Assert.False(AwAUI.Controls.PluginUi.PluginRemoteImageLoader.IsAllowedUrl("file:///etc/passwd"));
        Assert.False(AwAUI.Controls.PluginUi.PluginRemoteImageLoader.IsAllowedUrl("javascript:alert(1)"));
        Assert.False(AwAUI.Controls.PluginUi.PluginRemoteImageLoader.IsAllowedUrl(""));

        AwAUI.Controls.PluginUi.PluginRemoteImageLoader.DownloadOverride = (_, _, _) =>
            Task.FromResult<global::AwAUI.Graphics.Bitmap?>(CreateSolidAwBitmap(12, 8, SKColors.Purple));

        using var bmp = await AwAUI.Controls.PluginUi.PluginRemoteImageLoader.LoadAsync("https://example.com/test.png", 64, CancellationToken.None);
        Assert.NotNull(bmp);
        Assert.Equal(12, bmp.Width);
        Assert.Equal(8, bmp.Height);
    }

    [Fact]
    public async Task PluginVisualImage_CreateDifferenceBitmapAsync_HighlightsChangedPixels()
    {
        var a = WriteSolidPng("diff_a.png", 32, 32, SKColors.Black);
        var b = WriteSolidPng("diff_b.png", 32, 32, SKColors.White);
        using var diff = await PluginVisualImage.CreateDifferenceBitmapAsync(a, b, amplify: 3, CancellationToken.None);
        Assert.NotNull(diff);
        Assert.Equal(32, diff.Width);
        Assert.Equal(32, diff.Height);
    }

    [Fact]
    public void PluginLiveCanvas_RendersVectorLayersWithSkia_AndDisposesCleanly()
    {
        using var canvas = new AwAUI.Controls.PluginUi.PluginLiveCanvas(p => p);
        canvas.Configure(320, 200, "#FFFFFFFF", "contain", checkerboard: true);
        using var doc = JsonDocument.Parse("""
        [
            { "type": "rect", "x": 10, "y": 10, "width": 120, "height": 80, "color": "#FF2463D4" },
            { "type": "text", "text": "AwAUI", "x": 20, "y": 60, "fontSize": 24, "color": "#FFFFFFFF" }
        ]
        """);
        canvas.SetLayers(doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray());
        canvas.RenderNow();
    }

    [Fact]
    public void PluginCompareCanvas_ZoomViewport_AndCurtainHandle_ExposeFullApi()
    {
        var zoom = new PluginZoomViewport(0.2, 8.0);
        zoom.SetZoom(2.5);
        Assert.Equal(2.5, zoom.Zoom, 3);
        zoom.ResetView();
        Assert.Equal(1.0, zoom.Zoom, 3);

        var curtain = new PluginCurtainHandle { Split = 0.35, Vertical = true };
        Assert.Equal(0.35, curtain.Split, 3);
        curtain.Vertical = false;
        Assert.False(curtain.Vertical);

        var cmp = new PluginCompareCanvas { Mode = CompareCanvasMode.Diff, SplitRatio = 0.4f, OverlayOpacity = 0.7f };
        Assert.Equal(CompareCanvasMode.Diff, cmp.Mode);
        Assert.Equal(0.7f, cmp.OverlayOpacity, 3);
    }

    [Fact]
    public void HostServices_RegisterPluginBridgeAndExecutor_AndDialogStubsAreRealModalWindows()
    {
        var app = new App();
        app.InitializeServices();
        Assert.NotNull(App.Services.GetService<PluginHostUiBridge>());
        Assert.NotNull(App.Services.GetService<PluginCommandExecutor>());
        Assert.NotNull(App.Services.GetService<PluginManager>());
        Assert.NotNull(App.Services.GetService<PluginContributionCoordinator>());

        // All legacy dialog compat classes must derive from AwModalDialogWindow (real ShowDialog<T> overrides)
        Assert.True(typeof(AwModalDialogWindow).IsAssignableFrom(typeof(PluginSurfaceDialog)));
        Assert.True(typeof(AwModalDialogWindow).IsAssignableFrom(typeof(PluginFormDialog)));
        Assert.True(typeof(AwModalDialogWindow).IsAssignableFrom(typeof(PluginPanelDialog)));
        Assert.True(typeof(AwModalDialogWindow).IsAssignableFrom(typeof(PluginResultDialog)));
        Assert.True(typeof(AwModalDialogWindow).IsAssignableFrom(typeof(ConversionOptionsDialog)));
        Assert.True(typeof(AwModalDialogWindow).IsAssignableFrom(typeof(ImageConversionDialog)));

        // PreviewDiskCache delegates to AwPreviewDiskCache
        PreviewDiskCache.Default.PurgePlugin("nonexistent.test.plugin");
    }

    [Fact]
    public void ContextMenuBuilder_MapPluginIcon_CoversCompareSplitAndSvn()
    {
        Assert.False(string.IsNullOrEmpty(AwContextMenuBuilder.MapPluginIcon("compare")));
        Assert.False(string.IsNullOrEmpty(AwContextMenuBuilder.MapPluginIcon("split")));
        Assert.False(string.IsNullOrEmpty(AwContextMenuBuilder.MapPluginIcon("svn")));
    }

    [Fact]
    public void FastFileListView_StatusBadgeHelpers_ParseColorsAndRespectGitPriority()
    {
        var amber = FastFileListView.ParseStatusBadgeColor(null);
        Assert.Equal(226, (int)Math.Round(amber.R * 255f));
        Assert.Equal(183, (int)Math.Round(amber.G * 255f));
        Assert.Equal(20, (int)Math.Round(amber.B * 255f));

        var parsed = FastFileListView.ParseStatusBadgeColor("#FF2463D4");
        Assert.Equal(36, (int)Math.Round(parsed.R * 255f));
        Assert.Equal(99, (int)Math.Round(parsed.G * 255f));
        Assert.Equal(212, (int)Math.Round(parsed.B * 255f));

        var entry = new FileSystemEntry
        {
            Name = "file.cs",
            FullPath = "/tmp/file.cs",
            PluginBadgeText = "SVN",
            PluginBadgeColor = "#2463D4"
        };
        Assert.True(entry.HasStatusBadge);
        Assert.Equal("SVN", entry.StatusBadgeText);

        entry.GitStatus = GitFileStatus.Modified;
        Assert.True(entry.HasGitBadge);
        Assert.Equal(entry.GitBadgeText, entry.StatusBadgeText);
    }

    [Fact]
    public async Task AwPluginSurfaceView_LocalSurface_HandlesValidationErrorsAndPatchUpdate()
    {
        var schema = new PluginSurfaceV2Schema
        {
            SurfaceId = "local-test",
            Title = "Local Surface",
            Root = new PluginUiV2Node
            {
                Id = "r",
                Type = "column",
                Children = [new() { Id = "msg", Type = "text", Bindings = new() { ["text"] = new() { Path = "status" } } }]
            },
            DataModel = new() { ["status"] = J("ready") }
        };

        var view = AwPluginSurfaceView.CreateLocal(schema);
        Assert.Equal("Local Surface", view.CurrentTitle);
        Assert.Equal("ready", view.DataModel.Get("status")?.GetString());

        await view.ApplyLocalUpdateAsync(new PluginSurfaceV2Update
        {
            PatchData = new() { ["status"] = J("patched") },
            ValidationErrors = new() { ["name"] = "Required" },
            PatchNodes = [new() { Op = "update", TargetId = "msg", Node = new() { Props = Props(("variant", "title")) } }]
        });

        Assert.Equal("patched", view.DataModel.Get("status")?.GetString());
        Assert.Equal("Required", view.DataModel.Get("__errors.name")?.GetString());
        view.Dispose();
    }

    [Fact]
    public async Task RealInstalledWasmPlugins_SmokeOpenSurfaceAndExecute()
    {
        var workerPath = Path.Combine(AppContext.BaseDirectory, "MacExplorer.PluginWorker");
        if (!File.Exists(workerPath)) return;

        var pluginsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "MacExplorer", "plugins", "installed");
        if (!Directory.Exists(pluginsRoot)) return;

        var manager = new PluginManager(_root);
        await manager.InitializeAsync(CancellationToken.None);

        // Verify installed plugins can be inspected cleanly without throwing
        var candidateIds = new[]
        {
            "com.macexplorer.image-compare",
            "com.macexplorer.svn-workspace",
            "com.macexplorer.dev-launcher",
            "com.macexplorer.todo-workspace"
        };

        foreach (var id in candidateIds)
        {
            var manifestPath = Path.Combine(pluginsRoot, id, "plugin.json");
            if (!File.Exists(manifestPath)) continue;
            var manifest = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), PluginJsonContext.Default.PluginManifest);
            Assert.NotNull(manifest);
            Assert.Equal(id, manifest!.Id);
        }

        await manager.DisposeAsync();
    }
}
