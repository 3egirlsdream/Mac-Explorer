using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services.Impl;

namespace MacExplorer.AwAUI.Views;

internal readonly record struct GitDiscardLifecycleToken(
    Guid OwnerId,
    long MountGeneration,
    long ContextGeneration,
    string Root)
{
    public bool Matches(GitDiscardLifecycleToken current)
        => OwnerId != Guid.Empty
           && OwnerId == current.OwnerId
           && MountGeneration == current.MountGeneration
           && ContextGeneration == current.ContextGeneration
           && !string.IsNullOrEmpty(Root)
           && string.Equals(Root, current.Root, StringComparison.Ordinal);
}

internal sealed record GitDiscardPrompt(
    string Root,
    IReadOnlyList<string> Paths,
    string Title,
    string Message,
    string ConfirmLabel,
    string CancelLabel,
    bool IsDanger,
    bool IsBatch);

internal sealed record GitDiscardRevalidationResult(
    bool CanProceed,
    string Root,
    string[] Paths);

/// <summary>
/// Centralizes Git discard eligibility filtering, danger confirmation copy (matching
/// Views/GitWorkspaceView.axaml.cs &amp; Languages/*.json), owner-scoped modal confirmation,
/// and post-confirmation TOCTOU revalidation.
/// </summary>
internal static class GitDiscardConfirmation
{
    internal const int MaxPreviewPaths = 8;

    public static bool IsDiscardableState(GitPathState? state)
        => state != null && !state.IsUntracked && !state.IsConflicted && state.HasUnstaged;

    public static bool IsDiscardableEntry(GitChangeEntry? entry)
        => entry is { CanDiscard: true } && IsDiscardableState(entry.State);

    public static string[] FilterDiscardablePaths(GitRepositorySummary? repo, IReadOnlyList<string>? relPaths)
    {
        if (repo == null || repo.IsUnavailable || relPaths == null || relPaths.Count == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(relPaths.Count);
        for (var i = 0; i < relPaths.Count; i++)
        {
            var path = relPaths[i];
            if (string.IsNullOrWhiteSpace(path) || !seen.Add(path))
                continue;

            var state = FindPathState(repo, path);
            if (IsDiscardableState(state))
                result.Add(state!.Path);
        }

        return result.ToArray();
    }

    public static GitDiscardPrompt? CreatePrompt(GitRepositorySummary? repo, IReadOnlyList<string>? relPaths)
    {
        var paths = FilterDiscardablePaths(repo, relPaths);
        if (repo == null || paths.Length == 0)
            return null;

        var isBatch = paths.Length > 1;
        var title = isBatch
            ? LocalizationText.Get("git.discard-title")
            : LocalizationText.Get("gitw.discard-title");
        var message = isBatch
            ? LocalizationText.Get("git.discard-confirm", paths.Length, FormatPathPreview(paths))
            : LocalizationText.Get("gitw.discard-confirm", paths[0]);
        var confirmLabel = LocalizationText.Get("git.discard-accept");
        var cancelLabel = LocalizationText.Get("gitw.cancel");

        return new GitDiscardPrompt(
            Root: repo.Root,
            Paths: paths,
            Title: title,
            Message: message,
            ConfirmLabel: confirmLabel,
            CancelLabel: cancelLabel,
            IsDanger: true,
            IsBatch: isBatch);
    }

    public static GitDiscardRevalidationResult RevalidateAfterConfirm(
        string originalRoot,
        string? currentSelectedRoot,
        GitRepositorySummary? latestRepo,
        IReadOnlyList<string> confirmedPaths,
        bool isOwnerActive = true)
    {
        if (!isOwnerActive
            || string.IsNullOrEmpty(originalRoot)
            || !string.Equals(currentSelectedRoot, originalRoot, StringComparison.Ordinal)
            || latestRepo == null
            || !string.Equals(latestRepo.Root, originalRoot, StringComparison.Ordinal)
            || latestRepo.IsUnavailable
            || confirmedPaths == null
            || confirmedPaths.Count == 0)
        {
            return new GitDiscardRevalidationResult(false, originalRoot, []);
        }

        var safePaths = FilterDiscardablePaths(latestRepo, confirmedPaths);
        return new GitDiscardRevalidationResult(safePaths.Length > 0, originalRoot, safePaths);
    }

    public static Task<bool> ConfirmAsync(
        GitDiscardPrompt prompt,
        Func<bool>? canConfirm = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (cancellationToken.IsCancellationRequested || (canConfirm != null && !canConfirm()))
            return Task.FromResult(false);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = new object();
        long modalId = 0;
        var completed = false;
        CancellationTokenRegistration registration = default;

        void Finish(bool requestedResult, bool closeModal)
        {
            long idToClose = 0;
            bool accepted;
            CancellationTokenRegistration regToDispose;
            lock (sync)
            {
                if (completed)
                    return;

                accepted = requestedResult
                    && !cancellationToken.IsCancellationRequested
                    && (canConfirm == null || canConfirm());

                completed = true;
                if (closeModal)
                    idToClose = modalId;
                regToDispose = registration;
                registration = default;
            }

            regToDispose.Dispose();
            if (idToClose != 0)
                AwModalHost.Close(idToClose);
            tcs.TrySetResult(accepted);
        }

        var shownId = AwModalHost.Show(
            prompt.Title,
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:12px;" };
                root.Children.Add(new Span(prompt.Message)
                {
                    Style = "font-size:13px;color:var(--text-secondary);line-height:1.5;white-space:pre-wrap;"
                });

                var footer = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;margin-top:4px;" };
                if (!string.IsNullOrEmpty(prompt.CancelLabel))
                {
                    footer.Children.Add(GlobalControls.Button(
                        prompt.CancelLabel,
                        () => Finish(false, closeModal: true),
                        "secondary",
                        compact: true));
                }

                var confirmBtn = GlobalControls.Button(
                    prompt.ConfirmLabel,
                    () => Finish(true, closeModal: true),
                    prompt.IsDanger ? "secondary" : "primary",
                    compact: true);
                if (prompt.IsDanger)
                    confirmBtn.Style = "background:var(--danger);color:var(--btn-danger-fg);box-shadow:none;";
                confirmBtn.Attributes["data-autofocus"] = "true";
                confirmBtn.Attributes["data-default"] = "true";
                footer.Children.Add(confirmBtn);
                root.Children.Add(footer);
                return root;
            },
            width: 400,
            onDismiss: () => Finish(false, closeModal: false),
            onEnterConfirm: () => Finish(true, closeModal: true));

        bool closeImmediately;
        lock (sync)
        {
            modalId = shownId;
            closeImmediately = completed;
        }

        if (closeImmediately)
        {
            AwModalHost.Close(shownId);
            return tcs.Task;
        }

        if (cancellationToken.CanBeCanceled)
        {
            var reg = cancellationToken.Register(() => Finish(false, closeModal: true));
            bool disposeImmediately;
            lock (sync)
            {
                if (completed)
                {
                    disposeImmediately = true;
                }
                else
                {
                    registration = reg;
                    disposeImmediately = false;
                }
            }
            if (disposeImmediately)
                reg.Dispose();
        }

        if (cancellationToken.IsCancellationRequested || (canConfirm != null && !canConfirm()))
        {
            Finish(false, closeModal: true);
        }

        return tcs.Task;
    }

    internal static string FormatPathPreview(IReadOnlyList<string> paths)
    {
        if (paths.Count <= MaxPreviewPaths)
            return string.Join('\n', paths);

        var head = paths.Take(MaxPreviewPaths);
        return $"{string.Join('\n', head)}\n… (+{paths.Count - MaxPreviewPaths})";
    }

    private static GitPathState? FindPathState(GitRepositorySummary repo, string path)
    {
        var changes = repo.Changes;
        for (var i = 0; i < changes.Count; i++)
        {
            if (string.Equals(changes[i].Path, path, StringComparison.Ordinal))
                return changes[i];
        }
        return null;
    }
}
