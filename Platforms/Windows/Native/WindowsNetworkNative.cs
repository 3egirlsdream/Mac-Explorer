using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Models;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Win32 WNet (mpr.dll) wrapper for mounting/unmounting SMB and WebDAV shares on Windows
/// without spawning external net.exe consoles.
/// </summary>
internal static class WindowsNetworkNative
{
    private const uint RESOURCETYPE_DISK = 0x00000001;
    private const uint NO_ERROR = 0;
    private const uint ERROR_SESSION_CREDENTIAL_CONFLICT = 1219;

    public static IReadOnlyList<VolumeInfo> GetMountedNetworkVolumes()
    {
        var result = new List<VolumeInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Network)
                    continue;
                var root = drive.RootDirectory.FullName;
                var localName = root.TrimEnd('\\');
                var remote = GetRemoteName(localName);
                result.Add(new VolumeInfo
                {
                    Path = root,
                    DisplayName = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? localName : drive.VolumeLabel,
                    SourceUrl = remote ?? string.Empty,
                    IsNetwork = true,
                    IsRemovable = true
                });
            }
            catch { }
        }
        return result;
    }

    public static Task<string[]> MountAsync(string uriText, string user, string password, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var remoteName = ConvertUriToWindowsRemoteName(uriText);
            if (string.IsNullOrEmpty(remoteName))
                throw new IOException($"无法识别的 Windows 网络路径：{uriText}");

            var netResource = new NETRESOURCEW
            {
                dwType = RESOURCETYPE_DISK,
                lpRemoteName = remoteName
            };

            var effectiveUser = string.IsNullOrWhiteSpace(user) ? null : user;
            var effectivePass = string.IsNullOrEmpty(password) ? null : password;

            var code = WNetAddConnection2W(ref netResource, effectivePass, effectiveUser, 0);
            if (code == ERROR_SESSION_CREDENTIAL_CONFLICT)
            {
                // Existing connection with different credentials; reuse if accessible.
                if (Directory.Exists(remoteName))
                    return new[] { remoteName };
            }
            if (code != NO_ERROR)
                throw new IOException($"连接网络共享失败：{new Win32Exception((int)code).Message} (Win32={code})");

            return new[] { remoteName };
        }, ct);
    }

    public static bool Unmount(string mountPath)
    {
        if (string.IsNullOrWhiteSpace(mountPath))
            return false;

        var target = mountPath.TrimEnd('\\');
        var code = WNetCancelConnection2W(target, 0, fForce: false);
        return code == NO_ERROR;
    }

    internal static string? ConvertUriToWindowsRemoteName(string uriText)
    {
        if (string.IsNullOrWhiteSpace(uriText))
            return null;

        if (uriText.StartsWith(@"\\", StringComparison.Ordinal))
            return uriText.TrimEnd('\\');

        if (!Uri.TryCreate(uriText, UriKind.Absolute, out var uri))
            return null;

        if (uri.Scheme.Equals("smb", StringComparison.OrdinalIgnoreCase))
        {
            var path = Uri.UnescapeDataString(uri.AbsolutePath).Trim('/').Replace('/', '\\');
            return string.IsNullOrEmpty(path) ? $@"\\{uri.Host}" : $@"\\{uri.Host}\{path}";
        }

        if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsoluteUri.TrimEnd('/');
        }

        return null;
    }

    private static string? GetRemoteName(string localDrive)
    {
        uint length = 512;
        var buffer = new char[length];
        var code = WNetGetConnectionW(localDrive, buffer, ref length);
        if (code != NO_ERROR)
            return null;
        var nul = Array.IndexOf(buffer, '\0');
        return nul < 0 ? new string(buffer) : new string(buffer, 0, nul);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCEW
    {
        public uint dwScope;
        public uint dwType;
        public uint dwDisplayType;
        public uint dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern uint WNetAddConnection2W(
        ref NETRESOURCEW lpNetResource,
        string? lpPassword,
        string? lpUserName,
        uint dwFlags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern uint WNetCancelConnection2W(
        string lpName,
        uint dwFlags,
        [MarshalAs(UnmanagedType.Bool)] bool fForce);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern uint WNetGetConnectionW(
        string lpLocalName,
        [Out] char[] lpRemoteName,
        ref uint lpnLength);
}
