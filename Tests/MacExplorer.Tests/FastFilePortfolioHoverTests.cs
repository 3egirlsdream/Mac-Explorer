using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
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

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task ListAndTreeViewsOpenHoveredPortfolioFolderUsingRowBoundsAndListPixelBucket()
    {
        var folder = new FileSystemEntry { FullPath = "/tmp/pp-list-folder", Name = "pp-list-folder", IsDirectory = true };
        var file = new FileSystemEntry { FullPath = "/tmp/pp-list-file.txt", Name = "pp-list-file.txt" };
        var requested = new List<(string Path, int Pixels)>();
        var list = new FastFileList
        {
            IsGrid = false,
            FolderIconStyle = FolderPhotoCoverStyle.PortfolioMacBlue,
            PortfolioCardsProvider = (entry, pixels, _) =>
            {
                requested.Add((entry.FullPath, pixels));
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

            // Hovering the row text area (well right of the 18x18 icon) opens the PP folder in list view.
            var row = list.RowBounds(0);
            list.UpdatePointerPosition(new Point(row.X + 140, row.Center.Y));
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.True(list.IsPortfolioHoverExpanded);
            Assert.Single(requested);
            Assert.Equal(("/tmp/pp-list-folder", FileThumbnailSizing.GetPixelSize(18, 1)), requested[0]);

            // Tree view behaves identically with indented rows.
            list.SetTreeRows([new FileTreeRow(folder, 1, true, true, false, false), new FileTreeRow(file, 1, false, false, false, false)], []);
            Dispatcher.UIThread.RunJobs();
            list.UpdatePointerPosition(new Point(row.X + 140, row.Center.Y));
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.True(list.IsPortfolioHoverExpanded);
            Assert.Single(requested);

            // Moving over a file closes the expanded folder.
            var fileRow = list.RowBounds(1);
            list.UpdatePointerPosition(new Point(fileRow.X + 140, fileRow.Center.Y));
            Dispatcher.UIThread.RunJobs();
            Assert.False(list.IsPortfolioHoverExpanded);
        }
        finally
        {
            ViewMotion.ForceReducedMotionForTesting = null;
            window.Close();
        }
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task ColumnListsShareOnePortfolioHoverControllerAndHandOverAcrossColumns()
    {
        var folderA = new FileSystemEntry { FullPath = "/tmp/pp-col-a", Name = "pp-col-a", IsDirectory = true };
        var folderB = new FileSystemEntry { FullPath = "/tmp/pp-col-b", Name = "pp-col-b", IsDirectory = true };
        var images = new FastFileListImages { FolderStyle = FolderPhotoCoverStyle.PortfolioWindowsYellow };
        var requested = new List<string>();
        var hover = new PortfolioHoverController
        {
            CardsProvider = (entry, _, _) =>
            {
                requested.Add(entry.FullPath);
                return Task.FromResult<IReadOnlyList<FrostedFolderCard>?>([]);
            }
        };
        var colA = new FastColumnList { Width = 220, Height = 300 };
        var colB = new FastColumnList { Width = 220, Height = 300 };
        colA.AttachImages(images);
        colB.AttachImages(images);
        colA.AttachPortfolioHover(hover);
        colB.AttachPortfolioHover(hover);
        var window = new Window { Width = 500, Height = 320, Content = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { colA, colB } } };
        ViewMotion.ForceReducedMotionForTesting = true;
        try
        {
            window.Show();
            colA.SetRows([folderA]);
            colB.SetRows([folderB]);
            Dispatcher.UIThread.RunJobs();

            hover.Update(colA, FolderPhotoCoverStyle.PortfolioWindowsYellow, folderA, 32);
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.True(hover.IsLive(colA, folderA));
            Assert.False(hover.IsLive(colB, folderB));

            // Moving to column B hands live drawing over immediately.
            hover.Update(colB, FolderPhotoCoverStyle.PortfolioWindowsYellow, folderB, 32);
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.False(hover.IsLive(colA, folderA));
            Assert.True(hover.IsLive(colB, folderB));

            // Pointer exiting inactive column A must not collapse column B.
            hover.Update(colA, FolderPhotoCoverStyle.PortfolioWindowsYellow, null, 32);
            Dispatcher.UIThread.RunJobs();
            Assert.True(hover.IsLive(colB, folderB));

            // Exiting active column B collapses it cleanly.
            hover.Update(colB, FolderPhotoCoverStyle.PortfolioWindowsYellow, null, 32);
            Dispatcher.UIThread.RunJobs();
            Assert.False(hover.IsExpanded);
            Assert.Equal(["/tmp/pp-col-a", "/tmp/pp-col-b"], requested);
        }
        finally
        {
            colA.DetachImages();
            colB.DetachImages();
            images.Clear();
            ViewMotion.ForceReducedMotionForTesting = null;
            window.Close();
        }
    }
}
