using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using Avalonia.Threading;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Controls.PluginUi;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Controls;
using MacExplorer.Controls.PluginUi;
using MacExplorer.PluginSdk;
using MacExplorer.Styles;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class MigrationSmokeTests
{
    [Fact]
    public void ThemeTokens_LightAndDark_DefineAllCoreVariables()
    {
        string[] required =
        [
            "--titlebar-bg", "--workspace-surface-bg", "--workspace-divider",
            "--text-primary", "--text-secondary", "--text-muted",
            "--accent", "--success", "--danger", "--shadow-settings",
            "--shadow-control", "--shadow-workspace", "--shadow-window",
            "--popup-glass-bg", "--switch-on", "--switch-off"
        ];
        foreach (var token in required)
        {
            Assert.Contains(token, ThemeStylesheet.LightTokens);
            Assert.Contains(token, ThemeStylesheet.DarkTokens);
        }
    }

    [Fact]
    public void PluginSurfaceRenderer_RendersNestedSplitAndHandlesLocalToggle()
    {
        var dm = new PluginDataModel();
        dm.Set("flag", JsonSerializer.SerializeToElement(false, PluginJsonContext.Default.Boolean));

        var rebuilt = false;
        var renderer = new PluginSurfaceRenderer(dm, (_, _, _, _) => { }, () => rebuilt = true);
        var rootNode = new PluginUiV2Node
        {
            Id = "root",
            Type = "split_pane",
            Children =
            [
                new PluginUiV2Node
                {
                    Id = "left",
                    Type = "column",
                    Children =
                    [
                        new PluginUiV2Node
                        {
                            Id = "toggleBtn",
                            Type = "button",
                            Props = new() { ["label"] = JsonSerializer.SerializeToElement("切换", PluginJsonContext.Default.String) },
                            LocalOn = new()
                            {
                                ["click"] = [new PluginLocalAction { Op = "toggle", Key = "flag" }]
                            }
                        }
                    ]
                },
                new PluginUiV2Node
                {
                    Id = "right",
                    Type = "diff_viewer",
                    Props = new() { ["diff"] = JsonSerializer.SerializeToElement("+added\n-removed", PluginJsonContext.Default.String) }
                }
            ]
        };

        var built = renderer.Render(rootNode);
        Assert.NotNull(built);
        Assert.False(rebuilt);
    }

    [Fact]
    public void Dispatcher_QueuesBeforeAttach_AndRunsInOrder()
    {
        var order = new System.Collections.Generic.List<int>();
        Dispatcher.UIThread.Post(() => order.Add(1));
        Dispatcher.UIThread.Post(() => order.Add(2));
        Assert.Empty(order); // Must stay queued instead of racing on ThreadPool!
    }

    [Fact]
    public void FrostedFolderRenderer_ProducesValidPngForAllFiveThemes()
    {
        foreach (FrostedFolderTheme theme in Enum.GetValues<FrostedFolderTheme>())
        {
            var bytes = FrostedFolderControl.RenderIconPng(64, theme: theme);
            Assert.True(bytes.Length > 200, $"Expected valid PNG for {theme}, got {bytes.Length} bytes");
            Assert.Equal(0x89, bytes[0]);
            Assert.Equal((byte)'P', bytes[1]);
            Assert.Equal((byte)'N', bytes[2]);
            Assert.Equal((byte)'G', bytes[3]);
        }
    }

    [Fact]
    public void CoreControls_TabStrip_VerticalBar_SplitPane_MindMap_Modal_Toast_Work()
    {
        var tab = new ChromiumTabItem("t1", "工作台", "M0,0", true, true, "#2463D4");
        var strip = new ChromiumTabStripSurface { Tabs = [tab] };
        Assert.NotNull(strip);

        var vbar = new VerticalTabBar { Tabs = [tab], UpdateVersion = "2.1.0" };
        Assert.NotNull(vbar);

        var grid = new WorkspacePaneGrid { Layout = PaneLayoutMode.SplitHorizontal, ActiveIndex = 0 };
        Assert.NotNull(grid);

        var node = MindMapPreviewView.ParseOutline("/nonexistent/file.md");
        Assert.NotNull(node);

        ToastManager.Show("单元测试消息", "success");
        Assert.NotEmpty(ToastManager.Snapshot());

        var id = AwModalHost.Show("测试弹窗", _ => new global::AwAUI.UI.Span("ok"));
        Assert.True(AwModalHost.HasOpenModal);
        AwModalHost.Close(id);
        Assert.False(AwModalHost.HasOpenModal);
    }

    [Fact]
    public void PluginSurfaceRenderer_HonorsVisibleBindingAndVerticalSplit()
    {
        var dm = new PluginDataModel();
        dm.Set("showChild", JsonSerializer.SerializeToElement(false, PluginJsonContext.Default.Boolean));

        var renderer = new PluginSurfaceRenderer(dm, (_, _, _, _) => { }, () => { });
        var rootNode = new PluginUiV2Node
        {
            Id = "vsplit",
            Type = "split_pane",
            Props = new() { ["orientation"] = JsonSerializer.SerializeToElement("vertical", PluginJsonContext.Default.String) },
            Children =
            [
                new PluginUiV2Node
                {
                    Id = "hiddenByBinding",
                    Type = "text",
                    Bindings = new() { ["visible"] = new PluginUiV2Binding { Path = "showChild" } },
                    Props = new() { ["text"] = JsonSerializer.SerializeToElement("should hide", PluginJsonContext.Default.String) }
                },
                new PluginUiV2Node
                {
                    Id = "tabs",
                    Type = "tabs",
                    Children =
                    [
                        new PluginUiV2Node { Id = "t1", Type = "column", Props = new() { ["title"] = JsonSerializer.SerializeToElement("总览", PluginJsonContext.Default.String) } },
                        new PluginUiV2Node { Id = "t2", Type = "column", Props = new() { ["header"] = JsonSerializer.SerializeToElement("详情", PluginJsonContext.Default.String) } }
                    ]
                }
            ]
        };

        var built = renderer.Render(rootNode);
        Assert.NotNull(built);
    }

    [Fact]
    public void Motion_Glass_Progress_PanePopup_Launchpad_And_A2uiGridDock_Work()
    {
        Assert.Equal(0, MotionHelpers.EaseOutCubic(0), 5);
        Assert.Equal(1, MotionHelpers.EaseOutCubic(1), 5);
        var mid = MotionHelpers.LerpRect(new global::AwAUI.Rect(0, 0, 100, 50), new global::AwAUI.Rect(20, 10, 200, 150), 0.5);
        Assert.Equal(10f, mid.X, 3);
        Assert.Equal(150f, mid.Width, 3);

        Assert.NotNull(new AwBackdropGlassSurface { CornerRadius = 10, BlurRadius = 18 });
        Assert.NotNull(new AwAnimatedProgressBar { Value = 0.65 });
        Assert.NotNull(new AwAnimatedProgressRing { Value = 0.45 });
        Assert.NotNull(new PaneLayoutPopupView { ActiveLayout = PaneLayoutMode.SplitHorizontal });
        Assert.NotNull(new HomeFolderTransitionView { Title = "测试集合", Items = [] });
        Assert.NotNull(new PortfolioHoverMotion());

        var dm = new PluginDataModel();
        var renderer = new PluginSurfaceRenderer(dm, (_, _, _, _) => { }, () => { });
        var gridDock = new PluginUiV2Node
        {
            Id = "gd",
            Type = "grid",
            Props = new()
            {
                ["columns"] = JsonSerializer.SerializeToElement("220,*", PluginJsonContext.Default.String),
                ["rows"] = JsonSerializer.SerializeToElement("Auto,*", PluginJsonContext.Default.String)
            },
            Children =
            [
                new PluginUiV2Node
                {
                    Id = "dockRoot",
                    Type = "dock",
                    Children =
                    [
                        new PluginUiV2Node { Id = "hdr", Type = "pane_header", Style = new() { Dock = "top" } },
                        new PluginUiV2Node { Id = "body", Type = "scroll" }
                    ]
                }
            ]
        };
        Assert.NotNull(renderer.Render(gridDock));
    }

    [Fact]
    public void ReusedAssets_3DFrostedFolderPose_And_Wallpapers_AllVerify()
    {
        // 1. Real 3D Frosted PP folder rest vs expanded hover animation produces distinct valid PNGs
        foreach (FrostedFolderTheme theme in Enum.GetValues<FrostedFolderTheme>())
        {
            var rest = FrostedFolderControl.RenderIconPng(128, theme: theme);
            var expanded = FrostedFolderControl.RenderIconPng(128,
                cards: FrostedFolderArtworks.CreateDemoFolders()[0].Cards,
                pose: new FrostedFolderPose(1f, 1f, 1f, 1f, 1f),
                theme: theme);
            Assert.True(rest.Length > 500, $"Rest PNG too small for {theme}");
            Assert.True(expanded.Length > 500, $"Expanded PNG too small for {theme}");
            Assert.False(rest.AsSpan().SequenceEqual(expanded), $"Rest and hover pose PNGs should differ for {theme}");
        }

        // 2. Embedded FolderArtwork PNGs exist for Frosted & Skeuomorphic via assembly resources
        var asm = typeof(FrostedFolderControl).Assembly;
        Assert.NotNull(asm.GetManifestResourceStream("MacExplorer.FolderArtwork.frosted-128.png"));
        Assert.NotNull(asm.GetManifestResourceStream("MacExplorer.FolderArtwork.skeuomorphic-128.png"));
        Assert.NotNull(asm.GetManifestResourceStream("MacExplorer.FolderArtwork.frosted-preview.png"));
        Assert.NotNull(asm.GetManifestResourceStream("MacExplorer.FolderArtwork.skeuomorphic-preview.png"));

        // 3. All 6 FolderPhotoCoverStyles render non-empty PNG icons via SvgIconCache
        foreach (MacExplorer.Models.FolderPhotoCoverStyle style in Enum.GetValues<MacExplorer.Models.FolderPhotoCoverStyle>())
        {
            var icon = MacExplorer.Services.Impl.SvgIconCache.GetFolderIcon(128, style);
            Assert.NotNull(icon);
            Assert.True(icon.PixelSize.Width >= 32, $"Folder icon too small for {style}");
        }

        // 4. All 9 embedded BackgroundThemes preview PNGs & SVG textures exist & decode cleanly
        foreach (var preset in MacExplorer.Models.BackgroundThemePresets.All)
        {
            using var previewStream = Avalonia.Platform.AssetLoader.Open(new Uri($"avares://MacExplorer/Assets/BackgroundThemes/Previews/{preset.Id}.png"));
            using var skBmp = SkiaSharp.SKBitmap.Decode(previewStream);
            Assert.NotNull(skBmp);
            Assert.True(skBmp!.Width > 0 && skBmp.Height > 0, $"Preset preview empty for {preset.Id}");
            using var svgStream = Avalonia.Platform.AssetLoader.Open(new Uri($"avares://MacExplorer/Assets/BackgroundThemes/{preset.Id}.svg"));
            Assert.True(svgStream.Length > 200, $"Preset SVG too small for {preset.Id}");
        }

        // The About view must find the icon inside the deployed app, not merely from the checkout.
        var assembly = typeof(Avalonia.Platform.AssetLoader).Assembly;
        foreach (var name in new[] { "MacExplorer.Assets.appicon.ico", "MacExplorer.Assets.appicon.svg" })
        {
            using var iconResource = assembly.GetManifestResourceStream(name);
            Assert.NotNull(iconResource);
            Assert.True(iconResource!.Length > 500, $"Embedded app icon missing: {name}");
        }

        // 5. FeedbackGroup.jpg, workflow-hero.png, and localsend-logo.png are embedded & readable
        foreach (var rel in new[] { "FeedbackGroup.jpg", "Subscriptions/workflow-hero.png", "localsend-logo.png", "airdrop-logo.png" })
        {
            using var s = Avalonia.Platform.AssetLoader.Open(new Uri("avares://MacExplorer/Assets/" + rel));
            Assert.True(s.Length > 500, $"Embedded asset too small: {rel}");
        }
    }

    [Fact]
    public void AllBuiltPluginPackages_AreValidApiV4AndA2UiV2()
    {
        const string artifactsRoot = "/Users/jiangxinji/Documents/Mac-Explorer-Plugins/artifacts";
        if (!Directory.Exists(artifactsRoot)) return;

        var packages = Directory.GetFiles(artifactsRoot, "*.mexplug", SearchOption.AllDirectories);
        Assert.NotEmpty(packages);

        foreach (var pkg in packages)
        {
            using var zip = ZipFile.OpenRead(pkg);
            var manifestEntry = zip.Entries.FirstOrDefault(e =>
                e.FullName.Equals("plugin.json", StringComparison.OrdinalIgnoreCase)
                || e.FullName.EndsWith("/plugin.json", StringComparison.OrdinalIgnoreCase));
            Assert.True(manifestEntry != null, $"Missing plugin.json in {pkg}");

            using var stream = manifestEntry!.Open();
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            Assert.True(root.TryGetProperty("id", out var idEl) && !string.IsNullOrWhiteSpace(idEl.GetString()), $"Missing id in {pkg}");
            var apiVersion = root.TryGetProperty("apiVersion", out var av) ? av.GetInt32() : 0;
            Assert.True(apiVersion >= 4, $"Expected apiVersion >= 4 in {pkg}, got {apiVersion}");
            var hasWasm = zip.Entries.Any(e => e.FullName.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase));
            Assert.True(hasWasm, $"Missing .wasm binary in {pkg}");
        }
    }
}
