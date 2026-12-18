using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using Microsoft.Win32.SafeHandles;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Win32 disk & volume management: enumerates mounted drives via DriveInfo + GetVolumeInformationW +
/// GetDiskFreeSpaceExW + GetVolumeNameForVolumeMountPointW, and supports safe removable media ejection.
/// </summary>
internal static class WindowsDiskNative
{
    private const uint FILE_READ_ONLY_VOLUME = 0x00080000;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;

    private const uint FSCTL_LOCK_VOLUME = 0x00090018;
    private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
    private const uint IOCTL_STORAGE_EJECT_MEDIA = 0x002D4808;

    public static IReadOnlyList<DiskInfo> GetMountedDisks()
    {
        var disks = new List<DiskInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;

                var root = drive.RootDirectory.FullName;
                var label = PlatformPath.FormatWindowsDriveName(root, drive.VolumeLabel);

                var format = drive.DriveFormat;
                var isReadOnly = false;
                uint serial = 0;

                var volNameBuf = new char[261];
                var fsNameBuf = new char[261];
                if (GetVolumeInformationW(root, volNameBuf, (uint)volNameBuf.Length, out serial, out _, out var flags, fsNameBuf, (uint)fsNameBuf.Length))
                {
                    isReadOnly = (flags & FILE_READ_ONLY_VOLUME) != 0;
                    var fsText = ReadNullTerminated(fsNameBuf);
                    if (!string.IsNullOrWhiteSpace(fsText))
                        format = fsText;
                }

                long totalBytes = drive.TotalSize;
                long freeBytes = drive.TotalFreeSpace;
                long availableBytes = drive.AvailableFreeSpace;
                if (GetDiskFreeSpaceExW(root, out var avail, out var total, out var free))
                {
                    totalBytes = (long)total;
                    freeBytes = (long)free;
                    availableBytes = (long)avail;
                }

                var guidBuf = new char[64];
                string? volumeUuid = GetVolumeNameForVolumeMountPointW(root, guidBuf, (uint)guidBuf.Length)
                    ? ReadNullTerminated(guidBuf)
                    : (serial != 0 ? serial.ToString("X8") : null);

                var (connection, isExternal, canEject) = drive.DriveType switch
                {
                    DriveType.Fixed => ("内置存储", false, false),
                    DriveType.Removable => ("USB / 移动存储", true, true),
                    DriveType.Network => ("网络驱动器", true, true),
                    DriveType.CDRom => ("光驱", true, true),
                    DriveType.Ram => ("内存盘", false, false),
                    _ => ("本地存储", false, false)
                };

                disks.Add(new DiskInfo
                {
                    Identity = volumeUuid ?? root,
                    Path = root,
                    Name = label,
                    Format = format,
                    Connection = connection,
                    DeviceIdentifier = root.TrimEnd('\\'),
                    VolumeUuid = volumeUuid,
                    DeviceName = drive.VolumeLabel,
                    TotalBytes = totalBytes,
                    FreeBytes = freeBytes,
                    AvailableBytes = availableBytes,
                    IsReadOnly = isReadOnly,
                    IsExternal = isExternal,
                    IsDiskImage = false,
                    CanEject = canEject
                });
            }
            catch
            {
                // Skip drives that disconnect or deny access during enumeration.
            }
        }

        return disks;
    }

    public static bool TryEjectDrive(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || rootPath.Length < 2 || rootPath[1] != ':')
            return false;

        var devicePath = $@"\\.\{char.ToUpperInvariant(rootPath[0])}:";
        using var handle = CreateFileW(
            devicePath,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return false;

        uint returned = 0;
        DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, IntPtr.Zero);
        DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, IntPtr.Zero);
        return DeviceIoControl(handle, IOCTL_STORAGE_EJECT_MEDIA, IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, IntPtr.Zero);
    }

    private static string ReadNullTerminated(char[] buffer)
    {
        var len = Array.IndexOf(buffer, '\0');
        return len < 0 ? new string(buffer) : new string(buffer, 0, len);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        [Out] char[] lpVolumeNameBuffer,
        uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        [Out] char[] lpFileSystemNameBuffer,
        uint nFileSystemNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string lpszVolumeMountPoint,
        [Out] char[] lpszVolumeName,
        uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
