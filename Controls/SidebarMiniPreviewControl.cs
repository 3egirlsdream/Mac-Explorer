using System;
using System.Collections.Generic;
using System.Linq;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;

namespace MacExplorer.AwAUI.Controls;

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
                            .Select(f => new SidebarPreviewItem(f.Name, AppIcons.History, "TextSecondaryBrush"))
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
                            .Select(p => new SidebarPreviewItem(p.DisplayName, AppIcons.FolderSolid, "SidebarBrandFolderBrush", CanExpandTree: true))
                            .ToList();
                        sections.Add(new SidebarPreviewSection($"custom_group:{group.Id}", group.Name, items, ShowEmptyHint: items.Count == 0));
                    }
                    break;
                }
            }
        }
        return new SidebarPreviewSnapshot(sections, vm.ShowSidebarFolderTreeExpandButton, vm.UseSidebarCardLayout);
    }

    private static List<SidebarPreviewItem> BuildFavoritesItems(FileListViewModel vm)
    {
        var items = new List<SidebarPreviewItem>();
        foreach (var key in vm.SidebarFavoritesItemOrder)
        {
            switch (key)
            {
                case "username" when vm.ShowSidebarUsername:
                    items.Add(new(vm.UserName, AppIcons.Person, "", "#3B82F6", IsCardTile: true));
                    break;
                case "desktop" when vm.ShowSidebarDesktop:
                    items.Add(new(vm.DesktopName, AppIcons.Desktop, "", "#0EA5E9", IsCardTile: true));
                    break;
                case "documents" when vm.ShowSidebarDocuments:
                    items.Add(new(vm.DocumentsName, AppIcons.FileText, "", "#6366F1", IsCardTile: true));
                    break;
                case "downloads" when vm.ShowSidebarDownloads:
                    items.Add(new(vm.DownloadsName, AppIcons.Download, "", "#10B981", IsCardTile: true));
                    break;
                case "pictures" when vm.ShowSidebarPictures:
                    items.Add(new(vm.PicturesName, AppIcons.Image, "", "#F59E0B", IsCardTile: true));
                    break;
                case "music" when vm.ShowSidebarMusic:
                    items.Add(new(vm.MusicName, AppIcons.Music, "", "#EC4899", IsCardTile: true));
                    break;
            }
        }
        foreach (var pin in vm.PinnedFolders.Take(4))
            items.Add(new(pin.DisplayName, AppIcons.FolderSolid, "SidebarBrandFolderBrush", CanExpandTree: true));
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
                        items.Add(new(disk.DisplayName, AppIcons.ExternalDrive, "SidebarIconVolumeBrush", CanExpandTree: true));
                    break;
                case "icloud" when vm.ShowSidebarICloudItem:
                    items.Add(new(LocalizationText.Get("sidebar.locations.icloud"), AppIcons.Cloud, "", "#0EA5E9"));
                    break;
                case "network" when vm.ShowSidebarNetwork:
                    items.Add(new(LocalizationText.Get("network.title"), AppIcons.Network, "", "#0EA5E9"));
                    break;
                case "applications" when vm.ShowSidebarApplications:
                    items.Add(new(vm.ApplicationsName, AppIcons.Apps, "", "#8B5CF6"));
                    break;
                case "trash" when vm.ShowSidebarTrash:
                    items.Add(new(vm.TrashName, AppIcons.Trash, "", "#94A3B8"));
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
                    items.Add(new(LocalizationText.Get("gitw.title"), AppIcons.GitBranch, "SidebarIconGitBrush",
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
                    items.Add(new(LocalizationText.Get("ui.143"), AppIcons.People, "SidebarIconAiBrush", IsCardTile: true));
                    break;
                case "categories" when vm.ShowSidebarAiCategories:
                    items.Add(new(LocalizationText.Get("ui.152"), AppIcons.Grid, "SidebarIconAiBrush", IsCardTile: true));
                    break;
                case "locations" when vm.ShowSidebarAiLocations:
                    items.Add(new(LocalizationText.Get("ui.163"), AppIcons.Location, "SidebarIconAiBrush", IsCardTile: true));
                    break;
                case "dates" when vm.ShowSidebarAiDates:
                    items.Add(new(LocalizationText.Get("ui.200"), AppIcons.Calendar, "SidebarIconAiBrush", IsCardTile: true));
                    break;
                case "textsearch" when vm.ShowSidebarAiTextSearch:
                    items.Add(new(LocalizationText.Get("ui.196"), AppIcons.Search, "SidebarIconAiBrush", IsCardTile: true, IsFullRowInGrid: true));
                    break;
            }
        }
        return items;
    }
}

/// <summary>
/// 1:1 AwAUI port of Controls/SidebarMiniPreviewControl.cs:
/// lightweight read-only miniature preview of the left sidebar with list &amp; card layouts,
/// Scheme A icon colors, tree-expand chevrons, badges, empty-group hint, and outer-only shadow.
/// </summary>
public sealed class SidebarMiniPreviewControl : global::AwAUI.UI.Component
{
    public SidebarPreviewSnapshot Snapshot { get; set; } = new([], true, false);
    public int Version { get; set; }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other) => other is SidebarMiniPreviewControl;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not SidebarMiniPreviewControl next) return false;
        return Version == next.Version
            && Snapshot.ShowTreeExpandButton == next.Snapshot.ShowTreeExpandButton
            && Snapshot.UseCardLayout == next.Snapshot.UseCardLayout
            && Snapshot.Sections.Count == next.Snapshot.Sections.Count;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not SidebarMiniPreviewControl next) return;
        Snapshot = next.Snapshot;
        Version = next.Version;
        if (IsMounted) Invalidate();
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var themed = ThemeStylesheet.IsThemedBackdrop;

        var host = new Div { Style = "position:relative;overflow:visible;width:100%;" };
        host.Children.Add(OuterShadowSurface.CreateLayer(ShadowPreset.SettingsSurface, 12f, isDarkOverride: dark));

        var cardStyle = "position:relative;z-index:1;border-radius:12px;padding:10px;background:var(--dialog-group-bg);display:flex;flex-direction:column;gap:8px;overflow:hidden;";
        if (themed)
            cardStyle += "backdrop-filter:blur(var(--themed-card-glass-blur));";
        if (dark)
            cardStyle += "border:0.5px solid rgba(255,255,255,0.12);";

        var card = new Div { Style = cardStyle };
        var snapshot = Snapshot;
        var first = true;

        foreach (var section in snapshot.Sections)
        {
            var panel = new Div
            {
                Style = first
                    ? "display:flex;flex-direction:column;gap:1px;"
                    : "display:flex;flex-direction:column;gap:1px;margin-top:2px;"
            };
            first = false;

            var header = new Span(section.Title)
            {
                Style = "font-size:10.5px;font-weight:600;color:var(--sidebar-section-title);margin:0 4px 2px 6px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            };
            panel.Children.Add(header);

            if (section.ShowEmptyHint)
            {
                panel.Children.Add(new Span(LocalizationText.Get("sidebar.settings.empty_group_badge"))
                {
                    Style = "font-size:10.5px;color:var(--text-muted);margin:2px 6px;opacity:0.65;"
                });
            }
            else if (snapshot.UseCardLayout && section.Items.Any(i => i.IsCardTile))
            {
                var tiles = section.Items.Where(i => i.IsCardTile).ToArray();
                var rows = section.Items.Where(i => !i.IsCardTile).ToArray();
                if (section.Key == "locations")
                {
                    foreach (var item in rows)
                        panel.Children.Add(BuildPreviewRow(item, snapshot.ShowTreeExpandButton, dark));
                    panel.Children.Add(BuildPreviewVerticalTileGrid(tiles, dark));
                }
                else
                {
                    panel.Children.Add(BuildPreviewHorizontalGrid(tiles, dark));
                    if (rows.Length > 0)
                    {
                        panel.Children.Add(new Div
                        {
                            Style = "height:1px;background:var(--sidebar-divider);margin:3px 4px 2px 4px;"
                        });
                        foreach (var item in rows)
                            panel.Children.Add(BuildPreviewRow(item, snapshot.ShowTreeExpandButton, dark));
                    }
                }
            }
            else
            {
                foreach (var item in section.Items)
                    panel.Children.Add(BuildPreviewRow(item, snapshot.ShowTreeExpandButton, dark));
            }

            card.Children.Add(panel);
        }

        if (snapshot.Sections.Count == 0)
        {
            card.Children.Add(new Span(LocalizationText.Get("sidebar.settings.hidden_badge"))
            {
                Style = "font-size:11px;color:var(--text-muted);text-align:center;margin:24px 0;"
            });
        }

        host.Children.Add(card);
        return host;
    }

    private static Div BuildPreviewHorizontalGrid(IReadOnlyList<SidebarPreviewItem> items, bool dark)
    {
        var grid = new Div
        {
            Style = "display:grid;grid-template-columns:repeat(2, minmax(0, 1fr));column-gap:4px;row-gap:1px;"
        };

        var i = 0;
        while (i < items.Count)
        {
            var current = items[i];
            if (current.IsFullRowInGrid || i + 1 >= items.Count || items[i + 1].IsFullRowInGrid)
            {
                var cell = BuildPreviewRow(current, showTreeExpandButton: false, dark);
                cell.Style = $"{cell.Style.Text};grid-column:span 2;";
                grid.Children.Add(cell);
                i++;
            }
            else
            {
                grid.Children.Add(BuildPreviewRow(current, showTreeExpandButton: false, dark));
                grid.Children.Add(BuildPreviewRow(items[i + 1], showTreeExpandButton: false, dark));
                i += 2;
            }
        }
        return grid;
    }

    private static Div BuildPreviewVerticalTileGrid(IReadOnlyList<SidebarPreviewItem> items, bool dark)
    {
        var cols = items.Count <= 1 ? 1 : (items.Count == 2 ? 2 : 3);
        var grid = new Div
        {
            Style = $"display:grid;grid-template-columns:repeat({cols}, minmax(0, 1fr));column-gap:4px;row-gap:2px;margin-top:2px;"
        };

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var col = i % cols;
            var span = i == items.Count - 1 ? cols - col : 1;

            var tile = new Div
            {
                Style = span > 1
                    ? $"border-radius:5px;padding:4px 2px;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:2px;grid-column:span {span};min-width:0;"
                    : "border-radius:5px;padding:4px 2px;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:2px;min-width:0;"
            };
            tile.Attributes["title"] = item.Label;
            tile.Children.Add(FluentIcon.Create(
                string.IsNullOrWhiteSpace(item.IconData) ? AppIcons.FolderSolid : item.IconData,
                12,
                ResolveIconColor(item, dark)));
            tile.Children.Add(new Span(item.Label)
            {
                Style = "font-size:9.5px;color:var(--text-primary);text-align:center;max-width:100%;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            grid.Children.Add(tile);
        }
        return grid;
    }

    private static Div BuildPreviewRow(SidebarPreviewItem item, bool showTreeExpandButton, bool dark)
    {
        var hasChevron = showTreeExpandButton && item.CanExpandTree;
        var row = new Div
        {
            Style = "border-radius:5px;padding:3px 6px;display:flex;flex-direction:row;align-items:center;gap:5px;min-width:0;"
        };

        var leading = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:3px;flex-shrink:0;"
        };
        if (hasChevron)
        {
            leading.Children.Add(FluentIcon.Create(
                AppIcons.ChevronRight,
                8,
                dark ? "#7C8494" : "#94A0B0"));
        }
        leading.Children.Add(FluentIcon.Create(
            string.IsNullOrWhiteSpace(item.IconData) ? AppIcons.FolderSolid : item.IconData,
            12,
            ResolveIconColor(item, dark)));
        row.Children.Add(leading);

        row.Children.Add(new Span(item.Label)
        {
            Style = "flex:1;min-width:0;font-size:11.5px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });

        if (!string.IsNullOrEmpty(item.BadgeText))
        {
            row.Children.Add(new Span(item.BadgeText)
            {
                Style = "min-width:15px;height:15px;padding:0 4px;border-radius:999px;background:var(--sidebar-badge-bg);color:var(--accent);font-size:9.5px;font-weight:600;display:inline-flex;align-items:center;justify-content:center;flex-shrink:0;"
            });
        }

        return row;
    }

    private static string ResolveIconColor(SidebarPreviewItem item, bool dark)
    {
        if (!string.IsNullOrEmpty(item.IconBrushKey))
        {
            return item.IconBrushKey switch
            {
                "SidebarBrandFolderBrush" => dark ? "#59DBFE" : "#29C5F6",
                "SidebarIconVolumeBrush" => dark ? "#94A3B8" : "#64748B",
                "SidebarIconGitBrush" => dark ? "#FB923C" : "#F97316",
                "SidebarIconAiBrush" => dark ? "#818CF8" : "#6366F1",
                "TextSecondaryBrush" => dark ? "#B8BEC8" : "#4A505A",
                "TextMutedBrush" => dark ? "#A4AAB5" : "#59606B",
                _ => dark ? "#B8BEC8" : "#4A505A"
            };
        }
        if (!string.IsNullOrEmpty(item.FallbackHex))
            return item.FallbackHex;
        return dark ? "#B8BEC8" : "#4A505A";
    }
}
