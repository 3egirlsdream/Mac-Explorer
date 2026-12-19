using System.ComponentModel;
using MacExplorer.Platforms.MacOS;

namespace MacExplorer.Services.Impl;

internal sealed class FullDiskAccessRequiredException : IOException
{
    public FullDiskAccessRequiredException(Exception? inner = null)
        : base(LocalizationText.Get("operation.empty_trash_fda_message"), inner)
    {
    }
}

internal static class FileOperationErrors
{
    private const string DirectoryAccessDeniedPrefix = "此位置尚未授权或授权已失效";
    private const string HelperAccessDeniedPrefix = "辅助程序";

    internal static bool IsPermissionDenied(Exception exception, bool forceMacOSForTests = false)
    {
        if (exception is FullDiskAccessRequiredException)
            return false;
        if (!forceMacOSForTests && !OperatingSystem.IsMacOS())
            return false;

        // Preserve App Store sandbox bookmark prompts so users see "re-select folder" instead of "admin required".
        if (IsSandboxBookmarkMessage(exception.Message))
            return false;

        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is Win32Exception { NativeErrorCode: 13 or 1 })
                return true;
            if (current is UnauthorizedAccessException && !IsSandboxBookmarkMessage(current.Message))
                return true;
        }
        return false;
    }

    internal static string AdminPermissionMessage => LocalizationText.Get("operation.permission_denied_admin");

    internal static string FormatUserMessage(Exception exception, bool forceMacOSForTests = false)
        => IsPermissionDenied(exception, forceMacOSForTests) ? AdminPermissionMessage : exception.Message;

    internal static IOException CreateAdminPermissionException(Exception cause)
        => new(AdminPermissionMessage, cause);

    internal static IOException CreateAdminPermissionException(int nativeErrorCode)
        => CreateAdminPermissionException(new Win32Exception(nativeErrorCode));

    internal static string? ResolveRevealPath(string? source, string? destination, bool isDirectoryMove = false,
        Func<string, bool>? isWritable = null)
    {
        isWritable ??= path => !OperatingSystem.IsMacOS() || MacSandboxNative.IsWritable(path);

        if (!string.IsNullOrEmpty(destination) && !VirtualPath.IsRemotePath(destination) && !isWritable(destination))
            return destination;

        if (!string.IsNullOrEmpty(source) && !VirtualPath.IsRemotePath(source))
        {
            var sourceParent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(source));
            if (!string.IsNullOrEmpty(sourceParent) && !isWritable(sourceParent))
                return source;
            if (isDirectoryMove && !isWritable(source))
                return source;
        }

        if (!string.IsNullOrEmpty(destination) && !VirtualPath.IsRemotePath(destination))
            return destination;
        if (!string.IsNullOrEmpty(source) && !VirtualPath.IsRemotePath(source))
            return source;
        return null;
    }

    private static bool IsSandboxBookmarkMessage(string? message)
        => !string.IsNullOrEmpty(message)
            && (message.StartsWith(DirectoryAccessDeniedPrefix, StringComparison.Ordinal)
                || message.StartsWith(HelperAccessDeniedPrefix, StringComparison.Ordinal));
}
