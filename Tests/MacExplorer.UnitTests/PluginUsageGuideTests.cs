using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "PluginUsage")]
public sealed class PluginUsageGuideTests
{
    private static readonly InMemorySettingsService Settings = new();

    static PluginUsageGuideTests()
    {
        Settings.Set("language", "zh-CN");
        _ = new LocalizationService(Settings);
    }

    [Fact]
    public void ExactSelectionAndOverflowExtensionsProduceConciseSummaryAndFullFormats()
    {
        using var culture = TestCulture.Use("zh-CN");
        var manifest = new PluginManifest
        {
            Id = "com.macexplorer.image-compare",
            Name = "图片重叠对比",
            Commands =
            [
                new PluginCommand
                {
                    Id = "compare",
                    Title = "重叠与拉帘对比…",
                    Match = new PluginMatch
                    {
                        Target = "files",
                        Extensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tiff", ".tif", ".heic", ".gif"],
                        MinSelection = 2,
                        MaxSelection = 2
                    }
                }
            ]
        };

        var grouped = PluginUsageGuide.Build(manifest, groupedInExtensions: true);
        Assert.Contains("需选中 2 个文件", grouped.ShortSummary);
        Assert.Contains("等 9 项", grouped.ShortSummary);
        Assert.Contains("拓展", grouped.ShortSummary);
        Assert.Equal("右键 → 拓展 → 图片重叠对比", grouped.EntryHint);
        Assert.NotNull(grouped.Entries[0].FullFormats);
        Assert.Contains(".gif", grouped.Entries[0].FullFormats);

        var direct = PluginUsageGuide.Build(manifest, groupedInExtensions: false);
        Assert.Equal("右键 → 图片重叠对比", direct.EntryHint);
        Assert.DoesNotContain("拓展", direct.ShortSummary);

        var toast = PluginUsageGuide.FormatInstallToast(manifest, groupedInExtensions: true);
        Assert.Contains("图片重叠对比", toast);
        Assert.Contains("需选中 2 个文件", toast);
    }

    [Fact]
    public void ContributionOnlyPluginShowsSidebarAndMarkerContextMenu()
    {
        using var culture = TestCulture.Use("zh-CN");
        var manifest = new PluginManifest
        {
            Id = "com.macexplorer.svn-workspace",
            Name = "SVN 版本控制",
            Contributions = new PluginContributions
            {
                SidebarItems = [new PluginSidebarContribution { Id = "svn-workspace", Title = "SVN 工作区", SurfaceId = "main" }],
                ContextMenus = [new PluginContextMenuContribution { Id = "menu", Title = "SVN", Scope = "both", RequiresMarkers = [".svn"] }],
                FileDecorations = new PluginFileDecorationContribution { MarkerDirectories = [".svn"] }
            }
        };

        var summary = PluginUsageGuide.Build(manifest, groupedInExtensions: true);
        Assert.True(summary.HasSidebarEntry);
        Assert.Equal(3, summary.Entries.Count);
        Assert.Contains("SVN 工作区", summary.ShortSummary);
        Assert.Contains(".svn", summary.ShortSummary);
        Assert.Contains("右键 → 拓展 → SVN", summary.Entries[1].WhereToFind);
        Assert.Contains(".svn", summary.Entries[2].HowToTrigger);
    }

    [Fact]
    public void DirectoryOnlyPluginMentionsFolders()
    {
        using var culture = TestCulture.Use("zh-CN");
        var manifest = new PluginManifest
        {
            Id = "com.macexplorer.plugin.repo-pack-ai",
            Name = "AI 源码打包器",
            Commands =
            [
                new PluginCommand
                {
                    Id = "pack",
                    Title = "打包项目源码喂给 AI…",
                    Match = new PluginMatch { Target = "directories", MinSelection = 1, MaxSelection = 1 }
                }
            ]
        };

        var summary = PluginUsageGuide.Build(manifest, groupedInExtensions: false);
        Assert.Contains("选中 1 个文件夹", summary.ShortSummary);
        Assert.Null(summary.Entries[0].FullFormats);
    }

    [Fact]
    public void SelectionCountHintMatchesFormatButRejectsWrongExtension()
    {
        using var culture = TestCulture.Use("zh-CN");
        var manifest = new PluginManifest
        {
            Id = "com.macexplorer.image-compare",
            Name = "图片重叠对比",
            Commands =
            [
                new PluginCommand
                {
                    Id = "compare",
                    Title = "重叠与拉帘对比…",
                    Match = new PluginMatch
                    {
                        Target = "files",
                        Extensions = [".png", ".jpg"],
                        MinSelection = 2,
                        MaxSelection = 2
                    }
                }
            ]
        };

        Assert.True(PluginUsageGuide.TryBuildSelectionCountHint(
            manifest,
            manifest.Name,
            [new PluginFile("/tmp/a.png", "local", false)],
            out var tooFewHint));
        Assert.Contains("图片重叠对比", tooFewHint);
        Assert.Contains("需选中 2 个文件", tooFewHint);

        Assert.True(PluginUsageGuide.TryBuildSelectionCountHint(
            manifest,
            manifest.Name,
            [
                new PluginFile("/tmp/a.png", "local", false),
                new PluginFile("/tmp/b.png", "local", false),
                new PluginFile("/tmp/c.png", "local", false)
            ],
            out var tooManyHint));
        Assert.Contains("需选中 2 个文件", tooManyHint);

        Assert.False(PluginUsageGuide.TryBuildSelectionCountHint(
            manifest,
            manifest.Name,
            [
                new PluginFile("/tmp/a.png", "local", false),
                new PluginFile("/tmp/b.png", "local", false)
            ],
            out _));

        Assert.False(PluginUsageGuide.TryBuildSelectionCountHint(
            manifest,
            manifest.Name,
            [new PluginFile("/tmp/app.dmg", "local", false)],
            out _));

        Assert.False(PluginUsageGuide.TryBuildSelectionCountHint(
            manifest,
            manifest.Name,
            [new PluginFile("/tmp/folder.png", "local", true)],
            out _));
    }
}
