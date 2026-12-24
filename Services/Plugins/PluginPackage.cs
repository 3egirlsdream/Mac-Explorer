using System.Text.Json;
using System.Text.RegularExpressions;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.PluginSdk;

namespace MacExplorer.Services.Plugins;

internal static class PluginPackage
{
    private static readonly Regex Identifier = new("^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$", RegexOptions.CultureInvariant);

    public static PluginManifest ReadManifest(string directory)
    {
        using var stream = File.OpenRead(Path.Combine(directory, "plugin.json"));
        if (stream.Length > 1024 * 1024) throw new InvalidDataException("插件清单过大。");
        var manifest = JsonSerializer.Deserialize(stream, PluginJsonContext.Default.PluginManifest)
            ?? throw new InvalidDataException("插件清单为空。");
        if (manifest.Id == null || !Identifier.IsMatch(manifest.Id) || string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Length > 100 ||
            !Version.TryParse(manifest.Version, out _) || !Identifier.IsMatch(manifest.Version))
            throw new InvalidDataException("插件标识、名称或版本无效。");
        if (manifest.ApiVersion < 1 || manifest.ApiVersion > PluginProtocol.ApiVersion)
            throw new InvalidDataException("插件 API 版本与当前应用不兼容。");
        if (manifest.TrialDays is < 0 or > 3650 || (!manifest.Paid && manifest.TrialDays != 0) ||
            (manifest.ApiVersion == 1 && (manifest.Paid || manifest.HasUserInterface)))
            throw new InvalidDataException("授权或窗口能力需要 API v2 及以上，试用天数必须在 0–3650 之间。");
        if (manifest.Summary is { Length: > 240 })
            throw new InvalidDataException("插件简介不能超过 240 字。");
        if (manifest.Tags is { Length: > 6 } || (manifest.Tags != null && manifest.Tags.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 24)))
            throw new InvalidDataException("插件标签最多 6 项，每项不超过 24 字。");
        if (manifest.Changelog is { Length: > 4000 })
            throw new InvalidDataException("插件更新日志不能超过 4000 字。");
        ValidateOptionalHttpsUrl(manifest.Homepage, "项目主页必须为有效的 HTTPS 链接。");
        ValidateOptionalHttpsUrl(manifest.Repository, "源码仓库必须为有效的 HTTPS 链接。");
        ValidateOptionalIconFile(directory, manifest.IconFile);
        if (manifest.ApiVersion is 3 or 4)
        {
            if (!string.Equals(manifest.Runtime, "wasm-wasip1", StringComparison.Ordinal))
                throw new InvalidDataException($"API v{manifest.ApiVersion} 插件必须声明 runtime 为 wasm-wasip1。");
            if (!string.Equals(manifest.Architecture, "wasm32", StringComparison.Ordinal))
                throw new InvalidDataException($"API v{manifest.ApiVersion} 插件必须声明 architecture 为 wasm32。");
            if (string.IsNullOrWhiteSpace(manifest.Entry) || !manifest.Entry.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"API v{manifest.ApiVersion} 插件入口必须为 .wasm 文件。");
            if (manifest.Permissions != null && manifest.Permissions.Any(p => !PluginPermissions.All.Contains(p)))
                throw new InvalidDataException("插件清单包含未识别的权限声明。");
            ValidateAllowedCommands(manifest);
            ValidateContributions(manifest);
            if (manifest.Limits is { } limits && (limits.MaxMemoryMb is < 16 or > 512 || limits.MaxDataMb is < 1 or > 2048 || limits.MaxPreviewFileMb is < 1 or > 64))
                throw new InvalidDataException("插件资源配额超出允许范围。");
        }
        bool hasEntryContributions = manifest.Contributions is { } contrib &&
            (contrib.SidebarItems is { Length: > 0 } || contrib.ContextMenus is { Length: > 0 } || contrib.Previews is { Length: > 0 });
        if (manifest.Commands == null || manifest.Commands.Length > 100 ||
            (!hasEntryContributions && manifest.Commands.Length == 0) ||
            manifest.Commands.Any(c => c == null) ||
            manifest.Commands.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != manifest.Commands.Length)
            throw new InvalidDataException("插件命令为空或存在重复标识。");
        foreach (var command in manifest.Commands)
        {
            if (command.Id == null || !Identifier.IsMatch(command.Id) || string.IsNullOrWhiteSpace(command.Title) || command.Match == null ||
                command.Match.MinSelection < 1 || command.Match.MaxSelection < command.Match.MinSelection || command.Match.MaxSelection > 1000 ||
                command.Match.Extensions == null || command.Match.FileNames == null ||
                command.Match.Target is not ("files" or "directories" or "any" or ""))
                throw new InvalidDataException("插件命令声明无效。");
        }
        return manifest;
    }

    private static readonly Regex CommandNameRegex = new("^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$", RegexOptions.CultureInvariant);

    private static void ValidateAllowedCommands(PluginManifest manifest)
    {
        var hasProcessExec = manifest.Permissions?.Contains(PluginPermissions.ProcessExec, StringComparer.Ordinal) == true;
        var allowed = manifest.AllowedCommands ?? [];
        if (hasProcessExec && allowed.Length == 0)
            throw new InvalidDataException("声明 process:exec 权限时必须在 allowedCommands 中明确列出允许调用的命令行工具。");
        if (allowed.Length > 32)
            throw new InvalidDataException("allowedCommands 最多声明 32 项。");
        foreach (var cmd in allowed)
        {
            if (string.IsNullOrWhiteSpace(cmd) || !CommandNameRegex.IsMatch(cmd))
                throw new InvalidDataException($"allowedCommands 包含非法命令名：{cmd}");
            if (PluginPermissions.ForbiddenExecutables.Contains(cmd))
                throw new InvalidDataException($"安全拦截：禁止在 allowedCommands 中声明通用 Shell 或提权解释器（{cmd}）。");
        }
    }

    private static void ValidateContributions(PluginManifest manifest)
    {
        var c = manifest.Contributions;
        if (c == null) return;
        if (c.SidebarItems is { Length: > 8 })
            throw new InvalidDataException("插件最多声明 8 个侧栏入口。");
        if (c.SidebarItems != null)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in c.SidebarItems)
            {
                if (item == null || !Identifier.IsMatch(item.Id) || !ids.Add(item.Id) ||
                    string.IsNullOrWhiteSpace(item.Title) || item.Title.Length > 40 ||
                    string.IsNullOrWhiteSpace(item.SurfaceId) || !Identifier.IsMatch(item.SurfaceId))
                    throw new InvalidDataException("侧栏入口声明无效。");
            }
        }
        if (c.FileDecorations is { } dec)
        {
            if (dec.TtlSeconds is < 1 or > 60)
                throw new InvalidDataException("文件装饰缓存时间必须在 1–60 秒之间。");
            ValidateMarkers(dec.MarkerDirectories);
            ValidateMarkers(dec.MarkerFiles);
            if ((dec.MarkerDirectories?.Length ?? 0) == 0 && (dec.MarkerFiles?.Length ?? 0) == 0)
                throw new InvalidDataException("文件装饰声明必须至少指定一个 markerDirectories 或 markerFiles。");
        }
        if (c.ContextMenus is { Length: > 12 })
            throw new InvalidDataException("插件最多声明 12 个动态右键菜单。");
        if (c.ContextMenus != null)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var menu in c.ContextMenus)
            {
                if (menu == null || !Identifier.IsMatch(menu.Id) || !ids.Add(menu.Id) ||
                    string.IsNullOrWhiteSpace(menu.Title) || menu.Title.Length > 40 ||
                    menu.Scope is not ("selection" or "background" or "both"))
                    throw new InvalidDataException("动态右键菜单声明无效。");
                ValidateMarkers(menu.RequiresMarkers);
            }
        }
        if (c.Previews is { Length: > 8 })
            throw new InvalidDataException("插件最多声明 8 个文件预览提供者。");
        if (c.Previews is { Length: > 0 })
        {
            if (manifest.Permissions?.Contains(PluginPermissions.FilesRead, StringComparer.Ordinal) != true)
                throw new InvalidDataException("声明文件预览提供者时必须包含 files:read 权限。");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var preview in c.Previews)
            {
                if (preview == null || !Identifier.IsMatch(preview.Id) || !ids.Add(preview.Id))
                    throw new InvalidDataException("预览提供者声明无效或存在重复标识。");
                if (preview.Priority is < -100 or > 100)
                    throw new InvalidDataException("预览提供者 priority 必须在 -100 到 100 之间。");
                var previewMode = string.IsNullOrWhiteSpace(preview.Mode) ? "image" : preview.Mode.Trim();
                if (previewMode is not ("image" or "surface" or "both"))
                    throw new InvalidDataException($"预览提供者 mode 无效：{preview.Mode}（支持 image / surface / both）。");
                if (preview.Extensions is not { Length: >= 1 and <= 32 })
                    throw new InvalidDataException("预览提供者 extensions 必须包含 1–32 个单扩展名。");
                foreach (var ext in preview.Extensions)
                {
                    if (!MacExplorer.Services.Preview.PreviewExtensionHelper.IsValidDeclaredExtension(ext))
                        throw new InvalidDataException($"预览扩展名无效：{ext}");
                }
            }
        }
    }

    private static void ValidateMarkers(string[]? markers)
    {
        if (markers == null) return;
        if (markers.Length > 16) throw new InvalidDataException("标记文件/目录数量不能超过 16 项。");
        foreach (var marker in markers)
        {
            if (string.IsNullOrWhiteSpace(marker) || marker.Length > 64 ||
                marker.Contains('/') || marker.Contains('\\') || marker is "." or "..")
                throw new InvalidDataException($"非法的目录/文件探测标记：{marker}");
        }
    }

    private const int MaxIconBytes = 512 * 1024;

    public static string? TryResolveIconPath(string directory, string? iconFile)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(iconFile)) return null;
        try
        {
            var path = ContainedPath(directory, iconFile.Trim());
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length >= MaxIconBytes) return null;
            return path;
        }
        catch { return null; }
    }

    private static void ValidateOptionalIconFile(string directory, string? iconFile)
    {
        if (string.IsNullOrWhiteSpace(iconFile)) return;
        var rel = iconFile.Trim();
        if (rel.Length > 128 || rel.StartsWith('/') || rel.Contains('\\') || rel.Contains(':') ||
            rel.Split('/').Any(seg => seg is "" or "." or ".."))
            throw new InvalidDataException("插件自定义图标路径无效。");
        var ext = Path.GetExtension(rel).ToLowerInvariant();
        if (ext is not (".png" or ".webp" or ".jpg" or ".jpeg"))
            throw new InvalidDataException("插件自定义图标仅支持 PNG、WebP 或 JPEG 格式。");
        var full = ContainedPath(directory, rel);
        var info = new FileInfo(full);
        if (!info.Exists)
            throw new InvalidDataException("插件清单声明的图标文件不存在。");
        if (info.Length <= 0 || info.Length >= MaxIconBytes)
            throw new InvalidDataException("插件图标文件必须小于 512 KB。");
        Span<byte> header = stackalloc byte[12];
        using var stream = File.OpenRead(full);
        var read = stream.Read(header);
        if (ext == ".png")
        {
            if (read < 8 || header[0] != 0x89 || header[1] != 0x50 || header[2] != 0x4E || header[3] != 0x47 ||
                header[4] != 0x0D || header[5] != 0x0A || header[6] != 0x1A || header[7] != 0x0A)
                throw new InvalidDataException("插件图标不是有效的 PNG 图片。");
        }
        else if (ext == ".webp")
        {
            if (read < 12 || header[0] != 0x52 || header[1] != 0x49 || header[2] != 0x46 || header[3] != 0x46 ||
                header[8] != 0x57 || header[9] != 0x45 || header[10] != 0x42 || header[11] != 0x50)
                throw new InvalidDataException("插件图标不是有效的 WebP 图片。");
        }
        else if (read < 3 || header[0] != 0xFF || header[1] != 0xD8 || header[2] != 0xFF)
        {
            throw new InvalidDataException("插件图标不是有效的 JPEG 图片。");
        }
    }

    private static void ValidateOptionalHttpsUrl(string? url, string error)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (url.Length > 512 || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https")
            throw new InvalidDataException(error);
    }

    public static void ValidateWasmBinary(string path)
    {
        Span<byte> header = stackalloc byte[8];
        using var stream = File.OpenRead(path);
        if (stream.Read(header) < 8 || header[0] != 0x00 || header[1] != 0x61 || header[2] != 0x73 || header[3] != 0x6D)
            throw new InvalidDataException("入口文件不是有效的 WebAssembly 模块。");
    }

    public static bool IsMachOBinary(string path)
    {
        Span<byte> header = stackalloc byte[4];
        using var stream = File.OpenRead(path);
        if (stream.Read(header) < 4) return false;
        uint magic = BitConverter.ToUInt32(header);
        return magic is 0xFEEDFACE or 0xCEFAEDFE or 0xFEEDFACF or 0xCFFAEDFE or 0xCAFEBABE or 0xBEBAFECA;
    }

    public static string ContainedPath(string directory, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains('\\'))
            throw new InvalidDataException("插件路径无效。");
        var root = PlatformPath.EnsureTrailingSeparator(PlatformPath.Normalize(directory));
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root, PlatformPath.Comparison)) throw new InvalidDataException("插件路径超出允许目录。");
        return path;
    }
}
