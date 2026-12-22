using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MacExplorer.PluginSdk;

namespace MacExplorer.Services.Plugins;

public sealed record PluginMarketCategoryCount(string Key, int Count);

public sealed record PluginMarketItem(
    PluginManifest Manifest,
    string DownloadUrl,
    long Size,
    string Sha256,
    string? PublisherName = null,
    bool IsOfficial = false,
    bool Verified = false,
    string? ReviewStatus = null,
    string? Category = null,
    string? Summary = null,
    string? IconUrl = null,
    long InstallCount = 0,
    long WeeklyInstallCount = 0,
    long LikeCount = 0,
    bool Liked = false,
    bool IsFeatured = false,
    DateTimeOffset? PublishedAt = null,
    DateTimeOffset? UpdatedAt = null,
    string[]? PreviewExtensions = null)
{
    public string EffectivePublisher =>
        IsOfficial ? PluginMarketClient.OfficialCommunityName
        : !string.IsNullOrWhiteSpace(PublisherName) ? PublisherName
        : !string.IsNullOrWhiteSpace(Manifest?.Developer) ? Manifest.Developer
        : "社区开发者";

    public string EffectiveCategory =>
        !string.IsNullOrWhiteSpace(Category) ? Category
        : !string.IsNullOrWhiteSpace(Manifest?.Category) ? Manifest.Category
        : "other";

    public string EffectiveSummary =>
        !string.IsNullOrWhiteSpace(Summary) ? Summary
        : !string.IsNullOrWhiteSpace(Manifest?.Summary) ? Manifest.Summary
        : Manifest?.Description ?? "";
}

public sealed record PluginMarketPage(
    PluginMarketItem[] Items,
    bool HasMore,
    int Total = 0,
    PluginMarketCategoryCount[]? Categories = null);

public sealed record PluginMarketDiscoverResponse(
    string? WeekDate,
    PluginMarketItem? Featured,
    PluginMarketItem[]? TopUsed,
    PluginMarketItem[]? TopLiked,
    PluginMarketCategoryCount[]? Categories,
    int TotalCount = 0);

public sealed record PluginMarketVersionInfo(
    string Version,
    int ApiVersion,
    long Size,
    string Sha256,
    string DownloadUrl,
    string? Changelog = null,
    DateTimeOffset? PublishedAt = null);

public sealed record PluginMarketDetailsResponse(
    PluginManifest Manifest,
    string DownloadUrl,
    long Size,
    string Sha256,
    string? PublisherName = null,
    bool IsOfficial = false,
    bool Verified = false,
    string? ReviewStatus = null,
    string? Category = null,
    string? Summary = null,
    string? IconUrl = null,
    long InstallCount = 0,
    long WeeklyInstallCount = 0,
    long LikeCount = 0,
    bool Liked = false,
    bool IsFeatured = false,
    DateTimeOffset? PublishedAt = null,
    DateTimeOffset? UpdatedAt = null,
    PluginMarketVersionInfo[]? Versions = null,
    string[]? PreviewExtensions = null);

public sealed record PluginMarketLikeRequest(string PluginId, string ClientId);
public sealed record PluginMarketLikeResponse(string PluginId, bool Liked, long LikeCount);
public sealed record PluginMarketTrackInstallRequest(string PluginId, string Version, string ClientId, string Source = "client");
public sealed record PluginMarketTrackInstallResponse(string PluginId, long InstallCount, long WeeklyInstallCount);

/// <summary>
/// Online plugin marketplace client for Website builds (API v3 / wasm32).
/// Enforces HTTPS downloads, exact byte-length check, SHA-256 verification, and manifest identity matching.
/// </summary>
public sealed class PluginMarketClient(HttpClient http, string? baseUrl = null)
{
    public const string DefaultBaseUrl = "https://thankful.top/api/PluginMarket/";
    public const string OpenPlatformUrl = "https://macexplorer.top/developers/";
    public const string OpenPlatformConsoleUrl = "https://macexplorer.top/developers/console";
    public const string OpenPlatformDocsUrl = "https://macexplorer.top/developers/docs";
    public const string OpenPlatformSdkUrl = "https://macexplorer.top/developers/sdk";
    public const string OfficialCommunityName = "MacExplorer社区";

    public string BaseUrl { get; } = baseUrl ?? Environment.GetEnvironmentVariable("MACEXPLORER_MARKET_URL") ?? DefaultBaseUrl;

    internal static SocketsHttpHandler CreateHttpMessageHandler() => new()
    {
        AutomaticDecompression = DecompressionMethods.All
    };

    internal static HttpClient CreateHttpClient() => new(CreateHttpMessageHandler());

    public Task<PluginMarketPage> ListAsync(string keyword, int page, CancellationToken token)
        => ListAsync(keyword, "all", "all", "hot", page, "", token);

    public async Task<PluginMarketPage> ListAsync(
        string keyword,
        string category,
        string source,
        string sort,
        int page,
        string clientId,
        CancellationToken token,
        string? previewExtension = null)
    {
        DistributionChannel.RequireWebsite("外部插件市场");
        var url = BaseUrl.TrimEnd('/') + "/List?architecture=wasm32"
            + "&apiVersion=" + PluginProtocol.ApiVersion
            + "&keyword=" + Uri.EscapeDataString(keyword ?? "")
            + "&category=" + Uri.EscapeDataString(string.IsNullOrWhiteSpace(category) ? "all" : category)
            + "&source=" + Uri.EscapeDataString(string.IsNullOrWhiteSpace(source) ? "all" : source)
            + "&sort=" + Uri.EscapeDataString(string.IsNullOrWhiteSpace(sort) ? "hot" : sort)
            + "&page=" + Math.Max(0, page);
        if (!string.IsNullOrWhiteSpace(previewExtension))
            url += "&previewExtension=" + Uri.EscapeDataString(previewExtension);
        if (!string.IsNullOrWhiteSpace(clientId))
            url += "&clientId=" + Uri.EscapeDataString(clientId);
        RequireHttps(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync(stream, PluginMarketJsonContext.Default.PluginMarketPage, timeout.Token).ConfigureAwait(false)
            ?? throw new InvalidDataException("市场未返回有效目录。");
    }

    public async Task<PluginMarketDiscoverResponse> DiscoverAsync(string clientId, CancellationToken token)
    {
        DistributionChannel.RequireWebsite("外部插件市场");
        var url = BaseUrl.TrimEnd('/') + "/Discover?architecture=wasm32"
            + "&apiVersion=" + PluginProtocol.ApiVersion;
        if (!string.IsNullOrWhiteSpace(clientId))
            url += "&clientId=" + Uri.EscapeDataString(clientId);
        RequireHttps(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync(stream, PluginMarketJsonContext.Default.PluginMarketDiscoverResponse, timeout.Token).ConfigureAwait(false)
            ?? throw new InvalidDataException("市场未返回有效发现页数据。");
    }

    public async Task<PluginMarketDetailsResponse?> GetDetailsAsync(string pluginId, string clientId, CancellationToken token)
    {
        DistributionChannel.RequireWebsite("外部插件市场");
        var url = BaseUrl.TrimEnd('/') + "/Details?id=" + Uri.EscapeDataString(pluginId)
            + "&architecture=wasm32&apiVersion=" + PluginProtocol.ApiVersion;
        if (!string.IsNullOrWhiteSpace(clientId))
            url += "&clientId=" + Uri.EscapeDataString(clientId);
        RequireHttps(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync(stream, PluginMarketJsonContext.Default.PluginMarketDetailsResponse, timeout.Token).ConfigureAwait(false);
    }

    public async Task<PluginMarketLikeResponse> ToggleLikeAsync(string pluginId, string clientId, CancellationToken token)
    {
        DistributionChannel.RequireWebsite("外部插件市场");
        var url = BaseUrl.TrimEnd('/') + "/Like";
        RequireHttps(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var json = JsonSerializer.Serialize(new PluginMarketLikeRequest(pluginId, clientId), PluginMarketJsonContext.Default.PluginMarketLikeRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(url, content, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync(stream, PluginMarketJsonContext.Default.PluginMarketLikeResponse, timeout.Token).ConfigureAwait(false)
            ?? throw new InvalidDataException("点赞响应无效。");
    }

    public async Task TrackInstallBestEffortAsync(string pluginId, string version, string clientId, CancellationToken token = default)
    {
        if (DistributionChannel.IsAppStore || string.IsNullOrWhiteSpace(pluginId)) return;
        try
        {
            var url = BaseUrl.TrimEnd('/') + "/TrackInstall";
            RequireHttps(url);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var json = JsonSerializer.Serialize(
                new PluginMarketTrackInstallRequest(pluginId, version ?? "", clientId ?? "", "client"),
                PluginMarketJsonContext.Default.PluginMarketTrackInstallRequest);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var _ = await http.PostAsync(url, content, timeout.Token).ConfigureAwait(false);
        }
        catch { /* Best-effort telemetry; never block or fail plugin installation. */ }
    }

    internal static void RequireHttps(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && !(uri.IsLoopback && uri.Scheme == "http")))
            throw new InvalidDataException("插件市场必须使用 HTTPS 地址。");
    }

    public Task<InstalledPlugin> InstallAsync(
        PluginMarketItem item,
        PluginManager manager,
        IProgress<double?>? progress,
        CancellationToken token)
        => InstallAsync(item, manager, progress, "", token);

    public async Task<InstalledPlugin> InstallAsync(
        PluginMarketItem item,
        PluginManager manager,
        IProgress<double?>? progress,
        string clientId,
        CancellationToken token)
    {
        DistributionChannel.RequireWebsite("安装外部插件");
        RequireHttps(item.DownloadUrl);
        if (item.Manifest == null || item.Size <= 0 || item.Size > 128L * 1024 * 1024 || item.Sha256 is not { Length: 64 })
            throw new InvalidDataException("插件下载信息无效。");

        var staging = Path.Combine(Path.GetTempPath(), "macexplorer-market-dl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var package = Path.Combine(staging, "package.mexplug");
            using var response = await http.GetAsync(item.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            RequireHttps(response.RequestMessage!.RequestUri!.AbsoluteUri);

            await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var output = new FileStream(package, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                var buffer = new byte[65536];
                long length = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    length += count;
                    if (length > item.Size)
                        throw new InvalidDataException("插件包大小超出声明值。");
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    progress?.Report(length * 100d / item.Size);
                }
                if (length != item.Size)
                    throw new InvalidDataException("插件包下载不完整。");
                output.Position = 0;
                var actualSha = Convert.ToHexString(await SHA256.HashDataAsync(output, token).ConfigureAwait(false));
                if (!actualSha.Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("插件包 SHA-256 校验失败。");
            }

            var inspected = manager.InspectPackage(package);
            if (!string.Equals(inspected.Manifest.Id, item.Manifest.Id, StringComparison.Ordinal) ||
                !string.Equals(inspected.Manifest.Version, item.Manifest.Version, StringComparison.Ordinal))
                throw new InvalidDataException("下载的插件包标识或版本与市场声明不匹配。");

            var installed = await manager.InstallAsync(package, "market", token).ConfigureAwait(false);
            _ = TrackInstallBestEffortAsync(item.Manifest.Id, item.Manifest.Version, clientId);
            return installed;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        }
    }

    public static string FormatCount(long count)
    {
        if (count >= 1_000_000) return $"{count / 1_000_000d:0.#}M";
        if (count >= 10_000) return $"{count / 1_000d:0.#}k";
        if (count >= 1_000) return $"{count / 1_000d:0.#}k";
        return count.ToString();
    }

    public static string CategoryLabel(string? category) => (category ?? "").Trim().ToLowerInvariant() switch
    {
        "all" => "全部",
        "files" => "文件处理",
        "media" => "图片与音视频",
        "document" => "文档与 PDF",
        "dev" => "开发与工具",
        "ai" => "AI 与自动化",
        "network" => "网络与同步",
        _ => "其他"
    };
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = [typeof(PluginManifestJsonConverter)])]
[JsonSerializable(typeof(PluginMarketCategoryCount))]
[JsonSerializable(typeof(PluginMarketItem))]
[JsonSerializable(typeof(PluginMarketPage))]
[JsonSerializable(typeof(PluginMarketDiscoverResponse))]
[JsonSerializable(typeof(PluginMarketVersionInfo))]
[JsonSerializable(typeof(PluginMarketDetailsResponse))]
[JsonSerializable(typeof(PluginMarketLikeRequest))]
[JsonSerializable(typeof(PluginMarketLikeResponse))]
[JsonSerializable(typeof(PluginMarketTrackInstallRequest))]
[JsonSerializable(typeof(PluginMarketTrackInstallResponse))]
internal sealed partial class PluginMarketJsonContext : JsonSerializerContext;
