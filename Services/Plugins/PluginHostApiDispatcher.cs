using System.Buffers;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Plugins.Capabilities;

namespace MacExplorer.Services.Plugins;

internal sealed record VirtualMountInfo(string VirtualPrefix, string RealHostPath, string StagedWasiPath, bool IsDirectory, bool ReadOnly, string? FileName);

/// <summary>
/// Central permission gate and Host Capability dispatcher for Wasm plugins.
/// Enforces declared manifest permissions, strict virtual path containment, and per-plugin storage/secret isolation.
/// </summary>
internal sealed class PluginHostApiDispatcher
{
    private const long MaxHttpMemoryBytes = 20L * 1024 * 1024;
    private const long MaxZipExtractBytes = 512L * 1024 * 1024;
    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private readonly PluginManifest _manifest;
    private readonly HashSet<string> _permissions;
    private readonly string _workDirectory;
    private readonly string _dataDirectory;
    private readonly IReadOnlyList<VirtualMountInfo> _inputMounts;
    private readonly PluginStorageService _storage;
    private readonly PluginConversionCapabilities _conversion;
    private readonly PluginProcessCapability _process;
    private readonly PluginHostUiBridge _uiBridge;
    private readonly Func<CancellationToken, Task<string>>? _clipboardReadOverride;
    private readonly Func<string, CancellationToken, Task>? _clipboardWriteOverride;
    private volatile string[] _transientAuthorizedRoots = [];

    public PluginHostApiDispatcher(
        PluginManifest manifest,
        string workDirectory,
        string dataDirectory,
        IReadOnlyList<VirtualMountInfo> inputMounts,
        PluginStorageService storage,
        Action<System.Diagnostics.ProcessStartInfo>? configureHelper = null,
        Func<CancellationToken, Task<string>>? clipboardReadOverride = null,
        Func<string, CancellationToken, Task>? clipboardWriteOverride = null,
        PluginHostUiBridge? uiBridge = null,
        PluginManagedProcessRegistry? managedProcesses = null)
    {
        _manifest = manifest;
        _permissions = new HashSet<string>(manifest.Permissions ?? [], StringComparer.Ordinal);
        _workDirectory = PlatformPath.Normalize(workDirectory);
        _dataDirectory = PlatformPath.Normalize(dataDirectory);
        _inputMounts = inputMounts;
        _storage = storage;
        _uiBridge = uiBridge ?? new PluginHostUiBridge();
        _conversion = new PluginConversionCapabilities(configureHelper);
        _process = new PluginProcessCapability(
            manifest,
            storage,
            ResolveAuthorizedDirectory,
            _uiBridge.ExecutableResolverOverride,
            managedProcesses);
        _clipboardReadOverride = clipboardReadOverride;
        _clipboardWriteOverride = clipboardWriteOverride;
    }

    public void SetTransientAuthorizedRoots(string[]? roots)
    {
        _transientAuthorizedRoots = roots == null
            ? []
            : roots.Where(r => !string.IsNullOrWhiteSpace(r) && Path.IsPathFullyQualified(r))
                .Select(PlatformPath.Normalize)
                .Distinct(PlatformPath.Comparer)
                .ToArray();
    }

    public async Task<HostCallResponse> HandleAsync(HostCallRequest request, CancellationToken token)
    {
        try
        {
            var result = await DispatchCoreAsync(request.Op, request.Payload, token).ConfigureAwait(false);
            return new HostCallResponse(true, result);
        }
        catch (OperationCanceledException)
        {
            return new HostCallResponse(false, Error: "操作已取消。");
        }
        catch (Exception ex)
        {
            return new HostCallResponse(false, Error: ex.Message);
        }
    }

    private async Task<JsonElement> DispatchCoreAsync(string op, JsonElement payload, CancellationToken token)
    {
        switch (op)
        {
            case "hash.file":
                RequirePermission(PluginPermissions.ToolsHash);
                return await HashFileAsync(payload, token).ConfigureAwait(false);
            case "hash.bytes":
                RequirePermission(PluginPermissions.ToolsHash);
                return HashBytes(payload);

            case "zip.list":
                RequirePermission(PluginPermissions.ToolsZip);
                return ZipList(payload);
            case "zip.extract":
                RequirePermission(PluginPermissions.ToolsZip);
                return ZipExtract(payload, token);
            case "zip.create":
                RequirePermission(PluginPermissions.ToolsZip);
                return ZipCreate(payload, token);

            case "image.info":
            case "image.convert":
                RequirePermission(PluginPermissions.ToolsImage);
                return await _conversion.DispatchAsync(op, payload, ResolveVirtualPath, ToWorkVirtualPath, _workDirectory, token).ConfigureAwait(false);

            case "pdf.fromImages":
            case "pdf.merge":
            case "pdf.toImages":
            case "pdf.toText":
            case "pdf.compress":
                RequirePermission(PluginPermissions.ToolsPdf);
                return await _conversion.DispatchAsync(op, payload, ResolveVirtualPath, ToWorkVirtualPath, _workDirectory, token).ConfigureAwait(false);

            case "document.convert":
                RequirePermission(PluginPermissions.ToolsDocument);
                return await _conversion.DispatchAsync(op, payload, ResolveVirtualPath, ToWorkVirtualPath, _workDirectory, token).ConfigureAwait(false);

            case "media.convert":
                RequirePermission(PluginPermissions.ToolsMedia);
                return await _conversion.DispatchAsync(op, payload, ResolveVirtualPath, ToWorkVirtualPath, _workDirectory, token).ConfigureAwait(false);

            case "exif.read":
                RequirePermission(PluginPermissions.ToolsImage);
                return ReadExif(payload);
            case "image.palette":
                RequirePermission(PluginPermissions.ToolsImage);
                return ExtractImagePalette(payload);

            case "canvas.render":
                RequirePermission(PluginPermissions.ToolsCanvas);
                return await RenderCanvasAsync(payload, token).ConfigureAwait(false);
            case "canvas.measureText":
                RequirePermission(PluginPermissions.ToolsCanvas);
                return MeasureCanvasText(payload);

            case "clipboard.readText":
                RequirePermission(PluginPermissions.Clipboard);
                return await ReadClipboardAsync(token).ConfigureAwait(false);
            case "clipboard.writeText":
                RequirePermission(PluginPermissions.Clipboard);
                return await WriteClipboardAsync(payload, token).ConfigureAwait(false);

            case "http.request":
                RequirePermission(PluginPermissions.Network);
                return await HttpRequestAsync(payload, token).ConfigureAwait(false);
            case "http.download":
                RequirePermission(PluginPermissions.Network);
                return await HttpDownloadAsync(payload, token).ConfigureAwait(false);
            case "http.uploadFile":
                RequirePermission(PluginPermissions.Network);
                return await HttpUploadFileAsync(payload, token).ConfigureAwait(false);

            case "storage.get":
                RequirePermission(PluginPermissions.Storage);
                return StorageGet(payload);
            case "storage.set":
                RequirePermission(PluginPermissions.Storage);
                return StorageSet(payload);
            case "storage.delete":
                RequirePermission(PluginPermissions.Storage);
                return StorageDelete(payload);
            case "storage.listKeys":
                RequirePermission(PluginPermissions.Storage);
                return StorageListKeys(payload);

            case "secrets.get":
                RequirePermission(PluginPermissions.Secrets);
                return SecretGet(payload);
            case "secrets.set":
                RequirePermission(PluginPermissions.Secrets);
                return SecretSet(payload);
            case "secrets.delete":
                RequirePermission(PluginPermissions.Secrets);
                return SecretDelete(payload);

            case "fs.stat":
                RequirePermission(PluginPermissions.FilesRead);
                return FsStat(payload);
            case "fs.list":
                RequirePermission(PluginPermissions.FilesRead);
                return FsList(payload);

            case "path.info":
                return PluginPathOperations.DispatchInfo(payload);
            case "path.join":
                return PluginPathOperations.DispatchJoin(payload);
            case "path.relative":
                return PluginPathOperations.DispatchRelative(payload);
            case "path.equals":
                return PluginPathOperations.DispatchEquals(payload);

            case "process.exec":
                RequirePermission(PluginPermissions.ProcessExec);
                return await _process.ExecuteAsync(payload, token).ConfigureAwait(false);
            case "process.spawn":
                RequirePermission(PluginPermissions.ProcessExec);
                return await _process.SpawnAsync(payload, token).ConfigureAwait(false);
            case "process.stop":
                RequirePermission(PluginPermissions.ProcessExec);
                return await _process.StopAsync(payload, token).ConfigureAwait(false);
            case "process.list":
                RequirePermission(PluginPermissions.ProcessExec);
                return _process.ListJobs(payload);
            case "process.readLogs":
                RequirePermission(PluginPermissions.ProcessExec);
                return _process.ReadLogs(payload);

            case "host.pickDirectory":
                RequirePermission(PluginPermissions.WorkspacePick);
                return await HostPickDirectoryAsync(payload, token).ConfigureAwait(false);
            case "host.listAuthorizedDirectories":
                RequirePermission(PluginPermissions.WorkspacePick);
                return HostListAuthorizedDirectories();
            case "host.revokeAuthorizedDirectory":
                RequirePermission(PluginPermissions.WorkspacePick);
                return HostRevokeAuthorizedDirectory(payload);
            case "host.openFolder":
                RequirePermission(PluginPermissions.HostNavigation);
                return await HostOpenFolderAsync(payload, token).ConfigureAwait(false);
            case "host.openTerminal":
                RequirePermission(PluginPermissions.HostNavigation);
                return await HostOpenTerminalAsync(payload, token).ConfigureAwait(false);
            case "host.capabilities":
                return JsonSerializer.SerializeToElement(PluginUiV2Capabilities.Current, PluginJsonContext.Default.PluginUiV2Capabilities);

            default:
                throw new InvalidOperationException($"不支持的宿主能力调用：{op}");
        }
    }

    public void RequirePermission(string permission)
    {
        if (!_permissions.Contains(permission))
            throw new UnauthorizedAccessException($"插件「{_manifest.Name}」未声明所需权限：{permission}");
    }

    public string ResolveVirtualPath(string virtualPath, bool forWrite)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
            throw new InvalidDataException("虚拟路径不能为空。");

        var normalized = virtualPath.Replace('\\', '/');
        if (!normalized.StartsWith('/'))
        {
            // Allow read-only access to explicitly authorized Windows/host paths (e.g. C:\Users\...).
            if (!forWrite && Path.IsPathFullyQualified(virtualPath) && IsHostPathAuthorized(virtualPath))
                return Path.GetFullPath(virtualPath);
            throw new InvalidDataException($"虚拟路径必须以 / 开头：{virtualPath}");
        }
        if (normalized.Split('/').Any(seg => seg is ".."))
            throw new UnauthorizedAccessException($"路径包含非法越界段：{virtualPath}");

        if (normalized == "/work" || normalized.StartsWith("/work/", StringComparison.Ordinal))
        {
            if (forWrite && !_permissions.Contains(PluginPermissions.FilesWriteOutput) &&
                !_permissions.Contains(PluginPermissions.ToolsImage) &&
                !_permissions.Contains(PluginPermissions.ToolsPdf) &&
                !_permissions.Contains(PluginPermissions.ToolsDocument) &&
                !_permissions.Contains(PluginPermissions.ToolsMedia) &&
                !_permissions.Contains(PluginPermissions.ToolsCanvas) &&
                !_permissions.Contains(PluginPermissions.ToolsZip))
                RequirePermission(PluginPermissions.FilesWriteOutput);
            var rel = normalized.Length > 6 ? normalized[6..] : "";
            return ContainUnder(_workDirectory, rel);
        }

        if (normalized == "/data" || normalized.StartsWith("/data/", StringComparison.Ordinal))
        {
            var rel = normalized.Length > 6 ? normalized[6..] : "";
            Directory.CreateDirectory(_dataDirectory);
            return ContainUnder(_dataDirectory, rel);
        }

        if (normalized.StartsWith("/in/", StringComparison.Ordinal))
        {
            var rest = normalized[4..];
            var slash = rest.IndexOf('/');
            var indexToken = slash >= 0 ? rest[..slash] : rest;
            if (!int.TryParse(indexToken, out var idx) || idx < 0 || idx >= _inputMounts.Count)
                throw new UnauthorizedAccessException($"访问了本次未授权的输入路径：{virtualPath}");
            var mount = _inputMounts[idx];
            if (forWrite)
            {
                RequirePermission(PluginPermissions.FilesModifyInPlace);
                if (mount.ReadOnly)
                    throw new UnauthorizedAccessException($"输入路径为只读挂载：{virtualPath}");
            }
            if (!mount.IsDirectory)
            {
                if (slash < 0) return mount.RealHostPath;
                var child = rest[(slash + 1)..];
                if (string.Equals(child, mount.FileName, StringComparison.Ordinal))
                    return mount.RealHostPath;
                throw new UnauthorizedAccessException($"禁止访问同目录其他文件：{virtualPath}");
            }
            var subRel = slash >= 0 ? rest[(slash + 1)..] : "";
            return ContainUnder(mount.RealHostPath, subRel);
        }

        // Allow read-only access to explicitly authorized host directories (e.g. picked SVN workspaces or transient decoration roots).
        if (!forWrite && Path.IsPathFullyQualified(virtualPath) && IsHostPathAuthorized(virtualPath))
            return Path.GetFullPath(virtualPath);

        throw new UnauthorizedAccessException($"拒绝访问沙盒外路径：{virtualPath}");
    }

    public string? ResolveAuthorizedDirectory(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        if (candidate == "/work" || candidate.StartsWith("/work/", StringComparison.Ordinal) ||
            candidate == "/data" || candidate.StartsWith("/data/", StringComparison.Ordinal) ||
            candidate.StartsWith("/in/", StringComparison.Ordinal))
        {
            var resolved = ResolveVirtualPath(candidate, false);
            return Directory.Exists(resolved) ? resolved : Path.GetDirectoryName(resolved);
        }
        if (Path.IsPathFullyQualified(candidate) && IsHostPathAuthorized(candidate))
            return PlatformPath.Normalize(candidate);
        return null;
    }

    private bool IsHostPathAuthorized(string hostPath)
    {
        var full = PlatformPath.Normalize(hostPath);
        foreach (var mount in _inputMounts)
        {
            if (mount.IsDirectory)
            {
                if (PlatformPath.IsSameOrChild(full, mount.RealHostPath))
                    return true;
            }
            else if (PlatformPath.PathsEqual(full, PlatformPath.Normalize(mount.RealHostPath)))
            {
                return true;
            }
        }
        foreach (var root in _transientAuthorizedRoots)
        {
            if (PlatformPath.IsSameOrChild(full, root))
                return true;
        }
        return _storage.IsPathWithinAuthorizedDirectories(_manifest.Id, full);
    }

    public string ToWorkVirtualPath(string hostPath)
    {
        var full = Path.GetFullPath(hostPath);
        var prefix = PlatformPath.EnsureTrailingSeparator(_workDirectory);
        if (!full.StartsWith(prefix, PlatformPath.Comparison))
            throw new UnauthorizedAccessException("输出路径超出工作目录。");
        return "/work/" + full[prefix.Length..].Replace(Path.DirectorySeparatorChar, '/');
    }

    private static string ContainUnder(string root, string relative)
    {
        var normalizedRoot = PlatformPath.Normalize(root);
        if (string.IsNullOrEmpty(relative)) return normalizedRoot;
        var rootSlash = PlatformPath.EnsureTrailingSeparator(normalizedRoot);
        var combined = Path.GetFullPath(Path.Combine(rootSlash, relative));
        if (!combined.StartsWith(rootSlash, PlatformPath.Comparison) && !PlatformPath.PathsEqual(combined, normalizedRoot))
            throw new UnauthorizedAccessException("路径超出允许的沙盒目录范围。");
        return combined;
    }

    private async Task<JsonElement> HashFileAsync(JsonElement payload, CancellationToken token)
    {
        var algo = (GetString(payload, "algorithm") ?? "sha256").ToLowerInvariant();
        var path = ResolveVirtualPath(RequireString(payload, "path"), false);
        await using var stream = File.OpenRead(path);
        byte[] hash = algo switch
        {
            "md5" => await MD5.HashDataAsync(stream, token).ConfigureAwait(false),
            "sha1" => await SHA1.HashDataAsync(stream, token).ConfigureAwait(false),
            "sha512" => await SHA512.HashDataAsync(stream, token).ConfigureAwait(false),
            _ => await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)
        };
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("algorithm", algo);
            w.WriteString("hex", Convert.ToHexStringLower(hash));
            w.WriteEndObject();
        });
    }

    private static JsonElement HashBytes(JsonElement payload)
    {
        var algo = (GetString(payload, "algorithm") ?? "sha256").ToLowerInvariant();
        byte[] data = payload.TryGetProperty("base64", out var b64) && b64.ValueKind == JsonValueKind.String
            ? Convert.FromBase64String(b64.GetString()!)
            : Encoding.UTF8.GetBytes(GetString(payload, "text") ?? "");
        byte[] hash = algo switch
        {
            "md5" => MD5.HashData(data),
            "sha1" => SHA1.HashData(data),
            "sha512" => SHA512.HashData(data),
            _ => SHA256.HashData(data)
        };
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("algorithm", algo);
            w.WriteString("hex", Convert.ToHexStringLower(hash));
            w.WriteEndObject();
        });
    }

    private JsonElement ZipList(JsonElement payload)
    {
        var archivePath = ResolveVirtualPath(RequireString(payload, "archive"), false);
        using var zip = ZipFile.OpenRead(archivePath);
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("entries");
            w.WriteStartArray();
            foreach (var entry in zip.Entries)
            {
                w.WriteStartObject();
                w.WriteString("name", entry.FullName);
                w.WriteNumber("length", entry.Length);
                w.WriteNumber("compressedLength", entry.CompressedLength);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private JsonElement ZipExtract(JsonElement payload, CancellationToken token)
    {
        var archivePath = ResolveVirtualPath(RequireString(payload, "archive"), false);
        var destVirtual = RequireString(payload, "destination");
        var destDir = ResolveVirtualPath(destVirtual, true);
        Directory.CreateDirectory(destDir);
        var destPrefix = PlatformPath.EnsureTrailingSeparator(PlatformPath.Normalize(destDir));
        long totalExtracted = 0;
        var extracted = new List<string>();

        using var zip = ZipFile.OpenRead(archivePath);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.FullName)) continue;
            var cleaned = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (cleaned.Split('/').Any(seg => seg is ".." or ""))
                if (!entry.FullName.EndsWith('/')) continue;
            var target = Path.GetFullPath(Path.Combine(destPrefix, cleaned));
            if (!target.StartsWith(destPrefix, PlatformPath.Comparison))
                throw new InvalidDataException($"压缩包条目存在路径越界：{entry.FullName}");
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = File.Create(target);
            var buffer = ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    totalExtracted += read;
                    if (totalExtracted > MaxZipExtractBytes)
                        throw new InvalidDataException("解压总大小超出安全上限。");
                    output.Write(buffer, 0, read);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            extracted.Add(cleaned);
        }

        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("count", extracted.Count);
            w.WritePropertyName("files");
            w.WriteStartArray();
            foreach (var f in extracted) w.WriteStringValue(f);
            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private JsonElement ZipCreate(JsonElement payload, CancellationToken token)
    {
        if (!payload.TryGetProperty("sources", out var sourcesEl) || sourcesEl.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("缺少 sources 列表。");
        var outPath = ResolveVirtualPath(RequireString(payload, "output"), true);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        if (File.Exists(outPath)) File.Delete(outPath);

        int count = 0;
        using (var zip = ZipFile.Open(outPath, ZipArchiveMode.Create))
        {
            foreach (var item in sourcesEl.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.String) continue;
                var src = ResolveVirtualPath(item.GetString()!, false);
                if (File.Exists(src))
                {
                    zip.CreateEntryFromFile(src, Path.GetFileName(src), CompressionLevel.Optimal);
                    count++;
                }
                else if (Directory.Exists(src))
                {
                    var rootName = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar));
                    foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
                    {
                        token.ThrowIfCancellationRequested();
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                        var rel = Path.GetRelativePath(src, file).Replace(Path.DirectorySeparatorChar, '/');
                        zip.CreateEntryFromFile(file, $"{rootName}/{rel}", CompressionLevel.Optimal);
                        count++;
                    }
                }
            }
        }
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("entries", count);
            w.WriteNumber("bytes", new FileInfo(outPath).Length);
            w.WriteEndObject();
        });
    }

    private JsonElement ReadExif(JsonElement payload)
    {
        var path = ResolveVirtualPath(RequireString(payload, "path"), false);
        var info = PluginExifReader.Read(path);
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("width", info.Width);
            w.WriteNumber("height", info.Height);
            w.WriteNumber("orientation", info.Orientation);
            WriteNullable(w, "make", info.Make);
            WriteNullable(w, "model", info.Model);
            WriteNullable(w, "lensMake", info.LensMake);
            WriteNullable(w, "lensModel", info.LensModel);
            WriteNullable(w, "focalLength", info.FocalLength);
            WriteNullable(w, "focalLength35mm", info.FocalLength35mm);
            WriteNullable(w, "fNumber", info.FNumber);
            WriteNullable(w, "exposureTime", info.ExposureTime);
            WriteNullable(w, "shutterSpeedValue", info.ShutterSpeedValue);
            WriteNullable(w, "exposureBiasValue", info.ExposureBiasValue);
            WriteNullable(w, "iso", info.Iso);
            WriteNullable(w, "dateTimeOriginal", info.DateTimeOriginal);
            WriteNullable(w, "dateTime", info.DateTime);
            WriteNullable(w, "software", info.Software);
            WriteNullable(w, "artist", info.Artist);
            WriteNullable(w, "copyright", info.Copyright);
            WriteNullable(w, "imageDescription", info.ImageDescription);
            w.WriteEndObject();
        });
    }

    private JsonElement ExtractImagePalette(JsonElement payload)
    {
        var path = ResolveVirtualPath(RequireString(payload, "path"), false);
        int count = payload.TryGetProperty("count", out var cEl) && cEl.ValueKind == JsonValueKind.Number && cEl.TryGetInt32(out var c)
            ? c
            : 5;
        var colors = PluginCanvasRenderer.ExtractPalette(path, count);
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("colors");
            foreach (var col in colors) w.WriteStringValue(col);
            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private async Task<JsonElement> RenderCanvasAsync(JsonElement payload, CancellationToken token)
    {
        var (wpx, hpx, bytes) = await PluginCanvasRenderer.RenderAsync(payload, ResolveVirtualPath, token).ConfigureAwait(false);
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("width", wpx);
            w.WriteNumber("height", hpx);
            w.WriteNumber("bytes", bytes);
            w.WriteEndObject();
        });
    }

    private JsonElement MeasureCanvasText(JsonElement payload)
    {
        var (tw, th) = PluginCanvasRenderer.MeasureText(payload, ResolveVirtualPath);
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("width", tw);
            w.WriteNumber("height", th);
            w.WriteEndObject();
        });
    }

    private async Task<JsonElement> ReadClipboardAsync(CancellationToken token)
    {
        string text;
        if (_clipboardReadOverride != null)
        {
            text = await _clipboardReadOverride(token).ConfigureAwait(false);
        }
        else
        {
            text = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var top = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
                var cb = top?.Clipboard;
                if (cb == null) return "";
                return await cb.TryGetTextAsync() ?? "";
            }).ConfigureAwait(false);
        }
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("text", text);
            w.WriteEndObject();
        });
    }

    private async Task<JsonElement> WriteClipboardAsync(JsonElement payload, CancellationToken token)
    {
        var text = GetString(payload, "text") ?? "";
        if (_clipboardWriteOverride != null)
        {
            await _clipboardWriteOverride(text, token).ConfigureAwait(false);
        }
        else
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var top = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
                var cb = top?.Clipboard;
                if (cb != null) await cb.SetTextAsync(text);
            }).ConfigureAwait(false);
        }
        return MakeJson(w => { w.WriteStartObject(); w.WriteBoolean("ok", true); w.WriteEndObject(); });
    }

    private async Task<JsonElement> HttpRequestAsync(JsonElement payload, CancellationToken token)
    {
        var url = RequireString(payload, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidDataException("仅支持 HTTP/HTTPS URL。");
        var methodStr = (GetString(payload, "method") ?? "GET").ToUpperInvariant();
        var timeoutSec = Math.Clamp(GetInt(payload, "timeoutSeconds", 30), 1, 180);

        using var req = new HttpRequestMessage(new HttpMethod(methodStr), uri);
        ApplyHeaders(req, payload);
        if (payload.TryGetProperty("body", out var bodyEl))
        {
            var contentType = GetString(payload, "contentType") ?? "application/json";
            if (bodyEl.ValueKind == JsonValueKind.String)
                req.Content = new StringContent(bodyEl.GetString()!, Encoding.UTF8, contentType);
            else if (bodyEl.ValueKind != JsonValueKind.Null && bodyEl.ValueKind != JsonValueKind.Undefined)
                req.Content = new StringContent(bodyEl.GetRawText(), Encoding.UTF8, "application/json");
        }
        else if (payload.TryGetProperty("bodyBase64", out var b64El) && b64El.ValueKind == JsonValueKind.String)
        {
            req.Content = new ByteArrayContent(Convert.FromBase64String(b64El.GetString()!));
            if (GetString(payload, "contentType") is { Length: > 0 } ct)
                req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(ct);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n > MaxHttpMemoryBytes)
                    throw new InvalidDataException("HTTP 响应体超过 20 MB，请使用 http.download 落盘下载。");
                ms.Write(buf, 0, n);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }

        var rawBytes = ms.ToArray();
        bool asBase64 = payload.TryGetProperty("responseBase64", out var rb) && rb.ValueKind == JsonValueKind.True;
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("status", (int)resp.StatusCode);
            w.WriteBoolean("ok", resp.IsSuccessStatusCode);
            w.WritePropertyName("headers");
            w.WriteStartObject();
            foreach (var h in resp.Headers) w.WriteString(h.Key, string.Join(", ", h.Value));
            foreach (var h in resp.Content.Headers) w.WriteString(h.Key, string.Join(", ", h.Value));
            w.WriteEndObject();
            if (asBase64) w.WriteString("bodyBase64", Convert.ToBase64String(rawBytes));
            else w.WriteString("body", Encoding.UTF8.GetString(rawBytes));
            w.WriteEndObject();
        });
    }

    private async Task<JsonElement> HttpDownloadAsync(JsonElement payload, CancellationToken token)
    {
        var url = RequireString(payload, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidDataException("仅支持 HTTP/HTTPS URL。");
        var outPath = ResolveVirtualPath(RequireString(payload, "output"), true);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        var timeoutSec = Math.Clamp(GetInt(payload, "timeoutSeconds", 60), 1, 300);

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        ApplyHeaders(req, payload);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var input = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        await using var output = File.Create(outPath);
        await input.CopyToAsync(output, cts.Token).ConfigureAwait(false);
        long length = output.Length;

        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("status", (int)resp.StatusCode);
            w.WriteNumber("bytes", length);
            w.WriteEndObject();
        });
    }

    private async Task<JsonElement> HttpUploadFileAsync(JsonElement payload, CancellationToken token)
    {
        var url = RequireString(payload, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidDataException("仅支持 HTTP/HTTPS URL。");
        var filePath = ResolveVirtualPath(RequireString(payload, "path"), false);
        var fieldName = GetString(payload, "fieldName") ?? "file";
        var methodStr = (GetString(payload, "method") ?? "POST").ToUpperInvariant();
        var timeoutSec = Math.Clamp(GetInt(payload, "timeoutSeconds", 60), 1, 300);

        using var form = new MultipartFormDataContent();
        if (payload.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in fields.EnumerateObject())
                form.Add(new StringContent(prop.Value.ToString()), prop.Name);
        }
        await using var fileStream = File.OpenRead(filePath);
        form.Add(new StreamContent(fileStream), fieldName, Path.GetFileName(filePath));

        using var req = new HttpRequestMessage(new HttpMethod(methodStr), uri) { Content = form };
        ApplyHeaders(req, payload);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        using var resp = await SharedHttp.SendAsync(req, cts.Token).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("status", (int)resp.StatusCode);
            w.WriteBoolean("ok", resp.IsSuccessStatusCode);
            w.WriteString("body", body);
            w.WriteEndObject();
        });
    }

    private static void ApplyHeaders(HttpRequestMessage req, JsonElement payload)
    {
        if (!payload.TryGetProperty("headers", out var h) || h.ValueKind != JsonValueKind.Object) return;
        foreach (var prop in h.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
                req.Headers.TryAddWithoutValidation(prop.Name, prop.Value.GetString());
        }
    }

    private JsonElement StorageGet(JsonElement payload)
    {
        var value = _storage.GetKv(_manifest.Id, RequireString(payload, "key"));
        return MakeJson(w => { w.WriteStartObject(); WriteNullable(w, "value", value); w.WriteEndObject(); });
    }

    private JsonElement StorageSet(JsonElement payload)
    {
        _storage.SetKv(_manifest.Id, RequireString(payload, "key"), GetString(payload, "value") ?? "");
        return MakeJson(w => { w.WriteStartObject(); w.WriteBoolean("ok", true); w.WriteEndObject(); });
    }

    private JsonElement StorageDelete(JsonElement payload)
    {
        _storage.DeleteKv(_manifest.Id, RequireString(payload, "key"));
        return MakeJson(w => { w.WriteStartObject(); w.WriteBoolean("ok", true); w.WriteEndObject(); });
    }

    private JsonElement StorageListKeys(JsonElement payload)
    {
        var keys = _storage.ListKvKeys(_manifest.Id, GetString(payload, "prefix"));
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("keys");
            w.WriteStartArray();
            foreach (var k in keys) w.WriteStringValue(k);
            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private JsonElement SecretGet(JsonElement payload)
    {
        var value = _storage.GetSecret(_manifest.Id, RequireString(payload, "key"));
        return MakeJson(w => { w.WriteStartObject(); WriteNullable(w, "value", value); w.WriteEndObject(); });
    }

    private JsonElement SecretSet(JsonElement payload)
    {
        _storage.SetSecret(_manifest.Id, RequireString(payload, "key"), GetString(payload, "value") ?? "");
        return MakeJson(w => { w.WriteStartObject(); w.WriteBoolean("ok", true); w.WriteEndObject(); });
    }

    private JsonElement SecretDelete(JsonElement payload)
    {
        _storage.DeleteSecret(_manifest.Id, RequireString(payload, "key"));
        return MakeJson(w => { w.WriteStartObject(); w.WriteBoolean("ok", true); w.WriteEndObject(); });
    }

    private JsonElement FsStat(JsonElement payload)
    {
        var path = ResolveVirtualPath(RequireString(payload, "path"), false);
        bool exists = File.Exists(path) || Directory.Exists(path);
        bool isDir = Directory.Exists(path);
        long size = exists && !isDir ? new FileInfo(path).Length : 0;
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("exists", exists);
            w.WriteBoolean("isDirectory", isDir);
            w.WriteNumber("size", size);
            w.WriteEndObject();
        });
    }

    private JsonElement FsList(JsonElement payload)
    {
        var path = ResolveVirtualPath(RequireString(payload, "path"), false);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("目录不存在。");
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("entries");
            w.WriteStartArray();
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) continue;
                bool isDir = Directory.Exists(entry);
                w.WriteStartObject();
                w.WriteString("name", Path.GetFileName(entry));
                w.WriteBoolean("isDirectory", isDir);
                w.WriteNumber("size", isDir ? 0 : new FileInfo(entry).Length);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private async Task<JsonElement> HostPickDirectoryAsync(JsonElement payload, CancellationToken token)
    {
        var title = GetString(payload, "title");
        var selected = await _uiBridge.PickDirectoryAsync(title, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(selected) || !Directory.Exists(selected))
        {
            return MakeJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("cancelled", true);
                w.WriteNull("path");
                w.WriteEndObject();
            });
        }
        var full = PlatformPath.Normalize(selected);
        DirectoryAccess.Current.EnsureAccess(full);
        _storage.AddAuthorizedDirectory(_manifest.Id, full);
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("cancelled", false);
            w.WriteString("path", full);
            w.WriteEndObject();
        });
    }

    private JsonElement HostListAuthorizedDirectories()
    {
        var dirs = _storage.ListAuthorizedDirectories(_manifest.Id);
        return MakeJson(w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("directories");
            w.WriteStartArray();
            foreach (var d in dirs) w.WriteStringValue(d);
            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private JsonElement HostRevokeAuthorizedDirectory(JsonElement payload)
    {
        var path = RequireString(payload, "path");
        _storage.RemoveAuthorizedDirectory(_manifest.Id, path);
        return MakeJson(w => { w.WriteStartObject(); w.WriteBoolean("ok", true); w.WriteEndObject(); });
    }

    private async Task<JsonElement> HostOpenFolderAsync(JsonElement payload, CancellationToken token)
    {
        var path = ResolveAuthorizedDirectory(RequireString(payload, "path"))
            ?? throw new UnauthorizedAccessException("拒绝打开未授权目录。");
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"目录不存在：{path}");
        await _uiBridge.OpenFolderAsync(path, token).ConfigureAwait(false);
        return MakeJson(w => { w.WriteStartObject(); w.WriteBoolean("ok", true); w.WriteEndObject(); });
    }

    private async Task<JsonElement> HostOpenTerminalAsync(JsonElement payload, CancellationToken token)
    {
        var path = ResolveAuthorizedDirectory(RequireString(payload, "path"))
            ?? throw new UnauthorizedAccessException("拒绝在未授权目录打开终端。");
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"目录不存在：{path}");
        await _uiBridge.OpenTerminalAsync(path, token).ConfigureAwait(false);
        return MakeJson(w => { w.WriteStartObject(); w.WriteBoolean("ok", true); w.WriteEndObject(); });
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MacExplorer-PluginRuntime/3.0");
        return client;
    }

    private static string RequireString(JsonElement el, string name) =>
        GetString(el, name) ?? throw new InvalidDataException($"缺少必要参数：{name}");

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int GetInt(JsonElement el, string name, int fallback) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : fallback;

    private static void WriteNullable(Utf8JsonWriter w, string name, string? value)
    {
        if (value == null) w.WriteNull(name);
        else w.WriteString(name, value);
    }

    private static JsonElement MakeJson(Action<Utf8JsonWriter> write) => PluginConversionCapabilities.MakeJson(write);
}
