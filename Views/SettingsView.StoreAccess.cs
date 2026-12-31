using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

public sealed partial class AwSettingsView
{
    private string? _storeAccessActionError;
    private string? _storeSubscriptionError;
    private bool _storeAccessBusy;
    private bool _storeSubscriptionBusy;
    internal Task? LastStoreAccessActionForTest { get; private set; }
    internal Task? LastStoreSubscriptionActionForTest { get; private set; }
    internal Func<Task>? ManageStoreSubscriptionOverrideForTest { get; set; }

    private string StoreAccessText(string literal, params object?[] args)
        => Loc(LocalizationCatalog.LiteralKeys.GetValueOrDefault(literal, literal), args);

    // Only render/read the persistent bookmark manager in the Store channel.
    private Div? BuildStoreDirectoryAccessSection()
    {
        if (!IsAppStoreChannel) return null;
        var access = DirectoryAccess.Current;
        var authorized = access.AuthorizedRoots;
        var unavailable = access.UnavailableRoots;
        var rows = new List<Node>();
        foreach (var path in authorized.Concat(unavailable).Distinct(StringComparer.Ordinal))
        {
            var offline = unavailable.Contains(path, StringComparer.Ordinal);
            var row = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:8px;padding:12px 16px;min-height:48px;"
            };
            row.Attributes["data-role"] = "store-access-root";
            row.Attributes["data-path"] = path;
            row.Attributes["data-unavailable"] = offline ? "true" : "false";
            var name = new Span(path)
            {
                Style = "flex:1;min-width:0;font-size:13px;color:var(--text-primary);overflow:hidden;white-space:nowrap;text-overflow:ellipsis;"
            };
            name.Attributes["title"] = path;
            row.Children.Add(name);
            if (offline)
                row.Children.Add(new Span(StoreAccessText("离线或失效"))
                {
                    Style = "flex-shrink:0;font-size:11.5px;color:var(--text-secondary);"
                });
            var remove = GlobalControls.Button(StoreAccessText("移除"),
                () => StartStoreAccessAction(() =>
                {
                    // This operation revokes the saved bookmark only; no file or directory operation.
                    DirectoryAccess.Current.Revoke(path);
                    return Task.CompletedTask;
                }), "ghost", compact: true, enabled: !_storeAccessBusy);
            remove.Attributes["data-role"] = "store-access-revoke";
            remove.Attributes["data-path"] = path;
            remove.Attributes["aria-label"] = StoreAccessText("移除授权 {0}", path);
            row.Children.Add(remove);
            rows.Add(row);
        }

        var actions = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;padding:12px 16px;min-height:48px;flex-wrap:wrap;"
        };
        var grant = GlobalControls.Button(Loc("settings.choose_folder"),
            () => StartStoreAccessAction(GrantStoreDirectoriesAsync),
            "secondary", compact: true, enabled: !_storeAccessBusy);
        grant.Attributes["data-role"] = "store-access-grant";
        var retry = GlobalControls.Button(Loc("settings.retry_access"),
            () => StartStoreAccessAction(() =>
            {
                DirectoryAccess.Current.RetryUnavailable();
                return Task.CompletedTask;
            }), "ghost", compact: true, enabled: !_storeAccessBusy);
        retry.Attributes["data-role"] = "store-access-retry";
        actions.Children.Add(grant);
        actions.Children.Add(retry);
        rows.Add(actions);

        var message = _storeAccessActionError ?? access.RestoreError ??
            (authorized.Count == 0
                ? StoreAccessText("选择需要浏览的文件夹；离线磁盘连接后可重试。")
                : StoreAccessText("授权包含所选文件夹及子目录。移除授权不会删除文件。"));
        var status = BuildInlineStatus(message, _storeAccessActionError != null || access.RestoreError != null);
        status.Attributes["data-role"] = "store-access-status";
        status.Attributes["data-text"] = message;
        var section = BuildSection(Loc("settings.file_access"), BuildGroup(rows.ToArray()), status);
        section.Attributes["data-role"] = "store-access-section";
        return section;
    }

    private async Task GrantStoreDirectoriesAsync()
    {
        var storage = ResolveStorageProvider();
        if (storage is not { CanPickFolder: true }) return;
        // The existing authorized picker stores explicit selected security-scoped bookmarks.
        // Cancel returns an empty result and does not grant a directory.
        await storage.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = StoreAccessText("选择允许访问的文件夹"),
            AllowMultiple = true
        });
    }

    private void StartStoreAccessAction(Func<Task> action)
    {
        if (!IsAppStoreChannel || _storeAccessBusy || _isUnmounted) return;
        LastStoreAccessActionForTest = RunStoreAccessActionAsync(action);
    }

    private async Task RunStoreAccessActionAsync(Func<Task> action)
    {
        _storeAccessBusy = true;
        _storeAccessActionError = null;
        InvalidateIfMounted();
        try { await action(); }
        catch (Exception ex) { _storeAccessActionError = ex.Message; }
        finally
        {
            _storeAccessBusy = false;
            InvalidateIfMounted();
        }
    }

    private Div? BuildStoreSubscriptionManagementRow()
    {
        if (!IsAppStoreChannel) return null;
        var manage = GlobalControls.Button(Loc("ui.241"), StartManageStoreSubscription,
            "secondary", compact: true, enabled: !_storeSubscriptionBusy);
        manage.Attributes["data-role"] = "store-subscription-manage";
        var row = BuildRow(Loc("ui.134"), manage, _storeSubscriptionError);
        row.Attributes["data-role"] = "store-subscription-row";
        return row;
    }

    private void StartManageStoreSubscription()
    {
        if (!IsAppStoreChannel || _isUnmounted || _storeSubscriptionBusy) return;
        LastStoreSubscriptionActionForTest = ManageStoreSubscriptionAsync();
    }

    private async Task ManageStoreSubscriptionAsync()
    {
        _storeSubscriptionBusy = true;
        _storeSubscriptionError = null;
        InvalidateIfMounted();
        try
        {
            if (ManageStoreSubscriptionOverrideForTest is { } manage)
                await manage();
            else if ((_services.GetService<SubscriptionService>() ?? SubscriptionAccess.Current) is { } subscription)
                await subscription.ManageAsync();
        }
        catch (Exception ex) { _storeSubscriptionError = ex.Message; }
        finally
        {
            _storeSubscriptionBusy = false;
            InvalidateIfMounted();
        }
    }
}
