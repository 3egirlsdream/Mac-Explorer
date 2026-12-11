using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Models;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "FolderPhotoCover")]
public sealed class FastFilePortfolioHoverTests
{
    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task OnlyHoveredPortfolioFolderOpensAndClosesWithPointer()
    {
        var folder = new FileSystemEntry { FullPath = "/tmp/pp-folder", Name = "pp-folder", IsDirectory = true };
        var file = new FileSystemEntry { FullPath = "/tmp/pp-file.txt", Name = "pp-file.txt" };
        var requested = new List<string>();
        var list = new FastFileList
        {
            IsGrid = true,
            FolderIconStyle = FolderPhotoCoverStyle.Portfolio,
            PortfolioCardsProvider = (entry, _, _) =>
            {
                requested.Add(entry.FullPath);
                return Task.FromResult<IReadOnlyList<FrostedFolderCard>?>([]);
            }
        };
        var window = new Window { Width = 600, Height = 400, Content = list };
        ViewMotion.ForceReducedMotionForTesting = true;
        try
        {
            window.Show();
            list.SetRows([folder, file]);
            Dispatcher.UIThread.RunJobs();

            list.UpdatePointerPosition(list.GridIconTargetBounds(0).Center);
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.True(list.IsPortfolioHoverExpanded);
            Assert.Equal(["/tmp/pp-folder"], requested);

            list.UpdatePointerPosition(list.GridIconTargetBounds(1).Center);
            Dispatcher.UIThread.RunJobs();
            Assert.False(list.IsPortfolioHoverExpanded);

            list.UpdatePointerPosition(list.GridIconTargetBounds(0).Center);
            Dispatcher.UIThread.RunJobs();
            Assert.True(list.IsPortfolioHoverExpanded);
            Assert.Single(requested);

            list.FolderIconStyle = FolderPhotoCoverStyle.Frosted;
            list.UpdatePointerPosition(list.GridIconTargetBounds(0).Center);
            Dispatcher.UIThread.RunJobs();
            Assert.False(list.IsPortfolioHoverExpanded);
        }
        finally
        {
            ViewMotion.ForceReducedMotionForTesting = null;
            window.Close();
        }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void HoverMotionOpensWithStaggerAndSettlesClosed()
    {
        var motion = new FrostedFolderControl.HoverMotion();
        motion.SetExpanded(true, snap: false);
        motion.Advance(30);
        var early = motion.Pose;
        Assert.True(early.Card1 > early.Card3);
        for (var i = 0; i < 60; i++) motion.Advance(16);
        Assert.True(motion.IsSettled);
        Assert.Equal(1f, motion.Pose.Flap, 3);
        motion.SetExpanded(false, snap: false);
        for (var i = 0; i < 60; i++) motion.Advance(16);
        Assert.True(motion.IsAtRest);
        Assert.Equal(0f, motion.Pose.Card3, 3);
    }
}
