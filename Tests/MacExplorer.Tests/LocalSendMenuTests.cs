using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Views.Dialogs;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "LocalSend")]
public sealed class LocalSendMenuViewModelTests : FileListViewModelTestBase
{
    [AvaloniaFact(Explicit = true)]
    public async Task LocalSendMenuAppearsOnlyForEnabledLocalEntries()
    {
        var root = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "fk-localsend-menu");
        var files = new FakeFileService(root);
        var local = new FileSystemEntry { FullPath = Path.Combine(root, "file.txt"), Name = "file.txt" };
        files.Seed(local);
        var service = new FakeLocalSend();
        using var vm = CreateViewModel(files, localSendService: service);
        await vm.RefreshAsync();
        var fast = await vm.LoadCompleteFileContextMenuAsync(local);
        var sendTo = Assert.Single(fast, action => action.Label == "发送");
        var localSend = Assert.Single(sendTo.SubItems!);
        Assert.Equal("LocalSend（输入 IP…）", localSend.Label);
        Assert.NotNull(localSend.IconImage);
        Assert.Null(localSend.LoadSubItemsAsync);
        Assert.NotNull(localSend.Execute);
        service.IsEnabled = false;
        Assert.DoesNotContain(await vm.LoadCompleteFileContextMenuAsync(local), action => action.Label == "发送");
        service.IsEnabled = true;
        var remote = new FileSystemEntry { FullPath = VirtualPath.BuildRemotePath("host", "/file.txt"), Name = "file.txt" };
        Assert.DoesNotContain(await vm.LoadCompleteFileContextMenuAsync(remote), action => action.Label == "发送");
        var invalid = new FileSystemEntry { FullPath = "sftp://host/file.txt", Name = "file.txt" };
        Assert.DoesNotContain(await vm.LoadCompleteFileContextMenuAsync(invalid), action => action.Label == "发送");
        using var browseVm = CreateViewModel(files, browseOnly: true, localSendService: service);
        Assert.Empty(await browseVm.LoadCompleteFileContextMenuAsync(local));
        var navigation = new NavigationViewModel(files) { CurrentPath = vm.TrashPath, IsHomePage = false };
        using var trashVm = CreateViewModel(files, navigation: navigation, localSendService: service);
        Assert.DoesNotContain(await trashVm.LoadCompleteFileContextMenuAsync(local), action => action.Label == "发送");
    }

    [AvaloniaFact(Explicit = true)]
    public async Task ConnectingByIpSendsTheSelectedFile()
    {
        var root = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "fk-localsend-menu");
        var files = new FakeFileService(root);
        var entry = new FileSystemEntry { FullPath = Path.Combine(root, "file.txt"), Name = "file.txt" };
        files.Seed(entry);
        var service = new FakeLocalSend();
        using var vm = CreateViewModel(files, localSendService: service);
        var owner = new Window();
        owner.Styles.Add(new FluentTheme());
        owner.Show();
        vm.SetOwnerWindow(owner);
        try
        {
            await vm.RefreshAsync();
            var menu = await vm.LoadCompleteFileContextMenuAsync(entry);
            var send = Assert.Single(menu, action => action.Label == "发送");
            var execute = Assert.Single(send.SubItems!, action => action.Tag == "localsend-manual").Execute!;

            var cancelled = execute();
            var first = Assert.IsType<LocalSendAddressDialog>(Assert.Single(owner.OwnedWindows));
            first.FindControl<Button>("CancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await cancelled;
            Assert.False(service.Sent.Task.IsCompleted);

            var sending = execute();
            var dialog = Assert.IsType<LocalSendAddressDialog>(Assert.Single(owner.OwnedWindows));
            dialog.FindControl<TextBox>("AddressBox")!.Text = "127.0.0.1";
            dialog.FindControl<TextBox>("PortBox")!.Text = "53400";
            dialog.FindControl<Button>("ConnectButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await sending;
            var sent = await service.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("127.0.0.1", sent.Device.Address);
            Assert.Equal(53400, sent.Device.Port);
            Assert.Equal([entry.FullPath], sent.Paths);
            Assert.Empty(owner.OwnedWindows);
        }
        finally
        {
            foreach (var dialog in owner.OwnedWindows.ToArray()) dialog.Close();
            owner.Close();
        }
    }

    [AvaloniaFact(Explicit = true)]
    public void ManualAddressDialogKeepsActionsVisibleWithLongStatus()
    {
        var dialog = new LocalSendAddressDialog(new FakeLocalSend());
        dialog.Styles.Add(new FluentTheme());
        dialog.FindControl<TextBlock>("StatusText")!.Text = string.Join(' ', Enumerable.Repeat("连接失败：设备名称很长", 30));
        dialog.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var button = dialog.FindControl<Button>("ConnectButton")!;
            var bottom = button.TranslatePoint(new Point(0, button.Bounds.Height), dialog);
            Assert.NotNull(bottom);
            Assert.True(bottom.Value.Y <= dialog.ClientSize.Height + 1);
            Assert.True(dialog.Bounds.Height <= 300);
        }
        finally { dialog.Close(); Dispatcher.UIThread.RunJobs(); }
    }

}

public abstract partial class FileListViewModelTestBase
{
    protected sealed class FakeLocalSend : ILocalSendService
    {
        public bool IsEnabled = true;
        public TaskCompletionSource<(LocalSendDevice Device, IReadOnlyList<string> Paths)> Sent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Enabled => IsEnabled;
        public string? LastError => null;
        public int ListeningPort => 53317;
        public string Alias { get; set; } = "Test";
        public string ReceiveDirectory { get; set; } = OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath();
        public Func<LocalSendIncomingRequest, CancellationToken, Task<LocalSendReceiveDecision>>? ConfirmReceiveAsync { get; set; }
        public Func<CancellationToken, Task<string?>>? RequestPinAsync { get; set; }
        public Task StartReceivingAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task StopReceivingAsync() => Task.CompletedTask;
        public Task<LocalSendDevice> ConnectByAddressAsync(string address, int port, CancellationToken token)
            => Task.FromResult(new LocalSendDevice("Manual device", new string('b', 64), address, port, "https"));
        public Task SetEnabledAsync(bool enabled) { IsEnabled = enabled; return Task.CompletedTask; }
        public Task SendAsync(LocalSendDevice device, IReadOnlyList<string> paths)
        {
            Sent.TrySetResult((device, paths));
            return Task.CompletedTask;
        }
    }

}
