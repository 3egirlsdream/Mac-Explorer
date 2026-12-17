using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MacExplorer.PluginSdk;

if (args.Length != 2)
{
    Console.Error.WriteLine("用法: mexplug-pack <构建输出目录> <输出.mexplug>");
    return 2;
}
string? temporary = null;
try
{
    var root = Path.GetFullPath(args[0]).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    var target = Path.GetFullPath(args[1]);
    if (!Directory.Exists(root) || !target.EndsWith(".mexplug", StringComparison.OrdinalIgnoreCase) ||
        target.StartsWith(root, StringComparison.Ordinal) || File.Exists(target))
        throw new InvalidDataException("源目录或输出路径无效；输出必须在源目录之外，且不能覆盖已有文件。");
    var files = new List<(string Path, string Relative)>();
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var pending = new Stack<string>(); pending.Push(root);
    long total = 0;
    while (pending.TryPop(out var directory))
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("不允许符号链接。");
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("不允许符号链接。");
            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Contains(':') || relative.Contains('\\') || relative.Split('/').Any(p => p is "" or "." or "..") || !names.Add(relative))
                throw new InvalidDataException("文件路径无效或重名。");
            if (names.Count > 10000) throw new InvalidDataException("文件数量超过 10000。");
            if ((attributes & FileAttributes.Directory) != 0) { pending.Push(path); continue; }
            total += new FileInfo(path).Length;
            if (total > 128L * 1024 * 1024) throw new InvalidDataException("插件内容超过 128 MB。");
            files.Add((path, relative));
        }
    }
    var manifestPath = Path.Combine(root, "plugin.json");
    if (!File.Exists(manifestPath) || new FileInfo(manifestPath).Length > 1024 * 1024) throw new InvalidDataException("缺少 plugin.json 或清单过大。");
    var manifest = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), PluginJsonContext.Default.PluginManifest)
        ?? throw new InvalidDataException("清单为空。");
    bool Identifier(string? value) => value != null && Regex.IsMatch(value, "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$");
    if (!Identifier(manifest.Id) || !Identifier(manifest.Version) || !Version.TryParse(manifest.Version, out _) ||
        string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Length > 100 || manifest.ApiVersion is < 1 or > PluginProtocol.ApiVersion ||
        manifest.TrialDays is < 0 or > 3650 || (!manifest.Paid && manifest.TrialDays != 0) ||
        (manifest.ApiVersion == 1 && (manifest.Paid || manifest.HasUserInterface)))
        throw new InvalidDataException("清单身份或 API 声明无效。");
    if (manifest.Summary is { Length: > 240 })
        throw new InvalidDataException("插件简介不能超过 240 字。");
    if (manifest.Tags is { Length: > 6 } || manifest.Tags.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 24))
        throw new InvalidDataException("插件标签最多 6 项，每项不超过 24 字。");
    if (manifest.Changelog is { Length: > 4000 })
        throw new InvalidDataException("插件更新日志不能超过 4000 字。");
    foreach (var url in new[] { manifest.Homepage, manifest.Repository })
    {
        if (!string.IsNullOrWhiteSpace(url) &&
            (url.Length > 512 || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme != "https"))
            throw new InvalidDataException("homepage / repository 必须为有效 HTTPS 地址。");
    }
    if (!string.IsNullOrWhiteSpace(manifest.IconFile))
    {
        var iconRel = manifest.IconFile.Trim();
        if (iconRel.Length > 128 || iconRel.StartsWith('/') || iconRel.Contains('\\') || iconRel.Contains(':') ||
            iconRel.Split('/').Any(seg => seg is "" or "." or ".."))
            throw new InvalidDataException("插件自定义图标路径无效。");
        var iconExt = Path.GetExtension(iconRel).ToLowerInvariant();
        if (iconExt is not (".png" or ".webp" or ".jpg" or ".jpeg"))
            throw new InvalidDataException("插件自定义图标仅支持 PNG、WebP 或 JPEG 格式。");
        var iconEntry = files.SingleOrDefault(f => f.Relative == iconRel);
        if (iconEntry.Path == null)
            throw new InvalidDataException($"找不到清单声明的图标文件：{iconRel}");
        ValidateIconFile(iconEntry.Path, iconExt);
    }
    bool hasEntryContributions = manifest.Contributions is { } contrib &&
        (contrib.SidebarItems is { Length: > 0 } || contrib.ContextMenus is { Length: > 0 });
    if (manifest.Commands == null || manifest.Commands.Length > 100 ||
        (!hasEntryContributions && manifest.Commands.Length == 0) ||
        manifest.Commands.Any(c => c == null ||
        !Identifier(c.Id) || string.IsNullOrWhiteSpace(c.Title) || c.Match == null || c.Match.Extensions == null || c.Match.FileNames == null ||
        c.Match.MinSelection < 1 || c.Match.MaxSelection < c.Match.MinSelection || c.Match.MaxSelection > 1000 ||
        c.Match.Target is not ("files" or "directories" or "any" or "")) ||
        manifest.Commands.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != manifest.Commands.Length)
        throw new InvalidDataException("命令声明无效。");

    if (manifest.ApiVersion == 3)
    {
        if (!string.Equals(manifest.Runtime, "wasm-wasip1", StringComparison.Ordinal) ||
            !string.Equals(manifest.Architecture, "wasm32", StringComparison.Ordinal))
            throw new InvalidDataException("API v3 插件必须声明 runtime=wasm-wasip1 与 architecture=wasm32。");
        if (manifest.Permissions.Any(p => !PluginPermissions.All.Contains(p)))
            throw new InvalidDataException("清单包含未识别的权限声明。");
        var hasProcessExec = manifest.Permissions.Contains(PluginPermissions.ProcessExec, StringComparer.Ordinal);
        var allowed = manifest.AllowedCommands ?? [];
        if (hasProcessExec && allowed.Length == 0)
            throw new InvalidDataException("声明 process:exec 权限时必须在 allowedCommands 中列出允许调用的命令。");
        if (allowed.Length > 32 || allowed.Any(cmd => string.IsNullOrWhiteSpace(cmd) || !Regex.IsMatch(cmd, "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$")))
            throw new InvalidDataException("allowedCommands 包含非法命令名或数量超限。");
        foreach (var cmd in allowed)
        {
            if (PluginPermissions.ForbiddenExecutables.Contains(cmd))
                throw new InvalidDataException($"安全拦截：allowedCommands 不允许声明通用 Shell 或提权解释器（{cmd}）。");
        }
        if (manifest.Limits is { } limits && (limits.MaxMemoryMb is < 16 or > 512 || limits.MaxDataMb is < 1 or > 2048))
            throw new InvalidDataException("插件资源配额超出允许范围。");
        var entry = files.SingleOrDefault(f => f.Relative == manifest.Entry);
        if (entry.Path == null || !entry.Relative.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Wasm 入口文件不存在或扩展名不是 .wasm。");
        ValidateWasmMagic(entry.Path);
        foreach (var file in files)
        {
            if (IsMachOBinary(file.Path))
                throw new InvalidDataException($"API v3 Wasm 插件不允许包含原生 Mach-O 二进制：{file.Relative}");
        }
    }
    else
    {
        if (manifest.Platform != "osx" || manifest.Architecture is not ("arm64" or "x64"))
            throw new InvalidDataException("清单平台或架构声明无效。");
        var entry = files.SingleOrDefault(f => f.Relative == manifest.Entry);
        if (entry.Path == null || !entry.Relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("入口程序集不存在。");
        using (var stream = File.OpenRead(entry.Path))
        using (var pe = new PEReader(stream))
            if (!pe.HasMetadata || !pe.GetMetadataReader().IsAssembly) throw new InvalidDataException("入口不是 .NET 程序集。");
        if (!File.Exists(Path.ChangeExtension(entry.Path, ".deps.json"))) throw new InvalidDataException("缺少入口依赖清单，请启用 EnableDynamicLoading 后构建。");
    }

    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
    using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
        foreach (var file in files.OrderBy(f => f.Relative, StringComparer.Ordinal))
        {
            var item = archive.CreateEntryFromFile(file.Path, file.Relative, CompressionLevel.Optimal);
            if (!OperatingSystem.IsWindows()) item.ExternalAttributes = (0x8000 | (int)File.GetUnixFileMode(file.Path)) << 16;
        }
    File.Move(temporary, target); temporary = null;
    using var hashStream = File.OpenRead(target);
    var sha256 = Convert.ToHexStringLower(SHA256.HashData(hashStream));
    Console.WriteLine($"{target} (sha256: {sha256})");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally { if (temporary != null && File.Exists(temporary)) File.Delete(temporary); }

static void ValidateWasmMagic(string path)
{
    Span<byte> header = stackalloc byte[8];
    using var stream = File.OpenRead(path);
    if (stream.Read(header) < 8 || header[0] != 0x00 || header[1] != 0x61 || header[2] != 0x73 || header[3] != 0x6D)
        throw new InvalidDataException("入口文件不是有效的 WebAssembly 模块。");
}

static void ValidateIconFile(string path, string ext)
{
    const int maxIconBytes = 50 * 1024;
    var info = new FileInfo(path);
    if (info.Length <= 0 || info.Length >= maxIconBytes)
        throw new InvalidDataException("插件图标文件必须小于 50 KB。");
    Span<byte> header = stackalloc byte[12];
    using var stream = File.OpenRead(path);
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

static bool IsMachOBinary(string path)
{
    Span<byte> header = stackalloc byte[4];
    using var stream = File.OpenRead(path);
    if (stream.Read(header) < 4) return false;
    uint magic = BitConverter.ToUInt32(header);
    return magic is 0xFEEDFACE or 0xCEFAEDFE or 0xFEEDFACF or 0xCFFAEDFE or 0xCAFEBABE or 0xBEBAFECA;
}
