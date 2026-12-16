using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.ViewModels;

namespace MacExplorer.Views;

public partial class SettingsView
{
    private bool _syncingDirectoryDefaultsUi;

    private void LoadDirectoryDefaultsSettings()
    {
        var defaults = DirectoryDefaultsSettings.Read(_settingsService);
        _syncingDirectoryDefaultsUi = true;
        try
        {
            GlobalDirectoryDefaultsOverrideToggle.IsChecked = defaults.OverrideLocal;
            SyncDirectoryDefaultPills("dir-default-view", defaults.ViewMode.ToString());
            SyncDirectoryDefaultPills("dir-default-grid-layout", defaults.GridLayoutStyle.ToString());
            SyncDirectoryDefaultPills("dir-default-grid-density", defaults.GridDensity.ToString());
            SyncDirectoryDefaultPills("dir-default-sort", defaults.SortField.ToString());
            SyncDirectoryDefaultPills("dir-default-order", defaults.SortAscending ? "Ascending" : "Descending");
            SyncDirectoryDefaultPills("dir-default-priority", defaults.SortPriority.ToString());
            SyncDirectoryDefaultPills("dir-default-group", defaults.GroupField.ToString());

            var showGridOptions = defaults.ViewMode == ViewMode.Grid;
            DefaultGridLayoutRow.IsVisible = showGridOptions;
            DefaultGridDensityRow.IsVisible = showGridOptions && defaults.GridLayoutStyle != GridLayoutStyle.Standard;
        }
        finally
        {
            _syncingDirectoryDefaultsUi = false;
        }
    }

    private void SyncDirectoryDefaultPills(string groupClass, string activeTag)
    {
        foreach (var button in DirectoryDefaultsPanel.GetLogicalDescendants().OfType<Button>())
        {
            if (!button.Classes.Contains(groupClass)) continue;
            button.Classes.Set("active", string.Equals(button.Tag as string, activeTag, StringComparison.Ordinal));
        }
    }

    private void OnDirectoryDefaultsSettingChanged(string key)
    {
        if (_disposed || _syncingDirectoryDefaultsUi || !DirectoryDefaultsSettings.IsSettingKey(key) || !IsPageLoaded("display"))
            return;

        if (Dispatcher.UIThread.CheckAccess())
        {
            if (!_disposed && IsPageLoaded("display"))
                LoadDirectoryDefaultsSettings();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && IsPageLoaded("display"))
                    LoadDirectoryDefaultsSettings();
            });
        }
    }

    private void OnGlobalDirectoryDefaultsOverrideChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _syncingDirectoryDefaultsUi) return;
        DirectoryDefaultsSettings.SetOverrideLocal(_settingsService, GlobalDirectoryDefaultsOverrideToggle.IsChecked == true);
    }

    private void OnDefaultViewModeClicked(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _syncingDirectoryDefaultsUi || sender is not Button { Tag: string raw }) return;
        if (!Enum.TryParse<ViewMode>(raw, out var mode)) return;
        DirectoryDefaultsSettings.SetViewMode(_settingsService, mode);
        LoadDirectoryDefaultsSettings();
    }

    private void OnDefaultGridLayoutClicked(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _syncingDirectoryDefaultsUi || sender is not Button { Tag: string raw }) return;
        if (!Enum.TryParse<GridLayoutStyle>(raw, out var layout)) return;
        DirectoryDefaultsSettings.SetGridLayoutStyle(_settingsService, layout);
        LoadDirectoryDefaultsSettings();
    }

    private void OnDefaultGridDensityClicked(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _syncingDirectoryDefaultsUi || sender is not Button { Tag: string raw }) return;
        if (!Enum.TryParse<GridDensity>(raw, out var density)) return;
        DirectoryDefaultsSettings.SetGridDensity(_settingsService, density);
        LoadDirectoryDefaultsSettings();
    }

    private void OnDefaultSortFieldClicked(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _syncingDirectoryDefaultsUi || sender is not Button { Tag: string raw }) return;
        if (!Enum.TryParse<SortField>(raw, out var field)) return;
        DirectoryDefaultsSettings.SetSortField(_settingsService, field);
        LoadDirectoryDefaultsSettings();
    }

    private void OnDefaultSortOrderClicked(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _syncingDirectoryDefaultsUi || sender is not Button { Tag: string raw }) return;
        var ascending = string.Equals(raw, "Ascending", StringComparison.Ordinal);
        DirectoryDefaultsSettings.SetSortAscending(_settingsService, ascending);
        LoadDirectoryDefaultsSettings();
    }

    private void OnDefaultSortPriorityClicked(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _syncingDirectoryDefaultsUi || sender is not Button { Tag: string raw }) return;
        if (!Enum.TryParse<SortPriority>(raw, out var priority)) return;
        DirectoryDefaultsSettings.SetSortPriority(_settingsService, priority);
        LoadDirectoryDefaultsSettings();
    }

    private void OnDefaultGroupFieldClicked(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _syncingDirectoryDefaultsUi || sender is not Button { Tag: string raw }) return;
        if (!Enum.TryParse<GroupField>(raw, out var group)) return;
        DirectoryDefaultsSettings.SetGroupField(_settingsService, group);
        LoadDirectoryDefaultsSettings();
    }
}
