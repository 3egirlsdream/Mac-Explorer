using System.Linq;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SuperPreviewStepParityTests
{
    [Fact]
    public void StandalonePreviewOrderPreservesSelectableOrderAndSkipsFolderArchiveAndMembers()
    {
        var first = new FileSystemEntry { Name = "A.jpg", FullPath = "/synthetic/A.jpg" };
        var folder = new FileSystemEntry { Name = "folder", FullPath = "/synthetic/folder", IsDirectory = true };
        var archive = new FileSystemEntry { Name = "archive.zip", FullPath = "/synthetic/archive.zip" };
        var member = new FileSystemEntry
        {
            Name = "member.jpg",
            FullPath = ArchivePathHelper.Build("/synthetic/archive.zip", "member.jpg")
        };
        var second = new FileSystemEntry { Name = "B.jpg", FullPath = "/synthetic/B.jpg" };
        var order = SuperPreviewView.GetStandalonePreviewOrder([first, folder, archive, member, second], null);
        Assert.Equal(new[] { first, second }, order.ToArray());
    }
}
