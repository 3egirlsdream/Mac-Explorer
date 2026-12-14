using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace MacExplorer.Views;

public partial class SettingsView
{
    private Button CheckGitButton => GetPageControl<Button>("integrations", "CheckGitButton");
    private ToggleSwitch ShowSidebarGitWorkspaceToggle => GetPageControl<ToggleSwitch>("integrations", "ShowSidebarGitWorkspaceToggle");
    private string? _gitVersion;
    private bool _checkingGit;

    private async void OnCheckGit(object? sender, RoutedEventArgs e) => await CheckGitAsync();

    private async Task CheckGitAsync()
    {
        if (_checkingGit || Design.IsDesignMode || _updateCancellation.IsCancellationRequested) return;

        _checkingGit = true;
        CheckGitButton.IsEnabled = false;
        RefreshGitStatus();
        _gitVersion = await _checkGitAvailability();
        if (_updateCancellation.IsCancellationRequested) return;

        _checkingGit = false;
        CheckGitButton.IsEnabled = true;
        RefreshGitStatus();
    }

    private void RefreshGitStatus()
    {
        GetPageControl<TextBlock>("integrations", "GitAvailabilityStatus").Text = _checkingGit
            ? _localizationService["settings.git.checking"]
            : _gitVersion is { } version
                ? _localizationService.Get("settings.git.available", version)
                : _localizationService["git.unavailable"];
        GetPageControl<TextBlock>("integrations", "GitInstallHint").IsVisible = !_checkingGit && _gitVersion == null;
    }
}
