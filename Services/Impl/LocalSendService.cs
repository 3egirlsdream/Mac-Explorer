using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MacExplorer.Services.Impl;

public sealed partial class LocalSendService : ILocalSendService, IAsyncDisposable
{
    internal const int DefaultPort = 53317;
    private readonly ISettingsService _settings;
    private readonly IBackgroundTaskManager _tasks;
    private readonly ILogger<LocalSendService>? _logger;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _receiveLock = new();
    private CancellationTokenSource? _outboundLifetime;
    private CancellationTokenSource? _receiveLifetime;
    private WebApplication? _host;
    private X509Certificate2? _certificate;
    private string? _fingerprint;
    private IncomingSession? _incoming;
    private int _port;
    private string? _lastError;
    private bool _disposed;
    private volatile bool _disableRequested;
    internal DirectoryAccess? FileAccessOverride { get; set; }
    internal int? ListeningPortOverride { get; set; }
    private DirectoryAccess AccessGrants => FileAccessOverride ?? DirectoryAccess.Current;
    public int ListeningPort => Volatile.Read(ref _port);
    internal string? Fingerprint => _fingerprint;
    public string? LastError => _lastError;

    public LocalSendService(ISettingsService settings, IBackgroundTaskManager tasks, ILogger<LocalSendService>? logger = null)
    {
        _settings = settings;
        _tasks = tasks;
        _logger = logger;
    }

    public bool Enabled => !_disableRequested && _settings.Get(ILocalSendService.EnabledKey, true);
    public string Alias
    {
        get => _settings.Get(ILocalSendService.AliasKey, AppBranding.Name + " · " + Environment.MachineName);
        set => _settings.Set(ILocalSendService.AliasKey, string.IsNullOrWhiteSpace(value) ? AppBranding.Name + " · " + Environment.MachineName : value.Trim());
    }

    public string ReceiveDirectory
    {
        get
        {
            var configured = _settings.Get(ILocalSendService.ReceiveDirectoryKey, "");
            if (RuntimePaths.TestRoot is { } root)
            {
                var downloads = Path.Combine(root, "Downloads");
                return string.IsNullOrEmpty(configured) || !IsWithin(configured, root) ? downloads : configured;
            }
            return string.IsNullOrWhiteSpace(configured) ? (DistributionChannel.IsAppStore
                ? Path.Combine(RuntimePaths.DataDirectory, "Received") : Path.Combine(RuntimePaths.HomeDirectory, "Downloads"))
                : AccessGrants.ResolvePath(configured);
        }
        set
        {
            var path = Path.GetFullPath(value);
            if (RuntimePaths.TestRoot is { } root && !IsWithin(path, root))
                throw new ArgumentException("测试模式下接收目录必须位于隔离目录内。", nameof(value));
            AccessGrants.EnsureAccess(path);
            _settings.Set(ILocalSendService.ReceiveDirectoryKey, path);
        }
    }
    public Func<LocalSendIncomingRequest, CancellationToken, Task<LocalSendReceiveDecision>>? ConfirmReceiveAsync { get; set; }
    public Func<CancellationToken, Task<string?>>? RequestPinAsync { get; set; }

    public async Task StartReceivingAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Enabled) throw new InvalidOperationException(LocalizationText.Get("LocalSend 已关闭。"));
            if (_host != null) return;

            EnsureIdentity();
            _receiveLifetime = new CancellationTokenSource();
            var preferredPort = ListeningPortOverride ?? (CanBindDefaultPort() ? DefaultPort : 0);
            try { _host = await CreateHostAsync(preferredPort, _receiveLifetime.Token, cancellationToken); }
            catch (IOException ex) when (preferredPort == DefaultPort && IsAddressInUse(ex))
            { _host = await CreateHostAsync(0, _receiveLifetime.Token, cancellationToken); }
            var server = _host.Services.GetRequiredService<IServer>();
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
            var port = addresses?.Select(address => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.Port : 0)
                .FirstOrDefault(value => value > 0) ?? 0;
            if (port == 0) throw new IOException(LocalizationText.Get("app.localsend_network_error", AppBranding.Name));
            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _port, port);
            _lastError = null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await StopReceivingCoreAsync();
            throw;
        }
        catch (Exception ex)
        {
            await StopReceivingCoreAsync();
            _lastError = ex is SocketException or UnauthorizedAccessException
                ? LocalizationText.Get("app.localsend_network_error", AppBranding.Name) : ex.Message;
            throw;
        }
        finally { _lifecycle.Release(); }
    }

    private static bool CanBindDefaultPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try { socket.Bind(new IPEndPoint(IPAddress.Any, DefaultPort)); return true; }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse) { return false; }
    }

    private static bool IsAddressInUse(Exception exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
            if (current is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }) return true;
        return false;
    }

    public async Task SetEnabledAsync(bool enabled)
    {
        await _lifecycle.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _disableRequested = !enabled;
            try
            {
                _settings.Set(ILocalSendService.EnabledKey, enabled);
                _lastError = null;
            }
            catch (Exception ex)
            {
                _disableRequested = true;
                _lastError = LocalizationText.Get("localsend.settings_save_failed", ex.Message);
                throw new InvalidOperationException(_lastError, ex);
            }
            finally
            {
                if (_disableRequested)
                {
                    StopOutbound();
                    await StopReceivingCoreAsync();
                }
            }
        }
        finally { _lifecycle.Release(); }
    }

    public async Task StopReceivingAsync()
    {
        await _lifecycle.WaitAsync();
        try { await StopReceivingCoreAsync(); }
        finally { _lifecycle.Release(); }
    }

    private async Task<(PeerInfo Identity, CancellationToken Lifetime)> GetOutboundSessionAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Enabled) throw new InvalidOperationException(LocalizationText.Get("LocalSend 已关闭。"));
            EnsureIdentity();
            _outboundLifetime ??= new CancellationTokenSource();
            return (SelfInfo(), _outboundLifetime.Token);
        }
        finally { _lifecycle.Release(); }
    }

    private void EnsureIdentity()
    {
        _certificate ??= LoadCertificate();
        _fingerprint ??= Convert.ToHexString(SHA256.HashData(_certificate.RawData)).ToLowerInvariant();
    }

    private void StopOutbound()
    {
        _outboundLifetime?.Cancel();
        _outboundLifetime?.Dispose();
        _outboundLifetime = null;
    }

    private async Task StopReceivingCoreAsync()
    {
        Volatile.Write(ref _port, 0);
        _receiveLifetime?.Cancel();
        IncomingSession? incoming;
        lock (_receiveLock)
        {
            incoming = _incoming;
            _incoming = null;
        }
        if (incoming != null) FinishIncoming(incoming, LocalizationText.Get("localsend.receive_stopped"));
        if (_host != null)
        {
            // Bound the drain of idle LAN keep-alive sockets.
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            try { await _host.StopAsync(timeout.Token); }
            catch (Exception ex) { _logger?.LogDebug(ex, "LocalSend listener stop failed"); }
            finally { await _host.DisposeAsync(); _host = null; }
        }
        _receiveLifetime?.Dispose();
        _receiveLifetime = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            StopOutbound();
            await StopReceivingCoreAsync();
            _certificate?.Dispose();
            _certificate = null;
            _fingerprint = null;
        }
        finally { _lifecycle.Release(); }
    }

    private async Task<WebApplication> CreateHostAsync(int port, CancellationToken receiveLifetime, CancellationToken cancellationToken)
    {
        // The embedded server uses code configuration only.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
            options.ListenAnyIP(port, listen => listen.UseHttps(_certificate!)));
        builder.Services.AddRouting();
        var app = builder.Build();
        MapEndpoints(app, receiveLifetime);
        try { await app.StartAsync(cancellationToken); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private void MapEndpoints(IEndpointRouteBuilder app, CancellationToken receiveLifetime)
    {
        const string prefix = "/api/localsend/v2";
        RequestDelegate infoEndpoint = context =>
        {
            if (receiveLifetime.IsCancellationRequested) return Results.StatusCode(503).ExecuteAsync(context);
            var info = SelfInfo();
            var result = string.Equals(context.Request.Query["fingerprint"].ToString(), info.Fingerprint, StringComparison.OrdinalIgnoreCase)
                ? Results.StatusCode(412)
                : Results.Json(info, LocalSendJsonContext.Default.PeerInfo);
            return result.ExecuteAsync(context);
        };
        app.MapGet("/api/localsend/v1/info", infoEndpoint);
        app.MapGet(prefix + "/info", infoEndpoint);
        app.MapPost(prefix + "/register", (RequestDelegate)(async context =>
        {
            var result = await RegisterAsync(context, receiveLifetime);
            await result.ExecuteAsync(context);
        }));
        app.MapPost(prefix + "/prepare-upload", (RequestDelegate)(async context =>
        {
            var result = await PrepareUploadAsync(context, receiveLifetime);
            await result.ExecuteAsync(context);
        }));
        app.MapPost(prefix + "/upload", (RequestDelegate)(async context =>
        {
            var result = await UploadAsync(context, receiveLifetime);
            await result.ExecuteAsync(context);
        }));
        app.MapPost(prefix + "/cancel", (RequestDelegate)(context => CancelIncomingAsync(context).ExecuteAsync(context)));
    }

    private X509Certificate2 LoadCertificate()
    {
        var directory = Path.Combine(RuntimePaths.DataDirectory, "LocalSend");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "identity.pfx");
        var old = Path.Combine(RuntimePaths.LocalApplicationData, "LocalSend", "identity.pfx");
        if (!File.Exists(file) && File.Exists(old))
        {
            // Validate before copying; retain the old identity and never replace a newer one.
            using var previous = X509CertificateLoader.LoadPkcs12FromFile(old, "");
            File.Copy(old, file, overwrite: false);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        if (File.Exists(file)) return X509CertificateLoader.LoadPkcs12FromFile(file, "");
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Mac Explorer LocalSend", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.Write(certificate.Export(X509ContentType.Pkcs12, ""));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return X509CertificateLoader.LoadPkcs12FromFile(file, "");
    }

    private PeerInfo SelfInfo()
    {
        var port = ListeningPort;
        return new(Alias, "2.2", Environment.MachineName, "desktop",
            _fingerprint!, port > 0 ? port : DefaultPort, "https", false, false);
    }

    private static bool IsWithin(string path, string root)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return path == root || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal sealed record PeerInfo(string Alias, string Version, string? DeviceModel, string? DeviceType,
        string Fingerprint, int Port, string Protocol, bool Download, bool Announce);
    internal sealed record FileInfoDto(string Id, string FileName, long Size, string FileType, string? Sha256 = null);
    internal sealed record PrepareRequest(PeerInfo Info, Dictionary<string, FileInfoDto> Files);
    internal sealed record PrepareResponse(string SessionId, Dictionary<string, string> Files);

    private HttpClient CreatePeerClient(LocalSendDevice peer)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        if (peer.Protocol == "https")
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) =>
                cert != null && CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(cert.GetRawCertData()), Convert.FromHexString(peer.Fingerprint));
        }
        // Uploads may remain active for longer than 15 minutes; each request
        // applies its own bounded wait or idle timeout.
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static Uri PeerUri(LocalSendDevice peer, string path)
        => new($"{peer.Protocol}://{(peer.Address.Contains(':') ? "[" + peer.Address + "]" : peer.Address)}:{peer.Port}/api/localsend/v2/{path}");
}
