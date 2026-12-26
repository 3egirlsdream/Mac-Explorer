using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using MacExplorer.Platforms.Shared;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Direct NTFS MFT streaming enumeration (FSCTL_ENUM_USN_DATA) and incremental USN journal reading
/// (FSCTL_QUERY_USN_JOURNAL + FSCTL_READ_USN_JOURNAL). Shared by both elevated direct access and
/// MExplorer.IndexService (LocalSystem read-only helper proxy).
/// </summary>
internal static unsafe class WindowsNtfsIndexNative
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;

    private const uint FSCTL_QUERY_USN_JOURNAL = 0x000900F4;
    private const uint FSCTL_READ_USN_JOURNAL = 0x000900BB;
    private const uint FSCTL_ENUM_USN_DATA = 0x000900B3;

    private const uint ERROR_HANDLE_EOF = 38;
    private const uint ERROR_JOURNAL_NOT_ACTIVE = 1179;
    private const uint ERROR_JOURNAL_ENTRY_DELETED = 1181;
    private const uint ERROR_INVALID_PARAMETER = 87;

    private const int TokenElevationClass = 20;
    private const uint TOKEN_QUERY = 0x0008;

    internal delegate void RawMftRecordCallback(ulong frn, ulong parentFrn, uint attrs, ReadOnlySpan<byte> utf16NameBytes);

    internal static bool IsCurrentProcessElevated()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out var token))
            return false;
        try
        {
            uint elevation = 0;
            return GetTokenInformation(token, TokenElevationClass, &elevation, sizeof(uint), out _) && elevation != 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    internal static IReadOnlyList<NtfsIndexProtocol.VolumeDescriptor> ListNtfsVolumes()
    {
        var result = new List<NtfsIndexProtocol.VolumeDescriptor>();
        if (!OperatingSystem.IsWindows())
            return result;

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                    continue;
                if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                    continue;
                var letter = char.ToUpperInvariant(drive.Name[0]);
                if (!NtfsIndexProtocol.IsValidDriveLetter(letter))
                    continue;
                if (TryQueryVolumeJournal(letter, out var serial, out var journalId, out var firstUsn, out var nextUsn))
                    result.Add(new NtfsIndexProtocol.VolumeDescriptor(letter, serial, journalId, firstUsn, nextUsn));
            }
            catch { }
        }

        return result;
    }

    internal static bool TryQueryVolumeJournal(
        char driveLetter,
        out ulong volumeSerial,
        out ulong journalId,
        out long firstUsn,
        out long nextUsn)
    {
        volumeSerial = 0;
        journalId = 0;
        firstUsn = 0;
        nextUsn = 0;
        if (!OperatingSystem.IsWindows() || !NtfsIndexProtocol.IsValidDriveLetter(driveLetter))
            return false;

        var letter = char.ToUpperInvariant(driveLetter);
        if (!GetVolumeInformationW($"{letter}:\\", null, 0, out var serial32, out _, out _, null, 0))
            return false;
        volumeSerial = serial32;

        using var handle = OpenVolumeReadOnly(letter);
        if (handle.IsInvalid)
            return false;

        var journal = new USN_JOURNAL_DATA_V0();
        if (!DeviceIoControl(handle, FSCTL_QUERY_USN_JOURNAL, IntPtr.Zero, 0, &journal, (uint)sizeof(USN_JOURNAL_DATA_V0), out _, IntPtr.Zero))
            return false;

        journalId = journal.UsnJournalID;
        firstUsn = journal.FirstUsn;
        nextUsn = journal.NextUsn;
        return true;
    }

    /// <summary>
    /// Streams raw MFT entries using a reusable 1 MiB native buffer (zero per-record heap string allocation).
    /// </summary>
    internal static bool TryStreamEnumerateMft(
        string volumeRoot,
        out ulong volumeSerial,
        out ulong journalId,
        out long nextUsn,
        RawMftRecordCallback onRecord,
        CancellationToken ct = default)
    {
        volumeSerial = 0;
        journalId = 0;
        nextUsn = 0;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(volumeRoot))
            return false;

        var driveRoot = Path.GetPathRoot(volumeRoot);
        if (string.IsNullOrEmpty(driveRoot) || driveRoot.Length < 2 || driveRoot[1] != ':')
            return false;

        var letter = char.ToUpperInvariant(driveRoot[0]);
        if (!NtfsIndexProtocol.IsValidDriveLetter(letter))
            return false;

        if (!GetVolumeInformationW($"{letter}:\\", null, 0, out var serial32, out _, out _, null, 0))
            return false;
        volumeSerial = serial32;

        using var handle = OpenVolumeReadOnly(letter);
        if (handle.IsInvalid)
            return false;

        var journal = new USN_JOURNAL_DATA_V0();
        if (!DeviceIoControl(handle, FSCTL_QUERY_USN_JOURNAL, IntPtr.Zero, 0, &journal, (uint)sizeof(USN_JOURNAL_DATA_V0), out _, IntPtr.Zero))
            return false;

        journalId = journal.UsnJournalID;
        nextUsn = journal.NextUsn;

        const int bufferSize = 1024 * 1024;
        var buffer = (byte*)NativeMemory.Alloc(bufferSize);
        try
        {
            var med = new MFT_ENUM_DATA_V0
            {
                StartFileReferenceNumber = 0,
                LowUsn = 0,
                HighUsn = journal.NextUsn
            };

            while (!ct.IsCancellationRequested)
            {
                if (!DeviceIoControl(handle, FSCTL_ENUM_USN_DATA, &med, (uint)sizeof(MFT_ENUM_DATA_V0), buffer, bufferSize, out var bytesReturned, IntPtr.Zero))
                {
                    var err = (uint)Marshal.GetLastPInvokeError();
                    if (err == ERROR_HANDLE_EOF)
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
                    if (rec->RecordLength < 60 || offset + (long)rec->RecordLength > bytesReturned)
                        break;

                    if (rec->MajorVersion == 2
                        && rec->FileNameLength > 0
                        && (rec->FileNameLength & 1) == 0
                        && rec->FileNameOffset >= 60
                        && (rec->FileNameOffset & 1) == 0
                        && (long)rec->FileNameOffset + rec->FileNameLength <= rec->RecordLength)
                    {
                        var nameSpan = new ReadOnlySpan<byte>(buffer + offset + rec->FileNameOffset, rec->FileNameLength);
                        onRecord(rec->FileReferenceNumber, rec->ParentFileReferenceNumber, rec->FileAttributes, nameSpan);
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

    internal static NtfsIndexProtocol.UsnDeltaResult ReadUsnJournal(
        char driveLetter,
        ulong expectedJournalId,
        long startUsn,
        int maxBytes = 256 * 1024)
    {
        if (!OperatingSystem.IsWindows() || !NtfsIndexProtocol.IsValidDriveLetter(driveLetter))
            return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.BadRequest, 0, startUsn, []);

        var letter = char.ToUpperInvariant(driveLetter);
        using var handle = OpenVolumeReadOnly(letter);
        if (handle.IsInvalid)
            return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.AccessDenied, 0, startUsn, []);

        var journal = new USN_JOURNAL_DATA_V0();
        if (!DeviceIoControl(handle, FSCTL_QUERY_USN_JOURNAL, IntPtr.Zero, 0, &journal, (uint)sizeof(USN_JOURNAL_DATA_V0), out _, IntPtr.Zero))
            return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.UnsupportedVolume, 0, startUsn, []);

        if (expectedJournalId == 0 || journal.UsnJournalID != expectedJournalId
            || startUsn < journal.FirstUsn || startUsn > journal.NextUsn)
        {
            return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.JournalReset, journal.UsnJournalID, journal.NextUsn, []);
        }

        if (startUsn == journal.NextUsn)
            return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.Ok, journal.UsnJournalID, journal.NextUsn, []);

        var bufferSize = Math.Clamp(maxBytes, 16 * 1024, 1024 * 1024);
        var rented = ArrayPool<byte>.Shared.Rent(bufferSize);
        var records = new List<NtfsIndexProtocol.UsnChangeRecord>(128);
        try
        {
            fixed (byte* buffer = rented)
            {
                var input = new READ_USN_JOURNAL_DATA_V0
                {
                    StartUsn = startUsn,
                    ReasonMask = NtfsIndexProtocol.TrackedUsnReasonMask,
                    ReturnOnlyOnClose = 0,
                    Timeout = 0,
                    BytesToWaitFor = 0,
                    UsnJournalID = journal.UsnJournalID
                };

                if (!DeviceIoControl(handle, FSCTL_READ_USN_JOURNAL, &input, (uint)sizeof(READ_USN_JOURNAL_DATA_V0), buffer, (uint)bufferSize, out var bytesReturned, IntPtr.Zero))
                {
                    var err = (uint)Marshal.GetLastPInvokeError();
                    if (err is ERROR_JOURNAL_ENTRY_DELETED or ERROR_JOURNAL_NOT_ACTIVE or ERROR_INVALID_PARAMETER)
                        return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.JournalReset, journal.UsnJournalID, journal.NextUsn, []);
                    if (err == ERROR_HANDLE_EOF)
                        return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.Ok, journal.UsnJournalID, journal.NextUsn, []);
                    return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.IoError, journal.UsnJournalID, startUsn, []);
                }

                if (bytesReturned <= sizeof(long))
                    return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.Ok, journal.UsnJournalID, startUsn, []);

                var nextUsn = *(long*)buffer;
                var offset = sizeof(long);
                while (offset + sizeof(USN_RECORD_V2_HEADER) <= bytesReturned)
                {
                    var rec = (USN_RECORD_V2_HEADER*)(buffer + offset);
                    if (rec->RecordLength < 60 || offset + (long)rec->RecordLength > bytesReturned)
                        return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.IoError, journal.UsnJournalID, startUsn, []);

                    if (rec->MajorVersion == 2)
                    {
                        if (rec->FileNameLength == 0
                            || (rec->FileNameLength & 1) != 0
                            || rec->FileNameOffset < 60
                            || (rec->FileNameOffset & 1) != 0
                            || (long)rec->FileNameOffset + rec->FileNameLength > rec->RecordLength)
                        {
                            return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.IoError, journal.UsnJournalID, startUsn, []);
                        }
                        var nameSpan = new ReadOnlySpan<byte>(buffer + offset + rec->FileNameOffset, rec->FileNameLength);
                        var name = Encoding.Unicode.GetString(nameSpan);
                        records.Add(new NtfsIndexProtocol.UsnChangeRecord(
                            rec->FileReferenceNumber,
                            rec->ParentFileReferenceNumber,
                            name,
                            rec->FileAttributes,
                            rec->Reason,
                            rec->TimeStamp));
                    }
                    offset += (int)rec->RecordLength;
                }

                return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.Ok, journal.UsnJournalID, nextUsn, records);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static SafeFileHandle OpenVolumeReadOnly(char driveLetter)
    {
        var volumePath = $@"\\.\{char.ToUpperInvariant(driveLetter)}:";
        return CreateFileW(
            volumePath,
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);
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
    private struct READ_USN_JOURNAL_DATA_V0
    {
        public long StartUsn;
        public uint ReasonMask;
        public uint ReturnOnlyOnClose;
        public ulong Timeout;
        public ulong BytesToWaitFor;
        public ulong UsnJournalID;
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        char* lpVolumeNameBuffer,
        uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        char* lpFileSystemNameBuffer,
        uint nFileSystemNameSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, void* tokenInformation, uint tokenInformationLength, out uint returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);
}
