using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Text.Testing;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class RemoteMountAndCloudParityTests : IDisposable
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

    private readonly string _tempRoot;
    private readonly FeatureAccessService? _previousFeatureAccess;

    public RemoteMountAndCloudParityTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"awaui-remote-cloud-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
        _previousFeatureAccess = FeatureAccess.Current;
        FeatureAccess.Current = new FeatureAccessService(null, new AlwaysActiveTrialStore(), false);
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
        FeatureAccess.Current = _previousFeatureAccess;
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private sealed class AlwaysActiveTrialStore : IAppTrialStore
    {
        public AppTrialRecord LoadOrCreate(DateTimeOffset firstReadyAt)
            => new(firstReadyAt, firstReadyAt.AddDays(30), SubscriberSeen: true, EligibilityConfirmed: true);
        public void Save(AppTrialRecord record) { }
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

    private static string CreateTestPng(string path, SKColor color, int size = 64)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bmp = new SKBitmap(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(color);
            using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            canvas.DrawCircle(size * 0.5f, size * 0.5f, size * 0.25f, paint);
        }
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
        return path;
    }

    // ═══════════════════════════════════════════════════════════════════════
    // 1. SIMULATED WEBDAV LOOPBACK SERVER + SMB/WEBDAV MOUNT + NETWORK VIEW
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Lightweight real HTTP loopback WebDAV server (OPTIONS / PROPFIND / GET / PUT / MKCOL / DELETE)
    /// backed by a local directory for deterministic end-to-end mount &amp; remote verification.
    /// </summary>
    private sealed class LoopbackWebDavServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public string RootDirectory { get; }
        public int Port { get; }
        public string BaseUrl => $"http://127.0.0.1:{Port}/dav/";
        public int OptionsCount;
        public int PropfindCount;
        public int GetCount;
        public int PutCount;

        public LoopbackWebDavServer(string rootDir)
        {
            RootDirectory = rootDir;
            Directory.CreateDirectory(rootDir);
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(client));
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { client?.Dispose(); }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true))
            {
                var requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine)) return;
                var parts = requestLine.Split(' ');
                var method = parts.Length > 0 ? parts[0].ToUpperInvariant() : "GET";
                var rawPath = parts.Length > 1 ? parts[1] : "/";
                var contentLength = 0;
                while (true)
                {
                    var header = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (string.IsNullOrEmpty(header)) break;
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(header["Content-Length:".Length..].Trim(), out contentLength);
                }

                byte[] body = [];
                if (contentLength > 0)
                {
                    var chars = new char[contentLength];
                    var read = 0;
                    while (read < contentLength)
                    {
                        var n = await reader.ReadAsync(chars, read, contentLength - read).ConfigureAwait(false);
                        if (n <= 0) break;
                        read += n;
                    }
                    body = Encoding.UTF8.GetBytes(chars, 0, read);
                }

                var rel = Uri.UnescapeDataString(rawPath);
                if (rel.StartsWith("/dav", StringComparison.OrdinalIgnoreCase))
                    rel = rel[4..];
                rel = rel.TrimStart('/');
                var localTarget = string.IsNullOrEmpty(rel)
                    ? RootDirectory
                    : Path.Combine(RootDirectory, rel.Replace('/', Path.DirectorySeparatorChar));

                if (method == "OPTIONS")
                {
                    Interlocked.Increment(ref OptionsCount);
                    await WriteResponseAsync(stream, "200 OK", "text/plain", "",
                        "DAV: 1, 2\r\nAllow: OPTIONS, PROPFIND, GET, PUT, MKCOL, DELETE\r\n").ConfigureAwait(false);
                }
                else if (method == "PROPFIND")
                {
                    Interlocked.Increment(ref PropfindCount);
                    var items = Directory.Exists(localTarget)
                        ? Directory.GetFileSystemEntries(localTarget)
                        : [];
                    var sb = new StringBuilder();
                    sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?><d:multistatus xmlns:d=\"DAV:\">");
                    foreach (var item in items)
                    {
                        var name = Path.GetFileName(item);
                        sb.Append("<d:response><d:href>/dav/").Append(Uri.EscapeDataString(name)).Append("</d:href></d:response>");
                    }
                    sb.Append("</d:multistatus>");
                    await WriteResponseAsync(stream, "207 Multi-Status", "application/xml; charset=utf-8", sb.ToString()).ConfigureAwait(false);
                }
                else if (method == "PUT")
                {
                    Interlocked.Increment(ref PutCount);
                    Directory.CreateDirectory(Path.GetDirectoryName(localTarget)!);
                    await File.WriteAllBytesAsync(localTarget, body).ConfigureAwait(false);
                    await WriteResponseAsync(stream, "201 Created", "text/plain", "created").ConfigureAwait(false);
                }
                else if (method == "GET")
                {
                    Interlocked.Increment(ref GetCount);
                    if (File.Exists(localTarget))
                    {
                        var text = await File.ReadAllTextAsync(localTarget).ConfigureAwait(false);
                        await WriteResponseAsync(stream, "200 OK", "text/plain; charset=utf-8", text).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteResponseAsync(stream, "404 Not Found", "text/plain", "not found").ConfigureAwait(false);
                    }
                }
                else if (method == "MKCOL")
                {
                    Directory.CreateDirectory(localTarget);
                    await WriteResponseAsync(stream, "201 Created", "text/plain", "").ConfigureAwait(false);
                }
                else if (method == "DELETE")
                {
                    if (File.Exists(localTarget)) File.Delete(localTarget);
                    else if (Directory.Exists(localTarget)) Directory.Delete(localTarget, recursive: true);
                    await WriteResponseAsync(stream, "204 No Content", "text/plain", "").ConfigureAwait(false);
                }
                else
                {
                    await WriteResponseAsync(stream, "405 Method Not Allowed", "text/plain", "").ConfigureAwait(false);
                }
            }
        }

        private static async Task WriteResponseAsync(NetworkStream stream, string status, string contentType, string body, string extraHeaders = "")
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            var header = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n{extraHeaders}\r\n";
            var headerBytes = Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(headerBytes).ConfigureAwait(false);
            if (bytes.Length > 0)
                await stream.WriteAsync(bytes).ConfigureAwait(false);
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try { _loop.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _cts.Dispose();
        }
    }

    private sealed class MemoryCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);
        public string? Read(string account) => _secrets.TryGetValue(account, out var v) ? v : null;
        public void Save(string account, string secret) => _secrets[account] = secret;
        public void Delete(string account) => _secrets.Remove(account);
    }

    private sealed class FakeVolumeMonitor : IVolumeMonitorService
    {
        public List<VolumeInfo> MutableVolumes { get; } = [];
        public IReadOnlyList<VolumeInfo> ExternalVolumes => MutableVolumes.ToArray();
        public event Action? VolumesChanged;
        public void Notify() => VolumesChanged?.Invoke();
        public bool IsExternalVolume(string path) => MutableVolumes.Any(v => path.StartsWith(v.Path, StringComparison.Ordinal));
        public Task<bool> EjectVolumeAsync(string path)
        {
            var removed = MutableVolumes.RemoveAll(v => string.Equals(v.Path, path, StringComparison.Ordinal)) > 0;
            if (removed) Notify();
            return Task.FromResult(removed);
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task SimulatedWebDavAndSmbMount_EndToEnd_NetworkView_Dialog_AndSidebarMounts()
    {
        var davBackingDir = Path.Combine(_tempRoot, "dav-mount");
        var smbBackingDir = Path.Combine(_tempRoot, "smb-mount");
        var smbProjectsDir = Path.Combine(smbBackingDir, "Projects");
        Directory.CreateDirectory(davBackingDir);
        Directory.CreateDirectory(smbProjectsDir);
        File.WriteAllText(Path.Combine(davBackingDir, "welcome.txt"), "hello webdav");
        File.WriteAllText(Path.Combine(smbProjectsDir, "spec.md"), "# SMB Spec");

        using var webdavServer = new LoopbackWebDavServer(davBackingDir);
        using var http = new System.Net.Http.HttpClient();
        using var optRes = await http.SendAsync(new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Options, webdavServer.BaseUrl));
        Assert.Equal(HttpStatusCode.OK, optRes.StatusCode);
        Assert.Equal(1, webdavServer.OptionsCount);

        var configPath = Path.Combine(_tempRoot, "servers.json");
        var creds = new MemoryCredentialStore();
        using var remoteConnections = new RemoteConnectionService(configPath, creds);
        var volumes = new FakeVolumeMonitor();

        var mountCalls = new List<(string Uri, string User, string Password)>();
        var unmountCalls = new List<string>();
        var mounts = new NetworkMountService(
            volumes: () => volumes.ExternalVolumes.Where(v => v.IsNetwork).ToArray(),
            mount: async (uri, user, password, ct) =>
            {
                mountCalls.Add((uri, user, password));
                if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                {
                    // Probe the real loopback WebDAV server during mount!
                    using var probeReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Options, uri);
                    using var probeRes = await http.SendAsync(probeReq, ct).ConfigureAwait(false);
                    probeRes.EnsureSuccessStatusCode();
                    var sourceWithUser = string.IsNullOrEmpty(user) ? uri : uri.Replace("http://", $"http://{user}@");
                    volumes.MutableVolumes.Add(new VolumeInfo
                    {
                        DisplayName = "WebDAV Share",
                        Path = davBackingDir,
                        IsNetwork = true,
                        SourceUrl = sourceWithUser,
                        MountId = "dav:1"
                    });
                    volumes.Notify();
                    return [davBackingDir];
                }
                else
                {
                    volumes.MutableVolumes.Add(new VolumeInfo
                    {
                        DisplayName = "Files",
                        Path = smbBackingDir,
                        IsNetwork = true,
                        SourceUrl = $"smb://{user}@nas.local/Files",
                        MountId = "smb:1"
                    });
                    volumes.Notify();
                    return [smbBackingDir];
                }
            },
            unmount: path =>
            {
                unmountCalls.Add(path);
                return volumes.EjectVolumeAsync(path);
            });

        using var coordinator = new ServerConnectionCoordinator(remoteConnections, mounts, volumes);
        using var discovery = new NetworkDiscoveryService(_ => null, _ => Task.CompletedTask, (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
        using var locations = new NetworkLocationService(remoteConnections, coordinator, volumes, discovery);

        // Simulate LAN Bonjour SMB host discovery
        await discovery.ProcessBonjourAsync("{\"Id\":\"lan-nas\",\"Name\":\"Office NAS\",\"Host\":\"office-nas.local\",\"Port\":445}", CancellationToken.None);

        // 1. Validate RemoteConnectionDialog (SFTP/SMB/WebDAV validation + draft preservation + build)
        var savedServers = new List<RemoteServerInfo>();
        var dialogComp = (AwCoreDialogs.RemoteConnectionModalContent)AwCoreDialogs.BuildRemoteConnectionContentForTest(
            remoteConnections,
            coordinator,
            initialServer: new RemoteServerInfo
            {
                ServiceType = RemoteServiceType.WebDav,
                Name = "Loopback DAV",
                WebDavUrl = webdavServer.BaseUrl,
                Host = "127.0.0.1",
                Port = webdavServer.Port,
                Username = "alice",
                Password = "dav-secret"
            },
            onSaved: s => savedServers.Add(s));

        var dialogTexts = CollectAllTexts(BuildNode(dialogComp));
        Assert.Contains("WebDAV", dialogTexts);
        Assert.Contains("保存", dialogTexts);
        Assert.Contains(LocalizationText.Get("ui.499"), dialogTexts);

        var builtDav = dialogComp.BuildServerInfo();
        Assert.NotNull(builtDav);
        Assert.Equal(RemoteServiceType.WebDav, builtDav!.ServiceType);
        Assert.Equal(webdavServer.BaseUrl, builtDav.WebDavUrl);
        remoteConnections.SaveServer(builtDav);

        // Invalid WebDAV embedded credentials must be rejected
        var badDavDialog = (AwCoreDialogs.RemoteConnectionModalContent)AwCoreDialogs.BuildRemoteConnectionContentForTest(
            remoteConnections,
            coordinator,
            initialServer: new RemoteServerInfo
            {
                ServiceType = RemoteServiceType.WebDav,
                WebDavUrl = "https://alice:leak@dav.example.com/files/"
            });
        Assert.Null(badDavDialog.BuildServerInfo());

        // Save an SMB share with default subfolder /Projects
        var smbServer = new RemoteServerInfo
        {
            ServiceType = RemoteServiceType.Smb,
            Name = "Studio NAS",
            Host = "nas.local",
            Port = 445,
            ShareName = "Files",
            Username = "bob",
            Password = "smb-secret",
            DefaultPath = "/Projects"
        };
        remoteConnections.SaveServer(smbServer);
        Assert.DoesNotContain("dav-secret", File.ReadAllText(configPath));
        Assert.DoesNotContain("smb-secret", File.ReadAllText(configPath));

        // 2. Mount both WebDAV (hitting real loopback HTTP server) and SMB via NetworkView
        var services = new ServiceCollection()
            .AddSingleton<IRemoteConnectionService>(remoteConnections)
            .AddSingleton<INetworkMountService>(mounts)
            .AddSingleton<IServerConnectionCoordinator>(coordinator)
            .AddSingleton<INetworkDiscoveryService>(discovery)
            .AddSingleton<INetworkLocationService>(locations)
            .AddSingleton<IVolumeMonitorService>(volumes)
            .BuildServiceProvider();

        var navigated = new List<string>();
        var networkView = new NetworkView(services, p => navigated.Add(p));
        MountComponent(networkView);
        try
        {
            var initialNode = BuildNode(networkView);
            var initialTexts = CollectAllTexts(initialNode);

            // Verify all 6 columns are present (1:1 Views/NetworkView.axaml.cs)
            Assert.Contains(LocalizationText.Get("network.column.name"), initialTexts);
            Assert.Contains(LocalizationText.Get("network.column.address"), initialTexts);
            Assert.Contains(LocalizationText.Get("network.column.protocol"), initialTexts);
            Assert.Contains(LocalizationText.Get("network.column.status"), initialTexts);
            Assert.Contains(LocalizationText.Get("network.column.last-connected"), initialTexts);
            Assert.Contains(LocalizationText.Get("network.column.actions"), initialTexts);
            Assert.Contains("Loopback DAV", initialTexts);
            Assert.Contains("Studio NAS", initialTexts);
            Assert.Contains("Office NAS", initialTexts);

            // Connect WebDAV row -> probes real loopback WebDAV server & mounts davBackingDir
            var davRow = networkView.LocationsForTest.Single(r => r.Server?.Id == builtDav.Id);
            await networkView.OpenRowAsync(davRow);
            DrainPendingUiJobs();
            Assert.True(webdavServer.OptionsCount >= 2);
            Assert.Contains(davBackingDir, navigated);
            Assert.True(coordinator.IsConnected(builtDav));

            // Connect SMB row -> mounts smbBackingDir and navigates straight into /Projects subfolder!
            var smbRow = networkView.LocationsForTest.Single(r => r.Server?.Id == smbServer.Id);
            await networkView.OpenRowAsync(smbRow);
            DrainPendingUiJobs();
            Assert.Contains(Path.GetFullPath(smbProjectsDir), navigated);
            Assert.True(coordinator.IsConnected(smbServer));

            // Verify removing a connected server is blocked while connected
            networkView.RemoveSavedServer(smbServer);
            Assert.Contains(remoteConnections.GetSavedServers(), s => s.Id == smbServer.Id);

            // Disconnect SMB (via ConfirmDialog modal -> auto-confirm through AwModalHost!)
            var disconnectTask = networkView.DisconnectRowAsync(
                networkView.LocationsForTest.Single(r => r.Server?.Id == smbServer.Id));
            // ConfirmDialog opens a modal on AwModalHost; invoke its Enter-confirm callback!
            var confirmModal = AwModalHost.Snapshot().LastOrDefault();
            Assert.NotNull(confirmModal);
            Assert.NotNull(confirmModal!.OnEnterConfirm);
            confirmModal.OnEnterConfirm!.Invoke();
            await disconnectTask;

            Assert.False(coordinator.IsConnected(smbServer));
            Assert.Contains(smbBackingDir, unmountCalls);

            // Now removal succeeds once disconnected
            networkView.RemoveSavedServer(smbServer);
            Assert.DoesNotContain(remoteConnections.GetSavedServers(), s => s.Id == smbServer.Id);
        }
        finally
        {
            UnmountComponent(networkView);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // 2. SIMULATED SFTP REMOTE SERVICE + REMOTE EDIT DIALOG + CONSENT DIALOGS
    // ═══════════════════════════════════════════════════════════════════════

    private sealed class SimulatedRemoteFileService : IRemoteFileService
    {
        private readonly Dictionary<string, Dictionary<string, byte[]>> _serverFiles = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _serverDirs = new(StringComparer.Ordinal);
        private string? _currentServer;

        public void SeedServer(string serverId, Dictionary<string, string> files)
        {
            _serverFiles[serverId] = files.ToDictionary(kv => Normalize(kv.Key), kv => Encoding.UTF8.GetBytes(kv.Value), StringComparer.Ordinal);
            _serverDirs[serverId] = new HashSet<string>(StringComparer.Ordinal) { "/" };
            foreach (var key in _serverFiles[serverId].Keys)
            {
                var dir = Path.GetDirectoryName(key)?.Replace('\\', '/') ?? "/";
                while (!string.IsNullOrEmpty(dir) && dir != "/")
                {
                    _serverDirs[serverId].Add(dir);
                    dir = Path.GetDirectoryName(dir)?.Replace('\\', '/') ?? "/";
                }
            }
        }

        private static string Normalize(string p)
        {
            var n = (p ?? "/").Replace('\\', '/');
            if (!n.StartsWith('/')) n = "/" + n;
            return n.Length > 1 ? n.TrimEnd('/') : "/";
        }

        public void SetCurrentServer(string serverId) => _currentServer = serverId;
        public Renci.SshNet.SftpClient? GetConnectedClient() => null;

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
        {
            var sid = _currentServer ?? throw new InvalidOperationException("No server selected");
            var target = Normalize(path);
            var list = new List<FileSystemEntry>();
            if (_serverDirs.TryGetValue(sid, out var dirs))
            {
                foreach (var d in dirs)
                {
                    if (d == "/") continue;
                    var parent = Normalize(Path.GetDirectoryName(d)?.Replace('\\', '/') ?? "/");
                    if (parent == target)
                    {
                        var name = Path.GetFileName(d);
                        list.Add(new FileSystemEntry
                        {
                            Name = name,
                            FullPath = VirtualPath.BuildRemotePath(sid, d),
                            IsDirectory = true,
                            IsWritable = true
                        });
                    }
                }
            }
            if (_serverFiles.TryGetValue(sid, out var files))
            {
                foreach (var (fp, bytes) in files)
                {
                    var parent = Normalize(Path.GetDirectoryName(fp)?.Replace('\\', '/') ?? "/");
                    if (parent == target)
                    {
                        var name = Path.GetFileName(fp);
                        list.Add(new FileSystemEntry
                        {
                            Name = name,
                            FullPath = VirtualPath.BuildRemotePath(sid, fp),
                            Extension = Path.GetExtension(name),
                            Size = bytes.Length,
                            IsDirectory = false,
                            IsWritable = true
                        });
                    }
                }
            }
            return Task.FromResult<IReadOnlyList<FileSystemEntry>>(list);
        }

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return await GetDirectoryContentsAsync(path, cancellationToken).ConfigureAwait(false);
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path)
        {
            var sid = _currentServer ?? "";
            var n = Normalize(path);
            if (_serverFiles.TryGetValue(sid, out var files) && files.TryGetValue(n, out var b))
                return Task.FromResult<FileSystemEntry?>(new FileSystemEntry
                {
                    Name = Path.GetFileName(n),
                    FullPath = VirtualPath.BuildRemotePath(sid, n),
                    Size = b.Length
                });
            return Task.FromResult<FileSystemEntry?>(null);
        }

        public Task<string> CreateFolderAsync(string parentPath, string name)
        {
            var sid = _currentServer ?? throw new InvalidOperationException();
            var full = CombinePath(parentPath, name);
            _serverDirs[sid].Add(full);
            return Task.FromResult(full);
        }

        public Task<string> CreateFileAsync(string parentPath, string name)
            => CreateFileWithContentAsync(parentPath, name, []);

        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content)
        {
            var sid = _currentServer ?? throw new InvalidOperationException();
            var full = CombinePath(parentPath, name);
            _serverFiles[sid][full] = content;
            return Task.FromResult(full);
        }

        public Task DeleteAsync(string path, bool moveToTrash = true)
        {
            var sid = _currentServer ?? throw new InvalidOperationException();
            var n = Normalize(path);
            _serverFiles[sid].Remove(n);
            _serverDirs[sid].Remove(n);
            return Task.CompletedTask;
        }

        public Task DeletePermanentlyAsync(string path) => DeleteAsync(path, moveToTrash: false);

        public Task RenameAsync(string path, string newName)
        {
            var sid = _currentServer ?? throw new InvalidOperationException();
            var n = Normalize(path);
            if (!_serverFiles[sid].Remove(n, out var bytes)) return Task.CompletedTask;
            var parent = GetParentPath(n);
            var dest = CombinePath(parent, newName);
            _serverFiles[sid][dest] = bytes;
            return Task.CompletedTask;
        }

        public Task CopyAsync(string sourcePath, string destDir) => Task.CompletedTask;
        public Task MoveAsync(string sourcePath, string destDir, bool overwrite = false) => Task.CompletedTask;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
            => Task.CompletedTask;
        public string GetParentPath(string path) => Normalize(Path.GetDirectoryName(Normalize(path))?.Replace('\\', '/') ?? "/");
        public string CombinePath(string directory, string name)
        {
            var dir = Normalize(directory);
            return dir == "/" ? "/" + name.TrimStart('/') : dir + "/" + name.TrimStart('/');
        }
        public IReadOnlyList<string> GetVolumes() => [];
        public string HomeDirectory => "/";
        public string RootDirectory => "/";
        public string TrashDirectory => "";
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task<bool> ExistsAsync(string path) => Task.FromResult(_currentServer != null && _serverFiles[_currentServer].ContainsKey(Normalize(path)));
        public bool IsCrossVolume(string sourcePath, string destDirectory) => true;

        public Task DownloadFileAsync(string serverId, string remotePath, string localPath, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            var bytes = _serverFiles[serverId][Normalize(remotePath)];
            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
            File.WriteAllBytes(localPath, bytes);
            progress?.Report(1.0);
            return Task.CompletedTask;
        }

        public Task UploadFileAsync(string serverId, string localPath, string remotePath, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            _serverFiles[serverId][Normalize(remotePath)] = File.ReadAllBytes(localPath);
            progress?.Report(1.0);
            return Task.CompletedTask;
        }
    }

    private sealed class SimulatedRemoteEditService : IRemoteFileEditService
    {
        private readonly List<RemoteEditSession> _sessions = [];
        public IReadOnlyList<RemoteEditSession> Sessions => _sessions.ToArray();
        public bool HasPendingChanges => _sessions.Any(s => s.HasPendingChanges);
        public event Action? Changed;

        public string? LastRetried { get; private set; }
        public string? LastReconnected { get; private set; }
        public string? LastStopped { get; private set; }
        public string? LastResolved { get; private set; }
        public bool? LastOverwrite { get; private set; }
        public TaskCompletionSource? RetryGate { get; set; }

        public void SetSessions(params RemoteEditSession[] sessions)
        {
            _sessions.Clear();
            _sessions.AddRange(sessions);
            Changed?.Invoke();
        }

        public Task<string> DownloadForEditAsync(string remotePath, string serverId)
            => Task.FromResult(Path.Combine(Path.GetTempPath(), Path.GetFileName(remotePath)));

        public Task UploadAsync(string localPath, string remotePath, string serverId)
            => Task.CompletedTask;

        public void WatchForChanges(string localPath, string remotePath, string serverId)
        {
            _sessions.Add(new RemoteEditSession(localPath, remotePath, serverId, RemoteEditState.Synced, null, false));
            Changed?.Invoke();
        }

        public void StopWatching(string localPath)
        {
            LastStopped = localPath;
            _sessions.RemoveAll(s => string.Equals(s.LocalPath, localPath, StringComparison.Ordinal));
            Changed?.Invoke();
        }

        public async Task RetryAsync(string localPath)
        {
            LastRetried = localPath;
            if (RetryGate != null)
                await RetryGate.Task.ConfigureAwait(false);
        }

        public Task ReconnectAsync(string localPath)
        {
            LastReconnected = localPath;
            return Task.CompletedTask;
        }

        public Task ResolveConflictAsync(string localPath, bool overwriteRemote)
        {
            LastResolved = localPath;
            LastOverwrite = overwriteRemote;
            var idx = _sessions.FindIndex(s => string.Equals(s.LocalPath, localPath, StringComparison.Ordinal));
            if (idx >= 0)
                _sessions[idx] = _sessions[idx] with { State = RemoteEditState.Synced, HasPendingChanges = false };
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            _sessions.Clear();
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public void CleanupTempFiles() { }
    }

    [Fact]
    public async Task LiveRemoteEditDialog_AndSftpConsentDialogs_FullParity()
    {
        // 1. Live AwRemoteEditDialog bound to IRemoteFileEditService
        var edits = new SimulatedRemoteEditService();
        var conflictPath = Path.Combine(_tempRoot, "edit-conflict.yaml");
        var failedPath = Path.Combine(_tempRoot, "edit-failed.json");
        var conflictSession = new RemoteEditSession(conflictPath, "/srv/config/edit-conflict.yaml", "srv-1", RemoteEditState.Conflict, null, true);
        var failedSession = new RemoteEditSession(failedPath, "/srv/config/edit-failed.json", "srv-1", RemoteEditState.Failed, "Connection refused by peer", true)
        {
            FailureReason = RemoteEditFailureReason.ConnectionRefused
        };
        edits.SetSessions(conflictSession, failedSession);

        string? revealed = null;
        var comp = (Component)AwRemoteEditDialog.BuildLiveContentForTest(edits, p => { revealed = p; return Task.CompletedTask; });
        MountComponent(comp);
        try
        {
            // Conflict session prioritized on open
            var node1 = BuildNode(comp);
            var texts1 = CollectAllTexts(node1);
            Assert.Contains(LocalizationText.Get("remote-edit.heading.conflict"), texts1);
            Assert.Contains(LocalizationText.Get("remote-edit.overwrite"), texts1);
            Assert.Contains(LocalizationText.Get("remote-edit.keep-local"), texts1);
            Assert.Contains(conflictPath, texts1);

            // Click Reveal local copy button
            var revealBtn = CollectElements(node1).First(e => e.Class.Text.Contains("dialog-location"));
            revealBtn.OnClick?.Invoke(new PointerEvent("click", false));
            Assert.Equal(conflictPath, revealed);

            // Switch to the Failed session via multi-file switcher
            var switcherBtns = CollectElements(node1).Where(e => e.Class.Text.Contains("segment-btn")).ToList();
            Assert.Equal(2, switcherBtns.Count);
            switcherBtns[1].OnClick?.Invoke(new PointerEvent("click", false));

            var node2 = BuildNode(comp);
            var texts2 = CollectAllTexts(node2);
            Assert.Contains(LocalizationText.Get("remote-edit.heading.failed"), texts2);
            Assert.Contains(LocalizationText.Get("remote-edit.error.ConnectionRefused"), texts2);
            Assert.Contains("Connection refused by peer", texts2);
            Assert.Contains(LocalizationText.Get("remote-edit.reconnect"), texts2);
            Assert.Contains(LocalizationText.Get("remote-edit.retry"), texts2);
            Assert.Contains(LocalizationText.Get("remote-edit.stop"), texts2);

            // Trigger Reconnect & Retry on failed session
            var reconnectBtn = CollectElements(node2).Last(e => e.OnClick != null && CollectAllTexts(e, false).Contains(LocalizationText.Get("remote-edit.reconnect")));
            reconnectBtn.OnClick?.Invoke(new PointerEvent("click", false));
            await PumpUiAndWaitAsync(40);
            Assert.Equal(failedPath, edits.LastReconnected);

            var retryBtn = CollectElements(node2).Last(e => e.OnClick != null && CollectAllTexts(e, false).Contains(LocalizationText.Get("remote-edit.retry")));
            retryBtn.OnClick?.Invoke(new PointerEvent("click", false));
            await PumpUiAndWaitAsync(40);
            Assert.Equal(failedPath, edits.LastRetried);

            // Switch back to conflict session and resolve via Overwrite + ConfirmDialog!
            switcherBtns = CollectElements(BuildNode(comp)).Where(e => e.Class.Text.Contains("segment-btn")).ToList();
            switcherBtns[0].OnClick?.Invoke(new PointerEvent("click", false));
            var conflictNode = BuildNode(comp);
            var overwriteBtn = CollectElements(conflictNode).Last(e => e.OnClick != null && CollectAllTexts(e, false).Contains(LocalizationText.Get("remote-edit.overwrite")));
            overwriteBtn.OnClick?.Invoke(new PointerEvent("click", false));
            await PumpUiAndWaitAsync(40);

            var confirmModal = AwModalHost.Snapshot().LastOrDefault();
            Assert.NotNull(confirmModal);
            confirmModal!.OnEnterConfirm?.Invoke();
            await PumpUiAndWaitAsync(40);
            Assert.Equal(conflictPath, edits.LastResolved);
            Assert.True(edits.LastOverwrite);

            // Removing all sessions collapses empty footer and shows empty heading
            edits.SetSessions();
            var emptyNode = BuildNode(comp);
            var emptyTexts = CollectAllTexts(emptyNode);
            Assert.Contains(LocalizationText.Get("remote-edit.empty"), emptyTexts);
            Assert.DoesNotContain(LocalizationText.Get("remote-edit.retry"), emptyTexts);
        }
        finally
        {
            UnmountComponent(comp);
        }

        // 2. SFTP Host Key Consent (1:1 SftpHostKey signature + trust & cancel)
        var hostKey = new SftpHostKey("prod.example.com", 22, "ssh-ed25519", "SHA256:abcdef1234567890");
        var trustTask = MacExplorer.Views.Dialogs.SftpHostKeyConsent.ConfirmAsync(hostKey, CancellationToken.None);
        var hostModal = AwModalHost.Snapshot().LastOrDefault();
        Assert.NotNull(hostModal);
        var hostModalTexts = CollectAllTexts(hostModal!.ContentFactory(() => AwModalHost.Close(hostModal.Id)));
        Assert.Contains("prod.example.com:22", hostModalTexts);
        Assert.Contains("ssh-ed25519", hostModalTexts);
        Assert.Contains("SHA256:abcdef1234567890", hostModalTexts);
        hostModal.OnEnterConfirm?.Invoke();
        Assert.True(await trustTask);

        // Host key cancellation via CancellationToken
        using var cancelCts = new CancellationTokenSource();
        var cancelledTrust = MacExplorer.Views.Dialogs.SftpHostKeyConsent.ConfirmAsync(hostKey, cancelCts.Token);
        cancelCts.Cancel();
        Assert.False(await cancelledTrust);

        // 3. SFTP Private Key Passphrase Consent (1:1 RemoteServerInfo signature returning (Passphrase, Remember)?)
        var keyServer = new RemoteServerInfo
        {
            Host = "prod.example.com",
            PrivateKeyPath = "/Users/test/.ssh/id_ed25519"
        };
        var passTask = MacExplorer.Views.Dialogs.SftpPrivateKeyConsent.RequestAsync(keyServer, CancellationToken.None);
        var passModal = AwModalHost.Snapshot().LastOrDefault();
        Assert.NotNull(passModal);
        Assert.Contains("id_ed25519", passModal!.Title);
        AwModalHost.DismissTop();
        Assert.Null(await passTask);

        // 4. ConfirmDialog.ShowDialog<bool> bridge works (critical for FileListViewModel.ConfirmNetworkUnmountAsync!)
        var confirmDialog = new MacExplorer.Views.Dialogs.ConfirmDialog("断开", "确定断开？", "断开");
        var confirmShowTask = confirmDialog.ShowDialog<bool>(new MacExplorer.Views.MainWindow());
        var activeConfirm = AwModalHost.Snapshot().LastOrDefault();
        Assert.NotNull(activeConfirm);
        activeConfirm!.OnEnterConfirm?.Invoke();
        Assert.True(await confirmShowTask);

        // 5. Verify App.axaml.cs wires ConfirmHostKeyAsync and RequestPrivateKeyPassphraseAsync on RemoteConnectionService
        var appSrc = File.ReadAllText(Path.Combine(FindRepoRoot(), "App.axaml.cs"));
        Assert.Contains("ConfirmHostKeyAsync = Views.Dialogs.SftpHostKeyConsent.ConfirmAsync", appSrc);
        Assert.Contains("RequestPrivateKeyPassphraseAsync = Views.Dialogs.SftpPrivateKeyConsent.RequestAsync", appSrc);
    }

    [Fact]
    public async Task SimulatedRemoteSftpService_BrowseDownloadUploadAndDelete()
    {
        var remoteSvc = new SimulatedRemoteFileService();
        remoteSvc.SeedServer("srv-demo", new Dictionary<string, string>
        {
            ["/projects/readme.md"] = "# Remote Readme",
            ["/projects/data.json"] = "{\"ok\":true}"
        });
        remoteSvc.SetCurrentServer("srv-demo");

        var rootEntries = await remoteSvc.GetDirectoryContentsAsync("/");
        var projectsDir = Assert.Single(rootEntries);
        Assert.True(projectsDir.IsDirectory);
        Assert.Equal("projects", projectsDir.Name);
        Assert.Equal(VirtualPath.BuildRemotePath("srv-demo", "/projects"), projectsDir.FullPath);

        var subEntries = await remoteSvc.GetDirectoryContentsAsync("/projects");
        Assert.Equal(2, subEntries.Count);

        var downloadPath = Path.Combine(_tempRoot, "downloaded-readme.md");
        await remoteSvc.DownloadFileAsync("srv-demo", "/projects/readme.md", downloadPath);
        Assert.Equal("# Remote Readme", File.ReadAllText(downloadPath));

        File.WriteAllText(downloadPath, "# Updated Remote Readme");
        await remoteSvc.UploadFileAsync("srv-demo", downloadPath, "/projects/readme.md");

        var verifyPath = Path.Combine(_tempRoot, "verify-readme.md");
        await remoteSvc.DownloadFileAsync("srv-demo", "/projects/readme.md", verifyPath);
        Assert.Equal("# Updated Remote Readme", File.ReadAllText(verifyPath));

        await remoteSvc.DeleteAsync("/projects/data.json");
        Assert.False(await remoteSvc.ExistsAsync("/projects/data.json"));
    }

    // ═══════════════════════════════════════════════════════════════════════
    // 3. SIMULATED ICLOUD DRIVE: CLOUD-ONLY -> DOWNLOADING WAVE -> THUMBNAIL
    // ═══════════════════════════════════════════════════════════════════════

    private sealed class FakeCloudBackend : MacCloudDriveService.IBackend
    {
        public string? ICloudDrivePath { get; set; }
        public ConcurrentDictionary<string, bool> Dataless { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, (int State, string? Error)> States { get; } = new(StringComparer.Ordinal);
        public int StartCalls;
        public int EvictCalls;

        public bool IsDataless(string path) => Dataless.TryGetValue(path, out var v) && v;
        public string? StartDownload(string path)
        {
            Interlocked.Increment(ref StartCalls);
            return null;
        }
        public string? Evict(string path)
        {
            Interlocked.Increment(ref EvictCalls);
            Dataless[path] = true;
            States[path] = (1, null);
            return null;
        }
        public (int State, string? Error) GetDownloadState(string path)
            => States.TryGetValue(path, out var st) ? st : (IsDataless(path) ? 1 : 0, null);
        public void EnsureAccess(string path) { }
    }

    [Theory]
    [InlineData(".txt", false)]
    [InlineData(".json", false)]
    [InlineData(".md", false)]
    [InlineData(".pdf", false)]
    [InlineData(".JPG", true)]
    public void ColumnThumbnails_OnlyReplaceImageIcons(string extension, bool expected)
    {
        var view = new MillerColumnsView { ThumbnailService = new CountingThumbnailService() };
        var file = new FileSystemEntry
        {
            Name = "sample" + extension, Extension = extension,
            FullPath = Path.Combine(Path.GetTempPath(), "sample" + extension)
        };
        Assert.Equal(expected, view.CanUseColumnThumbnail(file));
        file.IsCloudOnly = true;
        Assert.False(view.CanUseColumnThumbnail(file));
    }

    private sealed class CountingThumbnailService : IThumbnailService
    {
        private readonly Dictionary<string, byte[]> _pngBytes = new(StringComparer.Ordinal);
        public int RequestCount;
        public List<string> RequestedPaths { get; } = [];
        public List<string> EvictedPaths { get; } = [];

        public void RegisterImage(string path) => _pngBytes[path] = File.ReadAllBytes(path);

        public bool IsImageFile(string extension) => extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp";

        public Task<ThumbnailResult?> GetThumbnailResultAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        {
            Interlocked.Increment(ref RequestCount);
            lock (RequestedPaths) RequestedPaths.Add(filePath);
            return Task.FromResult(_pngBytes.TryGetValue(filePath, out var bytes)
                ? new ThumbnailResult(bytes, filePath)
                : null);
        }

        public Task<byte[]?> GetThumbnailAsync(string filePath, int maxSize = 128, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref RequestCount);
            lock (RequestedPaths) RequestedPaths.Add(filePath);
            return Task.FromResult(_pngBytes.TryGetValue(filePath, out var bytes) ? bytes : null);
        }

        public Task<Avalonia.Media.Imaging.Bitmap?> GetThumbnailBitmapAsync(string filePath, int maxSize = 128, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref RequestCount);
            lock (RequestedPaths) RequestedPaths.Add(filePath);
            if (!_pngBytes.TryGetValue(filePath, out var bytes))
                return Task.FromResult<Avalonia.Media.Imaging.Bitmap?>(null);
            using var ms = new MemoryStream(bytes);
            return Task.FromResult<Avalonia.Media.Imaging.Bitmap?>(new Avalonia.Media.Imaging.Bitmap(ms));
        }

        public Task<byte[]?> GetFaceCropAsync(string filePath, float bx, float by, float bw, float bh, int maxPixelSize = 128, CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);

        public void EvictFromCache(string filePath)
        {
            lock (EvictedPaths) EvictedPaths.Add(filePath);
        }
    }

    private sealed class FakeTaskManager : IBackgroundTaskManager
    {
        private readonly List<BackgroundTaskInfo> _tasks = [];
        public IReadOnlyList<BackgroundTaskInfo> Tasks => _tasks.ToArray();
        public event Action? TasksChanged;

        public BackgroundTaskInfo AddTask(string label, Func<Task>? onCompleted = null)
            => AddTask(label, BackgroundTaskKind.Generic, onCompleted);

        public BackgroundTaskInfo AddTask(string label, BackgroundTaskKind kind, Func<Task>? onCompleted = null, Func<Task>? retryAction = null)
        {
            var info = new BackgroundTaskInfo
            {
                Label = label,
                Kind = kind,
                State = BackgroundTaskState.Running,
                OnCompleted = onCompleted,
                RetryAction = retryAction
            };
            _tasks.Add(info);
            TasksChanged?.Invoke();
            return info;
        }

        public void UpdateProgress(string taskId, double progress, string currentFile, string? label = null) { }
        public void CompleteTask(string taskId)
        {
            if (_tasks.FirstOrDefault(t => t.Id == taskId) is { } t) t.State = BackgroundTaskState.Completed;
            TasksChanged?.Invoke();
        }
        public void FailTask(string taskId, string error, string? errorDetail = null)
        {
            if (_tasks.FirstOrDefault(t => t.Id == taskId) is { } t)
            {
                t.State = BackgroundTaskState.Failed;
                t.ErrorMessage = error;
            }
            TasksChanged?.Invoke();
        }
        public void CancelTask(string taskId)
        {
            if (_tasks.FirstOrDefault(t => t.Id == taskId) is { } t)
            {
                t.State = BackgroundTaskState.Cancelled;
                t.Cts.Cancel();
            }
            TasksChanged?.Invoke();
        }
        public void RetryTask(string taskId) { }
        public void MinimizeTask(string taskId) { }
        public void RemoveTask(string taskId) => _tasks.RemoveAll(t => t.Id == taskId);
    }

    [Fact]
    public async Task ICloud_EndToEnd_CloudOnlyBadge_DownloadingWaveAnimation_DownloadedThumbnailReload_AndEvict()
    {
        var icloudDir = Path.Combine(_tempRoot, "iCloudDrive");
        Directory.CreateDirectory(icloudDir);
        var photoPath = CreateTestPng(Path.Combine(icloudDir, "vacation.png"), new SKColor(0xE1, 0x1D, 0x48));

        var backend = new FakeCloudBackend { ICloudDrivePath = icloudDir };
        backend.Dataless[photoPath] = true;
        backend.States[photoPath] = (2, null); // Downloading once started

        var tasks = new FakeTaskManager();
        var thumbSvc = new CountingThumbnailService();
        thumbSvc.RegisterImage(photoPath);

        using var cloudService = new MacCloudDriveService(
            backend,
            tasks,
            thumbSvc,
            dispatchToUi: a => a(),
            pollDelaysMs: [15]);

        // Set up real FileListViewModel subscribed to simulated iCloud service
        var fileSvc = new MacExplorer.Platforms.MacCatalyst.Services.MacFileService();
        var nav = new NavigationViewModel(fileSvc) { CurrentPath = icloudDir };
        using var vm = new FileListViewModel(
            nav,
            new FileOpsViewModel(fileService: fileSvc),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fileSvc);
        vm.SetCloudDriveServiceForTests(cloudService);

        var entry = new FileSystemEntry
        {
            Name = "vacation.png",
            FullPath = photoPath,
            Extension = ".png",
            Size = new FileInfo(photoPath).Length,
            IsDirectory = false,
            IsReadable = true,
            IsWritable = true,
            IsCloudOnly = true,
            IsCloudDownloading = false
        };
        vm.Entries.Add(entry);
        BoundedBitmapLruCache.SharedThumbnails.RemoveByPathPrefix(photoPath);

        // Mount all three AwAUI views (FastFileListView, MillerColumnsView, FileGalleryView)
        var listView = new FastFileListView
        {
            Entries = [entry],
            Mode = ViewMode.Grid,
            ThumbnailService = thumbSvc
        };
        var millerView = new MillerColumnsView
        {
            Columns = [new MillerColumnState { Index = 0, DirectoryPath = icloudDir, Entries = [entry] }],
            ThumbnailService = thumbSvc
        };
        var galleryView = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry,
            ThumbnailService = thumbSvc
        };

        var paintList = typeof(FastFileListView).GetMethod("Paint", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var textEngine = new TestTextEngine();

        void PaintMillerColumn(MillerColumnsView mv)
        {
            var built = BuildNode(mv);
            var surface = CollectElements(built).OfType<DrawingSurface>().First(s => s.Draw != null);
            var dcM = new DrawingContext(512);
            surface.Draw!(new DrawingSurfacePaintContext(dcM, new Rect(0, 0, 240, 300), textEngine, null!, 2f));
        }

        MountComponent(listView);
        MountComponent(millerView);
        MountComponent(galleryView);
        try
        {
            // ── PHASE 1: 未下载 (CloudOnly) ──
            // Paint List, Grid, CardGrid, and Miller column — cloud badge renders, NO thumbnail fetched, NO wave timer!
            foreach (var (mode, gridLayout) in new[] { (ViewMode.List, GridLayoutMode.Standard), (ViewMode.Grid, GridLayoutMode.Standard), (ViewMode.Grid, GridLayoutMode.CompactCard) })
            {
                listView.Mode = mode;
                listView.GridLayout = gridLayout;
                var dc = new DrawingContext(512);
                paintList.Invoke(listView, [new DrawingSurfacePaintContext(dc, new Rect(0, 0, 640, 360), textEngine, null!, 2f)]);
            }
            PaintMillerColumn(millerView);

            // Gallery shows placeholder icon + CloudOverlaySurface (NOT hero-img!)
            var galleryCloudNode = BuildNode(galleryView);
            var galleryCloudElems = CollectElements(galleryCloudNode);
            Assert.Contains(galleryCloudElems, e => Equals(e.Key, $"hero-placeholder-icon:{photoPath}"));
            Assert.DoesNotContain(galleryCloudElems, e => Equals(e.Key, $"hero-img:{photoPath}"));
            Assert.Contains(CollectComponents(galleryCloudNode), c => c is CloudOverlaySurface);

            // Strictly zero thumbnail requests while cloud-only, and wave timer is idle
            Assert.Equal(0, thumbSvc.RequestCount);
            Assert.False(listView.IsCloudWaveTimerActiveForTest);
            Assert.False(millerView.IsCloudWaveTimerActiveForTest);

            // Context menu shows "立即下载", does NOT show "移除本地下载", disables Copy/Compress
            var sp = new ServiceCollection().AddSingleton<ICloudDriveService>(cloudService).BuildServiceProvider();
            var menuCloudOnly = AwContextMenuBuilder.BuildFileMenu(new ContextMenuContext
            {
                FileList = vm,
                Services = sp,
                TargetEntry = entry,
                SelectedEntries = [entry]
            });
            Assert.Contains(menuCloudOnly, m => m.Label == LocalizationText.Get("icloud.download_now"));
            Assert.DoesNotContain(menuCloudOnly, m => m.Label == LocalizationText.Get("icloud.evict_local"));
            Assert.True(menuCloudOnly.First(m => m.Label == "拷贝").IsDisabled);
            Assert.False(menuCloudOnly.First(m => m.Label == "重命名").IsDisabled);
            Assert.False(menuCloudOnly.First(m => m.Label == "删除").IsDisabled);

            // ── PHASE 2: 下载中动画 (CloudDownloading) ──
            // Opening a cloud-only entry intercepts via FileListViewModel.OpenEntryAsync -> MacCloudDriveService
            vm.StatusText = "untouched";
            await vm.OpenEntryAsync(entry);
            Assert.Equal("untouched", vm.StatusText); // Never writes downloading text to status bar!
            Assert.Single(tasks.Tasks);
            Assert.Equal(BackgroundTaskKind.CloudDownload, tasks.Tasks[0].Kind);
            Assert.True(entry.IsCloudDownloading);
            Assert.True(entry.IsCloudOnly);

            // Pump UIThread jobs & wait for 30fps wave timer ticks to advance wave phase
            await PumpUiAndWaitAsync(150);
            Assert.True(listView.HasCloudDownloadingRowsForTest);
            Assert.True(listView.IsCloudWaveTimerActiveForTest);
            Assert.True(listView.CloudWavePhaseForTest > 0f, "FastFileListView cloud wave phase should advance while downloading");
            Assert.True(millerView.HasCloudDownloadingRowsForTest);
            Assert.True(millerView.IsCloudWaveTimerActiveForTest);
            Assert.True(millerView.CloudWavePhaseForTest > 0f, "MillerColumnsView cloud wave phase should advance while downloading");

            // Paint wave overlays in Grid, List, CardGrid, and Miller column
            var phaseBefore = listView.CloudWavePhaseForTest;
            await PumpUiAndWaitAsync(90);
            Assert.True(listView.CloudWavePhaseForTest > phaseBefore, "Cloud wave animation phase should keep advancing across ticks");

            foreach (var (mode, gridLayout) in new[] { (ViewMode.List, GridLayoutMode.Standard), (ViewMode.Grid, GridLayoutMode.Standard), (ViewMode.Grid, GridLayoutMode.CompactCard) })
            {
                listView.Mode = mode;
                listView.GridLayout = gridLayout;
                var dcWave = new DrawingContext(512);
                paintList.Invoke(listView, [new DrawingSurfacePaintContext(dcWave, new Rect(0, 0, 640, 360), textEngine, null!, 2f)]);
            }
            PaintMillerColumn(millerView);

            // Still zero thumbnail requests while downloading!
            Assert.Equal(0, thumbSvc.RequestCount);

            // Context menu while downloading: NO "立即下载", NO "移除本地下载", ALL actions disabled
            var menuDownloading = AwContextMenuBuilder.BuildFileMenu(new ContextMenuContext
            {
                FileList = vm,
                Services = sp,
                TargetEntry = entry,
                SelectedEntries = [entry]
            });
            Assert.DoesNotContain(menuDownloading, m => m.Label == LocalizationText.Get("icloud.download_now"));
            Assert.DoesNotContain(menuDownloading, m => m.Label == LocalizationText.Get("icloud.evict_local"));
            Assert.True(menuDownloading.First(m => m.Label == "拷贝").IsDisabled);
            Assert.True(menuDownloading.First(m => m.Label == "删除").IsDisabled);
            Assert.True(menuDownloading.First(m => m.Label == "重命名").IsDisabled);
            Assert.True(menuDownloading.First(m => m.Label == "打开").IsDisabled);

            // ── PHASE 3: 下载完成 -> 停止动画 + 自动拉取真实缩略图 (Local) ──
            backend.Dataless[photoPath] = false;
            backend.States[photoPath] = (0, null);

            await WaitUntilAsync(() => !entry.IsCloudDownloading && !entry.IsCloudOnly, timeoutMs: 2000);
            await PumpUiAndWaitAsync(60);

            Assert.Equal(BackgroundTaskState.Completed, tasks.Tasks[0].State);
            Assert.False(listView.IsCloudWaveTimerActiveForTest);
            Assert.False(millerView.IsCloudWaveTimerActiveForTest);
            Assert.Contains(photoPath, thumbSvc.EvictedPaths);

            // Paint Grid & Miller -> immediately triggers IThumbnailService.GetThumbnailBitmapAsync and populates SharedThumbnails!
            listView.Mode = ViewMode.Grid;
            listView.GridLayout = GridLayoutMode.Standard;
            var dcAfter = new DrawingContext(512);
            paintList.Invoke(listView, [new DrawingSurfacePaintContext(dcAfter, new Rect(0, 0, 640, 360), textEngine, null!, 2f)]);

            await WaitUntilAsync(() => thumbSvc.RequestCount > 0 && BoundedBitmapLruCache.SharedThumbnails.TryGetValue($"{photoPath}:128", out var bmp) && bmp != null, timeoutMs: 2000);
            Assert.True(BoundedBitmapLruCache.SharedThumbnails.TryGetValue($"{photoPath}:128", out var loadedThumb));
            Assert.NotNull(loadedThumb);
            Assert.Equal(64, loadedThumb!.PixelSize.Width);
            Assert.Equal(64, loadedThumb.PixelSize.Height);

            // Gallery now renders the real hero image (hero-img:) instead of the cloud placeholder!
            var galleryLocalNode = BuildNode(galleryView);
            var galleryLocalElems = CollectElements(galleryLocalNode);
            Assert.Contains(galleryLocalElems, e => Equals(e.Key, $"hero-img:{photoPath}"));
            Assert.DoesNotContain(galleryLocalElems, e => Equals(e.Key, $"hero-placeholder-icon:{photoPath}"));

            // Context menu now offers "移除本地下载" and re-enables Copy/Open
            var menuLocal = AwContextMenuBuilder.BuildFileMenu(new ContextMenuContext
            {
                FileList = vm,
                Services = sp,
                TargetEntry = entry,
                SelectedEntries = [entry]
            });
            Assert.Contains(menuLocal, m => m.Label == LocalizationText.Get("icloud.evict_local"));
            Assert.DoesNotContain(menuLocal, m => m.Label == LocalizationText.Get("icloud.download_now"));
            Assert.False(menuLocal.First(m => m.Label == "拷贝").IsDisabled);
            Assert.False(menuLocal.First(m => m.Label == "打开").IsDisabled);

            // ── PHASE 4: 移除本地下载 (Evict -> reverts to CloudOnly & drops cached thumbnail) ──
            await cloudService.EvictAsync(photoPath);
            await PumpUiAndWaitAsync(40);
            Assert.True(entry.IsCloudOnly);
            Assert.False(entry.IsCloudDownloading);
            Assert.False(BoundedBitmapLruCache.SharedThumbnails.TryGetValue($"{photoPath}:128", out _));

            var galleryEvictedNode = BuildNode(galleryView);
            Assert.Contains(CollectElements(galleryEvictedNode), e => Equals(e.Key, $"hero-placeholder-icon:{photoPath}"));
        }
        finally
        {
            UnmountComponent(listView);
            UnmountComponent(millerView);
            UnmountComponent(galleryView);
        }
    }

    [Fact]
    public void CloudIconOverlay_DrawsBadgeAndWaveInLightAndDarkWithoutErrors()
    {
        foreach (var dark in new[] { false, true })
        {
            var accent = CloudIconOverlay.ResolveAccentColor(dark);
            var dcBadge = new DrawingContext(256);
            CloudIconOverlay.DrawCloudBadge(dcBadge, new Rect(10, 10, 64, 64), isLarge: true, isDark: dark);
            CloudIconOverlay.DrawCloudBadge(dcBadge, new Rect(10, 10, 18, 18), isLarge: false, isDark: dark, avoidBottomRight: true);
            CloudIconOverlay.DrawCloudBadge(dcBadge, new Rect(10, 10, 48, 48), isLarge: true, isDark: dark, avoidTopRight: true);

            var dcWave = new DrawingContext(256);
            CloudIconOverlay.DrawWaveOverlay(dcWave, new Rect(10, 10, 64, 64), phaseSeconds: 0.4f, accent, isCompact: false);
            CloudIconOverlay.DrawWaveOverlay(dcWave, new Rect(10, 10, 18, 18), phaseSeconds: 1.6f, accent, isCompact: true);
        }
    }

    [Fact]
    public async Task CloudDownloadRefresh_SameFirstAndLastEntries_UpdatesSlotsStopsWaveAndReloadsThumbnail()
    {
        var icloudDir = Path.Combine(_tempRoot, "iCloudRefreshRegression");
        Directory.CreateDirectory(icloudDir);
        var firstPath = CreateTestPng(Path.Combine(icloudDir, "a_first.png"), new SKColor(0x22, 0xC5, 0x5E));
        var middlePath = CreateTestPng(Path.Combine(icloudDir, "b_middle.png"), new SKColor(0x3B, 0x82, 0xF6));
        var lastPath = CreateTestPng(Path.Combine(icloudDir, "c_last.png"), new SKColor(0xF5, 0x9E, 0x0B));
        var fixedTime = new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);

        FileSystemEntry Make(string path, bool cloudOnly, bool downloading) => new()
        {
            Name = Path.GetFileName(path),
            FullPath = path,
            Extension = ".png",
            Size = new FileInfo(path).Length,
            LastModified = fixedTime,
            IsDirectory = false,
            IsReadable = true,
            IsWritable = true,
            IsCloudOnly = cloudOnly,
            IsCloudDownloading = downloading
        };

        var thumbSvc = new CountingThumbnailService();
        thumbSvc.RegisterImage(middlePath);
        BoundedBitmapLruCache.SharedThumbnails.RemoveByPathPrefix(middlePath);

        var oldEntries = new[]
        {
            Make(firstPath, cloudOnly: false, downloading: false),
            Make(middlePath, cloudOnly: true, downloading: true),
            Make(lastPath, cloudOnly: true, downloading: false)
        };
        var refreshedEntries = new[]
        {
            Make(firstPath, cloudOnly: false, downloading: false),
            Make(middlePath, cloudOnly: false, downloading: false),
            Make(lastPath, cloudOnly: true, downloading: false)
        };

        var listView = new FastFileListView
        {
            Entries = oldEntries,
            EntriesVersion = 1,
            Mode = ViewMode.Grid,
            ThumbnailService = thumbSvc
        };
        var nextListView = new FastFileListView
        {
            Entries = refreshedEntries,
            EntriesVersion = 2,
            Mode = ViewMode.Grid,
            ThumbnailService = thumbSvc
        };

        var propsEqualList = typeof(FastFileListView).GetMethod("PropsEqual", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var adoptPropsList = typeof(FastFileListView).GetMethod("AdoptProps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var paintList = typeof(FastFileListView).GetMethod("Paint", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var textEngine = new TestTextEngine();

        MountComponent(listView);
        try
        {
            // Initial paint caches _slots referencing oldEntries and starts the downloading wave timer.
            paintList.Invoke(listView, [new DrawingSurfacePaintContext(new DrawingContext(512), new Rect(0, 0, 640, 360), textEngine, null!, 2f)]);
            Assert.True(listView.HasCloudDownloadingRowsForTest);
            Assert.True(listView.IsCloudWaveTimerActiveForTest);

            // Refresh replaces entry instances while [0] and [^1] keep identical path/mtime/size.
            // PropsEqual must detect the new entry instances (even without EntriesVersion bumping).
            var sameVersionNext = new FastFileListView
            {
                Entries = refreshedEntries,
                EntriesVersion = 1,
                Mode = ViewMode.Grid,
                ThumbnailService = thumbSvc
            };
            Assert.False((bool)propsEqualList.Invoke(listView, [sameVersionNext])!);
            Assert.False((bool)propsEqualList.Invoke(listView, [nextListView])!);

            adoptPropsList.Invoke(listView, [nextListView]);
            Assert.False(listView.HasCloudDownloadingRowsForTest);
            Assert.False(listView.IsCloudWaveTimerActiveForTest);

            // Paint again: EnsureLayout must rebuild _slots with refreshedEntries and trigger thumbnail load for middlePath.
            paintList.Invoke(listView, [new DrawingSurfacePaintContext(new DrawingContext(512), new Rect(0, 0, 640, 360), textEngine, null!, 2f)]);
            await WaitUntilAsync(() => thumbSvc.RequestCount > 0 && BoundedBitmapLruCache.SharedThumbnails.TryGetValue($"{middlePath}:128", out var bmp) && bmp != null, timeoutMs: 2000);
        }
        finally
        {
            UnmountComponent(listView);
        }

        // Gallery and Miller views must also detect refreshed entry instances when [0] and [^1] match.
        var galleryView = new FileGalleryView { Entries = oldEntries, EntriesVersion = 1, SelectedEntry = oldEntries[1] };
        var nextGalleryView = new FileGalleryView { Entries = refreshedEntries, EntriesVersion = 1, SelectedEntry = refreshedEntries[1] };
        var propsEqualGallery = typeof(FileGalleryView).GetMethod("PropsEqual", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.False((bool)propsEqualGallery.Invoke(galleryView, [nextGalleryView])!);

        var millerView = new MillerColumnsView
        {
            Columns = [new MillerColumnState { Index = 0, DirectoryPath = icloudDir, Entries = oldEntries }]
        };
        MountComponent(millerView);
        try
        {
            _ = BuildNode(millerView);
            var nextMillerView = new MillerColumnsView
            {
                Columns = [new MillerColumnState { Index = 0, DirectoryPath = icloudDir, Entries = refreshedEntries }]
            };
            var propsEqualMiller = typeof(MillerColumnsView).GetMethod("PropsEqual", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.False((bool)propsEqualMiller.Invoke(millerView, [nextMillerView])!);
        }
        finally
        {
            UnmountComponent(millerView);
        }
    }

    private static List<Component> CollectComponents(Node? node, int depth = 0)
    {
        var result = new List<Component>();
        WalkComponents(node, result, depth);
        return result;
    }

    private static void WalkComponents(Node? node, List<Component> result, int depth)
    {
        if (node == null || depth > 32) return;
        if (node is Component c)
        {
            result.Add(c);
            WalkComponents(BuildNode(c), result, depth + 1);
            return;
        }
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                WalkComponents(child, result, depth + 1);
        }
    }

    private static void DrainPendingUiJobs()
    {
        var field = typeof(Dispatcher).GetField("PendingBeforeAttach", BindingFlags.Static | BindingFlags.NonPublic);
        if (field?.GetValue(null) is ConcurrentQueue<Action> queue)
        {
            while (queue.TryDequeue(out var action))
            {
                try { action(); } catch { }
            }
        }
    }

    private static async Task PumpUiAndWaitAsync(int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            DrainPendingUiJobs();
            await Task.Delay(12).ConfigureAwait(false);
        }
        DrainPendingUiJobs();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end)
        {
            DrainPendingUiJobs();
            if (condition()) return;
            await Task.Delay(15).ConfigureAwait(false);
        }
        DrainPendingUiJobs();
        Assert.True(condition(), "Timed out waiting for expected state.");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MacExplorer.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }
}
