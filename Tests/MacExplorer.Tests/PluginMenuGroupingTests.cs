using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MacExplorer.Assets;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Views.Dialogs;
using Xunit;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.Tests;

[Trait("Area", "PluginMenuGrouping")]
public sealed class PluginMenuGroupingTests : FileListViewModelTestBase
{
    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task ToggleGroupsBuiltInAndExternalPluginsIntoTwoToneExtensionsMenu()
    {
        using var root = new TestDirectory();
        using var plugins = new PluginTestEnvironment();
        var settings = new InMemorySettingsService();
        settings.Set("language", "zh-CN");
        _ = new LocalizationService(settings);

        var image = new FileSystemEntry { FullPath = Path.Combine(root.Path, "sample.png"), Name = "sample.png", Extension = ".png" };
        var dmg = new FileSystemEntry { FullPath = Path.Combine(root.Path, "app.dmg"), Name = "app.dmg", Extension = ".dmg" };
        var files = new FakeFileService(root.Path);
        files.Seed(image);
        files.Seed(dmg);

        using var vm = CreateViewModel(files, pluginManager: plugins.Manager, settingsService: settings);
        await vm.RefreshAsync();
        vm.SetSelection([image]);

        // Default (off): built-in conversion plugin stays at top level.
        Assert.False(PluginMenuPreferences.ShouldGroupInExtensions(settings));
        await vm.ShowFileContextMenuAsync(image, 0, 0);
        Assert.Contains(vm.ContextMenuActions, a => a.Label == "文件转换");
        Assert.DoesNotContain(vm.ContextMenuActions, a => a.Tag == "plugin-extensions-group");

        // Enabled: built-in plugin moves inside 「拓展」 with two-tone PuzzlePiece icon.
        settings.Set(PluginMenuPreferences.GroupInExtensionsKey, true);
        await vm.ShowFileContextMenuAsync(image, 0, 0);
        var fastExt = Assert.Single(vm.ContextMenuActions, a => a.Tag == "plugin-extensions-group");
        Assert.Equal("拓展", fastExt.Label);
        Assert.Equal(AppIcons.PuzzlePiece, fastExt.IconSvg);
        Assert.True(MenuTwoToneIcons.TryGet(fastExt.IconSvg, out _));
        Assert.DoesNotContain(vm.ContextMenuActions, a => a.Label == "文件转换");
        Assert.Contains(fastExt.SubItems!, item => item.Label == "文件转换");

        var complete = await vm.LoadCompleteFileContextMenuAsync(image);
        var completeExt = Assert.Single(complete, a => a.Tag == "plugin-extensions-group");
        Assert.Equal(fastExt.SubItems!.Select(i => i.Label), completeExt.SubItems!.Select(i => i.Label));

        // Unsupported file with no matching plugins or count hints does not show an empty 「拓展」 menu.
        vm.SetSelection([dmg]);
        var dmgMenu = await vm.LoadCompleteFileContextMenuAsync(dmg);
        Assert.DoesNotContain(dmgMenu, a => a.Tag == "plugin-extensions-group");
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void UsageAndDetailDialogsBuildCleanlyWithoutRedundantCloseButton()
    {
        using var culture = TestCulture.Use("zh-CN");
        var settings = new InMemorySettingsService();
        settings.Set("language", "zh-CN");
        _ = new LocalizationService(settings);

        var manifest = new PluginManifest
        {
            Id = "com.macexplorer.image-compare",
            Name = "图片重叠对比",
            Version = "2.0.1",
            Description = "对比两张图片",
            Commands =
            [
                new PluginCommand
                {
                    Id = "compare",
                    Title = "重叠与拉帘对比…",
                    Match = new PluginMatch
                    {
                        Target = "files",
                        Extensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tiff"],
                        MinSelection = 2,
                        MaxSelection = 2
                    }
                }
            ]
        };

        var usageDialog = new PluginUsageDialog(manifest, groupedInExtensions: true);
        var item = new PluginMarketItem(manifest, "https://example.com/image-compare.mexplug", 2048, "sha256");
        var detailDialog = new PluginDetailDialog(item, null, null, null, null, _ => "读取所选文件", _ => AppIcons.PuzzlePiece, groupPluginMenus: true);

        Assert.Contains("图片重叠对比", usageDialog.Title);
        Assert.NotNull(usageDialog.Content);
        Assert.NotNull(detailDialog.Content);
        Assert.Empty(GetButtons(usageDialog).Where(b => b.Content?.ToString() == "关闭"));
        Dispatcher.UIThread.RunJobs();
    }

    private static IEnumerable<Button> GetButtons(Control root)
    {
        if (root is Button btn) yield return btn;
        if (root is Panel panel)
            foreach (var panelChild in panel.Children.OfType<Control>())
                foreach (var nested in GetButtons(panelChild)) yield return nested;
        if (root is ContentControl { Content: Control content })
            foreach (var nested in GetButtons(content)) yield return nested;
        if (root is Decorator { Child: Control decoratorChild })
            foreach (var nested in GetButtons(decoratorChild)) yield return nested;
    }

    private sealed class TestDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "plugin-menu-grouping-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose() => Directory.Delete(Path, true);
    }
}
