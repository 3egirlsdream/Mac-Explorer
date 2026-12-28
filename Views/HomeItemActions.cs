using MacExplorer.Controls;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views.Dialogs;
using Icons = MacExplorer.Assets.Icons;

namespace MacExplorer.Views;

/// <summary>Shared item behavior for homepage previews and expanded folders. Capture paths, never mutable selection.</summary>
public sealed class HomeItemActions : IDisposable
{
    private sealed class NavigationSlot
    {
        public volatile FileListViewModel? Current;
    }

    private readonly MacExplorer.Controls.HomeThumbnailCache _thumbnails;
    private readonly bool _ownsThumbnails;
    private Control? _owner;
    private readonly NavigationSlot _navigationSlot;
    private readonly IFileService _files;
    private readonly IFileTagService _tags;
    private readonly HomeWorkspaceService _workspace;
    private readonly HomeScriptRunner _runner;
    private readonly Action<string> _status;

    public HomeItemActions(Control owner, FileListViewModel navigation, IFileService files, IFileTagService tags,
        HomeWorkspaceService workspace, HomeScriptRunner runner, Action<string> status, MacExplorer.Controls.HomeThumbnailCache? thumbnails = null)
        : this(owner, new NavigationSlot { Current = navigation }, files, tags, workspace, runner, status, thumbnails)
    {
    }

    private HomeItemActions(Control owner, NavigationSlot navigationSlot, IFileService files, IFileTagService tags,
        HomeWorkspaceService workspace, HomeScriptRunner runner, Action<string> status, MacExplorer.Controls.HomeThumbnailCache? thumbnails)
    {
        _thumbnails = thumbnails ?? new();
        _ownsThumbnails = thumbnails == null;
        (_owner, _navigationSlot, _files, _tags, _workspace, _runner, _status) =
            (owner, navigationSlot, files, tags, workspace, runner, status);
    }

    private FileListViewModel? ActiveNavigation => _navigationSlot.Current is { IsDisposed: false } nav ? nav : null;

    public void Dispose()
    {
        if (_ownsThumbnails)
        {
            _navigationSlot.Current = null;
            _thumbnails.Dispose();
        }
        _owner = null;
    }

    internal void UpdateNavigation(FileListViewModel? navigation) => _navigationSlot.Current = navigation;

    public HomeItemActions ForOwner(Control owner, Action<string> status)
        => new(owner, _navigationSlot, _files, _tags, _workspace, _runner, status, _thumbnails);

    public Control CreateFileIcon(FileSystemEntry entry, double size)
        => new MacExplorer.Controls.HomeFileImage(entry, size,
            (item, px, ct) => ActiveNavigation is { } nav ? nav.GetListThumbnailAsync(item, px, ct) : Task.FromResult<ThumbnailResult?>(null),
            _thumbnails,
            (item, px, ct) => ActiveNavigation is { } nav ? nav.GetListThumbnailCachePathAsync(item, px, ct) : Task.FromResult<string?>(null))
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

    public Task OpenEntryAsync(FileSystemEntry entry, Action? beforeOpen = null)
        => OpenAsync(entry, beforeOpen);

    public async Task RevealEntryAsync(FileSystemEntry entry, Action? beforeOpen = null)
    {
        if (ActiveNavigation is not { } nav) return;
        if (!await Task.Run(() => _files.ExistsAsync(entry.FullPath)))
            throw new FileNotFoundException(MacExplorer.Services.Impl.LocalizationText.Get("项目已移动、删除或暂时不可访问。"), entry.FullPath);
        beforeOpen?.Invoke();
        await nav.RevealFileAsync(entry);
    }

    public async Task PreviewEntryAsync(FileSystemEntry entry)
    {
        if (!await Task.Run(() => _files.ExistsAsync(entry.FullPath)))
            throw new FileNotFoundException(MacExplorer.Services.Impl.LocalizationText.Get("项目已移动、删除或暂时不可访问。"), entry.FullPath);
        if (_owner is { } ownerControl && TopLevel.GetTopLevel(ownerControl) is MainWindow window)
            await window.OpenSuperPreviewForEntryAsync(entry);
    }

    public async Task OpenInNewTabAsync(string directoryPath)
    {
        if (!await Task.Run(() => _files.ExistsAsync(directoryPath)))
            throw new DirectoryNotFoundException(MacExplorer.Services.Impl.LocalizationText.Get("项目已移动、删除或暂时不可访问。"));
        if (_owner is { } ownerControl && TopLevel.GetTopLevel(ownerControl) is MainWindow window)
            await window.OpenNewTabAsync(directoryPath);
        else if (ActiveNavigation is { } nav)
            await nav.NavigateToAsync(directoryPath);
    }

    public Task RunScriptCommandAsync(string path, HomeScriptCommand command)
        => RunCommandAsync(path, command);

    public async Task CreateTagAsync()
    {
        if (_owner is not { } ownerControl || TopLevel.GetTopLevel(ownerControl) is not Window owner) return;
        var name = await new HomeNameDialog(MacExplorer.Services.Impl.LocalizationText.Get("home.tag.create_title"), "").ShowDialog<string?>(owner);
        if (!string.IsNullOrWhiteSpace(name))
            await Task.Run(() => _tags.CreateTagAsync(name));
    }

    public ContextMenu CreateItemContextMenu(FileSystemEntry entry, FileTag? tag = null, Action? beforeOpen = null)
    {
        var menu = new ContextMenu();
        menu.Opened += (_, _) =>
        {
            try { PopulateItemMenu(menu, entry, tag, beforeOpen); }
            catch (Exception ex) { _status(ex.Message); }
        };
        return menu;
    }

    internal static void AttachLazyContextMenu(Control target, Func<ContextMenu> factory)
    {
        void OnContextRequested(object? sender, ContextRequestedEventArgs e)
        {
            target.ContextRequested -= OnContextRequested;
            if (target.ContextMenu == null)
            {
                var menu = factory();
                target.ContextMenu = menu;
                if (!e.Handled)
                {
                    if (!e.TryGetPosition(target, out _))
                    {
                        var previousPlacement = menu.Placement;
                        menu.Placement = PlacementMode.BottomEdgeAlignedLeft;
                        void RestorePlacement(object? _, Avalonia.Interactivity.RoutedEventArgs __)
                        {
                            menu.Closed -= RestorePlacement;
                            menu.Placement = previousPlacement;
                        }
                        menu.Closed += RestorePlacement;
                    }
                    menu.Open(target);
                    e.Handled = true;
                }
            }
        }

        target.ContextRequested += OnContextRequested;
    }

    public async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _status(ex.Message);
            if (ActiveNavigation is { } nav) nav.StatusText = ex.Message;
        }
    }

    public Button CreateItemButton(FileSystemEntry entry, FileTag? tag = null, bool compact = false,
        Action? beforeOpen = null, DateTime? addedUtc = null)
    {
        var button = new AppButton { DataContext = entry, Classes = { "ghost", compact ? "home-recent-item" : "home-grid-item" },
            Opacity = entry.IsReadable ? 1 : 0.5 };
        var image = new MacExplorer.Controls.HomeFileImage(entry, compact ? 30 : 48,
            (item, px, ct) => ActiveNavigation is { } nav ? nav.GetListThumbnailAsync(item, px, ct) : Task.FromResult<ThumbnailResult?>(null),
            _thumbnails,
            (item, px, ct) => ActiveNavigation is { } nav ? nav.GetListThumbnailCachePathAsync(item, px, ct) : Task.FromResult<string?>(null))
        { HorizontalAlignment = HorizontalAlignment.Center };
        var displayName = ActiveNavigation?.HomeDirectory is { } homeDirectory
            ? InterfaceLocationNames.Get(entry.FullPath, homeDirectory)
            : null;
        var name = AppTypography.BindFontSize(new FileNameText { Text = displayName ?? entry.DisplayName,
            VerticalAlignment = VerticalAlignment.Center }, AppTypography.Label);
        if (compact)
        {
            button.Margin = new Thickness(0, 0, 6, 2);
            var content = new Grid { ColumnDefinitions = new ColumnDefinitions("32,*") };
            content.Children.Add(image);
            var labels = new StackPanel { Spacing = 2, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            labels.Children.Add(name);
            var timestamp = addedUtc ?? entry.Created.ToUniversalTime();
            var time = new TextBlock { Text = FormatAddedTime(timestamp, DateTime.UtcNow), Classes = { "home-secondary" } };
            ToolTip.SetTip(time, MacExplorer.Services.Impl.LocalizationText.Get("添加于 {0}", timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
            labels.Children.Add(time);
            Grid.SetColumn(labels, 1); content.Children.Add(labels);
            button.Content = content;
        }
        else
        {
            name.TextAlignment = TextAlignment.Center;
            button.Content = CreateGridContent(image, name);
        }
        AutomationProperties.SetName(button, entry.Name + (entry.IsReadable ? "" : MacExplorer.Services.Impl.LocalizationText.Get("，路径不可用")));
        ToolTip.SetTip(button, entry.FullPath + (entry.IsReadable ? "" : "\n" + MacExplorer.Services.Impl.LocalizationText.Get("项目已移动、删除或暂时不可访问")));
        button.Click += async (_, _) => await GuardAsync(() => OpenAsync(entry, beforeOpen));
        AttachLazyContextMenu(button, () => CreateItemContextMenu(entry, tag, beforeOpen));
        return button;
    }

    internal static string FormatAddedTime(DateTime addedUtc, DateTime nowUtc)
    {
        var elapsed = nowUtc - addedUtc;
        if (elapsed.TotalMinutes < 1) return MacExplorer.Services.Impl.LocalizationText.Get("最近添加");
        if (elapsed.TotalHours < 1) return MacExplorer.Services.Impl.LocalizationText.Get("{0} 分钟前", (int)elapsed.TotalMinutes);
        if (elapsed.TotalDays < 1) return MacExplorer.Services.Impl.LocalizationText.Get("{0} 小时前", (int)elapsed.TotalHours);
        if (elapsed.TotalDays < 7) return MacExplorer.Services.Impl.LocalizationText.Get("{0} 天前", (int)elapsed.TotalDays);
        return addedUtc.ToLocalTime().ToString("yyyy-MM-dd");
    }

    internal static Grid CreateGridContent(Control image, TextBlock name)
    {
        // Reserve the same square even when a thumbnail's natural aspect ratio is wide or tall.
        var content = new Grid { RowDefinitions = new RowDefinitions("48,16"), RowSpacing = 3,
            VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new Border { Width = 48, Height = 48, Child = image,
            HorizontalAlignment = HorizontalAlignment.Center });
        name.TextAlignment = TextAlignment.Center;
        name.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(name, 1);
        content.Children.Add(name);
        return content;
    }

    private async Task OpenAsync(FileSystemEntry entry, Action? beforeOpen)
    {
        if (ActiveNavigation is not { } nav) return;
        if (!await Task.Run(() => _files.ExistsAsync(entry.FullPath)))
            throw new FileNotFoundException(MacExplorer.Services.Impl.LocalizationText.Get("项目已移动、删除或暂时不可访问。"), entry.FullPath);
        beforeOpen?.Invoke();
        // Preserve the app's bundle/archive/normal-file activation behavior instead of invoking a shell here.
        await nav.OpenEntryAsync(entry);
    }

    private MenuItem ActionItem(string title, Func<Task> action, bool enabled = true, string? icon = null)
    {
        var item = new MenuItem
        {
            Header = title,
            IsEnabled = enabled,
            Icon = icon == null ? null : new PathIcon { Data = Geometry.Parse(icon), Width = 14, Height = 14, Margin = new Thickness(1) }
        };
        item.Click += async (_, _) => await GuardAsync(action);
        return item;
    }

    private void PopulateItemMenu(ContextMenu menu, FileSystemEntry entry, FileTag? tag, Action? beforeOpen)
    {
        menu.Items.Clear();
        menu.Items.Add(ActionItem(MacExplorer.Services.Impl.LocalizationText.Get("打开"), () => OpenAsync(entry, beforeOpen), entry.IsReadable));
        menu.Items.Add(ActionItem(MacExplorer.Services.Impl.LocalizationText.Get("在文件列表中显示"), async () =>
        {
            if (ActiveNavigation is not { } nav) return;
            beforeOpen?.Invoke();
            await nav.RevealFileAsync(entry);
        }, entry.IsReadable));

        if (!entry.IsDirectory && Path.IsPathFullyQualified(entry.FullPath))
        {
            var commands = _workspace.GetCommands(entry.FullPath);
            if (DistributionChannel.SupportsSystemIntegration && (HomeScriptCommand.IsScript(entry.FullPath) || commands.Count > 0))
            {
                menu.Items.Add(new Separator());
                if (commands.Count > 0)
                {
                    var run = new MenuItem { Header = MacExplorer.Services.Impl.LocalizationText.Get("运行命令"), IsEnabled = entry.IsReadable };
                    foreach (var command in commands)
                    {
                        var captured = command;
                        var item = ActionItem(command.Name, () => RunCommandAsync(entry.FullPath, captured));
                        item.Icon = HomeScriptMenuIcons.Create(command.MenuIcon);
                        ToolTip.SetTip(item, command.Command);
                        run.Items.Add(item);
                    }
                    ContextMenuPopupStyler.Attach(run);
                    menu.Items.Add(run);
                }
                menu.Items.Add(ActionItem(MacExplorer.Services.Impl.LocalizationText.Get("编辑脚本命令…"), () => EditCommandsAsync(entry.FullPath)));
            }
        }
        if (tag != null)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(ActionItem(MacExplorer.Services.Impl.LocalizationText.Get("从此收藏夹移除"), async () =>
            {
                var result = await Task.Run(() => _tags.SetTagAsync([entry.FullPath], tag, false));
                _status(result.PendingFiles > 0 ? MacExplorer.Services.Impl.LocalizationText.Get("已移除收藏，等待同步 Finder。") : MacExplorer.Services.Impl.LocalizationText.Get("已移除收藏，原文件保持不变。"));
            }));
        }
    }

    public ContextMenu CreateFolderMenu(FileTag tag, Action? beforeNavigate = null)
    {
        var menu = new ContextMenu();
        Grid.SetIsSharedSizeScope(menu, true);
        menu.Items.Add(ActionItem(MacExplorer.Services.Impl.LocalizationText.Get("添加文件…"), () => AddAsync(tag, folders: false), icon: Icons.NewFile));
        menu.Items.Add(ActionItem(MacExplorer.Services.Impl.LocalizationText.Get("添加文件夹…"), () => AddAsync(tag, folders: true), icon: Icons.NewFolder));
        menu.Items.Add(ActionItem(MacExplorer.Services.Impl.LocalizationText.Get("在文件列表中打开"), async () =>
        {
            if (ActiveNavigation is not { } nav) return;
            beforeNavigate?.Invoke();
            await nav.NavigateToAsync(tag.VirtualPath);
        }, icon: Icons.Open));
        menu.Items.Add(new Separator());
        menu.Items.Add(ActionItem(MacExplorer.Services.Impl.LocalizationText.Get("重置收藏夹大小"), () =>
        {
            _workspace.SaveLayout(tag, new HomeFolderLayout());
            return Task.CompletedTask;
        }));
        if (tag.IsCustom)
            menu.Items.Add(ActionItem(MacExplorer.Services.Impl.LocalizationText.Get("重命名标签…"), async () =>
            {
                if (_owner is not { } ownerControl || TopLevel.GetTopLevel(ownerControl) is not Window owner) return;
                var name = await new HomeNameDialog(MacExplorer.Services.Impl.LocalizationText.Get("重命名标签"), tag.Name).ShowDialog<string?>(owner);
                if (name != null) await Task.Run(() => _tags.RenameTagAsync(tag, name));
            }, icon: Icons.Rename));
        return menu;
    }

    public async Task AddAsync(FileTag tag, bool folders)
    {
        if (_owner is not { } ownerControl || TopLevel.GetTopLevel(ownerControl) is not { } top) return;
        IReadOnlyList<IStorageItem> items;
        if (folders)
            items = await top.StorageProvider.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
                { Title = MacExplorer.Services.Impl.LocalizationText.Get("收藏文件夹到“{0}”", tag.DisplayName), AllowMultiple = true });
        else
            items = await top.StorageProvider.OpenAuthorizedFilePickerAsync(new FilePickerOpenOptions
                { Title = MacExplorer.Services.Impl.LocalizationText.Get("收藏文件到“{0}”", tag.DisplayName), AllowMultiple = true });
        try { await AddPathsAsync(tag, items.Where(i => i.Path.IsFile).Select(i => i.Path.LocalPath).ToArray()); }
        finally { foreach (var item in items) item.Dispose(); }
    }

    public async Task AddPathsAsync(FileTag tag, IReadOnlyList<string> paths)
    {
        var local = paths.Where(Path.IsPathFullyQualified).Distinct(StringComparer.Ordinal).ToArray();
        if (local.Length == 0) return;
        var result = await Task.Run(() => _tags.SetTagAsync(local, tag, true));
        _status(result.PendingFiles > 0 ? "已收藏，部分文件等待同步 Finder。" : "已收藏，原文件位置保持不变。");
    }

    public async Task EditCommandsAsync(string path)
    {
        if (_owner is { } ownerControl && TopLevel.GetTopLevel(ownerControl) is Window owner)
            await new HomeScriptCommandsDialog(path, _workspace).ShowDialog(owner);
    }

    private async Task RunCommandAsync(string path, HomeScriptCommand command)
    {
        await _runner.RunAsync(path, command);
        _ = _workspace.RecordUseAsync(path);
        _status(MacExplorer.Services.Impl.LocalizationText.Get("已在默认终端中打开：{0}", command.Name));
    }

    public async Task<IReadOnlyList<FileSystemEntry>> LoadEntriesAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0)
            return [];

        var results = new FileSystemEntry[paths.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, paths.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (index, token) =>
            {
                var path = paths[index];
                FileSystemEntry? entry;
                try { entry = await _files.GetEntryAsync(path).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { entry = null; }
                token.ThrowIfCancellationRequested();
                results[index] = entry ?? new FileSystemEntry
                {
                    FullPath = path,
                    Name = Path.GetFileName(path),
                    Extension = Path.GetExtension(path),
                    IsReadable = false,
                    IconKey = "file-generic"
                };
            }).ConfigureAwait(false);
        return results;
    }
}
