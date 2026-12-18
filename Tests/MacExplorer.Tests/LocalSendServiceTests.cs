using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "LocalSend")]
public sealed class LocalSendServiceTests : IAsyncLifetime
{
    private readonly string? _oldRoot = Environment.GetEnvironmentVariable(RuntimePaths.TestRootVariable);
    private readonly string _root = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "fk-localsend-" + Guid.NewGuid().ToString("N"));
    private readonly MemorySettings _settings = new();
    private readonly BackgroundTaskManager _tasks = new();
    private LocalSendService _service = null!;
    private HttpClient _client = null!;
    private readonly DirectoryAccess _testAccess;
    public LocalSendServiceTests()
    {
        _testAccess = new DirectoryAccess(Path.Combine(_root, "access.json"), true, internalRoots: [_root]);
    }

    public async ValueTask InitializeAsync()
    {
        Environment.SetEnvironmentVariable(RuntimePaths.TestRootVariable, _root);
        RuntimePaths.PrepareTestRoot();
        await StartServiceAsync();
        _client = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            UseProxy = false
        }) { Timeout = TimeSpan.FromSeconds(30) };
    }

    private async Task StartServiceAsync()
    {
        _service = new LocalSendService(_settings, _tasks);
        _service.FileAccessOverride = _testAccess;
        _service.ListeningPortOverride = 0;
        _service.ConfirmReceiveAsync = (request, _) => Task.FromResult(new LocalSendReceiveDecision(true, request.DefaultDirectory));
        await _service.StartReceivingAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _service.DisposeAsync();
        _testAccess.Dispose();
        Environment.SetEnvironmentVariable(RuntimePaths.TestRootVariable, _oldRoot);
        Directory.Delete(_root, recursive: true);
    }

    private string Url(string path) => $"https://127.0.0.1:{_service.ListeningPort}/api/localsend/v2/{path}";
    private object PrepareBody(params (string Id, string Name, long Size, string? Hash)[] files) => new
    {
        info = new { alias = "Test sender", version = "2.2", fingerprint = new string('a', 64), port = 53400, protocol = "https", deviceType = "desktop" },
        files = files.ToDictionary(file => file.Id, file => new
        {
            id = file.Id, fileName = file.Name, size = file.Size,
            fileType = "application/octet-stream", sha256 = file.Hash
        })
    };

    private async Task<(string Session, Dictionary<string, string> Tokens)> PrepareAsync(params (string Id, string Name, long Size, string? Hash)[] files)
    {
        using var response = await _client.PostAsJsonAsync(Url("prepare-upload"), PrepareBody(files));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (json.RootElement.GetProperty("sessionId").GetString()!, json.RootElement.GetProperty("files")
            .EnumerateObject().ToDictionary(item => item.Name, item => item.Value.GetString()!));
    }

    private async Task<HttpStatusCode> UploadAsync(string session, string id, string token, byte[] data)
    {
        using var response = await _client.PostAsync(Url($"upload?sessionId={session}&fileId={id}&token={token}"), new ByteArrayContent(data));
        return response.StatusCode;
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task ListenerAdvertisesItsActualPort()
    {
        Assert.InRange(_service.ListeningPort, 1, 65535);
        using var response = await _client.GetAsync(Url("info"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(_service.ListeningPort, json.RootElement.GetProperty("port").GetInt32());
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task LegacyInfoDiscoverySelectsVersionTwoAndRejectsSelf()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var legacyUrl = $"https://127.0.0.1:{_service.ListeningPort}/api/localsend/v1/info";
        var peerFingerprint = new string('a', 64);
        using var response = await _client.GetAsync($"{legacyUrl}?fingerprint={peerFingerprint}", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var version = json.RootElement.GetProperty("version").GetString();
        Assert.StartsWith("2.", version);
        Assert.Equal(_service.ListeningPort, json.RootElement.GetProperty("port").GetInt32());
        Assert.Equal(_service.Fingerprint, json.RootElement.GetProperty("fingerprint").GetString());

        using var registered = await _client.PostAsJsonAsync(Url("register"), new
        {
            alias = "Official scanner", version = "2.1", fingerprint = peerFingerprint,
            port = 53317, protocol = "https", deviceType = "mobile"
        }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);

        using var self = await _client.GetAsync($"{legacyUrl}?fingerprint={_service.Fingerprint}", cancellationToken);
        Assert.Equal(HttpStatusCode.PreconditionFailed, self.StatusCode);
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task ReceivingStopsWithItsSessionAndDoesNotRestartWhenEnabled()
    {
        var port = _service.ListeningPort;
        await _service.StopReceivingAsync();
        Assert.Equal(0, _service.ListeningPort);
        Assert.True(_service.Enabled);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            _client.GetAsync($"https://127.0.0.1:{port}/api/localsend/v2/info", TestContext.Current.CancellationToken));

        await _service.SetEnabledAsync(false);
        await _service.SetEnabledAsync(true);
        Assert.Equal(0, _service.ListeningPort);
        await _service.StartReceivingAsync();
        using var response = await _client.GetAsync(Url("info"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task RepeatedDisposeCannotRestartListener()
    {
        await _service.DisposeAsync();
        await _service.DisposeAsync();
        Assert.Equal(0, _service.ListeningPort);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => _service.StartReceivingAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => _service.SetEnabledAsync(true));
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task ConcurrentStartKeepsOneListenerAndIdentity()
    {
        var port = _service.ListeningPort;
        var fingerprint = _service.Fingerprint;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _service.StartReceivingAsync()));
        Assert.Equal(port, _service.ListeningPort);
        Assert.Equal(fingerprint, _service.Fingerprint);
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    [Trait("Serial", "true")]
    public async Task OccupiedDefaultPortFallsBackToAnAdvertisedDynamicPort()
    {
        await _service.SetEnabledAsync(false);
        _service.ListeningPortOverride = null;
        var occupant = new TcpListener(IPAddress.Any, 53317);
        try
        {
            try { occupant.Start(); }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                // Another LocalSend client already occupies the default port.
            }
            await _service.SetEnabledAsync(true);
            Assert.Equal(0, _service.ListeningPort);
            await _service.StartReceivingAsync();
            Assert.NotEqual(53317, _service.ListeningPort);
            using var response = await _client.GetAsync(Url("info"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(_service.ListeningPort, json.RootElement.GetProperty("port").GetInt32());
        }
        finally { occupant.Stop(); }
    }

    [Theory(Explicit = true)]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [Trait("Kind", "Integration")]
    public async Task ManualIpConnectionAcceptsOfficialInfoWithoutPortAndProtocolOnlyAfterCertificateMatch(string peerAddress)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=LocalSend test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        await _service.StopReceivingAsync();
        var actualFingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        var returnedFingerprint = new string('A', 64);
        var registerCount = 0;
        var holdInfo = false;
        var infoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Parse(peerAddress), 0, listen => listen.UseHttps(certificate)));
        await using var app = builder.Build();
        app.MapGet("/api/localsend/v2/info", async (HttpContext context) =>
        {
            if (holdInfo)
            {
                infoStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
            }
            return Results.Json(new { alias = "Official style peer", version = "2.1", fingerprint = returnedFingerprint });
        });
        app.MapPost("/api/localsend/v2/register", () =>
        {
            Interlocked.Increment(ref registerCount);
            return new { alias = "Official style peer", version = "2.1", fingerprint = returnedFingerprint };
        });
        await app.StartAsync();
        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        var port = new Uri(address).Port;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _service.ConnectByAddressAsync(peerAddress, port, TestContext.Current.CancellationToken));
        Assert.Equal(0, registerCount);

        returnedFingerprint = actualFingerprint;
        var peer = await _service.ConnectByAddressAsync(peerAddress, port, TestContext.Current.CancellationToken);
        Assert.Equal("Official style peer", peer.Alias);
        Assert.Equal(port, peer.Port);
        Assert.Equal(actualFingerprint, peer.Fingerprint, ignoreCase: true);
        Assert.Equal(0, registerCount);
        Assert.Empty(_tasks.Tasks);
        Assert.Equal(0, _service.ListeningPort);

        holdInfo = true;
        var interrupted = _service.ConnectByAddressAsync(peerAddress, port, TestContext.Current.CancellationToken);
        await infoStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await _service.SetEnabledAsync(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted);
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task SendSingleDirectoryZeroByteAndCollisionOverPinnedHttps()
    {
        var source = Path.Combine(_root, "Documents", "资料");
        Directory.CreateDirectory(Path.Combine(source, "nested"));
        Directory.CreateDirectory(Path.Combine(source, "empty"));
        await File.WriteAllTextAsync(Path.Combine(source, "nested", "中文长名称.txt"), "hello");
        await File.WriteAllBytesAsync(Path.Combine(source, "zero.dat"), []);
        var device = new LocalSendDevice("self", _service.Fingerprint!, "127.0.0.1", _service.ListeningPort, "https");
        await _service.SendAsync(device, [source]);
        var target = Path.Combine(_root, "Downloads", "资料");
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(target, "nested", "中文长名称.txt")));
        Assert.Empty(await File.ReadAllBytesAsync(Path.Combine(target, "zero.dat")));
        Assert.False(Directory.Exists(Path.Combine(target, "empty")));
        await _service.SendAsync(device, [source]);
        Assert.True(File.Exists(Path.Combine(target, "nested", "中文长名称 2.txt")));
        Assert.Contains(_tasks.Tasks, task => task.Label == "发送到 self" && task.State == BackgroundTaskState.Failed
            && task.ErrorMessage!.Contains("跳过"));
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task RejectsTraversalAndWrongTokenThenAcceptsCorrectUpload()
    {
        using (var invalid = await _client.PostAsJsonAsync(Url("prepare-upload"), PrepareBody(("a", "../escape.txt", 3, null))))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var (session, tokens) = await PrepareAsync(("a", "safe/ok.txt", 3, null));
        Assert.Equal(HttpStatusCode.Forbidden, await UploadAsync(session, "a", "wrong", "abc"u8.ToArray()));
        Assert.Equal(HttpStatusCode.OK, await UploadAsync(session, "a", tokens["a"], "abc"u8.ToArray()));
        Assert.Equal("abc", await File.ReadAllTextAsync(Path.Combine(_root, "Downloads", "safe", "ok.txt")));
        Assert.Equal(HttpStatusCode.Conflict, await UploadAsync(session, "a", tokens["a"], "abc"u8.ToArray()));
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task LengthAndHashFailureReleaseTheSessionAndCleanTempFiles()
    {
        var (session, tokens) = await PrepareAsync(("a", "bad.txt", 4, null));
        Assert.Equal((HttpStatusCode)422, await UploadAsync(session, "a", tokens["a"], "abc"u8.ToArray()));
        Assert.False(File.Exists(Path.Combine(_root, "Downloads", "bad.txt")));
        var hash = Convert.ToHexString(SHA256.HashData("other"u8.ToArray())).ToLowerInvariant();
        (session, tokens) = await PrepareAsync(("b", "bad-hash.txt", 3, hash));
        Assert.Equal((HttpStatusCode)422, await UploadAsync(session, "b", tokens["b"], "abc"u8.ToArray()));
        Assert.False(File.Exists(Path.Combine(_root, "Downloads", "bad-hash.txt")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "Downloads"), "*.part", SearchOption.AllDirectories));
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task BusyRejectionAndDisableCancelPendingRequest()
    {
        var waiting = new TaskCompletionSource<LocalSendReceiveDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _service.ConfirmReceiveAsync = (_, token) =>
        {
            entered.TrySetResult();
            return waiting.Task.WaitAsync(token);
        };
        using var firstCancellation = new CancellationTokenSource();
        var first = _client.PostAsJsonAsync(Url("prepare-upload"), PrepareBody(("a", "pending.txt", 1, null)), firstCancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var busy = await _client.PostAsJsonAsync(Url("prepare-upload"), PrepareBody(("b", "busy.txt", 1, null))))
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        await _service.SetEnabledAsync(false);
        try { using var result = await first; Assert.NotEqual(HttpStatusCode.OK, result.StatusCode); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
        Assert.False(File.Exists(Path.Combine(_root, "Downloads", "pending.txt")));
        await _service.SetEnabledAsync(true);
        Assert.Equal(0, _service.ListeningPort);
        await _service.StartReceivingAsync();
        Assert.True(_service.ListeningPort > 0);
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task SenderCanCancelWhileReceiverIsConfirmingWithoutSessionId()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _service.ConfirmReceiveAsync = async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new LocalSendReceiveDecision(false, _service.ReceiveDirectory);
        };
        var prepare = _client.PostAsJsonAsync(Url("prepare-upload"), PrepareBody(("a", "pending.txt", 1, null)));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var wrong = await _client.PostAsync(Url("cancel?sessionId=wrong"), null))
            Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        using (var cancelled = await _client.PostAsync(Url("cancel"), null))
            Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        using (var result = await prepare.WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.NotEqual(HttpStatusCode.OK, result.StatusCode);
        _service.ConfirmReceiveAsync = (request, _) => Task.FromResult(new LocalSendReceiveDecision(true, request.DefaultDirectory));
        var (session, _) = await PrepareAsync(("b", "next.txt", 1, null));
        using (var missingId = await _client.PostAsync(Url("cancel"), null))
            Assert.Equal(HttpStatusCode.Conflict, missingId.StatusCode);
        using (var cancelledSession = await _client.PostAsync(Url("cancel?sessionId=" + session), null))
            Assert.Equal(HttpStatusCode.OK, cancelledSession.StatusCode);
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task ReceivesLargeFileBeyondDefaultKestrelLimit()
    {
        var content = new byte[31 * 1024 * 1024];
        RandomNumberGenerator.Fill(content);
        var (session, tokens) = await PrepareAsync(("a", "large.bin", content.Length, null));
        Assert.Equal(HttpStatusCode.OK, await UploadAsync(session, "a", tokens["a"], content));
        Assert.Equal(content.Length, new FileInfo(Path.Combine(_root, "Downloads", "large.bin")).Length);
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task OversizedMetadataIsRejectedWithoutOrphanTask()
    {
        var size = long.MaxValue / 2;
        using var response = await _client.PostAsJsonAsync(Url("prepare-upload"), PrepareBody(
            ("a", "a", size, null), ("b", "b", size, null), ("c", "c", size, null)));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_tasks.Tasks);
        _ = await PrepareAsync(("d", "good.txt", 1, null));
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task PartialAcceptanceAndRejectedRequest()
    {
        var first = Path.Combine(_root, "Documents", "first.txt");
        var second = Path.Combine(_root, "Documents", "second.txt");
        await File.WriteAllTextAsync(first, "first");
        await File.WriteAllTextAsync(second, "second");
        _service.ConfirmReceiveAsync = (request, _) => Task.FromResult(
            new LocalSendReceiveDecision(true, request.DefaultDirectory, ["0"]));
        var device = new LocalSendDevice("self", _service.Fingerprint!, "127.0.0.1", _service.ListeningPort, "https");
        await _service.SendAsync(device, [first, second]);
        Assert.True(File.Exists(Path.Combine(_root, "Downloads", "first.txt")));
        Assert.False(File.Exists(Path.Combine(_root, "Downloads", "second.txt")));
        Assert.Contains(_tasks.Tasks, task => task.Label == "发送到 self" && task.State == BackgroundTaskState.Failed
            && task.ErrorMessage!.Contains("拒绝 1"));
        _service.ConfirmReceiveAsync = (request, _) => Task.FromResult(new LocalSendReceiveDecision(false, request.DefaultDirectory));
        using var rejected = await _client.PostAsJsonAsync(Url("prepare-upload"), PrepareBody(("x", "reject.txt", 1, null)));
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        Assert.False(File.Exists(Path.Combine(_root, "Downloads", "reject.txt")));
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task ParallelUploadsAndCancellationKeepCompletedFiles()
    {
        var (session, tokens) = await PrepareAsync(("a", "a.txt", 1, null), ("b", "b.txt", 1, null));
        var uploads = await Task.WhenAll(
            UploadAsync(session, "a", tokens["a"], "a"u8.ToArray()),
            UploadAsync(session, "b", tokens["b"], "b"u8.ToArray()));
        Assert.All(uploads, code => Assert.Equal(HttpStatusCode.OK, code));
        Assert.Equal("a", await File.ReadAllTextAsync(Path.Combine(_root, "Downloads", "a.txt")));
        Assert.Equal("b", await File.ReadAllTextAsync(Path.Combine(_root, "Downloads", "b.txt")));

        (session, tokens) = await PrepareAsync(("c", "c.txt", 1, null), ("d", "d.txt", 1, null));
        Assert.Equal(HttpStatusCode.OK, await UploadAsync(session, "c", tokens["c"], "c"u8.ToArray()));
        using var cancelled = await _client.PostAsync(Url("cancel?sessionId=" + session), null);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal("c", await File.ReadAllTextAsync(Path.Combine(_root, "Downloads", "c.txt")));
        Assert.False(File.Exists(Path.Combine(_root, "Downloads", "d.txt")));
        _ = await PrepareAsync(("e", "e.txt", 1, null));
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task CancellingReceiveTaskKeepsCompletedFilesAndShowsTheirCount()
    {
        var (session, tokens) = await PrepareAsync(("a", "kept.txt", 1, null), ("b", "cancelled.txt", 1, null));
        Assert.Equal(HttpStatusCode.OK, await UploadAsync(session, "a", tokens["a"], "a"u8.ToArray()));
        var task = Assert.Single(_tasks.Tasks);
        _tasks.CancelTask(task.Id);
        Assert.Equal(BackgroundTaskState.Cancelled, task.State);
        Assert.Contains("1/2", task.CurrentFile);
        Assert.Equal(HttpStatusCode.Conflict, await UploadAsync(session, "b", tokens["b"], "b"u8.ToArray()));
        Assert.Equal("a", await File.ReadAllTextAsync(Path.Combine(_root, "Downloads", "kept.txt")));
        Assert.False(File.Exists(Path.Combine(_root, "Downloads", "cancelled.txt")));
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task AbortedUploadReleasesSessionAndKeepsCompletedFile()
    {
        var (session, tokens) = await PrepareAsync(("a", "kept.txt", 1, null),
            ("b", "aborted.txt", 1024 * 1024, null));
        Assert.Equal(HttpStatusCode.OK, await UploadAsync(session, "a", tokens["a"], "a"u8.ToArray()));
        using var content = new PausedUploadContent();
        using var request = new HttpRequestMessage(HttpMethod.Post,
            Url($"upload?sessionId={session}&fileId=b&token={tokens["b"]}")) { Content = content };
        using var cancellation = new CancellationTokenSource();
        var upload = _client.SendAsync(request, cancellation.Token);
        await content.Started.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        content.Release();
        try { using var response = await upload; }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException) { }

        var task = Assert.Single(_tasks.Tasks);
        for (var attempt = 0; attempt < 50 && task.State == BackgroundTaskState.Running; attempt++)
            await Task.Delay(100);
        Assert.Equal(BackgroundTaskState.Failed, task.State);
        Assert.Contains("中断", task.ErrorMessage);
        Assert.Contains("1/2", task.ErrorMessage);
        Assert.Equal("a", await File.ReadAllTextAsync(Path.Combine(_root, "Downloads", "kept.txt")));
        Assert.False(File.Exists(Path.Combine(_root, "Downloads", "aborted.txt")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "Downloads"), "*.part", SearchOption.AllDirectories));
        _ = await PrepareAsync(("c", "next.txt", 1, null));
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Manual")]
    public async Task SendsToOfficialLocalSendClient()
    {
        // Manual interop check: start the official app first and accept its receive dialog.
        var address = Environment.GetEnvironmentVariable("FK_LOCALSEND_QA_IP")
            ?? throw new InvalidOperationException("Set FK_LOCALSEND_QA_IP to the official client's IP address.");
        var port = int.TryParse(Environment.GetEnvironmentVariable("FK_LOCALSEND_QA_PORT"), out var value) ? value : 53317;
        await _service.StopReceivingAsync();
        var file = Path.Combine(_root, "Documents", "MacExplorer-to-LocalSend.txt");
        await File.WriteAllTextAsync(file, "Mac Explorer official LocalSend interop", TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var device = await _service.ConnectByAddressAsync(address, port, timeout.Token);
        await _service.SendAsync(device, [file]).WaitAsync(timeout.Token);
        Assert.Contains(_tasks.Tasks, task => task.Label == "发送到 " + device.Alias && task.State == BackgroundTaskState.Completed);
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task SkipsSymlinkAndFifoWithoutOpeningThem()
    {
        var directory = Path.Combine(_root, "Documents", "mixed");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "ordinary.txt"), "ok");
        File.CreateSymbolicLink(Path.Combine(directory, "link.txt"), Path.Combine(directory, "ordinary.txt"));
        using (var process = Process.Start(new ProcessStartInfo("mkfifo")
        {
            ArgumentList = { Path.Combine(directory, "pipe") },
            RedirectStandardError = true
        })!) await process.WaitForExitAsync();
        var device = new LocalSendDevice("self", _service.Fingerprint!, "127.0.0.1", _service.ListeningPort, "https");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _service.SendAsync(device, [directory]).WaitAsync(timeout.Token);
        Assert.True(File.Exists(Path.Combine(_root, "Downloads", "mixed", "ordinary.txt")));
        Assert.False(File.Exists(Path.Combine(_root, "Downloads", "mixed", "link.txt")));
        Assert.False(File.Exists(Path.Combine(_root, "Downloads", "mixed", "pipe")));
    }

    private sealed class MemorySettings : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new();
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.GetValueOrDefault(key);
        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var value)) return defaultValue;
            return typeof(T) == typeof(bool) ? (T)(object)bool.Parse(value) : (T)(object)value;
        }
        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }
        public void Set<T>(string key, T value) => Set(key, value?.ToString() ?? "");
        public Dictionary<string, string> GetAll() => new(_values);
    }

    private sealed class PausedUploadContent : HttpContent
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started => _started.Task;
        public void Release() => _release.TrySetResult();
        protected override bool TryComputeLength(out long length) { length = 1024 * 1024; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            await stream.WriteAsync(new byte[64 * 1024], token);
            await stream.FlushAsync(token);
            _started.TrySetResult();
            await _release.Task.WaitAsync(token);
        }
    }

}
