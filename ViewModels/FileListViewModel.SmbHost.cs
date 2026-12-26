using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    private readonly Dictionary<string, (string Domain, string Username, string Password)> _sessionSmbCredentials =
        new(StringComparer.OrdinalIgnoreCase);

    internal ISmbHostShareService? SmbHostShareService { get; set; }
    internal Func<string, SmbShareErrorKind, CancellationToken, Task<SmbCredentialsInput?>>? SmbCredentialPrompter { get; set; }

    public bool IsSmbHostView => _navigation.IsSmbHostView;

    private ISmbHostShareService? ResolveSmbHostShareService()
        => SmbHostShareService ?? App.Services?.GetService<ISmbHostShareService>();

    private bool CanBrowseUncHost(string path)
        => SmbAddress.TryParseUncHost(path, out _)
           && (OperatingSystem.IsWindows() || SmbHostShareService?.IsSupported == true);

    private async Task NavigateToSmbHostAsync(string hostPath, bool recordHistory = true)
    {
        if (!SmbAddress.TryParseUncHost(hostPath, out var host))
            return;

        var normalized = SmbAddress.NormalizeUncHostPath(host);
        CancelDirectoryWork();
        _ai.Reset();
        _navigation.IsSearchMode = false;
        _navigation.SearchQuery = string.Empty;
        _navigation.IsHomePage = false;
        _navigation.IsArchiveView = false;
        _navigation.IsAiView = false;
        _navigation.IsRemoteView = false;
        _navigation.CurrentArchivePath = null;
        _navigation.CurrentArchiveInternalPath = string.Empty;
        _navigation.CurrentFaceClusterId = null;
        _navigation.CurrentAiContextLabel = null;
        _navigation.CurrentRemoteServerId = null;
        _navigation.SetWatchedDirectory(null);
        _navigation.IsSmbHostView = true;
        _navigation.CurrentSmbHost = host;
        if (recordHistory)
            _navigation.RecordSmbHostNavigation(normalized);
        else
        {
            _navigation.CurrentPath = normalized;
            _navigation.UpdateBreadcrumbsForSmbHost(normalized);
        }

        OnPropertyChanged(nameof(IsSmbHostView));
        OnPropertyChanged(nameof(CurrentLocationIcon));
        await RefreshSmbHostAsync(host, normalized);
    }

    private async Task RefreshSmbHostAsync(string? hostOverride = null, string? hostPathOverride = null)
    {
        var host = hostOverride ?? _navigation.CurrentSmbHost;
        if (string.IsNullOrWhiteSpace(host))
            return;

        var normalized = hostPathOverride ?? SmbAddress.NormalizeUncHostPath(host);
        var shareService = ResolveSmbHostShareService();
        if (shareService is not { IsSupported: true })
        {
            ReadErrorMessage = LocalizationText.Get("network.unc_host_macos_hint", host);
            ApplyEntries([]);
            StatusText = ReadErrorMessage;
            return;
        }

        var includeHidden = FolderSizeSettings.ShowHiddenSmbShares(_settingsService);
        _sessionSmbCredentials.TryGetValue(host, out var creds);

        ReadErrorMessage = string.Empty;
        IsLoading = true;
        try
        {
            var result = await shareService.ListSharesAsync(
                host,
                creds.Domain,
                creds.Username,
                creds.Password,
                includeHidden);

            if (result.ErrorKind == SmbShareErrorKind.AccessDenied)
            {
                var input = await PromptSmbCredentialsAsync(normalized, result.ErrorKind, CancellationToken.None);
                if (input != null)
                {
                    _sessionSmbCredentials[host] = (input.Domain, input.Username, input.Password);
                    result = await shareService.ListSharesAsync(
                        host, input.Domain, input.Username, input.Password, includeHidden);
                }
            }

            if (!string.Equals(_navigation.CurrentSmbHost, host, StringComparison.OrdinalIgnoreCase))
                return;

            if (!result.Succeeded)
            {
                ReadErrorMessage = result.ErrorMessage
                    ?? LocalizationText.Get("network.windows-share-enum-failed", result.ErrorKind.ToString());
                ApplyEntries([]);
                StatusText = ReadErrorMessage;
                return;
            }

            var entries = result.Shares.Select(share => new FileSystemEntry
            {
                FullPath = normalized + @"\" + share.Name,
                Name = share.Name,
                IsDirectory = true,
                IsWritable = false,
                IsHidden = share.IsHidden,
                IsVirtual = true,
                IconKey = "network-share",
                PluginBadgeTooltip = string.IsNullOrWhiteSpace(share.Remark) ? null : share.Remark
            }).ToArray();

            ApplyEntries(entries);
            StatusText = entries.Length == 0
                ? LocalizationText.Get("network.windows-smb-no-shares")
                : LocalizationText.Get("network.smb_host_status", host, entries.Length);
        }
        catch (Exception ex)
        {
            ReadErrorMessage = LocalizationText.Get("network.windows-share-enum-failed", ex.Message);
            ApplyEntries([]);
            StatusText = ReadErrorMessage;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task OpenSmbShareFromHostViewAsync(FileSystemEntry entry)
    {
        var shareService = ResolveSmbHostShareService();
        if (shareService is not { IsSupported: true })
        {
            await NavigateToAsync(entry.FullPath);
            return;
        }

        if (!SmbAddress.TryParseUncShareRoot(entry.FullPath, out var host, out _))
        {
            await NavigateToAsync(entry.FullPath);
            return;
        }

        IsLoading = true;
        try
        {
            var access = await shareService.ProbeShareAccessAsync(entry.FullPath);
            if (access == SmbShareErrorKind.AccessDenied)
            {
                var creds = _sessionSmbCredentials.TryGetValue(host, out var cached)
                    ? new SmbCredentialsInput(cached.Domain, cached.Username, cached.Password)
                    : await PromptSmbCredentialsAsync(entry.FullPath, access, CancellationToken.None);
                if (creds == null)
                    return;

                var (success, errKind, errMessage) = await shareService.MountShareAsync(
                    entry.FullPath, creds.Domain, creds.Username, creds.Password);
                if (!success && errKind == SmbShareErrorKind.AccessDenied)
                {
                    creds = await PromptSmbCredentialsAsync(entry.FullPath, errKind, CancellationToken.None);
                    if (creds == null) return;
                    (success, errKind, errMessage) = await shareService.MountShareAsync(
                        entry.FullPath, creds.Domain, creds.Username, creds.Password);
                }

                if (!success)
                {
                    StatusText = errMessage ?? LocalizationText.Get("network.connect-error", errKind.ToString());
                    return;
                }

                _sessionSmbCredentials[host] = (creds.Domain, creds.Username, creds.Password);
            }
            else if (access == SmbShareErrorKind.Unreachable)
            {
                StatusText = LocalizationText.Get("network.connect-error", entry.FullPath);
                return;
            }
        }
        finally
        {
            IsLoading = false;
        }

        await NavigateToAsync(entry.FullPath);
    }

    private Task<SmbCredentialsInput?> PromptSmbCredentialsAsync(
        string targetPath, SmbShareErrorKind errorKind, CancellationToken ct)
    {
        if (SmbCredentialPrompter != null)
            return SmbCredentialPrompter(targetPath, errorKind, ct);

        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows
            .LastOrDefault(w => w.IsActive)
            ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        return SmbCredentialDialog.PromptAsync(owner, targetPath, errorKind);
    }

    internal async Task SetShowHiddenSmbSharesAsync(bool show)
    {
        if (_settingsService != null)
            FolderSizeSettings.SetShowHiddenSmbShares(_settingsService, show);
        if (IsSmbHostView)
            await RefreshSmbHostAsync();
    }
}
