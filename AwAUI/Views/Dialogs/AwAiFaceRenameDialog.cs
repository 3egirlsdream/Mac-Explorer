using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;

namespace MacExplorer.AwAUI.Views.Dialogs;

/// <summary>
/// Compact modal rename helper for virtual AI face cluster entries.
/// Guards entry identity, feature access, single-modal attempt discipline,
/// UI-dispatcher marshaling after modal await, and stale-target revalidation.
/// </summary>
internal static class AwAiFaceRenameDialog
{
    private static int _activeAttempt;

    internal static Func<string, string, string, Task<string?>>? PromptOverrideForTests { get; set; }
    internal static Func<Func<Task>, Task>? UiDispatchOverrideForTests { get; set; }

    internal static bool IsActiveAttempt => Volatile.Read(ref _activeAttempt) != 0;

    internal static async Task<bool> ShowAsync(FileListViewModel owner, FileSystemEntry entry)
    {
        if (owner == null || entry == null)
            return false;

        if (!TryValidateFaceClusterEntry(entry, out var clusterId, out var expectedPath))
            return false;

        var expectedKey = clusterId.ToString(CultureInfo.InvariantCulture);

        // Enforce strictly one active face-rename modal attempt at a time.
        if (Interlocked.CompareExchange(ref _activeAttempt, 1, 0) != 0)
            return false;

        try
        {
            var start = await InvokeOnUiAsync(() => BeginAttemptOnUi(owner, entry, expectedPath, expectedKey))
                .ConfigureAwait(false);

            if (!start.Started || start.PromptTask == null || start.SnapshotEntry == null)
                return false;

            var rawResult = await start.PromptTask.ConfigureAwait(false);
            if (rawResult == null)
                return false;

            var trimmed = rawResult.Trim();
            if (string.IsNullOrEmpty(trimmed))
                return false;

            // Awaiting AwModalHost.ShowAsync<string> resumes without a UI SynchronizationContext
            // (RunContinuationsAsynchronously). Marshal back to the UI dispatcher before
            // revalidating owner state or mutating the shared FileListViewModel.
            return await InvokeOnUiAsync<bool>(() => CommitRenameOnUiAsync(
                    owner,
                    start.SnapshotPath,
                    start.SnapshotEntry,
                    expectedPath,
                    expectedKey,
                    trimmed))
                .ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _activeAttempt, 0);
        }
    }

    // Inline editor uses the same identity/permission/owner-state commit validation as the prior prompt.
    internal static async Task<bool> CommitInlineAsync(FileListViewModel owner, string snapshotPath,
        FileSystemEntry snapshotEntry, string newName)
    {
        if (!TryValidateFaceClusterEntry(snapshotEntry, out var clusterId, out var expectedPath)) return false;
        var trimmed = newName.Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, snapshotEntry.Name, StringComparison.Ordinal)) return false;
        if (Interlocked.CompareExchange(ref _activeAttempt, 1, 0) != 0) return false;
        try
        {
            return await InvokeOnUiAsync<bool>(() => CommitRenameOnUiAsync(owner, snapshotPath,
                snapshotEntry, expectedPath, clusterId.ToString(CultureInfo.InvariantCulture), trimmed));
        }
        finally { Volatile.Write(ref _activeAttempt, 0); }
    }

    internal static bool TryValidateFaceClusterEntry(
        FileSystemEntry? entry,
        out int clusterId,
        out string expectedPath)
    {
        clusterId = 0;
        expectedPath = string.Empty;

        if (entry == null || !entry.IsVirtual)
            return false;

        if (!string.Equals(entry.VirtualFolderType, "face", StringComparison.Ordinal))
            return false;

        var key = entry.VirtualFolderKey;
        if (string.IsNullOrEmpty(key)
            || !int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out clusterId)
            || !string.Equals(key, clusterId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            clusterId = 0;
            return false;
        }

        expectedPath = $"{VirtualPath.AiFacePrefix}{clusterId}";
        if (!string.Equals(entry.FullPath, expectedPath, StringComparison.Ordinal))
        {
            clusterId = 0;
            expectedPath = string.Empty;
            return false;
        }

        return true;
    }

    private readonly record struct PromptStart(
        bool Started,
        string SnapshotPath,
        FileSystemEntry? SnapshotEntry,
        Task<string?>? PromptTask);

    private static PromptStart BeginAttemptOnUi(
        FileListViewModel owner,
        FileSystemEntry entry,
        string expectedPath,
        string expectedKey)
    {
        if (owner.IsDisposed || owner.IsBrowseOnly)
            return default;

        var snapshotEntry = FindInitialMatchingFaceEntry(owner, entry, expectedPath, expectedKey);
        if (snapshotEntry == null)
            return default;

        if (!FeatureAccess.TryUse(PremiumFeature.AiClassification))
            return default;

        var snapshotPath = owner.CurrentPath ?? string.Empty;
        var initialName = snapshotEntry.Name ?? string.Empty;
        var title = LocalizationText.Get("重命名人物");
        var placeholder = LocalizationText.Get("人物名称");
        var promptTask = PromptFaceNameAsync(initialName, title, placeholder);
        return new PromptStart(true, snapshotPath, snapshotEntry, promptTask);
    }

    private static async Task<bool> CommitRenameOnUiAsync(
        FileListViewModel owner,
        string snapshotPath,
        FileSystemEntry snapshotEntry,
        string expectedPath,
        string expectedKey,
        string trimmedName)
    {
        if (owner.IsDisposed
            || owner.IsBrowseOnly
            || !string.Equals(owner.CurrentPath ?? string.Empty, snapshotPath, StringComparison.Ordinal)
            || !StillContainsOriginalFaceEntry(owner, snapshotEntry, expectedPath, expectedKey))
        {
            ReportFailure(owner, LocalizationText.Get("重命名失败：人物条目已失效"));
            return false;
        }

        if (!FeatureAccess.TryUse(PremiumFeature.AiClassification))
            return false;

        try
        {
            // Delegate exclusively to shared FileListViewModel.RenameEntryAsync (virtual face branch).
            var renamed = await owner.RenameEntryAsync(snapshotEntry, trimmedName);
            if (!renamed)
            {
                ReportFailure(owner, LocalizationText.Get("重命名失败"));
                return false;
            }

            ToastManager.Show(LocalizationText.Get("已重命名为“{0}”", trimmedName), "success", 2800);
            return true;
        }
        catch (Exception ex)
        {
            ReportFailure(owner, LocalizationText.Get("重命名失败: {0}", ex.Message));
            return false;
        }
    }

    private static FileSystemEntry? FindInitialMatchingFaceEntry(
        FileListViewModel owner,
        FileSystemEntry requestedEntry,
        string expectedPath,
        string expectedKey)
    {
        FileSystemEntry? identityMatch = null;
        var entries = owner.Entries;
        for (var i = 0; i < entries.Count; i++)
        {
            var candidate = entries[i];
            if (!IsMatchingFaceIdentity(candidate, expectedPath, expectedKey))
                continue;

            if (ReferenceEquals(candidate, requestedEntry))
                return candidate;

            identityMatch ??= candidate;
        }

        return identityMatch;
    }

    private static bool StillContainsOriginalFaceEntry(
        FileListViewModel owner,
        FileSystemEntry snapshotEntry,
        string expectedPath,
        string expectedKey)
    {
        var entries = owner.Entries;
        for (var i = 0; i < entries.Count; i++)
        {
            var candidate = entries[i];
            if (ReferenceEquals(candidate, snapshotEntry)
                && IsMatchingFaceIdentity(candidate, expectedPath, expectedKey))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMatchingFaceIdentity(
        FileSystemEntry? candidate,
        string expectedPath,
        string expectedKey)
    {
        return candidate != null
            && candidate.IsVirtual
            && string.Equals(candidate.VirtualFolderType, "face", StringComparison.Ordinal)
            && string.Equals(candidate.VirtualFolderKey, expectedKey, StringComparison.Ordinal)
            && string.Equals(candidate.FullPath, expectedPath, StringComparison.Ordinal);
    }

    private static Task<string?> PromptFaceNameAsync(string initialName, string title, string placeholder)
    {
        if (PromptOverrideForTests is { } testOverride)
            return testOverride(initialName, title, placeholder);

        return AwModalHost.ShowAsync<string>(
            title,
            close => new FaceRenamePromptContent(initialName, placeholder, close),
            width: 380,
            scrollBody: false);
    }

    private static void ReportFailure(FileListViewModel owner, string message)
    {
        if (!owner.IsDisposed)
            owner.StatusText = message;
        ToastManager.Show(message, "error", 4000);
    }

    private static async Task<T> InvokeOnUiAsync<T>(Func<T> action)
    {
        if (UiDispatchOverrideForTests is { } custom)
        {
            T result = default!;
            await custom(() =>
            {
                result = action();
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            return result;
        }

        return await Dispatcher.UIThread.InvokeAsync<T>(action);
    }

    private static async Task<T> InvokeOnUiAsync<T>(Func<Task<T>> action)
    {
        if (UiDispatchOverrideForTests is { } custom)
        {
            T result = default!;
            await custom(async () =>
            {
                result = await action().ConfigureAwait(false);
            }).ConfigureAwait(false);
            return result;
        }

        return await Dispatcher.UIThread.InvokeAsync<T>(action);
    }

    private sealed class FaceRenamePromptContent : global::AwAUI.UI.Component
    {
        private readonly string _placeholder;
        private readonly Action<string?> _close;
        private readonly Ref<Element> _inputRef = new();
        private string _draft;
        private string? _validationError;
        private bool _suppressNextEnter;

        public FaceRenamePromptContent(string initialName, string placeholder, Action<string?> close)
        {
            _draft = initialName ?? string.Empty;
            _placeholder = placeholder;
            _close = close;
        }

        private void TrySubmit()
        {
            var trimmed = _draft.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                _validationError = LocalizationText.Get("名称不能为空");
                if (IsMounted) Invalidate();
                return;
            }

            _validationError = null;
            _close(trimmed);
        }

        protected override Node Build()
        {
            var root = new Div
            {
                Style = "display:flex;flex-direction:column;padding:16px;gap:10px;"
            };

            var group = new Div { Class = "settings-group" };
            var row = new Div { Class = "settings-row", Style = "min-height:38px;padding:5px 14px;" };
            row.Children.Add(new global::AwAUI.UI.Input
            {
                Ref = _inputRef,
                Value = _draft,
                Placeholder = _placeholder,
                Style = "flex:1;height:28px;padding:0 4px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:13px;caret-color:var(--input-caret);",
                OnInput = e =>
                {
                    _draft = e?.Value ?? string.Empty;
                    _suppressNextEnter = false;
                    if (_validationError != null)
                    {
                        _validationError = null;
                        if (IsMounted) Invalidate();
                    }
                },
                OnSubmit = _ =>
                {
                    if (_suppressNextEnter)
                    {
                        _suppressNextEnter = false;
                        return;
                    }
                    TrySubmit();
                },
                OnKeyDown = ke =>
                {
                    if (ke == null) return;
                    if (string.Equals(ke.Key, "Enter", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ke.Key, "Return", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ke.Key, "NumpadEnter", StringComparison.OrdinalIgnoreCase))
                    {
                        _suppressNextEnter = true;
                        TrySubmit();
                    }
                    else if (string.Equals(ke.Key, "Escape", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(ke.Key, "Esc", StringComparison.OrdinalIgnoreCase))
                    {
                        _close(null);
                    }
                }
            });
            group.Children.Add(row);
            root.Children.Add(group);

            if (!string.IsNullOrEmpty(_validationError))
            {
                root.Children.Add(new Span(_validationError)
                {
                    Style = "font-size:12px;color:var(--danger);padding:0 2px;line-height:1.4;"
                });
            }

            var footer = new Div
            {
                Style = "display:flex;flex-direction:row;justify-content:flex-end;align-items:center;gap:8px;margin-top:2px;"
            };
            footer.Children.Add(GlobalControls.Button(
                LocalizationText.Get("取消"),
                () => _close(null),
                "secondary",
                compact: true));
            footer.Children.Add(GlobalControls.Button(
                LocalizationText.Get("保存"),
                TrySubmit,
                "primary",
                compact: true));
            root.Children.Add(footer);

            AwModalHost.RegisterComponentContent(this, root, initialFocusRef: _inputRef);
            return root;
        }
    }
}
