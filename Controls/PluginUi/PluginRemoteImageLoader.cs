using System.Net.Http;
using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MacExplorer.Services;
using MacExplorer.Services.Plugins.Capabilities;
using MacExplorer.Services.Preview;
using SkiaSharp;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Permission-gated async remote image loader for A2UI v2 `imageUrl` support.
/// Strictly requires manifest `network` permission, allows only http/https URLs,
/// bounds concurrency (4), timeout (15s), and payload size (10 MiB).
/// </summary>
internal static class PluginRemoteImageLoader
{
    public const long MaxRemoteImageBytes = 10L * 1024 * 1024;
    private static readonly SemaphoreSlim Gate = new(4, 4);
    private static readonly HttpClient SharedHttp = CreateClient();

    public static Func<string, int, CancellationToken, Task<Bitmap?>>? DownloadOverride { get; set; }

    public static bool IsAllowedUrl(string? url)
        => !string.IsNullOrWhiteSpace(url)
           && url.Length <= 2048
           && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
           && uri.Scheme is "http" or "https";

    public static async Task<Bitmap?> LoadAsync(
        string url,
        int maxEdge,
        CancellationToken token)
    {
        if (!IsAllowedUrl(url)) return null;
        if (DownloadOverride != null)
            return await DownloadOverride(url, maxEdge, token).ConfigureAwait(false);

        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await SharedHttp.GetAsync(url.Trim(), HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentLength is > MaxRemoteImageBytes) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[32768];
            int n;
            while ((n = await stream.ReadAsync(buf, timeoutCts.Token).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n > MaxRemoteImageBytes) return null;
                ms.Write(buf, 0, n);
            }
            var bytes = ms.ToArray();
            if (bytes.Length == 0) return null;
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            return await Task.Run(() =>
            {
                if (LooksLikeSvg(url, mediaType, bytes))
                    return DecodeSvgBitmap(bytes, maxEdge);
                return BoundedImageDecoder.Decode(bytes, maxEdge, timeoutCts.Token);
            }, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static bool LooksLikeSvg(string url, string? mediaType, byte[] bytes)
    {
        if (string.Equals(mediaType, "image/svg+xml", StringComparison.OrdinalIgnoreCase))
            return true;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            return true;
        var sampleLen = Math.Min(bytes.Length, 512);
        var head = Encoding.UTF8.GetString(bytes, 0, sampleLen).TrimStart();
        return head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ||
               (head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && head.Contains("<svg", StringComparison.OrdinalIgnoreCase));
    }

    private static Bitmap? DecodeSvgBitmap(byte[] bytes, int maxEdge)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var svg = SafeSvgLoader.Load(ms);
            var picture = svg?.Picture;
            if (picture == null || picture.CullRect.Width <= 0 || picture.CullRect.Height <= 0)
                return null;
            int targetEdge = Math.Clamp(maxEdge <= 0 ? 128 : maxEdge, 16, 1024);
            float scale = Math.Min(targetEdge / picture.CullRect.Width, targetEdge / picture.CullRect.Height);
            int w = Math.Max(1, (int)Math.Round(picture.CullRect.Width * scale));
            int h = Math.Max(1, (int)Math.Round(picture.CullRect.Height * scale));
            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            if (surface == null) return null;
            surface.Canvas.Clear(SKColors.Transparent);
            surface.Canvas.Scale(scale);
            surface.Canvas.Translate(-picture.CullRect.Left, -picture.CullRect.Top);
            surface.Canvas.DrawPicture(picture);
            var wb = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var fb = wb.Lock())
                surface.ReadPixels(info, fb.Address, fb.RowBytes, 0, 0);
            return wb;
        }
        catch
        {
            return null;
        }
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = System.Net.DecompressionMethods.All
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
    }
}
