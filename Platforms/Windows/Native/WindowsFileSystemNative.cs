using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Win32 native filesystem primitives: true NTFS/ReFS volume+file-index identity
/// and kernel-accelerated CopyFile2 with progress/cancellation.
/// </summary>
internal static class WindowsFileSystemNative
{
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

    private const uint COPY_FILE_FAIL_IF_EXISTS = 0x00000001;
    private const uint COPY_FILE_NO_BUFFERING = 0x00001000;
    private const uint COPY_FILE_ALLOW_DECRYPTED_DESTINATION = 0x00000008;

    private const int COPYFILE2_CALLBACK_CHUNK_FINISHED = 2;
    private const int COPYFILE2_PROGRESS_CONTINUE = 0;
    private const int COPYFILE2_PROGRESS_CANCEL = 1;

    private const int HRESULT_CANCELLED = unchecked((int)0x800704D3);
    private const int HRESULT_FILE_EXISTS = unchecked((int)0x80070050);

    public static string? GetFileIdentity(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        using var handle = CreateFileW(
            path,
            0,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return null;

        return GetFileIdentity(handle);
    }

    public static string? GetFileIdentity(SafeFileHandle handle)
    {
        if (handle.IsInvalid || handle.IsClosed)
            return null;

        if (!GetFileInformationByHandle(handle, out var info))
            return null;

        var fileIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
        var created = ((long)info.ftCreationTimeHigh << 32) | info.ftCreationTimeLow;
        // First segment is decimal volume serial so LocalFileCopy.TryParseDeviceId works seamlessly.
        return $"{info.dwVolumeSerialNumber}:{fileIndex:x16}:{created}";
    }

    /// <summary>
    /// Copies a fresh file via Win32 CopyFile2 (benefits from SMB server-side copy,
    /// ReFS block cloning, and unbuffered large-file I/O). Returns false if caller
    /// should fall back to managed pipelined copy.
    /// </summary>
    public static bool TryCopyFile2(
        string sourcePath,
        string destinationPath,
        long expectedLength,
        Action<long>? onBytesCopied,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var cancelFlag = 0;
        var cancelHandle = GCHandle.Alloc(cancelFlag, GCHandleType.Pinned);
        long lastReported = 0;

        CopyFile2ProgressRoutine callback = (IntPtr messagePtr, IntPtr _) =>
        {
            if (ct.IsCancellationRequested)
                return COPYFILE2_PROGRESS_CANCEL;

            try
            {
                MacExplorer.Services.FileTaskContext.Checkpoint();
            }
            catch (OperationCanceledException)
            {
                return COPYFILE2_PROGRESS_CANCEL;
            }

            if (messagePtr != IntPtr.Zero)
            {
                var msgType = Marshal.ReadInt32(messagePtr);
                if (msgType == COPYFILE2_CALLBACK_CHUNK_FINISHED)
                {
                    var totalTransferred = ReadChunkTransferred(messagePtr);
                    if (totalTransferred > lastReported)
                    {
                        lastReported = totalTransferred;
                        onBytesCopied?.Invoke(totalTransferred);
                    }
                }
            }

            return ct.IsCancellationRequested ? COPYFILE2_PROGRESS_CANCEL : COPYFILE2_PROGRESS_CONTINUE;
        };

        try
        {
            var flags = COPY_FILE_FAIL_IF_EXISTS | COPY_FILE_ALLOW_DECRYPTED_DESTINATION;
            if (expectedLength >= 4L * 1024 * 1024)
                flags |= COPY_FILE_NO_BUFFERING;

            var extParams = new COPYFILE2_EXTENDED_PARAMETERS
            {
                dwSize = (uint)Marshal.SizeOf<COPYFILE2_EXTENDED_PARAMETERS>(),
                dwCopyFlags = flags,
                pfCancel = cancelHandle.AddrOfPinnedObject(),
                pProgressRoutine = Marshal.GetFunctionPointerForDelegate(callback),
                pvCallbackContext = IntPtr.Zero
            };

            using var reg = ct.Register(() => Marshal.WriteInt32(cancelHandle.AddrOfPinnedObject(), 1));
            var hr = CopyFile2(sourcePath, destinationPath, ref extParams);
            GC.KeepAlive(callback);

            if (hr >= 0)
            {
                if (expectedLength > lastReported)
                    onBytesCopied?.Invoke(expectedLength);
                return true;
            }

            if (ct.IsCancellationRequested || hr == HRESULT_CANCELLED)
                throw new OperationCanceledException(ct);

            if (hr == HRESULT_FILE_EXISTS)
                throw new IOException($"目标文件已存在：{destinationPath}", new Win32Exception(hr));

            return false;
        }
        finally
        {
            cancelHandle.Free();
        }
    }

    private static long ReadChunkTransferred(IntPtr messagePtr)
    {
        // COPYFILE2_MESSAGE layout on 64-bit Windows:
        // offset 0: Type (int32), offset 4: dwPadding (uint32)
        // ChunkFinished union starts at offset 8:
        //   dwStreamNumber (4), dwReserved (4), hSourceFile (8), hDestinationFile (8),
        //   uliChunkNumber (8), uliChunkSize (8), uliStreamSize (8), uliTotalFileSize (8)
        // Actually use COPYFILE2_CALLBACK_CHUNK_FINISHED fields:
        // Wait: ChunkFinished gives uliChunkNumber (offset 32) & uliChunkSize (offset 40),
        // and uliStreamSize (offset 48) — total copied so far is approximated by min(streamSize, chunkNumber * chunkSize).
        var chunkNumber = Marshal.ReadInt64(messagePtr, 32);
        var chunkSize = Marshal.ReadInt64(messagePtr, 40);
        var streamSize = Marshal.ReadInt64(messagePtr, 48);
        if (chunkNumber <= 0 || chunkSize <= 0)
            return 0;
        var approx = chunkNumber * chunkSize;
        return streamSize > 0 ? Math.Min(approx, streamSize) : approx;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CopyFile2ProgressRoutine(IntPtr pMessage, IntPtr pvCallbackContext);

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYFILE2_EXTENDED_PARAMETERS
    {
        public uint dwSize;
        public uint dwCopyFlags;
        public IntPtr pfCancel;
        public IntPtr pProgressRoutine;
        public IntPtr pvCallbackContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint dwFileAttributes;
        public uint ftCreationTimeLow;
        public uint ftCreationTimeHigh;
        public uint ftLastAccessTimeLow;
        public uint ftLastAccessTimeHigh;
        public uint ftLastWriteTimeLow;
        public uint ftLastWriteTimeHigh;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh;
        public uint nFileIndexLow;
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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int CopyFile2(
        string pwszExistingFileName,
        string pwszNewFileName,
        ref COPYFILE2_EXTENDED_PARAMETERS pExtendedParameters);
}
