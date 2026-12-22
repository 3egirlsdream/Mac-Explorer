using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;

namespace MacExplorer.Controls;

public sealed record SidebarPreviewItem(
    string Label,
    string IconData,
    string IconBrushKey,
    string? FallbackHex = null,
    bool CanExpandTree = false,
    string? BadgeText = null,
    bool IsCardTile = false,
    bool IsFullRowInGrid = false);

public sealed record SidebarPreviewSection(
    string Key,
    string Title,
    IReadOnlyList<SidebarPreviewItem> Items,
    bool ShowEmptyHint = false);

public sealed record SidebarPreviewSnapshot(
    IReadOnlyList<SidebarPreviewSection> Sections,
    bool ShowTreeExpandButton,
    bool UseCardLayout = false)
{
    public static SidebarPreviewSnapshot FromViewModel(FileListViewModel vm)
    {
        var sections = new List<SidebarPreviewSection>();
        foreach (var key in vm.SidebarSectionOrder)
        {
            switch (key)
            {
                case "favorites":
                {
                    var items = BuildFavoritesItems(vm);
                    if (items.Count > 0)
                        sections.Add(new SidebarPreviewSection(key, LocalizationText.Get("ui.318"), items));
                    break;
                }
                case "recent_files":
                {
                    if (vm.ShowSidebarRecentFiles && vm.RecentOpenedFiles.Count > 0)
                    {
                        var items = vm.RecentOpenedFiles
                            .Take(4)
                            .Select(f => new SidebarPreviewItem(f.Name, Assets.Icons.History, "TextSecondaryBrush"))
                            .ToList();
                        sections.Add(new SidebarPreviewSection(key, LocalizationText.Get("sidebar.recent_files.title"), items));
                    }
                    break;
                }
                case "locations":
                {
                    var items = BuildLocationsItems(vm);
                    if (items.Count > 0)
                        sections.Add(new SidebarPreviewSection(key, vm.LocationsSectionTitle, items));
                    break;
                }
                case "mounts":
                {
                    if (vm.ShowSidebarMountsSectionEnabled && vm.ExternalVolumes.Count > 0)
                    {
                        var items = vm.ExternalVolumes
                            .Take(3)
                            .Select(v => new SidebarPreviewItem(v.DisplayName, v.IconData, "", "#14B8A6"))
                            .ToList();
                        sections.Add(new SidebarPreviewSection(key, LocalizationText.Get("network.mounts"), items));
                    }
                    break;
                }
                case "plugins":
                {
                    var items = BuildPluginItems(vm);
                    if (items.Count > 0)
                        sections.Add(new SidebarPreviewSection(key, LocalizationText.Get("ui.183"), items));
                    break;
                }
                case "ai":
                {
                    if (AiViewModel.IsSupportedOnCurrentPlatform)
                    {
                        var items = BuildAiItems(vm);
                        if (items.Count > 0)
                            sections.Add(new SidebarPreviewSection(key, LocalizationText.Get("ui.131"), items));
                    }
                    break;
                }
                case "custom_groups":
                {
                    foreach (var group in vm.CustomGroups)
                    {
                        var items = group.Folders
                            .Take(3)
                            .Select(p => new SidebarPreviewItem(p.DisplayName, Assets.Icons.FolderSolid, "SidebarBrandFolderBrush", CanExpandTree: true))
                            .ToList();
                        sections.Add(new SidebarPreviewSection($"custom_group:{group.Id}", group.Name, items, ShowEmptyHint: items.Count == 0));
                    }
                    break;
                }
            }
        }
        return new SidebarPreviewSnapshot(sections, vm.ShowSidebarFolderTreeExpandButton, vm.UseSidebarCardLayout);
    }

    public static SidebarPreviewSnapshot FromPreset(SidebarOnboardingPreset preset, FileListViewModel? vm = null)
    {
        var isMac = !OperatingSystem.IsWindows();
        var aiSupported = AiViewModel.IsSupportedOnCurrentPlatform;
        var userName = !string.IsNullOrWhiteSpace(vm?.UserName) ? vm.UserName : Environment.UserName;
        var sysDisk = !string.IsNullOrWhiteSpace(vm?.VolumeName)
            ? vm.VolumeName
            : (isMac ? "Macintosh HD" : Platforms.Abstractions.PlatformPath.FormatWindowsDriveName(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\"));
        var locationsTitle = LocalizationText.Get(isMac ? "sidebar.locations.this_mac" : "sidebar.locations.this_pc");
        var trashLabel = isMac ? LocalizationText.Get("废纸篓") : "回收站";

        var showTree = preset != SidebarOnboardingPreset.Minimal;
        var sections = new List<SidebarPreviewSection>();

        var favItems = new List<SidebarPreviewItem>();
        if (preset != SidebarOnboardingPreset.Minimal)
            favItems.Add(new SidebarPreviewItem(userName, Assets.Icons.Person, "", "#3B82F6"));
        favItems.Add(new SidebarPreviewItem(LocalizationText.Get("桌面"), Assets.Icons.Desktop, "", "#0EA5E9"));
        favItems.Add(new SidebarPreviewItem(LocalizationText.Get("文稿"), Assets.Icons.FileText, "", "#6366F1"));
        favItems.Add(new SidebarPreviewItem(LocalizationText.Get("下载"), Assets.Icons.Download, "", "#10B981"));
        if (preset != SidebarOnboardingPreset.Minimal)
        {
            favItems.Add(new SidebarPreviewItem(LocalizationText.Get("图片"), Assets.Icons.Image, "", "#F59E0B"));
            favItems.Add(new SidebarPreviewItem(LocalizationText.Get("音乐"), Assets.Icons.Music, "", "#EC4899"));
            favItems.Add(new SidebarPreviewItem(LocalizationText.Get("sidebar.settings.pinned_folders_sub"), Assets.Icons.FolderSolid, "SidebarBrandFolderBrush", CanExpandTree: true));
        }
        sections.Add(new SidebarPreviewSection("favorites", LocalizationText.Get("ui.318"), favItems));

        var locItems = new List<SidebarPreviewItem>
        {
            new(sysDisk, Assets.Icons.ExternalDrive, "SidebarIconVolumeBrush", CanExpandTree: true)
        };
        if (preset != SidebarOnboardingPreset.Minimal)
        {
            if (!isMac && vm != null)
            {
                foreach (var disk in vm.LocalDiskTreeItems.Where(d => !d.IsSystemDisk).Take(2))
                    locItems.Add(new SidebarPreviewItem(disk.DisplayName, Assets.Icons.ExternalDrive, "SidebarIconVolumeBrush", CanExpandTree: true));
            }
            locItems.Add(new SidebarPreviewItem(LocalizationText.Get("network.title"), Assets.Icons.Network, "", "#0EA5E9"));
            if (isMac)
                locItems.Add(new SidebarPreviewItem(LocalizationText.Get("应用程序"), Assets.Icons.Apps, "", "#8B5CF6"));
        }
        locItems.Add(new SidebarPreviewItem(trashLabel, Assets.Icons.Trash, "", "#94A3B8"));
        sections.Add(new SidebarPreviewSection("locations", locationsTitle, locItems));

        if (preset != SidebarOnboardingPreset.Minimal)
        {
            sections.Add(new SidebarPreviewSection("plugins", LocalizationText.Get("ui.183"),
            [
                new SidebarPreviewItem(LocalizationText.Get("gitw.title"), Assets.Icons.GitBranch, "SidebarIconGitBrush", BadgeText: "2")
            ]));
        }

        if (preset == SidebarOnboardingPreset.Full && aiSupported)
        {
            sections.Add(new SidebarPreviewSection("ai", LocalizationText.Get("ui.131"),
            [
                new SidebarPreviewItem(LocalizationText.Get("ui.143"), Assets.Icons.People, "SidebarIconAiBrush"),
                new SidebarPreviewItem(LocalizationText.Get("ui.152"), Assets.Icons.Grid, "SidebarIconAiBrush"),
                new SidebarPreviewItem(LocalizationText.Get("ui.196"), Assets.Icons.Search, "SidebarIconAiBrush")
            ]));
        }

        return new SidebarPreviewSnapshot(sections, showTree);
    }

    private static List<SidebarPreviewItem> BuildFavoritesItems(FileListViewModel vm)
    {
        var items = new List<SidebarPreviewItem>();
        foreach (var key in vm.SidebarFavoritesItemOrder)
        {
            switch (key)
            {
                case "username" when vm.ShowSidebarUsername:
                    items.Add(new(vm.UserName, Assets.Icons.Person, "", "#3B82F6", IsCardTile: true));
                    break;
                case "desktop" when vm.ShowSidebarDesktop:
                    items.Add(new(vm.DesktopName, Assets.Icons.Desktop, "", "#0EA5E9", IsCardTile: true));
                    break;
                case "documents" when vm.ShowSidebarDocuments:
                    items.Add(new(vm.DocumentsName, Assets.Icons.FileText, "", "#6366F1", IsCardTile: true));
                    break;
                case "downloads" when vm.ShowSidebarDownloads:
                    items.Add(new(vm.DownloadsName, Assets.Icons.Download, "", "#10B981", IsCardTile: true));
                    break;
                case "pictures" when vm.ShowSidebarPictures:
                    items.Add(new(vm.PicturesName, Assets.Icons.Image, "", "#F59E0B", IsCardTile: true));
                    break;
                case "music" when vm.ShowSidebarMusic:
                    items.Add(new(vm.MusicName, Assets.Icons.Music, "", "#EC4899", IsCardTile: true));
                    break;
            }
        }
        foreach (var pin in vm.PinnedFolders.Take(4))
            items.Add(new(pin.DisplayName, Assets.Icons.FolderSolid, "SidebarBrandFolderBrush", CanExpandTree: true));
        return items;
    }

    private static List<SidebarPreviewItem> BuildLocationsItems(FileListViewModel vm)
    {
        var items = new List<SidebarPreviewItem>();
        foreach (var key in vm.SidebarLocationsItemOrder)
        {
            switch (key)
            {
                case "disks":
                    foreach (var disk in vm.VisibleLocalDiskTreeItems.Take(4))
                        items.Add(new(disk.DisplayName, Assets.Icons.ExternalDrive, "SidebarIconVolumeBrush", CanExpandTree: true));
                    break;
                case "icloud" when vm.ShowSidebarICloudItem:
                    items.Add(new(LocalizationText.Get("sidebar.locations.icloud"), Assets.Icons.Cloud, "", "#0EA5E9"));
                    break;
                case "network" when vm.ShowSidebarNetwork:
                    items.Add(new(LocalizationText.Get("network.title"), Assets.Icons.Network, "", "#0EA5E9"));
                    break;
                case "applications" when vm.ShowSidebarApplications:
                    items.Add(new(vm.ApplicationsName, Assets.Icons.Apps, "", "#8B5CF6"));
                    break;
                case "trash" when vm.ShowSidebarTrash:
                    items.Add(new(vm.TrashName, Assets.Icons.Trash, "", "#94A3B8"));
                    break;
            }
        }
        return items;
    }

    private static List<SidebarPreviewItem> BuildPluginItems(FileListViewModel vm)
    {
        var byRoute = vm.PluginSidebarItems.ToDictionary(i => i.VirtualRoute, StringComparer.Ordinal);
        var items = new List<SidebarPreviewItem>();
        foreach (var route in vm.PluginSidebarItemOrder)
        {
            if (string.Equals(route, VirtualPath.Git, StringComparison.Ordinal))
            {
                if (vm.ShowSidebarGitWorkspace)
                    items.Add(new(LocalizationText.Get("gitw.title"), Assets.Icons.GitBranch, "SidebarIconGitBrush",
                        BadgeText: vm.HasGitDirtyRepositories ? vm.GitDirtyRepositoryCount.ToString() : null));
            }
            else if (byRoute.TryGetValue(route, out var plugin))
            {
                items.Add(new(plugin.Title, plugin.IconData, "SidebarIconGitBrush",
                    BadgeText: plugin.HasBadge ? plugin.BadgeCount.ToString() : null));
            }
        }
        return items;
    }

    private static List<SidebarPreviewItem> BuildAiItems(FileListViewModel vm)
    {
        var items = new List<SidebarPreviewItem>();
        foreach (var key in vm.SidebarAiItemOrder)
        {
            switch (key)
            {
                case "people" when vm.ShowSidebarAiPeople:
                    items.Add(new(LocalizationText.Get("ui.143"), Assets.Icons.People, "SidebarIconAiBrush", IsCardTile: true));
                    break;
                case "categories" when vm.ShowSidebarAiCategories:
                    items.Add(new(LocalizationText.Get("ui.152"), Assets.Icons.Grid, "SidebarIconAiBrush", IsCardTile: true));
                    break;
                case "locations" when vm.ShowSidebarAiLocations:
                    items.Add(new(LocalizationText.Get("ui.163"), Assets.Icons.Location, "SidebarIconAiBrush", IsCardTile: true));
                    break;
                case "dates" when vm.ShowSidebarAiDates:
                    items.Add(new(LocalizationText.Get("ui.200"), Assets.Icons.Calendar, "SidebarIconAiBrush", IsCardTile: true));
                    break;
                case "textsearch" when vm.ShowSidebarAiTextSearch:
                    items.Add(new(LocalizationText.Get("ui.196"), Assets.Icons.Search, "SidebarIconAiBrush", IsCardTile: true, IsFullRowInGrid: true));
                    break;
            }
        }
        return items;
    }
}

/// <summary>
/// Shared lightweight read-only miniature preview of the left sidebar used in both onboarding and settings.
/// </summary>
public sealed class SidebarMiniPreviewControl : Border
{
    private readonly StackPanel _content;

    public SidebarMiniPreviewControl()
    {
        CornerRadius = new CornerRadius(12);
        Padding = new Thickness(10, 10, 10, 10);
        ClipToBounds = false;
        this.Bind(BackgroundProperty, new DynamicResourceExtension("DialogGroupBrush"));
        this.Bind(BoxShadowProperty, new DynamicResourceExtension("SettingsSurfaceShadow"));

        _content = new StackPanel { Spacing = 8 };
        Child = _content;
    }

    public void Update(SidebarPreviewSnapshot snapshot)
    {
        _content.Children.Clear();

        var first = true;
        foreach (var section in snapshot.Sections)
        {
            var panel = new StackPanel
            {
                Spacing = 1,
                Margin = first ? default : new Thickness(0, 2, 0, 0)
            };
            first = false;

            var header = new TextBlock
            {
                Text = section.Title,
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(6, 0, 4, 2),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            header.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("SidebarSectionTitleBrush"));
            panel.Children.Add(header);

            if (section.ShowEmptyHint)
            {
                var empty = new TextBlock
                {
                    Text = LocalizationText.Get("sidebar.settings.empty_group_badge"),
                    FontSize = 10.5,
                    Margin = new Thickness(6, 2, 6, 2),
                    Opacity = 0.65
                };
                empty.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextMutedBrush"));
                panel.Children.Add(empty);
            }
            else if (snapshot.UseCardLayout && section.Items.Any(i => i.IsCardTile))
            {
                var tiles = section.Items.Where(i => i.IsCardTile).ToArray();
                var rows = section.Items.Where(i => !i.IsCardTile).ToArray();
                if (section.Key == "locations")
                {
                    foreach (var item in rows)
                        panel.Children.Add(BuildPreviewRow(item, snapshot.ShowTreeExpandButton));
                    panel.Children.Add(BuildPreviewVerticalTileGrid(tiles));
                }
                else
                {
                    panel.Children.Add(BuildPreviewHorizontalGrid(tiles));
                    if (rows.Length > 0)
                    {
                        var divider = new Border { Height = 1, Margin = new Thickness(4, 3, 4, 2) };
                        divider.Bind(BackgroundProperty, new DynamicResourceExtension("SidebarDividerBrush"));
                        panel.Children.Add(divider);
                        foreach (var item in rows)
                            panel.Children.Add(BuildPreviewRow(item, snapshot.ShowTreeExpandButton));
                    }
                }
            }
            else
            {
                foreach (var item in section.Items)
                    panel.Children.Add(BuildPreviewRow(item, snapshot.ShowTreeExpandButton));
            }

            _content.Children.Add(panel);
        }

        if (_content.Children.Count == 0)
        {
            var emptyAll = new TextBlock
            {
                Text = LocalizationText.Get("sidebar.settings.hidden_badge"),
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 24, 0, 24)
            };
            emptyAll.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextMutedBrush"));
            _content.Children.Add(emptyAll);
        }
    }

    private static Grid BuildPreviewHorizontalGrid(IReadOnlyList<SidebarPreviewItem> items)
    {
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 1 };
        grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

        var row = 0;
        var i = 0;
        while (i < items.Count)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var current = items[i];
            if (current.IsFullRowInGrid || i + 1 >= items.Count || items[i + 1].IsFullRowInGrid)
            {
                var cell = BuildPreviewRow(current, showTreeExpandButton: false);
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, 0);
                Grid.SetColumnSpan(cell, 2);
                grid.Children.Add(cell);
                i++;
            }
            else
            {
                var left = BuildPreviewRow(current, showTreeExpandButton: false);
                Grid.SetRow(left, row);
                Grid.SetColumn(left, 0);
                grid.Children.Add(left);

                var right = BuildPreviewRow(items[i + 1], showTreeExpandButton: false);
                Grid.SetRow(right, row);
                Grid.SetColumn(right, 1);
                grid.Children.Add(right);
                i += 2;
            }
            row++;
        }
        return grid;
    }

    private static Grid BuildPreviewVerticalTileGrid(IReadOnlyList<SidebarPreviewItem> items)
    {
        var cols = items.Count <= 1 ? 1 : (items.Count == 2 ? 2 : 3);
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 2, Margin = new Thickness(0, 2, 0, 0) };
        for (var c = 0; c < cols; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        var rows = (int)Math.Ceiling(items.Count / (double)cols);
        for (var r = 0; r < rows; r++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var row = i / cols;
            var col = i % cols;
            var span = i == items.Count - 1 ? cols - col : 1;

            var stack = new StackPanel
            {
                Spacing = 2,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            stack.Children.Add(CreatePreviewIcon(item, 12, HorizontalAlignment.Center));
            var label = new TextBlock
            {
                Text = item.Label,
                FontSize = 9.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextPrimaryBrush"));
            stack.Children.Add(label);

            var tile = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(2, 4),
                Child = stack
            };
            ToolTip.SetTip(tile, item.Label);
            Grid.SetRow(tile, row);
            Grid.SetColumn(tile, col);
            Grid.SetColumnSpan(tile, span);
            grid.Children.Add(tile);
        }
        return grid;
    }

    private static PathIcon CreatePreviewIcon(SidebarPreviewItem item, double size, HorizontalAlignment alignment)
    {
        var icon = new PathIcon
        {
            Data = Geometry.Parse(string.IsNullOrWhiteSpace(item.IconData) ? Assets.Icons.FolderSolid : item.IconData),
            Width = size,
            Height = size,
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!string.IsNullOrEmpty(item.IconBrushKey))
            icon.Bind(PathIcon.ForegroundProperty, new DynamicResourceExtension(item.IconBrushKey));
        else if (!string.IsNullOrEmpty(item.FallbackHex) && Color.TryParse(item.FallbackHex, out var color))
            icon.Foreground = new SolidColorBrush(color);
        return icon;
    }

    private static Border BuildPreviewRow(SidebarPreviewItem item, bool showTreeExpandButton)
    {
        var hasChevron = showTreeExpandButton && item.CanExpandTree;
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };

        var leading = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (hasChevron)
        {
            var chevron = new PathIcon
            {
                Data = Geometry.Parse(Assets.Icons.ChevronRight),
                Width = 8,
                Height = 8,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            chevron.Bind(PathIcon.ForegroundProperty, new DynamicResourceExtension("SidebarChevronBrush"));
            leading.Children.Add(chevron);
        }

        var icon = new PathIcon
        {
            Data = Geometry.Parse(string.IsNullOrWhiteSpace(item.IconData) ? Assets.Icons.FolderSolid : item.IconData),
            Width = 12,
            Height = 12,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!string.IsNullOrEmpty(item.IconBrushKey))
            icon.Bind(PathIcon.ForegroundProperty, new DynamicResourceExtension(item.IconBrushKey));
        else if (!string.IsNullOrEmpty(item.FallbackHex) && Color.TryParse(item.FallbackHex, out var color))
            icon.Foreground = new SolidColorBrush(color);
        leading.Children.Add(icon);
        grid.Children.Add(leading);

        var text = new TextBlock
        {
            Text = item.Label,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextPrimaryBrush"));
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        if (!string.IsNullOrEmpty(item.BadgeText))
        {
            var badge = new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(4, 0),
                MinWidth = 15,
                Height = 15,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = item.BadgeText,
                    FontSize = 9.5,
                    FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            badge.Bind(BackgroundProperty, new DynamicResourceExtension("SidebarCountBadgeBg"));
            ((TextBlock)badge.Child!).Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AccentBrush"));
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }

        return new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 3, 6, 3),
            Child = grid
        };
    }
}
