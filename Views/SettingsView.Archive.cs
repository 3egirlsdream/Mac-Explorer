using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using MacExplorer.Models;
using MacExplorer.Services;

namespace MacExplorer.Views;

public partial class SettingsView
{
    private void LoadArchiveSettings()
    {
        GetPageControl<ComboBox>("files", "ArchiveDoubleClickCombo").SelectedIndex =
            _settingsService.Get(ArchivePreferences.ExtractOnDoubleClick, false) ? 1 : 0;
        GetPageControl<ComboBox>("files", "ArchiveFormatCombo").SelectedIndex = (int)ArchivePreferences.ReadFormat(_settingsService);
        GetPageControl<ToggleSwitch>("files", "ArchiveOpenNamedFolderToggle").IsChecked =
            _settingsService.Get(ArchivePreferences.OpenNamedFolderAfterExtraction, false);
        GetPageControl<ToggleSwitch>("files", "ArchiveThumbnailsToggle").IsChecked =
            _settingsService.Get(ArchivePreferences.ShowThumbnails, true);
        GetPageControl<ToggleSwitch>("files", "ArchivePasswordsToggle").IsChecked =
            _settingsService.Get(ArchivePreferences.SavePasswords, false);
    }

    private void OnArchiveChoiceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || sender is not ComboBox { SelectedIndex: >= 0 } choice) return;
        if (choice.Name == "ArchiveDoubleClickCombo")
            _settingsService.Set(ArchivePreferences.ExtractOnDoubleClick, choice.SelectedIndex == 1);
        else
            _settingsService.Set(ArchivePreferences.DefaultFormat, ((ArchiveFormat)choice.SelectedIndex).ToString());
    }

    private void OnArchiveToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing || sender is not ToggleSwitch toggle) return;
        var preference = toggle.Name switch
        {
            "ArchiveOpenNamedFolderToggle" => ArchivePreferences.OpenNamedFolderAfterExtraction,
            "ArchiveThumbnailsToggle" => ArchivePreferences.ShowThumbnails,
            "ArchivePasswordsToggle" => ArchivePreferences.SavePasswords,
            _ => null
        };
        if (preference != null) _settingsService.Set(preference, toggle.IsChecked == true);
    }
}
