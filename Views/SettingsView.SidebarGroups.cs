using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.Views.Dialogs;

namespace MacExplorer.Views;

public partial class SettingsView
{
    private async void OnAddSidebarGroup(object? sender, RoutedEventArgs e)
    {
        if (_pinnedFolderService == null || HostWindow is not { } owner) return;
        var dialog = new TabGroupNameDialog("", "sidebar.groups.add", "sidebar.groups.name",
            async name => { await _pinnedFolderService.CreateGroupAsync(name); });
        await dialog.ShowDialog<string?>(owner);
    }

    private async void OnRenameSidebarGroup(object? sender, RoutedEventArgs e)
    {
        if (_pinnedFolderService == null || sender is not Button { Tag: PinnedFolderGroup group } || HostWindow is not { } owner) return;
        var dialog = new TabGroupNameDialog(group.Name, "sidebar.groups.rename", "sidebar.groups.name",
            name => _pinnedFolderService.RenameGroupAsync(group.Id, name));
        await dialog.ShowDialog<string?>(owner);
    }

    private async void OnDeleteSidebarGroup(object? sender, RoutedEventArgs e)
    {
        if (_pinnedFolderService == null || sender is not Button { Tag: PinnedFolderGroup group } || HostWindow is not { } owner) return;
        var dialog = new ConfirmDialog("sidebar.groups.delete",
            LocalizationText.Get("sidebar.groups.delete_message", group.Name), "sidebar.groups.delete");
        if (!await dialog.ShowDialog<bool>(owner)) return;
        try { await _pinnedFolderService.DeleteGroupAsync(group.Id); }
        catch (Exception ex) { ShowErrorToast(LocalizationText.Get("sidebar.groups.operation_failed", ex.Message)); }
    }

    private async void OnManageCollections(object? sender, RoutedEventArgs e)
    {
        if (HostWindow is not { } owner) return;
        var service = ViewModel?.FileTagService
            ?? (App.Services != null ? Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<Services.IFileTagService>(App.Services) : null);
        if (service == null) return;
        var dialog = new CollectionManagerDialog(service, navigateAsync: ViewModel != null ? tag => ViewModel.NavigateToTagAsync(tag) : null);
        await dialog.ShowDialog(owner);
    }
}
