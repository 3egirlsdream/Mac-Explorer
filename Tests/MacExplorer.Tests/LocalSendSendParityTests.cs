using Input = global::AwAUI.UI.Input;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwModalHost")]
public sealed class LocalSendSendParityTests : IDisposable
{
    public LocalSendSendParityTests()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    // ── Pure in-memory fake ILocalSendService (zero real network / zero user data) ──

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

    // ── Node tree helpers ──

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

    private static Span? TryFindStatus(Node root)
        => FindElement(root, el => el is Span && TryGetAttribute(el, "data-role") == "localsend-status") as Span;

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

    private static string ReadSpanText(Span span)
    {
        foreach (var ch in span.Children)
        {
            if (ch is TextNode tn) return tn.Text;
            if (ch is Text t) return t.Content;
        }
        return string.Empty;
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

    // ── 1. Initial UI parity: independent address + default port 53317 ──

    [Fact]
    public void DialogLayout_HasIndependentAddressAndDefaultPort53317()
    {
        var fake = new FakeLocalSendService();
        AwCoreDialogs.ShowLocalSendDialog(fake, ["/virtual/file1.txt"]);

        var entry = Assert.Single(AwModalHost.Snapshot());
        Assert.Equal(LocalizationText.Get("ui.494"), entry.Title);
        Assert.Equal(380, entry.Width);

        var content = Assert.IsType<AwLocalSendAddressDialog.LocalSendAddressContent>(entry.ContentFactory(() => { }));
        var root = content.BuildForTest();

        var addressInput = FindInput(root, "localsend-address-input");
        var portInput = FindInput(root, "localsend-port-input");
        var cancelBtn = FindButton(root, "cancel");
        var connectBtn = FindButton(root, "connect");

        Assert.Equal(string.Empty, addressInput.Value);
        Assert.Equal("192.168.1.10", addressInput.Placeholder);
        Assert.Equal("53317", portInput.Value);
        Assert.NotNull(cancelBtn.OnClick);
        Assert.NotNull(connectBtn.OnClick);
        Assert.Null(TryFindStatus(root));
        Assert.Empty(fake.ConnectCalls);
        Assert.Empty(fake.SendCalls);
    }

    // ── 2. Empty address & bad ports: rejected locally, zero connect/send, modal stays open ──

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyAddress_ShowsValidationError_WithoutConnectingOrClosing(string rawAddress)
    {
        var fake = new FakeLocalSendService();
        var (_, content) = AwLocalSendAddressDialog.ShowSendForTest(fake, ["/virtual/a.txt"]);

        var root = content.BuildForTest();
        TypeInto(FindInput(root, "localsend-address-input"), rawAddress);
        Click(FindButton(root, "connect"));

        Assert.True(AwModalHost.HasOpenModal);
        Assert.Empty(fake.ConnectCalls);
        Assert.Empty(fake.SendCalls);
        Assert.Equal(LocalizationText.Get("localsend.invalid_ip"), content.StatusText);

        var updated = content.BuildForTest();
        var status = TryFindStatus(updated);
        Assert.NotNull(status);
        Assert.Equal(LocalizationText.Get("localsend.invalid_ip"), ReadSpanText(status!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("65536")]
    [InlineData("99999")]
    [InlineData("+53317")]
    public void InvalidPort_ShowsValidationError_WithoutConnectingOrClosing(string badPort)
    {
        var fake = new FakeLocalSendService();
        var (_, content) = AwLocalSendAddressDialog.ShowSendForTest(fake, ["/virtual/a.txt"]);

        var root = content.BuildForTest();
        TypeInto(FindInput(root, "localsend-address-input"), "192.168.1.42");
        TypeInto(FindInput(root, "localsend-port-input"), badPort);
        Click(FindButton(root, "connect"));

        Assert.True(AwModalHost.HasOpenModal);
        Assert.Empty(fake.ConnectCalls);
        Assert.Empty(fake.SendCalls);
        Assert.Equal(LocalizationText.Get("端口须为 1–65535。"), content.StatusText);

        var updated = content.BuildForTest();
        var status = TryFindStatus(updated);
        Assert.NotNull(status);
        Assert.Equal(LocalizationText.Get("端口须为 1–65535。"), ReadSpanText(status!));
    }

    // ── 3. Connect failure & timeout keep dialog open and allow retry to succeed ──

    [Fact]
    public async Task ConnectFailureAndTimeout_KeepDialogOpen_AndRetrySucceedsOnce()
    {
        var expectedPeer = new LocalSendDevice("Studio Mac", new string('b', 64), "192.168.1.88", 53318, "https");
        var attempt = 0;
        var fake = new FakeLocalSendService
        {
            OnConnect = (addr, port, _) =>
            {
                attempt++;
                if (attempt == 1)
                    return Task.FromException<LocalSendDevice>(new IOException("Connection refused"));
                if (attempt == 2)
                    return Task.FromException<LocalSendDevice>(new OperationCanceledException());
                return Task.FromResult(expectedPeer);
            }
        };

        string[] paths = ["/virtual/doc.pdf", "/virtual/img.png"];
        var (_, content) = AwLocalSendAddressDialog.ShowSendForTest(fake, paths);

        var root = content.BuildForTest();
        TypeInto(FindInput(root, "localsend-address-input"), " 192.168.1.88 ");
        TypeInto(FindInput(root, "localsend-port-input"), "53318");

        // Attempt 1: network exception -> error status, stays open, controls re-enabled, zero SendAsync
        await content.TryConnectAsync();
        Assert.True(AwModalHost.HasOpenModal);
        Assert.False(content.IsConnecting);
        Assert.Equal(LocalizationText.Get("连接失败：") + "Connection refused", content.StatusText);
        Assert.Empty(fake.SendCalls);
        Assert.NotNull(FindButton(content.BuildForTest(), "connect").OnClick);

        // Attempt 2: internal timeout (OperationCanceledException while modal still open & service Enabled)
        await content.TryConnectAsync();
        Assert.True(AwModalHost.HasOpenModal);
        Assert.False(content.IsConnecting);
        Assert.Equal(LocalizationText.Get("连接超时。"), content.StatusText);
        Assert.Empty(fake.SendCalls);

        // Attempt 3: succeeds -> closes modal and invokes real SendAsync(peer, paths) once
        await content.TryConnectAsync();
        Assert.False(AwModalHost.HasOpenModal);
        Assert.Equal(3, fake.ConnectCalls.Count);
        Assert.All(fake.ConnectCalls, c =>
        {
            Assert.Equal("192.168.1.88", c.Address);
            Assert.Equal(53318, c.Port);
        });
        var sent = Assert.Single(fake.SendCalls);
        Assert.Equal(expectedPeer, sent.Device);
        Assert.Equal(paths, sent.Paths);
    }

    // ── 4. Success via AwCoreDialogs.ShowLocalSendDialog: verified peer + exact paths sent once ──

    [Fact]
    public async Task ShowLocalSendDialog_Success_CallsRealConnectAndSendOnceWithExactPeerAndPaths()
    {
        var expectedPeer = new LocalSendDevice("Receiver iPad", new string('c', 64), "10.0.0.15", 53317, "https");
        var fake = new FakeLocalSendService
        {
            OnConnect = (addr, port, _) => Task.FromResult(expectedPeer with { Address = addr, Port = port })
        };

        var existingToastIds = ToastManager.Snapshot().Select(t => t.Id).ToHashSet();

        var inputPaths = new List<string> { "/virtual/alpha.txt", "/virtual/beta.md" };
        AwCoreDialogs.ShowLocalSendDialog(fake, inputPaths);

        // Mutating caller list after opening dialog must not alter snapshot sent later
        inputPaths.Add("/virtual/mutated.txt");

        var entry = Assert.Single(AwModalHost.Snapshot());
        var content = Assert.IsType<AwLocalSendAddressDialog.LocalSendAddressContent>(entry.ContentFactory(() => { }));
        var root = content.BuildForTest();

        TypeInto(FindInput(root, "localsend-address-input"), "10.0.0.15");
        // Keep default port 53317; trigger via Enter confirm
        entry.OnEnterConfirm!();

        Assert.NotNull(content.InFlightConnectTask);
        await content.InFlightConnectTask!;

        Assert.False(AwModalHost.HasOpenModal);
        var connect = Assert.Single(fake.ConnectCalls);
        Assert.Equal("10.0.0.15", connect.Address);
        Assert.Equal(53317, connect.Port);

        var send = Assert.Single(fake.SendCalls);
        Assert.Equal(expectedPeer, send.Device);
        Assert.Equal(["/virtual/alpha.txt", "/virtual/beta.md"], send.Paths);

        // Must NOT fake success with the old "正在发送到 ..." toast
        var newToasts = ToastManager.Snapshot().Where(t => !existingToastIds.Contains(t.Id)).ToArray();
        Assert.DoesNotContain(newToasts, t => t.Message.Contains("正在发送到", StringComparison.Ordinal));

        // Repeated Enter after completion must not send again
        entry.OnEnterConfirm!();
        Assert.Single(fake.ConnectCalls);
        Assert.Single(fake.SendCalls);
    }

    // ── 5. In-flight connect blocks duplicate submits & disables inputs/button ──

    [Fact]
    public async Task WhileConnecting_BlocksDuplicateSubmits_DisablesControls_AndSendsOnlyOnce()
    {
        var connectGate = new TaskCompletionSource<LocalSendDevice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeLocalSendService
        {
            OnConnect = (_, _, _) => connectGate.Task
        };

        AwCoreDialogs.ShowLocalSendDialog(fake, ["/virtual/once.bin"]);
        var entry = Assert.Single(AwModalHost.Snapshot());
        var content = Assert.IsType<AwLocalSendAddressDialog.LocalSendAddressContent>(entry.ContentFactory(() => { }));

        var initialTree = content.BuildForTest();
        TypeInto(FindInput(initialTree, "localsend-address-input"), "192.168.1.20");

        // Trigger connect once
        Click(FindButton(initialTree, "connect"));
        Assert.True(content.IsConnecting);
        Assert.Single(fake.ConnectCalls);
        Assert.Equal(LocalizationText.Get("正在连接…"), content.StatusText);

        // Inspect UI while connecting: connect button disabled, inputs disabled and ignore edits, cancel still enabled
        var busyTree = content.BuildForTest();
        var busyConnectBtn = FindButton(busyTree, "connect");
        var busyCancelBtn = FindButton(busyTree, "cancel");
        var busyAddr = FindInput(busyTree, "localsend-address-input");
        var busyPort = FindInput(busyTree, "localsend-port-input");

        Assert.Null(busyConnectBtn.OnClick);
        Assert.Contains("disabled", busyConnectBtn.Class.Text ?? string.Empty);
        Assert.Equal("true", TryGetAttribute(busyConnectBtn, "aria-disabled"));
        Assert.NotNull(busyCancelBtn.OnClick);
        Assert.Equal("true", TryGetAttribute(busyAddr, "disabled"));
        Assert.Equal("true", TryGetAttribute(busyPort, "disabled"));

        // Typing into inputs while connecting must be ignored
        TypeInto(busyAddr, "192.168.1.99");
        TypeInto(busyPort, "12345");
        Assert.Equal("192.168.1.20", content.Address);
        Assert.Equal("53317", content.PortText);

        // Duplicate Enter / OnSubmit / TryConnectAsync while connecting must NOT start a second handshake
        entry.OnEnterConfirm!();
        busyAddr.OnSubmit!(new SubmitEvent("submit"));
        busyPort.OnSubmit!(new SubmitEvent("submit"));
        await content.TryConnectAsync();
        Assert.Single(fake.ConnectCalls);
        Assert.Empty(fake.SendCalls);

        // Complete the single in-flight handshake -> sends exactly once
        var peer = new LocalSendDevice("Target", new string('d', 64), "192.168.1.20", 53317, "https");
        connectGate.SetResult(peer);
        await content.InFlightConnectTask!;

        Assert.False(AwModalHost.HasOpenModal);
        Assert.Single(fake.ConnectCalls);
        var sent = Assert.Single(fake.SendCalls);
        Assert.Equal(peer, sent.Device);
        Assert.Equal(["/virtual/once.bin"], sent.Paths);
    }

    // ── 6. Cancel button while connecting cancels token and prevents late SendAsync ──

    [Fact]
    public async Task CancelWhileConnecting_CancelsToken_AndLatePeerNeverTriggersSend()
    {
        var latePeerGate = new TaskCompletionSource<LocalSendDevice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeLocalSendService
        {
            // Intentionally ignores CancellationToken to test late-arrival guard
            OnConnect = (_, _, _) => latePeerGate.Task
        };

        var (_, content) = AwLocalSendAddressDialog.ShowSendForTest(fake, ["/virtual/secret.txt"]);
        var root = content.BuildForTest();
        TypeInto(FindInput(root, "localsend-address-input"), "192.168.1.50");
        Click(FindButton(root, "connect"));

        var call = Assert.Single(fake.ConnectCalls);
        Assert.False(call.Token.IsCancellationRequested);

        // Click Cancel button while connecting
        Click(FindButton(content.BuildForTest(), "cancel"));

        Assert.False(AwModalHost.HasOpenModal);
        Assert.True(call.Token.IsCancellationRequested);

        // Handshake resolves AFTER cancel -> must NOT call SendAsync!
        latePeerGate.SetResult(new LocalSendDevice("LatePeer", new string('e', 64), "192.168.1.50", 53317, "https"));
        await content.InFlightConnectTask!;

        Assert.Empty(fake.SendCalls);
    }

    // ── 7. Modal dismiss (Escape / backdrop / CloseAll) while connecting cancels token and prevents late SendAsync ──

    [Fact]
    public async Task DismissModalWhileConnecting_CancelsToken_AndLatePeerNeverTriggersSend()
    {
        var latePeerGate = new TaskCompletionSource<LocalSendDevice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeLocalSendService
        {
            OnConnect = (_, _, _) => latePeerGate.Task
        };

        AwCoreDialogs.ShowLocalSendDialog(fake, ["/virtual/dismissed.txt"]);
        var entry = Assert.Single(AwModalHost.Snapshot());
        var content = Assert.IsType<AwLocalSendAddressDialog.LocalSendAddressContent>(entry.ContentFactory(() => { }));

        var root = content.BuildForTest();
        TypeInto(FindInput(root, "localsend-address-input"), "192.168.1.60");
        entry.OnEnterConfirm!();

        var call = Assert.Single(fake.ConnectCalls);
        Assert.False(call.Token.IsCancellationRequested);

        // Dismiss top modal (same path as Escape key / close dot / backdrop click)
        AwModalHost.DismissTop();

        Assert.False(AwModalHost.HasOpenModal);
        Assert.True(call.Token.IsCancellationRequested);

        // Even if the peer responds late after modal dismissal, SendAsync must never run
        latePeerGate.SetResult(new LocalSendDevice("LateAfterDismiss", new string('f', 64), "192.168.1.60", 53317, "https"));
        await content.InFlightConnectTask!;

        Assert.Empty(fake.SendCalls);
    }

    // ── 8. Disabled service on timeout/cancel shows "LocalSend 已关闭。" ──

    [Fact]
    public async Task OperationCanceledWhenServiceDisabled_ShowsDisabledStatus_AndDoesNotSend()
    {
        var fake = new FakeLocalSendService
        {
            Enabled = false,
            OnConnect = (_, _, _) => Task.FromException<LocalSendDevice>(new OperationCanceledException())
        };

        var (_, content) = AwLocalSendAddressDialog.ShowSendForTest(fake, ["/virtual/file.txt"]);
        var root = content.BuildForTest();
        TypeInto(FindInput(root, "localsend-address-input"), "192.168.1.77");

        await content.TryConnectAsync();

        Assert.True(AwModalHost.HasOpenModal);
        Assert.Equal(LocalizationText.Get("LocalSend 已关闭。"), content.StatusText);
        Assert.Empty(fake.SendCalls);
    }

    // ── 9. Direct close + OnUnmount while connecting prevents late SendAsync ──

    [Fact]
    public async Task CloseAndUnmountWhileConnecting_CancelsToken_AndLatePeerNeverTriggersSend()
    {
        var latePeerGate = new TaskCompletionSource<LocalSendDevice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeLocalSendService
        {
            OnConnect = (_, _, _) => latePeerGate.Task
        };

        var (modalId, content) = AwLocalSendAddressDialog.ShowSendForTest(fake, ["/virtual/unmounted.txt"]);
        var root = content.BuildForTest();
        TypeInto(FindInput(root, "localsend-address-input"), "192.168.1.90");
        Click(FindButton(root, "connect"));

        var call = Assert.Single(fake.ConnectCalls);
        Assert.False(call.Token.IsCancellationRequested);

        // Simulate host closing modal by ID and unmounting the component
        AwModalHost.Close(modalId);
        var onUnmount = typeof(AwLocalSendAddressDialog.LocalSendAddressContent)
            .GetMethod("OnUnmount", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(onUnmount);
        onUnmount!.Invoke(content, null);

        Assert.False(AwModalHost.HasOpenModal);
        Assert.True(call.Token.IsCancellationRequested);

        latePeerGate.SetResult(new LocalSendDevice("LateAfterUnmount", new string('1', 64), "192.168.1.90", 53317, "https"));
        await content.InFlightConnectTask!;

        Assert.Empty(fake.SendCalls);
    }

    // ── 10. ShowDialogAsync parity with LocalSendAddressDialog.ShowDialog<LocalSendDevice?> ──

    [Fact]
    public async Task ShowDialogAsync_ReturnsPeerOnSuccess_AndNullOnExternalCancel()
    {
        var expectedPeer = new LocalSendDevice("AsyncPeer", new string('2', 64), "192.168.2.10", 53317, "https");
        var fake = new FakeLocalSendService
        {
            OnConnect = (_, _, _) => Task.FromResult(expectedPeer)
        };

        var dialogTask = AwLocalSendAddressDialog.ShowDialogAsync(fake);
        var entry = Assert.Single(AwModalHost.Snapshot());
        var content = Assert.IsType<AwLocalSendAddressDialog.LocalSendAddressContent>(entry.ContentFactory(() => { }));
        TypeInto(FindInput(content.BuildForTest(), "localsend-address-input"), "192.168.2.10");
        entry.OnEnterConfirm!();

        Assert.Equal(expectedPeer, await dialogTask);
        Assert.False(AwModalHost.HasOpenModal);

        using var cts = new CancellationTokenSource();
        var cancelledTask = AwLocalSendAddressDialog.ShowDialogAsync(fake, cts.Token);
        Assert.True(AwModalHost.HasOpenModal);
        cts.Cancel();
        Assert.Null(await cancelledTask);
        Assert.False(AwModalHost.HasOpenModal);
    }

    // ── 11. P0 race: handshake succeeds on background thread, UI callback delayed -> Cancel before drain -> SendAsync = 0 ──

    [Fact]
    public async Task HandshakeSucceedsBeforeUiCallbackDrains_UserCancelsFirst_QueuedCallbackDoesNotSend()
    {
        var uiQueue = new ConcurrentQueue<Action>();
        var peer = new LocalSendDevice("FastPeer", new string('3', 64), "192.168.3.10", 53317, "https");
        var fake = new FakeLocalSendService
        {
            OnConnect = (_, _, _) => Task.Run(() => peer)
        };

        var (_, content) = AwLocalSendAddressDialog.ShowSendForTest(
            fake,
            ["/virtual/race-cancel.txt"],
            postToUi: uiQueue.Enqueue);

        var root = content.BuildForTest();
        TypeInto(FindInput(root, "localsend-address-input"), "192.168.3.10");
        await content.TryConnectAsync();

        // Handshake already succeeded on background thread and posted UI commit callback,
        // but UI thread has NOT drained it yet: dialog must still be connecting & cancellable, zero sends.
        Assert.Single(fake.ConnectCalls);
        Assert.True(content.IsConnecting);
        Assert.True(AwModalHost.HasOpenModal);
        Assert.Empty(fake.SendCalls);
        Assert.Single(uiQueue);

        // User clicks Cancel before queued UI callback executes
        Click(FindButton(content.BuildForTest(), "cancel"));
        Assert.False(AwModalHost.HasOpenModal);
        Assert.True(fake.ConnectCalls[0].Token.IsCancellationRequested);

        // Now drain the queued UI commit callback -> must NOT call SendAsync
        while (uiQueue.TryDequeue(out var action))
            action();

        Assert.False(content.IsConnecting);
        Assert.False(AwModalHost.HasOpenModal);
        Assert.Empty(fake.SendCalls);
    }

    // ── 12. P0 race: handshake succeeds, UI callback delayed -> Escape/DismissTop before drain -> SendAsync = 0 ──

    [Fact]
    public async Task HandshakeSucceedsBeforeUiCallbackDrains_DismissTopFirst_QueuedCallbackDoesNotSend()
    {
        var uiQueue = new ConcurrentQueue<Action>();
        var peer = new LocalSendDevice("DismissRacePeer", new string('4', 64), "192.168.3.11", 53317, "https");
        var fake = new FakeLocalSendService
        {
            OnConnect = (_, _, _) => Task.Run(() => peer)
        };

        var (_, content) = AwLocalSendAddressDialog.ShowSendForTest(
            fake,
            ["/virtual/race-dismiss.txt"],
            postToUi: uiQueue.Enqueue);

        var root = content.BuildForTest();
        TypeInto(FindInput(root, "localsend-address-input"), "192.168.3.11");
        await content.TryConnectAsync();

        Assert.True(content.IsConnecting);
        Assert.Empty(fake.SendCalls);
        Assert.Single(uiQueue);

        // User presses Escape / clicks backdrop before UI callback runs
        AwModalHost.DismissTop();
        Assert.False(AwModalHost.HasOpenModal);
        Assert.True(fake.ConnectCalls[0].Token.IsCancellationRequested);

        while (uiQueue.TryDequeue(out var action))
            action();

        Assert.False(content.IsConnecting);
        Assert.Empty(fake.SendCalls);
    }

    // ── 13. P0 race: handshake succeeds, UI callback delayed -> external AwModalHost.Close(id) (no onDismiss!) -> SendAsync = 0 ──

    [Fact]
    public async Task HandshakeSucceedsBeforeUiCallbackDrains_ExternalModalCloseWithoutOnDismiss_QueuedCallbackDoesNotSend()
    {
        var uiQueue = new ConcurrentQueue<Action>();
        var peer = new LocalSendDevice("ExternalClosePeer", new string('5', 64), "192.168.3.12", 53317, "https");
        var fake = new FakeLocalSendService
        {
            OnConnect = (_, _, _) => Task.Run(() => peer)
        };

        var (modalId, content) = AwLocalSendAddressDialog.ShowSendForTest(
            fake,
            ["/virtual/race-external-close.txt"],
            postToUi: uiQueue.Enqueue);

        var root = content.BuildForTest();
        TypeInto(FindInput(root, "localsend-address-input"), "192.168.3.12");
        await content.TryConnectAsync();

        Assert.True(content.IsConnecting);
        Assert.Empty(fake.SendCalls);
        Assert.Single(uiQueue);

        // External AwModalHost.Close(modalId) removes the modal from the stack WITHOUT invoking onDismiss or OnUnmount.
        // Even if another unrelated modal is subsequently opened (so HasOpenModal is still true),
        // the closed LocalSend modal's identity is no longer active.
        AwModalHost.Close(modalId);
        AwModalHost.Show("Other Modal", _ => new Div());
        Assert.True(AwModalHost.HasOpenModal);

        while (uiQueue.TryDequeue(out var action))
            action();

        Assert.False(content.IsConnecting);
        Assert.True(content.IsClosed);
        Assert.Empty(fake.SendCalls);
    }

    // ── 14. Delayed UI callback positive path: duplicate blocked while queued, draining commits & sends once ──

    [Fact]
    public async Task HandshakeSucceedsWithDelayedUiCallback_NoCancel_BlocksDuplicateThenSendsOnceOnDrain()
    {
        var uiQueue = new ConcurrentQueue<Action>();
        var peer = new LocalSendDevice("ValidDelayedPeer", new string('6', 64), "192.168.3.13", 53317, "https");
        var fake = new FakeLocalSendService
        {
            OnConnect = (_, _, _) => Task.Run(() => peer)
        };

        string[] paths = ["/virtual/delayed-ok.txt"];
        var (_, content) = AwLocalSendAddressDialog.ShowSendForTest(
            fake,
            paths,
            postToUi: uiQueue.Enqueue);

        var root = content.BuildForTest();
        TypeInto(FindInput(root, "localsend-address-input"), "192.168.3.13");
        await content.TryConnectAsync();

        // Still connecting until UI commit callback runs -> duplicate submit must be ignored
        Assert.True(content.IsConnecting);
        await content.TryConnectAsync();
        Assert.Single(fake.ConnectCalls);
        Assert.Empty(fake.SendCalls);

        // Drain UI callback -> closes modal and sends once with exact peer + paths
        while (uiQueue.TryDequeue(out var action))
            action();

        Assert.False(content.IsConnecting);
        Assert.False(AwModalHost.HasOpenModal);
        var sent = Assert.Single(fake.SendCalls);
        Assert.Equal(peer, sent.Device);
        Assert.Equal(paths, sent.Paths);
    }
}
