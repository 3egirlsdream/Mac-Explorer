using System.Text.Json;
using MacExplorer.Platforms.Abstractions;

namespace MacExplorer.Services.Plugins.Capabilities;

/// <summary>
/// Pure, zero-I/O path helper exposed to Wasm plugins (`path.info`, `path.join`, `path.relative`, `path.equals`)
/// and used by the host to precompute cross-platform relative paths before invoking extensions.
/// Keeps WASI sandbox virtual paths (`/work`, `/data`, `/in/...`) strictly POSIX `/` while delegating
/// real host filesystem paths to <see cref="PlatformPath"/> and <see cref="System.IO.Path"/>.
/// </summary>
internal static class PluginPathOperations
{
    public static string CurrentPlatformName()
        => OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "osx"
            : "linux";

    public static bool IsVirtualSandboxPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var norm = path.Replace('\\', '/');
        return norm is "/work" or "/data" ||
               norm.StartsWith("/work/", StringComparison.Ordinal) ||
               norm.StartsWith("/data/", StringComparison.Ordinal) ||
               norm == "/in" ||
               norm.StartsWith("/in/", StringComparison.Ordinal);
    }

    public static string? ComputeRelativeDirectory(string? markerRoot, string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(markerRoot) || string.IsNullOrWhiteSpace(directoryPath))
            return null;
        var res = RelativeCore(markerRoot, directoryPath, OperatingSystem.IsWindows());
        return res.IsWithinRoot ? res.RelativePath : null;
    }

    public static JsonElement DispatchInfo(JsonElement payload)
    {
        var raw = GetRequiredString(payload, "path");
        var info = InfoCore(raw, OperatingSystem.IsWindows());
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("normalized", info.Normalized);
            w.WriteString("fileName", info.FileName);
            w.WriteString("directory", info.Directory);
            w.WriteString("root", info.Root);
            w.WriteBoolean("isRoot", info.IsRoot);
            w.WriteBoolean("isAbsolute", info.IsAbsolute);
            w.WriteString("separator", info.Separator);
            w.WriteBoolean("caseInsensitive", info.CaseInsensitive);
            w.WriteString("platform", info.Platform);
            w.WriteEndObject();
        });
    }

    public static JsonElement DispatchJoin(JsonElement payload)
    {
        var basePath = GetRequiredString(payload, "base");
        var parts = new List<string>();
        if (payload.TryGetProperty("parts", out var partsEl))
        {
            if (partsEl.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("parts 必须为字符串数组。");
            foreach (var item in partsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("parts 数组元素必须为字符串。");
                var s = item.GetString() ?? "";
                if (s.Contains('\0'))
                    throw new InvalidDataException("路径包含非法空字节。");
                parts.Add(s);
            }
        }
        var joined = JoinCore(basePath, parts, OperatingSystem.IsWindows());
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("path", joined);
            w.WriteEndObject();
        });
    }

    public static JsonElement DispatchRelative(JsonElement payload)
    {
        var root = GetRequiredString(payload, "root");
        var path = GetRequiredString(payload, "path");
        var rel = RelativeCore(root, path, OperatingSystem.IsWindows());
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("relativePath", rel.RelativePath);
            w.WriteBoolean("isWithinRoot", rel.IsWithinRoot);
            w.WriteEndObject();
        });
    }

    public static JsonElement DispatchEquals(JsonElement payload)
    {
        var left = GetRequiredString(payload, "left");
        var right = GetRequiredString(payload, "right");
        var equal = EqualsCore(left, right, OperatingSystem.IsWindows());
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("equal", equal);
            w.WriteEndObject();
        });
    }

    internal readonly record struct PathInfoResult(
        string Normalized,
        string FileName,
        string Directory,
        string Root,
        bool IsRoot,
        bool IsAbsolute,
        string Separator,
        bool CaseInsensitive,
        string Platform);

    internal readonly record struct PathRelativeResult(string RelativePath, bool IsWithinRoot);

    internal static PathInfoResult InfoCore(string raw, bool isWindows)
    {
        var platform = isWindows ? "windows" : (OperatingSystem.IsMacOS() ? "osx" : "linux");
        if (IsVirtualSandboxPath(raw))
        {
            var norm = NormalizeVirtualPath(raw);
            var idx = norm.LastIndexOf('/');
            var fileName = idx >= 0 ? norm[(idx + 1)..] : norm;
            var dir = idx > 0 ? norm[..idx] : "/";
            return new PathInfoResult(norm, fileName, dir, "/", norm == "/", true, "/", false, platform);
        }

        if (isWindows && !OperatingSystem.IsWindows())
            return InfoSimulatedWindows(raw, platform);

        var normalized = PlatformPath.Normalize(raw);
        var root = Path.GetPathRoot(normalized) ?? "";
        var isRoot = !string.IsNullOrEmpty(root) && string.Equals(normalized, root, PlatformPath.Comparison);
        var isAbs = Path.IsPathFullyQualified(raw);
        var name = isRoot ? "" : Path.GetFileName(normalized);
        var parent = isRoot ? "" : (Path.GetDirectoryName(normalized) ?? "");
        return new PathInfoResult(
            normalized,
            name,
            parent,
            root,
            isRoot,
            isAbs,
            Path.DirectorySeparatorChar.ToString(),
            OperatingSystem.IsWindows(),
            platform);
    }

    internal static string JoinCore(string basePath, IReadOnlyList<string> parts, bool isWindows)
    {
        if (IsVirtualSandboxPath(basePath))
        {
            var acc = NormalizeVirtualPath(basePath);
            foreach (var part in parts)
            {
                var cleaned = part.Replace('\\', '/').Trim('/');
                if (string.IsNullOrEmpty(cleaned) || cleaned == ".") continue;
                acc = acc == "/" ? "/" + cleaned : acc + "/" + cleaned;
            }
            return NormalizeVirtualPath(acc);
        }

        if (isWindows && !OperatingSystem.IsWindows())
        {
            var acc = NormalizeSimulatedWindows(basePath);
            foreach (var part in parts)
            {
                var cleaned = part.Replace('/', '\\').Trim('\\');
                if (string.IsNullOrEmpty(cleaned) || cleaned == ".") continue;
                acc = acc.EndsWith('\\') ? acc + cleaned : acc + "\\" + cleaned;
            }
            return NormalizeSimulatedWindows(acc);
        }

        var combined = basePath;
        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part) || part == ".") continue;
            combined = Path.Combine(combined, part);
        }
        return PlatformPath.Normalize(combined);
    }

    internal static PathRelativeResult RelativeCore(string root, string path, bool isWindows)
    {
        if (IsVirtualSandboxPath(root) && IsVirtualSandboxPath(path))
        {
            var nr = NormalizeVirtualPath(root);
            var np = NormalizeVirtualPath(path);
            if (string.Equals(np, nr, StringComparison.Ordinal))
                return new PathRelativeResult("", true);
            var prefix = nr == "/" ? "/" : nr + "/";
            if (np.StartsWith(prefix, StringComparison.Ordinal))
                return new PathRelativeResult(np[prefix.Length..], true);
            return new PathRelativeResult(np, false);
        }

        if (isWindows && !OperatingSystem.IsWindows())
        {
            var nr = NormalizeSimulatedWindows(root);
            var np = NormalizeSimulatedWindows(path);
            if (string.Equals(np, nr, StringComparison.OrdinalIgnoreCase))
                return new PathRelativeResult("", true);
            var prefix = nr.EndsWith('\\') ? nr : nr + "\\";
            if (np.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return new PathRelativeResult(np[prefix.Length..].Replace('\\', '/'), true);
            return new PathRelativeResult(np.Replace('\\', '/'), false);
        }

        if (!PlatformPath.IsSameOrChild(path, root))
            return new PathRelativeResult(PlatformPath.Normalize(path).Replace('\\', '/'), false);

        var nrHost = PlatformPath.Normalize(root);
        var npHost = PlatformPath.Normalize(path);
        if (PlatformPath.PathsEqual(npHost, nrHost))
            return new PathRelativeResult("", true);

        var rel = Path.GetRelativePath(nrHost, npHost).Replace('\\', '/');
        if (rel == ".") rel = "";
        return new PathRelativeResult(rel, true);
    }

    internal static bool EqualsCore(string left, string right, bool isWindows)
    {
        if (IsVirtualSandboxPath(left) || IsVirtualSandboxPath(right))
        {
            return string.Equals(NormalizeVirtualPath(left), NormalizeVirtualPath(right), StringComparison.Ordinal);
        }
        if (isWindows && !OperatingSystem.IsWindows())
        {
            return string.Equals(NormalizeSimulatedWindows(left), NormalizeSimulatedWindows(right), StringComparison.OrdinalIgnoreCase);
        }
        return PlatformPath.PathsEqual(PlatformPath.Normalize(left), PlatformPath.Normalize(right));
    }

    private static string NormalizeVirtualPath(string path)
    {
        var norm = path.Trim().Replace('\\', '/');
        if (norm == "/") return "/";
        while (norm.Contains("//", StringComparison.Ordinal))
            norm = norm.Replace("//", "/", StringComparison.Ordinal);
        return norm.TrimEnd('/');
    }

    private static string NormalizeSimulatedWindows(string path)
    {
        var s = path.Trim().Replace('/', '\\');
        if (s.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var body = s[2..];
            while (body.Contains(@"\\", StringComparison.Ordinal))
                body = body.Replace(@"\\", @"\", StringComparison.Ordinal);
            var trimmed = @"\\" + body.TrimEnd('\\');
            return trimmed == @"\\" ? trimmed : trimmed;
        }
        while (s.Contains(@"\\", StringComparison.Ordinal))
            s = s.Replace(@"\\", @"\", StringComparison.Ordinal);
        if (s.Length == 2 && char.IsLetter(s[0]) && s[1] == ':')
            return s + @"\";
        if (s.Length == 3 && char.IsLetter(s[0]) && s[1] == ':' && s[2] == '\\')
            return s;
        return s.TrimEnd('\\');
    }

    private static PathInfoResult InfoSimulatedWindows(string raw, string platform)
    {
        var norm = NormalizeSimulatedWindows(raw);
        string root = "";
        bool isAbs = false;
        if (norm.Length >= 3 && char.IsLetter(norm[0]) && norm[1] == ':' && norm[2] == '\\')
        {
            root = norm[..3];
            isAbs = true;
        }
        else if (norm.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = norm[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                root = $@"\\{parts[0]}\{parts[1]}";
                isAbs = true;
            }
        }
        var isRoot = isAbs && string.Equals(norm, root, StringComparison.OrdinalIgnoreCase);
        var idx = norm.LastIndexOf('\\');
        var fileName = isRoot ? "" : (idx >= 0 ? norm[(idx + 1)..] : norm);
        var parent = "";
        if (!isRoot && idx >= 0)
        {
            parent = idx <= root.Length - 1 && !string.IsNullOrEmpty(root)
                ? root
                : norm[..idx];
            if (parent.Length == 2 && char.IsLetter(parent[0]) && parent[1] == ':')
                parent += @"\";
        }
        return new PathInfoResult(norm, fileName, parent, root, isRoot, isAbs, @"\", true, platform);
    }

    private static string GetRequiredString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
            throw new InvalidDataException($"缺少必需参数：{name}");
        return el.GetString()!;
    }

    private static JsonElement MakeJson(Action<Utf8JsonWriter> write) => PluginConversionCapabilities.MakeJson(write);
}
