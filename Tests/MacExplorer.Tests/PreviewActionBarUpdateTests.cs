using System.Reflection;
using MacExplorer.AwAUI.Controls;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class PreviewActionBarUpdateTests
{
    [Fact]
    public void PdfReady_RefreshesMountedToolbarAndUsesCurrentDocument()
    {
        int oldClicks = 0, newClicks = 0;
        var bar = new PreviewActionBar
        {
            State = new() { ShowFirstPage = true, IsFirstPageEnabled = false },
            FirstPageClicked = () => oldClicks++
        };
        var ready = new PreviewActionBar
        {
            State = bar.State with { IsFirstPageEnabled = true },
            FirstPageClicked = () => newClicks++
        };

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(PreviewActionBar);
        Assert.False((bool)type.GetMethod("PropsEqual", flags)!.Invoke(bar, [ready])!);
        type.GetMethod("AdoptProps", flags)!.Invoke(bar, [ready]);
        Assert.True(bar.State.IsFirstPageEnabled);
        bar.FirstPageClicked!();
        Assert.Equal(0, oldClicks);
        Assert.Equal(1, newClicks);
    }
}
