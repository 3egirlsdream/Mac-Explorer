using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views.Dialogs;

namespace MacExplorer.Views;

public partial class SettingsView
{
    private readonly HashSet<string> _collapsedSidebarConfigSections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Border> _sidebarSectionBadges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToggleSwitch> _sidebarConfigItemToggles = new(StringComparer.Ordinal);
    private FileListViewModel? _sidebarSubscribedVm;
    private string? _draggingSidebarSectionKey;
    private IPointer? _sidebarSectionDragPointer;
    private Border? _sidebarSectionDragCard;
    private Border? _sidebarSectionHoverCard;
    private bool _sidebarSectionHoverAfter;
    private bool _rebuildingSidebarPage;
    private bool _updatingSidebarToggleInPlace;

    private StackPanel SidebarSectionsEditorHost => GetPageControl<StackPanel>("sidebar", "SidebarSectionsEditorHost");
    private SidebarMiniPreviewControl SidebarSettingsPreview => GetPageControl<SidebarMiniPreviewControl>("sidebar", "SidebarSettingsPreview");
    private ToggleSwitch ShowSidebarFolderTreeExpandToggle => GetPageControl<ToggleSwitch>("sidebar", "ShowSidebarFolderTreeExpandToggle");
    private Button SidebarLayoutListButton => GetPageControl<Button>("sidebar", "SidebarLayoutListButton");
    private Button SidebarLayoutCardsButton => GetPageControl<Button>("sidebar", "SidebarLayoutCardsButton");
    private Grid SidebarEditorGrid => GetPageControl<Grid>("sidebar", "SidebarEditorGrid");
    private StackPanel SidebarPreviewPane => GetPageControl<StackPanel>("sidebar", "SidebarPreviewPane");

    private void InitializeSidebarConfigPage()
    {
        AttachSidebarConfigViewModel();
        ShowSidebarFolderTreeExpandToggle.IsChecked = _settingsService.Get("sidebar_show_folder_tree_expand_button", true);
        _sidebarToggles["sidebar_show_folder_tree_expand_button"] = ShowSidebarFolderTreeExpandToggle;
        SyncSidebarLayoutModeButtons();
        RebuildSidebarConfigCards();
        UpdateSidebarResponsiveLayout(GetPageControl<StackPanel>("sidebar", "PanelSidebar").Bounds.Width);
    }

    private void AttachSidebarConfigViewModel()
    {
        var vm = ViewModel;
        if (ReferenceEquals(_sidebarSubscribedVm, vm)) return;
        DetachSidebarConfigViewModel();
        if (vm == null) return;
        _sidebarSubscribedVm = vm;
        _sidebarSubscribedVm.PropertyChanged += OnSidebarConfigVmPropertyChanged;
        _sidebarSubscribedVm.LocalVolumes.CollectionChanged += OnSidebarConfigCollectionChanged;
        _sidebarSubscribedVm.ExternalVolumes.CollectionChanged += OnSidebarConfigCollectionChanged;
        _sidebarSubscribedVm.PinnedFolders.CollectionChanged += OnSidebarConfigCollectionChanged;
    }

    private void DetachSidebarConfigViewModel()
    {
        if (_sidebarSubscribedVm == null) return;
        _sidebarSubscribedVm.PropertyChanged -= OnSidebarConfigVmPropertyChanged;
        _sidebarSubscribedVm.LocalVolumes.CollectionChanged -= OnSidebarConfigCollectionChanged;
        _sidebarSubscribedVm.ExternalVolumes.CollectionChanged -= OnSidebarConfigCollectionChanged;
        _sidebarSubscribedVm.PinnedFolders.CollectionChanged -= OnSidebarConfigCollectionChanged;
        _sidebarSubscribedVm = null;
    }

    private void OnSidebarConfigCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed || !IsPageLoaded("sidebar") || _rebuildingSidebarPage) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && IsPageLoaded("sidebar"))
                RebuildSidebarConfigCards();
        });
    }

    private void OnSidebarConfigVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || !IsPageLoaded("sidebar") || _rebuildingSidebarPage) return;
        if (e.PropertyName is nameof(FileListViewModel.CustomGroups)
            or nameof(FileListViewModel.PinnedFolders)
            or nameof(FileListViewModel.AllPinnedFolders)
            or nameof(FileListViewModel.SidebarSectionOrder)
            or nameof(FileListViewModel.SidebarFavoritesItemOrder)
            or nameof(FileListViewModel.SidebarLocationsItemOrder)
            or nameof(FileListViewModel.SidebarAiItemOrder)
            or nameof(FileListViewModel.PluginSidebarItemOrder)
            or nameof(FileListViewModel.LocalDiskTreeItems))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && IsPageLoaded("sidebar"))
                    RebuildSidebarConfigCards();
            });
        }
        else if (e.PropertyName is nameof(FileListViewModel.VisibleLocalDiskTreeItems)
                 or nameof(FileListViewModel.ShowSidebarPluginsSection)
                 or nameof(FileListViewModel.ShowSidebarRecentFilesSection)
                 or nameof(FileListViewModel.VisibleSidebarRecentFilesCount)
                 or nameof(FileListViewModel.LocationsSectionTitle)
                 or nameof(FileListViewModel.SidebarLayoutMode)
                 or nameof(FileListViewModel.UseSidebarCardLayout)
                 or "SidebarVisibilityChanged")
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && IsPageLoaded("sidebar"))
                {
                    SyncSidebarLayoutModeButtons();
                    RefreshSidebarBadgesAndPreview();
                }
            });
        }
    }

    private void OnSidebarConfigSettingChanged(string key)
    {
        if (_disposed || !IsPageLoaded("sidebar") || _rebuildingSidebarPage || _updatingSidebarToggleInPlace) return;
        if (!key.StartsWith("sidebar_", StringComparison.Ordinal)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !IsPageLoaded("sidebar") || _updatingSidebarToggleInPlace) return;
            var initializing = _initializing;
            _initializing = true;
            try
            {
                if (key == "sidebar_show_folder_tree_expand_button")
                {
                    var expected = _settingsService.Get(key, true);
                    if (ShowSidebarFolderTreeExpandToggle.IsChecked != expected)
                        ShowSidebarFolderTreeExpandToggle.IsChecked = expected;
                    RefreshSidebarPreviewOnly();
                    return;
                }

                if (key == FileListViewModel.SidebarLayoutModeSettingKey)
                {
                    SyncSidebarLayoutModeButtons();
                    RefreshSidebarPreviewOnly();
                    return;
                }

                if (key is FileListViewModel.SidebarSectionOrderSettingKey
                    or FileListViewModel.SidebarFavoritesItemOrderSettingKey
                    or FileListViewModel.SidebarLocationsItemOrderSettingKey
                    or FileListViewModel.SidebarAiItemOrderSettingKey
                    or FileListViewModel.SidebarPluginItemOrderSettingKey)
                {
                    RebuildSidebarConfigCards();
                    return;
                }

                if (_sidebarConfigItemToggles.TryGetValue(key, out var toggle))
                {
                    var defaultVal = key != FileListViewModel.SidebarShowRecentFilesSettingKey;
                    var expected = _settingsService.Get(key, defaultVal);
                    if (toggle.IsChecked != expected)
                        toggle.IsChecked = expected;
                }
                RefreshSidebarBadgesAndPreview();
            }
            finally { _initializing = initializing; }
        });
    }

    private void SyncSidebarLayoutModeButtons()
    {
        if (!IsPageLoaded("sidebar")) return;
        var isCards = FileListViewModel.NormalizeSidebarLayoutMode(
            _settingsService.Get(FileListViewModel.SidebarLayoutModeSettingKey, FileListViewModel.SidebarLayoutList))
            == FileListViewModel.SidebarLayoutCards;
        SidebarLayoutListButton.Classes.Set("active", !isCards);
        SidebarLayoutCardsButton.Classes.Set("active", isCards);
    }

    private void OnSidebarLayoutModeClicked(object? sender, RoutedEventArgs e)
    {
        if (_initializing || sender is not Button { Tag: string rawMode }) return;
        var mode = FileListViewModel.NormalizeSidebarLayoutMode(rawMode);
        _updatingSidebarToggleInPlace = true;
        try
        {
            _settingsService.Set(FileListViewModel.SidebarLayoutModeSettingKey, mode);
            ViewModel?.LoadSidebarVisibility();
            ViewModel?.NotifySidebarVisibilityChanged();
            SyncSidebarLayoutModeButtons();
            RefreshSidebarPreviewOnly();
        }
        finally { _updatingSidebarToggleInPlace = false; }
    }

    private void RefreshSidebarPreviewOnly()
    {
        if (!IsPageLoaded("sidebar")) return;
        if (ViewModel != null)
            SidebarSettingsPreview.Update(SidebarPreviewSnapshot.FromViewModel(ViewModel));
        else
        {
            var useCards = FileListViewModel.NormalizeSidebarLayoutMode(
                _settingsService.Get(FileListViewModel.SidebarLayoutModeSettingKey, FileListViewModel.SidebarLayoutList))
                == FileListViewModel.SidebarLayoutCards;
            SidebarSettingsPreview.Update(SidebarPreviewSnapshot.FromPreset(SidebarOnboardingPreset.Recommended) with { UseCardLayout = useCards });
        }
    }

    private void RefreshSidebarBadgesAndPreview()
    {
        if (!IsPageLoaded("sidebar")) return;
        foreach (var (sectionKey, badge) in _sidebarSectionBadges)
        {
            var (_, badgeText, allHidden) = GetSectionMeta(sectionKey);
            if (badge.Child is TextBlock text) text.Text = badgeText;
            badge.Classes.Set("hidden", allHidden);
        }
        RefreshSidebarPreviewOnly();
    }

    private void OnSidebarPageSizeChanged(object? sender, SizeChangedEventArgs e)
        => UpdateSidebarResponsiveLayout(e.NewSize.Width);

    private void UpdateSidebarResponsiveLayout(double width)
    {
        if (!IsPageLoaded("sidebar") || width <= 0) return;
        var narrow = width < 700;
        var grid = SidebarEditorGrid;
        var preview = SidebarPreviewPane;
        if (narrow)
        {
            grid.ColumnDefinitions = new ColumnDefinitions("*");
            grid.RowDefinitions = new RowDefinitions("Auto,Auto");
            grid.ColumnSpacing = 0;
            grid.RowSpacing = 12;
            Grid.SetColumn(preview, 0);
            Grid.SetRow(preview, 1);
        }
        else
        {
            grid.ColumnDefinitions = new ColumnDefinitions("*,228");
            grid.RowDefinitions = new RowDefinitions("Auto");
            grid.ColumnSpacing = 14;
            grid.RowSpacing = 0;
            Grid.SetColumn(preview, 1);
            Grid.SetRow(preview, 0);
        }
    }

    private async void OnResetSidebarDefaults(object? sender, RoutedEventArgs e)
    {
        if (HostWindow is not { } owner) return;
        var dialog = new ConfirmDialog(
            "sidebar.settings.reset_defaults",
            LocalizationText.Get("sidebar.settings.reset_confirm"),
            "sidebar.settings.reset_defaults");
        if (!await dialog.ShowDialog<bool>(owner)) return;

        if (ViewModel != null)
        {
            ViewModel.ResetSidebarDefaults();
        }
        else
        {
            _settingsService.Set("sidebar_show_folder_tree_expand_button", true);
            _settingsService.Set(FileListViewModel.SidebarLayoutModeSettingKey, FileListViewModel.SidebarLayoutList);
            _settingsService.Set(FileListViewModel.SidebarSectionOrderSettingKey,
                string.Join(",", FileListViewModel.DefaultSidebarSectionOrder));
        }

        var initializing = _initializing;
        _initializing = true;
        try
        {
            ShowSidebarFolderTreeExpandToggle.IsChecked = _settingsService.Get("sidebar_show_folder_tree_expand_button", true);
            SyncSidebarLayoutModeButtons();
            RebuildSidebarConfigCards();
        }
        finally { _initializing = initializing; }
    }

    private async void OnOpenSidebarGuide(object? sender, RoutedEventArgs e)
    {
        if (HostWindow is not { } owner) return;
        var dialog = new SidebarOnboardingDialog(_settingsService, ViewModel);
        await dialog.ShowDialog<bool>(owner);
        if (IsPageLoaded("sidebar"))
            RebuildSidebarConfigCards();
    }

    private void RebuildSidebarConfigCards()
    {
        if (_rebuildingSidebarPage || !IsPageLoaded("sidebar")) return;
        _rebuildingSidebarPage = true;
        var initializing = _initializing;
        _initializing = true;
        try
        {
            AttachSidebarConfigViewModel();
            var host = SidebarSectionsEditorHost;
            host.Children.Clear();
            _sidebarSectionBadges.Clear();
            _sidebarConfigItemToggles.Clear();

            var order = ViewModel?.SidebarSectionOrder ?? FileListViewModel.DefaultSidebarSectionOrder;
            var visibleSections = order.Where(ShouldShowConfigSection).ToArray();

            for (var i = 0; i < visibleSections.Length; i++)
            {
                var key = visibleSections[i];
                var card = BuildSectionConfigCard(key);
                if (card != null)
                    host.Children.Add(card);
            }

            RefreshSidebarPreviewOnly();
        }
        finally
        {
            _initializing = initializing;
            _rebuildingSidebarPage = false;
        }
    }

    private static bool ShouldShowConfigSection(string sectionKey) => sectionKey switch
    {
        "ai" => AiViewModel.IsSupportedOnCurrentPlatform,
        _ => true
    };

    private Border? BuildSectionConfigCard(string sectionKey)
    {
        var (title, badgeText, allHidden) = GetSectionMeta(sectionKey);
        var isCollapsed = _collapsedSidebarConfigSections.Contains(sectionKey);

        var card = new Border
        {
            Classes = { "settings-group" },
            Tag = sectionKey
        };

        var stack = new StackPanel();
        StackPanel? body = null;

        if (!isCollapsed)
        {
            body = new StackPanel();
            switch (sectionKey)
            {
                case "favorites":
                    PopulateFavoritesSectionBody(body);
                    break;
                case "recent_files":
                    PopulateRecentFilesSectionBody(body);
                    break;
                case "locations":
                    PopulateLocationsSectionBody(body);
                    break;
                case "mounts":
                    PopulateMountsSectionBody(body);
                    break;
                case "plugins":
                    PopulatePluginsSectionBody(body);
                    break;
                case "ai":
                    PopulateAiSectionBody(body);
                    break;
                case "custom_groups":
                    PopulateCustomGroupsSectionBody(body);
                    break;
            }
        }

        var hasBody = body is { Children.Count: > 0 };
        stack.Children.Add(BuildSectionHeader(
            sectionKey, title, badgeText, allHidden, isCollapsed, hasBody, card));
        if (hasBody)
            stack.Children.Add(body!);

        card.Child = stack;
        return card;
    }

    private (string Title, string BadgeText, bool AllHidden) GetSectionMeta(string key)
    {
        var vm = ViewModel;
        switch (key)
        {
            case "favorites":
            {
                var sysVisible =
                    (GetSidebarBool("sidebar_show_username") ? 1 : 0) +
                    (GetSidebarBool("sidebar_show_desktop") ? 1 : 0) +
                    (GetSidebarBool("sidebar_show_documents") ? 1 : 0) +
                    (GetSidebarBool("sidebar_show_downloads") ? 1 : 0) +
                    (GetSidebarBool("sidebar_show_pictures") ? 1 : 0) +
                    (GetSidebarBool("sidebar_show_music") ? 1 : 0);
                var pinCount = vm?.PinnedFolders.Count ?? 0;
                var total = 6 + pinCount;
                var visible = sysVisible + pinCount;
                return (
                    LocalizationText.Get("ui.318"),
                    visible == 0 ? LocalizationText.Get("sidebar.settings.hidden_badge") : $"{visible}/{total}",
                    visible == 0);
            }
            case "recent_files":
            {
                var enabled = _settingsService.Get(FileListViewModel.SidebarShowRecentFilesSettingKey, false);
                var count = vm?.RecentOpenedFiles.Count ?? 0;
                var badge = !enabled
                    ? LocalizationText.Get("sidebar.settings.hidden_badge")
                    : count.ToString();
                return (LocalizationText.Get("sidebar.recent_files.title"), badge, !enabled || count == 0);
            }
            case "locations":
            {
                var isWin = OperatingSystem.IsWindows();
                var title = LocalizationText.Get(isWin ? "sidebar.locations.this_pc" : "sidebar.locations.this_mac");
                var disks = vm?.LocalDiskTreeItems.ToArray() ?? [];
                var diskTotal = Math.Max(1, disks.Length);
                var diskVisible = disks.Length > 0 ? disks.Count(d => d.IsVisibleInSidebar) : (GetSidebarBool("sidebar_show_macintosh_hd") ? 1 : 0);
                var appsTotal = isWin ? 0 : 1;
                var appsVisible = (!isWin && GetSidebarBool("sidebar_show_applications")) ? 1 : 0;
                var icloudTotal = isWin ? 0 : 1;
                var icloudVisible = (!isWin && GetSidebarBool(FileListViewModel.SidebarShowICloudSettingKey)) ? 1 : 0;
                var netVisible = GetSidebarBool(FileListViewModel.SidebarShowNetworkSettingKey) ? 1 : 0;
                var trashVisible = GetSidebarBool("sidebar_show_trash") ? 1 : 0;
                var total = diskTotal + icloudTotal + 1 + appsTotal + 1;
                var visible = diskVisible + icloudVisible + netVisible + appsVisible + trashVisible;
                return (
                    title,
                    visible == 0 ? LocalizationText.Get("sidebar.settings.hidden_badge") : $"{visible}/{total}",
                    visible == 0);
            }
            case "mounts":
            {
                var enabled = GetSidebarBool(FileListViewModel.SidebarShowMountsSectionSettingKey);
                var mountCount = vm?.ExternalVolumes.Count ?? 0;
                var badge = !enabled
                    ? LocalizationText.Get("sidebar.settings.hidden_badge")
                    : mountCount.ToString();
                return (LocalizationText.Get("network.mounts"), badge, !enabled || mountCount == 0);
            }
            case "plugins":
            {
                var plugins = vm?.AllPluginSidebarItems.ToArray() ?? [];
                var gitOn = GetSidebarBool("sidebar_show_git_workspace");
                var visible = (gitOn ? 1 : 0) + plugins.Count(p => vm?.IsPluginItemVisibleInSidebar(p.VirtualRoute) ?? true);
                var total = 1 + plugins.Length;
                return (
                    LocalizationText.Get("ui.183"),
                    visible == 0 ? LocalizationText.Get("sidebar.settings.hidden_badge") : $"{visible}/{total}",
                    visible == 0);
            }
            case "ai":
            {
                var keys = new[] { "sidebar_show_ai_people", "sidebar_show_ai_categories", "sidebar_show_ai_locations",
                    "sidebar_show_ai_dates", "sidebar_show_ai_text_search" };
                var visible = keys.Count(GetSidebarBool);
                return (
                    LocalizationText.Get("ui.131"),
                    visible == 0 ? LocalizationText.Get("sidebar.settings.hidden_badge") : $"{visible}/{keys.Length}",
                    visible == 0);
            }
            case "custom_groups":
            {
                var count = vm?.CustomGroups.Count ?? 0;
                return (LocalizationText.Get("sidebar.groups.title"), count.ToString(), count == 0);
            }
            default:
                return (key, "", false);
        }
    }

    private Border BuildSectionHeader(
        string sectionKey,
        string title,
        string badgeText,
        bool allHidden,
        bool isCollapsed,
        bool hasBody,
        Border ownerCard)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
            ColumnSpacing = 6,
            Background = Brushes.Transparent
        };

        var dragHandle = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.SizeNorthSouth),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(dragHandle, LocalizationText.Get("sidebar.settings.drag_to_reorder"));

        var grip = new PathIcon
        {
            Data = Geometry.Parse(Assets.Icons.ReOrderDotsVertical),
            Classes = { "sidebar-cfg-grip" }
        };
        dragHandle.Children.Add(grip);

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleText.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextPrimaryBrush"));
        dragHandle.Children.Add(titleText);

        dragHandle.PointerPressed += (_, e) => BeginSidebarSectionDrag(sectionKey, ownerCard, e);
        grid.Children.Add(dragHandle);

        var badge = new Border
        {
            Classes = { "sidebar-cfg-badge" },
            Child = new TextBlock { Text = badgeText }
        };
        if (allHidden) badge.Classes.Add("hidden");
        _sidebarSectionBadges[sectionKey] = badge;
        Grid.SetColumn(badge, 1);
        grid.Children.Add(badge);

        var collapseBtn = CreateMiniIconButton(
            isCollapsed ? Assets.Icons.ChevronRight : Assets.Icons.ChevronDown,
            LocalizationText.Get("sidebar.settings.expand_section"),
            enabled: true,
            onClick: () =>
            {
                if (!_collapsedSidebarConfigSections.Add(sectionKey))
                    _collapsedSidebarConfigSections.Remove(sectionKey);
                RebuildSidebarConfigCards();
            });
        Grid.SetColumn(collapseBtn, 3);
        grid.Children.Add(collapseBtn);

        var header = new Border
        {
            Classes = { "sidebar-cfg-header" },
            Child = grid
        };
        if (isCollapsed || !hasBody) header.Classes.Add("collapsed");
        return header;
    }

    private void PopulateRecentFilesSectionBody(StackPanel body)
    {
        var enabled = _settingsService.Get(FileListViewModel.SidebarShowRecentFilesSettingKey, false);
        var files = ViewModel?.RecentOpenedFiles.ToArray() ?? [];

        body.Children.Add(BuildSortableToggleRow(
            LocalizationText.Get("sidebar.recent_files.show"),
            Assets.Icons.History, "", "TextSecondaryBrush",
            enabled,
            onToggle: v =>
            {
                SetSidebarBoolInPlace(FileListViewModel.SidebarShowRecentFilesSettingKey, v);
                if (v && ViewModel != null)
                    _ = ViewModel.RefreshRecentOpenedFilesAsync();
            },
            canMoveUp: false,
            canMoveDown: false,
            onMoveUp: () => { },
            onMoveDown: () => { },
            hasDivider: true,
            showOrderButtons: false,
            settingKey: FileListViewModel.SidebarShowRecentFilesSettingKey));

        if (files.Length == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = LocalizationText.Get("sidebar.recent_files.empty"),
                Classes = { "settings-description" },
                Margin = new Thickness(12, 8, 12, 8)
            });
            return;
        }

        for (var i = 0; i < files.Length; i++)
        {
            var file = files[i];
            var row = new Border
            {
                Classes = { "sidebar-cfg-row" },
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("18,*"),
                    ColumnSpacing = 8,
                    Children =
                    {
                        CreateColoredIcon(Assets.Icons.FileText, "", "TextMutedBrush"),
                        CreateRowLabel(file.Name, file.Path, col: 1)
                    }
                }
            };
            if (i < files.Length - 1) row.Classes.Add("divider");
            body.Children.Add(row);
        }
    }

    private void PopulateFavoritesSectionBody(StackPanel body)
    {
        var order = ViewModel?.SidebarFavoritesItemOrder ?? FileListViewModel.DefaultSidebarFavoritesItemOrder;
        var userName = !string.IsNullOrWhiteSpace(ViewModel?.UserName) ? ViewModel.UserName : Environment.UserName;

        for (var i = 0; i < order.Count; i++)
        {
            var key = order[i];
            var (label, icon, settingKey, colorHex) = key switch
            {
                "username" => (userName, Assets.Icons.Person, "sidebar_show_username", "#3B82F6"),
                "desktop" => (LocalizationText.Get("ui.219"), Assets.Icons.Desktop, "sidebar_show_desktop", "#0EA5E9"),
                "documents" => (LocalizationText.Get("ui.199"), Assets.Icons.FileText, "sidebar_show_documents", "#6366F1"),
                "downloads" => (LocalizationText.Get("ui.137"), Assets.Icons.Download, "sidebar_show_downloads", "#10B981"),
                "pictures" => (LocalizationText.Get("ui.160"), Assets.Icons.Image, "sidebar_show_pictures", "#F59E0B"),
                "music" => (LocalizationText.Get("ui.271"), Assets.Icons.Music, "sidebar_show_music", "#EC4899"),
                _ => (key, Assets.Icons.FolderSolid, "", "#64748B")
            };
            if (string.IsNullOrEmpty(settingKey)) continue;

            var hasPins = ViewModel?.PinnedFolders.Count > 0;
            body.Children.Add(BuildSortableToggleRow(
                label, icon, colorHex, null,
                GetSidebarBool(settingKey),
                onToggle: v => SetSidebarBoolInPlace(settingKey, v),
                canMoveUp: i > 0,
                canMoveDown: i < order.Count - 1,
                onMoveUp: () => { ViewModel?.MoveSidebarItemStep("favorites", key, -1); RebuildSidebarConfigCards(); },
                onMoveDown: () => { ViewModel?.MoveSidebarItemStep("favorites", key, +1); RebuildSidebarConfigCards(); },
                hasDivider: i < order.Count - 1 || hasPins,
                settingKey: settingKey));
        }

        var pins = ViewModel?.PinnedFolders.ToArray() ?? [];
        if (pins.Length == 0) return;

        var subLabel = new TextBlock
        {
            Text = LocalizationText.Get("sidebar.settings.pinned_folders_sub"),
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(12, 6, 10, 2)
        };
        subLabel.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextMutedBrush"));
        body.Children.Add(subLabel);

        for (var i = 0; i < pins.Length; i++)
        {
            var pin = pins[i];
            body.Children.Add(BuildPinnedFolderConfigRow(pin, pins, i, hasDivider: i < pins.Length - 1));
        }
    }

    private void PopulateLocationsSectionBody(StackPanel body)
    {
        var isWin = OperatingSystem.IsWindows();
        var rawOrder = ViewModel?.SidebarLocationsItemOrder ?? FileListViewModel.DefaultSidebarLocationsItemOrder;
        var order = rawOrder.Where(k => !(isWin && k is "applications" or "icloud")).ToArray();

        for (var i = 0; i < order.Length; i++)
        {
            var key = order[i];
            var isLastSectionItem = i == order.Length - 1;

            if (key == "disks")
            {
                var disks = ViewModel?.LocalDiskTreeItems.ToArray() ?? [];
                if (disks.Length == 0)
                {
                    var sysLabel = isWin
                        ? Platforms.Abstractions.PlatformPath.FormatWindowsDriveName(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\")
                        : "Macintosh HD";
                    body.Children.Add(BuildSortableToggleRow(
                        sysLabel, Assets.Icons.ExternalDrive, "", "SidebarIconVolumeBrush",
                        GetSidebarBool("sidebar_show_macintosh_hd"),
                        onToggle: v => SetSidebarBoolInPlace("sidebar_show_macintosh_hd", v),
                        canMoveUp: i > 0,
                        canMoveDown: !isLastSectionItem,
                        onMoveUp: () => { ViewModel?.MoveSidebarItemStep("locations", "disks", -1); RebuildSidebarConfigCards(); },
                        onMoveDown: () => { ViewModel?.MoveSidebarItemStep("locations", "disks", +1); RebuildSidebarConfigCards(); },
                        hasDivider: !isLastSectionItem,
                        settingKey: "sidebar_show_macintosh_hd"));
                }
                else
                {
                    for (var d = 0; d < disks.Length; d++)
                    {
                        var disk = disks[d];
                        var hasDivider = d < disks.Length - 1 || !isLastSectionItem;
                        body.Children.Add(BuildSortableToggleRow(
                            disk.DisplayName, Assets.Icons.ExternalDrive, "", "SidebarIconVolumeBrush",
                            disk.IsVisibleInSidebar,
                            onToggle: v => RunInPlaceToggle(() => ViewModel?.SetVolumeVisibleInSidebar(disk.Path, v)),
                            canMoveUp: d == 0 && i > 0,
                            canMoveDown: d == 0 && !isLastSectionItem,
                            onMoveUp: () => { ViewModel?.MoveSidebarItemStep("locations", "disks", -1); RebuildSidebarConfigCards(); },
                            onMoveDown: () => { ViewModel?.MoveSidebarItemStep("locations", "disks", +1); RebuildSidebarConfigCards(); },
                            hasDivider: hasDivider,
                            showOrderButtons: d == 0,
                            tooltip: disk.Path,
                            settingKey: disk.IsSystemDisk ? "sidebar_show_macintosh_hd" : null));
                    }
                }
                continue;
            }

            var (label, icon, settingKey, colorHex) = key switch
            {
                "icloud" => (LocalizationText.Get("sidebar.settings.show_icloud"), Assets.Icons.Cloud, FileListViewModel.SidebarShowICloudSettingKey, "#0EA5E9"),
                "network" => (LocalizationText.Get("sidebar.settings.show_network"), Assets.Icons.Network, FileListViewModel.SidebarShowNetworkSettingKey, "#0EA5E9"),
                "applications" => (LocalizationText.Get("ui.172"), Assets.Icons.Apps, "sidebar_show_applications", "#8B5CF6"),
                "trash" => (isWin ? "回收站" : LocalizationText.Get("ui.173"), Assets.Icons.Trash, "sidebar_show_trash", "#94A3B8"),
                _ => (key, Assets.Icons.Folder, "", "#64748B")
            };
            if (string.IsNullOrEmpty(settingKey)) continue;

            body.Children.Add(BuildSortableToggleRow(
                label, icon, colorHex, null,
                GetSidebarBool(settingKey),
                onToggle: v => SetSidebarBoolInPlace(settingKey, v),
                canMoveUp: i > 0,
                canMoveDown: !isLastSectionItem,
                onMoveUp: () => { ViewModel?.MoveSidebarItemStep("locations", key, -1); RebuildSidebarConfigCards(); },
                onMoveDown: () => { ViewModel?.MoveSidebarItemStep("locations", key, +1); RebuildSidebarConfigCards(); },
                hasDivider: !isLastSectionItem,
                settingKey: settingKey));
        }
    }

    private void PopulateMountsSectionBody(StackPanel body)
    {
        var enabled = GetSidebarBool(FileListViewModel.SidebarShowMountsSectionSettingKey);
        var volumes = ViewModel?.ExternalVolumes.ToArray() ?? [];

        body.Children.Add(BuildSortableToggleRow(
            LocalizationText.Get("sidebar.settings.show_mounts"),
            Assets.Icons.ExternalDrive, "#14B8A6", null,
            enabled,
            onToggle: v => SetSidebarBoolInPlace(FileListViewModel.SidebarShowMountsSectionSettingKey, v),
            canMoveUp: false,
            canMoveDown: false,
            onMoveUp: () => { },
            onMoveDown: () => { },
            hasDivider: true,
            showOrderButtons: false,
            settingKey: FileListViewModel.SidebarShowMountsSectionSettingKey));

        if (volumes.Length == 0)
        {
            var hint = new TextBlock
            {
                Text = LocalizationText.Get("sidebar.settings.mounts_empty"),
                Classes = { "settings-description" },
                Margin = new Thickness(12, 8, 12, 8)
            };
            body.Children.Add(hint);
            return;
        }

        for (var i = 0; i < volumes.Length; i++)
        {
            var vol = volumes[i];
            var row = new Border
            {
                Classes = { "sidebar-cfg-row" },
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("18,*,Auto"),
                    ColumnSpacing = 8,
                    Children =
                    {
                        CreateColoredIcon(vol.IconData, "#14B8A6", null),
                        CreateRowLabel(vol.DisplayName, vol.Path, col: 1),
                        CreateBadgeText(vol.IsNetwork ? LocalizationText.Get("network.title") : LocalizationText.Get("disk.title"), col: 2)
                    }
                }
            };
            if (i < volumes.Length - 1) row.Classes.Add("divider");
            body.Children.Add(row);
        }
    }

    private void PopulatePluginsSectionBody(StackPanel body)
    {
        var vm = ViewModel;
        var pluginsByRoute = (vm?.AllPluginSidebarItems ?? []).ToDictionary(p => p.VirtualRoute, StringComparer.Ordinal);
        var order = vm?.GetAllPluginSidebarOrderKeys() ?? [VirtualPath.Git];

        for (var i = 0; i < order.Count; i++)
        {
            var route = order[i];
            if (string.Equals(route, VirtualPath.Git, StringComparison.Ordinal))
            {
                body.Children.Add(BuildSortableToggleRow(
                    LocalizationText.Get("gitw.title"),
                    Assets.Icons.GitBranch, "", "SidebarIconGitBrush",
                    GetSidebarBool("sidebar_show_git_workspace"),
                    onToggle: v => SetSidebarBoolInPlace("sidebar_show_git_workspace", v),
                    canMoveUp: i > 0,
                    canMoveDown: i < order.Count - 1,
                    onMoveUp: () => { ViewModel?.MoveSidebarItemStep("plugins", VirtualPath.Git, -1); RebuildSidebarConfigCards(); },
                    onMoveDown: () => { ViewModel?.MoveSidebarItemStep("plugins", VirtualPath.Git, +1); RebuildSidebarConfigCards(); },
                    hasDivider: i < order.Count - 1 || pluginsByRoute.Count == 0,
                    inlineBadge: LocalizationText.Get("sidebar.settings.plugin_item_builtin"),
                    settingKey: "sidebar_show_git_workspace"));
            }
            else if (pluginsByRoute.TryGetValue(route, out var plugin))
            {
                body.Children.Add(BuildSortableToggleRow(
                    plugin.Title,
                    string.IsNullOrWhiteSpace(plugin.IconData) ? Assets.Icons.PuzzlePiece : plugin.IconData,
                    "", "SidebarIconGitBrush",
                    vm?.IsPluginItemVisibleInSidebar(route) ?? true,
                    onToggle: v => RunInPlaceToggle(() => ViewModel?.SetPluginItemVisibleInSidebar(route, v)),
                    canMoveUp: i > 0,
                    canMoveDown: i < order.Count - 1,
                    onMoveUp: () => { ViewModel?.MoveSidebarItemStep("plugins", route, -1); RebuildSidebarConfigCards(); },
                    onMoveDown: () => { ViewModel?.MoveSidebarItemStep("plugins", route, +1); RebuildSidebarConfigCards(); },
                    hasDivider: i < order.Count - 1,
                    tooltip: plugin.PluginId));
            }
        }

        if (pluginsByRoute.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = LocalizationText.Get("sidebar.settings.plugins_empty"),
                Classes = { "settings-description" },
                Margin = new Thickness(12, 6, 12, 8)
            });
        }
    }

    private void PopulateAiSectionBody(StackPanel body)
    {
        var order = ViewModel?.SidebarAiItemOrder ?? FileListViewModel.DefaultSidebarAiItemOrder;
        for (var i = 0; i < order.Count; i++)
        {
            var key = order[i];
            var (label, icon, settingKey) = key switch
            {
                "people" => (LocalizationText.Get("ui.143"), Assets.Icons.People, "sidebar_show_ai_people"),
                "categories" => (LocalizationText.Get("ui.152"), Assets.Icons.Grid, "sidebar_show_ai_categories"),
                "locations" => (LocalizationText.Get("ui.163"), Assets.Icons.Location, "sidebar_show_ai_locations"),
                "dates" => (LocalizationText.Get("ui.200"), Assets.Icons.Calendar, "sidebar_show_ai_dates"),
                "textsearch" => (LocalizationText.Get("ui.196"), Assets.Icons.Search, "sidebar_show_ai_text_search"),
                _ => (key, Assets.Icons.Grid, "")
            };
            if (string.IsNullOrEmpty(settingKey)) continue;

            body.Children.Add(BuildSortableToggleRow(
                label, icon, "", "SidebarIconAiBrush",
                GetSidebarBool(settingKey),
                onToggle: v => SetSidebarBoolInPlace(settingKey, v),
                canMoveUp: i > 0,
                canMoveDown: i < order.Count - 1,
                onMoveUp: () => { ViewModel?.MoveSidebarItemStep("ai", key, -1); RebuildSidebarConfigCards(); },
                onMoveDown: () => { ViewModel?.MoveSidebarItemStep("ai", key, +1); RebuildSidebarConfigCards(); },
                hasDivider: i < order.Count - 1,
                settingKey: settingKey));
        }
    }

    private void PopulateCustomGroupsSectionBody(StackPanel body)
    {
        var groups = ViewModel?.CustomGroups.ToArray() ?? [];
        var list = new ItemsControl
        {
            Name = "SidebarGroupsList"
        };

        var items = new List<Control>(groups.Length);
        for (var i = 0; i < groups.Length; i++)
        {
            var group = groups[i];
            var groupStack = new StackPanel();

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto,Auto,Auto"),
                ColumnSpacing = 6,
                Background = Brushes.Transparent
            };

            rowGrid.Children.Add(CreateColoredIcon(Assets.Icons.FolderSolid, "", "SidebarBrandFolderBrush"));

            var nameBlock = new TextBlock
            {
                Text = group.Name,
                Classes = { "settings-label" },
                FontWeight = FontWeight.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTip.SetTip(nameBlock, group.Name);
            Grid.SetColumn(nameBlock, 1);
            rowGrid.Children.Add(nameBlock);

            var badgeLabel = group.Folders.Count == 0
                ? LocalizationText.Get("sidebar.settings.empty_group_badge")
                : group.Folders.Count.ToString();
            var countBadge = new Border
            {
                Classes = { "sidebar-cfg-badge" },
                Child = new TextBlock { Text = badgeLabel }
            };
            if (group.Folders.Count == 0) countBadge.Classes.Add("hidden");
            Grid.SetColumn(countBadge, 2);
            rowGrid.Children.Add(countBadge);

            var groupIndex = i;
            var upBtn = CreateMiniAsyncIconButton(Assets.Icons.ChevronUp, LocalizationText.Get("sidebar.settings.move_up"), groupIndex > 0, async () =>
            {
                if (ViewModel != null && groupIndex > 0)
                    await ViewModel.MoveCustomGroupAsync(group.Id, groups[groupIndex - 1].Id, afterAnchor: false);
            });
            Grid.SetColumn(upBtn, 3);
            rowGrid.Children.Add(upBtn);

            var downBtn = CreateMiniAsyncIconButton(Assets.Icons.ChevronDown, LocalizationText.Get("sidebar.settings.move_down"), groupIndex < groups.Length - 1, async () =>
            {
                if (ViewModel != null && groupIndex < groups.Length - 1)
                    await ViewModel.MoveCustomGroupAsync(group.Id, groups[groupIndex + 1].Id, afterAnchor: true);
            });
            Grid.SetColumn(downBtn, 4);
            rowGrid.Children.Add(downBtn);

            var renameBtn = CreateMiniIconButton(Assets.Icons.Rename, LocalizationText.Get("sidebar.groups.rename"), true, () => { });
            renameBtn.Tag = group;
            renameBtn.Click += OnRenameSidebarGroup;
            Grid.SetColumn(renameBtn, 5);
            rowGrid.Children.Add(renameBtn);

            var deleteBtn = CreateMiniIconButton(Assets.Icons.Delete, LocalizationText.Get("sidebar.groups.delete"), true, () => { });
            deleteBtn.Tag = group;
            deleteBtn.Click += OnDeleteSidebarGroup;
            Grid.SetColumn(deleteBtn, 6);
            rowGrid.Children.Add(deleteBtn);

            var headerBorder = new Border
            {
                Classes = { "sidebar-cfg-row" },
                Child = rowGrid
            };
            if (i < groups.Length - 1 || group.Folders.Count > 0)
                headerBorder.Classes.Add("divider");
            groupStack.Children.Add(headerBorder);

            var folders = group.Folders.ToArray();
            for (var f = 0; f < folders.Length; f++)
            {
                var pinRow = BuildPinnedFolderConfigRow(folders[f], folders, f, hasDivider: f < folders.Length - 1 || i < groups.Length - 1);
                pinRow.Padding = new Thickness(30, 3, 10, 3);
                groupStack.Children.Add(pinRow);
            }

            items.Add(groupStack);
        }

        list.ItemsSource = items;
        if (groups.Length > 0)
            body.Children.Add(list);
    }

    private Border BuildPinnedFolderConfigRow(PinnedFolder pin, PinnedFolder[] siblings, int index, bool hasDivider)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("18,*,Auto,Auto,Auto"),
            ColumnSpacing = 6,
            Background = Brushes.Transparent
        };

        grid.Children.Add(CreateColoredIcon(Assets.Icons.FolderSolid, "", "SidebarBrandFolderBrush"));

        var label = CreateRowLabel(pin.DisplayName, pin.FolderPath, col: 1);
        grid.Children.Add(label);

        var upBtn = CreateMiniAsyncIconButton(Assets.Icons.ChevronUp, LocalizationText.Get("sidebar.settings.move_up"), index > 0, async () =>
        {
            if (ViewModel != null && index > 0)
                await ViewModel.MovePinnedFolderAsync(pin, pin.GroupId, siblings[index - 1].Id, afterAnchor: false);
        });
        Grid.SetColumn(upBtn, 2);
        grid.Children.Add(upBtn);

        var downBtn = CreateMiniAsyncIconButton(Assets.Icons.ChevronDown, LocalizationText.Get("sidebar.settings.move_down"), index < siblings.Length - 1, async () =>
        {
            if (ViewModel != null && index < siblings.Length - 1)
                await ViewModel.MovePinnedFolderAsync(pin, pin.GroupId, siblings[index + 1].Id, afterAnchor: true);
        });
        Grid.SetColumn(downBtn, 3);
        grid.Children.Add(downBtn);

        var unpinBtn = CreateMiniAsyncIconButton(Assets.Icons.PinOff, LocalizationText.Get("sidebar.settings.unpin"), true, async () =>
        {
            if (ViewModel != null)
                await ViewModel.UnpinFolderAsync(pin.FolderPath, pin.GroupId);
        });
        Grid.SetColumn(unpinBtn, 4);
        grid.Children.Add(unpinBtn);

        var border = new Border { Classes = { "sidebar-cfg-row" }, Child = grid };
        if (hasDivider) border.Classes.Add("divider");
        return border;
    }

    private Border BuildSortableToggleRow(
        string label,
        string iconData,
        string iconColorHex,
        string? iconBrushKey,
        bool isChecked,
        Action<bool> onToggle,
        bool canMoveUp,
        bool canMoveDown,
        Action onMoveUp,
        Action onMoveDown,
        bool hasDivider,
        bool showOrderButtons = true,
        string? inlineBadge = null,
        string? tooltip = null,
        string? settingKey = null)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("18,*,Auto,Auto,Auto,Auto"),
            ColumnSpacing = 6,
            Background = Brushes.Transparent
        };

        grid.Children.Add(CreateColoredIcon(iconData, iconColorHex, iconBrushKey));
        grid.Children.Add(CreateRowLabel(label, tooltip ?? label, col: 1));

        if (!string.IsNullOrEmpty(inlineBadge))
        {
            var badge = new Border
            {
                Classes = { "sidebar-cfg-badge" },
                Child = new TextBlock { Text = inlineBadge }
            };
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }

        if (showOrderButtons)
        {
            var upBtn = CreateMiniIconButton(Assets.Icons.ChevronUp, LocalizationText.Get("sidebar.settings.move_up"), canMoveUp, onMoveUp);
            Grid.SetColumn(upBtn, 3);
            grid.Children.Add(upBtn);

            var downBtn = CreateMiniIconButton(Assets.Icons.ChevronDown, LocalizationText.Get("sidebar.settings.move_down"), canMoveDown, onMoveDown);
            Grid.SetColumn(downBtn, 4);
            grid.Children.Add(downBtn);
        }

        var toggle = new ToggleSwitch
        {
            Classes = { "settings-toggle", "compact" },
            IsChecked = isChecked,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!string.IsNullOrEmpty(settingKey))
            _sidebarConfigItemToggles[settingKey] = toggle;
        AutomationProperties.SetName(toggle, label);
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (_initializing || _rebuildingSidebarPage) return;
            onToggle(toggle.IsChecked == true);
        };
        Grid.SetColumn(toggle, 5);
        grid.Children.Add(toggle);

        var border = new Border
        {
            Classes = { "sidebar-cfg-row" },
            Child = grid
        };
        if (hasDivider) border.Classes.Add("divider");
        return border;
    }

    private static PathIcon CreateColoredIcon(string iconData, string hex, string? brushKey)
    {
        var icon = new PathIcon
        {
            Data = Geometry.Parse(iconData),
            Width = 15,
            Height = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!string.IsNullOrEmpty(brushKey))
            icon.Bind(ForegroundProperty, new DynamicResourceExtension(brushKey));
        else if (!string.IsNullOrEmpty(hex) && Color.TryParse(hex, out var color))
            icon.Foreground = new SolidColorBrush(color);
        return icon;
    }

    private static TextBlock CreateRowLabel(string text, string? tooltip, int col)
    {
        var block = new TextBlock
        {
            Text = text,
            Classes = { "settings-label" },
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        if (!string.IsNullOrEmpty(tooltip))
            ToolTip.SetTip(block, tooltip);
        Grid.SetColumn(block, col);
        return block;
    }

    private static Border CreateBadgeText(string text, int col)
    {
        var badge = new Border
        {
            Classes = { "sidebar-cfg-badge" },
            Child = new TextBlock { Text = text }
        };
        Grid.SetColumn(badge, col);
        return badge;
    }

    private static AppButton CreateMiniAsyncIconButton(string iconData, string tip, bool enabled, Func<Task> onClick)
    {
        var btn = CreateMiniIconButton(iconData, tip, enabled, () => { });
        btn.Click += async (_, _) =>
        {
            try { await onClick(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[SettingsView.Sidebar] Action failed: {ex.Message}"); }
        };
        return btn;
    }

    private static AppButton CreateMiniIconButton(string iconData, string tip, bool enabled, Action onClick)
    {
        var btn = new AppButton
        {
            Classes = { "ghost", "icon-action", "compact" },
            Width = 24,
            Height = 24,
            MinWidth = 24,
            MinHeight = 24,
            Padding = new Thickness(0),
            IsEnabled = enabled,
            Opacity = enabled ? 0.85 : 0.25,
            Content = new PathIcon { Data = Geometry.Parse(iconData), Width = 12, Height = 12 }
        };
        ToolTip.SetTip(btn, tip);
        AutomationProperties.SetName(btn, tip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private bool GetSidebarBool(string key) => _settingsService.Get(key, true);

    private void SetSidebarBoolInPlace(string settingKey, bool value)
    {
        RunInPlaceToggle(() =>
        {
            _settingsService.Set(settingKey, value);
            ViewModel?.LoadSidebarVisibility();
            ViewModel?.NotifySidebarVisibilityChanged();
        });
    }

    private void RunInPlaceToggle(Action apply)
    {
        if (_updatingSidebarToggleInPlace) return;
        _updatingSidebarToggleInPlace = true;
        try
        {
            apply();
            RefreshSidebarBadgesAndPreview();
        }
        finally
        {
            _updatingSidebarToggleInPlace = false;
        }
    }

    // ── Drag-to-reorder section cards ──

    private void BeginSidebarSectionDrag(string sectionKey, Border card, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _sidebarSectionDragPointer != null)
            return;

        _draggingSidebarSectionKey = sectionKey;
        _sidebarSectionDragPointer = e.Pointer;
        _sidebarSectionDragCard = card;
        card.Classes.Add("sidebar-cfg-drag-source");
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_sidebarSectionDragPointer != e.Pointer || _draggingSidebarSectionKey == null)
            return;

        var host = SidebarSectionsEditorHost;
        var pos = e.GetPosition(host);
        Border? target = null;
        var after = false;

        foreach (var card in host.Children.OfType<Border>())
        {
            if (card.Tag is not string key || string.Equals(key, _draggingSidebarSectionKey, StringComparison.Ordinal))
                continue;
            if (pos.Y >= card.Bounds.Y && pos.Y <= card.Bounds.Bottom)
            {
                target = card;
                after = pos.Y >= card.Bounds.Y + card.Bounds.Height / 2;
                break;
            }
        }

        UpdateSidebarSectionDropHint(target, after);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_sidebarSectionDragPointer != e.Pointer || _draggingSidebarSectionKey == null)
            return;

        var sourceKey = _draggingSidebarSectionKey;
        var anchorKey = _sidebarSectionHoverCard?.Tag as string;
        var after = _sidebarSectionHoverAfter;
        EndSidebarSectionDrag();
        e.Handled = true;

        if (!string.IsNullOrEmpty(anchorKey) && !string.Equals(sourceKey, anchorKey, StringComparison.Ordinal))
        {
            ViewModel?.MoveSidebarSection(sourceKey, anchorKey, after);
            RebuildSidebarConfigCards();
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_sidebarSectionDragPointer == e.Pointer)
            EndSidebarSectionDrag();
    }

    private void UpdateSidebarSectionDropHint(Border? target, bool after)
    {
        if (ReferenceEquals(_sidebarSectionHoverCard, target) && _sidebarSectionHoverAfter == after)
            return;
        _sidebarSectionHoverCard?.Classes.Remove("sidebar-cfg-drop-before");
        _sidebarSectionHoverCard?.Classes.Remove("sidebar-cfg-drop-after");
        _sidebarSectionHoverCard = target;
        _sidebarSectionHoverAfter = after;
        if (target != null)
            target.Classes.Add(after ? "sidebar-cfg-drop-after" : "sidebar-cfg-drop-before");
    }

    private void EndSidebarSectionDrag()
    {
        UpdateSidebarSectionDropHint(null, false);
        _sidebarSectionDragCard?.Classes.Remove("sidebar-cfg-drag-source");
        _sidebarSectionDragCard = null;
        if (_sidebarSectionDragPointer is { } pointer && pointer.Captured == this)
            pointer.Capture(null);
        _sidebarSectionDragPointer = null;
        _draggingSidebarSectionKey = null;
    }
}
