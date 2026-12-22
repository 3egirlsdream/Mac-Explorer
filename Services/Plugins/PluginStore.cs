using System.IO.Compression;
using System.Security.Cryptography;
using MacExplorer.PluginSdk;

namespace MacExplorer.Services.Plugins;

public sealed record StoredPluginDescriptor(
    PluginManifest Manifest,
    string Directory,
    string? WasmEntryPath,
    string DataDirectory,
    string Source,
    string Sha256,
    bool IsBuiltIn,
    bool Enabled);

/// <summary>
/// Manages built-in Wasm plugins and user-installed `.mexplug` packages in a strict, AOT-safe layout.
/// </summary>
public sealed class PluginStore
{
    private const long MaxExtractedBytes = 128L * 1024 * 1024;
    private const int MaxPackageEntries = 5000;

    private readonly string _builtInRoot;
    private readonly string _legacyBuiltInConversionDir;
    private readonly string _installedRoot;
    private readonly string _dataRoot;
    private readonly PluginStorageService _storage;

    public PluginStore(
        string? builtInRoot = null,
        string? legacyBuiltInConversionDir = null,
        string? installedRoot = null,
        string? dataRoot = null,
        PluginStorageService? storage = null)
    {
        _builtInRoot = builtInRoot ?? Path.Combine(RuntimePaths.BundleResourceDirectory, "BuiltInPlugins");
        _legacyBuiltInConversionDir = legacyBuiltInConversionDir ?? Path.Combine(RuntimePaths.BundleResourceDirectory, "BuiltInConversion");
        _installedRoot = installedRoot ?? Path.Combine(RuntimePaths.DataDirectory, "Plugins", "installed");
        _dataRoot = dataRoot ?? Path.Combine(RuntimePaths.DataDirectory, "Plugins", "data");
        _storage = storage ?? new PluginStorageService();
    }

    public PluginStorageService Storage => _storage;

    public string GetPluginDataDirectory(string pluginId)
    {
        var dir = Path.Combine(_dataRoot, pluginId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public IReadOnlyList<StoredPluginDescriptor> LoadAll(List<(string Id, string Error)> errors)
    {
        var result = new Dictionary<string, StoredPluginDescriptor>(StringComparer.Ordinal);

        // 1. Load built-in Wasm plugins (e.g., BuiltInPlugins/com.macexplorer.file-conversion/)
        if (Directory.Exists(_builtInRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(_builtInRoot).OrderBy(d => d, StringComparer.Ordinal))
            {
                if (!File.Exists(Path.Combine(dir, "plugin.json"))) continue;
                try
                {
                    var desc = LoadDirectory(dir, isBuiltIn: true, defaultSource: "builtin");
                    result[desc.Manifest.Id] = desc;
                }
                catch (Exception ex)
                {
                    errors.Add((Path.GetFileName(dir), ex.Message));
                }
            }
        }

        // 2. Fallback to legacy BuiltInConversion if BuiltInPlugins does not yet provide file-conversion.
        if (!result.ContainsKey(PluginManager.BuiltInId) &&
            File.Exists(Path.Combine(_legacyBuiltInConversionDir, "plugin.json")))
        {
            try
            {
                var desc = LoadDirectory(_legacyBuiltInConversionDir, isBuiltIn: true, defaultSource: "builtin");
                result[desc.Manifest.Id] = desc;
            }
            catch (Exception ex)
            {
                errors.Add((PluginManager.BuiltInId, ex.Message));
            }
        }

        // 3. Load user-installed external Wasm plugins.
        if (Directory.Exists(_installedRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(_installedRoot).OrderBy(d => d, StringComparer.Ordinal))
            {
                if (!File.Exists(Path.Combine(dir, "plugin.json"))) continue;
                try
                {
                    var desc = LoadDirectory(dir, isBuiltIn: false, defaultSource: "local");
                    if (result.TryGetValue(desc.Manifest.Id, out var existing) && existing.IsBuiltIn)
                        continue; // Never let an external package hijack a built-in ID.
                    result[desc.Manifest.Id] = desc;
                }
                catch (Exception ex)
                {
                    errors.Add((Path.GetFileName(dir), ex.Message));
                }
            }
        }

        return result.Values.ToArray();
    }

    public StoredPluginDescriptor InspectPackage(string packagePath)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mexplug-inspect-" + Guid.NewGuid().ToString("N"));
        try
        {
            var sha = ExtractAndValidatePackage(packagePath, tempDir, out var manifest, out var wasmPath);
            return new StoredPluginDescriptor(
                manifest, tempDir, wasmPath, GetPluginDataDirectory(manifest.Id),
                "local", sha, false, true);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    public StoredPluginDescriptor InstallPackage(
        string packagePath,
        string source = "local",
        Action<PluginManifest>? validateBeforeReplace = null)
    {
        using var pending = StageInstall(packagePath, source, validateBeforeReplace);
        return pending.Commit();
    }

    internal sealed class PendingInstall : IDisposable
    {
        private PluginStore? _owner;
        internal string StageDirectory { get; }
        internal PluginManifest Manifest { get; }
        internal string Source { get; }
        internal string Sha256 { get; }
        internal string? WasmEntryPath { get; }

        internal PendingInstall(
            PluginStore owner,
            string stageDirectory,
            PluginManifest manifest,
            string source,
            string sha256,
            string? wasmEntryPath)
        {
            _owner = owner;
            StageDirectory = stageDirectory;
            Manifest = manifest;
            Source = source;
            Sha256 = sha256;
            WasmEntryPath = wasmEntryPath;
        }

        internal StoredPluginDescriptor Commit()
        {
            var owner = _owner ?? throw new ObjectDisposedException(nameof(PendingInstall));
            var result = owner.CommitStagedInstall(this);
            _owner = null;
            return result;
        }

        public void Dispose()
        {
            var owner = _owner;
            _owner = null;
            PluginStore.CleanupInstallStage(StageDirectory);
        }
    }

    internal PendingInstall StageInstall(
        string packagePath,
        string source = "local",
        Action<PluginManifest>? validateBeforeReplace = null)
    {
        Directory.CreateDirectory(_installedRoot);
        var stageDir = Path.Combine(_installedRoot, ".stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            var sha = ExtractAndValidatePackage(packagePath, stageDir, out var manifest, out var wasmPath);
            if (manifest.Id == PluginManager.BuiltInId)
                throw new InvalidDataException("不能使用外部包覆盖内置插件标识。");

            validateBeforeReplace?.Invoke(manifest);
            PluginIconOptimizer.NormalizeInstalledIcon(stageDir, manifest.IconFile);
            return new PendingInstall(this, stageDir, manifest, source, sha, wasmPath);
        }
        catch
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true); } catch { }
            throw;
        }
    }

    private StoredPluginDescriptor CommitStagedInstall(PendingInstall pending)
    {
        var manifest = pending.Manifest;
        var targetDir = Path.Combine(_installedRoot, manifest.Id);
        var backupDir = targetDir + ".bak-" + Guid.NewGuid().ToString("N");
        bool movedOld = false, movedNew = false;
        try
        {
            if (Directory.Exists(targetDir))
            {
                Directory.Move(targetDir, backupDir);
                movedOld = true;
            }
            Directory.Move(pending.StageDirectory, targetDir);
            movedNew = true;
            if (Directory.Exists(backupDir)) Directory.Delete(backupDir, true);
            _storage.SaveState(manifest.Id, enabled: true, pending.Source, pending.Sha256);
            return LoadDirectory(targetDir, isBuiltIn: false, defaultSource: pending.Source);
        }
        catch
        {
            if (movedNew && Directory.Exists(targetDir))
                try { Directory.Delete(targetDir, true); } catch { }
            if (movedOld && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
                try { Directory.Move(backupDir, targetDir); } catch { }
            throw;
        }
    }

    private static void CleanupInstallStage(string stageDir)
    {
        try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true); } catch { }
    }

    public void Uninstall(string pluginId, bool clearData = false)
    {
        var targetDir = Path.Combine(_installedRoot, pluginId);
        if (Directory.Exists(targetDir))
            Directory.Delete(targetDir, true);
        _storage.DeleteState(pluginId);
        if (clearData)
        {
            _storage.ClearPluginData(pluginId);
            var dataDir = Path.Combine(_dataRoot, pluginId);
            if (Directory.Exists(dataDir))
                Directory.Delete(dataDir, true);
        }
    }

    public void SetEnabled(string pluginId, bool enabled, string source, string sha256)
        => _storage.SaveState(pluginId, enabled, source, sha256);

    private StoredPluginDescriptor LoadDirectory(string directory, bool isBuiltIn, string defaultSource)
    {
        var manifest = PluginPackage.ReadManifest(directory);
        string? wasmPath = null;
        if (manifest.ApiVersion is 3 or 4)
        {
            wasmPath = PluginPackage.ContainedPath(directory, manifest.Entry);
            if (!File.Exists(wasmPath))
                throw new InvalidDataException($"缺少 Wasm 入口文件：{manifest.Entry}");
            PluginPackage.ValidateWasmBinary(wasmPath);
        }

        if (!isBuiltIn)
            PluginIconOptimizer.NormalizeInstalledIcon(directory, manifest.IconFile);

        var state = _storage.GetState(manifest.Id);
        bool enabled = state?.Enabled ?? true;
        string source = isBuiltIn ? "builtin" : (state?.Source ?? defaultSource);
        string sha = state?.Sha256 ?? (wasmPath != null ? ComputeSha256(wasmPath) : "");
        return new StoredPluginDescriptor(
            manifest, directory, wasmPath, GetPluginDataDirectory(manifest.Id),
            source, sha, isBuiltIn, enabled);
    }

    private static string ExtractAndValidatePackage(
        string packagePath,
        string destination,
        out PluginManifest manifest,
        out string wasmPath)
    {
        if (!File.Exists(packagePath))
            throw new FileNotFoundException("找不到插件安装包。", packagePath);

        var sha256 = ComputeSha256(packagePath);
        Directory.CreateDirectory(destination);
        var rootSlash = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        long totalBytes = 0;
        int entryCount = 0;

        using (var archive = ZipFile.OpenRead(packagePath))
        {
            foreach (var entry in archive.Entries)
            {
                if (++entryCount > MaxPackageEntries)
                    throw new InvalidDataException("插件包内文件数量过多。");
                var normalized = entry.FullName.Replace('\\', '/');
                if (string.IsNullOrEmpty(normalized) || normalized.StartsWith('/') ||
                    normalized.Contains(':') || normalized.Split('/').Any(s => s is ".." or "."))
                    throw new InvalidDataException($"插件包包含非法路径：{entry.FullName}");

                // Reject Unix symlinks (mode 0120000 in upper 16 bits of external attributes)
                int unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
                if (unixMode == 0xA000)
                    throw new InvalidDataException($"插件包不允许包含符号链接：{entry.FullName}");

                var target = Path.GetFullPath(Path.Combine(rootSlash, normalized));
                if (!target.StartsWith(rootSlash, StringComparison.Ordinal))
                    throw new InvalidDataException($"插件包路径越界：{entry.FullName}");

                if (normalized.EndsWith('/'))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var src = entry.Open();
                using var dst = File.Create(target);
                var buf = new byte[65536];
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    totalBytes += n;
                    if (totalBytes > MaxExtractedBytes)
                        throw new InvalidDataException("插件包解压体积超过 128 MB 限制。");
                    dst.Write(buf, 0, n);
                }
            }
        }

        var rawManifestPath = Path.Combine(destination, "plugin.json");
        if (File.Exists(rawManifestPath))
        {
            using var rawDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(rawManifestPath));
            if (rawDoc.RootElement.TryGetProperty("entry", out var entryEl) &&
                entryEl.ValueKind == System.Text.Json.JsonValueKind.String &&
                entryEl.GetString()?.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) == true)
                throw PluginManager.ExternalPluginsUnavailable();
        }
        manifest = PluginPackage.ReadManifest(destination);
        if (manifest.ApiVersion < 3 ||
            !string.Equals(manifest.Runtime, "wasm-wasip1", StringComparison.Ordinal))
            throw PluginManager.ExternalPluginsUnavailable();

        wasmPath = PluginPackage.ContainedPath(destination, manifest.Entry);
        if (!File.Exists(wasmPath))
            throw new InvalidDataException($"插件包缺少入口文件：{manifest.Entry}");
        PluginPackage.ValidateWasmBinary(wasmPath);

        foreach (var file in Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories))
        {
            if (PluginPackage.IsMachOBinary(file))
                throw new InvalidDataException($"安全拦截：Wasm 插件包禁止包含原生 Mach-O 可执行文件（{Path.GetFileName(file)}）。");
        }

        return sha256;
    }

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }
}
