using Avalonia.Controls;
using MacExplorer.Controls;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Window")]
public sealed class ResponsiveWorkspaceLayoutTests
{
    [Fact]
    public void WidthBelowBreakpointUsesCompactInlineAndClampsSidebarWidth()
    {
        var layout = ResponsiveWorkspaceLayout.Resolve(1179, forceCompact: false);

        Assert.True(layout.IsCompact);
        Assert.Equal(SplitViewDisplayMode.CompactInline, layout.SidebarDisplayMode);
        Assert.Equal(220, layout.SidebarOpenPaneLength);
        Assert.Equal(48, layout.SidebarCompactPaneLength);
        Assert.Equal(SplitViewDisplayMode.Overlay, layout.InfoPanelDisplayMode);

        var clamped = ResponsiveWorkspaceLayout.Resolve(560, forceCompact: false, preferredSidebarWidth: 400);
        Assert.Equal(280, clamped.SidebarOpenPaneLength);
    }

    [Fact]
    public void WidthAtOrAboveBreakpointUsesWideCompactInlineLayout()
    {
        var layout = ResponsiveWorkspaceLayout.Resolve(1180, forceCompact: false);

        Assert.False(layout.IsCompact);
        Assert.Equal(SplitViewDisplayMode.CompactInline, layout.SidebarDisplayMode);
        Assert.Equal(240, layout.SidebarOpenPaneLength);
        Assert.Equal(48, layout.SidebarCompactPaneLength);
        Assert.Equal(SplitViewDisplayMode.Inline, layout.InfoPanelDisplayMode);
    }

    [Fact]
    public void SplitWorkspaceUsesAnInlineSidebarAndCompactToolbar()
    {
        var layout = ResponsiveWorkspaceLayout.Resolve(1600, forceCompact: true);

        Assert.True(layout.IsCompact);
        Assert.Equal(SplitViewDisplayMode.CompactInline, layout.SidebarDisplayMode);
        Assert.Equal(220, layout.SidebarOpenPaneLength);
        Assert.Equal(48, layout.SidebarCompactPaneLength);
        Assert.Equal(SplitViewDisplayMode.Overlay, layout.InfoPanelDisplayMode);
    }

    [Fact]
    public void SplitSidebarClampsItsWidthToLeaveRoomForFileContent()
    {
        var layout = ResponsiveWorkspaceLayout.Resolve(560, forceCompact: true, preferredSidebarWidth: 400);

        Assert.Equal(280, layout.SidebarOpenPaneLength);
    }

}
