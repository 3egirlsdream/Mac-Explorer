using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;
using Renci.SshNet;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class NetworkScrollModalParityTests : IDisposable
{
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");
    private static readonly MethodInfo ComponentOnMountMethod =
        typeof(Component).GetMethod("OnMount", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.OnMount() not found.");
    private static readonly MethodInfo ComponentOnUnmountMethod =
        typeof(Component).GetMethod("OnUnmount", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.OnUnmount() not found.");
    private static readonly PropertyInfo ComponentIsMountedProp =
        typeof(Component).GetProperty("IsMounted", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.IsMounted not found.");

    public NetworkScrollModalParityTests()
    {
        AwModalHost.CloseAll();
        DrainPendingUiJobs();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
        DrainPendingUiJobs();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    private sealed class FakeNetworkLocationService : INetworkLocationService
    {
        public List<NetworkLocationRow> Rows { get; } = [];
        public event Action? Changed;

        public IReadOnlyList<NetworkLocationRow> GetLocations(bool includeDiscovered = false)
            => Rows.ToArray();

        public void NotifyChanged() => Changed?.Invoke();
    }

    private sealed class FakeRemoteConnectionService : IRemoteConnectionService
    {
        public List<RemoteServerInfo> SavedServers { get; } = [];
        public Action<RemoteServerInfo>? OnSaveServer { get; set; }
        public Func<SftpHostKey, CancellationToken, Task<bool>>? ConfirmHostKeyAsync { get; set; }
        public Func<RemoteServerInfo, CancellationToken, Task<(string Passphrase, bool Remember)?>>? RequestPrivateKeyPassphraseAsync { get; set; }
        public string? CredentialLoadError => null;

        public event Action? Changed;
        public event EventHandler<string>? ConnectionLost { add { } remove { } }
        public event EventHandler<string>? Reconnecting { add { } remove { } }
        public event EventHandler<string>? ReconnectFailed { add { } remove { } }

        public SftpHostKey? GetTrustedHostKey(string host, int port) => null;
        public void ForgetHostKey(string host, int port) { }
        public void RetryCredentialMigration() { }

        public Task<SftpClient> GetOrConnectAsync(RemoteServerInfo server, CancellationToken ct = default)
            => Task.FromException<SftpClient>(new InvalidOperationException("Real SFTP connection must not be called in unit tests."));

        public Task<SftpClient> ConnectAsync(RemoteServerInfo server, CancellationToken ct = default)
            => Task.FromException<SftpClient>(new InvalidOperationException("Real SFTP connection must not be called in unit tests."));

        public void Disconnect(string serverId) { }
        public void DisconnectAll() { }
        public bool IsConnected(string serverId) => false;
        public SftpClient? GetClient(string serverId) => null;
        public IReadOnlyList<RemoteServerInfo> GetSavedServers() => SavedServers.ToArray();

        public void SaveServer(RemoteServerInfo server)
        {
            var idx = SavedServers.FindIndex(s => string.Equals(s.Id, server.Id, StringComparison.Ordinal));
            if (idx >= 0) SavedServers[idx] = server;
            else SavedServers.Add(server);
            OnSaveServer?.Invoke(server);
            Changed?.Invoke();
        }

        public void RemoveServer(string serverId)
        {
            SavedServers.RemoveAll(s => string.Equals(s.Id, serverId, StringComparison.Ordinal));
            Changed?.Invoke();
        }
    }

    private sealed class FakeServerConnectionCoordinator : IServerConnectionCoordinator
    {
        public List<RemoteServerInfo> ConnectCalls { get; } = [];
        public Func<RemoteServerInfo, CancellationToken, Task<string>>? ConnectHandler { get; set; }
        public HashSet<string> ConnectedIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, VolumeInfo> MountedVolumes { get; } = new(StringComparer.Ordinal);
        public event Action? Changed;

        public Task<string> ConnectAsync(RemoteServerInfo server, CancellationToken cancellationToken = default)
        {
            ConnectCalls.Add(server);
            if (ConnectHandler != null)
                return ConnectHandler(server, cancellationToken);
            return Task.FromResult($"/Volumes/{server.DisplayName}");
        }

        public Task<bool> DisconnectAsync(RemoteServerInfo server)
        {
            ConnectedIds.Remove(server.Id);
            MountedVolumes.Remove(server.Id);
            Changed?.Invoke();
            return Task.FromResult(true);
        }

        public bool IsConnected(RemoteServerInfo server)
            => ConnectedIds.Contains(server.Id) || MountedVolumes.ContainsKey(server.Id);

        public VolumeInfo? GetMountedVolume(RemoteServerInfo server)
            => MountedVolumes.GetValueOrDefault(server.Id);

        public void AdoptMount(RemoteServerInfo server, string path) { }
    }

    private sealed record ScrollCall(
        ScrollController Controller,
        Element? Element,
        ScrollAlignment Alignment,
        string Identity);

    private static (
        NetworkView View,
        FakeNetworkLocationService Locations,
        FakeRemoteConnectionService Remotes,
        FakeServerConnectionCoordinator Coordinator,
        List<string> Navigated) CreateHarness(IEnumerable<NetworkLocationRow>? initialRows = null)
    {
        var locations = new FakeNetworkLocationService();
        if (initialRows != null)
            locations.Rows.AddRange(initialRows);
        var remotes = new FakeRemoteConnectionService();
        var coordinator = new FakeServerConnectionCoordinator();
        var services = new ServiceCollection()
            .AddSingleton<INetworkLocationService>(locations)
            .AddSingleton<IRemoteConnectionService>(remotes)
            .AddSingleton<IServerConnectionCoordinator>(coordinator)
            .BuildServiceProvider();
        var navigated = new List<string>();
        var view = new NetworkView(services, p => navigated.Add(p));
        MountComponent(view);
        return (view, locations, remotes, coordinator, navigated);
    }

    private static List<NetworkLocationRow> CreateLongListRows(int count)
    {
        var rows = new List<NetworkLocationRow>(count);
        for (var i = 0; i < count; i++)
        {
            var id = $"loc-{i:D2}";
            var volume = new VolumeInfo
            {
                DisplayName = $"Share {i:D2}",
                Path = $"/Volumes/{id}",
                IsNetwork = true,
                SourceUrl = $"smb://nas.local/{id}",
                MountId = $"smb:{id}"
            };
            rows.Add(new NetworkLocationRow($"Share {i:D2}", "nas.local", Volume: volume, Connected: true));
        }
        return rows;
    }

    private static RemoteServerInfo CreateSavedSftpServer(string id, string name, string host = "sftp.local") => new()
    {
        Id = id,
        Name = name,
        Host = host,
        Port = 22,
        Username = "dev",
        DefaultPath = "/srv",
        ServiceType = RemoteServiceType.Sftp,
        AuthMethod = RemoteAuthMethod.Password
    };

    private static NetworkLocationRow CreateDiscoveredRow(string id, string name, string host = "nas.local") => new(
        name,
        host,
        Server: new RemoteServerInfo
        {
            Id = "discovered:" + id,
            Name = name,
            Host = host,
            Port = 445,
            ServiceType = RemoteServiceType.Smb
        },
        Discovered: true);

    [Fact]
    public void LongList_AttachesScrollControllerAndSelectedRowRef_AndScrollsNearestOnArrowHomeEnd()
    {
        var (view, _, _, _, _) = CreateHarness(CreateLongListRows(60));
        var scrollCalls = new List<ScrollCall>();
        view.ScrollIntoViewActionForTest = (sc, el, align, id) => scrollCalls.Add(new ScrollCall(sc, el, align, id));
        try
        {
            var root = Assert.IsType<Div>(BuildNode(view));

            // Verify AppScrollArea.Wrap attaches the real ScrollController to both scroll body and scrollbar overlay.
            var scrollHost = FindElementByKey(root, "network-list-scroll");
            Assert.NotNull(scrollHost);
            var scrollBody = Assert.IsType<Div>(scrollHost!.Children[0]);
            Assert.Same(view.ListScrollForTest, scrollBody.ScrollController);
            Assert.Equal(ScrollbarWidth.None, view.ListScrollForTest.ScrollbarWidth);
            var scrollOverlay = Assert.IsType<AppScrollBarOverlay>(scrollHost.Children[1]);
            Assert.Same(view.ListScrollForTest, scrollOverlay.ExternalController);

            var initialRows = FindRowElements(root);
            Assert.Equal(60, initialRows.Count);
            Assert.All(initialRows, el => Assert.Null(el.Ref));

            var expectedIds = view.LocationsForTest.Select(r => r.Identity).ToArray();
            Assert.Equal(60, expectedIds.Length);

            // ArrowDown from unselected selects index 0; scroll waits until after re-layout (Build) + UI flush.
            root.OnKeyDown?.Invoke(CreateKeyEvent("ArrowDown"));
            Assert.Equal(expectedIds[0], view.SelectedIdentityForTest);
            Assert.Equal(expectedIds[0], view.PendingScrollIdentityForTest);
            DrainPendingUiJobs();
            Assert.Empty(scrollCalls);

            root = Assert.IsType<Div>(BuildNode(view));
            var rowsAfterDown = FindRowElements(root);
            AssertSingleSelectedRowRef(rowsAfterDown, selectedIndex: 0, view.SelectedRowRefForTest);

            DrainPendingUiJobs();
            var firstScroll = Assert.Single(scrollCalls);
            Assert.Same(view.ListScrollForTest, firstScroll.Controller);
            Assert.Equal(ScrollAlignment.Nearest, firstScroll.Alignment);
            Assert.Equal(expectedIds[0], firstScroll.Identity);
            Assert.Null(view.PendingScrollIdentityForTest);

            // End jumps to index 59 with a fresh Ref<Element> so row 0's ref can never be scrolled by mistake.
            var refAtZero = view.SelectedRowRefForTest;
            root.OnKeyDown?.Invoke(CreateKeyEvent("End"));
            Assert.Equal(expectedIds[59], view.SelectedIdentityForTest);
            Assert.NotSame(refAtZero, view.SelectedRowRefForTest);

            root = Assert.IsType<Div>(BuildNode(view));
            var rowsAfterEnd = FindRowElements(root);
            AssertSingleSelectedRowRef(rowsAfterEnd, selectedIndex: 59, view.SelectedRowRefForTest);

            DrainPendingUiJobs();
            Assert.Equal(2, scrollCalls.Count);
            Assert.Same(view.ListScrollForTest, scrollCalls[1].Controller);
            Assert.Equal(ScrollAlignment.Nearest, scrollCalls[1].Alignment);
            Assert.Equal(expectedIds[59], scrollCalls[1].Identity);

            // ArrowUp moves to index 58 and scrolls nearest.
            root.OnKeyDown?.Invoke(CreateKeyEvent("ArrowUp"));
            Assert.Equal(expectedIds[58], view.SelectedIdentityForTest);
            root = Assert.IsType<Div>(BuildNode(view));
            AssertSingleSelectedRowRef(FindRowElements(root), selectedIndex: 58, view.SelectedRowRefForTest);
            DrainPendingUiJobs();
            Assert.Equal(3, scrollCalls.Count);
            Assert.Equal(ScrollAlignment.Nearest, scrollCalls[2].Alignment);
            Assert.Equal(expectedIds[58], scrollCalls[2].Identity);

            // Home jumps back to index 0 and scrolls nearest.
            root.OnKeyDown?.Invoke(CreateKeyEvent("Home"));
            Assert.Equal(expectedIds[0], view.SelectedIdentityForTest);
            root = Assert.IsType<Div>(BuildNode(view));
            AssertSingleSelectedRowRef(FindRowElements(root), selectedIndex: 0, view.SelectedRowRefForTest);
            DrainPendingUiJobs();
            Assert.Equal(4, scrollCalls.Count);
            Assert.Equal(ScrollAlignment.Nearest, scrollCalls[3].Alignment);
            Assert.Equal(expectedIds[0], scrollCalls[3].Identity);

            // Default production path (no test override) tolerates headless null Ref.Current cleanly.
            view.ScrollIntoViewActionForTest = null;
            root.OnKeyDown?.Invoke(CreateKeyEvent("End"));
            _ = Assert.IsType<Div>(BuildNode(view));
            DrainPendingUiJobs();
            Assert.Equal(expectedIds[59], view.SelectedIdentityForTest);
            Assert.Null(view.PendingScrollIdentityForTest);
        }
        finally
        {
            UnmountComponent(view);
        }
    }

    [Fact]
    public void LongList_RapidKeyNavigationRelayoutAndPointerClick_NeverScrollsWrongOrStaleRow()
    {
        var (view, _, _, _, _) = CreateHarness(CreateLongListRows(50));
        var scrollCalls = new List<ScrollCall>();
        view.ScrollIntoViewActionForTest = (sc, el, align, id) => scrollCalls.Add(new ScrollCall(sc, el, align, id));
        try
        {
            var expectedIds = view.LocationsForTest.Select(r => r.Identity).ToArray();
            var root = Assert.IsType<Div>(BuildNode(view));

            // Rapid keyboard moves + multiple builds before UI flush must only scroll the final row (index 49).
            root.OnKeyDown?.Invoke(CreateKeyEvent("ArrowDown"));
            root = Assert.IsType<Div>(BuildNode(view));
            root.OnKeyDown?.Invoke(CreateKeyEvent("ArrowDown"));
            root = Assert.IsType<Div>(BuildNode(view));
            root.OnKeyDown?.Invoke(CreateKeyEvent("End"));
            root = Assert.IsType<Div>(BuildNode(view));
            root = Assert.IsType<Div>(BuildNode(view)); // Extra re-layout before flush

            DrainPendingUiJobs();
            var onlyScroll = Assert.Single(scrollCalls);
            Assert.Equal(expectedIds[49], onlyScroll.Identity);
            Assert.Equal(ScrollAlignment.Nearest, onlyScroll.Alignment);

            // Pointer click cancels an in-flight keyboard scroll so the old key target does not fire late.
            scrollCalls.Clear();
            root.OnKeyDown?.Invoke(CreateKeyEvent("Home"));
            root = Assert.IsType<Div>(BuildNode(view));
            Assert.Equal(expectedIds[0], view.PendingScrollIdentityForTest);

            var rowElements = FindRowElements(root);
            rowElements[12].OnClick?.Invoke(CreatePointerEvent("click", clickCount: 1));
            Assert.Equal(expectedIds[12], view.SelectedIdentityForTest);
            Assert.Null(view.PendingScrollIdentityForTest);

            DrainPendingUiJobs();
            Assert.Empty(scrollCalls);
        }
        finally
        {
            UnmountComponent(view);
        }
    }

    [Fact]
    public void PendingScroll_BlockedWhenTargetIdentityDisappearsOrViewUnmounts()
    {
        var (view, locations, _, _, _) = CreateHarness(CreateLongListRows(40));
        var scrollCalls = new List<ScrollCall>();
        view.ScrollIntoViewActionForTest = (sc, el, align, id) => scrollCalls.Add(new ScrollCall(sc, el, align, id));
        try
        {
            var root = Assert.IsType<Div>(BuildNode(view));
            var lastRow = locations.Rows[^1];
            var lastId = lastRow.Identity;

            // Queue keyboard scroll to last row, then remove that row BEFORE the deferred UI scroll fires.
            root.OnKeyDown?.Invoke(CreateKeyEvent("End"));
            Assert.Equal(lastId, view.SelectedIdentityForTest);
            _ = Assert.IsType<Div>(BuildNode(view));

            locations.Rows.RemoveAt(locations.Rows.Count - 1);
            DrainPendingUiJobs();

            Assert.Empty(scrollCalls);
            Assert.Null(view.SelectedIdentityForTest);
            Assert.Null(view.PendingScrollIdentityForTest);

            // Queue keyboard scroll to row 0, then unmount BEFORE the deferred UI scroll fires.
            root = Assert.IsType<Div>(BuildNode(view));
            root.OnKeyDown?.Invoke(CreateKeyEvent("Home"));
            _ = Assert.IsType<Div>(BuildNode(view));
            Assert.NotNull(view.PendingScrollIdentityForTest);

            UnmountComponent(view);
            DrainPendingUiJobs();

            Assert.Empty(scrollCalls);
            Assert.Null(view.PendingScrollIdentityForTest);
        }
        finally
        {
            if (view.IsMounted)
                UnmountComponent(view);
        }
    }

    [Fact]
    public async Task ModalLifecycle_TracksOwnId_RejectsDuplicateClicksWhileOpen_AndClearsOnClose()
    {
        var savedServer = CreateSavedSftpServer("srv-saved", "Prod SFTP");
        var savedRow = new NetworkLocationRow(savedServer.DisplayName, savedServer.Host, Server: savedServer);
        var discoveredRow = CreateDiscoveredRow("nas-1", "Office NAS");

        var (view, _, remotes, coordinator, _) = CreateHarness([savedRow, discoveredRow]);
        remotes.SavedServers.Add(savedServer);
        try
        {
            var root = Assert.IsType<Div>(BuildNode(view));
            var connectBtn = FindButtonByText(root, LocalizationText.Get("network.connect"));

            // First click opens remote connection modal and retains own modalId.
            connectBtn.OnClick?.Invoke(CreatePointerEvent("click"));
            var snapshot1 = AwModalHost.Snapshot();
            var ownEntry = Assert.Single(snapshot1);
            var ownId = view.ActiveConnectionModalIdForTest;
            Assert.True(ownId > 0);
            Assert.Equal(ownId, ownEntry.Id);

            // While ownId is in AwModalHost.Snapshot(), duplicate user clicks / edits / opens are rejected.
            connectBtn.OnClick?.Invoke(CreatePointerEvent("click"));
            await view.OpenRowAsync(null, edit: false);
            await view.OpenRowAsync(discoveredRow, edit: false);
            await view.OpenRowAsync(savedRow, edit: true);
            await view.OpenRowAsync(savedRow, edit: false);

            var snapshotAfterDup = AwModalHost.Snapshot();
            Assert.Single(snapshotAfterDup);
            Assert.Equal(ownId, snapshotAfterDup[0].Id);
            Assert.Empty(coordinator.ConnectCalls);

            // Closing own modal clears the tracked modalId and allows opening again.
            AwModalHost.Close(ownId);
            DrainPendingUiJobs();
            Assert.Empty(AwModalHost.Snapshot());
            Assert.Equal(0, view.ActiveConnectionModalIdForTest);

            await view.OpenRowAsync(savedRow, edit: true);
            var editEntry = Assert.Single(AwModalHost.Snapshot());
            var editId = view.ActiveConnectionModalIdForTest;
            Assert.True(editId > 0);
            Assert.NotEqual(ownId, editId);
            Assert.Equal(editId, editEntry.Id);

            // Saving via the modal's Save button saves to fake service, refreshes mounted pane, closes modal, and clears id.
            var invalidatesBeforeSave = view.InvalidateCountForTest;
            var modalContent = Assert.IsAssignableFrom<Component>(editEntry.ContentFactory(() => AwModalHost.Close(editEntry.Id)));
            var modalRoot = BuildNode(modalContent);
            var saveBtn = FindButtonByText(modalRoot, "保存");
            saveBtn.OnClick?.Invoke(CreatePointerEvent("click"));
            DrainPendingUiJobs();

            Assert.Empty(AwModalHost.Snapshot());
            Assert.Equal(0, view.ActiveConnectionModalIdForTest);
            Assert.True(view.InvalidateCountForTest > invalidatesBeforeSave);
            Assert.Contains(remotes.SavedServers, s => s.Id == savedServer.Id);

            // DismissTop also clears tracked id cleanly.
            await view.OpenRowAsync(discoveredRow, edit: false);
            Assert.True(view.ActiveConnectionModalIdForTest > 0);
            AwModalHost.DismissTop();
            DrainPendingUiJobs();
            Assert.Equal(0, view.ActiveConnectionModalIdForTest);
        }
        finally
        {
            UnmountComponent(view);
        }
    }

    [Fact]
    public async Task ModalLifecycle_OwnIdUnmountDoesNotCloseOtherWindowOrPaneModal()
    {
        var (paneA, _, _, _, _) = CreateHarness();
        var (paneB, _, _, _, _) = CreateHarness();
        var (paneC, _, _, _, _) = CreateHarness();
        try
        {
            // Another window opens an unrelated modal first.
            var otherWindowModalId = AwModalHost.Show("Other Window Modal", _ => new Div());

            // Pane A opens its own remote connection modal.
            await paneA.OpenRowAsync(null, edit: false);
            var paneAModalId = paneA.ActiveConnectionModalIdForTest;
            Assert.True(paneAModalId > 0);
            Assert.NotEqual(otherWindowModalId, paneAModalId);

            // Unmounting Pane A closes ONLY Pane A's own modal, keeping the other window's modal alive.
            UnmountComponent(paneA);
            DrainPendingUiJobs();
            Assert.Equal(0, paneA.ActiveConnectionModalIdForTest);
            var afterPaneA = AwModalHost.Snapshot();
            Assert.DoesNotContain(afterPaneA, e => e.Id == paneAModalId);
            Assert.Contains(afterPaneA, e => e.Id == otherWindowModalId);

            // Pane B opens its own modal, then another window pushes a newer modal ON TOP of Pane B's modal.
            await paneB.OpenRowAsync(null, edit: false);
            var paneBModalId = paneB.ActiveConnectionModalIdForTest;
            Assert.True(paneBModalId > 0);
            var topOtherModalId = AwModalHost.Show("Top Other Modal", _ => new Div());

            // Unmounting Pane B removes ONLY paneBModalId — neither otherWindowModalId nor topOtherModalId is closed.
            UnmountComponent(paneB);
            DrainPendingUiJobs();
            Assert.Equal(0, paneB.ActiveConnectionModalIdForTest);
            var afterPaneB = AwModalHost.Snapshot();
            Assert.DoesNotContain(afterPaneB, e => e.Id == paneBModalId);
            Assert.Contains(afterPaneB, e => e.Id == otherWindowModalId);
            Assert.Contains(afterPaneB, e => e.Id == topOtherModalId);

            // Unmounting Pane C (which has no own modal) leaves all other modals intact.
            Assert.Equal(0, paneC.ActiveConnectionModalIdForTest);
            UnmountComponent(paneC);
            DrainPendingUiJobs();
            var afterPaneC = AwModalHost.Snapshot();
            Assert.Contains(afterPaneC, e => e.Id == otherWindowModalId);
            Assert.Contains(afterPaneC, e => e.Id == topOtherModalId);
        }
        finally
        {
            if (paneA.IsMounted) UnmountComponent(paneA);
            if (paneB.IsMounted) UnmountComponent(paneB);
            if (paneC.IsMounted) UnmountComponent(paneC);
        }
    }

    [Fact]
    public async Task Unmount_StaleModalAndAsyncConnectCallbacks_DoNotRefreshOrNavigateOldPane()
    {
        // Part A: Modal connect callback queued right before unmount must not navigate or refresh unmounted pane.
        var savedServer = CreateSavedSftpServer("srv-late", "Late SFTP");
        var savedRow = new NetworkLocationRow(savedServer.DisplayName, savedServer.Host, Server: savedServer);
        var (viewA, _, remotesA, coordinatorA, navigatedA) = CreateHarness([savedRow]);
        remotesA.SavedServers.Add(savedServer);

        var connectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveCalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinatorA.ConnectHandler = (_, _) =>
        {
            connectStarted.TrySetResult(true);
            return connectGate.Task;
        };
        remotesA.OnSaveServer = _ => saveCalled.TrySetResult(true);

        try
        {
            await viewA.OpenRowAsync(savedRow, edit: true);
            var ownId = viewA.ActiveConnectionModalIdForTest;
            var modalEntry = Assert.Single(AwModalHost.Snapshot(), e => e.Id == ownId);
            var modalContent = Assert.IsAssignableFrom<Component>(modalEntry.ContentFactory(() => AwModalHost.Close(modalEntry.Id)));
            var modalRoot = BuildNode(modalContent);
            var saveBtn = FindButtonByText(modalRoot, "保存");

            // Start async connect inside modal via keyboard confirm, await fake coordinator entry.
            modalEntry.OnEnterConfirm?.Invoke();
            await connectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            DrainPendingUiJobs();

            // Complete fake connect so modal posts onConnected/onSaved onto UI queue, then unmount BEFORE draining.
            connectGate.TrySetResult("/remote/srv-late/srv");
            await saveCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await WaitForPendingUiJobAsync(TimeSpan.FromSeconds(2)));

            var invalidatesBeforeUnmountA = viewA.InvalidateCountForTest;
            UnmountComponent(viewA);
            DrainPendingUiJobs();

            // Even if a stale button reference invokes onSaved after unmount, old pane stays untouched.
            saveBtn.OnClick?.Invoke(CreatePointerEvent("click"));
            DrainPendingUiJobs();

            Assert.Empty(navigatedA);
            Assert.Equal(invalidatesBeforeUnmountA, viewA.InvalidateCountForTest);
            Assert.Equal(0, viewA.ActiveConnectionModalIdForTest);
        }
        finally
        {
            if (viewA.IsMounted) UnmountComponent(viewA);
        }

        // Part B: Fast-open saved-server async connect completing after unmount must not navigate or refresh old pane.
        var (viewB, _, remotesB, coordinatorB, navigatedB) = CreateHarness([savedRow]);
        remotesB.SavedServers.Add(savedServer);
        var fastStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinatorB.ConnectHandler = (_, _) =>
        {
            fastStarted.TrySetResult(true);
            return fastGate.Task;
        };

        try
        {
            var openTask = viewB.OpenRowAsync(savedRow, edit: false);
            await fastStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(AwModalHost.Snapshot());

            var invalidatesBeforeUnmountB = viewB.InvalidateCountForTest;
            UnmountComponent(viewB);

            fastGate.TrySetResult("/remote/srv-late/fast");
            await openTask;
            DrainPendingUiJobs();

            Assert.Empty(navigatedB);
            Assert.Equal(invalidatesBeforeUnmountB, viewB.InvalidateCountForTest);
        }
        finally
        {
            if (viewB.IsMounted) UnmountComponent(viewB);
        }
    }

    [Fact]
    public async Task FastOpen_SavedServerAndMountedVolumeBehaviorPreserved()
    {
        var savedServer = CreateSavedSftpServer("srv-fast", "Fast SFTP");
        var savedRow = new NetworkLocationRow(savedServer.DisplayName, savedServer.Host, Server: savedServer);
        var mountedVolume = new VolumeInfo
        {
            DisplayName = "Mounted Share",
            Path = "/Volumes/MountedShare",
            IsNetwork = true,
            SourceUrl = "smb://nas.local/MountedShare",
            MountId = "smb:mounted"
        };
        var mountedRow = new NetworkLocationRow(mountedVolume.DisplayName, "Mounted", Volume: mountedVolume, Connected: true);

        var (view, _, remotes, coordinator, navigated) = CreateHarness([savedRow, mountedRow]);
        remotes.SavedServers.Add(savedServer);
        coordinator.ConnectHandler = (server, _) => Task.FromResult($"/remote/{server.Id}/home");

        try
        {
            // Fast-open saved server connects directly via coordinator without opening any modal.
            var invalidatesBefore = view.InvalidateCountForTest;
            await view.OpenRowAsync(savedRow, edit: false);
            DrainPendingUiJobs();

            Assert.Single(coordinator.ConnectCalls);
            Assert.Equal(savedServer.Id, coordinator.ConnectCalls[0].Id);
            Assert.Empty(AwModalHost.Snapshot());
            Assert.Equal(0, view.ActiveConnectionModalIdForTest);
            Assert.Contains($"/remote/{savedServer.Id}/home", navigated);
            Assert.True(view.InvalidateCountForTest > invalidatesBefore);

            // Fast-open mounted volume navigates directly without calling coordinator or opening a modal.
            await view.OpenRowAsync(mountedRow, edit: false);
            DrainPendingUiJobs();

            Assert.Single(coordinator.ConnectCalls);
            Assert.Empty(AwModalHost.Snapshot());
            Assert.Equal(0, view.ActiveConnectionModalIdForTest);
            Assert.Contains("/Volumes/MountedShare", navigated);

            // Explicit edit on saved server still opens the modal instead of auto-connecting.
            await view.OpenRowAsync(savedRow, edit: true);
            Assert.Single(coordinator.ConnectCalls);
            Assert.Single(AwModalHost.Snapshot());
            Assert.True(view.ActiveConnectionModalIdForTest > 0);
        }
        finally
        {
            UnmountComponent(view);
        }
    }

    private static void AssertSingleSelectedRowRef(
        IReadOnlyList<ElementNode> rowElements,
        int selectedIndex,
        Ref<Element> expectedRef)
    {
        for (var i = 0; i < rowElements.Count; i++)
        {
            if (i == selectedIndex)
            {
                Assert.Same(expectedRef, rowElements[i].Ref);
                Assert.True(HasClass(rowElements[i], "selected"));
            }
            else
            {
                Assert.Null(rowElements[i].Ref);
                Assert.False(HasClass(rowElements[i], "selected"));
            }
        }
    }

    private static List<ElementNode> FindRowElements(Node root)
        => CollectElements(root).Where(el => HasClass(el, "net-row")).ToList();

    private static ElementNode? FindElementByKey(Node root, string key)
        => CollectElements(root, expandChildren: false).FirstOrDefault(el => string.Equals(el.Key?.ToString(), key, StringComparison.Ordinal));

    private static ElementNode FindButtonByText(Node root, string text)
        => CollectElements(root).First(el =>
            HasClass(el, "btn")
            && el.OnClick != null
            && CollectAllTexts(el, expandChildren: false).Any(t => string.Equals(t, text, StringComparison.Ordinal)));

    private static bool HasClass(ElementNode el, string className)
    {
        var raw = el.Class.ToString();
        if (string.IsNullOrWhiteSpace(raw)) return false;
        foreach (var token in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(token, className, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static PointerEvent CreatePointerEvent(string type, PointerButtons button = default, int clickCount = 1)
    {
        var pe = new PointerEvent(type, false);
        SetPropertyOrBackingField(pe, nameof(PointerEvent.Button), button);
        SetPropertyOrBackingField(pe, nameof(PointerEvent.ClickCount), clickCount);
        return pe;
    }

    private static KeyEvent CreateKeyEvent(string key, KeyModifiers modifiers = default)
    {
        var type = typeof(KeyEvent);
        KeyEvent? instance = null;

        var ctors = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .OrderBy(c => c.GetParameters().Length)
            .ToArray();

        foreach (var ctor in ctors)
        {
            var ps = ctor.GetParameters();
            if (ps.Any(p => p.ParameterType == type))
                continue;
            var args = new object?[ps.Length];
            for (var i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                if (p.HasDefaultValue)
                {
                    args[i] = p.DefaultValue;
                    continue;
                }
                var pt = p.ParameterType;
                var name = p.Name ?? "";
                if (pt == typeof(string))
                {
                    args[i] = name.Contains("key", StringComparison.OrdinalIgnoreCase)
                        ? key
                        : name.Contains("type", StringComparison.OrdinalIgnoreCase) ? "keydown" : key;
                }
                else if (pt == typeof(bool))
                {
                    args[i] = name.Contains("cancel", StringComparison.OrdinalIgnoreCase);
                }
                else if (pt == typeof(KeyModifiers))
                {
                    args[i] = modifiers;
                }
                else if (pt.IsValueType)
                {
                    args[i] = Activator.CreateInstance(pt);
                }
                else
                {
                    args[i] = null;
                }
            }

            try
            {
                instance = (KeyEvent)ctor.Invoke(args);
                break;
            }
            catch { }
        }

        if (instance == null)
            throw new InvalidOperationException("Unable to construct AwAUI.UI.KeyEvent.");

        SetPropertyOrBackingField(instance, "Type", "keydown");
        SetPropertyOrBackingField(instance, nameof(KeyEvent.Key), key);
        SetPropertyOrBackingField(instance, nameof(KeyEvent.Modifiers), modifiers);
        Assert.Equal(key, instance.Key);
        Assert.Equal(modifiers, instance.Modifiers);
        return instance;
    }

    private static void SetPropertyOrBackingField(object target, string propertyName, object? value)
    {
        for (var t = target.GetType(); t != null; t = t.BaseType)
        {
            var prop = t.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (prop != null)
            {
                var setter = prop.GetSetMethod(nonPublic: true);
                if (setter != null)
                {
                    setter.Invoke(target, [value]);
                    return;
                }
            }

            var backing = t.GetField($"<{propertyName}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (backing != null)
            {
                backing.SetValue(target, value);
                return;
            }
        }
    }

    private static Node BuildNode(Component comp)
        => (Node)(ComponentBuildMethod.Invoke(comp, null) ?? throw new InvalidOperationException("Build returned null"));

    private static void MountComponent(Component comp)
    {
        SetMountedFlag(comp, true);
        ComponentOnMountMethod.Invoke(comp, null);
    }

    private static void UnmountComponent(Component comp)
    {
        ComponentOnUnmountMethod.Invoke(comp, null);
        SetMountedFlag(comp, false);
    }

    private static void SetMountedFlag(Component comp, bool mounted)
    {
        var setter = ComponentIsMountedProp.GetSetMethod(nonPublic: true)
            ?? typeof(Component).GetProperty("Mounted", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true)
            ?? typeof(Component).GetProperty("_mounted", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true);
        if (setter != null)
        {
            setter.Invoke(comp, [mounted]);
            return;
        }
        var field = typeof(Component).GetField("_isMounted", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(Component).GetField("_mounted", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(Component).GetField("<IsMounted>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        field?.SetValue(comp, mounted);
    }

    private static List<string> CollectAllTexts(Node? node, bool expandChildren = true, int depth = 0)
    {
        var list = new List<string>();
        WalkTexts(node, list, expandChildren, depth);
        return list;
    }

    private static void WalkTexts(Node? node, List<string> texts, bool expandChildren, int depth)
    {
        if (node == null || depth > 32) return;
        if (node is Component comp)
        {
            if (expandChildren) WalkTexts(BuildNode(comp), texts, true, depth + 1);
            return;
        }
        if (node is TextNode tn && !string.IsNullOrEmpty(tn.Text)) texts.Add(tn.Text);
        if (node is Text t && !string.IsNullOrEmpty(t.Content)) texts.Add(t.Content);
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                WalkTexts(child, texts, expandChildren, depth + 1);
        }
    }

    private static List<ElementNode> CollectElements(Node? node, bool expandChildren = true, int depth = 0)
    {
        var list = new List<ElementNode>();
        WalkElements(node, list, expandChildren, depth);
        return list;
    }

    private static void WalkElements(Node? node, List<ElementNode> elements, bool expandChildren, int depth)
    {
        if (node == null || depth > 32) return;
        if (node is Component comp)
        {
            if (expandChildren) WalkElements(BuildNode(comp), elements, true, depth + 1);
            return;
        }
        if (node is ElementNode el)
        {
            elements.Add(el);
            foreach (var child in el.Children)
                WalkElements(child, elements, expandChildren, depth + 1);
        }
    }

    private static ConcurrentQueue<Action>? GetPendingUiQueue()
        => typeof(Dispatcher).GetField("PendingBeforeAttach", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as ConcurrentQueue<Action>;

    private static async Task<bool> WaitForPendingUiJobAsync(TimeSpan timeout)
    {
        var queue = GetPendingUiQueue();
        if (queue == null) return false;
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!queue.IsEmpty)
                return true;
            await Task.Delay(5);
        }
        return !queue.IsEmpty;
    }

    private static void DrainPendingUiJobs()
    {
        var queue = GetPendingUiQueue();
        if (queue == null) return;
        while (queue.TryDequeue(out var action))
        {
            try { action(); } catch { }
        }
    }
}
