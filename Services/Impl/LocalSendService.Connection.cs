using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace MacExplorer.Services.Impl;

public sealed partial class LocalSendService
{
    private const int PeerInfoResponseLimit = 64 * 1024;

    public async Task<LocalSendDevice> ConnectByAddressAsync(string address, int port, CancellationToken cancellationToken)
    {
        if (!IPAddress.TryParse(address.Trim().Trim('[', ']'), out var ip)
            || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)
            || ip.Equals(IPAddress.Broadcast) || ip.IsIPv6Multicast
            || ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && (ip.GetAddressBytes()[0] & 0xf0) == 0xe0)
            throw new ArgumentException(LocalizationText.Get("localsend.invalid_ip"), nameof(address));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), LocalizationText.Get("端口须为 1–65535。"));

        var (identity, lifetime) = await GetOutboundSessionAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string? certificateFingerprint = null;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
        {
            if (certificate == null) return false;
            certificateFingerprint = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
            return true;
        };
        using var bootstrap = new HttpClient(handler);
        var uri = new UriBuilder("https", ip.ToString(), port, "/api/localsend/v2/info").Uri;
        using var response = await bootstrap.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(PeerInfoResponseLimit, timeout.Token);
        var info = await response.Content.ReadFromJsonAsync(LocalSendJsonContext.Default.PeerInfo, timeout.Token);
        if (info == null || string.IsNullOrWhiteSpace(info.Alias) || string.IsNullOrWhiteSpace(info.Fingerprint)
            || string.IsNullOrWhiteSpace(info.Version)
            || info.Fingerprint.Length != 64 || !info.Fingerprint.All(Uri.IsHexDigit)
            || !info.Version.StartsWith("2.", StringComparison.Ordinal))
            throw new InvalidDataException(LocalizationText.Get("localsend.invalid_peer"));
        if (!string.Equals(info.Fingerprint, certificateFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(LocalizationText.Get("localsend.fingerprint_mismatch"));
        if (info.Fingerprint.Equals(identity.Fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(LocalizationText.Get("localsend.self_connection"));

        timeout.Token.ThrowIfCancellationRequested();
        return new LocalSendDevice(info.Alias, info.Fingerprint, ip.ToString(), port, "https");
    }

    private async Task<IResult> RegisterAsync(HttpContext context, CancellationToken receiveLifetime)
    {
        if (!Enabled || receiveLifetime.IsCancellationRequested) return Results.StatusCode(503);
        if (context.Request.ContentLength is > 4096) return Results.BadRequest();
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = 4096;
        try
        {
            var info = await context.Request.ReadFromJsonAsync(LocalSendJsonContext.Default.PeerInfo, context.RequestAborted);
            if (info == null || info.Port is < 1 or > 65535 || info.Protocol is not ("http" or "https")
                || info.Version is null || !info.Version.StartsWith("2.", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(info.Fingerprint) || info.Fingerprint.Length > 128
                || string.IsNullOrWhiteSpace(info.Alias) || info.Alias.Length > 256) return Results.BadRequest();
            return Results.Json(SelfInfo(), LocalSendJsonContext.Default.PeerInfo);
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (BadHttpRequestException) { return Results.BadRequest(); }
    }
}
