using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Direct NTFS MFT enumeration (FSCTL_QUERY_USN_JOURNAL + FSCTL_ENUM_USN_DATA) for instant whole-volume indexing
/// when running with volume read privileges. Gracefully returns false without UAC prompts for standard users.
/// </summary>
internal static unsafe class WindowsNtfsIndexNative
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;

    private const uint FSCTL_QUERY_USN_JOURNAL = 0x000900F4;
    private const uint FSCTL_ENUM_USN_DATA = 0x000900B3;

    internal readonly record struct MftRecord(ulong Frn, ulong ParentFrn, string Name, uint Attributes);

    public static bool TryEnumerateVolumeMft(
        string volumeRoot,
        out ulong journalId,
        out long nextUsn,
        out List<MftRecord> records,
        CancellationToken ct = default)
    {
        journalId = 0;
        nextUsn = 0;
        records = [];

        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(volumeRoot))
            return false;

        var driveRoot = Path.GetPathRoot(volumeRoot);
        if (string.IsNullOrEmpty(driveRoot) || driveRoot.Length < 2 || driveRoot[1] != ':')
            return false;

        var volumePath = $@"\\.\{driveRoot[0]}:";
        using var handle = CreateFileW(
            volumePath,
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return false;

        var journal = new USN_JOURNAL_DATA_V0();
        if (!DeviceIoControl(handle, FSCTL_QUERY_USN_JOURNAL, IntPtr.Zero, 0, &journal, (uint)sizeof(USN_JOURNAL_DATA_V0), out _, IntPtr.Zero))
            return false;

        journalId = journal.UsnJournalID;
        nextUsn = journal.NextUsn;

        const int bufferSize = 256 * 1024;
        var buffer = (byte*)NativeMemory.Alloc(bufferSize);
        try
        {
            var med = new MFT_ENUM_DATA_V0
            {
                StartFileReferenceNumber = 0,
                LowUsn = 0,
                HighUsn = journal.NextUsn
            };

            records = new List<MftRecord>(65536);
            while (!ct.IsCancellationRequested)
            {
                if (!DeviceIoControl(handle, FSCTL_ENUM_USN_DATA, &med, (uint)sizeof(MFT_ENUM_DATA_V0), buffer, bufferSize, out var bytesReturned, IntPtr.Zero))
                {
                    var err = Marshal.GetLastPInvokeError();
                    if (err == 38 /* ERROR_HANDLE_EOF */)
                        break;
                    return false;
                }

                if (bytesReturned <= sizeof(ulong))
                    break;

                med.StartFileReferenceNumber = *(ulong*)buffer;
                var offset = sizeof(ulong);
                while (offset + sizeof(USN_RECORD_V2_HEADER) <= bytesReturned)
                {
                    var rec = (USN_RECORD_V2_HEADER*)(buffer + offset);
                    if (rec->RecordLength == 0 || offset + rec->RecordLength > bytesReturned)
                        break;

                    if (rec->MajorVersion == 2 && rec->FileNameLength > 0
                        && rec->FileNameOffset + rec->FileNameLength <= rec->RecordLength)
                    {
                        var namePtr = (char*)(buffer + offset + rec->FileNameOffset);
                        var charLen = rec->FileNameLength / 2;
                        var name = new string(namePtr, 0, charLen);
                        records.Add(new MftRecord(rec->FileReferenceNumber, rec->ParentFileReferenceNumber, name, rec->FileAttributes));
                    }

                    offset += (int)rec->RecordLength;
                }
            }
            ct.ThrowIfCancellationRequested();
            return true;
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USN_JOURNAL_DATA_V0
    {
        public ulong UsnJournalID;
        public long FirstUsn;
        public long NextUsn;
        public long LowestValidUsn;
        public long MaxUsn;
        public ulong MaximumSize;
        public ulong AllocationDelta;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_ENUM_DATA_V0
    {
        public ulong StartFileReferenceNumber;
        public long LowUsn;
        public long HighUsn;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USN_RECORD_V2_HEADER
    {
        public uint RecordLength;
        public ushort MajorVersion;
        public ushort MinorVersion;
        public ulong FileReferenceNumber;
        public ulong ParentFileReferenceNumber;
        public long Usn;
        public long TimeStamp;
        public uint Reason;
        public uint SourceInfo;
        public uint SecurityId;
        public uint FileAttributes;
        public ushort FileNameLength;
        public ushort FileNameOffset;
    }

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
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        void* lpInBuffer,
        uint nInBufferSize,
        void* lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        void* lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
