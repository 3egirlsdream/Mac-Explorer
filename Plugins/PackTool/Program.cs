using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MacExplorer.PluginSdk;

const string UsageText =
    "用法:\n" +
    "  mexplug-pack <构建输出目录> <输出.mexplug>  校验并打包插件\n" +
    "  mexplug-pack --check <构建输出目录>        仅校验清单与产物，不生成 .mexplug\n" +
    "  mexplug-pack --version                     显示版本与支持的协议范围\n" +
    "  mexplug-pack --help                        显示帮助信息";

if (args.Length == 1 && args[0] is "--help" or "-h")
{
    Console.WriteLine(UsageText);
    return 0;
}

if (args.Length == 1 && args[0] is "--version" or "-V")
{
    var sdkVer = typeof(PluginProtocol).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?.Split('+')[0] ?? "unknown";
    Console.WriteLine($"mexplug-pack (MacExplorer.PluginSdk {sdkVer}, API v1–v{PluginProtocol.ApiVersion}, Wasm API v{PluginProtocol.MinWasmApiVersion}–v{PluginProtocol.ApiVersion}, A2UI v{PluginProtocol.A2UiVersion})");
    return 0;
}

bool checkOnly = args.Length == 2 && args[0] == "--check";
if (!checkOnly && args.Length != 2)
{
    Console.Error.WriteLine(UsageText);
    return 2;
}

string? temporary = null;
try
{
    var sourceArg = checkOnly ? args[1] : args[0];
    var root = Path.GetFullPath(sourceArg).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    string? target = checkOnly ? null : Path.GetFullPath(args[1]);
    if (!Directory.Exists(root))
        throw new InvalidDataException($"源目录不存在：{root}");
    if (target != null && (!target.EndsWith(".mexplug", StringComparison.OrdinalIgnoreCase) ||
        target.StartsWith(root, StringComparison.Ordinal) || File.Exists(target)))
        throw new InvalidDataException($"输出路径无效（{target}）：必须以 .mexplug 结尾、位于源目录之外，且不能覆盖已有文件。");

    var files = new List<(string Path, string Relative)>();
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var pending = new Stack<string>();
    pending.Push(root);
    long total = 0;
    while (pending.TryPop(out var directory))
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"不允许符号链接目录：{directory}");
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"不允许符号链接：{path}");
            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Contains(':') || relative.Contains('\\') || relative.Split('/').Any(p => p is "" or "." or "..") || !names.Add(relative))
                throw new InvalidDataException($"文件路径无效或重名：{relative}");
            if (names.Count > 10000)
                throw new InvalidDataException($"文件数量超过上限 10000（当前 {names.Count}）。");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                pending.Push(path);
                continue;
            }
            total += new FileInfo(path).Length;
            if (total > 128L * 1024 * 1024)
                throw new InvalidDataException($"插件总大小超过 128 MB 上限（当前 {total / (1024 * 1024)} MB）。");
            files.Add((path, relative));
        }
    }

    var manifestPath = Path.Combine(root, "plugin.json");
    if (!File.Exists(manifestPath))
        throw new InvalidDataException("缺少 plugin.json。");
    if (new FileInfo(manifestPath).Length > 1024 * 1024)
        throw new InvalidDataException("plugin.json 超过 1 MB 上限。");

    var manifest = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), PluginJsonContext.Default.PluginManifest)
        ?? throw new InvalidDataException("plugin.json 解析结果为空。");

    bool Identifier(string? value) => value != null && Regex.IsMatch(value, "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$");

    if (!Identifier(manifest.Id))
        throw new InvalidDataException($"清单字段 id 无效（当前值：{manifest.Id}），须匹配 ^[a-zA-Z0-9][a-zA-Z0-9._-]{{0,127}}$。");
    if (!Identifier(manifest.Version) || !Version.TryParse(manifest.Version, out _))
        throw new InvalidDataException($"清单字段 version 无效（当前值：{manifest.Version}），须为有效语义化版本号（如 1.0.0）。");
    if (string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Length > 100)
        throw new InvalidDataException($"清单字段 name 无效：不能为空且长度不能超过 100 字（当前 {manifest.Name?.Length ?? 0} 字）。");
    if (manifest.ApiVersion is < 1 or > PluginProtocol.ApiVersion)
        throw new InvalidDataException($"清单字段 apiVersion 无效（当前值：{manifest.ApiVersion}），支持范围：1–{PluginProtocol.ApiVersion}（Wasm 插件推荐 {PluginProtocol.MinWasmApiVersion} 或 {PluginProtocol.ApiVersion}）。");
    if (manifest.TrialDays is < 0 or > 3650)
        throw new InvalidDataException($"清单字段 trialDays 超出允许范围（当前值：{manifest.TrialDays}），允许范围：0–3650。");
    if (!manifest.Paid && manifest.TrialDays != 0)
        throw new InvalidDataException($"清单字段 trialDays 无效：paid=false 时 trialDays 必须为 0（当前值：{manifest.TrialDays}）。");
    if (manifest.ApiVersion == 1 && (manifest.Paid || manifest.HasUserInterface))
        throw new InvalidDataException("API v1 插件不支持 paid=true 或 hasUserInterface=true，请升级至 API v3 或 v4。");

    if (manifest.Summary is { Length: > 240 })
        throw new InvalidDataException($"清单字段 summary 不能超过 240 字（当前 {manifest.Summary.Length} 字）。");
    if (manifest.Tags is { Length: > 6 })
        throw new InvalidDataException($"清单字段 tags 最多 6 项（当前 {manifest.Tags.Length} 项）。");
    if (manifest.Tags != null && manifest.Tags.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 24))
        throw new InvalidDataException("清单字段 tags 每项不能为空且不能超过 24 字。");
    if (manifest.Changelog is { Length: > 4000 })
        throw new InvalidDataException($"清单字段 changelog 不能超过 4000 字（当前 {manifest.Changelog.Length} 字）。");
    foreach (var (fieldName, url) in new[] { ("homepage", manifest.Homepage), ("repository", manifest.Repository) })
    {
        if (!string.IsNullOrWhiteSpace(url) &&
            (url.Length > 512 || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme != "https"))
            throw new InvalidDataException($"清单字段 {fieldName} 必须为有效的 https:// 地址且不超过 512 字符（当前值：{url}）。");
    }

    if (!string.IsNullOrWhiteSpace(manifest.IconFile))
    {
        var iconRel = manifest.IconFile.Trim();
        if (iconRel.Length > 128 || iconRel.StartsWith('/') || iconRel.Contains('\\') || iconRel.Contains(':') ||
            iconRel.Split('/').Any(seg => seg is "" or "." or ".."))
            throw new InvalidDataException($"清单字段 iconFile 路径无效（当前值：{iconRel}），须为安全相对路径。");
        var iconExt = Path.GetExtension(iconRel).ToLowerInvariant();
        if (iconExt is not (".png" or ".webp" or ".jpg" or ".jpeg"))
            throw new InvalidDataException($"清单字段 iconFile 仅支持 PNG、WebP 或 JPEG 格式（当前扩展名：{iconExt}）。");
        var iconEntry = files.SingleOrDefault(f => f.Relative == iconRel);
        if (iconEntry.Path == null)
            throw new InvalidDataException($"找不到清单声明的图标文件：{iconRel}");
        ValidateIconFile(iconEntry.Path, iconExt);
    }

    bool hasEntryContributions = manifest.Contributions is { } contrib &&
        (contrib.SidebarItems is { Length: > 0 } || contrib.ContextMenus is { Length: > 0 } || contrib.Previews is { Length: > 0 });
    if (manifest.Commands == null)
        throw new InvalidDataException("清单字段 commands 不能为空（可传 []，但此时必须在 contributions 中声明 sidebarItems、contextMenus 或 previews）。");
    if (manifest.Commands.Length > 100)
        throw new InvalidDataException($"清单字段 commands 数量超过上限 100（当前 {manifest.Commands.Length} 项）。");
    if (!hasEntryContributions && manifest.Commands.Length == 0)
        throw new InvalidDataException("commands 为空时，必须在 contributions 中声明至少一个 sidebarItems、contextMenus 或 previews 扩展点入口。");

    var seenCmdIds = new HashSet<string>(StringComparer.Ordinal);
    for (int i = 0; i < manifest.Commands.Length; i++)
    {
        var c = manifest.Commands[i];
        if (c == null)
            throw new InvalidDataException($"commands[{i}] 不能为空。");
        if (!Identifier(c.Id))
            throw new InvalidDataException($"commands[{i}].id 无效（当前值：{c.Id}）。");
        if (!seenCmdIds.Add(c.Id))
            throw new InvalidDataException($"commands 中存在重复的命令 id：{c.Id}");
        if (string.IsNullOrWhiteSpace(c.Title))
            throw new InvalidDataException($"commands[{i}] ({c.Id}) 的 title 不能为空。");
        if (c.Match == null || c.Match.Extensions == null || c.Match.FileNames == null)
            throw new InvalidDataException($"commands[{i}] ({c.Id}) 的 match / extensions / fileNames 不能为空。");
        if (c.Match.MinSelection < 1 || c.Match.MaxSelection < c.Match.MinSelection || c.Match.MaxSelection > 1000)
            throw new InvalidDataException($"commands[{i}] ({c.Id}) 的选区范围无效（minSelection={c.Match.MinSelection}, maxSelection={c.Match.MaxSelection}），要求 1 <= min <= max <= 1000。");
        if (c.Match.Target is not ("files" or "directories" or "any" or ""))
            throw new InvalidDataException($"commands[{i}] ({c.Id}) 的 match.target 无效（当前值：{c.Match.Target}），支持：files / directories / any。");
    }

    if (manifest.ApiVersion is 3 or 4)
    {
        if (!string.Equals(manifest.Runtime, "wasm-wasip1", StringComparison.Ordinal) ||
            !string.Equals(manifest.Architecture, "wasm32", StringComparison.Ordinal))
            throw new InvalidDataException($"API v{manifest.ApiVersion} 插件必须声明 runtime=\"wasm-wasip1\" 与 architecture=\"wasm32\"（当前 runtime=\"{manifest.Runtime}\", architecture=\"{manifest.Architecture}\"）。");

        var unknownPerms = manifest.Permissions.Where(p => !PluginPermissions.All.Contains(p)).Distinct(StringComparer.Ordinal).ToArray();
        if (unknownPerms.Length > 0)
            throw new InvalidDataException($"清单 permissions 包含未识别的权限声明：{string.Join(", ", unknownPerms)}。合法权限：{string.Join(", ", PluginPermissions.All.OrderBy(x => x, StringComparer.Ordinal))}。");

        var hasProcessExec = manifest.Permissions.Contains(PluginPermissions.ProcessExec, StringComparer.Ordinal);
        var allowed = manifest.AllowedCommands ?? [];
        if (hasProcessExec && allowed.Length == 0)
            throw new InvalidDataException("声明 process:exec 权限时必须在 allowedCommands 中列出允许调用的纯命令名。");
        if (allowed.Length > 32)
            throw new InvalidDataException($"allowedCommands 数量超过上限 32（当前 {allowed.Length} 项）。");
        var badCmd = allowed.FirstOrDefault(cmd => string.IsNullOrWhiteSpace(cmd) || !Regex.IsMatch(cmd, "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$"));
        if (badCmd != null)
            throw new InvalidDataException($"allowedCommands 包含非法命令名（\"{badCmd}\"）：仅允许纯命令名，禁止路径分隔符。");
        foreach (var cmd in allowed)
        {
            if (PluginPermissions.ForbiddenExecutables.Contains(cmd))
                throw new InvalidDataException($"安全拦截：allowedCommands 不允许声明通用 Shell 或提权解释器（{cmd}）。");
        }
        if (manifest.Limits is { } limits)
        {
            if (limits.MaxMemoryMb is < 16 or > 512)
                throw new InvalidDataException($"limits.maxMemoryMb 超出允许范围（当前值：{limits.MaxMemoryMb}），允许范围：16–512。");
            if (limits.MaxDataMb is < 1 or > 2048)
                throw new InvalidDataException($"limits.maxDataMb 超出允许范围（当前值：{limits.MaxDataMb}），允许范围：1–2048。");
            if (limits.MaxPreviewFileMb is < 1 or > 64)
                throw new InvalidDataException($"limits.maxPreviewFileMb 超出允许范围（当前值：{limits.MaxPreviewFileMb}），允许范围：1–64。");
        }
        if (manifest.Contributions?.Previews is { Length: > 0 } previews)
        {
            if (previews.Length > 8)
                throw new InvalidDataException($"contributions.previews 最多声明 8 项（当前 {previews.Length} 项）。");
            if (!manifest.Permissions.Contains(PluginPermissions.FilesRead, StringComparer.Ordinal))
                throw new InvalidDataException("声明 contributions.previews 时必须包含 files:read 权限。");
            var seenPreviewIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in previews)
            {
                if (p == null || !Identifier(p.Id) || !seenPreviewIds.Add(p.Id))
                    throw new InvalidDataException("contributions.previews 项无效或存在重复 id。");
                if (p.Priority is < -100 or > 100)
                    throw new InvalidDataException($"contributions.previews[{p.Id}].priority 必须在 -100–100 之间（当前 {p.Priority}）。");
                var pMode = string.IsNullOrWhiteSpace(p.Mode) ? "image" : p.Mode.Trim();
                if (pMode is not ("image" or "surface" or "both"))
                    throw new InvalidDataException($"contributions.previews[{p.Id}].mode 无效（当前 \"{p.Mode}\"），支持：image / surface / both。");
                if (p.Extensions is not { Length: >= 1 and <= 32 })
                    throw new InvalidDataException($"contributions.previews[{p.Id}].extensions 必须包含 1–32 项单扩展名。");
                foreach (var ext in p.Extensions)
                {
                    if (!IsValidPreviewExtension(ext))
                        throw new InvalidDataException($"contributions.previews[{p.Id}] 包含非法单扩展名：\"{ext}\"（须以 . 开头，仅允许小写 [a-z0-9._+-]，且经 Path.GetExtension 校验）。");
                }
            }
        }
        var entry = files.SingleOrDefault(f => f.Relative == manifest.Entry);
        if (entry.Path == null || !entry.Relative.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Wasm 入口文件不存在或扩展名不是 .wasm（entry=\"{manifest.Entry}\"）。");
        ValidateWasmMagic(entry.Path);
        foreach (var file in files)
        {
            if (IsMachOBinary(file.Path))
                throw new InvalidDataException($"API v{manifest.ApiVersion} Wasm 插件不允许包含原生 Mach-O 二进制：{file.Relative}");
        }
    }
    else
    {
        if (manifest.Platform != "osx" || manifest.Architecture is not ("arm64" or "x64"))
            throw new InvalidDataException($"清单 platform 或 architecture 声明无效（platform=\"{manifest.Platform}\", architecture=\"{manifest.Architecture}\"）。");
        var entry = files.SingleOrDefault(f => f.Relative == manifest.Entry);
        if (entry.Path == null || !entry.Relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"入口程序集不存在或扩展名不是 .dll（entry=\"{manifest.Entry}\"）。");
        using (var stream = File.OpenRead(entry.Path))
        using (var pe = new PEReader(stream))
            if (!pe.HasMetadata || !pe.GetMetadataReader().IsAssembly)
                throw new InvalidDataException($"入口不是有效的 .NET 程序集：{manifest.Entry}");
        if (!File.Exists(Path.ChangeExtension(entry.Path, ".deps.json")))
            throw new InvalidDataException("缺少入口依赖清单（.deps.json），请启用 EnableDynamicLoading 后构建。");
    }

    if (checkOnly)
    {
        Console.WriteLine($"OK: {manifest.Id} v{manifest.Version} (apiVersion={manifest.ApiVersion}, files={files.Count})");
        return 0;
    }

    Directory.CreateDirectory(Path.GetDirectoryName(target!)!);
    temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
    using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
    {
        foreach (var file in files.OrderBy(f => f.Relative, StringComparer.Ordinal))
        {
            var item = archive.CreateEntryFromFile(file.Path, file.Relative, CompressionLevel.Optimal);
            if (!OperatingSystem.IsWindows())
                item.ExternalAttributes = (0x8000 | (int)File.GetUnixFileMode(file.Path)) << 16;
        }
    }
    File.Move(temporary, target!);
    temporary = null;
    using var hashStream = File.OpenRead(target!);
    var sha256 = Convert.ToHexStringLower(SHA256.HashData(hashStream));
    Console.WriteLine($"{target} (sha256: {sha256})");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally
{
    if (temporary != null && File.Exists(temporary))
        File.Delete(temporary);
}

static void ValidateWasmMagic(string path)
{
    Span<byte> header = stackalloc byte[8];
    using var stream = File.OpenRead(path);
    if (stream.Read(header) < 8 || header[0] != 0x00 || header[1] != 0x61 || header[2] != 0x73 || header[3] != 0x6D)
        throw new InvalidDataException($"入口文件不是有效的 WebAssembly 模块（缺少 \\0asm 魔数）：{Path.GetFileName(path)}");
}

static void ValidateIconFile(string path, string ext)
{
    const int maxIconBytes = 50 * 1024;
    var info = new FileInfo(path);
    if (info.Length <= 0 || info.Length >= maxIconBytes)
        throw new InvalidDataException($"插件图标文件必须大于 0 且小于 50 KB（当前 {info.Length} 字节）：{Path.GetFileName(path)}");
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

static bool IsValidPreviewExtension(string? ext)
{
    if (string.IsNullOrWhiteSpace(ext) || ext.Length is < 2 or > 24 || ext[0] != '.')
        return false;
    if (!string.Equals(Path.GetExtension("f" + ext), ext, StringComparison.Ordinal))
        return false;
    for (int i = 1; i < ext.Length; i++)
    {
        var ch = ext[i];
        var ok = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch is '_' or '+' or '-';
        if (!ok) return false;
    }
    return true;
}

static bool IsMachOBinary(string path)
{
    Span<byte> header = stackalloc byte[4];
    using var stream = File.OpenRead(path);
    if (stream.Read(header) < 4) return false;
    uint magic = BitConverter.ToUInt32(header);
    return magic is 0xFEEDFACE or 0xCEFAEDFE or 0xFEEDFACF or 0xCFFAEDFE or 0xCAFEBABE or 0xBEBAFECA;
}
