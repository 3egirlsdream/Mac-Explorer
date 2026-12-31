using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Services;

public sealed record ResolvedOpenWithItem(
    string Label,
    string BundleId,
    string? IconBase64,
    IReadOnlyList<string> TargetPaths);

/// <summary>
/// Context passed into <see cref="AwContextMenuBuilder"/> when constructing file, blank,
/// tab, group, column-header, or sidebar context menus.
/// </summary>
public sealed class ContextMenuContext
{
    public required FileListViewModel FileList { get; init; }
    public required IServiceProvider Services { get; init; }
    public IReadOnlyList<FileSystemEntry> SelectedEntries { get; set; } = [];
    public FileSystemEntry? TargetEntry { get; set; }
    public bool HasClipboardItems { get; set; }
    public bool CanUndo { get; set; }

    // Navigation & file actions
    public Action<string>? OnNavigate { get; set; }
    public Action<string>? OnOpenInNewTab { get; set; }
    public Action<FileSystemEntry>? OnOpenFile { get; set; }
    public Action<string>? OnOpenEditor { get; set; }
    public Action<string, Func<byte[], byte[], CancellationToken, Task>>? OnOpenArchiveEditor { get; set; }
    public Action<FileSystemEntry>? OnPreview { get; set; }
    public Action<FileSystemEntry>? OnRename { get; set; }
    public Action<IReadOnlyList<FileSystemEntry>>? OnCut { get; set; }
    public Action<IReadOnlyList<FileSystemEntry>>? OnCopy { get; set; }
    public Action<IReadOnlyList<FileSystemEntry>>? OnCopyPath { get; set; }
    public Action? OnPaste { get; set; }
    public Action<IReadOnlyList<FileSystemEntry>>? OnDuplicate { get; set; }
    public Action<IReadOnlyList<FileSystemEntry>>? OnDelete { get; set; }
    public Action? OnUndo { get; set; }
    public Action? OnNewFolder { get; set; }
    public Action<string>? OnNewFile { get; set; }
    public Action<FileSystemEntry>? OnShowInfo { get; set; }
    public Action? OnOpenGitWorkspace { get; set; }
    public Action? OnOpenDeliveryShelf { get; set; }
    public Action<IReadOnlyList<string>>? OnAddToDelivery { get; set; }
    public Action? OnManageCollections { get; set; }
    public Action? OnRefresh { get; set; }
    public Action<SortField, bool>? OnSortChanged { get; set; }
    public Action<IReadOnlyList<string>>? OnShowConversion { get; set; }
    public Action<string, string>? OnOpenPluginSurface { get; set; }
    public Action<string, string?>? OnPinToGroup { get; set; }

    // Optional pre-hydrated metadata for synchronous menu construction
    public IReadOnlyList<OpenWithApp>? OpenWithApps { get; set; }
    public IReadOnlyList<AppListItem>? InstalledApps { get; set; }
    public ContextMenuIconGroup? DefaultAppIconGroup { get; set; }
    public IReadOnlyList<ResolvedOpenWithItem>? RecommendedOpenWithApps { get; set; }
    public IReadOnlyList<ResolvedOpenWithItem>? TopLevelOpenWithApps { get; set; }
    public (bool RevealInFinder, bool OpenInTerminal) BuiltInOpenWithStates { get; set; } = (!OperatingSystem.IsWindows(), true);
    public string? FinderIconBase64 { get; set; }
    public string? TerminalIconBase64 { get; set; }
    public bool OpenWithHydrated { get; set; }
    internal bool ArchiveNewItemActionsHydrated { get; set; }
    public IReadOnlySet<string>? AvailableNewFileApps { get; set; }
    public IReadOnlyList<FileTag>? AllTags { get; set; }
    public IReadOnlySet<string>? AppliedTagNames { get; set; }
    public IReadOnlyList<string>? ActiveTagColors { get; set; }
    public GitContext? GitContext { get; set; }
    public IReadOnlyList<PinnedFolderGroup>? CustomGroups { get; set; }
    public IReadOnlyList<ContextMenuEntry>? DynamicPluginMenuEntries { get; set; }
    public SortField CurrentSortField { get; set; } = SortField.Name;
    public bool CurrentSortAscending { get; set; } = true;
}

/// <summary>
/// Centralized AwAUI context menu builder for files/multi-selection, blank space,
/// tabs, tab groups, list column headers, and sidebar items.
/// Follows AGENTS.md icon restraint rules: only semantically meaningful items carry Fluent icons.
/// </summary>
public static class AwContextMenuBuilder
{
    private static readonly HashSet<string> ImageConversionExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".heic", ".tiff", ".tif"
    };

    private static readonly (string? Ext, string Label, string[] Apps)[] NewFileTemplates =
    [
        (".txt", "新建文本文件", []),
        (".md", "新建 Markdown", []),
        (".json", "新建 JSON 文件", []),
        (".docx", "新建 Word 文稿", ["com.microsoft.Word", "com.kingsoft.wpsoffice.mac"]),
        (".xlsx", "新建 Excel 表格", ["com.microsoft.Excel", "com.kingsoft.wpsoffice.mac"]),
        (".pptx", "新建 PowerPoint 演示文稿", ["com.microsoft.Powerpoint", "com.kingsoft.wpsoffice.mac"]),
        (".pages", "新建 Pages 文稿", ["com.apple.iWork.Pages"]),
        (".numbers", "新建 Numbers 表格", ["com.apple.iWork.Numbers"]),
        (".key", "新建 Keynote 演示文稿", ["com.apple.iWork.Keynote"])
    ];

    private static readonly Lazy<ImageSource?> AirDropLogoSource = new(() => LoadEmbeddedAssetImage("airdrop-logo.png"));
    private static readonly Lazy<ImageSource?> LocalSendLogoSource = new(() => LoadEmbeddedAssetImage("localsend-logo.png"));
    private static readonly ConcurrentDictionary<string, ImageSource?> NewItemIconCache = new(StringComparer.Ordinal);
    private static readonly FileConversionService ConversionFormatProbe = new();
    private static readonly Lazy<ShortcutService> DefaultShortcutRegistry = new(() => new ShortcutService(null));
    internal static Func<string, string, string, bool, Task<bool>>? ConfirmEmptyTrashHookForTests { get; set; }
    internal static bool? IsMacOsOverrideForTests { get; set; }

    internal static string? ResolveShortcutDisplay(ContextMenuContext ctx, string shortcutId)
        => ResolveShortcutDisplay(ctx.Services, shortcutId);

    internal static string? ResolveShortcutDisplay(IServiceProvider? services, string shortcutId)
        => ResolveShortcutDisplay(services?.GetService<IShortcutService>(), shortcutId);

    internal static string? ResolveShortcutDisplay(IShortcutService? shortcuts, string shortcutId)
    {
        if (string.IsNullOrWhiteSpace(shortcutId))
            return null;

        if (shortcuts != null)
        {
            try
            {
                var display = shortcuts.GetDisplay(shortcutId);
                return string.IsNullOrWhiteSpace(display) ? null : display;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        return ResolveDefaultShortcutDisplay(shortcutId);
    }

    internal static string? ResolveShortcutDisplay(Func<string, string?>? displayResolver, string shortcutId)
    {
        if (string.IsNullOrWhiteSpace(shortcutId))
            return null;

        if (displayResolver != null)
        {
            var resolved = displayResolver(shortcutId);
            return string.IsNullOrWhiteSpace(resolved) ? null : resolved;
        }

        return ResolveDefaultShortcutDisplay(shortcutId);
    }

    private static string? ResolveDefaultShortcutDisplay(string shortcutId)
    {
        var registry = DefaultShortcutRegistry.Value;
        var definition = registry.Definitions.FirstOrDefault(d => string.Equals(d.Id, shortcutId, StringComparison.Ordinal));
        if (definition == null || definition.Defaults.Count == 0)
            return null;

        var isMac = IsMacOsOverrideForTests ?? OperatingSystem.IsMacOS();
        if (isMac == OperatingSystem.IsMacOS())
        {
            var display = registry.GetDisplay(shortcutId);
            return string.IsNullOrWhiteSpace(display) ? null : display;
        }

        var projected = ProjectDefaultBindingForPlatform(shortcutId, definition.Defaults[0], isMac);
        return FormatBindingForPlatform(projected, isMac);
    }

    internal static ShortcutBinding ProjectDefaultBindingForPlatform(
        string shortcutId,
        ShortcutBinding hostDefault,
        bool targetIsMac)
    {
        if (targetIsMac == OperatingSystem.IsMacOS())
            return hostDefault;

        return shortcutId switch
        {
            ShortcutIds.Rename => new ShortcutBinding(
                targetIsMac ? Avalonia.Input.Key.Enter : Avalonia.Input.Key.F2,
                Avalonia.Input.KeyModifiers.None),
            ShortcutIds.Up => new ShortcutBinding(
                Avalonia.Input.Key.Up,
                targetIsMac ? Avalonia.Input.KeyModifiers.Meta : Avalonia.Input.KeyModifiers.Alt),
            ShortcutIds.Back => new ShortcutBinding(
                targetIsMac ? Avalonia.Input.Key.OemOpenBrackets : Avalonia.Input.Key.Left,
                targetIsMac ? Avalonia.Input.KeyModifiers.Meta : Avalonia.Input.KeyModifiers.Alt),
            ShortcutIds.Forward => new ShortcutBinding(
                targetIsMac ? Avalonia.Input.Key.OemCloseBrackets : Avalonia.Input.Key.Right,
                targetIsMac ? Avalonia.Input.KeyModifiers.Meta : Avalonia.Input.KeyModifiers.Alt),
            ShortcutIds.FullScreen => new ShortcutBinding(
                targetIsMac ? Avalonia.Input.Key.F : Avalonia.Input.Key.F11,
                targetIsMac ? (Avalonia.Input.KeyModifiers.Meta | Avalonia.Input.KeyModifiers.Control) : Avalonia.Input.KeyModifiers.None),
            ShortcutIds.NextTab or ShortcutIds.PreviousTab => hostDefault,
            _ => SwapPrimaryModifier(hostDefault, targetIsMac)
        };
    }

    private static ShortcutBinding SwapPrimaryModifier(ShortcutBinding binding, bool targetIsMac)
    {
        var hostPrimary = OperatingSystem.IsMacOS() ? Avalonia.Input.KeyModifiers.Meta : Avalonia.Input.KeyModifiers.Control;
        var targetPrimary = targetIsMac ? Avalonia.Input.KeyModifiers.Meta : Avalonia.Input.KeyModifiers.Control;
        if (!binding.Modifiers.HasFlag(hostPrimary))
            return binding;
        return new ShortcutBinding(binding.Key, (binding.Modifiers & ~hostPrimary) | targetPrimary);
    }

    internal static string FormatBindingForPlatform(ShortcutBinding binding, bool isMacOS)
    {
        if (isMacOS == OperatingSystem.IsMacOS())
            return binding.Display;

        var keyDisplay = binding.Key switch
        {
            Avalonia.Input.Key.Back => isMacOS ? "⌫" : "Backspace",
            Avalonia.Input.Key.Delete => isMacOS ? "⌦" : "Del",
            Avalonia.Input.Key.Enter => isMacOS ? "↩" : "Enter",
            Avalonia.Input.Key.Space => LocalizationText.Get("空格"),
            Avalonia.Input.Key.Tab => "Tab",
            Avalonia.Input.Key.Escape => "Esc",
            Avalonia.Input.Key.Up => "↑",
            Avalonia.Input.Key.Down => "↓",
            Avalonia.Input.Key.Left => "←",
            Avalonia.Input.Key.Right => "→",
            Avalonia.Input.Key.OemOpenBrackets => "[",
            Avalonia.Input.Key.OemCloseBrackets => "]",
            Avalonia.Input.Key.OemComma => ",",
            Avalonia.Input.Key.OemPeriod => ".",
            Avalonia.Input.Key.OemMinus => "−",
            Avalonia.Input.Key.OemPlus => "=",
            Avalonia.Input.Key.OemQuestion => "/",
            Avalonia.Input.Key.OemSemicolon => ";",
            Avalonia.Input.Key.OemQuotes => "'",
            Avalonia.Input.Key.OemBackslash => "\\",
            Avalonia.Input.Key.OemTilde => "`",
            >= Avalonia.Input.Key.D0 and <= Avalonia.Input.Key.D9 => ((int)binding.Key - (int)Avalonia.Input.Key.D0).ToString(),
            _ => binding.Key.ToString()
        };

        if (isMacOS)
        {
            return (binding.Modifiers.HasFlag(Avalonia.Input.KeyModifiers.Control) ? "Control + " : "") +
                   (binding.Modifiers.HasFlag(Avalonia.Input.KeyModifiers.Alt) ? "⌥" : "") +
                   (binding.Modifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift) ? "⇧" : "") +
                   (binding.Modifiers.HasFlag(Avalonia.Input.KeyModifiers.Meta) ? "⌘" : "") + keyDisplay;
        }

        var parts = new List<string>(4);
        if (binding.Modifiers.HasFlag(Avalonia.Input.KeyModifiers.Control)) parts.Add("Ctrl");
        if (binding.Modifiers.HasFlag(Avalonia.Input.KeyModifiers.Alt)) parts.Add("Alt");
        if (binding.Modifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift)) parts.Add("Shift");
        if (binding.Modifiers.HasFlag(Avalonia.Input.KeyModifiers.Meta)) parts.Add("Win");
        parts.Add(keyDisplay);
        return string.Join("+", parts);
    }

    private static string ResolveBlankTargetDirectory(FileListViewModel vm)
        => !string.IsNullOrWhiteSpace(vm.ActiveOperationDirectory)
            ? vm.ActiveOperationDirectory
            : vm.CurrentPath;

    private static ImageSource? LoadEmbeddedAssetImage(string relativePath)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://MacExplorer/Assets/" + relativePath));
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ImageSource.FromBytes(ms.ToArray(), "asset:" + relativePath);
        }
        catch
        {
            return null;
        }
    }

    internal static ImageSource? GetNewItemIcon(string? extension)
    {
        var style = SvgIconCache.FolderStyle;
        var key = extension == null ? $"__folder|{style}" : $"{extension.ToLowerInvariant()}|{style}";
        return NewItemIconCache.GetOrAdd(key, _ =>
        {
            try
            {
                var bmp = extension == null
                    ? SvgIconCache.GetFolderIcon(32, style)
                    : SvgIconCache.GetFileIcon(FileIconResolver.ResolveIconKey(extension), extension, 32);
                return bmp.NativeBitmap is { } awBmp ? ImageSource.FromBitmap(awBmp) : null;
            }
            catch
            {
                return null;
            }
        });
    }

    /// <summary>
    /// Asynchronously populates Open With apps, native macOS app icons, default app icon group,
    /// tags/checkmarks, custom groups, and Git status on <paramref name="ctx"/> before calling
    /// <see cref="BuildFileMenu"/> or <see cref="BuildBlankMenu"/>.
    /// </summary>
    public static async Task HydrateContextAsync(ContextMenuContext ctx, CancellationToken ct = default)
    {
        var vm = ctx.FileList;
        var entries = ResolveEntries(ctx);
        var isBlankMenu = ctx.TargetEntry == null && entries.Count == 0;

        // Archive view / archive entries: never run generic OpenWith/Tags/Groups/Git/Plugins hydrate.
        // Only writable archive blank menu hydrates real NewItemActions on the ViewModel.
        if (vm.IsArchiveView
            || ArchivePathHelper.IsArchivePath(vm.CurrentPath)
            || entries.Any(e => ArchivePathHelper.IsArchivePath(e.FullPath)))
        {
            if (isBlankMenu
                && vm.IsArchiveView
                && vm.CanModifyArchive
                && !vm.IsBrowseOnly
                && !vm.IsDisposed)
            {
                var snapshotPath = vm.CurrentPath;
                var snapshotArchivePath = vm.CurrentArchivePath;
                try
                {
                    await vm.LoadArchiveNewItemActionsAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                }
                if (vm.IsArchiveView
                    && vm.CanModifyArchive
                    && string.Equals(vm.CurrentPath, snapshotPath, StringComparison.Ordinal)
                    && string.Equals(vm.CurrentArchivePath, snapshotArchivePath, StringComparison.Ordinal))
                {
                    ctx.ArchiveNewItemActionsHydrated = true;
                }
            }
            return;
        }

        // Trash blank menu only offers Empty Trash; skip generic hydrate.
        if (isBlankMenu && vm.IsTrashActive)
            return;

        // Virtual entries or non-local virtual blank pages: never pass virtual paths to local services.
        if (entries.Any(e => e.IsVirtual || IsNonRemoteVirtualPath(e.FullPath)))
            return;
        if (isBlankMenu
            && (vm.IsAiView
                || vm.IsTagView
                || vm.IsHomePage
                || vm.IsSettingsPage
                || vm.IsDiskManagementPage
                || vm.IsNetworkPage
                || vm.IsGitWorkspacePage
                || vm.IsPluginPage
                || IsNonRemoteVirtualPath(vm.CurrentPath)))
            return;

        var paths = entries.Select(e => e.FullPath).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        var isRemote = paths.Length > 0 && VirtualPath.IsRemotePath(paths[0]);
        var openWith = ctx.Services.GetService<IOpenWithAppService>();
        var contextMenuService = ctx.Services.GetService<IContextMenuService>();
        var archiveService = ctx.Services.GetService<IArchiveService>();

        var tasks = new List<Task>(6);

        // 1. Open With apps + built-in states + real native macOS app icons
        if (openWith != null)
        {
            tasks.Add(HydrateOpenWithAsync(ctx, openWith, contextMenuService, archiveService, entries, paths, isRemote, isBlankMenu));
        }

        // 2. Installed Office/iWork apps for blank New submenu
        if (isBlankMenu && ctx.AvailableNewFileApps == null && contextMenuService != null)
        {
            tasks.Add(Task.Run(() =>
            {
                var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (_, _, apps) in NewFileTemplates)
                {
                    foreach (var bundleId in apps)
                    {
                        try
                        {
                            if (contextMenuService.IsAppInstalled(bundleId))
                                available.Add(bundleId);
                        }
                        catch { }
                    }
                }
                ctx.AvailableNewFileApps = available;
            }, ct));
        }

        // 3. Hierarchical tags + applied checkmarks
        if (paths.Length > 0 && ctx.AllTags == null && ctx.Services.GetService<IFileTagService>() is { } tagService)
        {
            tasks.Add(HydrateTagsAsync(ctx, tagService, paths, ct));
        }

        // 4. Custom groups for Pin to Sidebar submenu
        if (ctx.CustomGroups == null && ctx.Services.GetService<IPinnedFolderService>() is { } pinService)
        {
            tasks.Add(HydrateGroupsAsync(ctx, pinService));
        }

        // 5. Git context for target/selection
        if (paths.Length > 0 && ctx.GitContext == null && ctx.Services.GetService<IGitStatusService>() is { } gitService)
        {
            tasks.Add(HydrateGitAsync(ctx, gitService, paths, ct));
        }

        // 6. Dynamic plugin context menus (selection / background)
        if (ctx.DynamicPluginMenuEntries == null && ctx.Services.GetService<PluginContributionCoordinator>() is { } coordinator)
        {
            tasks.Add(HydrateDynamicPluginMenusAsync(ctx, coordinator, entries, isRemote, isBlankMenu, ct));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task HydrateOpenWithAsync(
        ContextMenuContext ctx,
        IOpenWithAppService openWith,
        IContextMenuService? contextMenuService,
        IArchiveService? archiveService,
        IReadOnlyList<FileSystemEntry> entries,
        string[] paths,
        bool isRemote,
        bool isBlankMenu)
    {
        try
        {
            var topLevelConfigured = await openWith.GetTopLevelAppsAsync().ConfigureAwait(false);
            var submenuConfigured = await openWith.GetSubmenuAppsAsync().ConfigureAwait(false);

            var hasFinder = !OperatingSystem.IsWindows() && topLevelConfigured.Any(a => BuiltInOpenWithActions.IsRevealInFinder(a.BundleId));
            var hasTerminal = topLevelConfigured.Any(a => BuiltInOpenWithActions.IsOpenInTerminal(a.BundleId));
            ctx.BuiltInOpenWithStates = (hasFinder, hasTerminal);

            var finderIconTask = !OperatingSystem.IsWindows()
                ? SafeGetAppIconAsync(openWith, BuiltInOpenWithActions.RevealInFinderBundleId)
                : Task.FromResult<string?>(null);
            var terminalIconTask = SafeGetAppIconAsync(openWith, BuiltInOpenWithActions.OpenInTerminalBundleId);

            // Default app icon group for top-level "打开"
            Task<ContextMenuIconGroup?> defaultGroupTask = Task.FromResult<ContextMenuIconGroup?>(null);
            if (!isBlankMenu && !isRemote && contextMenuService != null && entries.Count > 0)
            {
                var isSingleDirOrArchive = entries.Count == 1
                    && (entries[0].IsDirectory || archiveService?.IsArchiveFile(entries[0].FullPath) == true);
                if (!isSingleDirOrArchive)
                {
                    var localFiles = entries.Where(e => !e.IsDirectory && !e.IsVirtual && !VirtualPath.IsRemotePath(e.FullPath))
                        .Select(e => e.FullPath).ToArray();
                    if (localFiles.Length > 0)
                        defaultGroupTask = SafeGetDefaultIconGroupAsync(contextMenuService, localFiles);
                }
            }

            var blankTargetDirectory = isBlankMenu ? ResolveBlankTargetDirectory(ctx.FileList) : string.Empty;
            var configuredTargets = isBlankMenu
                ? (string.IsNullOrWhiteSpace(blankTargetDirectory) ? [] : new[] { blankTargetDirectory })
                : paths;

            // Top-level configured third-party apps
            var topLevelTasks = new List<Task<ResolvedOpenWithItem?>>();
            var topLevelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in topLevelConfigured)
            {
                if (BuiltInOpenWithActions.IsBuiltIn(app.BundleId)) continue;
                topLevelIds.Add(app.BundleId);
                if (contextMenuService != null && !SafeIsAppInstalled(contextMenuService, app.BundleId)) continue;
                var cfg = app;
                topLevelTasks.Add(ResolveConfiguredAppAsync(openWith, cfg, configuredTargets));
            }

            // Submenu recommended + configured apps
            var submenuTasks = new List<Task<ResolvedOpenWithItem?>>();
            var seenSub = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!isBlankMenu && !isRemote && contextMenuService != null && paths.Length > 0)
            {
                var recommendations = await ResolveRecommendedAppsAsync(contextMenuService, paths).ConfigureAwait(false);
                foreach (var (reg, targetPaths) in recommendations.Values)
                {
                    if (topLevelIds.Contains(reg.BundleIdentifier) || !seenSub.Add(reg.BundleIdentifier))
                        continue;
                    var capturedReg = reg;
                    var capturedTargets = targetPaths.ToArray();
                    submenuTasks.Add(ResolveRegisteredAppAsync(openWith, capturedReg, capturedTargets));
                }
            }
            foreach (var app in submenuConfigured)
            {
                if (BuiltInOpenWithActions.IsBuiltIn(app.BundleId)) continue;
                if (!seenSub.Add(app.BundleId)) continue;
                // Blank menu mirrors FileListViewModel.BuildBackgroundOpenWithSubmenuAsync:
                // only built-in entries are skipped, regardless of platform IsAppInstalled detection.
                if (!isBlankMenu && !isRemote && contextMenuService != null && !SafeIsAppInstalled(contextMenuService, app.BundleId)) continue;
                var cfg = app;
                submenuTasks.Add(ResolveConfiguredAppAsync(openWith, cfg, configuredTargets));
            }

            await Task.WhenAll(
                finderIconTask,
                terminalIconTask,
                defaultGroupTask,
                Task.WhenAll(topLevelTasks),
                Task.WhenAll(submenuTasks)).ConfigureAwait(false);

            ctx.FinderIconBase64 = finderIconTask.Result;
            ctx.TerminalIconBase64 = terminalIconTask.Result;
            ctx.DefaultAppIconGroup = defaultGroupTask.Result;
            ctx.TopLevelOpenWithApps = topLevelTasks.Select(t => t.Result).OfType<ResolvedOpenWithItem>().ToArray();
            ctx.RecommendedOpenWithApps = submenuTasks.Select(t => t.Result).OfType<ResolvedOpenWithItem>().ToArray();
            ctx.OpenWithApps = [.. topLevelConfigured, .. submenuConfigured];
            ctx.OpenWithHydrated = true;
        }
        catch
        {
            ctx.OpenWithHydrated = true;
        }
    }

    private static async Task<ResolvedOpenWithItem?> ResolveConfiguredAppAsync(
        IOpenWithAppService openWith, OpenWithApp app, string[] paths)
    {
        var icon = !string.IsNullOrWhiteSpace(app.IconBase64)
            ? app.IconBase64
            : await SafeGetAppIconAsync(openWith, app.BundleId).ConfigureAwait(false);
        return new ResolvedOpenWithItem(app.DisplayLabel, app.BundleId, icon, paths);
    }

    private static async Task<ResolvedOpenWithItem?> ResolveRegisteredAppAsync(
        IOpenWithAppService openWith, RegisteredApp app, string[] paths)
    {
        var icon = !string.IsNullOrWhiteSpace(app.IconPath)
            ? await SafeGetAppIconByPathAsync(openWith, app.IconPath).ConfigureAwait(false)
            : await SafeGetAppIconAsync(openWith, app.BundleIdentifier).ConfigureAwait(false);
        return new ResolvedOpenWithItem(app.Name, app.BundleIdentifier, icon, paths);
    }

    private static async Task<Dictionary<string, (RegisteredApp App, List<string> Paths)>> ResolveRecommendedAppsAsync(
        IContextMenuService contextMenuService,
        string[] targetPaths)
    {
        var recommendations = new Dictionary<string, (RegisteredApp App, List<string> Paths)>(StringComparer.OrdinalIgnoreCase);
        var groups = targetPaths.Distinct(StringComparer.Ordinal).GroupBy(path =>
        {
            var isDir = Directory.Exists(path);
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return (Ext: ext, IsDir: isDir, UntypedFile: ext.Length == 0 && !isDir ? path : null);
        });
        foreach (var group in groups)
        {
            try
            {
                var apps = await contextMenuService.GetApplicationsForFileAsync(group.First()).ConfigureAwait(false);
                foreach (var app in apps)
                {
                    if (string.IsNullOrWhiteSpace(app.BundleIdentifier)) continue;
                    if (!recommendations.TryGetValue(app.BundleIdentifier, out var match))
                    {
                        match = (app, []);
                        recommendations.Add(app.BundleIdentifier, match);
                    }
                    match.Paths.AddRange(group);
                }
            }
            catch { }
        }
        return recommendations;
    }

    private static bool SafeIsAppInstalled(IContextMenuService svc, string bundleId)
    {
        try { return svc.IsAppInstalled(bundleId); }
        catch { return true; }
    }

    private static async Task<string?> SafeGetAppIconAsync(IOpenWithAppService openWith, string bundleId)
    {
        try { return await openWith.GetAppIconBase64Async(bundleId).ConfigureAwait(false); }
        catch { return null; }
    }

    private static async Task<string?> SafeGetAppIconByPathAsync(IOpenWithAppService openWith, string appPath)
    {
        try { return await openWith.GetAppIconBase64ByPathAsync(appPath).ConfigureAwait(false); }
        catch { return null; }
    }

    private static async Task<ContextMenuIconGroup?> SafeGetDefaultIconGroupAsync(
        IContextMenuService contextMenuService, string[] localFiles)
    {
        try { return await contextMenuService.GetDefaultApplicationIconsAsync(localFiles).ConfigureAwait(false); }
        catch { return null; }
    }

    private static async Task HydrateTagsAsync(ContextMenuContext ctx, IFileTagService tagService, string[] paths, CancellationToken ct)
    {
        try
        {
            var selection = await tagService.GetFileTagSelectionAsync(paths, ct).ConfigureAwait(false);
            ctx.AllTags = selection.Tags;
            var appliedNames = new HashSet<string>(
                selection.Membership.Where(kv => kv.Value > 0).Select(kv => kv.Key),
                StringComparer.OrdinalIgnoreCase);
            ctx.AppliedTagNames = appliedNames;
            ctx.ActiveTagColors = selection.Tags
                .Where(t => appliedNames.Contains(t.Name) && t.ColorId != 0)
                .Select(t => t.ColorHex)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch { }
    }

    private static async Task HydrateGroupsAsync(ContextMenuContext ctx, IPinnedFolderService pinService)
    {
        try { ctx.CustomGroups = await pinService.GetGroupsAsync().ConfigureAwait(false); }
        catch { ctx.CustomGroups = ctx.FileList.CustomGroups; }
    }

    private static async Task HydrateGitAsync(ContextMenuContext ctx, IGitStatusService gitService, string[] paths, CancellationToken ct)
    {
        try { ctx.GitContext = await gitService.GetContextAsync(paths, ct).ConfigureAwait(false); }
        catch { ctx.GitContext = null; }
    }

    public static List<ContextMenuEntry> BuildFileMenu(ContextMenuContext ctx)
    {
        var entries = ResolveEntries(ctx);
        if (entries.Count == 0)
            return BuildBlankMenu(ctx);

        if (ctx.FileList.IsArchiveView || entries.Any(e => ArchivePathHelper.IsArchivePath(e.FullPath)))
            return BuildArchiveFileMenu(ctx, entries);

        if (entries.Any(e => e.IsVirtual || IsNonRemoteVirtualPath(e.FullPath)))
            return BuildVirtualEntryMenu(ctx, entries);

        var primary = ctx.TargetEntry ?? entries[0];
        var paths = entries.Select(e => e.FullPath).ToArray();
        var isMulti = entries.Count > 1;
        var allDirs = entries.All(e => e.IsDirectory);
        var launcher = ctx.Services.GetService<IApplicationLauncherService>();
        var cloudDrive = ctx.FileList.CloudDrive;
        var isRemote = VirtualPath.IsRemotePath(primary.FullPath);
        var cloudSupported = cloudDrive.IsSupported;
        var anyDownloading = cloudSupported && entries.Any(e => !e.IsDirectory && (e.IsCloudDownloading || cloudDrive.IsDownloading(e.FullPath)));
        var anyCloudCopyBlocked = cloudSupported && entries.Any(e => cloudDrive.ShouldBlockAction(e, CloudFileAction.Copy));
        var anyCloudCutBlocked = cloudSupported && entries.Any(e => cloudDrive.ShouldBlockAction(e, CloudFileAction.CutMark));
        var anyCloudDeleteBlocked = cloudSupported && entries.Any(e => cloudDrive.ShouldBlockAction(e, CloudFileAction.Delete));
        var anyCloudRenameBlocked = cloudSupported && entries.Any(e => cloudDrive.ShouldBlockAction(e, CloudFileAction.Rename));
        var anyCloudCompressBlocked = cloudSupported && entries.Any(e => cloudDrive.ShouldBlockAction(e, CloudFileAction.Compress));
        var primaryCloudEditBlocked = cloudSupported && cloudDrive.ShouldBlockAction(primary, CloudFileAction.Edit);
        var items = new List<ContextMenuEntry>();

        // 0. Top quick-action tiles (Edit / Copy / Cut / Delete — exact match with FileListView.Markdown.cs)
        if (CreateTextEditEntry(ctx, primary, isMulti, primaryCloudEditBlocked) is { } editEntry)
        {
            items.Add(editEntry);
        }

        items.Add(new("拷贝", AppIcons.Copy, () =>
        {
            if (anyCloudCopyBlocked) return;
            if (ctx.OnCopy != null)
            {
                ctx.OnCopy(entries);
            }
            else
            {
                var text = string.Join(Environment.NewLine, paths);
                CopyText(ctx.Services, text);
                ToastManager.Show(isMulti ? $"已拷贝 {entries.Count} 个项目" : $"已拷贝 {primary.Name}", "info");
            }
        }, IsDisabled: anyCloudCopyBlocked, Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Copy), IsQuickAction: true));

        items.Add(new("剪切", AppIcons.Cut, () =>
        {
            if (anyCloudCutBlocked) return;
            if (ctx.OnCut != null) ctx.OnCut(entries);
            else ToastManager.Show(isMulti ? $"已剪切 {entries.Count} 个项目" : $"已剪切 {primary.Name}", "info");
        }, IsDisabled: anyCloudCutBlocked, Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Cut), IsQuickAction: true));

        items.Add(new("删除", AppIcons.Delete, () =>
        {
            if (anyCloudDeleteBlocked) return;
            if (ctx.OnDelete != null)
            {
                ctx.OnDelete(entries);
            }
            else if (ctx.Services.GetService<IFileService>() is { } fileService)
            {
                FireAndForget(DeletePathsSafeAsync(fileService, paths, ctx));
            }
        }, IsDisabled: anyCloudDeleteBlocked, IsDanger: false, Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Trash), IsQuickAction: true));

        // 1. Content matches (1:1 FileListViewModel.cs:2968) / Open / Open in New Tab / Open With / Show Package Contents
        if (primary.SearchMatches.Count > 0)
        {
            var matchEntry = primary;
            var searchQuery = ctx.FileList.SearchQuery ?? string.Empty;
            items.Add(new(LocalizationText.Get("content.matches"), null, () =>
                AwContentMatchView.Show(matchEntry, searchQuery)));
        }

        items.Add(new("打开", AppIcons.Open, () =>
        {
            if (anyDownloading) return;
            if (isMulti)
            {
                foreach (var entry in entries)
                    InvokeOpen(ctx, entry, launcher);
            }
            else
            {
                InvokeOpen(ctx, primary, launcher);
            }
        }, IsDisabled: anyDownloading, IconBase64Group: ctx.DefaultAppIconGroup?.Icons, IconGroupHasMore: ctx.DefaultAppIconGroup?.HasMore ?? false));

        var contextDirs = entries.Where(e => e.IsDirectory && !e.IsApplication && e.IconKey != "app-bundle").ToList();
        if (contextDirs.Count > 0)
        {
            items.Add(new("在新页签中打开", null, () =>
            {
                foreach (var dir in contextDirs)
                {
                    if (ctx.OnOpenInNewTab != null) ctx.OnOpenInNewTab(dir.FullPath);
                    else ctx.OnNavigate?.Invoke(dir.FullPath);
                }
            }));
        }

        var openWithSub = BuildOpenWithSubmenu(ctx, entries, primary, launcher);
        if (openWithSub.Count > 0)
            items.Add(new("打开方式", AppIcons.Apps, () => { }, IsDisabled: anyDownloading, SubMenuItems: openWithSub));

        if (!isRemote && primary.IsDirectory && (primary.IsApplication || primary.IconKey == "app-bundle"))
        {
            items.Add(new("显示包内容", AppIcons.Folder, () => ctx.OnNavigate?.Invoke(primary.FullPath)));
        }

        // 1b. iCloud Drive actions (1:1 FileListViewModel.Cloud.cs:BuildCloudContextMenuActions)
        // Strictly never display any "downloading" text/item outside Background Tasks.
        if (!isMulti && cloudSupported && !primary.IsDirectory && !primary.IsVirtual
            && !ctx.FileList.IsArchiveView && !ctx.FileList.IsRemoteView && !isRemote
            && !string.IsNullOrWhiteSpace(primary.FullPath) && Path.IsPathFullyQualified(primary.FullPath)
            && !anyDownloading)
        {
            var isPrimaryCloudOnly = primary.IsCloudOnly || cloudDrive.IsCloudOnly(primary.FullPath);
            if (isPrimaryCloudOnly)
            {
                var targetPath = primary.FullPath;
                items.Add(new(LocalizationText.Get("icloud.download_now"), AppIcons.CloudArrowDown, () =>
                {
                    FireAndForget(cloudDrive.EnsureDownloadedAsync(targetPath));
                }));
            }
            else if (cloudDrive.IsInICloudDrive(primary.FullPath))
            {
                var targetPath = primary.FullPath;
                items.Add(new(LocalizationText.Get("icloud.evict_local"), AppIcons.CloudDismiss, () =>
                {
                    FireAndForget(cloudDrive.EvictAsync(targetPath));
                }));
            }
        }

        items.Add(ContextMenuEntry.Separator());

        // 2. Rename / Move To / Send
        var canBatchRename = AwBatchRenameDialog.CanBatchRename(ctx.FileList, entries);
        var renameDisabled = anyCloudRenameBlocked || (isMulti && !canBatchRename);
        var renameShortcut = ResolveShortcutDisplay(ctx, ShortcutIds.Rename);
        items.Add(new(isMulti ? LocalizationText.Get("重命名 {0} 项…", entries.Count) : LocalizationText.Get("重命名"), AppIcons.Rename, () =>
        {
            if (anyCloudRenameBlocked) return;
            if (isMulti)
            {
                TryInvokeBatchRenameFromMenu(ctx, entries);
            }
            else if (ctx.OnRename != null)
            {
                ctx.OnRename(primary);
            }
            else
            {
                ToastManager.Show(string.IsNullOrEmpty(renameShortcut) ? "可重命名" : $"按 {renameShortcut} 可重命名", "info");
            }
        }, IsDisabled: renameDisabled, Shortcut: renameShortcut));

        var canUseLocalFileTools = !isRemote
            && !primary.IsVirtual
            && !ctx.FileList.IsArchiveView
            && entries.All(e => !e.IsVirtual && !VirtualPath.IsRemotePath(e.FullPath));

        if (canUseLocalFileTools && !ctx.FileList.IsTrashActive && !ctx.FileList.IsBrowseOnly)
        {
            var moveTargets = BuildMoveToSubmenu(ctx, paths);
            if (moveTargets.Count > 0)
                items.Add(new("移动到", null, () => { }, SubMenuItems: moveTargets));

            if (paths.Length > 0 && paths.All(Path.IsPathFullyQualified))
            {
                var sendItems = new List<ContextMenuEntry>();
                var airDrop = ctx.Services.GetService<IAirDropService>();
                if (airDrop?.IsSupported == true)
                {
                    var airDropPaths = paths;
                    sendItems.Add(new(LocalizationText.Get("airdrop.send"), AppIcons.Send, () =>
                    {
                        var owner = ctx.FileList.OwnerWindow ?? App.DesktopLifetime.MainWindow;
                        // Let the context menu close before AppKit presents its sharing sheet.
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            FireAndForget(SendAirDropSafeAsync(airDrop, owner, airDropPaths, ctx.FileList)));
                    }, IconImageSource: AirDropLogoSource.Value));
                }
                var localSend = ctx.Services.GetService<ILocalSendService>();
                if (localSend is { Enabled: true })
                {
                    sendItems.Add(new(Loc("localsend.send_by_ip", "LocalSend（输入 IP…）"), AppIcons.PlugConnected, () =>
                        AwCoreDialogs.ShowLocalSendDialog(localSend, paths),
                        IconImageSource: LocalSendLogoSource.Value));
                }
                if (sendItems.Count > 0)
                    items.Add(new(LocalizationText.Get("发送"), AppIcons.Send, () => { }, SubMenuItems: sendItems));
            }
        }

        items.Add(ContextMenuEntry.Separator());

        // 3. Plugins + Archive (Extract or Compress)
        var pluginEntries = BuildPluginMenuEntries(ctx, entries);
        if (pluginEntries.Count > 0)
            items.AddRange(pluginEntries);

        if (!isRemote)
        {
            var archiveService = ctx.Services.GetService<IArchiveService>();
            var isArchive = !isMulti
                && !primary.IsDirectory
                && !primary.IsVirtual
                && Path.IsPathFullyQualified(primary.FullPath)
                && (archiveService?.IsArchiveFile(primary.FullPath) == true || IsArchiveExtension(primary.Extension));
            if (isArchive)
            {
                var archiveName = ArchiveExtractionPathHelper.GetArchiveFolderName(primary.FullPath);
                var archiveEntry = primary;
                var snapshotPath = ctx.FileList.CurrentPath;
                items.Add(new(LocalizationText.Get("解压"), AppIcons.Compress, () => { }, SubMenuItems:
                [
                    new(LocalizationText.Get("解压到当前文件夹"), AppIcons.Folder, () =>
                        FireAndForget(ctx.FileList.ExtractArchiveFileAsync(
                            archiveEntry, ArchiveExtractionMode.CurrentFolder, pickDestination: false, expectedCurrentPath: snapshotPath))),
                    new(LocalizationText.Get("解压到 {0}", archiveName), AppIcons.NewFolder, () =>
                        FireAndForget(ctx.FileList.ExtractArchiveFileAsync(
                            archiveEntry, ArchiveExtractionMode.NamedFolder, pickDestination: false, expectedCurrentPath: snapshotPath))),
                    new(Loc("archive.smart_extract", "智能解压"), null, () =>
                        FireAndForget(ctx.FileList.ExtractArchiveFileAsync(
                            archiveEntry, ArchiveExtractionMode.Smart, pickDestination: false, expectedCurrentPath: snapshotPath))),
                    new(Loc("archive.extract_elsewhere", "解压到其他位置…"), null, () =>
                        FireAndForget(ctx.FileList.ExtractArchiveFileAsync(
                            archiveEntry, ArchiveExtractionMode.Smart, pickDestination: true, expectedCurrentPath: snapshotPath)))
                ]));
            }
            else
            {
                var capturedEntries = entries.ToArray();
                var snapshotPath = ctx.FileList.CurrentPath;
                var fileList = ctx.FileList;
                var compressDisabled = anyCloudCompressBlocked || anyDownloading || fileList.IsBrowseOnly;
                items.Add(new(LocalizationText.Get("压缩"), AppIcons.Compress, () =>
                {
                    if (compressDisabled) return;
                    fileList.RequestCompressForEntries(capturedEntries, expectedCurrentPath: snapshotPath);
                }, IsDisabled: compressDisabled));
            }
        }

        items.Add(ContextMenuEntry.Separator());

        // 4. Copy Path
        items.Add(new("复制路径", AppIcons.CopyPath, () =>
        {
            if (ctx.OnCopyPath != null)
            {
                ctx.OnCopyPath(entries);
            }
            else
            {
                CopyPathWithFeedback(
                    ctx.Services,
                    string.Join(Environment.NewLine, paths),
                    isMulti ? $"已复制 {entries.Count} 条路径" : "已复制完整路径");
            }
        }, Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.CopyPath)));

        // 5. System Integration & Top-level configured Open With apps
        if (!isRemote && launcher != null)
        {
            var hasTopItems = (!OperatingSystem.IsWindows() && ctx.BuiltInOpenWithStates.RevealInFinder)
                || (DistributionChannel.SupportsSystemIntegration && ctx.BuiltInOpenWithStates.OpenInTerminal)
                || (ctx.TopLevelOpenWithApps is { Count: > 0 });
            if (hasTopItems)
                items.Add(ContextMenuEntry.Separator());
            if (!OperatingSystem.IsWindows() && ctx.BuiltInOpenWithStates.RevealInFinder)
            {
                items.Add(new(LocalizationText.Get(BuiltInOpenWithActions.RevealInFinderLabel), AppIcons.Finder, () =>
                    FireAndForget(launcher.RevealInFinderAsync(paths)),
                    IconBase64: ctx.FinderIconBase64));
            }
            if (DistributionChannel.SupportsSystemIntegration && ctx.BuiltInOpenWithStates.OpenInTerminal)
            {
                items.Add(new(OperatingSystem.IsWindows() ? BuiltInOpenWithActions.WindowsTerminalLabel : LocalizationText.Get(BuiltInOpenWithActions.OpenInTerminalLabel), AppIcons.Terminal, () =>
                {
                    var dir = primary.IsDirectory ? primary.FullPath : (Path.GetDirectoryName(primary.FullPath) ?? primary.FullPath);
                    FireAndForget(launcher.OpenInTerminalAsync(dir));
                }, IconBase64: ctx.TerminalIconBase64));
            }
            if (ctx.TopLevelOpenWithApps is { Count: > 0 })
            {
                foreach (var app in ctx.TopLevelOpenWithApps)
                {
                    var bundleId = app.BundleId;
                    var targets = app.TargetPaths.Count > 0 ? app.TargetPaths : paths;
                    items.Add(new(LocalizationText.Get("在 {0} 中打开", app.Label), AppIcons.Open, () =>
                        FireAndForget(launcher.OpenFilesWithAppAsync(targets, bundleId)),
                        IconBase64: app.IconBase64));
                }
            }
        }

        // 6. Pin / Tags (submenu only, NO inline 7 color dots row) / Git
        if (!isRemote && primary.IsDirectory)
        {
            items.Add(ContextMenuEntry.Separator());
            var isPinned = ctx.FileList.PinnedFolders.Any(p => string.Equals(p.FolderPath, primary.FullPath, StringComparison.OrdinalIgnoreCase));
            items.Add(new(isPinned ? "取消固定" : "固定到常用位置", AppIcons.Pin, () =>
            {
                var pinService = ctx.Services.GetService<IPinnedFolderService>();
                if (isPinned)
                {
                    if (pinService != null)
                        FireAndForget(UnpinFolderSafeAsync(pinService, primary.FullPath, primary.Name));
                }
                else if (ctx.OnPinToGroup != null)
                {
                    ctx.OnPinToGroup(primary.FullPath, null);
                }
                else
                {
                    PinFolderSafe(pinService, primary.FullPath, primary.Name, 0);
                }
            }));
        }

        if (!isRemote && !ctx.FileList.IsArchiveView)
        {
            var tagService = ctx.Services.GetService<IFileTagService>();
            var tagSubmenu = BuildTagsSubmenu(ctx, tagService, paths);
            if (tagSubmenu.Count > 0)
                items.Add(new("标签", AppIcons.Tag, () => { }, SubMenuItems: tagSubmenu));

            if (ctx.GitContext is { } gitCtx)
            {
                var gitSubmenu = BuildGitSubmenu(ctx, gitCtx);
                if (gitSubmenu.Count > 0)
                    items.Add(new("Git", AppIcons.GitBranch, () => { }, SubMenuItems: gitSubmenu));
            }
        }

        // 7. Info
        items.Add(ContextMenuEntry.Separator());
        items.Add(new("查看文件信息", AppIcons.Info, () => ctx.OnShowInfo?.Invoke(primary), Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Info)));

        return items;
    }

    public static List<ContextMenuEntry> BuildBlankMenu(ContextMenuContext ctx)
    {
        var vm = ctx.FileList;
        if (vm.IsTrashActive)
            return BuildTrashBlankMenu(ctx);
        if (vm.IsArchiveView || ArchivePathHelper.IsArchivePath(vm.CurrentPath))
            return BuildArchiveBlankMenu(ctx);
        if (vm.IsAiView || AiPathHelper.IsAiPath(vm.CurrentPath))
            return [];
        if (vm.IsTagView || TagPathHelper.IsTagPath(vm.CurrentPath))
            return BuildTagBlankMenu(ctx);
        if (vm.IsHomePage
            || vm.IsSettingsPage
            || vm.IsDiskManagementPage
            || vm.IsNetworkPage
            || vm.IsGitWorkspacePage
            || vm.IsPluginPage
            || IsNonRemoteVirtualPath(vm.CurrentPath))
            return [];

        var newSub = new List<ContextMenuEntry>
        {
            new("新建文件夹", AppIcons.NewFolder, () => ctx.OnNewFolder?.Invoke(),
                Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.NewFolder),
                IconImageSource: GetNewItemIcon(null))
        };
        var fileTemplates = BuildNewFileSubmenu(ctx);
        if (fileTemplates.Count > 0)
            newSub.AddRange(fileTemplates);

        var items = new List<ContextMenuEntry>
        {
            new("粘贴", AppIcons.Paste, () => ctx.OnPaste?.Invoke(), IsDisabled: !ctx.HasClipboardItems, Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Paste), IsQuickAction: true),
            new("新建", AppIcons.Plus, () => { }, SubMenuItems: newSub),
            ContextMenuEntry.Separator(),
            new("刷新", AppIcons.Refresh, () =>
            {
                if (ctx.OnRefresh != null) ctx.OnRefresh();
                else FireAndForget(ctx.FileList.RefreshAsync());
            }, Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Refresh))
        };

        var currentPath = ResolveBlankTargetDirectory(ctx.FileList);
        var bgPluginEntries = BuildBackgroundPluginMenuEntries(ctx, currentPath);
        if (bgPluginEntries.Count > 0)
        {
            items.Add(ContextMenuEntry.Separator());
            items.AddRange(bgPluginEntries);
        }

        var launcher = ctx.Services.GetService<IApplicationLauncherService>();
        if (launcher != null && !string.IsNullOrWhiteSpace(currentPath))
        {
            var showTopLevelTerminal = DistributionChannel.SupportsSystemIntegration && ctx.BuiltInOpenWithStates.OpenInTerminal;
            if (showTopLevelTerminal)
            {
                items.Add(ContextMenuEntry.Separator());
                items.Add(new(OperatingSystem.IsWindows() ? BuiltInOpenWithActions.WindowsTerminalLabel : LocalizationText.Get(BuiltInOpenWithActions.OpenInTerminalLabel), AppIcons.Terminal, () =>
                    FireAndForget(launcher.OpenInTerminalAsync(currentPath)),
                    IconBase64: ctx.TerminalIconBase64));
            }
            if (ctx.TopLevelOpenWithApps is { Count: > 0 })
            {
                if (!showTopLevelTerminal)
                    items.Add(ContextMenuEntry.Separator());
                foreach (var app in ctx.TopLevelOpenWithApps)
                {
                    var bundleId = app.BundleId;
                    items.Add(new(LocalizationText.Get("在 {0} 中打开", app.Label), AppIcons.Open, () =>
                        FireAndForget(launcher.OpenFileWithAppAsync(currentPath, bundleId)),
                        IconBase64: app.IconBase64));
                }
            }
            var bgOpenWith = BuildBackgroundOpenWithSubmenu(ctx, currentPath, launcher);
            if (bgOpenWith.Count > 0)
            {
                items.Add(ContextMenuEntry.Separator());
                items.Add(new(LocalizationText.Get("打开方式"), AppIcons.Apps, () => { }, SubMenuItems: bgOpenWith));
            }
        }

        items.Add(ContextMenuEntry.Separator());
        items.Add(new("复制路径", AppIcons.CopyPath, () =>
        {
            CopyPathWithFeedback(ctx.Services, currentPath, "已复制完整路径");
        }, Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.CopyPath)));

        if (ctx.GitContext is { } gitCtx)
        {
            var gitSubmenu = BuildGitSubmenu(ctx, gitCtx);
            if (gitSubmenu.Count > 0)
            {
                items.Add(ContextMenuEntry.Separator());
                items.Add(new("Git", AppIcons.GitBranch, () => { }, SubMenuItems: gitSubmenu));
            }
        }

        return items;
    }

    public static List<ContextMenuEntry> BuildTabMenu(
        int tabIndex,
        int tabCount,
        Action onNewTab,
        Action onDuplicateTab,
        Action onCloseTab,
        Action onCloseOtherTabs,
        Action? onCloseTabsToRight = null,
        Action? onPinTab = null,
        bool isPinned = false,
        Action? onMoveToGroup = null,
        Action? onCloseTabsToLeft = null,
        IReadOnlyList<(string Name, Action Select)>? moveToGroupTargets = null,
        Action? onRemoveFromGroup = null,
        Action? onToggleVerticalTabs = null,
        bool verticalTabsEnabled = false,
        Func<string, string?>? shortcutDisplayResolver = null)
    {
        var items = new List<ContextMenuEntry>
        {
            new("在右侧新建页签", AppIcons.TabAdd, onNewTab, Shortcut: ResolveShortcutDisplay(shortcutDisplayResolver, ShortcutIds.NewTab)),
            ContextMenuEntry.Separator(),
            new("关闭左侧页签", null, onCloseTabsToLeft ?? (() => { }), IsDisabled: onCloseTabsToLeft == null || tabIndex <= 0),
            new("关闭右侧页签", null, onCloseTabsToRight ?? (() => { }), IsDisabled: onCloseTabsToRight == null || tabIndex >= tabCount - 1),
            new("关闭其他页签", AppIcons.Close, onCloseOtherTabs, IsDisabled: tabCount <= 1),
            ContextMenuEntry.Separator()
        };

        if (onMoveToGroup != null)
            items.Add(new("创建工作组", AppIcons.TabGroup, onMoveToGroup));

        if (moveToGroupTargets != null)
        {
            var groupSub = moveToGroupTargets.Select(g => new ContextMenuEntry(g.Name, null, g.Select)).ToList();
            items.Add(new("移至工作组", null, () => { }, IsDisabled: groupSub.Count == 0, SubMenuItems: groupSub));
        }

        if (onRemoveFromGroup != null)
            items.Add(new("移出工作组", null, onRemoveFromGroup));

        if (onPinTab != null)
            items.Add(new(isPinned ? "取消固定页签" : "固定页签", isPinned ? AppIcons.PinOff : AppIcons.Pin, onPinTab));

        if (onToggleVerticalTabs != null)
        {
            items.Add(ContextMenuEntry.Separator());
            items.Add(new(verticalTabsEnabled ? "切换水平页签" : "切换垂直页签", AppIcons.PanelLeft, onToggleVerticalTabs));
        }

        if (onCloseTabsToLeft == null)
        {
            items.Add(ContextMenuEntry.Separator());
            items.Add(new("复制页签", null, onDuplicateTab));
            items.Add(new("关闭页签", AppIcons.Close, onCloseTab, IsDisabled: tabCount <= 1, Shortcut: ResolveShortcutDisplay(shortcutDisplayResolver, ShortcutIds.CloseTab)));
        }

        return items;
    }

    public static List<ContextMenuEntry> BuildTabGroupMenu(
        string groupName,
        bool isCollapsed,
        Action onRename,
        Action onToggleCollapse,
        Action onNewTabInGroup,
        Action onUngroup,
        Action onCloseGroup,
        Action? onSavePreset = null)
    {
        var items = new List<ContextMenuEntry>();
        if (onSavePreset == null)
            items.Add(new(isCollapsed ? "展开分组" : "收起分组", isCollapsed ? AppIcons.ChevronDown : AppIcons.ChevronUp, onToggleCollapse));
        items.Add(new("重命名", AppIcons.Rename, onRename));
        items.Add(new("在组内新建页签", AppIcons.TabAdd, onNewTabInGroup));
        if (onSavePreset != null)
            items.Add(new("保存为工作组预设", AppIcons.Save, onSavePreset));
        items.Add(ContextMenuEntry.Separator());
        items.Add(new("取消分组", null, onUngroup));
        items.Add(new("关闭工作组", AppIcons.Close, onCloseGroup, IsDanger: true));
        return items;
    }

    public static List<ContextMenuEntry> BuildColumnHeaderMenu(
        IReadOnlySet<string> hiddenColumns,
        Action<string, bool> onToggleColumn,
        SortField? currentSort = null,
        bool sortAscending = true,
        Action<SortField, bool>? onSortChanged = null)
    {
        var cols = new (string Key, string Label)[]
        {
            ("Modified", "修改日期"),
            ("Size", "大小"),
            ("Type", "种类"),
            ("Created", "创建时间"),
            ("Extension", "扩展名")
        };

        var items = new List<ContextMenuEntry>();
        foreach (var (key, label) in cols)
        {
            var isVisible = !hiddenColumns.Contains(key);
            var capturedKey = key;
            var nextVisible = !isVisible;
            items.Add(new(label, null, () => onToggleColumn(capturedKey, nextVisible), IsChecked: isVisible));
        }

        if (onSortChanged != null && currentSort.HasValue)
        {
            items.Add(ContextMenuEntry.Separator());
            items.Add(new("按名称排序", null, () => onSortChanged(SortField.Name, sortAscending), IsChecked: currentSort == SortField.Name));
            items.Add(new("按修改日期排序", null, () => onSortChanged(SortField.Modified, sortAscending), IsChecked: currentSort == SortField.Modified));
            items.Add(new("按大小排序", null, () => onSortChanged(SortField.Size, sortAscending), IsChecked: currentSort == SortField.Size));
            items.Add(new("按种类排序", null, () => onSortChanged(SortField.Type, sortAscending), IsChecked: currentSort == SortField.Type));
            items.Add(ContextMenuEntry.Separator());
            items.Add(new("升序", AppIcons.SortAsc, () => onSortChanged(currentSort.Value, true), IsChecked: sortAscending));
            items.Add(new("降序", AppIcons.SortDesc, () => onSortChanged(currentSort.Value, false), IsChecked: !sortAscending));
        }

        return items;
    }

    public static List<ContextMenuEntry> BuildSidebarMenu(
        string kind,
        string pathOrId,
        Action<string> onOpenInNewTab,
        Action<string>? onOpenInTerminal = null,
        Action<string>? onRevealInFinder = null,
        Action<string>? onUnpin = null,
        Action<string>? onEject = null,
        Action? onCreateCustomGroup = null,
        Action<string>? onRenameCustomGroup = null,
        Action<string>? onDeleteCustomGroup = null,
        string? finderIconBase64 = null,
        string? terminalIconBase64 = null)
    {
        var items = new List<ContextMenuEntry>();

        if (kind == "custom_group")
        {
            if (onCreateCustomGroup != null)
                items.Add(new("新建自定义分组", AppIcons.Plus, onCreateCustomGroup));
            if (onRenameCustomGroup != null)
                items.Add(new("重命名分组", AppIcons.Edit, () => onRenameCustomGroup(pathOrId)));
            if (onDeleteCustomGroup != null)
            {
                items.Add(ContextMenuEntry.Separator());
                items.Add(new("删除分组", AppIcons.Delete, () => onDeleteCustomGroup(pathOrId), IsDanger: true));
            }
            return items;
        }

        if (kind is "pin" or "folder" or "mount")
        {
            items.Add(new("在新页签中打开", AppIcons.Plus, () => onOpenInNewTab(pathOrId)));
            if (onOpenInTerminal != null)
                items.Add(new("在终端中打开", AppIcons.Terminal, () => onOpenInTerminal(pathOrId), IconBase64: terminalIconBase64));
            if (onRevealInFinder != null)
                items.Add(new("在 Finder 中显示", AppIcons.Finder, () => onRevealInFinder(pathOrId), IconBase64: finderIconBase64));

            if (kind == "mount" && onEject != null)
            {
                items.Add(ContextMenuEntry.Separator());
                items.Add(new("推出", AppIcons.Eject, () => onEject(pathOrId)));
            }
            else if (kind == "pin" && onUnpin != null)
            {
                items.Add(ContextMenuEntry.Separator());
                items.Add(new("取消固定", AppIcons.PinOff, () => onUnpin(pathOrId), IsDanger: true));
            }
        }

        return items;
    }

    private static List<ContextMenuEntry> BuildOpenWithSubmenu(
        ContextMenuContext ctx,
        IReadOnlyList<FileSystemEntry> entries,
        FileSystemEntry primary,
        IApplicationLauncherService? launcher)
    {
        var paths = entries.Select(e => e.FullPath).ToArray();
        var sub = new List<ContextMenuEntry>();
        var isRemote = VirtualPath.IsRemotePath(primary.FullPath);
        var cloudDrive = ctx.FileList.CloudDrive;
        var isPrimaryDownloading = cloudDrive.IsSupported && !primary.IsDirectory
            && (primary.IsCloudDownloading || cloudDrive.IsDownloading(primary.FullPath));

        Action WrapOpenWith(string bundleId, IReadOnlyList<string> targets) => () =>
        {
            if (launcher == null || isPrimaryDownloading) return;
            if (isRemote && !primary.IsDirectory)
            {
                var remoteEdits = ctx.Services.GetService<IRemoteFileEditService>();
                if (remoteEdits == null) return;
                FireAndForget(OpenRemoteWithAppAsync(remoteEdits, launcher, primary, bundleId));
                return;
            }
            if (cloudDrive.IsSupported && !primary.IsDirectory && targets.Count == 1
                && (primary.IsCloudOnly || cloudDrive.IsCloudOnly(primary.FullPath)))
            {
                var targetPath = primary.FullPath;
                FireAndForget(cloudDrive.EnsureDownloadedAsync(targetPath, onReady: () => launcher.OpenFilesWithAppAsync(targets, bundleId)));
                return;
            }
            FireAndForget(launcher.OpenFilesWithAppAsync(targets, bundleId));
        };

        if (ctx.RecommendedOpenWithApps is { Count: > 0 })
        {
            foreach (var app in ctx.RecommendedOpenWithApps)
            {
                var bundleId = app.BundleId;
                var targets = app.TargetPaths.Count > 0 ? app.TargetPaths : paths;
                sub.Add(new(app.Label, AppIcons.Open, WrapOpenWith(bundleId, targets), IsDisabled: isPrimaryDownloading, IconBase64: app.IconBase64));
            }
        }
        else if (ctx.OpenWithApps is { Count: > 0 } || ctx.InstalledApps is { Count: > 0 })
        {
            var addedBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (ctx.OpenWithApps is { Count: > 0 })
            {
                foreach (var app in ctx.OpenWithApps.OrderBy(a => a.SortOrder))
                {
                    if (BuiltInOpenWithActions.IsBuiltIn(app.BundleId)) continue;
                    if (!addedBundles.Add(app.BundleId)) continue;
                    var bundleId = app.BundleId;
                    sub.Add(new(app.DisplayLabel, AppIcons.Open, WrapOpenWith(bundleId, paths), IsDisabled: isPrimaryDownloading, IconBase64: app.IconBase64));
                }
            }
            if (ctx.InstalledApps is { Count: > 0 })
            {
                foreach (var app in ctx.InstalledApps.Take(16))
                {
                    if (string.IsNullOrWhiteSpace(app.BundleId) || !addedBundles.Add(app.BundleId)) continue;
                    var bundleId = app.BundleId;
                    sub.Add(new(app.Name, AppIcons.Open, WrapOpenWith(bundleId, paths), IsDisabled: isPrimaryDownloading, IconBase64: app.IconBase64));
                }
            }
        }

        // Disabled built-in Open With actions fall into the submenu (matches FileListViewModel.cs:3221-3235)
        if (!isRemote && launcher != null && ctx.OpenWithHydrated)
        {
            if (!OperatingSystem.IsWindows() && !ctx.BuiltInOpenWithStates.RevealInFinder)
            {
                sub.Add(new(LocalizationText.Get(BuiltInOpenWithActions.RevealInFinderLabel), AppIcons.Finder, () =>
                    FireAndForget(launcher.RevealInFinderAsync(paths)),
                    IconBase64: ctx.FinderIconBase64));
            }
            if (DistributionChannel.SupportsSystemIntegration && !ctx.BuiltInOpenWithStates.OpenInTerminal)
            {
                var dir = primary.IsDirectory ? primary.FullPath : (Path.GetDirectoryName(primary.FullPath) ?? primary.FullPath);
                sub.Add(new(OperatingSystem.IsWindows() ? BuiltInOpenWithActions.WindowsTerminalLabel : LocalizationText.Get(BuiltInOpenWithActions.OpenInTerminalLabel), AppIcons.Terminal, () =>
                    FireAndForget(launcher.OpenInTerminalAsync(dir)),
                    IconBase64: ctx.TerminalIconBase64));
            }
        }

        if (sub.Count == 0 && !ctx.OpenWithHydrated && ctx.Services.GetService<IOpenWithAppService>() != null)
        {
            sub.Add(new(LocalizationText.Get("正在加载…"), null, () => { }, IsDisabled: true));
        }

        return sub;
    }

    private static List<ContextMenuEntry> BuildBackgroundOpenWithSubmenu(
        ContextMenuContext ctx,
        string currentPath,
        IApplicationLauncherService launcher)
    {
        var sub = new List<ContextMenuEntry>();
        if (ctx.RecommendedOpenWithApps is { Count: > 0 })
        {
            foreach (var app in ctx.RecommendedOpenWithApps)
            {
                var bundleId = app.BundleId;
                var targetDir = !string.IsNullOrWhiteSpace(currentPath)
                    ? currentPath
                    : (app.TargetPaths.Count > 0 ? app.TargetPaths[0] : string.Empty);
                sub.Add(new(app.Label, AppIcons.Open, () =>
                    FireAndForget(launcher.OpenFileWithAppAsync(targetDir, bundleId)),
                    IconBase64: app.IconBase64));
            }
        }
        else if (!ctx.OpenWithHydrated && ctx.OpenWithApps is { Count: > 0 })
        {
            var addedBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in ctx.OpenWithApps.OrderBy(a => a.SortOrder))
            {
                if (app.IsTopLevel || BuiltInOpenWithActions.IsBuiltIn(app.BundleId)) continue;
                if (!addedBundles.Add(app.BundleId)) continue;
                var bundleId = app.BundleId;
                sub.Add(new(app.DisplayLabel, AppIcons.Open, () =>
                    FireAndForget(launcher.OpenFileWithAppAsync(currentPath, bundleId)),
                    IconBase64: app.IconBase64));
            }
        }
        if (DistributionChannel.SupportsSystemIntegration && ctx.OpenWithHydrated && !ctx.BuiltInOpenWithStates.OpenInTerminal)
        {
            sub.Add(new(OperatingSystem.IsWindows() ? BuiltInOpenWithActions.WindowsTerminalLabel : LocalizationText.Get(BuiltInOpenWithActions.OpenInTerminalLabel), AppIcons.Terminal, () =>
                FireAndForget(launcher.OpenInTerminalAsync(currentPath)),
                IconBase64: ctx.TerminalIconBase64));
        }
        if (sub.Count == 0 && !ctx.OpenWithHydrated && ctx.Services.GetService<IOpenWithAppService>() != null)
        {
            sub.Add(new(LocalizationText.Get("正在加载…"), null, () => { }, IsDisabled: true));
        }
        return sub;
    }

    private static List<ContextMenuEntry> BuildMoveToSubmenu(ContextMenuContext ctx, string[] paths)
    {
        var fileService = ctx.Services.GetService<IFileService>();
        var destinations = new List<(string Label, string Dir)>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        void AddTarget(string label, string dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            var normTarget = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (destinations.Any(d => string.Equals(d.Dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normTarget, StringComparison.OrdinalIgnoreCase))) return;
            if (!CanMovePathsTo(paths, normTarget)) return;
            destinations.Add((label, normTarget));
        }

        foreach (var pin in ctx.FileList.PinnedFolders)
            AddTarget(string.IsNullOrWhiteSpace(pin.DisplayName) ? Path.GetFileName(pin.FolderPath.TrimEnd('/')) : pin.DisplayName, pin.FolderPath);
        AddTarget("桌面", Path.Combine(home, "Desktop"));
        AddTarget("文稿", Path.Combine(home, "Documents"));
        AddTarget("下载", Path.Combine(home, "Downloads"));

        var sub = new List<ContextMenuEntry>();
        foreach (var (label, dir) in destinations)
        {
            var targetDir = dir;
            var targetLabel = label;
            sub.Add(new(targetLabel, AppIcons.Folder, () =>
            {
                if (fileService == null) return;
                FireAndForget(MovePathsSafeAsync(fileService, paths, targetDir, targetLabel, ctx));
            }));
        }
        return sub;
    }

    private static bool CanMovePathsTo(string[] sourcePaths, string normalizedTarget)
    {
        for (var i = 0; i < sourcePaths.Length; i++)
        {
            var raw = sourcePaths[i];
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var normalizedSource = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normalizedSource, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                return false;
            var sourceParent = (Path.GetDirectoryName(normalizedSource) ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(sourceParent, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                return false;
            if (Directory.Exists(normalizedSource)
                && normalizedTarget.StartsWith(normalizedSource + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static bool IsArchiveExtension(string ext) => ext.ToLowerInvariant() is
        ".zip" or ".tar" or ".gz" or ".tgz" or ".7z" or ".rar";

    private static async Task MovePathsSafeAsync(IFileService fileService, string[] paths, string targetDir, string label, ContextMenuContext ctx)
    {
        try
        {
            foreach (var p in paths)
            {
                var name = Path.GetFileName(p.TrimEnd('/'));
                if (string.IsNullOrEmpty(name)) continue;
                var srcDir = Path.GetDirectoryName(p.TrimEnd('/')) ?? "";
                if (!string.Equals(srcDir.TrimEnd('/'), targetDir.TrimEnd('/'), StringComparison.Ordinal))
                    await fileService.MoveAsync(p, targetDir).ConfigureAwait(false);
            }
            ToastManager.Show($"已移动到 {label}", "success");
            if (ctx.OnRefresh != null) ctx.OnRefresh();
            else await ctx.FileList.RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"移动失败：{ex.Message}", "error");
        }
    }

    private static bool IsNonRemoteVirtualPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        return ArchivePathHelper.IsArchivePath(path)
            || AiPathHelper.IsAiPath(path)
            || TagPathHelper.IsTagPath(path)
            || VirtualPath.IsHomePath(path)
            || VirtualPath.IsPluginPath(path)
            || string.Equals(path, VirtualPath.Disks, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, VirtualPath.Network, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, VirtualPath.Git, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, VirtualPath.Settings, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, VirtualPath.SystemTrash, StringComparison.OrdinalIgnoreCase);
    }

    private static List<ContextMenuEntry> BuildVirtualEntryMenu(
        ContextMenuContext ctx,
        IReadOnlyList<FileSystemEntry> entries)
    {
        var vm = ctx.FileList;
        if (vm.IsBrowseOnly || entries.Count == 0)
            return [];

        var primary = ctx.TargetEntry ?? entries[0];
        var snapshotPath = vm.CurrentPath;

        bool IsStillCurrent()
            => !vm.IsDisposed
               && !vm.IsBrowseOnly
               && string.Equals(vm.CurrentPath, snapshotPath, StringComparison.Ordinal);

        var items = new List<ContextMenuEntry>
        {
            new(
                LocalizationText.Get("打开"),
                AppIcons.Open,
                () =>
                {
                    if (!IsStillCurrent()) return;
                    if (ctx.OnOpenFile != null) ctx.OnOpenFile(primary);
                    else FireAndForget(vm.OpenEntryAsync(primary));
                })
        };

        if (entries.Count == 1 && primary.IsVirtual && string.Equals(primary.VirtualFolderType, "face", StringComparison.Ordinal))
        {
            items.Add(new(
                LocalizationText.Get("重命名"),
                AppIcons.Rename,
                () =>
                {
                    if (!IsStillCurrent()) return;
                    if (ctx.OnRename != null) ctx.OnRename(primary);
                    else vm.RequestRename(primary);
                }));
        }

        return items;
    }

    private static List<ContextMenuEntry> BuildArchiveFileMenu(
        ContextMenuContext ctx,
        IReadOnlyList<FileSystemEntry> entries)
    {
        var vm = ctx.FileList;
        if (vm.IsBrowseOnly || !vm.IsArchiveView || string.IsNullOrWhiteSpace(vm.CurrentArchivePath))
            return [];

        var snapshotPath = vm.CurrentPath;
        var snapshotArchivePath = vm.CurrentArchivePath;

        var archiveEntries = entries
            .Where(e => !e.IsVirtual
                && ArchivePathHelper.IsArchivePath(e.FullPath)
                && string.Equals(ArchivePathHelper.Parse(e.FullPath).archivePath, snapshotArchivePath, StringComparison.Ordinal))
            .ToArray();
        if (archiveEntries.Length == 0)
            return [];

        var primary = ctx.TargetEntry is { } target
            && archiveEntries.Any(e => string.Equals(e.FullPath, target.FullPath, StringComparison.Ordinal))
            ? target
            : archiveEntries[0];

        bool IsSameArchiveContext(bool requireWritable = false)
            => !vm.IsDisposed
               && !vm.IsBrowseOnly
               && vm.IsArchiveView
               && string.Equals(vm.CurrentArchivePath, snapshotArchivePath, StringComparison.Ordinal)
               && string.Equals(vm.CurrentPath, snapshotPath, StringComparison.Ordinal)
               && (!requireWritable || vm.CanModifyArchive);

        var items = new List<ContextMenuEntry>
        {
            new(
                LocalizationText.Get("打开"),
                AppIcons.Open,
                () =>
                {
                    if (!IsSameArchiveContext()) return;
                    if (archiveEntries.Length == 1 && ctx.OnOpenFile != null)
                        ctx.OnOpenFile(primary);
                    else
                        FireAndForget(vm.OpenEntriesAsync(archiveEntries));
                })
        };

        if (!primary.IsDirectory && archiveEntries.Length == 1)
        {
            items.Add(new(
                LocalizationText.Get("archive.extract_item"),
                AppIcons.Extract,
                () =>
                {
                    if (!IsSameArchiveContext()) return;
                    FireAndForget(vm.ExtractArchiveItemAsync(primary));
                }));
        }

        if (archiveEntries.Length > 1 || primary.IsDirectory)
        {
            items.Add(new(
                LocalizationText.Get("archive.extract_selected"),
                AppIcons.Extract,
                () =>
                {
                    if (!IsSameArchiveContext()) return;
                    FireAndForget(vm.ExtractArchiveSelectionAsync(archiveEntries));
                }));
        }

        if (vm.CanModifyArchive)
        {
            if (CreateTextEditEntry(
                    ctx,
                    primary,
                    isMulti: archiveEntries.Length > 1,
                    isCloudEditBlocked: false,
                    canExecute: () => IsSameArchiveContext(requireWritable: true)) is { } editEntry)
            {
                items.Add(editEntry);
            }

            items.Add(new(
                LocalizationText.Get("拷贝"),
                AppIcons.Copy,
                () =>
                {
                    if (!IsSameArchiveContext(requireWritable: true)) return;
                    if (ctx.OnCopy != null)
                    {
                        ctx.OnCopy(archiveEntries);
                    }
                    else
                    {
                        SyncSelectionForArchiveAction(vm, archiveEntries);
                        FireAndForget(vm.CopySelectedAsync());
                    }
                },
                Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Copy),
                IsQuickAction: true));

            var hasPasteable = ctx.HasClipboardItems || vm.HasPasteableContent;
            items.Add(new(
                LocalizationText.Get("粘贴"),
                AppIcons.Paste,
                () =>
                {
                    if (!IsSameArchiveContext(requireWritable: true)) return;
                    if (ctx.OnPaste != null)
                        ctx.OnPaste();
                    else
                        FireAndForget(vm.PasteAsync());
                },
                IsDisabled: !hasPasteable,
                Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Paste),
                IsQuickAction: true));

            items.Add(new(
                LocalizationText.Get("ui.006"),
                AppIcons.Delete,
                () =>
                {
                    if (!IsSameArchiveContext(requireWritable: true)) return;
                    if (ctx.OnDelete != null)
                        ctx.OnDelete(archiveEntries);
                    else
                        FireAndForget(vm.RequestDeleteEntriesAsync(archiveEntries));
                },
                Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Trash),
                IsQuickAction: true));
        }

        return items;
    }

    private static List<ContextMenuEntry> BuildArchiveBlankMenu(ContextMenuContext ctx)
    {
        var vm = ctx.FileList;
        if (vm.IsBrowseOnly || !vm.IsArchiveView || string.IsNullOrWhiteSpace(vm.CurrentArchivePath))
            return [];

        var snapshotPath = vm.CurrentPath;
        var snapshotArchivePath = vm.CurrentArchivePath;

        bool IsSameArchiveContext(bool requireWritable = false)
            => !vm.IsDisposed
               && !vm.IsBrowseOnly
               && vm.IsArchiveView
               && string.Equals(vm.CurrentArchivePath, snapshotArchivePath, StringComparison.Ordinal)
               && string.Equals(vm.CurrentPath, snapshotPath, StringComparison.Ordinal)
               && (!requireWritable || vm.CanModifyArchive);

        var actions = vm.BuildArchiveBackgroundActions();
        var items = new List<ContextMenuEntry>(actions.Count);
        var hasPasteable = ctx.HasClipboardItems || vm.HasPasteableContent;

        foreach (var action in actions)
        {
            if (action.IsSeparator)
            {
                items.Add(ContextMenuEntry.Separator());
                continue;
            }

            if (string.Equals(action.ShortcutId, ShortcutIds.Paste, StringComparison.Ordinal)
                || string.Equals(action.Label, LocalizationText.Get("粘贴"), StringComparison.Ordinal))
            {
                items.Add(new(
                    action.Label,
                    string.IsNullOrWhiteSpace(action.IconSvg) ? AppIcons.Paste : action.IconSvg,
                    () =>
                    {
                        if (!IsSameArchiveContext(requireWritable: true)) return;
                        if (ctx.OnPaste != null) ctx.OnPaste();
                        else FireAndForget(vm.PasteAsync());
                    },
                    IsDisabled: !hasPasteable,
                    Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Paste),
                    IsQuickAction: action.IsQuickAction));
                continue;
            }

            if (string.Equals(action.ShortcutId, ShortcutIds.Refresh, StringComparison.Ordinal)
                || string.Equals(action.Label, LocalizationText.Get("刷新"), StringComparison.Ordinal))
            {
                items.Add(new(
                    action.Label,
                    string.IsNullOrWhiteSpace(action.IconSvg) ? AppIcons.Refresh : action.IconSvg,
                    () =>
                    {
                        if (!IsSameArchiveContext()) return;
                        if (ctx.OnRefresh != null) ctx.OnRefresh();
                        else FireAndForget(vm.RefreshAsync());
                    },
                    Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Refresh)));
                continue;
            }

            if (string.Equals(action.Label, LocalizationText.Get("新建"), StringComparison.Ordinal))
            {
                var subEntries = BuildArchiveNewSubmenu(ctx, action.SubItems, () => IsSameArchiveContext(requireWritable: true));
                items.Add(new(
                    action.Label,
                    string.IsNullOrWhiteSpace(action.IconSvg) ? AppIcons.Plus : action.IconSvg,
                    () => { },
                    SubMenuItems: subEntries));
                continue;
            }

            var execute = action.Execute;
            items.Add(new(
                action.Label,
                string.IsNullOrWhiteSpace(action.IconSvg) ? null : action.IconSvg,
                () =>
                {
                    if (!IsSameArchiveContext()) return;
                    if (execute != null) FireAndForget(execute());
                },
                IsDisabled: !action.IsEnabled,
                IsQuickAction: action.IsQuickAction));
        }

        return items;
    }

    private static List<ContextMenuEntry> BuildArchiveNewSubmenu(
        ContextMenuContext ctx,
        IReadOnlyList<ContextMenuAction>? rawNewActions,
        Func<bool> canExecuteWritable)
    {
        var vm = ctx.FileList;
        if (rawNewActions is { Count: > 0 })
        {
            var converted = new List<ContextMenuEntry>(rawNewActions.Count);
            foreach (var sub in rawNewActions)
            {
                if (sub.IsSeparator)
                {
                    converted.Add(ContextMenuEntry.Separator());
                    continue;
                }

                var isFolder = IsNewFolderAction(sub);
                var matchedExt = isFolder ? null : TryResolveNewFileExtension(sub);
                var execute = sub.Execute;
                var shortcut = !string.IsNullOrWhiteSpace(sub.ShortcutId)
                    ? ResolveShortcutDisplay(ctx, sub.ShortcutId)
                    : isFolder
                        ? ResolveShortcutDisplay(ctx, ShortcutIds.NewFolder)
                        : string.Equals(matchedExt, ".txt", StringComparison.OrdinalIgnoreCase)
                            ? ResolveShortcutDisplay(ctx, ShortcutIds.NewFile)
                            : (string.IsNullOrWhiteSpace(sub.ShortcutText) ? null : sub.ShortcutText);
                var iconImage = isFolder
                    ? GetNewItemIcon(null)
                    : (matchedExt != null ? GetNewItemIcon(matchedExt) : null);

                converted.Add(new(
                    sub.Label,
                    string.IsNullOrWhiteSpace(sub.IconSvg) ? (isFolder ? AppIcons.NewFolder : AppIcons.NewFile) : sub.IconSvg,
                    () =>
                    {
                        if (!canExecuteWritable()) return;
                        if (isFolder && ctx.OnNewFolder != null)
                            ctx.OnNewFolder();
                        else if (matchedExt != null && ctx.OnNewFile != null)
                            ctx.OnNewFile(matchedExt);
                        else if (execute != null)
                            FireAndForget(execute());
                    },
                    IsDisabled: !sub.IsEnabled,
                    Shortcut: shortcut,
                    IconImageSource: iconImage));
            }
            return converted;
        }

        var fallback = new List<ContextMenuEntry>
        {
            new(
                LocalizationText.Get("新建文件夹"),
                AppIcons.NewFolder,
                () =>
                {
                    if (!canExecuteWritable()) return;
                    if (ctx.OnNewFolder != null) ctx.OnNewFolder();
                    else FireAndForget(vm.CreateNewFolderAsync());
                },
                Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.NewFolder),
                IconImageSource: GetNewItemIcon(null))
        };

        foreach (var (ext, label, apps) in NewFileTemplates)
        {
            if (apps.Length > 0) continue;
            var capturedExt = ext ?? ".txt";
            fallback.Add(new(
                LocalizationText.Get(label),
                AppIcons.NewFile,
                () =>
                {
                    if (!canExecuteWritable()) return;
                    if (ctx.OnNewFile != null) ctx.OnNewFile(capturedExt);
                    else FireAndForget(vm.CreateNewFileAsync(capturedExt));
                },
                Shortcut: string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase) ? ResolveShortcutDisplay(ctx, ShortcutIds.NewFile) : null,
                IconImageSource: GetNewItemIcon(ext)));
        }

        return fallback;
    }

    private static bool IsNewFolderAction(ContextMenuAction action)
        => string.Equals(action.IconSvg, AppIcons.NewFolder, StringComparison.Ordinal)
           || string.Equals(action.IconSvg, AppIcons.Folder, StringComparison.Ordinal)
           || string.Equals(action.Label, LocalizationText.Get("新建文件夹"), StringComparison.Ordinal)
           || string.Equals(action.Label, LocalizationText.Get("文件夹"), StringComparison.Ordinal)
           || string.Equals(action.Label, "新建文件夹", StringComparison.Ordinal)
           || string.Equals(action.Label, "文件夹", StringComparison.Ordinal);

    private static string? TryResolveNewFileExtension(ContextMenuAction action)
    {
        if (!string.IsNullOrWhiteSpace(action.Tag) && action.Tag.StartsWith('.'))
            return action.Tag;
        foreach (var (ext, label, _) in NewFileTemplates)
        {
            if (ext == null) continue;
            if (string.Equals(action.Label, label, StringComparison.Ordinal)
                || string.Equals(action.Label, LocalizationText.Get(label), StringComparison.Ordinal))
                return ext;
        }
        if (action.Label.Contains("Markdown", StringComparison.OrdinalIgnoreCase)
            || action.Label.Contains(".md", StringComparison.OrdinalIgnoreCase)) return ".md";
        if (action.Label.Contains("JSON", StringComparison.OrdinalIgnoreCase)) return ".json";
        if (action.Label.Contains("Word", StringComparison.OrdinalIgnoreCase)
            || action.Label.Contains(".docx", StringComparison.OrdinalIgnoreCase)) return ".docx";
        if (action.Label.Contains("Excel", StringComparison.OrdinalIgnoreCase)
            || action.Label.Contains(".xlsx", StringComparison.OrdinalIgnoreCase)) return ".xlsx";
        if (action.Label.Contains("PowerPoint", StringComparison.OrdinalIgnoreCase)
            || action.Label.Contains(".pptx", StringComparison.OrdinalIgnoreCase)) return ".pptx";
        if (action.Label.Contains("Pages", StringComparison.OrdinalIgnoreCase)) return ".pages";
        if (action.Label.Contains("Numbers", StringComparison.OrdinalIgnoreCase)) return ".numbers";
        if (action.Label.Contains("Keynote", StringComparison.OrdinalIgnoreCase)) return ".key";
        if (string.Equals(action.Label, LocalizationText.Get("新建文本文件"), StringComparison.Ordinal)
            || string.Equals(action.Label, LocalizationText.Get("文本文件"), StringComparison.Ordinal)
            || action.Label.Contains("文本", StringComparison.Ordinal)
            || action.Label.Contains("Text", StringComparison.OrdinalIgnoreCase)
            || action.Label.Contains(".txt", StringComparison.OrdinalIgnoreCase))
            return ".txt";
        return null;
    }

    private static void SyncSelectionForArchiveAction(FileListViewModel vm, IReadOnlyList<FileSystemEntry> archiveEntries)
    {
        if (vm.SelectedEntries.Count == archiveEntries.Count
            && vm.SelectedEntries.Select(e => e.FullPath).SequenceEqual(archiveEntries.Select(e => e.FullPath), StringComparer.Ordinal))
            return;

        vm.SelectedEntries.Clear();
        foreach (var entry in archiveEntries)
            vm.SelectedEntries.Add(entry);
    }

    private static List<ContextMenuEntry> BuildTrashBlankMenu(ContextMenuContext ctx)
    {
        var vm = ctx.FileList;
        if (vm.IsBrowseOnly || !vm.IsTrashActive)
            return [];

        var snapshotPath = vm.CurrentPath;
        return
        [
            new(
                LocalizationText.Get("清倒废纸篓"),
                AppIcons.Delete,
                () =>
                {
                    if (vm.IsDisposed || vm.IsBrowseOnly || !vm.IsTrashActive
                        || !string.Equals(vm.CurrentPath, snapshotPath, StringComparison.Ordinal))
                        return;
                    FireAndForget(EmptyTrashWithConfirmAsync(vm, snapshotPath));
                },
                IsDanger: true)
        ];
    }

    private static async Task EmptyTrashWithConfirmAsync(FileListViewModel vm, string snapshotPath)
    {
        try
        {
            if (vm.IsDisposed || vm.IsBrowseOnly || !vm.IsTrashActive
                || !string.Equals(vm.CurrentPath, snapshotPath, StringComparison.Ordinal))
                return;

            var title = LocalizationText.Get("清倒废纸篓");
            var message = LocalizationText.Get("confirm.permanent_delete_message", LocalizationText.Get("operation.trash-location"));
            var confirmed = ConfirmEmptyTrashHookForTests != null
                ? await ConfirmEmptyTrashHookForTests(title, message, title, true).ConfigureAwait(false)
                : await AwCoreDialogs.ConfirmAsync(title, message, title, isDanger: true).ConfigureAwait(false);
            if (!confirmed)
                return;

            if (vm.IsDisposed || vm.IsBrowseOnly || !vm.IsTrashActive
                || !string.Equals(vm.CurrentPath, snapshotPath, StringComparison.Ordinal))
                return;

            await vm.EmptyTrashFromMenuAsync(preserveScroll: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ToastManager.Show(LocalizationText.Get("operation.empty_trash_failed", FileOperationErrors.FormatUserMessage(ex)), "error");
        }
    }

    private static List<ContextMenuEntry> BuildTagBlankMenu(ContextMenuContext ctx)
    {
        var vm = ctx.FileList;
        if (vm.IsBrowseOnly || !vm.IsTagView)
            return [];

        var snapshotPath = vm.CurrentPath;
        bool IsSameTagContext()
            => !vm.IsDisposed
               && !vm.IsBrowseOnly
               && vm.IsTagView
               && string.Equals(vm.CurrentPath, snapshotPath, StringComparison.Ordinal);

        var clipboard = ctx.Services.GetService<IClipboardService>();
        var canPasteToTag = clipboard != null
            ? clipboard.GetPasteKind() is ClipboardPasteKind.InAppFiles or ClipboardPasteKind.ExternalFiles
            : ctx.HasClipboardItems;

        return
        [
            new(
                LocalizationText.Get("粘贴"),
                AppIcons.Paste,
                () =>
                {
                    if (!IsSameTagContext()) return;
                    if (ctx.OnPaste != null) ctx.OnPaste();
                    else FireAndForget(vm.PasteAsync());
                },
                IsDisabled: !canPasteToTag,
                Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Paste),
                IsQuickAction: true),
            new(
                LocalizationText.Get("刷新"),
                AppIcons.Refresh,
                () =>
                {
                    if (!IsSameTagContext()) return;
                    if (ctx.OnRefresh != null) ctx.OnRefresh();
                    else FireAndForget(vm.RefreshAsync());
                },
                Shortcut: ResolveShortcutDisplay(ctx, ShortcutIds.Refresh))
        ];
    }

    private static async Task UnpinFolderSafeAsync(IPinnedFolderService service, string path, string name)
    {
        try
        {
            await service.UnpinAsync(path).ConfigureAwait(false);
            ToastManager.Show($"已取消固定 {name}", "info");
        }
        catch (Exception ex)
        {
            ToastManager.Show($"取消固定失败：{ex.Message}", "error");
        }
    }

    private static ContextMenuEntry BuildPinToSidebarEntry(ContextMenuContext ctx, FileSystemEntry primary)
    {
        var groups = ctx.CustomGroups ?? ctx.FileList.CustomGroups;
        if (groups.Count == 0)
        {
            return new("固定到侧边栏", AppIcons.Pin, () =>
            {
                if (ctx.OnPinToGroup != null)
                {
                    ctx.OnPinToGroup(primary.FullPath, null);
                }
                else
                {
                    PinFolderSafe(ctx.Services.GetService<IPinnedFolderService>(), primary.FullPath, primary.Name, 0);
                }
            });
        }

        var sub = new List<ContextMenuEntry>
        {
            new("常用位置", AppIcons.Pin, () =>
            {
                if (ctx.OnPinToGroup != null) ctx.OnPinToGroup(primary.FullPath, null);
                else PinFolderSafe(ctx.Services.GetService<IPinnedFolderService>(), primary.FullPath, primary.Name, 0);
            }),
            ContextMenuEntry.Separator()
        };

        foreach (var group in groups)
        {
            var gid = group.Id;
            var gidStr = group.Id.ToString();
            sub.Add(new(group.Name, AppIcons.Folder, () =>
            {
                if (ctx.OnPinToGroup != null) ctx.OnPinToGroup(primary.FullPath, gidStr);
                else PinFolderSafe(ctx.Services.GetService<IPinnedFolderService>(), primary.FullPath, primary.Name, gid);
            }));
        }

        return new("固定到侧边栏", AppIcons.Pin, () => { }, SubMenuItems: sub);
    }

    private static List<ContextMenuEntry> BuildTagsSubmenu(
        ContextMenuContext ctx,
        IFileTagService? tagService,
        string[] paths)
    {
        var sub = new List<ContextMenuEntry>();
        var tags = ctx.AllTags ?? [];
        var applied = ctx.AppliedTagNames;

        if (tags.Count > 0)
        {
            var roots = FileTagTree.Build(tags);
            foreach (var node in roots)
                sub.Add(BuildTagTreeEntry(node, applied, tagService, paths));
            sub.Add(ContextMenuEntry.Separator());
        }

        sub.Add(new("管理收藏夹…", AppIcons.Settings, () =>
        {
            if (ctx.OnManageCollections != null)
                ctx.OnManageCollections();
            else
                CollectionManagerDialog.Show(tagService);
        }));

        return sub;
    }

    private static ContextMenuEntry BuildTagTreeEntry(
        FileTagNode node,
        IReadOnlySet<string>? applied,
        IFileTagService? tagService,
        string[] paths)
    {
        var tag = node.Tag;
        var isChecked = applied?.Contains(tag.Name) == true;
        var subItems = node.Children.Count > 0
            ? node.Children.Select(child => BuildTagTreeEntry(child, applied, tagService, paths)).ToArray()
            : null;

        return new(
            tag.DisplayName,
            tag.ColorId != 0 ? AppIcons.Tag : null,
            () =>
            {
                if (tagService != null)
                    FireAndForget(ApplyTagSafeAsync(tagService, paths, tag, !isChecked));
            },
            SubMenuItems: subItems,
            IsChecked: isChecked,
            IconColor: tag.ColorId != 0 ? tag.ColorHex : null);
    }

    private static List<ContextMenuEntry> BuildGitSubmenu(ContextMenuContext ctx, GitContext gitCtx)
    {
        var gitService = ctx.Services.GetService<IGitStatusService>();
        var sub = new List<ContextMenuEntry>();

        if (gitCtx.CanStage && gitService != null)
        {
            sub.Add(new("暂存更改", AppIcons.Plus, () =>
                FireAndForget(ApplyGitMutationSafeAsync(gitService, gitCtx, GitMutation.Stage, "已暂存更改", ctx))));
        }

        if (gitCtx.HasStaged && gitService != null)
        {
            sub.Add(new("取消暂存", AppIcons.Subtract, () =>
                FireAndForget(ApplyGitMutationSafeAsync(gitService, gitCtx, GitMutation.Unstage, "已取消暂存", ctx))));
        }

        if (gitService != null && (gitCtx.HasUnstaged || gitCtx.HasStaged))
        {
            var showStaged = !gitCtx.HasUnstaged && gitCtx.HasStaged;
            sub.Add(new("查看差异", null, () =>
                FireAndForget(ShowGitDiffSafeAsync(gitService, gitCtx, showStaged))));
        }

        if (gitService != null)
        {
            sub.Add(new("提交历史", AppIcons.History, () =>
                FireAndForget(ShowGitHistorySafeAsync(gitService, gitCtx))));
        }

        if (gitCtx.DiscardPaths.Count > 0 && gitService != null)
        {
            sub.Add(ContextMenuEntry.Separator());
            sub.Add(new("放弃更改…", AppIcons.ArrowUndo, () =>
                FireAndForget(DiscardGitChangesWithConfirmAsync(gitService, gitCtx, ctx)), IsDanger: true));
        }

        var launcher = ctx.Services.GetService<IApplicationLauncherService>();
        if (launcher != null && !string.IsNullOrWhiteSpace(gitCtx.RepoRoot))
        {
            sub.Add(ContextMenuEntry.Separator());
            sub.Add(new(LocalizationText.Get("git.open-root"), AppIcons.Folder, () =>
                ctx.OnNavigate?.Invoke(gitCtx.RepoRoot)));
            sub.Add(new(LocalizationText.Get("git.terminal"), AppIcons.Terminal, () =>
                FireAndForget(launcher.OpenInTerminalAsync(gitCtx.RepoRoot)),
                IconBase64: ctx.TerminalIconBase64));
        }

        if (ctx.OnOpenGitWorkspace != null)
        {
            if (sub.Count > 0) sub.Add(ContextMenuEntry.Separator());
            sub.Add(new("打开 Git 工作区", AppIcons.GitBranch, ctx.OnOpenGitWorkspace));
        }

        return sub;
    }

    private const int MaxMenuCountHints = 2;

    private static List<ContextMenuEntry> BuildPluginMenuEntries(ContextMenuContext ctx, IReadOnlyList<FileSystemEntry> entries)
    {
        var pluginManager = ctx.Services.GetService<PluginManager>();
        var coordinator = ctx.Services.GetService<PluginContributionCoordinator>();
        if ((pluginManager == null && coordinator == null) || ctx.FileList.IsTrashActive || ctx.FileList.IsArchiveView)
            return [];
        if (entries.Any(e => e.IsVirtual || VirtualPath.IsRemotePath(e.FullPath) || !Path.IsPathFullyQualified(e.FullPath)))
            return [];

        var files = entries.Select(e => new PluginFile(e.FullPath, "local", e.IsDirectory)).ToArray();
        var matchedGroups = new List<ContextMenuEntry>();
        var matchedPluginIds = new HashSet<string>(StringComparer.Ordinal);

        if (pluginManager != null)
        {
            foreach (var plugin in pluginManager.Plugins)
            {
                if (!plugin.Enabled) continue;

                var cmdEntries = new List<ContextMenuEntry>();
                foreach (var command in plugin.Manifest.Commands)
                {
                    if (!command.Match.Matches(files)) continue;
                    if (IsRedundantSameFormatCommand(plugin.Manifest.Id, command.Id, files)) continue;
                    if (!IsApplicableConversionCommand(plugin.Manifest.Id, command.Id, files)) continue;
                    var pluginId = plugin.Manifest.Id;
                    var capturedCommand = command;
                    var cmdTitle = pluginId == PluginManager.BuiltInId
                        ? LocalizationText.Get(command.Title)
                        : command.Title;

                    cmdEntries.Add(new(cmdTitle, MapPluginIcon(command.Icon), () =>
                    {
                        FireAndForget(InvokePluginCommandSafeAsync(pluginManager, pluginId, capturedCommand, files, ctx));
                    }, IsDisabled: plugin.Running));
                }

                if (cmdEntries.Count > 0)
                {
                    matchedPluginIds.Add(plugin.Manifest.Id);
                    var pluginTitle = plugin.Manifest.Id == PluginManager.BuiltInId
                        ? LocalizationText.Get(plugin.Manifest.Name)
                        : plugin.Manifest.Name;
                    var hasIconFile = IsSafePluginIconFile(plugin.IconPath);
                    matchedGroups.Add(new(
                        pluginTitle,
                        hasIconFile ? null : MapPluginIcon(plugin.Manifest.Icon),
                        () => { },
                        SubMenuItems: cmdEntries,
                        IconFilePath: hasIconFile ? plugin.IconPath : null));
                }
            }
        }

        if (ctx.DynamicPluginMenuEntries != null)
        {
            matchedGroups.AddRange(ctx.DynamicPluginMenuEntries);
        }
        else if (coordinator != null && Path.IsPathFullyQualified(ctx.FileList.CurrentPath))
        {
            var stubMenus = BuildRawDynamicMenus(coordinator, "selection", ctx.FileList.CurrentPath, files, ctx);
            foreach (var stub in stubMenus)
                matchedGroups.Add(ConvertContextMenuAction(stub));
        }

        var settings = ctx.Services.GetService<ISettingsService>();
        if (!PluginMenuPreferences.ShouldGroupInExtensions(settings))
            return matchedGroups;

        var countHints = BuildSelectionCountHints(pluginManager, files, matchedPluginIds);
        return WrapPluginMenuEntriesIfNeeded(matchedGroups, countHints, settings);
    }

    private static List<ContextMenuEntry> BuildBackgroundPluginMenuEntries(ContextMenuContext ctx, string currentPath)
    {
        if (ctx.FileList.IsTrashActive || ctx.FileList.IsArchiveView ||
            string.IsNullOrWhiteSpace(currentPath) || VirtualPath.IsRemotePath(currentPath) || !Path.IsPathFullyQualified(currentPath))
        {
            return [];
        }

        List<ContextMenuEntry> menus;
        if (ctx.DynamicPluginMenuEntries != null)
        {
            menus = [.. ctx.DynamicPluginMenuEntries];
        }
        else if (ctx.Services.GetService<PluginContributionCoordinator>() is { } coordinator)
        {
            var files = new[] { new PluginFile(currentPath, "local", IsDirectory: true) };
            var stubMenus = BuildRawDynamicMenus(coordinator, "background", currentPath, files, ctx);
            menus = stubMenus.Select(ConvertContextMenuAction).ToList();
        }
        else
        {
            return [];
        }

        if (menus.Count == 0) return [];
        var settings = ctx.Services.GetService<ISettingsService>();
        return WrapPluginMenuEntriesIfNeeded(menus, countHints: null, settings);
    }

    private static IReadOnlyList<string> BuildSelectionCountHints(
        PluginManager? pluginManager,
        PluginFile[] files,
        HashSet<string> matchedPluginIds)
    {
        if (pluginManager == null || files.Length == 0) return [];
        var hints = new List<string>(MaxMenuCountHints);
        foreach (var plugin in pluginManager.Plugins)
        {
            if (hints.Count >= MaxMenuCountHints) break;
            if (!plugin.Enabled || plugin.IsBuiltIn || matchedPluginIds.Contains(plugin.Manifest.Id))
                continue;
            if (PluginUsageGuide.TryBuildSelectionCountHint(plugin.Manifest, plugin.Manifest.Name, files, out var hint))
                hints.Add(hint);
        }
        return hints;
    }

    private static List<ContextMenuEntry> WrapPluginMenuEntriesIfNeeded(
        List<ContextMenuEntry> pluginMenus,
        IReadOnlyList<string>? countHints,
        ISettingsService? settings)
    {
        if (!PluginMenuPreferences.ShouldGroupInExtensions(settings))
            return pluginMenus;

        var hasHints = countHints is { Count: > 0 };
        if (pluginMenus.Count == 0 && !hasHints)
            return [];

        var children = new List<ContextMenuEntry>(pluginMenus.Count + (hasHints ? countHints!.Count + 1 : 0));
        children.AddRange(pluginMenus);
        if (hasHints)
        {
            if (children.Count > 0) children.Add(ContextMenuEntry.Separator());
            foreach (var hint in countHints!)
                children.Add(new(hint, null, () => { }, IsDisabled: true));
        }

        return
        [
            new(Loc("plugins.menu.extensions", "扩展"), AppIcons.PuzzlePiece, () => { }, SubMenuItems: children)
        ];
    }

    private static IReadOnlyList<ContextMenuAction> BuildRawDynamicMenus(
        PluginContributionCoordinator coordinator,
        string scope,
        string directoryPath,
        PluginFile[] files,
        ContextMenuContext ctx)
    {
        var owner = App.DesktopLifetime.MainWindow;
        return coordinator.BuildDynamicContextMenus(
            scope,
            directoryPath,
            files,
            owner,
            path =>
            {
                if (ctx.OnNavigate != null)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => ctx.OnNavigate(path));
                    return Task.CompletedTask;
                }
                return ctx.FileList.NavigateToAsync(path);
            },
            (pluginId, surfaceId, payload) => ctx.FileList.OpenPluginSurfaceTabAsync(pluginId, surfaceId, payload),
            () =>
            {
                if (ctx.OnRefresh != null)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(ctx.OnRefresh);
                    return Task.CompletedTask;
                }
                return ctx.FileList.RefreshAsync();
            },
            CancellationToken.None);
    }

    private static async Task HydrateDynamicPluginMenusAsync(
        ContextMenuContext ctx,
        PluginContributionCoordinator coordinator,
        IReadOnlyList<FileSystemEntry> entries,
        bool isRemote,
        bool isBlankMenu,
        CancellationToken ct)
    {
        try
        {
            if (ctx.FileList.IsTrashActive || ctx.FileList.IsArchiveView || isRemote)
            {
                ctx.DynamicPluginMenuEntries = [];
                return;
            }

            var currentPath = ctx.FileList.CurrentPath;
            if (string.IsNullOrWhiteSpace(currentPath) || !Path.IsPathFullyQualified(currentPath))
            {
                ctx.DynamicPluginMenuEntries = [];
                return;
            }

            string scope;
            PluginFile[] files;
            if (isBlankMenu)
            {
                scope = "background";
                files = [new PluginFile(currentPath, "local", IsDirectory: true)];
            }
            else
            {
                if (entries.Count == 0 || entries.Any(e => e.IsVirtual || VirtualPath.IsRemotePath(e.FullPath) || !Path.IsPathFullyQualified(e.FullPath)))
                {
                    ctx.DynamicPluginMenuEntries = [];
                    return;
                }
                scope = "selection";
                files = entries.Select(e => new PluginFile(e.FullPath, "local", e.IsDirectory)).ToArray();
            }

            var rawMenus = BuildRawDynamicMenus(coordinator, scope, currentPath, files, ctx);
            if (rawMenus.Count == 0)
            {
                ctx.DynamicPluginMenuEntries = [];
                return;
            }

            var resolveTasks = rawMenus.Select(async action =>
            {
                if (action.LoadSubItemsAsync == null)
                    return ConvertContextMenuAction(action);

                try
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                    var loaded = await action.LoadSubItemsAsync(timeoutCts.Token, _ => { }).ConfigureAwait(false);
                    var subEntries = loaded.Select(ConvertContextMenuAction).ToArray();
                    return new ContextMenuEntry(
                        action.Label,
                        string.IsNullOrWhiteSpace(action.IconSvg) ? null : action.IconSvg,
                        () => { },
                        SubMenuItems: subEntries,
                        IsDisabled: !action.IsEnabled);
                }
                catch (Exception ex)
                {
                    return new ContextMenuEntry(
                        action.Label,
                        string.IsNullOrWhiteSpace(action.IconSvg) ? null : action.IconSvg,
                        () => { },
                        SubMenuItems: [new(ex.Message, null, () => { }, IsDisabled: true)],
                        IsDisabled: !action.IsEnabled);
                }
            });

            ctx.DynamicPluginMenuEntries = await Task.WhenAll(resolveTasks).ConfigureAwait(false);
        }
        catch
        {
            ctx.DynamicPluginMenuEntries = [];
        }
    }

    private static ContextMenuEntry ConvertContextMenuAction(ContextMenuAction action)
    {
        if (action.IsSeparator)
            return ContextMenuEntry.Separator();

        var subItems = action.SubItems is { Count: > 0 }
            ? action.SubItems.Select(ConvertContextMenuAction).ToArray()
            : null;
        var iconPath = string.IsNullOrWhiteSpace(action.IconSvg) ? null : action.IconSvg;
        var execute = action.Execute;
        return new(
            action.Label,
            iconPath,
            () =>
            {
                if (execute != null)
                    FireAndForget(execute());
            },
            SubMenuItems: subItems,
            IsDisabled: !action.IsEnabled);
    }

    private static bool IsSafePluginIconFile(string? iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath)) return false;
        try
        {
            var info = new FileInfo(iconPath);
            return info.Exists && info.Length > 0 && info.Length < 512 * 1024;
        }
        catch
        {
            return false;
        }
    }

    internal static string MapPluginIcon(string? name) => name switch
    {
        "image" => AppIcons.Image,
        "document" => AppIcons.NewFile,
        "pdf" => AppIcons.FilePdf,
        "table" => AppIcons.Table,
        "code" => AppIcons.Code,
        "video" => AppIcons.VideoClip,
        "audio" => AppIcons.Music,
        "compress" => AppIcons.Compress,
        "options" => AppIcons.Options,
        "apps" => AppIcons.Apps,
        "compare" or "split" => AppIcons.SplitVertical,
        "svn" => AppIcons.SvnTrunk,
        _ => AppIcons.Convert
    };

    private static bool IsRedundantSameFormatCommand(string pluginId, string commandId, PluginFile[] files)
    {
        if (pluginId != PluginManager.BuiltInId || files.Length == 0) return false;
        static bool HasExt(string path, string ext)
            => Path.GetExtension(path).Equals(ext, StringComparison.OrdinalIgnoreCase);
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

    private static List<ContextMenuEntry> BuildNewFileSubmenu(ContextMenuContext ctx)
    {
        var sub = new List<ContextMenuEntry>();
        var hasAppItems = false;
        foreach (var (ext, label, apps) in NewFileTemplates)
        {
            if (apps.Length > 0)
            {
                if (ctx.AvailableNewFileApps == null || !apps.Any(ctx.AvailableNewFileApps.Contains))
                    continue;
                if (!hasAppItems)
                {
                    sub.Add(ContextMenuEntry.Separator());
                    hasAppItems = true;
                }
            }
            var capturedExt = ext ?? ".txt";
            sub.Add(new(
                label,
                AppIcons.NewFile,
                () => ctx.OnNewFile?.Invoke(capturedExt),
                Shortcut: string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase) ? ResolveShortcutDisplay(ctx, ShortcutIds.NewFile) : null,
                IconImageSource: GetNewItemIcon(ext)));
        }
        return sub;
    }

    private static List<ContextMenuEntry> BuildSortSubmenu(ContextMenuContext ctx)
    {
        void SetSort(SortField field, bool asc) => ctx.OnSortChanged?.Invoke(field, asc);
        var f = ctx.CurrentSortField;
        var asc = ctx.CurrentSortAscending;

        return
        [
            new("名称", null, () => SetSort(SortField.Name, asc), IsChecked: f == SortField.Name),
            new("修改日期", null, () => SetSort(SortField.Modified, asc), IsChecked: f == SortField.Modified),
            new("大小", null, () => SetSort(SortField.Size, asc), IsChecked: f == SortField.Size),
            new("种类", null, () => SetSort(SortField.Type, asc), IsChecked: f == SortField.Type),
            ContextMenuEntry.Separator(),
            new("升序", AppIcons.SortAsc, () => SetSort(f, true), IsChecked: asc),
            new("降序", AppIcons.SortDesc, () => SetSort(f, false), IsChecked: !asc)
        ];
    }

    private static IReadOnlyList<FileSystemEntry> ResolveEntries(ContextMenuContext ctx)
    {
        if (ctx.SelectedEntries.Count > 0)
        {
            if (ctx.TargetEntry == null || ctx.SelectedEntries.Any(e => string.Equals(e.FullPath, ctx.TargetEntry.FullPath, StringComparison.Ordinal)))
                return ctx.SelectedEntries;
        }
        return ctx.TargetEntry != null ? [ctx.TargetEntry] : [];
    }

    private static void InvokeOpen(ContextMenuContext ctx, FileSystemEntry entry, IApplicationLauncherService? launcher)
    {
        if (ctx.OnOpenFile != null)
        {
            ctx.OnOpenFile(entry);
            return;
        }
        if (VirtualPath.IsRemotePath(entry.FullPath)
            || (!entry.IsDirectory && ctx.FileList.CloudDrive.IsSupported
                && (entry.IsCloudOnly || entry.IsCloudDownloading || ctx.FileList.CloudDrive.IsCloudOnly(entry.FullPath))))
        {
            FireAndForget(ctx.FileList.OpenEntryAsync(entry));
            return;
        }
        if (entry.IsDirectory)
            ctx.OnNavigate?.Invoke(entry.FullPath);
        else if (launcher != null)
            FireAndForget(launcher.OpenFileAsync(entry.FullPath));
    }

    private static async Task OpenRemoteWithAppAsync(
        IRemoteFileEditService remoteEdits,
        IApplicationLauncherService launcher,
        FileSystemEntry entry,
        string bundleId)
    {
        try
        {
            var (serverId, remotePath) = VirtualPath.ParseRemotePath(entry.FullPath);
            var localPath = await remoteEdits.DownloadForEditAsync(remotePath, serverId).ConfigureAwait(false);
            remoteEdits.WatchForChanges(localPath, remotePath, serverId);
            await launcher.OpenFileWithAppAsync(localPath, bundleId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ToastManager.Show(LocalizationText.Get("打开失败: {0}", ex.Message), "error");
        }
    }

    private static void CopyText(IServiceProvider services, string text)
    {
        if (services.GetService<IClipboardService>() is { } clipboard)
            FireAndForget(clipboard.CopyTextAsync(text));
    }

    private static void CopyPathWithFeedback(IServiceProvider services, string text, string successMessage)
    {
        if (string.IsNullOrEmpty(text) || services.GetService<IClipboardService>() is not { } clipboard)
            return;
        FireAndForget(CopyPathWithFeedbackAsync(clipboard, text, successMessage));
    }

    private static async Task CopyPathWithFeedbackAsync(
        IClipboardService clipboard, string text, string successMessage)
    {
        try
        {
            await clipboard.CopyTextAsync(text).ConfigureAwait(false);
            ToastManager.Show(successMessage, "success");
        }
        catch (Exception ex)
        {
            ToastManager.Show($"复制失败：{ex.Message}", "error");
        }
    }

    private static void PinFolderSafe(IPinnedFolderService? service, string path, string name, int groupId)
    {
        if (service == null) return;
        FireAndForget(PinFolderAsync(service, path, name, groupId));
    }

    private static async Task PinFolderAsync(IPinnedFolderService service, string path, string name, int groupId)
    {
        try
        {
            await service.PinAsync(path, name, groupId).ConfigureAwait(false);
            ToastManager.Show($"已固定 {name}", "success");
        }
        catch (Exception ex)
        {
            ToastManager.Show($"固定失败：{ex.Message}", "error");
        }
    }

    private static async Task ApplyTagSafeAsync(IFileTagService tagService, string[] paths, FileTag tag, bool apply)
    {
        try
        {
            await tagService.SetTagAsync(paths, tag, apply).ConfigureAwait(false);
            ToastManager.Show(apply ? $"已添加标签 {tag.DisplayName}" : $"已移除标签 {tag.DisplayName}", "success");
        }
        catch (Exception ex)
        {
            ToastManager.Show($"标签更新失败：{ex.Message}", "error");
        }
    }

    private static async Task DeletePathsSafeAsync(IFileService fileService, string[] paths, ContextMenuContext ctx)
    {
        try
        {
            foreach (var p in paths)
                await fileService.DeleteAsync(p).ConfigureAwait(false);
            if (ctx.OnRefresh != null) ctx.OnRefresh();
            else await ctx.FileList.RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"删除失败：{ex.Message}", "error");
        }
    }

    private static async Task ApplyGitMutationSafeAsync(
        IGitStatusService gitService,
        GitContext gitCtx,
        GitMutation mutation,
        string successMessage,
        ContextMenuContext ctx)
    {
        try
        {
            await gitService.ApplyAsync(gitCtx, mutation).ConfigureAwait(false);
            ToastManager.Show(successMessage, "success");
            if (ctx.OnRefresh != null) ctx.OnRefresh();
            else await ctx.FileList.RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"Git 操作失败：{ex.Message}", "error");
        }
    }

    private static async Task DiscardGitChangesWithConfirmAsync(
        IGitStatusService gitService,
        GitContext gitCtx,
        ContextMenuContext ctx)
    {
        var count = gitCtx.DiscardPaths.Count;
        var ok = await AwCoreDialogs.ConfirmAsync(
            "放弃更改",
            $"确定放弃 {count} 个文件的未暂存更改？此操作不可撤销。",
            "放弃更改",
            isDanger: true);
        if (!ok) return;
        await ApplyGitMutationSafeAsync(gitService, gitCtx, GitMutation.Discard, "已放弃更改", ctx);
    }

    private static async Task ShowGitDiffSafeAsync(IGitStatusService gitService, GitContext gitCtx, bool staged)
    {
        try
        {
            var diff = await gitService.GetDiffAsync(gitCtx, staged).ConfigureAwait(false);
            var subtitle = gitCtx.Paths.Count == 1 ? Path.GetFileName(gitCtx.Paths[0]) : $"{gitCtx.Paths.Count} 个项目";
            AwCoreDialogs.ShowGitDiff(diff, staged, subtitle);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"无法获取差异：{ex.Message}", "error");
        }
    }

    private static async Task ShowGitHistorySafeAsync(IGitStatusService gitService, GitContext gitCtx)
    {
        try
        {
            var page = await gitService.GetHistoryAsync(gitCtx, 0).ConfigureAwait(false);
            var commits = page.Commits
                .Select(c => (c.ShortId, c.Subject, c.Author, c.Date.ToLocalTime().ToString("yyyy-MM-dd HH:mm")))
                .ToArray();
            var title = gitCtx.Paths.Count == 1 ? $"提交历史 · {Path.GetFileName(gitCtx.Paths[0])}" : "提交历史";
            AwCoreDialogs.ShowGitHistory(title, commits);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"无法加载提交历史：{ex.Message}", "error");
        }
    }

    private static async Task InvokePluginCommandSafeAsync(
        PluginManager pluginManager,
        string pluginId,
        PluginCommand command,
        PluginFile[] files,
        ContextMenuContext ctx)
    {
        try
        {
            var executor = ctx.Services.GetService<PluginCommandExecutor>()
                ?? new PluginCommandExecutor(
                    pluginManager,
                    ctx.Services.GetService<IBackgroundTaskManager>(),
                    ctx.Services.GetService<IDirectoryChangeNotifier>(),
                    ctx.Services.GetService<HomeWorkspaceService>());
            var host = new PluginExecutionHost(
                Owner: App.DesktopLifetime.MainWindow,
                View: ctx.FileList,
                IsDisposed: () => ctx.FileList.IsDisposed,
                CurrentPath: () => ctx.FileList.CurrentPath,
                Refresh: () =>
                {
                    if (ctx.OnRefresh != null)
                    {
                        Avalonia.Threading.Dispatcher.UIThread.Post(ctx.OnRefresh);
                        return Task.CompletedTask;
                    }
                    return ctx.FileList.RefreshAsync();
                },
                SelectOutputs: outputs =>
                {
                    if (outputs.Count == 0) return;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        var outputSet = new HashSet<string>(outputs, StringComparer.Ordinal);
                        var output = ctx.FileList.Entries.FirstOrDefault(item => outputSet.Contains(item.FullPath));
                        if (output != null) ctx.FileList.SelectEntry(output);
                    });
                },
                SetStatus: message => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    ctx.FileList.StatusText = message;
                }),
                Lifetime: CancellationToken.None,
                OpenSurfaceTab: (session, invocation, schema) =>
                    ctx.FileList.OpenPreparedPluginSurfaceTabAsync(session, invocation, schema),
                OpenSurfaceV2Tab: (session, invocation, schema) =>
                    ctx.FileList.OpenPreparedPluginSurfaceV2TabAsync(session, invocation, schema));

            var result = await executor.ExecuteAsync(pluginId, command, files, host);
            if (!result.Success && !string.IsNullOrWhiteSpace(result.Message))
                ToastManager.Show(result.Message, "error");
        }
        catch (Exception ex)
        {
            ToastManager.Show($"插件执行失败：{ex.Message}", "error");
        }
    }

    internal static async Task SendAirDropSafeAsync(
        IAirDropService airDrop,
        Avalonia.Controls.Window? owner,
        IReadOnlyList<string> paths,
        FileListViewModel? fileList,
        Action<string>? showError = null)
    {
        try
        {
            await airDrop.SendAsync(owner, paths);
        }
        catch (OperationCanceledException)
        {
            // Closing the system AirDrop sheet or cancelling should not show an error toast.
        }
        catch (Exception ex)
        {
            var message = FormatAirDropError(ex);
            void Report()
            {
                if (fileList != null)
                    fileList.StatusText = message;
                if (showError != null)
                    showError(message);
                else
                    ToastManager.Show(message, "error");
            }

            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                Report();
            else
                Avalonia.Threading.Dispatcher.UIThread.Post(Report);
        }
    }

    internal static string FormatAirDropError(Exception ex)
    {
        if (ex is DllNotFoundException or EntryPointNotFoundException)
            return LocalizationText.Get("airdrop.unavailable");
        return string.IsNullOrWhiteSpace(ex.Message)
            ? LocalizationText.Get("airdrop.unavailable")
            : ex.Message;
    }

    private static ContextMenuEntry? CreateTextEditEntry(
        ContextMenuContext ctx,
        FileSystemEntry? entry,
        bool isMulti,
        bool isCloudEditBlocked,
        Func<bool>? canExecute = null)
    {
        var vm = ctx.FileList;
        var hasMultiSelection = isMulti || (ctx.SelectedEntries.Count == 0 && vm.SelectedEntries.Count > 1);
        if (entry == null || hasMultiSelection || entry.IsDirectory || entry.IsVirtual
            || !TextFileTypes.IsText(entry.Name)
            || vm.IsRemoteView || vm.IsTrashActive
            || VirtualPath.IsRemotePath(entry.FullPath)
            || isCloudEditBlocked)
            return null;

        var path = entry.FullPath;
        if (vm.IsArchiveView)
        {
            var archiveWriter = vm.GetArchiveTextWriter(entry);
            if (archiveWriter == null || ctx.OnOpenArchiveEditor == null)
                return null;

            var onOpenArchiveEditor = ctx.OnOpenArchiveEditor;
            return new ContextMenuEntry(
                LocalizationText.Get("编辑"),
                AppIcons.Edit,
                () =>
                {
                    if (canExecute != null && !canExecute()) return;
                    onOpenArchiveEditor(path, archiveWriter);
                },
                IsQuickAction: true);
        }

        if (!Path.IsPathFullyQualified(path) || !entry.IsWritable || ctx.OnOpenEditor == null)
            return null;

        var onOpenEditor = ctx.OnOpenEditor;
        return new ContextMenuEntry(
            LocalizationText.Get("编辑"),
            AppIcons.Edit,
            () => onOpenEditor(path),
            IsQuickAction: true);
    }

    internal static long TryInvokeBatchRenameFromMenu(ContextMenuContext ctx, IReadOnlyList<FileSystemEntry> entries)
    {
        if (!FeatureAccess.TryUse(PremiumFeature.BatchRename))
            return 0;
        if (!AwBatchRenameDialog.CanBatchRename(ctx.FileList, entries))
        {
            var message = LocalizationText.Get("请选择可重命名的本地文件或文件夹");
            ctx.FileList.StatusText = message;
            ToastManager.Show(message, "warning");
            return 0;
        }
        return AwBatchRenameDialog.Show(
            ctx.Services.GetService<IBatchRenameService>(),
            entries,
            onCompleted: () =>
            {
                if (ctx.OnRefresh != null) ctx.OnRefresh();
                else FireAndForget(ctx.FileList.RefreshAsync());
            },
            operationService: ctx.Services.GetService<BatchRenameOperationService>(),
            historyService: ctx.Services.GetService<IFileOperationHistoryService>(),
            settingsService: ctx.Services.GetService<ISettingsService>(),
            fileList: ctx.FileList);
    }

    private static string Loc(string key, string fallback)
    {
        var text = LocalizationText.Get(key);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? fallback
            : text;
    }

    private static void FireAndForget(Task task)
    {
        GC.KeepAlive(task);
    }
}
