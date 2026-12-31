using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SettingsPrivacySidebarActionsTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task ConfirmedMutation_CancelOrOwnerCloseNeverWrites(bool accepted, bool stillActive, bool expected)
    {
        var active = true;
        var writes = 0;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = AwSettingsView.ApplyConfirmedSettingsMutationAsync(
            () => pending.Task, () => active,
            () => { writes++; return Task.CompletedTask; });
        Assert.Equal(0, writes);
        active = stillActive;
        pending.SetResult(accepted);
        Assert.Equal(expected, await task);
        Assert.Equal(expected ? 1 : 0, writes);
    }

    [Fact]
    public async Task Revocation_DoesNotAskForPermission()
    {
        var writes = 0;
        var changed = await AwSettingsView.ApplyConfirmedSettingsMutationAsync(
            null, () => true, () => { writes++; return Task.CompletedTask; });
        Assert.True(changed);
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task ClosedOwnerCannotPromptOrDelete()
    {
        var prompts = 0;
        var writes = 0;
        Assert.False(await AwSettingsView.ApplyConfirmedSettingsMutationAsync(
            () => { prompts++; return Task.FromResult(true); }, () => false,
            () => { writes++; return Task.CompletedTask; }));
        Assert.Equal(0, prompts);
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData("sidebar-guide-start", false)]
    [InlineData("sidebar-guide-configure", true)]
    public void GuideCardsOnlySelect_ExplicitFinishAppliesOnce(string finishRole, bool configure)
    {
        var applied = new List<(SidebarOnboardingPreset, bool)>();
        var cancel = 0;
        var guide = new SidebarGuideParityContent(null, (preset, openSettings) => applied.Add((preset, openSettings)), () => cancel++);
        Assert.Equal(SidebarOnboardingPreset.Recommended, guide.SelectedForTest);
        Click(guide, "sidebar-guide-minimal");
        Assert.Equal(SidebarOnboardingPreset.Minimal, guide.SelectedForTest);
        Assert.Empty(applied);
        Assert.Equal("true", Find(guide.BuildForTest(), "sidebar-guide-minimal").Attributes["aria-checked"]);
        Click(guide, "sidebar-guide-full");
        Assert.Equal(SidebarOnboardingPreset.Full, guide.SelectedForTest);
        Assert.Empty(applied);
        Click(guide, finishRole);
        Click(guide, finishRole);
        Assert.Equal(new[] { (SidebarOnboardingPreset.Full, configure) }, applied);
        Assert.Equal(0, cancel);
    }

    [Fact]
    public void GuideCancelNeverApplies()
    {
        var writes = 0;
        var cancels = 0;
        var guide = new SidebarGuideParityContent(null, (_, _) => writes++, () => cancels++);
        Click(guide, "sidebar-guide-minimal");
        Click(guide, "sidebar-guide-cancel");
        Click(guide, "sidebar-guide-start");
        Assert.Equal(0, writes);
        Assert.Equal(1, cancels);
    }

    private static void Click(SidebarGuideParityContent guide, string role)
        => Find(guide.BuildForTest(), role).OnClick!(null!);

    private static Div Find(Node node, string role)
        => Enumerate(node).OfType<Div>().Single(d => d.Attributes["data-role"] == role);

    private static IEnumerable<Node> Enumerate(Node node)
    {
        yield return node;
        if (node is Div div)
            foreach (var child in div.Children)
                foreach (var nested in Enumerate(child))
                    yield return nested;
    }
}
