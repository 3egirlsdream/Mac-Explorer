using MacExplorer.Services.Subscriptions;
using System;
using System.Collections.Specialized;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Models;
using MacExplorer.ViewModels;
using MacExplorer.Services;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class FinderSidebarView : UserControl
{
    public static readonly StyledProperty<bool> ShowFolderTreeExpandButtonProperty =
        AvaloniaProperty.Register<FinderSidebarView, bool>(nameof(ShowFolderTreeExpandButton), defaultValue: true);

    public static readonly StyledProperty<bool> IsRailModeActiveProperty =
        AvaloniaProperty.Register<FinderSidebarView, bool>(nameof(IsRailModeActive), defaultValue: false);

    public bool ShowFolderTreeExpandButton
    {
        get => GetValue(ShowFolderTreeExpandButtonProperty);
        set => SetValue(ShowFolderTreeExpandButtonProperty, value);
    }

    public bool IsRailModeActive
    {
        get => GetValue(IsRailModeActiveProperty);
        private set => SetValue(IsRailModeActiveProperty, value);
    }

    private Border? _folderDropTarget;
    private string? _folderDropPath;
    private IDisposable? _folderHoverTimer;
    internal Func<Action, TimeSpan, IDisposable> ScheduleFolderHover { get; set; }
        = (action, delay) => DispatcherTimer.RunOnce(action, delay);
    private FileListViewModel? _subscribedViewModel;
    private INetworkLocationService? _networkLocations;
    private readonly Dictionary<Control, RailSecondaryState> _railSecondaryStates = [];
    private bool _isRailMode;
    private bool _applyingSectionOrder;
    private VolumeInfo[] _renderedExternalVolumes = [];
    private NetworkLocationRow[] _renderedNetworkLocations = [];
    private int _scrollRestoreGeneration;

    internal bool IsRailMode => _isRailMode;
    internal event Action? SidebarToggleRequested;

    public FinderSidebarView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnSidebarKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    internal void FocusSidebarToggle() => SidebarToggleButton.Focus();

    private void OnSidebarToggleClick(object? sender, RoutedEventArgs e)
    {
        SidebarToggleRequested?.Invoke();
        e.Handled = true;
    }

    public void SetRailMode(bool railMode)
    {
        if (_isRailMode == railMode)
            return;
        if (railMode)
        {
            CancelPinDrag();
            CancelPluginItemDrag();
            CancelGroupDrag();
        }
        _isRailMode = railMode;
        IsRailModeActive = railMode;
        UpdateShowFolderTreeExpandButton();
        UpdatePrimarySectionContentVisibility();
        ApplySidebarSectionOrder();
        SidebarToggleButton.Classes.Set("expand", railMode);
        foreach (var control in this.GetLogicalDescendants().OfType<Control>())
        {
            control.Classes.Set("rail-text-hidden", railMode && control is TextBlock);
            var compactItem = control as Border;
            var isCompactItem = compactItem?.Classes.Contains("sidebar-item") == true;
            control.Classes.Set("rail-compact-item", railMode && isCompactItem);
            if (compactItem?.Classes.Contains("sidebar-badge") == true)
                compactItem.Classes.Set("rail-dot", railMode);
            control.Classes.Set("rail-action-hidden",
                railMode && control is Button && (control.Classes.Contains("sidebar-item-action") || control.Classes.Contains("sidebar-header-action")));
            if (isCompactItem)
                SetCompactItemRailMode(compactItem!, railMode);
            if (!control.Classes.Contains("rail-secondary"))
                continue;

            if (railMode)
            {
                _railSecondaryStates.TryAdd(control, new RailSecondaryState(
                    control.MinHeight,
                    control.MaxHeight,
                    control.Opacity,
                    control.Margin,
                    control.IsHitTestVisible));
                control.MinHeight = 0;
                control.MaxHeight = 0;
                control.Opacity = 0;
                control.Margin = default;
                control.IsHitTestVisible = false;
            }
            else if (_railSecondaryStates.Remove(control, out var state))
            {
                control.MinHeight = state.MinHeight;
                control.MaxHeight = state.MaxHeight;
                control.Opacity = state.Opacity;
                control.Margin = state.Margin;
                control.IsHitTestVisible = state.IsHitTestVisible;
            }
        }
    }

    private void UpdateShowFolderTreeExpandButton()
    {
        var show = !_isRailMode && (ViewModel?.ShowSidebarFolderTreeExpandButton ?? true);
        ShowFolderTreeExpandButton = show;
        Classes.Set("hide-folder-tree", !show);
    }

    private void UpdatePrimarySectionContentVisibility()
    {
        if (FavoritesContent != null)
            FavoritesContent.IsVisible = _isRailMode || !(ViewModel?.IsFavoritesSectionCollapsed ?? false);
        if (LocationsContent != null)
            LocationsContent.IsVisible = _isRailMode || !(ViewModel?.IsLocationsSectionCollapsed ?? false);
        if (PluginsContent != null)
            PluginsContent.IsVisible = _isRailMode || !(ViewModel?.IsPluginsSectionCollapsed ?? false);
    }

    private static void SetCompactItemRailMode(Border item, bool railMode)
    {
        var contentPanel = item.Child as Panel;
        if (railMode)
        {
            item.Width = 40;
            item.MinWidth = 40;
            item.MaxWidth = 40;
            item.Padding = new Thickness(0, 3);
            item.Margin = new Thickness(0, 1);
            item.HorizontalAlignment = HorizontalAlignment.Center;
            if (contentPanel != null)
                contentPanel.HorizontalAlignment = HorizontalAlignment.Center;
            return;
        }

        item.ClearValue(WidthProperty);
        item.ClearValue(MinWidthProperty);
        item.ClearValue(MaxWidthProperty);
        item.ClearValue(Border.PaddingProperty);
        item.ClearValue(MarginProperty);
        item.ClearValue(HorizontalAlignmentProperty);
        contentPanel?.ClearValue(HorizontalAlignmentProperty);
    }

    private readonly record struct RailSecondaryState(
        double MinHeight,
        double MaxHeight,
        double Opacity,
        Thickness Margin,
        bool IsHitTestVisible);

    private FileListViewModel? ViewModel => DataContext as FileListViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        var preservedScrollOffset = SidebarScroll?.Offset ?? default;
        var restoreGeneration = ++_scrollRestoreGeneration;
        CancelPinDrag();
        CancelPluginItemDrag();
        CancelGroupDrag();
        ClearFolderDropTarget();
        ClearExternalPinDropSlot();
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.PinnedFolders.CollectionChanged -= OnSidebarTagChanged;
            _subscribedViewModel.LocalVolumes.CollectionChanged -= OnSidebarTagChanged;
            _subscribedViewModel.ExternalVolumes.CollectionChanged -= OnSidebarTagChanged;
            _subscribedViewModel.PluginSidebarItems.CollectionChanged -= OnPluginSidebarItemsChanged;
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        base.OnDataContextChanged(e);
        if (ViewModel != null)
        {
            _subscribedViewModel = ViewModel;
            _subscribedViewModel.PinnedFolders.CollectionChanged += OnSidebarTagChanged;
            _subscribedViewModel.LocalVolumes.CollectionChanged += OnSidebarTagChanged;
            _subscribedViewModel.ExternalVolumes.CollectionChanged += OnSidebarTagChanged;
            _subscribedViewModel.PluginSidebarItems.CollectionChanged += OnPluginSidebarItemsChanged;
            _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
            UpdateShowFolderTreeExpandButton();
            UpdatePrimarySectionContentVisibility();
            ApplySidebarSectionOrder();
            ApplyFavoritesItemOrder();
            ApplyLocationsItemOrder();
            ApplyAiItemOrder();
            ApplyPluginItemsSplit();
            UpdateActiveStates();
            RefreshNetworkLocations();
            if (preservedScrollOffset.Y > 0 && SidebarScroll != null)
            {
                SidebarScroll.Offset = preservedScrollOffset;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_scrollRestoreGeneration == restoreGeneration && SidebarScroll != null)
                        SidebarScroll.Offset = preservedScrollOffset;
                }, DispatcherPriority.Loaded);
            }
        }
        else
        {
            _subscribedViewModel = null;
            UpdateShowFolderTreeExpandButton();
            UpdatePrimarySectionContentVisibility();
        }
    }

    private void OnSidebarTagChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => Dispatcher.UIThread.Post(() => { RefreshNetworkLocations(); UpdateActiveStates(); });

    private void OnPluginSidebarItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            ApplyPluginItemsSplit();
            UpdateFirstSectionHeaderClass();
            UpdateActiveStates();
        });

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileListViewModel.CurrentPath)
            || e.PropertyName == nameof(FileListViewModel.IsAiView)
            || e.PropertyName == nameof(FileListViewModel.IsTrashActive)
            || e.PropertyName == nameof(FileListViewModel.AiViewMode))
        {
            UpdateActiveStates();
        }
        else if (e.PropertyName is nameof(FileListViewModel.PinnedFolders)
                 or nameof(FileListViewModel.CustomGroups)
                 or nameof(FileListViewModel.ShowSidebarPluginsSection)
                 or nameof(FileListViewModel.ShowSidebarFavoritesSection)
                 or nameof(FileListViewModel.ShowSidebarRecentFilesSection)
                 or nameof(FileListViewModel.ShowSidebarLocationsSection)
                 or nameof(FileListViewModel.ShowSidebarAiSection))
        {
            Dispatcher.UIThread.Post(() =>
            {
                UpdateFirstSectionHeaderClass();
                UpdateActiveStates();
            });
        }
        else if (e.PropertyName == nameof(FileListViewModel.ShowSidebarMountsSectionEnabled))
        {
            Dispatcher.UIThread.Post(RefreshNetworkLocations);
        }
        else if (e.PropertyName == "SidebarVisibilityChanged")
        {
            ViewModel!.LoadSidebarVisibility();
            UpdateShowFolderTreeExpandButton();
            RefreshNetworkLocations();
            ApplyPluginItemsSplit();
            UpdateFirstSectionHeaderClass();
        }
        else if (e.PropertyName == nameof(FileListViewModel.ShowSidebarFolderTreeExpandButton))
        {
            UpdateShowFolderTreeExpandButton();
        }
        else if (e.PropertyName is nameof(FileListViewModel.IsFavoritesSectionCollapsed)
            or nameof(FileListViewModel.IsLocationsSectionCollapsed)
            or nameof(FileListViewModel.IsPluginsSectionCollapsed))
        {
            UpdatePrimarySectionContentVisibility();
        }
        else if (e.PropertyName == nameof(FileListViewModel.SidebarSectionOrder))
        {
            ApplySidebarSectionOrder();
        }
        else if (e.PropertyName == nameof(FileListViewModel.SidebarFavoritesItemOrder))
        {
            ApplyFavoritesItemOrder();
        }
        else if (e.PropertyName == nameof(FileListViewModel.SidebarLocationsItemOrder))
        {
            ApplyLocationsItemOrder();
        }
        else if (e.PropertyName == nameof(FileListViewModel.SidebarAiItemOrder))
        {
            ApplyAiItemOrder();
        }
        else if (e.PropertyName == nameof(FileListViewModel.PluginSidebarItemOrder))
        {
            ApplyPluginItemsSplit();
        }
        else if (e.PropertyName == nameof(FileListViewModel.ExternalVolumes))
        {
            // Handled by binding
        }
    }

    internal void ApplySidebarSectionOrder()
    {
        if (SidebarSectionsHost == null || _applyingSectionOrder) return;
        _applyingSectionOrder = true;
        try
        {
            var order = _isRailMode
                ? FileListViewModel.DefaultSidebarSectionOrder
                : (ViewModel?.SidebarSectionOrder ?? FileListViewModel.DefaultSidebarSectionOrder);
            var sectionsByKey = new Dictionary<string, Control>(StringComparer.Ordinal)
            {
                ["favorites"] = FavoritesSection,
                ["recent_files"] = RecentFilesSection,
                ["locations"] = LocationsSection,
                ["mounts"] = MountsSection,
                ["plugins"] = PluginsSection,
                ["ai"] = AiSection,
                ["custom_groups"] = CustomGroupsSection
            };

            var desired = new List<Control>(sectionsByKey.Count);
            foreach (var key in order)
            {
                if (sectionsByKey.Remove(key, out var section))
                    desired.Add(section);
            }
            foreach (var remaining in sectionsByKey.Values)
                desired.Add(remaining);

            // Reorder in-place with Move() so existing visual/logical subtrees
            // (ItemsControls, focus adorners, glass surfaces) are never detached and re-attached.
            for (var i = 0; i < desired.Count; i++)
            {
                var section = desired[i];
                var currentIndex = SidebarSectionsHost.Children.IndexOf(section);
                if (currentIndex < 0)
                    SidebarSectionsHost.Children.Insert(Math.Min(i, SidebarSectionsHost.Children.Count), section);
                else if (currentIndex != i)
                    SidebarSectionsHost.Children.Move(currentIndex, i);
            }

            UpdateFirstSectionHeaderClass();
        }
        finally
        {
            _applyingSectionOrder = false;
        }
    }

    private void UpdateFirstSectionHeaderClass()
    {
        if (SidebarSectionsHost == null) return;
        string? firstVisibleKey = null;
        foreach (var child in SidebarSectionsHost.Children)
        {
            if (child.Tag is not string key || !IsSectionCurrentlyVisible(key))
                continue;
            firstVisibleKey = key;
            break;
        }

        PinnedFoldersHeaderRow.Classes.Set("sidebar-section-header-first", firstVisibleKey == "favorites");
        RecentFilesSectionHeader.Classes.Set("sidebar-section-header-first", firstVisibleKey == "recent_files");
        LocationsSectionHeader.Classes.Set("sidebar-section-header-first", firstVisibleKey == "locations");
        MountedLocationsHeader.Classes.Set("sidebar-section-header-first", firstVisibleKey == "mounts");
        PluginsSectionHeader.Classes.Set("sidebar-section-header-first", firstVisibleKey == "plugins");
        AiSectionHeader.Classes.Set("sidebar-section-header-first", firstVisibleKey == "ai");

        var customHeaders = CustomGroupsControl.GetVisualDescendants()
            .OfType<Grid>()
            .Where(grid => grid.Classes.Contains("custom-group-header"))
            .ToArray();
        for (var i = 0; i < customHeaders.Length; i++)
            customHeaders[i].Classes.Set("sidebar-section-header-first", firstVisibleKey == "custom_groups" && i == 0);

        PlaceSidebarToggleButton(firstVisibleKey);
    }

    private bool IsSectionCurrentlyVisible(string sectionKey) => sectionKey switch
    {
        "favorites" => FavoritesSection.IsVisible,
        "recent_files" => RecentFilesSection.IsVisible,
        "locations" => LocationsSection.IsVisible,
        "mounts" => MountedLocationsHeader.IsVisible,
        "plugins" => PluginsSection.IsVisible,
        "ai" => AiSection.IsVisible,
        "custom_groups" => (ViewModel?.CustomGroups.Count ?? 0) > 0,
        _ => false
    };

    // ── Active state highlighting ──

    private void UpdateActiveStates()
    {
        UpdateAccessStatus();
        if (ViewModel == null) return;
        var current = Platforms.Abstractions.PlatformPath.Normalize(ViewModel.CurrentPath);
        var home = Platforms.Abstractions.PlatformPath.Normalize(ViewModel.HomeDirectory);
        var cmp = Platforms.Abstractions.PlatformPath.Comparison;
        var rootDir = Platforms.Abstractions.PlatformPath.Normalize(OperatingSystem.IsWindows() ? (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\") : "/");

        ToggleClass(UsernameItem, string.Equals(current, home, cmp));
        ToggleClass(DesktopItem, string.Equals(current, Platforms.Abstractions.PlatformPath.GetUserFolder(home, "Desktop"), cmp));
        ToggleClass(DocumentsItem, string.Equals(current, Platforms.Abstractions.PlatformPath.GetUserFolder(home, "Documents"), cmp));
        ToggleClass(DownloadsItem, string.Equals(current, Platforms.Abstractions.PlatformPath.GetUserFolder(home, "Downloads"), cmp));
        ToggleClass(PicturesItem, string.Equals(current, Platforms.Abstractions.PlatformPath.GetUserFolder(home, "Pictures"), cmp));
        ToggleClass(MusicItem, string.Equals(current, Platforms.Abstractions.PlatformPath.GetUserFolder(home, "Music"), cmp));
        ToggleClass(VolumeItem, string.Equals(current, rootDir, cmp));
        ToggleClass(ApplicationsItem, !OperatingSystem.IsWindows() && string.Equals(current, "/Applications", cmp));
        ToggleClass(TrashItem, ViewModel.IsTrashActive);
        ToggleClass(NetworkItem, ViewModel.IsNetworkPage);

        ToggleClass(AiPeopleItem, ViewModel.IsAiView && ViewModel.AiViewMode == AiViewMode.People);
        ToggleClass(AiCategoriesItem, ViewModel.IsAiView && ViewModel.AiViewMode == AiViewMode.Categories);
        ToggleClass(AiLocationsItem, ViewModel.IsAiView && ViewModel.AiViewMode == AiViewMode.Locations);
        ToggleClass(AiDatesItem, ViewModel.IsAiView && ViewModel.AiViewMode == AiViewMode.Dates);
        ToggleClass(AiTextSearchItem, ViewModel.IsAiView && ViewModel.AiViewMode == AiViewMode.TextSearch);
        UpdateDynamicActiveStates();
    }

    private void UpdateDynamicActiveStates()
    {
        if (ViewModel == null) return;

        foreach (var border in this.GetVisualDescendants().OfType<Border>())
        {
            if (!border.Classes.Contains("sidebar-item"))
                continue;
            var active = border.Tag switch
            {
                string path => string.Equals(ViewModel.CurrentPath, path, StringComparison.Ordinal),
                VolumeInfo volume => Platforms.Abstractions.PlatformPath.PathsEqual(
                    Platforms.Abstractions.PlatformPath.Normalize(ViewModel.CurrentPath),
                    Platforms.Abstractions.PlatformPath.Normalize(volume.Path)),
                SidebarDiskTreeItem disk => Platforms.Abstractions.PlatformPath.PathsEqual(
                    Platforms.Abstractions.PlatformPath.Normalize(ViewModel.CurrentPath),
                    Platforms.Abstractions.PlatformPath.Normalize(disk.Path)),
                NetworkLocationRow row => row.Server?.ServiceType == RemoteServiceType.Sftp
                    ? ViewModel.IsRemoteView && ViewModel.CurrentRemoteServerId == row.Server.Id
                    : row.Volume != null && DirectoryAccess.IsWithin(ViewModel.CurrentPath, row.Volume.Path),
                FileTag tag => string.Equals(ViewModel.CurrentPath, tag.VirtualPath, StringComparison.Ordinal),
                _ => false
            };

            if (border.Tag is string or VolumeInfo or SidebarDiskTreeItem or FileTag or NetworkLocationRow)
                ToggleClass(border, active);
        }
    }

    private static void ToggleClass(Border? border, bool active)
    {
        if (border == null) return;
        if (active)
            border.Classes.Add("active");
        else
            border.Classes.Remove("active");
    }

    // ── Sidebar item clicks (Border-based items) ──

    private async void OnSidebarItemPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border border
            && e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed)
            await NavigateSidebarItemAsync(border);
    }

    private async void OnPinnedFolderChevronPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: PinnedFolder pin }
            || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;
        e.Handled = true;
        await pin.ToggleExpandAsync(ViewModel?.HideDotFolders ?? true);
        Dispatcher.UIThread.Post(UpdateDynamicActiveStates);
    }

    private async void OnSystemDiskChevronPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel?.SystemDiskTreeItem is not { } disk
            || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;
        e.Handled = true;
        await disk.ToggleExpandAsync(ViewModel.HideDotFolders);
        Dispatcher.UIThread.Post(UpdateDynamicActiveStates);
    }

    private async void OnDiskTreeChevronPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: SidebarDiskTreeItem disk }
            || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;
        e.Handled = true;
        await disk.ToggleExpandAsync(ViewModel?.HideDotFolders ?? true);
        Dispatcher.UIThread.Post(UpdateDynamicActiveStates);
    }

    private async void OnFolderTreeChevronPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: SidebarFolderTreeNode node }
            || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;
        e.Handled = true;
        await node.ToggleExpandAsync(ViewModel?.HideDotFolders ?? true);
        Dispatcher.UIThread.Post(UpdateDynamicActiveStates);
    }

    private async void OnFolderTreeNodePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: SidebarFolderTreeNode node }
            || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed
            || ViewModel == null)
            return;
        e.Handled = true;
        await ViewModel.NavigateToCommand.ExecuteAsync(node.FullPath);
        UpdateActiveStates();
    }

    private async void OnSidebarKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (CancelPinDrag() || CancelPluginItemDrag() || CancelGroupDrag()))
        {
            e.Handled = true;
            return;
        }
        if (e.Key is not (Key.Enter or Key.Space))
            return;

        // Child editors and buttons own their own Enter/Space behavior.
        if (e.Source is TextBox or Button)
            return;
        if (e.Source is Grid header && ViewModel != null)
        {
            if (header == PinnedFoldersHeaderRow) ViewModel.ToggleFavoritesCollapsedCommand.Execute(null);
            else if (header == RecentFilesSectionHeader) ViewModel.ToggleRecentFilesCollapsedCommand.Execute(null);
            else if (header == LocationsSectionHeader) ViewModel.ToggleLocationsCollapsedCommand.Execute(null);
            else if (header == MountedLocationsHeader) ViewModel.ToggleMountsCollapsedCommand.Execute(null);
            else if (header == PluginsSectionHeader) ViewModel.TogglePluginsCollapsedCommand.Execute(null);
            else if (header == AiSectionHeader) ViewModel.ToggleAiCollapsedCommand.Execute(null);
            else if (header.Classes.Contains("custom-group-header") && header.DataContext is PinnedFolderGroup group)
                ViewModel.ToggleCustomGroupCollapsed(group.Id);
            else return;
            e.Handled = true;
            return;
        }
        var border = e.Source as Border;
        if (border?.Classes.Contains("sidebar-item") != true)
            border = (e.Source as Visual)?.GetVisualAncestors().OfType<Border>()
                .FirstOrDefault(candidate => candidate.Classes.Contains("sidebar-item"));
        if (border == null || !await NavigateSidebarItemAsync(border))
            return;

        e.Handled = true;
    }

    private async Task<bool> NavigateSidebarItemAsync(Border border)
    {
        if (border == SidebarSettingsItem)
        {
            if (TopLevel.GetTopLevel(this) is MainWindow window)
                window.OpenSettings();
            return true;
        }

        if (ViewModel == null)
            return false;

        var path = GetSidebarFolderPath(border);
        // Saved connections navigate to their configured directory through the coordinator.
        if (border.Tag is NetworkLocationRow { Server: not null }) path = null;
        AiViewMode? aiMode = null;

        if (border == TrashItem) path = ViewModel.TrashPath;
        else if (border == AiPeopleItem) aiMode = AiViewMode.People;
        else if (border == AiCategoriesItem) aiMode = AiViewMode.Categories;
        else if (border == AiLocationsItem) aiMode = AiViewMode.Locations;
        else if (border == AiDatesItem) aiMode = AiViewMode.Dates;
        else if (border == AiTextSearchItem) aiMode = AiViewMode.TextSearch;

        if (path != null)
        {
            if (VirtualPath.TryParsePluginPath(path, out var pluginId, out var surfaceId) &&
                TopLevel.GetTopLevel(this) is MainWindow pluginHostWindow)
            {
                await pluginHostWindow.OpenPluginSurfaceTabAsync(pluginId, surfaceId);
            }
            else
            {
                await ViewModel.NavigateToCommand.ExecuteAsync(path);
            }
        }
        else if (aiMode.HasValue)
            await ViewModel.NavigateToAiViewAsync(aiMode.Value);
        else if (border.Tag is FileTag tag)
            await ViewModel.NavigateToTagAsync(tag);
        else if (border.Tag is NetworkLocationRow row)
        {
            await OpenNetworkLocationAsync(row);
            RefreshNetworkLocations();
        }
        else
            return false;

        UpdateActiveStates();
        return true;
    }

    private void OnPinnedFolderLoaded(object? sender, RoutedEventArgs e) => UpdateDynamicActiveStates();

    private void OnUnpinPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
    }

    private string? GetSidebarFolderPath(Border? border)
    {
        if (border == null || ViewModel == null) return null;
        if (border == UsernameItem) return ViewModel.HomeDirectory;
        if (border == DesktopItem) return Platforms.Abstractions.PlatformPath.GetUserFolder(ViewModel.HomeDirectory, "Desktop");
        if (border == DocumentsItem) return Platforms.Abstractions.PlatformPath.GetUserFolder(ViewModel.HomeDirectory, "Documents");
        if (border == DownloadsItem) return Platforms.Abstractions.PlatformPath.GetUserFolder(ViewModel.HomeDirectory, "Downloads");
        if (border == PicturesItem) return Platforms.Abstractions.PlatformPath.GetUserFolder(ViewModel.HomeDirectory, "Pictures");
        if (border == MusicItem) return Platforms.Abstractions.PlatformPath.GetUserFolder(ViewModel.HomeDirectory, "Music");
        if (border == VolumeItem) return OperatingSystem.IsWindows() ? (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\") : "/";
        if (border == ApplicationsItem) return OperatingSystem.IsWindows() ? null : "/Applications";
        return border.Tag switch
        {
            string path => path,
            VolumeInfo volume => volume.Path,
            SidebarDiskTreeItem disk => disk.Path,
            NetworkLocationRow { Volume: { } volume } row => row.Server != null
                ? NetworkMountAddress.LocationWithin(row.Server, volume.Path) : volume.Path,
            _ => null
        };
    }

    private Border? FindSidebarDropRow(DragEventArgs e)
    {
        // Resolve the release position again, including when Source is the sidebar itself.
        for (var visual = this.InputHitTest(e.GetPosition(this)) as Visual;
             visual != null && visual != this; visual = visual.GetVisualParent())
            if (visual is Border border && border.Classes.Contains("sidebar-item"))
                return border;
        return null;
    }

    private void OnSidebarDragOver(object? sender, DragEventArgs e)
    {
        var allowedEffects = e.DragEffects;
        var paths = GetDroppedPaths(e.DataTransfer);
        e.Handled = true;
        e.DragEffects = DragDropEffects.None;

        // First check if dragging folders into a pin insertion zone (edges of pin rows, headers, dividers, gaps).
        var pinSlot = FindExternalPinDropSlot(e, paths);
        if (pinSlot != null)
        {
            ClearFolderDropTarget();
            ShowExternalPinDropSlot(pinSlot);
            e.DragEffects = DragDropEffects.Copy;
            return;
        }

        ClearExternalPinDropSlot();
        var row = FindSidebarDropRow(e);
        var targetPath = GetSidebarFolderPath(row);
        if (targetPath != null)
        {
            e.DragEffects = FileDropPolicy.GetEffect(paths, targetPath, allowedEffects);
            if (e.DragEffects != DragDropEffects.None)
            {
                if (_folderDropTarget != row || _folderDropPath != targetPath)
                {
                    ClearFolderDropTarget();
                    _folderDropTarget = row;
                    _folderDropPath = targetPath;
                    row!.Classes.Add("folder-drop-target");
                    _folderHoverTimer = ScheduleFolderHover(
                        () => OpenHoveredFolderAsync(row, targetPath), TimeSpan.FromMilliseconds(600));
                }
                return;
            }
        }
        ClearFolderDropTarget();
        if (row == null && GetPinnedFolderDropGroup(e) != null && paths.Length > 0 && paths.All(Directory.Exists))
            e.DragEffects = DragDropEffects.Copy;
    }

    private async void OpenHoveredFolderAsync(Border row, string path)
    {
        _folderHoverTimer = null;
        var viewModel = ViewModel;
        if (_folderDropTarget != row || _folderDropPath != path || viewModel == null
            || !row.IsEffectivelyVisible || TopLevel.GetTopLevel(row) == null || viewModel.CurrentPath == path)
            return;
        try
        {
            await viewModel.NavigateToAsync(path);
        }
        catch (Exception ex)
        {
            viewModel.StatusText = MacExplorer.Services.Impl.LocalizationText.Get("打开文件夹失败: {0}", ex.Message);
        }
    }

    private void OnSidebarDragLeave(object? sender, DragEventArgs e)
    {
        ClearFolderDropTarget();
        ClearExternalPinDropSlot();
    }

    private async void OnSidebarDrop(object? sender, DragEventArgs e)
    {
        var allowedEffects = e.DragEffects;
        var paths = GetDroppedPaths(e.DataTransfer).Distinct(StringComparer.Ordinal).ToArray();
        var pinSlot = _activePinSlot ?? FindExternalPinDropSlot(e, paths);
        var row = FindSidebarDropRow(e);
        var targetPath = GetSidebarFolderPath(row);
        ClearFolderDropTarget();
        ClearExternalPinDropSlot();
        e.Handled = true;
        e.DragEffects = DragDropEffects.None;
        var viewModel = ViewModel;
        if (viewModel == null) return;
        using var sourceAccess = Platforms.MacOS.MacNativeFileDrop.AcquireAccess();
        try
        {
            if (pinSlot != null && paths.Length > 0 && paths.All(Directory.Exists))
            {
                e.DragEffects = DragDropEffects.Copy;
                var anchorId = pinSlot.AnchorId;
                var afterAnchor = pinSlot.AfterAnchor;
                foreach (var path in paths)
                {
                    await viewModel.PinFolderAtAsync(path, new DirectoryInfo(path).Name, pinSlot.GroupId, anchorId, afterAnchor);
                    if (viewModel.AllPinnedFolders.FirstOrDefault(p => p.GroupId == pinSlot.GroupId && p.FolderPath == path) is { } created)
                    {
                        anchorId = created.Id;
                        afterAnchor = true;
                    }
                }
                return;
            }

            if (targetPath != null)
            {
                var effect = FileDropPolicy.GetEffect(paths, targetPath, allowedEffects);
                if (effect == DragDropEffects.None || !Directory.Exists(targetPath)) return;
                if (effect == DragDropEffects.Move)
                    paths = paths.Where(path => !FileDropPolicy.IsSameDestination(path, targetPath)).ToArray();

                var authorization = Platforms.MacOS.MacNativeFileDrop.AuthorizeSourcesAsync(TopLevel.GetTopLevel(this) as Window, paths);
                if (!authorization.IsCompleted) e.DragEffects = allowedEffects & DragDropEffects.Copy;
                if (!await authorization) { e.DragEffects = DragDropEffects.None; return; }
                if (effect == DragDropEffects.Copy)
                {
                    var copied = await App.Services.GetRequiredService<IDragDropService>()
                        .DropFilesAsync(paths, targetPath, forceCopy: true, forceMove: false);
                    e.DragEffects = copied ? effect : DragDropEffects.None;
                    return;
                }
                var fileService = App.Services.GetRequiredService<IFileService>();
                var target = await fileService.GetEntryAsync(targetPath);
                if (target is not { IsDirectory: true, IsWritable: true }) return;
                var entries = (await Task.WhenAll(paths.Select(fileService.GetEntryAsync)))
                    .OfType<FileSystemEntry>().ToArray();
                if (entries.Length == 0) return;
                e.DragEffects = effect;
                await viewModel.MoveEntriesAsync(entries, target);
                return;
            }

            var groupId = GetPinnedFolderDropGroup(e);
            if (row != null || groupId == null || paths.Length == 0 || !paths.All(Directory.Exists)) return;
            e.DragEffects = DragDropEffects.Copy;
            foreach (var path in paths)
                await viewModel.PinFolderAsync(path, new DirectoryInfo(path).Name, groupId.Value);
        }
        catch (Exception ex)
        {
            e.DragEffects = DragDropEffects.None;
            viewModel.StatusText = MacExplorer.Services.Impl.LocalizationText.Get("拖放失败: {0}", ex.Message);
        }
    }

    private int? GetPinnedFolderDropGroup(DragEventArgs e)
    {
        for (var hit = this.InputHitTest(e.GetPosition(this)) as Visual; hit != null && hit != this; hit = hit.GetVisualParent())
            if (hit is Control control && GetPinDropGroup(control) is int groupId) return groupId;
        return null;
    }

    private int? GetPinDropGroup(Control control)
    {
        if (control == PinnedFoldersHeaderRow || control == PinnedFoldersControl) return 0;
        if (control.DataContext is PinnedFolderGroup group &&
            (control.Classes.Contains("custom-group-header") || control.Classes.Contains("pinned-folder-group")))
            return group.Id;
        return null;
    }

    private static string[] GetDroppedPaths(IDataTransfer data) => FileListView.GetDroppedPaths(data);

    private void ClearFolderDropTarget()
    {
        _folderHoverTimer?.Dispose();
        _folderHoverTimer = null;
        _folderDropTarget?.Classes.Remove("folder-drop-target");
        _folderDropTarget = null;
        _folderDropPath = null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (FeatureAccess.Current is { } access) access.Changed += OnAccessChanged;
        if (MacExplorer.Services.Impl.LocalizationService.Current is { } language)
            language.LanguageChanged += UpdateActiveStates;
        _networkLocations = App.Services?.GetService<INetworkLocationService>();
        if (_networkLocations != null) _networkLocations.Changed += OnConnectionsChanged;
        UpdateShowFolderTreeExpandButton();
        UpdatePrimarySectionContentVisibility();
        ApplySidebarSectionOrder();
        ApplyFavoritesItemOrder();
        ApplyLocationsItemOrder();
        ApplyAiItemOrder();
        ApplyPluginItemsSplit();
        RefreshNetworkLocations();
        UpdateActiveStates();
    }

    private void OnAccessChanged() => Dispatcher.UIThread.Post(UpdateAccessStatus);
    private void UpdateAccessStatus()
    {
        var access = FeatureAccess.Current;
        AccessStatusButton.IsVisible = access != null && access.Snapshot.State != FeatureAccessState.Website;
        if (access == null) return;
        var snapshot = access.Snapshot;
        AccessStatusText.Text = snapshot.State == FeatureAccessState.AppTrial
            ? Services.Impl.LocalizationText.Get("access.trial_remaining", Math.Max(1, (int)Math.Ceiling((snapshot.ExpiresAt!.Value - DateTimeOffset.UtcNow).TotalDays)))
            : Services.Impl.LocalizationText.Get(snapshot.State == FeatureAccessState.Subscribed ? "access.subscribed"
                : snapshot.State == FeatureAccessState.Initializing ? "access.preparing" : "access.free");
        ToolTip.SetTip(AccessStatusButton, AccessStatusText.Text);
        Avalonia.Automation.AutomationProperties.SetName(AccessStatusButton, AccessStatusText.Text);
    }
    private void OnUpgradeAccess(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is MacExplorer.Controls.AppWindow window) window.ShowUpgrade();
    }

    private void OnConnectionsChanged() => Dispatcher.UIThread.Post(RefreshNetworkLocations);

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPinDrag();
        CancelPluginItemDrag();
        CancelGroupDrag();
        ClearFolderDropTarget();
        ClearExternalPinDropSlot();
        if (FeatureAccess.Current is { } access) access.Changed -= OnAccessChanged;
        if (_networkLocations != null) _networkLocations.Changed -= OnConnectionsChanged;
        _networkLocations = null;
        if (MacExplorer.Services.Impl.LocalizationService.Current is { } language)
            language.LanguageChanged -= UpdateActiveStates;
        base.OnDetachedFromVisualTree(e);
    }

    // ── ListBox selection handlers ──

    private async void OnVolumePressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed
            || ViewModel == null) return;
        var path = sender switch
        {
            Border { Tag: SidebarDiskTreeItem disk } => disk.Path,
            Border { Tag: VolumeInfo vol } => vol.Path,
            _ => null
        };
        if (path == null) return;
        await ViewModel.NavigateToCommand.ExecuteAsync(path);
        UpdateActiveStates();
    }

    private async void OnRecentFilePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: SidebarRecentFileItem item }
            || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed
            || ViewModel == null) return;
        e.Handled = true;
        await ViewModel.OpenRecentFileAsync(item.Path);
    }

    // ── Actions ──

    private async void OnOpenDiskManagement(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (TopLevel.GetTopLevel(this) is MainWindow window)
            await window.OpenDiskManagementAsync();
    }

    private async void UnpinFolder(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PinnedFolder pin } || ViewModel == null) return;
        try { await ViewModel.UnpinFolderAsync(pin.FolderPath, pin.GroupId); }
        catch (Exception ex) { ViewModel.StatusText = Services.Impl.LocalizationText.Get("sidebar.groups.operation_failed", ex.Message); }
    }

    private async void EjectVolume(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || ViewModel == null) return;
        if (btn.Tag is VolumeInfo vol)
            await ViewModel.EjectVolumeCommand.ExecuteAsync(vol);
    }

    private async Task OpenNetworkLocationAsync(NetworkLocationRow row)
    {
        if (ViewModel == null) return;
        if (row.Volume != null) await ViewModel.NavigateToAsync(row.Volume.Path);
        else if (row.Server != null) await ViewModel.ConnectToServerAsync(row.Server);
    }

    private async void OnNetworkLocationPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { Tag: NetworkLocationRow row } || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        await OpenNetworkLocationAsync(row);
        UpdateActiveStates();
    }

    private async void OnDisconnectNetworkLocation(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: NetworkLocationRow row } || ViewModel == null) return;
        if (row.Server != null) await ViewModel.DisconnectServerAsync(row.Server);
        else if (row.Volume != null) await ViewModel.EjectVolumeAsync(row.Volume);
        RefreshNetworkLocations();
    }

    private void RefreshNetworkLocations()
    {
        var local = ViewModel?.ExternalVolumes.Where(v => !v.IsNetwork).ToArray() ?? [];
        if (!ExternalVolumesEqual(_renderedExternalVolumes, local))
        {
            _renderedExternalVolumes = local;
            ExternalVolumesControl.ItemsSource = local;
        }
        ExternalVolumesControl.IsVisible = local.Length > 0;
        var rows = (_networkLocations?.GetLocations()
            ?? MacExplorer.Services.Impl.NetworkLocationService.Build([], ViewModel?.ExternalVolumes ?? [], [], null))
            .Where(row => row.IsConnected).ToArray();
        if (!NetworkLocationsEqual(_renderedNetworkLocations, rows))
        {
            _renderedNetworkLocations = rows;
            NetworkLocationsList.ItemsSource = rows;
        }
        NetworkLocationsList.IsVisible = rows.Length > 0;
        var mountCount = local.Length + rows.Length;
        var mountsEnabled = ViewModel?.ShowSidebarMountsSectionEnabled ?? true;
        MountedLocationsHeader.IsVisible = mountsEnabled && mountCount > 0;
        MountsSection.IsVisible = ViewModel == null || (mountsEnabled && mountCount > 0);
        MountsCountText.Text = mountCount.ToString();
        UpdateFirstSectionHeaderClass();
        Dispatcher.UIThread.Post(UpdateActiveStates);
    }

    private static bool ExternalVolumesEqual(VolumeInfo[] a, VolumeInfo[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i].Path, b[i].Path, StringComparison.Ordinal) ||
                !string.Equals(a[i].DisplayName, b[i].DisplayName, StringComparison.Ordinal) ||
                a[i].IsRemovable != b[i].IsRemovable)
                return false;
        }
        return true;
    }

    private static bool NetworkLocationsEqual(NetworkLocationRow[] a, NetworkLocationRow[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i].DisplayName, b[i].DisplayName, StringComparison.Ordinal) ||
                a[i].IsConnected != b[i].IsConnected ||
                !string.Equals(a[i].Server?.Id, b[i].Server?.Id, StringComparison.Ordinal) ||
                !string.Equals(a[i].Volume?.Path, b[i].Volume?.Path, StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
