using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using MacExplorer.Views.Dialogs;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "FileList")]
public sealed class FileInteractionReturnTests : FileListViewModelTestBase
{
    [AvaloniaTheory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshPreservesSelectionMadeWhileEnumerationIsWaiting(bool clearSelection)
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync(entries: 3);
        var vm = fixture.Model.FileList;
        vm.SelectEntry(vm.Entries[0]);
        var next = vm.Entries[1];
        var allowEnumeration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enumerating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Files.BeforeEnumerate = (_, cancel) =>
        {
            enumerating.TrySetResult();
            return allowEnumeration.Task.WaitAsync(cancel);
        };

        var refresh = vm.RefreshAsync();
        try
        {
            await enumerating.Task.WaitAsync(TestContext.Current.CancellationToken);
            if (clearSelection) vm.ClearSelection();
            else vm.SelectEntry(next);
        }
        finally { allowEnumeration.TrySetResult(); }

        await refresh;
        if (clearSelection) Assert.Empty(vm.SelectedEntries);
        else Assert.Equal(next.FullPath, Assert.Single(vm.SelectedEntries).FullPath);
    }

    [AvaloniaFact(Explicit = true)]
    public async Task CompressionRequestedWhileDeleteCompletesOpensAfterDelete()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync(entries: 3);
        var vm = fixture.Model.FileList;
        vm.ConfirmBeforeTrash = true;
        vm.SelectEntry(vm.Entries[0]);
        await vm.RequestDeleteSelectedAsync();
        Dispatcher.UIThread.RunJobs();
        var confirmation = Assert.IsType<ConfirmDialog>(Assert.Single(fixture.Window.OwnedWindows));

        var allowDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Files.BeforeDelete = () =>
        {
            deleting.TrySetResult();
            return allowDelete.Task;
        };
        confirmation.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        try
        {
            await deleting.Task.WaitAsync(TestContext.Current.CancellationToken);
            vm.SelectEntry(vm.Entries[1]);
            vm.ShowCompressDialog();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsCompressDialogVisible);
            Assert.Empty(fixture.Window.OwnedWindows);
        }
        finally { allowDelete.TrySetResult(); }

        var timeout = DateTime.UtcNow.AddSeconds(4);
        while (fixture.Window.OwnedWindows.Count == 0)
        {
            Assert.True(DateTime.UtcNow < timeout, "The pending compression dialog did not open.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        var compression = Assert.IsType<CompressDialog>(Assert.Single(fixture.Window.OwnedWindows));
        compression.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.IsCompressDialogVisible);
    }
}
