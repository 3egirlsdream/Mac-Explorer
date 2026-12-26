using MacExplorer.Models;

namespace MacExplorer.Services;

public sealed record SmbAddress(string Host, int Port, string Share, string Path)
{
    public static SmbAddress Parse(string address, int port = 445, string share = "", string path = "/")
    {
        var input = address.Trim();
        if (TryParseUncHost(input, out var uncHost))
            input = "smb://" + uncHost;
        else if (TryParseUncShareRoot(input, out var uncShareHost, out var uncShareName))
        {
            var rest = input[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            input = "smb://" + uncShareHost + "/" + Uri.EscapeDataString(uncShareName)
                    + (rest.Length > 2 ? "/" + string.Join('/', rest.Skip(2).Select(Uri.EscapeDataString)) : "");
        }
        else if (!input.Contains("://", StringComparison.Ordinal))
            input = System.Net.IPAddress.TryParse(input, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? "smb://[" + input + "]" : "smb://" + input;
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != "smb"
            || string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException(Impl.LocalizationText.Get("network.invalid-address"));
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        if (parts.Any(p => p.Contains('/') || p.Contains('\\') || p.Any(char.IsControl)))
            throw new ArgumentException(Impl.LocalizationText.Get("network.invalid-address"));
        if (uri.Port > 0) port = uri.Port;
        if (port < 1 || port > 65535) throw new ArgumentException(Impl.LocalizationText.Get("network.invalid-address"));
        if (parts.Length > 0) share = parts[0];
        if (parts.Length > 1) path = "/" + string.Join('/', parts.Skip(1));
        share = share.Trim();
        if (share.Contains('/') || share.Contains('\\') || share is "." or ".." || share.Any(char.IsControl))
            throw new ArgumentException(Impl.LocalizationText.Get("network.invalid-address"));
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(p => p is "." or ".." || p.Any(char.IsControl)))
            throw new ArgumentException(Impl.LocalizationText.Get("network.invalid-address"));
        return new(uri.IdnHost.Trim('[', ']'), port, share, "/" + string.Join('/', segments));
    }

    public static SmbAddress FromServer(RemoteServerInfo server) => Parse(server.Host, server.Port, server.ShareName, server.DefaultPath);
    public Uri MountUri => new UriBuilder("smb", Host, Port, string.IsNullOrEmpty(Share) ? "/" : "/" + Uri.EscapeDataString(Share)).Uri;
    public string LocationWithin(string mountPath) => System.IO.Path.GetFullPath(System.IO.Path.Combine(mountPath, Path.TrimStart('/')));
    public bool Matches(string? url, bool requireShare = true)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "smb") return false;
        return string.Equals(uri.IdnHost.TrimEnd('.'), Host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            && (uri.Port > 0 ? uri.Port : 445) == Port
            && (!requireShare || string.Equals(Uri.UnescapeDataString(uri.AbsolutePath).Trim('/'), Share, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Matches bare Windows UNC server paths like \\192.168.1.10 or \\NAS-01\ (excluding \\.\ and \\?\ device paths).</summary>
    public static bool TryParseUncHost(string? input, out string host)
    {
        host = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        var trimmed = input.Trim();
        if (!trimmed.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        if (trimmed.Length <= 2 || trimmed[2] is '\\' or '/')
            return false;

        var rest = trimmed[2..].TrimEnd('\\', '/');
        if (rest.Length == 0 || rest.IndexOfAny(['\\', '/']) >= 0)
            return false;

        // Exclude Win32 device / extended-length path namespaces (\\.\, \\?\) and traversal segments.
        if (rest is "." or ".." or "?" || rest.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            return false;

        if (rest.Contains(':') && !rest.EndsWith(".ipv6-literal.net", StringComparison.OrdinalIgnoreCase))
        {
            if (System.Net.IPAddress.TryParse(rest.Trim('[', ']'), out var ipv6)
                && ipv6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                host = ipv6.ToString().Replace(':', '-').Replace('%', 's') + ".ipv6-literal.net";
                return true;
            }
            return false;
        }

        if (rest.IndexOfAny(['*', '"', '<', '>', '|']) >= 0)
            return false;

        host = rest;
        return true;
    }

    public static string NormalizeUncHostPath(string host)
    {
        var clean = host.Trim().TrimStart('\\', '/').TrimEnd('\\', '/');
        if (System.Net.IPAddress.TryParse(clean.Trim('[', ']'), out var ip)
            && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            clean = ip.ToString().Replace(':', '-').Replace('%', 's') + ".ipv6-literal.net";
        }
        return @"\\" + clean;
    }

    /// <summary>Matches UNC paths with at least a share segment (\\host\share or \\host\share\sub).</summary>
    public static bool TryParseUncShareRoot(string? input, out string host, out string share)
    {
        host = string.Empty;
        share = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        var trimmed = input.Trim();
        if (!trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.Length <= 2 || trimmed[2] is '\\' or '/')
            return false;

        var rest = trimmed[2..];
        var parts = rest.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return false;

        var hostPart = parts[0];
        var sharePart = parts[1];
        if (!TryParseUncHost(@"\\" + hostPart, out host))
            return false;
        if (sharePart is "." or ".." || sharePart.Any(char.IsControl) || sharePart.IndexOfAny(['*', '"', '<', '>', '|', ':']) >= 0)
            return false;

        share = sharePart;
        return true;
    }
}
