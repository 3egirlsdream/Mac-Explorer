using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Services;

public enum PermissionPromptOutcome
{
    GrantedAndRetried,
    NeedsSystemSettings,
    Cancelled,
    AlreadyPending,
    Failed
}

internal sealed record PermissionDialogRequest(
    string Path,
    string FriendlyName,
    string Message,
    string? Reason);

/// <summary>
/// Coordinates macOS folder access detection, friendly error formatting, interactive
/// folder re-selection, System Settings navigation, and retry deduplication across AwAUI.
/// </summary>
public static class DirectoryPermissionCoordinator
{
    private const string FilesAndFoldersSettingsUrl =
        "x-apple.systempreferences:com.apple.preference.security?Privacy_FilesAndFolders";

    private const string FullDiskAccessSettingsUrl =
        "x-apple.systempreferences:com.apple.preference.security?Privacy_AllFiles";

    private static readonly string[] AccessDeniedMarkers =
    [
        "UnauthorizedAccess_IODenied_Path",
        "UnauthorizedAccess_IODenied_NoPathName",
        "UnauthorizedAccess",
        "Access to the path",
        "Operation not permitted",
        "Permission denied",
        "此位置尚未授权",
        "没有访问权限",
        "需要授予",
        "无权读取此文件夹",
        "無權讀取此資料夾",
        "permission to read this folder",
        "autorisation de lire ce dossier",
        "系统未授予访问权限"
    ];

    private static readonly string[] RetrySuffixes =
    [
        "，请重试。",
        "，请重试",
        ", please retry.",
        ", please retry"
    ];

    private static readonly object Gate = new();
    private static readonly HashSet<string> PendingPaths = new(StringComparer.Ordinal);
    private static readonly AsyncLocal<TestHooks?> TestHooksLocal = new();

    private sealed class TestHooks
    {
        public Func<string, string?, Task<IReadOnlyList<string>>>? FolderPicker { get; init; }
        public Func<string, bool>? ReadProbe { get; init; }
        public Func<string, Task<bool>>? OpenSettingsUrl { get; init; }
        public Func<PermissionDialogRequest, Task<PermissionPromptOutcome>>? SettingsPrompt { get; init; }
    }

    private sealed class RestoreScope(Action restore) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                restore();
        }
    }

    private enum ModalAction
    {
        Dismissed,
        Repick,
        RetrySuccess
    }

    internal static IDisposable OverrideForTests(
        Func<string, string?, Task<IReadOnlyList<string>>>? folderPicker = null,
        Func<string, bool>? readProbe = null,
        Func<string, Task<bool>>? openSettingsUrl = null,
        Func<PermissionDialogRequest, Task<PermissionPromptOutcome>>? settingsPrompt = null)
    {
        var previous = TestHooksLocal.Value;
        TestHooksLocal.Value = new TestHooks
        {
            FolderPicker = folderPicker,
            ReadProbe = readProbe,
            OpenSettingsUrl = openSettingsUrl,
            SettingsPrompt = settingsPrompt
        };
        return new RestoreScope(() => TestHooksLocal.Value = previous);
    }

    public static bool IsAccessDenied(Exception? exception, string? message = null)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is UnauthorizedAccessException)
                return true;
            if (current is Win32Exception { NativeErrorCode: 1 or 13 })
                return true;
            if (ContainsAccessDeniedMarker(current.Message))
                return true;
        }

        return ContainsAccessDeniedMarker(message);
    }

    public static string? ExtractDeniedPath(Exception? exception, string? message)
    {
        var fromMessage = TryExtractPathFromMessage(message);
        if (!string.IsNullOrEmpty(fromMessage))
            return fromMessage;

        for (var current = exception; current != null; current = current.InnerException)
        {
            var fromException = TryExtractPathFromMessage(current.Message);
            if (!string.IsNullOrEmpty(fromException))
                return fromException;
        }

        return null;
    }

    public static string GetFriendlyFolderName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "此文件夹";

        var trimmed = TrimTrailingSeparators(path.Trim());
        if (string.IsNullOrEmpty(trimmed) || trimmed == Path.DirectorySeparatorChar.ToString())
            return "此文件夹";

        var known = TryMatchKnownUserFolder(trimmed);
        if (known != null)
            return known;

        var volumeName = TryMatchVolumeName(trimmed);
        if (volumeName != null)
            return volumeName;

        var leaf = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(leaf) ? "此文件夹" : leaf;
    }

    public static string FormatAccessError(Exception? exception, string? path, string? rawMessage = null)
    {
        var resolvedPath = !string.IsNullOrWhiteSpace(path)
            ? path.Trim()
            : ExtractDeniedPath(exception, rawMessage);

        if (string.IsNullOrWhiteSpace(resolvedPath))
            return "无法访问此文件夹：系统未授予访问权限。";

        var name = GetFriendlyFolderName(resolvedPath);
        if (IsProtectedOrVolumePath(resolvedPath))
            return $"无法访问“{name}”文件夹：系统未授予访问权限，请先授权后再重试。";

        return $"无法访问“{name}”：系统未授予访问权限。";
    }

    public static string SanitizeStatusText(string? statusText, string? currentPath = null)
    {
        if (string.IsNullOrEmpty(statusText))
            return string.Empty;

        if (ContainsRawUnauthorizedKey(statusText))
        {
            var extracted = ExtractDeniedPath(null, statusText);
            return FormatAccessError(null, extracted ?? currentPath, statusText);
        }

        return statusText;
    }

    public static Task<bool> OpenFilesAndFoldersSettingsAsync()
        => OpenSettingsUrlAsync(FilesAndFoldersSettingsUrl);

    public static Task<bool> OpenFullDiskAccessSettingsAsync()
        => OpenSettingsUrlAsync(FullDiskAccessSettingsUrl);

    public static bool CanReadDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            using var enumerator = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            _ = enumerator.MoveNext();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or Win32Exception { NativeErrorCode: 1 or 13 } or IOException)
        {
            return false;
        }
    }

    public static bool IsCoveredByPickedFolder(string targetPath, string pickedPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || string.IsNullOrWhiteSpace(pickedPath))
            return false;

        var normalizedTarget = NormalizeForComparison(targetPath);
        var normalizedPicked = NormalizeForComparison(pickedPath);
        if (string.IsNullOrEmpty(normalizedTarget) || string.IsNullOrEmpty(normalizedPicked))
            return false;

        return DirectoryAccess.IsWithin(normalizedTarget, normalizedPicked);
    }

    public static async Task<PermissionPromptOutcome> RequestAccessAndRetryAsync(
        string path,
        Func<Task> retryAction,
        string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(retryAction);

        if (string.IsNullOrWhiteSpace(path))
            return PermissionPromptOutcome.Failed;

        var normalizedKey = NormalizePathKey(path);
        lock (Gate)
        {
            if (!PendingPaths.Add(normalizedKey))
                return PermissionPromptOutcome.AlreadyPending;
        }

        try
        {
            var hooks = TestHooksLocal.Value;
            var readProbe = hooks?.ReadProbe ?? CanReadDirectory;
            var friendlyName = GetFriendlyFolderName(path);

            while (true)
            {
                IReadOnlyList<string> picked;
                try
                {
                    picked = hooks?.FolderPicker != null
                        ? await hooks.FolderPicker(path, reason).ConfigureAwait(false)
                        : await PickFolderViaSystemAsync(path, friendlyName).ConfigureAwait(false);
                }
                catch
                {
                    picked = [];
                }

                var covered = picked.Any(folder => IsCoveredByPickedFolder(path, folder));
                if (covered && readProbe(path))
                    return await RunRetryAsync(path, retryAction).ConfigureAwait(false);

                var dialogMessage = FormatAccessError(null, path);
                var request = new PermissionDialogRequest(path, friendlyName, dialogMessage, reason);

                if (hooks?.SettingsPrompt != null)
                    return await hooks.SettingsPrompt(request).ConfigureAwait(false);

                var (modalAction, openedSettings) = await ShowSettingsPromptModalAsync(request, readProbe)
                    .ConfigureAwait(false);

                if (modalAction == ModalAction.Repick)
                    continue;

                if (modalAction == ModalAction.RetrySuccess)
                    return await RunRetryAsync(path, retryAction).ConfigureAwait(false);

                return openedSettings || covered
                    ? PermissionPromptOutcome.NeedsSystemSettings
                    : PermissionPromptOutcome.Cancelled;
            }
        }
        finally
        {
            lock (Gate)
                PendingPaths.Remove(normalizedKey);
        }
    }

    public static Node CreateInlinePermissionBanner(
        string path,
        string? message,
        Action onRetry,
        Action? onPickFolder = null)
    {
        ArgumentNullException.ThrowIfNull(onRetry);

        var friendlyName = GetFriendlyFolderName(path);
        var displayMessage = string.IsNullOrWhiteSpace(message) || ContainsRawUnauthorizedKey(message)
            ? FormatAccessError(null, path, message)
            : SanitizeStatusText(message, path);

        var warningColor = ThemeStylesheet.IsDark ? "#EBC16A" : "#946200";
        var headerRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:flex-start;gap:10px;padding:12px 14px;"
        };
        headerRow.Children.Add(FluentIcon.Create(AppIcons.Warning, 18, warningColor));

        var copy = new Div
        {
            Style = "display:flex;flex-direction:column;gap:3px;flex:1;min-width:0;"
        };
        copy.Children.Add(new Span($"需要“{friendlyName}”访问权限")
        {
            Style = "font-size:13px;font-weight:600;color:var(--text-primary);line-height:1.35;"
        });
        copy.Children.Add(new Span(displayMessage)
        {
            Style = "font-size:12px;color:var(--text-muted);line-height:1.45;white-space:normal;"
        });
        headerRow.Children.Add(copy);

        var actionsRow = new Div
        {
            Style = "display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;justify-content:flex-end;gap:8px;padding:8px 14px 12px 14px;border-top:1px solid var(--dialog-divider);"
        };
        actionsRow.Children.Add(GlobalControls.Button(
            "重试",
            onRetry,
            variant: "ghost",
            compact: true,
            iconPath: AppIcons.Refresh,
            iconSize: 13));
        actionsRow.Children.Add(GlobalControls.Button(
            "打开设置",
            () => _ = OpenFilesAndFoldersSettingsAsync(),
            variant: "secondary",
            compact: true,
            iconPath: AppIcons.Settings,
            iconSize: 13));
        actionsRow.Children.Add(GlobalControls.Button(
            "重新选择文件夹",
            onPickFolder ?? (() => _ = RequestAccessAndRetryAsync(path, () =>
            {
                onRetry();
                return Task.CompletedTask;
            })),
            variant: "primary",
            compact: true,
            iconPath: AppIcons.Folder,
            iconSize: 13));

        return new Div
        {
            Style = "padding:16px;max-width:520px;width:100%;align-self:center;box-sizing:border-box;",
            Children =
            {
                GlobalControls.SettingsGroup(headerRow, actionsRow)
            }
        };
    }

    private static async Task<PermissionPromptOutcome> RunRetryAsync(string path, Func<Task> retryAction)
    {
        try
        {
            await retryAction().ConfigureAwait(false);
            return PermissionPromptOutcome.GrantedAndRetried;
        }
        catch (Exception ex)
        {
            var toastMessage = IsAccessDenied(ex)
                ? FormatAccessError(ex, ExtractDeniedPath(ex, ex.Message) ?? path)
                : SanitizeStatusText(ex.Message, path);
            ToastManager.Show(toastMessage, "error");
            return PermissionPromptOutcome.Failed;
        }
    }

    private static async Task<IReadOnlyList<string>> PickFolderViaSystemAsync(string path, string friendlyName)
    {
        async Task<IReadOnlyList<string>> PickCoreAsync()
        {
            var sp = AwHostBridge.StorageProvider;
            if (sp == null)
                return [];

            var adapter = new AwStorageProviderAdapter(sp);
            IStorageFolder? start = null;
            if (Path.IsPathFullyQualified(path) && Directory.Exists(path))
                start = await adapter.TryGetFolderFromPathAsync(new Uri(path));

            var folders = await adapter.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = $"选择并授权“{friendlyName}”文件夹",
                AllowMultiple = false,
                SuggestedStartLocation = start
            });
            return folders
                .Select(f => f.TryGetLocalPath())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Cast<string>()
                .ToArray();
        }

        if (Dispatcher.UIThread.CheckAccess())
            return await PickCoreAsync().ConfigureAwait(false);

        return await Dispatcher.UIThread.InvokeAsync(PickCoreAsync).ConfigureAwait(false);
    }

    private static Task<(ModalAction Action, bool OpenedSettings)> ShowSettingsPromptModalAsync(
        PermissionDialogRequest request,
        Func<string, bool> readProbe)
    {
        var tcs = new TaskCompletionSource<(ModalAction, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var openedSettings = false;
        long modalId = 0;

        void Finish(ModalAction action)
        {
            if (tcs.TrySetResult((action, openedSettings)))
                AwModalHost.Close(modalId);
        }

        modalId = AwModalHost.Show(
            "需要文件夹访问权限",
            _ => new PermissionDialogContent(
                request,
                onOpenFilesAndFolders: () =>
                {
                    openedSettings = true;
                    GC.KeepAlive(OpenFilesAndFoldersSettingsAsync());
                },
                onOpenFullDiskAccess: () =>
                {
                    openedSettings = true;
                    GC.KeepAlive(OpenFullDiskAccessSettingsAsync());
                },
                onRepick: () => Finish(ModalAction.Repick),
                onRetry: () =>
                {
                    if (readProbe(request.Path))
                    {
                        Finish(ModalAction.RetrySuccess);
                        return true;
                    }

                    ToastManager.Show(FormatAccessError(null, request.Path), "warning");
                    return false;
                }),
            width: 460,
            onDismiss: () => tcs.TrySetResult((ModalAction.Dismissed, openedSettings)));

        return tcs.Task;
    }

    private sealed class PermissionDialogContent : global::AwAUI.UI.Component
    {
        private readonly PermissionDialogRequest _request;
        private readonly Action _onOpenFilesAndFolders;
        private readonly Action _onOpenFullDiskAccess;
        private readonly Action _onRepick;
        private readonly Func<bool> _onRetry;
        private string? _retryHint;

        public PermissionDialogContent(
            PermissionDialogRequest request,
            Action onOpenFilesAndFolders,
            Action onOpenFullDiskAccess,
            Action onRepick,
            Func<bool> onRetry)
        {
            _request = request;
            _onOpenFilesAndFolders = onOpenFilesAndFolders;
            _onOpenFullDiskAccess = onOpenFullDiskAccess;
            _onRepick = onRepick;
            _onRetry = onRetry;
        }

        protected override Node Build()
        {
            var root = new Div
            {
                Style = "display:flex;flex-direction:column;padding:16px;gap:12px;"
            };

            var iconColor = ThemeStylesheet.IsDark ? "#EBC16A" : "#946200";
            var infoRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:flex-start;gap:10px;padding:12px 14px;"
            };
            infoRow.Children.Add(FluentIcon.Create(AppIcons.ShieldCheckmark, 18, iconColor));

            var textCol = new Div
            {
                Style = "display:flex;flex-direction:column;gap:4px;flex:1;min-width:0;"
            };
            textCol.Children.Add(new Span($"无法访问“{_request.FriendlyName}”")
            {
                Style = "font-size:13px;font-weight:600;color:var(--text-primary);line-height:1.35;"
            });
            textCol.Children.Add(new Span("macOS 可能记住了先前的拒绝操作，系统不会再次弹窗询问。请在系统设置中启用权限，或重新选择该文件夹后再重试。")
            {
                Style = "font-size:12px;color:var(--text-secondary);line-height:1.45;white-space:normal;"
            });
            if (!string.IsNullOrWhiteSpace(_request.Reason))
            {
                textCol.Children.Add(new Span(_request.Reason)
                {
                    Style = "font-size:11.5px;color:var(--text-muted);line-height:1.4;white-space:normal;"
                });
            }
            infoRow.Children.Add(textCol);

            var groupRows = new List<Node> { infoRow };
            if (!string.IsNullOrEmpty(_retryHint))
            {
                groupRows.Add(new Div
                {
                    Style = "padding:8px 14px;border-top:1px solid var(--dialog-divider);font-size:11.5px;color:var(--warning);line-height:1.4;",
                    Children = { new Span(_retryHint) }
                });
            }

            root.Children.Add(GlobalControls.SettingsGroup([.. groupRows]));

            var settingsRow = new Div
            {
                Style = "display:flex;flex-direction:row;flex-wrap:wrap;justify-content:flex-end;gap:8px;"
            };
            settingsRow.Children.Add(GlobalControls.Button(
                "打开完全磁盘访问权限",
                _onOpenFullDiskAccess,
                variant: "secondary",
                compact: true));
            settingsRow.Children.Add(GlobalControls.Button(
                "打开文件和文件夹设置",
                _onOpenFilesAndFolders,
                variant: "primary",
                compact: true));
            root.Children.Add(settingsRow);

            var secondaryRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;padding-top:4px;border-top:1px solid var(--dialog-divider);"
            };
            secondaryRow.Children.Add(GlobalControls.Button(
                "重新选择文件夹",
                _onRepick,
                variant: "secondary",
                compact: true));
            secondaryRow.Children.Add(GlobalControls.Button(
                "重试",
                () =>
                {
                    if (!_onRetry())
                    {
                        _retryHint = $"仍然无法读取“{_request.FriendlyName}”，请在系统设置中允许访问后再重试。";
                        Invalidate();
                    }
                },
                variant: "ghost",
                compact: true));
            root.Children.Add(secondaryRow);

            return root;
        }
    }

    private static async Task<bool> OpenSettingsUrlAsync(string url)
    {
        if (TestHooksLocal.Value?.OpenSettingsUrl is { } opener)
            return await opener(url).ConfigureAwait(false);

        if (!OperatingSystem.IsMacOS())
            return false;

        try
        {
            var startInfo = new ProcessStartInfo("/usr/bin/open")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add(url);

            using var process = Process.Start(startInfo);
            if (process == null)
                return false;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool ContainsAccessDeniedMarker(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var marker in AccessDeniedMarkers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool ContainsRawUnauthorizedKey(string? text)
        => !string.IsNullOrEmpty(text)
            && (text.Contains("UnauthorizedAccess_IODenied", StringComparison.OrdinalIgnoreCase)
                || text.Contains("UnauthorizedAccess", StringComparison.OrdinalIgnoreCase));

    private static string? TryExtractPathFromMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return null;

        const string keyMarker = "UnauthorizedAccess_IODenied_Path";
        var keyIndex = message.IndexOf(keyMarker, StringComparison.OrdinalIgnoreCase);
        if (keyIndex >= 0)
        {
            var commaIndex = message.IndexOf(',', keyIndex + keyMarker.Length);
            if (commaIndex >= 0 && commaIndex + 1 < message.Length)
            {
                var candidate = message[(commaIndex + 1)..].Trim();
                foreach (var suffix in RetrySuffixes)
                {
                    if (candidate.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        candidate = candidate[..^suffix.Length].Trim();
                }

                candidate = candidate.TrimEnd('。', '，', '；', '）', ')').Trim();
                candidate = candidate.Trim('\'', '"');
                return string.IsNullOrWhiteSpace(candidate) ? null : candidate;
            }
        }

        const string dotNetMarker = "Access to the path '";
        var dnIndex = message.IndexOf(dotNetMarker, StringComparison.OrdinalIgnoreCase);
        if (dnIndex >= 0)
        {
            var start = dnIndex + dotNetMarker.Length;
            var end = message.IndexOf('\'', start);
            if (end > start)
            {
                var candidate = message[start..end].Trim();
                return string.IsNullOrWhiteSpace(candidate) ? null : candidate;
            }
        }

        return null;
    }

    private static string? TryMatchKnownUserFolder(string normalizedPath)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            return null;

        var normalizedHome = TrimTrailingSeparators(home);
        var comparison = PlatformPath.Comparison;

        if (string.Equals(normalizedPath, Path.Combine(normalizedHome, "Downloads"), comparison)) return "下载";
        if (string.Equals(normalizedPath, Path.Combine(normalizedHome, "Desktop"), comparison)) return "桌面";
        if (string.Equals(normalizedPath, Path.Combine(normalizedHome, "Documents"), comparison)) return "文稿";
        if (string.Equals(normalizedPath, Path.Combine(normalizedHome, "Pictures"), comparison)) return "图片";
        if (string.Equals(normalizedPath, Path.Combine(normalizedHome, "Music"), comparison)) return "音乐";
        if (string.Equals(normalizedPath, Path.Combine(normalizedHome, "Movies"), comparison)) return "影片";
        return null;
    }

    private static string? TryMatchVolumeName(string normalizedPath)
    {
        const string volumesPrefix = "/Volumes/";
        if (!normalizedPath.StartsWith(volumesPrefix, PlatformPath.Comparison))
            return null;

        var remainder = normalizedPath[volumesPrefix.Length..];
        if (string.IsNullOrWhiteSpace(remainder))
            return null;

        var sepIndex = remainder.IndexOfAny(['/', '\\']);
        var name = sepIndex >= 0 ? remainder[..sepIndex] : remainder;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static bool IsProtectedOrVolumePath(string path)
    {
        var trimmed = TrimTrailingSeparators(path.Trim());
        if (string.IsNullOrEmpty(trimmed))
            return false;

        if (trimmed.StartsWith("smb://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("sftp://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("afp://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("nfs://", StringComparison.OrdinalIgnoreCase))
            return true;

        if (trimmed.StartsWith("/Volumes/", PlatformPath.Comparison)
            || string.Equals(trimmed, "/Volumes", PlatformPath.Comparison))
            return true;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var normalizedHome = TrimTrailingSeparators(home);
            string[] folders = ["Downloads", "Desktop", "Documents", "Pictures", "Music", "Movies"];
            foreach (var folder in folders)
            {
                if (DirectoryAccess.IsWithin(trimmed, Path.Combine(normalizedHome, folder)))
                    return true;
            }
        }

        return false;
    }

    private static string NormalizeForComparison(string path)
    {
        try
        {
            return TrimTrailingSeparators(Path.GetFullPath(path.Trim()));
        }
        catch
        {
            return TrimTrailingSeparators(path.Trim());
        }
    }

    private static string NormalizePathKey(string path)
    {
        var normalized = NormalizeForComparison(path);
        return PlatformPath.Comparison == StringComparison.OrdinalIgnoreCase
            ? normalized.ToUpperInvariant()
            : normalized;
    }

    private static string TrimTrailingSeparators(string path)
    {
        if (string.IsNullOrEmpty(path))
            return string.Empty;
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && string.Equals(path, root, PlatformPath.Comparison))
            return path;
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
