using MacExplorer.Serialization;
using Avalonia.Threading;
using MacExplorer.Copilot;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Plugins;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    private readonly PluginManager? _pluginManager;
    private readonly IBackgroundTaskManager? _conversionTaskManager;
    private readonly IAppCapabilityRegistry? _appCapabilities;
    private readonly Func<IAppCapabilityRegistry>? _appCapabilitiesFactory;
    private readonly CancellationTokenSource _pluginLifetime = new();

    private const int MaxMenuCountHints = 2;

    private IReadOnlyList<ContextMenuAction> BuildPluginContextMenus(FileSystemEntry entry)
    {
        var entries = GetContextEntries(entry);
        if (_pluginManager == null || IsTrashActive || IsArchiveView ||
            entries.Any(e => !IsUsableLocalEntry(e) || e.FullPath.StartsWith(TrashPath.TrimEnd('/') + "/", StringComparison.Ordinal))) return [];
        var files = entries.Select(e => new PluginFile(e.FullPath, "local", e.IsDirectory)).ToArray();
        var matchedPluginIds = new HashSet<string>(StringComparer.Ordinal);
        var staticMenus = _pluginManager.Plugins.Where(p => p.Enabled).Select(plugin =>
        {
            var commands = plugin.Manifest.Commands
                .Where(command => command.Match.Matches(files)
                    && !IsRedundantSameFormatCommand(plugin.Manifest.Id, command.Id, files)
                    && IsApplicableConversionCommand(plugin.Manifest.Id, command.Id, files))
                .Select(command => new ContextMenuAction
            {
                Label = plugin.Manifest.Id == "com.macexplorer.file-conversion"
                    ? MacExplorer.Services.Impl.LocalizationText.Get(command.Title) : command.Title, IconSvg = PluginIcon(command.Icon), IsEnabled = !plugin.Running,
                Execute = async () =>
                {
                    var capabilities = _appCapabilities ?? _appCapabilitiesFactory?.Invoke();
                    if (capabilities == null)
                        await ExecutePluginCommandAsync(plugin.Manifest.Id, command, files);
                    else
                        await capabilities.ExecuteUiAsync(
                            AppCapabilityRegistry.PluginCommandId(plugin.Manifest.Id, command.Id),
                            System.Text.Json.JsonSerializer.Serialize(new ConversionPaths(files.Select(file => file.Path).ToArray()), AppJsonContext.Default.ConversionPaths), this);
                }
            }).ToArray();
            if (commands.Length > 0) matchedPluginIds.Add(plugin.Manifest.Id);
            var menuIcon = PluginIconOptimizer.TryLoadMenuIcon(plugin.IconPath);
            return new ContextMenuAction
            {
                Label = plugin.Manifest.Id == "com.macexplorer.file-conversion"
                    ? MacExplorer.Services.Impl.LocalizationText.Get(plugin.Manifest.Name) : plugin.Manifest.Name,
                IconImage = menuIcon,
                IconSvg = menuIcon == null ? PluginIcon(plugin.Manifest.Icon) : string.Empty,
                SubItems = commands
            };
        }).Where(action => action.SubItems!.Count > 0).ToList();

        if (PluginContributions is { } coordinator && Path.IsPathFullyQualified(CurrentPath))
        {
            staticMenus.AddRange(coordinator.BuildDynamicContextMenus(
                "selection",
                CurrentPath,
                files,
                _topLevelWindow,
                path => NavigateToAsync(path),
                (pluginId, surfaceId, payload) => OpenPluginSurfaceTabAsync(pluginId, surfaceId, payload),
                RefreshAsync,
                _pluginLifetime.Token));
        }

        if (!PluginMenuPreferences.ShouldGroupInExtensions(_settingsService))
            return staticMenus;

        var countHints = BuildSelectionCountHints(files, matchedPluginIds);
        return WrapPluginMenusIfNeeded(staticMenus, countHints);
    }

    private IReadOnlyList<string> BuildSelectionCountHints(PluginFile[] files, HashSet<string> matchedPluginIds)
    {
        if (_pluginManager == null || files.Length == 0) return [];
        var hints = new List<string>(MaxMenuCountHints);
        foreach (var plugin in _pluginManager.Plugins)
        {
            if (hints.Count >= MaxMenuCountHints) break;
            if (!plugin.Enabled || plugin.IsBuiltIn || matchedPluginIds.Contains(plugin.Manifest.Id))
                continue;
            if (PluginUsageGuide.TryBuildSelectionCountHint(plugin.Manifest, plugin.Manifest.Name, files, out var hint))
                hints.Add(hint);
        }
        return hints;
    }

    private IReadOnlyList<ContextMenuAction> WrapPluginMenusIfNeeded(
        IReadOnlyList<ContextMenuAction> pluginMenus,
        IReadOnlyList<string>? countHints = null)
    {
        if (!PluginMenuPreferences.ShouldGroupInExtensions(_settingsService))
            return pluginMenus;

        var hasHints = countHints is { Count: > 0 };
        if (pluginMenus.Count == 0 && !hasHints)
            return [];

        var children = new List<ContextMenuAction>(pluginMenus.Count + (hasHints ? countHints!.Count + 1 : 0));
        children.AddRange(pluginMenus);
        if (hasHints)
        {
            if (children.Count > 0) children.Add(ContextMenuAction.Separator);
            foreach (var hint in countHints!)
            {
                children.Add(new ContextMenuAction
                {
                    Label = hint,
                    ToolTip = hint,
                    IsEnabled = false,
                    Tag = "plugin-count-hint"
                });
            }
        }

        return
        [
            new ContextMenuAction
            {
                Label = MacExplorer.Services.Impl.LocalizationText.Get("plugins.menu.extensions"),
                IconSvg = AppIcons.PuzzlePiece,
                Tag = "plugin-extensions-group",
                SubItems = children
            }
        ];
    }

    private static bool IsRedundantSameFormatCommand(string pluginId, string commandId, PluginFile[] files)
    {
        if (pluginId != PluginManager.BuiltInId || files.Length == 0) return false;
        return commandId switch
        {
            "to-png" => files.All(f => HasExt(f.Path, ".png")),
            "to-jpg" => files.All(f => HasExt(f.Path, ".jpg") || HasExt(f.Path, ".jpeg")),
            "to-webp" => files.All(f => HasExt(f.Path, ".webp")),
            "to-heic" => files.All(f => HasExt(f.Path, ".heic") || HasExt(f.Path, ".heif")),
            "to-docx" => files.All(f => HasExt(f.Path, ".docx")),
            "to-pdf" => files.All(f => HasExt(f.Path, ".pdf")),
            "to-md" => files.All(f => HasExt(f.Path, ".md") || HasExt(f.Path, ".markdown")),
            "to-html" => files.All(f => HasExt(f.Path, ".html") || HasExt(f.Path, ".htm")),
            "to-xlsx" => files.All(f => HasExt(f.Path, ".xlsx")),
            "to-csv" => files.All(f => HasExt(f.Path, ".csv")),
            "to-json" => files.All(f => HasExt(f.Path, ".json")),
            "to-yaml" => files.All(f => HasExt(f.Path, ".yaml") || HasExt(f.Path, ".yml")),
            "to-xml" => files.All(f => HasExt(f.Path, ".xml")),
            "to-mp4" => files.All(f => HasExt(f.Path, ".mp4")),
            "to-m4a" => files.All(f => HasExt(f.Path, ".m4a")),
            "to-wav" => files.All(f => HasExt(f.Path, ".wav")),
            _ => false
        };
    }

    private static bool HasExt(string path, string ext)
        => Path.GetExtension(path).Equals(ext, StringComparison.OrdinalIgnoreCase);

    private static readonly MacExplorer.Services.Impl.FileConversionService ConversionFormatProbe = new();

    private static bool IsApplicableConversionCommand(string pluginId, string commandId, PluginFile[] files)
    {
        if (pluginId != PluginManager.BuiltInId || commandId != "configure" || files.Length == 0) return true;
        var common = ConversionFormatProbe.GetAvailableFormats(files[0].Path).ToHashSet();
        if (common.Count == 0) return false;
        for (var i = 1; i < files.Length; i++)
        {
            common.IntersectWith(ConversionFormatProbe.GetAvailableFormats(files[i].Path));
            if (common.Count == 0) return false;
        }
        if (files.Length < 2) common.Remove(FileConversionFormat.PdfMerge);
        return common.Count > 0;
    }

    private static string PluginIcon(string name) => name switch
    {
        "image" => AppIcons.Image,
        "document" => Icons.NewFile,
        "pdf" => AppIcons.FilePdf,
        "table" => AppIcons.Table,
        "code" => AppIcons.Code,
        "video" => AppIcons.VideoClip,
        "audio" => AppIcons.Music,
        "compress" => AppIcons.Compress,
        "options" => AppIcons.Options,
        "apps" => AppIcons.Apps,
        _ => AppIcons.Convert
    };

    private void OnPluginsChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed) CloseContextMenu();
    });

    // Context menus and Copilot both use the application plugin executor.
    public Task<PluginCommandExecutionResult> ExecutePluginCommandAsync(
        string pluginId, PluginCommand command, PluginFile[] files)
    {
        if (_pluginManager == null)
            return Task.FromResult(new PluginCommandExecutionResult(false, "插件服务不可用。", [], []));
        IsContextMenuVisible = false;
        var executor = new PluginCommandExecutor(_pluginManager, _conversionTaskManager, _directoryChangeNotifier,
            App.Services?.GetService(typeof(MacExplorer.Services.Impl.HomeWorkspaceService)) as MacExplorer.Services.Impl.HomeWorkspaceService);
        var host = new PluginExecutionHost(_topLevelWindow, this, () => _disposed,
            () => CurrentPath, RefreshAsync, outputs =>
            {
                var outputSet = new HashSet<string>(outputs, StringComparer.Ordinal);
                var output = Entries.FirstOrDefault(item => outputSet.Contains(item.FullPath));
                if (output != null) SelectEntry(output);
            }, message => StatusText = message, _pluginLifetime.Token,
            OpenSurfaceTab: (session, invocation, schema) => OpenPreparedPluginSurfaceTabAsync(session, invocation, schema),
            OpenSurfaceV2Tab: (session, invocation, schema) => OpenPreparedPluginSurfaceV2TabAsync(session, invocation, schema));
        return executor.ExecuteAsync(pluginId, command, files, host);
    }
}
