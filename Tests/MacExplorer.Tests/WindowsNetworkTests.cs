#if WINDOWS
using System.Net.NetworkInformation;
using MacExplorer.Models;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Network")]
public sealed class WindowsNetworkTests : IDisposable
{
    private readonly GrantedFeatureAccess _featureAccess = new();
    public void Dispose() => _featureAccess.Dispose();

    [Theory]
    [InlineData("smb://nas.local/Files", @"\\nas.local\Files")]
    [InlineData("smb://nas.local/%E5%85%B1%E4%BA%AB%20%E6%96%87%E4%BB%B6/sub", @"\\nas.local\共享 文件\sub")]
    [InlineData("smb://[fe80::1]/Files", @"\\fe80--1.ipv6-literal.net\Files")]
    [InlineData(@"\\192.168.1.10\share\", @"\\192.168.1.10\share")]
    [InlineData("https://dav.example.com/files/", @"\\dav.example.com@SSL\DavWWWRoot\files")]
    [InlineData("https://dav.example.com:8443/files/", @"\\dav.example.com@SSL@8443\DavWWWRoot\files")]
    [InlineData("https://dav.example.com/", @"\\dav.example.com@SSL\DavWWWRoot")]
    [InlineData("http://dav.example.com/files/", @"\\dav.example.com\DavWWWRoot\files")]
    [InlineData("http://dav.example.com:8080/files/", @"\\dav.example.com@8080\DavWWWRoot\files")]
    public void ConvertsUrisToWindowsUncRemoteNames(string input, string expected)
    {
        Assert.Equal(expected, WindowsNetworkNative.ConvertUriToWindowsRemoteName(input));
    }

    [Theory]
    [InlineData(@"\\nas.local\Files", "smb://nas.local:445/Files", "SMB")]
    [InlineData(@"\\nas.local\共享 文件", "smb://nas.local:445/%E5%85%B1%E4%BA%AB%20%E6%96%87%E4%BB%B6", "SMB")]
    [InlineData(@"\\dav.example.com@SSL\DavWWWRoot\Files", "https://dav.example.com/Files", "WebDAV")]
    [InlineData(@"\\dav.example.com@SSL@8443\DavWWWRoot\Files", "https://dav.example.com:8443/Files", "WebDAV")]
    [InlineData(@"\\dav.example.com@8080\DavWWWRoot\Files", "http://dav.example.com:8080/Files", "WebDAV")]
    [InlineData(@"\\dav.example.com@SSL\DavWWWRoot", "https://dav.example.com/", "WebDAV")]
    public void ConvertsWindowsRemoteNamesToCanonicalSourceUrls(string remoteName, string expectedUrl, string expectedProtocol)
    {
        var sourceUrl = WindowsNetworkNative.ConvertWindowsRemoteNameToSourceUrl(remoteName);
        Assert.Equal(expectedUrl, sourceUrl);

        var row = new NetworkLocationRow("Test", "Mounted", Volume: new VolumeInfo
        {
            Path = remoteName,
            SourceUrl = sourceUrl,
            IsNetwork = true
        });
        Assert.Equal(expectedProtocol, row.Protocol);
    }

    [Fact]
    public void ConvertedSourceUrlsMatchSmbAndWebDavServerDefinitions()
    {
        var smbServer = new RemoteServerInfo
        {
            ServiceType = RemoteServiceType.Smb,
            Host = "nas.local",
            Port = 445,
            ShareName = "共享 文件"
        };
        var smbSource = WindowsNetworkNative.ConvertWindowsRemoteNameToSourceUrl(@"\\nas.local\共享 文件");
        Assert.True(NetworkMountAddress.MatchesEndpoint(smbServer, smbSource));

        var davServer = new RemoteServerInfo
        {
            ServiceType = RemoteServiceType.WebDav,
            Host = "dav.example.com",
            Port = 8443,
            WebDavUrl = "https://dav.example.com:8443/Files/"
        };
        var davSource = WindowsNetworkNative.ConvertWindowsRemoteNameToSourceUrl(@"\\dav.example.com@SSL@8443\DavWWWRoot\Files");
        Assert.True(NetworkMountAddress.MatchesEndpoint(davServer, davSource));
    }

    [Theory]
    [InlineData("WORKGROUP", "alice", @"WORKGROUP\alice")]
    [InlineData("", "alice", "alice")]
    [InlineData("WORKGROUP", @"CORP\alice", @"CORP\alice")]
    [InlineData("WORKGROUP", "alice@corp.local", "alice@corp.local")]
    [InlineData("WORKGROUP", "", null)]
    public void FormatsWindowsDomainAndUsername(string domain, string user, string? expected)
    {
        Assert.Equal(expected, WindowsNetworkNative.FormatWindowsUsername(domain, user));
    }

    [Theory]
    [InlineData("smb://nas/Files", @"WORKGROUP\alice", @"WORKGROUP\alice")]
    [InlineData("smb://WORKGROUP;alice@nas/Files", "", @"WORKGROUP\alice")]
    [InlineData("smb://alice@nas/Files", "", "alice")]
    [InlineData("smb://nas/Files", "", null)]
    public void ExtractsEffectiveUsernameFromDirectArgOrUri(string uri, string user, string? expected)
    {
        Assert.Equal(expected, WindowsNetworkNative.ExtractEffectiveUsername(uri, user));
    }

    [Fact]
    public async Task NetworkMountServicePassesDomainBackslashUserOnWindows()
    {
        string? capturedUri = null;
        string? capturedUser = null;
        var mount = new NetworkMountService(
            () => [],
            (uri, user, _, _) =>
            {
                capturedUri = uri;
                capturedUser = user;
                return Task.FromResult(new[] { @"\\nas.local\Files" });
            },
            _ => Task.FromResult(true));

        var server = new RemoteServerInfo
        {
            ServiceType = RemoteServiceType.Smb,
            Host = "nas.local",
            Port = 445,
            ShareName = "Files",
            Domain = "WORKGROUP",
            Username = "alice",
            Password = "secret",
            DefaultPath = "/Docs"
        };

        var location = await mount.MountAsync(server);
        Assert.Equal(@"\\nas.local\Files\Docs", location);
        Assert.Equal("smb://nas.local:445/Files", capturedUri);
        Assert.Equal(@"WORKGROUP\alice", capturedUser);
    }

    [Fact]
    public async Task CoordinatorTracksAndDisconnectsWindowsDrivelessUncMountCaseInsensitively()
    {
        var root = Path.Combine(Path.GetTempPath(), "win-net-coord-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var remote = new RemoteConnectionService(Path.Combine(root, "servers.json"), new PrivacySecurityFollowupTests.MemoryCredentials());
            var mounted = new List<VolumeInfo>();
            var unmountedPath = (string?)null;
            var mounts = new NetworkMountService(
                () => mounted.ToArray(),
                (_, _, _, _) =>
                {
                    mounted.Add(new VolumeInfo
                    {
                        Path = @"\\NAS.LOCAL\Files",
                        DisplayName = "Files",
                        SourceUrl = WindowsNetworkNative.ConvertWindowsRemoteNameToSourceUrl(@"\\NAS.LOCAL\Files"),
                        IsNetwork = true,
                        IsRemovable = true
                    });
                    return Task.FromResult(new[] { @"\\nas.local\Files" });
                },
                path =>
                {
                    unmountedPath = path;
                    mounted.Clear();
                    return Task.FromResult(true);
                });

            using var coordinator = new ServerConnectionCoordinator(remote, mounts, new StubVolumes(() => mounted));
            var server = new RemoteServerInfo
            {
                ServiceType = RemoteServiceType.Smb,
                Host = "nas.local",
                Port = 445,
                ShareName = "Files",
                Username = "alice"
            };

            var navigated = await coordinator.ConnectAsync(server);
            Assert.Equal(@"\\nas.local\Files", navigated);
            Assert.True(coordinator.IsConnected(server));
            Assert.NotNull(coordinator.GetMountedVolume(server));

            Assert.True(await coordinator.DisconnectAsync(server));
            Assert.Equal(@"\\NAS.LOCAL\Files", unmountedPath);
            Assert.False(coordinator.IsConnected(server));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task WindowsMountRejectsHostOnlySmbAndNonDefaultSmbPort()
    {
        await Assert.ThrowsAsync<IOException>(() => WindowsNetworkNative.MountAsync("smb://127.0.0.1:445/", "", "", CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => WindowsNetworkNative.MountAsync("smb://127.0.0.1:1445/Files", "", "", CancellationToken.None));
    }

    [Fact]
    public void WsdDiscoverySafelyIgnoresAdapterWithoutIPv6Properties()
    {
        Assert.Equal(0, NetworkDiscoveryService.TryGetIPv6InterfaceIndex(new ThrowingIPv6Properties()));
    }

    [Fact]
    public async Task LiveWin32WNetEnumerationAndLocalhostShareQueryExecuteCleanly()
    {
        var mounted = WindowsNetworkNative.GetMountedNetworkVolumes();
        Assert.NotNull(mounted);
        Assert.All(mounted, v =>
        {
            Assert.True(v.IsNetwork);
            Assert.False(string.IsNullOrWhiteSpace(v.Path));
        });

        try
        {
            var shares = await WindowsNetworkNative.ListSharesAsync("127.0.0.1", null, null, null, TestContext.Current.CancellationToken);
            Assert.NotNull(shares);
            Assert.All(shares, s => Assert.False(s.Name.EndsWith('$')));
        }
        catch (IOException)
        {
            // Acceptable if Server (LanmanServer) service is stopped or blocks anonymous share listing.
        }
    }

    private sealed class StubVolumes(Func<IReadOnlyList<VolumeInfo>> getVolumes) : IVolumeMonitorService
    {
        public IReadOnlyList<VolumeInfo> ExternalVolumes => getVolumes();
        public bool IsExternalVolume(string path) => false;
        public Task<bool> EjectVolumeAsync(string path) => Task.FromResult(false);
        public event Action? VolumesChanged { add { } remove { } }
        public void Dispose() { }
    }

    private sealed class ThrowingIPv6Properties : IPInterfaceProperties
    {
        public override bool IsDnsEnabled => false;
        public override string DnsSuffix => "";
        public override bool IsDynamicDnsEnabled => false;
        public override UnicastIPAddressInformationCollection UnicastAddresses => throw new NotImplementedException();
        public override MulticastIPAddressInformationCollection MulticastAddresses => throw new NotImplementedException();
        public override IPAddressInformationCollection AnycastAddresses => throw new NotImplementedException();
        public override IPAddressCollection DnsAddresses => throw new NotImplementedException();
        public override GatewayIPAddressInformationCollection GatewayAddresses => throw new NotImplementedException();
        public override IPAddressCollection DhcpServerAddresses => throw new NotImplementedException();
        public override IPAddressCollection WinsServersAddresses => throw new NotImplementedException();
        public override IPv4InterfaceProperties GetIPv4Properties() => throw new NetworkInformationException();
        public override IPv6InterfaceProperties GetIPv6Properties() => throw new NetworkInformationException();
    }
}
#endif
