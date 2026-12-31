using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Styles;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class FinderToolbarGeometryParityTests : IDisposable
{
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    private readonly bool _prevDark;
    private readonly bool _prevThemed;

    public FinderToolbarGeometryParityTests()
    {
        _prevDark = ThemeStylesheet.IsDark;
        _prevThemed = ThemeStylesheet.IsThemedBackdrop;
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        ThemeStylesheet.Apply(dark: _prevDark, themedBackdrop: _prevThemed);
    }

    private static Div BuildToolbar(FinderToolbarView toolbar)
        => Assert.IsType<Div>(
            ComponentBuildMethod.Invoke(toolbar, null)
            ?? throw new InvalidOperationException("FinderToolbarView.Build() returned null."));

    private static string? TryGetAttribute(ElementNode el, string name)
    {
        try
        {
            return el.Attributes[name]?.ToString();
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    private static ElementNode? FindByTitle(Node? node, string title)
    {
        if (node is ElementNode el)
        {
            if (string.Equals(TryGetAttribute(el, "title"), title, StringComparison.Ordinal))
                return el;
            foreach (var child in el.Children)
            {
                var found = FindByTitle(child, title);
                if (found != null) return found;
            }
        }
        return null;
    }

    private static ElementNode? FindByClass(Node? node, string className)
    {
        if (node is ElementNode el)
        {
            var cls = el.Class.ToString() ?? string.Empty;
            if (cls.Contains(className, StringComparison.Ordinal))
                return el;
            foreach (var child in el.Children)
            {
                var found = FindByClass(child, className);
                if (found != null) return found;
            }
        }
        return null;
    }

    private static string StyleText(ElementNode el) => el.Style.ToString() ?? string.Empty;
    private static string ClassText(ElementNode el) => el.Class.ToString() ?? string.Empty;

    [Fact]
    public void LocalToolbar_IconButtonWidthsAndIcons_MatchOldAvaloniaGeometry()
    {
        var root = BuildToolbar(new FinderToolbarView(null));

        Assert.Contains("finder-toolbar", ClassText(root));
        var rootStyle = StyleText(root);
        Assert.Contains("height:40px;", rootStyle);
        Assert.Contains("min-height:40px;", rootStyle);
        Assert.Contains("max-height:40px;", rootStyle);
        Assert.Contains("padding:0 12px;", rootStyle);
        Assert.Contains("gap:4px;", rootStyle);

        // 16px two-tone Fluent icons use 32x32 square hover/active bounds
        foreach (var title in new[] { "剪切", "复制", "粘贴", "信息" })
        {
            var btn = FindByTitle(root, title);
            Assert.NotNull(btn);
            var style = StyleText(btn!);
            Assert.Contains("width:32px;", style);
            Assert.Contains("height:32px;", style);
            var icon = Assert.IsType<Image>(btn!.Children.Single());
            var iconStyle = StyleText(icon);
            Assert.Contains("width:16px;", iconStyle);
            Assert.Contains("height:16px;", iconStyle);
        }

        // 12px monochrome PathIcons + 10px*2 w32 padding = 32px wide
        foreach (var title in new[] { "移到废纸篓", "工作台", "更多" })
        {
            var btn = FindByTitle(root, title);
            Assert.NotNull(btn);
            var style = StyleText(btn!);
            Assert.Contains("width:32px;", style);
            Assert.Contains("height:32px;", style);
            var icon = Assert.IsType<Image>(btn!.Children.Single());
            var iconStyle = StyleText(icon);
            Assert.Contains("width:12px;", iconStyle);
            Assert.Contains("height:12px;", iconStyle);
        }

        // Info button keeps old FinderToolbar.axaml:271 Margin="4,0,0,0"
        var infoBtn = FindByTitle(root, "信息");
        Assert.NotNull(infoBtn);
        Assert.Contains("margin-left:4px;", StyleText(infoBtn!));
    }

    [Fact]
    public void LabeledButtons_HorizontalPadding_Uses12ForSortAndKeeps10ForNew()
    {
        var root = BuildToolbar(new FinderToolbarView(null));

        var newBtn = FindByTitle(root, "新建");
        Assert.NotNull(newBtn);
        var newStyle = StyleText(newBtn!);
        Assert.Contains("height:32px;", newStyle);
        Assert.Contains("padding:0 10px;", newStyle);
        Assert.DoesNotContain("padding:0 12px;", newStyle);

        var sortBtn = FindByTitle(root, "排序与分组");
        Assert.NotNull(sortBtn);
        var sortStyle = StyleText(sortBtn!);
        Assert.Contains("height:32px;", sortStyle);
        Assert.Contains("padding:0 12px;", sortStyle);
        Assert.DoesNotContain("padding:0 10px;", sortStyle);
    }

    [Fact]
    public void RightCluster_LocalModeReserves8px_PreservesSegmented164x32_AndSkipsRemoteReserve()
    {
        // Normal local mode
        var localRoot = BuildToolbar(new FinderToolbarView(null));
        Assert.Equal(3, localRoot.Children.Count);

        var left = Assert.IsType<Div>(localRoot.Children[0]);
        var center = Assert.IsType<Div>(localRoot.Children[1]);
        var right = Assert.IsType<Div>(localRoot.Children[2]);

        Assert.Contains("flex-shrink:0;", StyleText(left));
        Assert.Contains("flex:1;min-width:0;", StyleText(center));

        var localRightStyle = StyleText(right);
        Assert.Contains("gap:4px;", localRightStyle);
        Assert.Contains("padding-right:8px;", localRightStyle);
        Assert.Contains("flex-shrink:0;", localRightStyle);
        Assert.Equal(5, right.Children.Count); // Segmented, Divider, Sort, Info, More

        // 5-mode segmented control remains 164x32 with 5 32x28 buttons and 32x28 sliding thumb
        var segmented = FindByClass(right, "view-mode-segmented");
        Assert.NotNull(segmented);
        Assert.Contains("view-mode-segmented", ClassText(segmented!));
        Assert.Contains("five", ClassText(segmented!));
        var segStyle = StyleText(segmented!);
        Assert.Contains("width:164px;", segStyle);
        Assert.Contains("height:32px;", segStyle);

        var thumb = FindByClass(segmented, "view-mode-slider-thumb");
        Assert.NotNull(thumb);
        Assert.Contains("width:32px;height:28px;", StyleText(thumb!));
        Assert.Equal(6, segmented!.Children.Count); // thumb + 5 view-mode buttons

        // Remote mode: remote edit button visible, do NOT force local 8px right reserve
        var remoteRoot = BuildToolbar(new FinderToolbarView(null)
        {
            IsRemoteEditVisible = true,
            OnRemoteEditClick = () => { }
        });
        var remoteRight = Assert.IsType<Div>(remoteRoot.Children[2]);
        var remoteRightStyle = StyleText(remoteRight);
        Assert.DoesNotContain("padding-right:8px;", remoteRightStyle);
        Assert.Equal(6, remoteRight.Children.Count); // Segmented, Divider, Sort, RemoteEdit, Info, More

        var remoteBtn = FindByTitle(remoteRight, "查看远程文件编辑同步状态");
        Assert.NotNull(remoteBtn);
        Assert.Contains("padding:0 10px;", StyleText(remoteBtn!));

        // IsRemoteEditVisible without click handler does not render remote button -> local 8px reserve applies
        var localFallbackRoot = BuildToolbar(new FinderToolbarView(null)
        {
            IsRemoteEditVisible = true,
            OnRemoteEditClick = null
        });
        var localFallbackRight = Assert.IsType<Div>(localFallbackRoot.Children[2]);
        Assert.Contains("padding-right:8px;", StyleText(localFallbackRight));
        Assert.Equal(5, localFallbackRight.Children.Count);
    }

    [Fact]
    public void InfoToggleButton_ReflectsOpenAndClosedState_AndIsSquare()
    {
        var closedRoot = BuildToolbar(new FinderToolbarView(null) { IsInfoPanelOpen = false });
        var closedBtn = FindByTitle(closedRoot, "信息");
        Assert.NotNull(closedBtn);
        Assert.Contains("width:32px;height:32px;", StyleText(closedBtn!));
        Assert.Contains("background:transparent;", StyleText(closedBtn!));
        Assert.Equal("false", TryGetAttribute(closedBtn!, "aria-pressed"));

        var openRoot = BuildToolbar(new FinderToolbarView(null) { IsInfoPanelOpen = true });
        var openBtn = FindByTitle(openRoot, "关闭信息");
        Assert.NotNull(openBtn);
        Assert.Contains("width:32px;height:32px;", StyleText(openBtn!));
        Assert.Contains("background:var(--interaction-selected);", StyleText(openBtn!));
        Assert.Equal("true", TryGetAttribute(openBtn!, "aria-pressed"));

        // Stable cluster keys prevent right view-mode cluster remount/jitter when toggling info.
        Assert.Equal("tb-left", Assert.IsType<Div>(openRoot.Children[0]).Key);
        Assert.Equal("tb-center", Assert.IsType<Div>(openRoot.Children[1]).Key);
        Assert.Equal("tb-right", Assert.IsType<Div>(openRoot.Children[2]).Key);
    }
}
