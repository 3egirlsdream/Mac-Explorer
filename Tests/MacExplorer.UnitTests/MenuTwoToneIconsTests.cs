using Avalonia;
using Avalonia.Skia;
using MacExplorer.Assets;
using Xunit;
using AppIcons = MacExplorer.Assets.Icons;
using MenuIcons = MacExplorer.Models.Icons;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "MenuTwoToneIcons")]
public sealed class MenuTwoToneIconsTests
{
    private static readonly Rect Artboard = new(0, 0, 24, 24);
    private static readonly object AvaloniaLock = new();
    private static bool _skiaInitialized;

    static MenuTwoToneIconsTests()
    {
        lock (AvaloniaLock)
        {
            if (!_skiaInitialized && Application.Current == null)
            {
                SkiaPlatform.Initialize();
                _skiaInitialized = true;
            }
        }
    }

    [Fact]
    public void EveryRegisteredIconParsesWithinOpticalArtboard()
    {
        Assert.Equal(16, MenuTwoToneIcons.Paths.Count);
        foreach (var (key, paths) in MenuTwoToneIcons.Paths)
        {
            Assert.False(string.IsNullOrWhiteSpace(paths.Primary));
            Assert.False(string.IsNullOrWhiteSpace(paths.Accent));
            Assert.True(MenuTwoToneIcons.TryGet(key, out var geometries));

            AssertValidLayer(geometries.Primary.Bounds);
            AssertValidLayer(geometries.Accent.Bounds);
        }
    }

    [Fact]
    public void SharedModelsIconsResolveIdenticallyToAssetsIcons()
    {
        string[] shared =
        [
            MenuIcons.Copy,
            MenuIcons.Cut,
            MenuIcons.Paste,
            MenuIcons.Rename,
            MenuIcons.Open,
            MenuIcons.Apps,
            MenuIcons.Compress,
            MenuIcons.Extract,
            MenuIcons.NewFolder,
            MenuIcons.CopyPath,
            MenuIcons.Pin,
            AppIcons.PuzzlePiece
        ];

        foreach (var icon in shared)
            Assert.True(MenuTwoToneIcons.TryGet(icon, out _));
    }

    [Fact]
    public void ToolbarIconsParseWithinOpticalArtboard()
    {
        (Avalonia.Media.Geometry Primary, Avalonia.Media.Geometry Accent)[] pairs =
        [
            (MenuTwoToneIcons.NewPrimary, MenuTwoToneIcons.NewAccent),
            (MenuTwoToneIcons.SortUpDownPrimary, MenuTwoToneIcons.SortUpDownAccent),
            (MenuTwoToneIcons.InfoPanePrimary, MenuTwoToneIcons.InfoPaneAccent),
            (MenuTwoToneIcons.CutPrimary, MenuTwoToneIcons.CutAccent),
            (MenuTwoToneIcons.CopyPrimary, MenuTwoToneIcons.CopyAccent),
            (MenuTwoToneIcons.PastePrimary, MenuTwoToneIcons.PasteAccent),
            (MenuTwoToneIcons.RenamePrimary, MenuTwoToneIcons.RenameAccent),
            (MenuTwoToneIcons.TagPrimary, MenuTwoToneIcons.TagAccent)
        ];

        foreach (var (primary, accent) in pairs)
        {
            AssertValidLayer(primary.Bounds);
            AssertValidLayer(accent.Bounds);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(AppIcons.Delete)]
    [InlineData(AppIcons.Refresh)]
    public void MonochromeOrMissingIconsFallBackToSingleColor(string? iconSvg)
    {
        Assert.False(MenuTwoToneIcons.TryGet(iconSvg, out _));
    }

    private static void AssertValidLayer(Rect bounds)
    {
        Assert.True(bounds.Width > 0 && bounds.Height > 0, $"Empty bounds: {bounds}");
        Assert.True(
            bounds.Left >= Artboard.Left - 0.1 && bounds.Top >= Artboard.Top - 0.1
            && bounds.Right <= Artboard.Right + 0.1 && bounds.Bottom <= Artboard.Bottom + 0.1,
            $"Layer bounds {bounds} exceed 24x24 artboard.");
    }
}
