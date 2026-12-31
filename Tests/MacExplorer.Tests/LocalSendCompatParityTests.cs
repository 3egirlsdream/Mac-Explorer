using Input = global::AwAUI.UI.Input;
using CompatWindow = Avalonia.Controls.Window;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Services;
using MacExplorer.Styles;
using MacExplorer.Views.Dialogs;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwModalHost")]
public sealed class LocalSendCompatParityTests : IDisposable
{
    public LocalSendCompatParityTests()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    private sealed class FakeLocalSendService : ILocalSendService
    {
        public bool Enabled { get; set; } = true;
        public string? LastError => null;
        public int ListeningPort => 0;
        public string Alias { get; set; } = "FakeSelf";
        public string ReceiveDirectory { get; set; } = "/virtual/received";
        public Func<LocalSendIncomingRequest, CancellationToken, Task<LocalSendReceiveDecision>>? ConfirmReceiveAsync { get; set; }
        public Func<CancellationToken, Task<string?>>? RequestPinAsync { get; set; }

        public Func<string, int, CancellationToken, Task<LocalSendDevice>>? OnConnect { get; set; }
        public Func<LocalSendDevice, IReadOnlyList<string>, Task>? OnSend { get; set; }

        public List<(string Address, int Port, CancellationToken Token)> ConnectCalls { get; } = [];
        public List<(LocalSendDevice Device, string[] Paths)> SendCalls { get; } = [];

        public Task StartReceivingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopReceivingAsync() => Task.CompletedTask;
        public Task SetEnabledAsync(bool enabled) { Enabled = enabled; return Task.CompletedTask; }

        public Task<LocalSendDevice> ConnectByAddressAsync(string address, int port, CancellationToken cancellationToken)
        {
            lock (ConnectCalls)
                ConnectCalls.Add((address, port, cancellationToken));

            if (OnConnect != null)
                return OnConnect(address, port, cancellationToken);

            return Task.FromResult(new LocalSendDevice("PeerDevice", new string('a', 64), address, port, "https"));
        }

        public Task SendAsync(LocalSendDevice device, IReadOnlyList<string> paths)
        {
            var copy = paths.ToArray();
            lock (SendCalls)
                SendCalls.Add((device, copy));

            return OnSend != null ? OnSend(device, copy) : Task.CompletedTask;
        }
    }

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

    private static Input FindInput(Node root, string dataRole)
    {
        var found = FindElement(root, el => el is Input && TryGetAttribute(el, "data-role") == dataRole);
        return Assert.IsType<Input>(found);
    }

    private static Div FindButton(Node root, string dataAction)
    {
        var found = FindElement(root, el => el is Div && TryGetAttribute(el, "data-action") == dataAction);
        return Assert.IsType<Div>(found);
    }

    private static ElementNode? FindElement(Node? node, Func<ElementNode, bool> predicate)
    {
        if (node is not ElementNode el) return null;
        if (predicate(el)) return el;
        foreach (var child in el.Children)
        {
            if (FindElement(child, predicate) is { } match)
                return match;
        }
        return null;
    }

    private static void TypeInto(Input input, string value)
    {
        Assert.NotNull(input.OnInput);
        input.OnInput!(new InputEvent("input", value));
    }

    private static void Click(Div button)
    {
        Assert.NotNull(button.OnClick);
        button.OnClick!(new PointerEvent("click", false));
    }

    [Fact]
    public async Task ShowDialog_ReturnsConnectedPeer_WithoutCallingSendAsync_WhenOwnerAwWindowIsNull()
    {
        var expectedPeer = new LocalSendDevice("CompatPeer", new string('a', 64), "192.168.10.25", 53320, "https");
        var fake = new FakeLocalSendService
        {
            OnConnect = (addr, port, _) => Task.FromResult(expectedPeer with { Address = addr, Port = port })
        };

        var owner = new CompatWindow();
        Assert.Null(owner.AwWindow);

        var dialogTask = new LocalSendAddressDialog(fake).ShowDialog<LocalSendDevice?>(owner);

        var entry = Assert.Single(AwModalHost.Snapshot());
        var content = Assert.IsType<AwLocalSendAddressDialog.LocalSendAddressContent>(entry.ContentFactory(() => { }));
        var root = content.BuildForTest();
        TypeInto(FindInput(root, "localsend-address-input"), "192.168.10.25");
        TypeInto(FindInput(root, "localsend-port-input"), "53320");
        entry.OnEnterConfirm!();

        var peer = await dialogTask;

        Assert.Equal(expectedPeer, peer);
        Assert.False(AwModalHost.HasOpenModal);
        var connect = Assert.Single(fake.ConnectCalls);
        Assert.Equal("192.168.10.25", connect.Address);
        Assert.Equal(53320, connect.Port);
        Assert.Empty(fake.SendCalls);
    }

    [Fact]
    public async Task ShowDialog_WithFilesPassedToCtor_StillDoesNotCallSendAsync()
    {
        var expectedPeer = new LocalSendDevice("NoDuplicatePeer", new string('b', 64), "10.0.0.42", 53317, "https");
        var fake = new FakeLocalSendService
        {
            OnConnect = (_, _, _) => Task.FromResult(expectedPeer)
        };

        string[] paths = ["/virtual/report.pdf"];
        var dialogTask = new LocalSendAddressDialog(fake, paths).ShowDialog<LocalSendDevice?>(new CompatWindow());

        var entry = Assert.Single(AwModalHost.Snapshot());
        var content = Assert.IsType<AwLocalSendAddressDialog.LocalSendAddressContent>(entry.ContentFactory(() => { }));
        TypeInto(FindInput(content.BuildForTest(), "localsend-address-input"), "10.0.0.42");
        entry.OnEnterConfirm!();

        var peer = await dialogTask;

        Assert.Equal(expectedPeer, peer);
        Assert.Empty(fake.SendCalls);

        // Mirrors FileListViewModel caller responsibility: send once after dialog resolves.
        await fake.SendAsync(peer!, paths);
        var sent = Assert.Single(fake.SendCalls);
        Assert.Equal(expectedPeer, sent.Device);
        Assert.Equal(paths, sent.Paths);
    }

    [Fact]
    public async Task ShowDialog_ReturnsNull_WhenCancelledOrDismissed_AndNeverCallsSendAsync()
    {
        var fake = new FakeLocalSendService();
        var owner = new CompatWindow();

        // 1. Cancel button before connecting
        var cancelTask = new LocalSendAddressDialog(fake).ShowDialog<LocalSendDevice?>(owner);
        var cancelEntry = Assert.Single(AwModalHost.Snapshot());
        var cancelContent = Assert.IsType<AwLocalSendAddressDialog.LocalSendAddressContent>(cancelEntry.ContentFactory(() => { }));
        Click(FindButton(cancelContent.BuildForTest(), "cancel"));

        Assert.Null(await cancelTask);
        Assert.False(AwModalHost.HasOpenModal);
        Assert.Empty(fake.ConnectCalls);
        Assert.Empty(fake.SendCalls);

        // 2. Modal dismissed while connecting
        var latePeerGate = new TaskCompletionSource<LocalSendDevice>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.OnConnect = (_, _, _) => latePeerGate.Task;

        var dismissTask = new LocalSendAddressDialog(fake).ShowDialog<LocalSendDevice?>(owner);
        var dismissEntry = Assert.Single(AwModalHost.Snapshot());
        var dismissContent = Assert.IsType<AwLocalSendAddressDialog.LocalSendAddressContent>(dismissEntry.ContentFactory(() => { }));
        TypeInto(FindInput(dismissContent.BuildForTest(), "localsend-address-input"), "192.168.10.60");
        dismissEntry.OnEnterConfirm!();

        var call = Assert.Single(fake.ConnectCalls);
        Assert.False(call.Token.IsCancellationRequested);

        AwModalHost.DismissTop();

        Assert.Null(await dismissTask);
        Assert.False(AwModalHost.HasOpenModal);
        Assert.True(call.Token.IsCancellationRequested);

        latePeerGate.SetResult(new LocalSendDevice("LatePeer", new string('c', 64), "192.168.10.60", 53317, "https"));
        await dismissContent.InFlightConnectTask!;
        Assert.Empty(fake.SendCalls);
    }

    [Fact]
    public async Task ShowDialog_WhenServiceIsNullOrInvalid_ReturnsDefaultSafelyWithoutOpeningModal()
    {
        var owner = new CompatWindow();

        Assert.Null(await new LocalSendAddressDialog().ShowDialog<LocalSendDevice?>(owner));
        Assert.Null(await new LocalSendAddressDialog(null).ShowDialog<LocalSendDevice?>(owner));
        Assert.Null(await new LocalSendAddressDialog("not-a-service").ShowDialog<LocalSendDevice?>(owner));
        Assert.Equal(0, await new LocalSendAddressDialog().ShowDialog<int>(owner));
        Assert.False(AwModalHost.HasOpenModal);
    }

    [Fact]
    public async Task ShowDialog_WithNonMatchingReturnType_ReturnsDefaultAndDoesNotSend()
    {
        var fake = new FakeLocalSendService();
        var dialogTask = new LocalSendAddressDialog(fake).ShowDialog<string?>(new CompatWindow());

        var entry = Assert.Single(AwModalHost.Snapshot());
        var content = Assert.IsType<AwLocalSendAddressDialog.LocalSendAddressContent>(entry.ContentFactory(() => { }));
        TypeInto(FindInput(content.BuildForTest(), "localsend-address-input"), "192.168.10.70");
        entry.OnEnterConfirm!();

        Assert.Null(await dialogTask);
        Assert.False(AwModalHost.HasOpenModal);
        Assert.Single(fake.ConnectCalls);
        Assert.Empty(fake.SendCalls);
    }

    [Fact]
    public async Task ShowModal_PreservesDirectConnectAndSendBehavior()
    {
        var expectedPeer = new LocalSendDevice("DirectPeer", new string('d', 64), "192.168.10.80", 53317, "https");
        var fake = new FakeLocalSendService
        {
            OnConnect = (addr, port, _) => Task.FromResult(expectedPeer with { Address = addr, Port = port })
        };

        string[] paths = ["/virtual/direct-1.txt", "/virtual/direct-2.txt"];
        new LocalSendAddressDialog(fake, paths).ShowModal();

        var entry = Assert.Single(AwModalHost.Snapshot());
        var content = Assert.IsType<AwLocalSendAddressDialog.LocalSendAddressContent>(entry.ContentFactory(() => { }));
        TypeInto(FindInput(content.BuildForTest(), "localsend-address-input"), "192.168.10.80");
        entry.OnEnterConfirm!();

        Assert.NotNull(content.InFlightConnectTask);
        await content.InFlightConnectTask!;

        Assert.False(AwModalHost.HasOpenModal);
        var connect = Assert.Single(fake.ConnectCalls);
        Assert.Equal("192.168.10.80", connect.Address);
        Assert.Equal(53317, connect.Port);
        var sent = Assert.Single(fake.SendCalls);
        Assert.Equal(expectedPeer, sent.Device);
        Assert.Equal(paths, sent.Paths);
    }
}
