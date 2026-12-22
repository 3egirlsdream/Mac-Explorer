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
            var truncation = ReadFileNameTruncationMode();
            SyncDirectoryDefaultPills("file-name-truncation", truncation.ToString());
            UpdateFileNameTruncationHint(truncation);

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
        if (_disposed || _syncingDirectoryDefaultsUi
            || (!DirectoryDefaultsSettings.IsSettingKey(key) && key != Controls.FileNameText.SettingKey)
            || !IsPageLoaded("display"))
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

    private Controls.FileNameTruncationMode ReadFileNameTruncationMode()
    {
        var raw = _settingsService.Get(Controls.FileNameText.SettingKey);
        return Enum.TryParse<Controls.FileNameTruncationMode>(raw, ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed)
            ? parsed
            : Controls.FileNameTruncationMode.Middle;
    }

    private void UpdateFileNameTruncationHint(Controls.FileNameTruncationMode mode)
    {
        FileNameTruncationPreview.Text = mode == Controls.FileNameTruncationMode.End
            ? Services.Impl.LocalizationText.Get("示例：2026年项目总结报告_第一季度…")
            : Services.Impl.LocalizationText.Get("示例：2026年项目总结报告…终稿v2.docx");
    }

    private void OnFileNameTruncationClicked(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _syncingDirectoryDefaultsUi || sender is not Button { Tag: string raw }) return;
        if (!Enum.TryParse<Controls.FileNameTruncationMode>(raw, out var mode)) return;
        _settingsService.Set(Controls.FileNameText.SettingKey, mode.ToString());
        Controls.FileNameText.Mode = mode;
        LoadDirectoryDefaultsSettings();
    }
}
