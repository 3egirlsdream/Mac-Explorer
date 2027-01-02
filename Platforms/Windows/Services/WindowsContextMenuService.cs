using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Win32;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Windows context menu & Open-With service backed by Win32 SHAssocEnumHandlers,
/// AssocQueryStringW, and IOpenWithAppService user preferences.
/// </summary>
public sealed class WindowsContextMenuService : IContextMenuService
{
    private static readonly HashSet<string> SelfExecutingExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".bat", ".cmd", ".pif"
    };

    private readonly IApplicationLauncherService _launcher;
    private readonly IOpenWithAppService _openWithService;
    private readonly ConcurrentDictionary<string, IReadOnlyList<RegisteredApp>> _appsByExt = new(StringComparer.OrdinalIgnoreCase);

    public WindowsContextMenuService(
        IApplicationLauncherService launcher,
        IOpenWithAppService openWithService)
    {
        _launcher = launcher;
        _openWithService = openWithService;
    }

    public Task<IReadOnlyList<ContextMenuAction>> GetFileContextMenuActionsAsync(FileSystemEntry entry)
        => Task.FromResult<IReadOnlyList<ContextMenuAction>>([]);

    public Task<IReadOnlyList<ContextMenuAction>> GetBackgroundContextMenuActionsAsync(string currentDirectory)
        => Task.FromResult<IReadOnlyList<ContextMenuAction>>([]);

    public Task<IReadOnlyList<ContextMenuAction>> GetTrashFileContextMenuActionsAsync(FileSystemEntry entry)
        => Task.FromResult<IReadOnlyList<ContextMenuAction>>([]);

    public Task<IReadOnlyList<ContextMenuAction>> GetTrashBackgroundContextMenuActionsAsync()
        => Task.FromResult<IReadOnlyList<ContextMenuAction>>([]);

    public Task<IReadOnlyList<RegisteredApp>> GetApplicationsForFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || Directory.Exists(filePath))
            return Task.FromResult<IReadOnlyList<RegisteredApp>>([]);

        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrWhiteSpace(ext) || IsSelfExecutingExtension(ext))
            return Task.FromResult<IReadOnlyList<RegisteredApp>>([]);

        if (_appsByExt.TryGetValue(ext, out var cached))
            return Task.FromResult(cached);

        return Task.Run<IReadOnlyList<RegisteredApp>>(() =>
        {
            var apps = QueryRegisteredApps(ext);
            if (_appsByExt.Count > 256)
                _appsByExt.Clear();
            _appsByExt[ext] = apps;
            return apps;
        });
    }

    public async Task<ContextMenuIconGroup> GetDefaultApplicationIconsAsync(IReadOnlyList<string> filePaths)
    {
        const int iconLimit = 3;
        var exePaths = await Task.Run(() => filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && !Directory.Exists(p))
            .Select(Path.GetExtension)
            .Where(ext => !string.IsNullOrWhiteSpace(ext) && !IsSelfExecutingExtension(ext))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(ext => WindowsShellNative.GetDefaultAppExePath(ext!))
            .OfType<string>()
            .Where(File.Exists)
            .Distinct(PlatformPath.Comparer)
            .ToArray()).ConfigureAwait(false);

        if (exePaths.Length == 0)
            return new ContextMenuIconGroup([], false);

        var icons = new List<string>(Math.Min(iconLimit, exePaths.Length));
        foreach (var exePath in exePaths.Take(iconLimit))
        {
            var icon = await _openWithService.GetAppIconBase64ByPathAsync(exePath).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(icon))
                icons.Add(icon);
        }

        return new ContextMenuIconGroup(icons, exePaths.Length > iconLimit);
    }

    public Task<IReadOnlyList<ContextMenuAction>> GetOpenWithActionsAsync(string filePath)
        => GetOpenWithActionsAsync(filePath, null);

    public async Task<IReadOnlyList<ContextMenuAction>> GetOpenWithActionsAsync(string filePath, IReadOnlyList<string>? allPaths)
    {
        var targetPaths = allPaths is { Count: > 0 } ? allPaths : [filePath];
        var actions = new List<ContextMenuAction>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var topLevelIds = (await _openWithService.GetTopLevelAppsAsync().ConfigureAwait(false))
            .Select(a => a.BundleId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Recommended system apps grouped by extension
        var primaryApps = await GetApplicationsForFileAsync(filePath).ConfigureAwait(false);
        foreach (var app in primaryApps)
        {
            if (topLevelIds.Contains(app.BundleIdentifier) || !seen.Add(app.BundleIdentifier))
                continue;

            var captured = app;
            actions.Add(new ContextMenuAction
            {
                Label = captured.Name,
                IconSvg = Icons.Open,
                LoadIconBase64Async = !string.IsNullOrWhiteSpace(captured.IconPath)
                    ? () => _openWithService.GetAppIconBase64ByPathAsync(captured.IconPath)
                    : () => _openWithService.GetAppIconBase64Async(captured.BundleIdentifier),
                Execute = () => _launcher.OpenFilesWithAppAsync(targetPaths, captured.BundleIdentifier)
            });
        }

        // User-configured submenu apps
        foreach (var configured in await _openWithService.GetSubmenuAppsAsync().ConfigureAwait(false))
        {
            if (BuiltInOpenWithActions.IsBuiltIn(configured.BundleId))
                continue;
            if (!seen.Add(configured.BundleId) || !IsAppInstalled(configured.BundleId))
                continue;

            var captured = configured;
            actions.Add(new ContextMenuAction
            {
                Label = captured.Label,
                IconSvg = Icons.Open,
                LoadIconBase64Async = () => _openWithService.GetAppIconBase64Async(captured.BundleId),
                Execute = () => _launcher.OpenFilesWithAppAsync(targetPaths, captured.BundleId)
            });
        }

        return actions;
    }

    public Task<IReadOnlyList<ContextMenuAction>> GetTopLevelOpenWithActionsAsync(string path)
        => GetTopLevelOpenWithActionsAsync(path, null);

    public async Task<IReadOnlyList<ContextMenuAction>> GetTopLevelOpenWithActionsAsync(string path, IReadOnlyList<string>? allPaths)
    {
        var targetPaths = allPaths is { Count: > 0 } ? allPaths : [path];
        var actions = new List<ContextMenuAction>();
        foreach (var configured in await _openWithService.GetTopLevelAppsAsync().ConfigureAwait(false))
        {
            if (BuiltInOpenWithActions.IsBuiltIn(configured.BundleId) || !IsAppInstalled(configured.BundleId))
                continue;

            var captured = configured;
            actions.Add(new ContextMenuAction
            {
                Label = LocalizationText.Get("在 {0} 中打开", captured.DisplayLabel),
                IconSvg = Icons.Open,
                LoadIconBase64Async = () => _openWithService.GetAppIconBase64Async(captured.BundleId),
                Execute = () => _launcher.OpenFilesWithAppAsync(targetPaths, captured.BundleId)
            });
        }
        return actions;
    }

    internal static bool IsSelfExecutingExtension(string? extension)
        => !string.IsNullOrWhiteSpace(extension) && SelfExecutingExtensions.Contains(extension);

    public bool IsAppInstalled(string bundleIdentifier) => ResolveExecutablePath(bundleIdentifier) != null;

    internal static string? ResolveExecutablePath(string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            return null;

        var trimmed = identifier.Trim().Trim('"');
        if (File.Exists(trimmed))
            return trimmed;

        // Check HKCU / HKLM App Paths registry
        var exeName = trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + ".exe";
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = root.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
                var val = key?.GetValue(null) as string;
                if (!string.IsNullOrWhiteSpace(val))
                {
                    var cleaned = Environment.ExpandEnvironmentVariables(val.Trim().Trim('"'));
                    if (File.Exists(cleaned))
                        return cleaned;
                }
            }
            catch { }
        }

        // Check PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var dir = rawDir.Trim().Trim('"');
                if (dir.Length == 0) continue;
                try
                {
                    var candidate = Path.Combine(dir, exeName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }
        }

        return null;
    }

    private static IReadOnlyList<RegisteredApp> QueryRegisteredApps(string extension)
    {
        var list = new List<RegisteredApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var defaultExe = WindowsShellNative.GetDefaultAppExePath(extension);
        if (!string.IsNullOrWhiteSpace(defaultExe))
        {
            var friendly = WindowsShellNative.GetDefaultAppFriendlyName(extension);
            var name = !string.IsNullOrWhiteSpace(friendly) ? friendly : Path.GetFileNameWithoutExtension(defaultExe);
            if (seen.Add(defaultExe))
            {
                list.Add(new RegisteredApp
                {
                    Name = name,
                    BundleIdentifier = defaultExe,
                    IconPath = File.Exists(defaultExe) ? defaultExe : string.Empty,
                    IsDefault = true
                });
            }
        }

        foreach (var app in WindowsShellNative.EnumerateAssociatedApps(extension))
        {
            if (!seen.Add(app.ExecutableOrId))
                continue;

            list.Add(new RegisteredApp
            {
                Name = app.Name,
                BundleIdentifier = app.ExecutableOrId,
                IconPath = app.IconPath ?? string.Empty,
                IsDefault = false
            });
        }

        return list;
    }
}
