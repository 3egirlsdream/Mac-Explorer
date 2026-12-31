using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Win32.SafeHandles;

namespace MacExplorer.Platforms.MacOS;

internal static class MacSandboxNative
{
    private const string Library = "libMacExplorerNativeDrag.dylib";
    internal static string UserHome => Take(me_user_home())!;
    internal static string? DirectoryEntryName(string path) => Take(me_directory_entry_name(path));
    internal static string? DisplayName(string path) => Take(me_display_name(path));
    internal static string TemporaryDirectory => Take(me_temporary_directory())!;
    internal static string ReadPlistValue(string path, string key) => Take(me_plist_value(path, key)) ?? "";
    internal static void OpenFile(string path, string? bundle = null)
    { if (!me_open_file(path, bundle)) throw new IOException("无法打开文件或找不到所选应用。"); }
    internal static void OpenFiles(string[] paths, string? bundle = null)
    {
        if (paths.Length == 0) return;
        if (paths.Length == 1)
        {
            OpenFile(paths[0], bundle);
            return;
        }
        try
        {
            if (!me_open_files(paths, paths.Length, bundle))
                throw new IOException("无法打开文件或找不到所选应用。");
        }
        catch (EntryPointNotFoundException)
        {
            foreach (var path in paths)
                OpenFile(path, bundle);
        }
    }
    internal static void RevealFile(string path) => me_reveal_file(path);
    internal static void RevealFiles(string[] paths)
    {
        if (paths.Length == 0) return;
        if (paths.Length == 1)
        {
            RevealFile(paths[0]);
            return;
        }
        try
        {
            me_reveal_files(paths, paths.Length);
        }
        catch (EntryPointNotFoundException)
        {
            foreach (var path in paths)
                RevealFile(path);
        }
    }
    internal static bool EjectVolume(string path) => EjectVolumeWithResult(path).Success;
    internal static VolumeEjectResult EjectVolumeWithResult(string path)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var success = me_eject_volume(path, out var failure);
            return ReadEjectResult(success, Take(failure), System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception ex)
        {
            MemoryDiagnostics.Record("volume.eject", new VolumeEjectFailure(false, ex.GetType().Name, ex.HResult,
                    System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds));
            throw;
        }
    }

    internal static VolumeEjectResult ReadEjectResult(bool success, string? failure, double elapsedMs)
    {
        using var details = failure == null ? null : JsonDocument.Parse(failure);
        var root = details?.RootElement;
        var errors = root?.GetProperty("errors").EnumerateArray().Select(error => new VolumeEjectError(
                error.GetProperty("domain").GetString(), error.GetProperty("code").GetInt64())).ToArray();
        int? processId = root is { } value && value.TryGetProperty("processId", out var pid) ? pid.GetInt32() : null;
        // System descriptions can contain file paths; persist only error codes and the dissenting PID.
        MemoryDiagnostics.Record("volume.eject", new VolumeEjectReport(success, errors, processId, elapsedMs));
        var message = root is { } data && data.TryGetProperty("message", out var text) ? text.GetString() : null;
        return new(success, message);
    }
    internal static void QuickLook(string path) => me_quicklook_show(path);
    internal static bool QuickLookVisible => me_quicklook_visible();
    internal static void CloseQuickLook() => me_quicklook_close();
    internal static string? ApplicationIcon(string path, int size) => Take(me_app_icon(path, size));
    internal static string? ApplicationPath(string bundle) => Take(me_app_path(bundle));
    internal static string? DefaultApplication(string path) => Take(me_default_app(path));
    internal static string RegisteredApplications(string path) => Take(me_registered_apps(path)) ?? "[]";
    internal static string Metadata(string path) => Take(me_metadata(path)) ?? "";
    internal static bool? DirectoryPackage(string path, out string? applicationPath)
    {
        var result = me_directory_package(path, out var app);
        applicationPath = Take(app);
        return result < 0 ? null : result != 0;
    }
    internal readonly record struct PackageInfo(bool? IsPackage, string? ApplicationPath, long ApplicationSize);

    internal static PackageInfo[] DirectoryPackages(string[] paths)
    {
        var statuses = new int[paths.Length];
        var applications = new IntPtr[paths.Length];
        var sizes = new long[paths.Length];
        var results = new PackageInfo[paths.Length];
        try
        {
            me_directory_packages(paths, paths.Length, statuses, applications, sizes);
            for (var i = 0; i < results.Length; i++)
                results[i] = new(statuses[i] < 0 ? null : statuses[i] != 0, Marshal.PtrToStringUTF8(applications[i]), sizes[i]);
            return results;
        }
        finally
        {
            foreach (var pointer in applications)
                if (pointer != IntPtr.Zero) me_string_free(pointer);
        }
    }
    internal static long ApplicationSize(string path) => me_application_size(path);
    internal static bool TryGetVolumeSpace(string path, out long available, out long freeSpace, out long total)
        => me_volume_space(path, out available, out freeSpace, out total);
    internal static string OwnerGroup(string path) => Take(me_owner_group(path)) ?? "-- --";
    internal static string ExtendedAttributeNames(string path) => Take(me_xattr_names(path)) ?? "";
    internal static string StoragePath(bool cache) => Take(me_storage_path(cache))!;
    internal static string? PickTestDirectory(string path) => Take(me_pick_test_directory(path));
    internal static string RealPath(string path) => OperatingSystem.IsMacOS() ? Take(me_real_path(Path.GetFullPath(path))) ?? throw new IOException("无法解析文件路径。") : Path.GetFullPath(path);
    internal static string CreateBookmark(string path, bool explicitScope = true)
        => Take(me_bookmark_create(path, explicitScope)) ?? throw new UnauthorizedAccessException("无法保存目录授权，请从系统选择器重新选择。");
    internal static (IntPtr Scope, string? Path, string? Refreshed, bool Stale) OpenBookmark(string bookmark)
    {
        var scope = me_bookmark_open(bookmark, out var path, out var refreshed, out var stale);
        return (scope, Take(path), Take(refreshed), stale);
    }
    internal static void CloseBookmark(IntPtr scope) => me_bookmark_close(scope);
    internal readonly record struct VolumeCopyCaps(ulong DeviceId, bool SupportsExclusiveRename, bool SupportsClone);
    internal readonly record struct FileStatSnapshot(ulong DeviceId, ulong Inode, long Size, long MtimeSec, long MtimeNsec);

    internal static int ReadNoFollowFileType(string path, out int type) => me_read_nofollow_file_type(path, out type);
    internal static string? FileIdentity(string path) => Take(me_file_identity(path));
    internal static string? FileIdentity(SafeFileHandle handle) => Take(me_file_identity_handle(handle));
    internal static bool TryGetVolumeCopyCaps(string path, out VolumeCopyCaps caps)
    {
        if (me_volume_copy_caps(path, out var dev, out var renameExcl, out var clone))
        {
            caps = new(dev, renameExcl != 0, clone != 0);
            return true;
        }
        caps = default;
        return false;
    }
    internal static void ConfigureCopyHandles(SafeFileHandle? source, SafeFileHandle? destination, long fileSize, bool useNoCache, bool preallocate)
    {
        var srcAdded = false;
        var dstAdded = false;
        try
        {
            var srcFd = (nint)(-1);
            var dstFd = (nint)(-1);
            if (source is { IsInvalid: false, IsClosed: false })
            {
                source.DangerousAddRef(ref srcAdded);
                srcFd = source.DangerousGetHandle();
            }
            if (destination is { IsInvalid: false, IsClosed: false })
            {
                destination.DangerousAddRef(ref dstAdded);
                dstFd = destination.DangerousGetHandle();
            }
            me_configure_copy_fds(srcFd, dstFd, fileSize, useNoCache ? 1 : 0, preallocate ? 1 : 0);
        }
        finally
        {
            if (dstAdded) destination!.DangerousRelease();
            if (srcAdded) source!.DangerousRelease();
        }
    }
    internal static int CloneFileNoFollow(string source, string destination) => me_clone_file_nofollow(source, destination);
    internal static bool TryGetFileStat(SafeFileHandle handle, out FileStatSnapshot stat)
    {
        if (me_fstat_check(handle, out var dev, out var ino, out var size, out var sec, out var nsec) == 0)
        {
            stat = new(dev, ino, size, sec, nsec);
            return true;
        }
        stat = default;
        return false;
    }

    private sealed class NativeCopyProgressState(Action<long> onProgress)
    {
        public readonly Action<long> OnProgress = onProgress;
        public Exception? Exception;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnNativeCopyProgress(long copied, nint context)
    {
        var handle = GCHandle.FromIntPtr(context);
        if (handle.Target is not NativeCopyProgressState state) return 0;
        try
        {
            state.OnProgress(copied);
            return 0;
        }
        catch (Exception ex)
        {
            state.Exception = ex;
            return 1;
        }
    }

    internal static unsafe int CopyFileDataNative(SafeFileHandle source, SafeFileHandle destination,
        long fileSize, bool useNoCache, Action<long> onProgress, out long copiedBytes, out Exception? callbackException)
    {
        var state = new NativeCopyProgressState(onProgress);
        var gcHandle = GCHandle.Alloc(state);
        var srcAdded = false;
        var dstAdded = false;
        try
        {
            source.DangerousAddRef(ref srcAdded);
            destination.DangerousAddRef(ref dstAdded);
            delegate* unmanaged[Cdecl]<long, nint, int> cb = &OnNativeCopyProgress;
            var rc = me_fcopyfile_data(source.DangerousGetHandle(), destination.DangerousGetHandle(),
                fileSize, useNoCache ? 1 : 0, (nint)cb, GCHandle.ToIntPtr(gcHandle), out copiedBytes);
            callbackException = state.Exception;
            return rc;
        }
        finally
        {
            if (dstAdded) destination.DangerousRelease();
            if (srcAdded) source.DangerousRelease();
            gcHandle.Free();
        }
    }
    internal static SafeFileHandle OpenCopyInput(string path)
    {
        var fd = me_open_copy_input(path);
        if (fd < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err is 1 /* EPERM */ or 13 /* EACCES */) throw new UnauthorizedAccessException(path);
            if (err == 2 /* ENOENT */) throw new FileNotFoundException(path, path);
            throw new IOException(path, new System.ComponentModel.Win32Exception(err));
        }
        return new SafeFileHandle((nint)fd, ownsHandle: true);
    }
    internal static SafeFileHandle OpenCopyOutput(string path, bool createNew)
    {
        var fd = me_open_copy_output(path, createNew ? 1 : 0);
        if (fd < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err is 1 /* EPERM */ or 13 /* EACCES */) throw new UnauthorizedAccessException(path);
            if (err == 2 /* ENOENT */) throw new FileNotFoundException(path, path);
            throw new IOException(path, new System.ComponentModel.Win32Exception(err));
        }
        return new SafeFileHandle((nint)fd, ownsHandle: true);
    }
    internal static SafeFileHandle OpenRegularRead(string path)
    {
        var descriptor = me_open_regular_read(path);
        if (descriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException(LocalizationText.Get("file.snapshot-read-error", path), new System.ComponentModel.Win32Exception(error));
        }
        return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }
    internal static string? TrashWithResult(string path)
    {
        var error = Take(me_trash_result(path, out var result));
        var destination = Take(result);
        if (error != null) throw new IOException(error);
        return destination;
    }
    internal static bool IsWritable(string path) => me_is_writable(path);
    internal static bool CanEmptyTrashDirectly(string homeDirectory) => me_can_empty_trash_direct(homeDirectory);
    internal readonly record struct NativeTrashResult(string? Destination, string? Error, int ErrorCode, bool Skipped);
    internal static NativeTrashResult[] TrashMany(IReadOnlyList<string> paths)
        => TrashMany(paths, CancellationToken.None, null);
    internal static unsafe NativeTrashResult[] TrashMany(
        IReadOnlyList<string> paths, CancellationToken ct, Action<int>? onProgress)
    {
        var count = paths.Count;
        if (count == 0) return [];
        ct.ThrowIfCancellationRequested();
        var srcPtrs = new IntPtr[count];
        var dstPtrs = new IntPtr[count];
        var errPtrs = new IntPtr[count];
        var errCodes = new int[count];
        var states = new int[count];
        var control = (int*)NativeMemory.AllocZeroed(2 * sizeof(int)); // [0]=cancel, [1]=done
        Timer? timer = null;
        try
        {
            for (var i = 0; i < count; i++)
                srcPtrs[i] = Marshal.StringToCoTaskMemUTF8(paths[i]);
            timer = onProgress == null ? null : new Timer(
                _ => onProgress(Volatile.Read(ref control[1])),
                null, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50));
            using (ct.Register(() => Volatile.Write(ref control[0], 1)))
            {
                me_trash_many_ex(srcPtrs, count, dstPtrs, errPtrs, errCodes, states, control, control + 1);
            }
            StopTimer(timer);
            timer = null;
            onProgress?.Invoke(Volatile.Read(ref control[1]));
            var results = new NativeTrashResult[count];
            for (var i = 0; i < count; i++)
            {
                var dst = Take(dstPtrs[i]); dstPtrs[i] = IntPtr.Zero;
                var err = Take(errPtrs[i]); errPtrs[i] = IntPtr.Zero;
                results[i] = new NativeTrashResult(dst, err, errCodes[i], states[i] == 0);
            }
            return results;
        }
        finally
        {
            StopTimer(timer);
            for (var i = 0; i < count; i++)
            {
                if (srcPtrs[i] != IntPtr.Zero) Marshal.FreeCoTaskMem(srcPtrs[i]);
                if (dstPtrs[i] != IntPtr.Zero) me_string_free(dstPtrs[i]);
                if (errPtrs[i] != IntPtr.Zero) me_string_free(errPtrs[i]);
            }
            NativeMemory.Free(control);
        }
    }
    internal static int RemoveRecursive(string path) => me_remove_recursive(path);
    internal static unsafe int RemoveTreeFast(string path, CancellationToken ct = default, Action<int>? onProgress = null)
    {
        ct.ThrowIfCancellationRequested();
        var control = (int*)NativeMemory.AllocZeroed(2 * sizeof(int)); // [0]=cancel, [1]=done
        Timer? timer = null;
        try
        {
            timer = onProgress == null ? null : new Timer(
                _ => onProgress(Volatile.Read(ref control[1])),
                null, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50));
            using (ct.Register(() => Volatile.Write(ref control[0], 1)))
            {
                return me_remove_tree_fast(path, control, control + 1);
            }
        }
        finally
        {
            StopTimer(timer);
            onProgress?.Invoke(Volatile.Read(ref control[1]));
            NativeMemory.Free(control);
        }
    }
    internal static unsafe (int ErrorCode, int FailedCount) EmptyTrashDirect(
        string homeDirectory, CancellationToken ct = default, Action<int, int>? onProgress = null)
    {
        ct.ThrowIfCancellationRequested();
        var control = (int*)NativeMemory.AllocZeroed(4 * sizeof(int)); // [0]=cancel, [1]=done, [2]=total, [3]=failed
        Timer? timer = null;
        try
        {
            timer = onProgress == null ? null : new Timer(
                _ => onProgress(Volatile.Read(ref control[1]), Volatile.Read(ref control[2])),
                null, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50));
            int rc;
            using (ct.Register(() => Volatile.Write(ref control[0], 1)))
            {
                rc = me_empty_trash_direct(homeDirectory, control, control + 1, control + 2, control + 3);
            }
            StopTimer(timer);
            timer = null;
            onProgress?.Invoke(Volatile.Read(ref control[1]), Volatile.Read(ref control[2]));
            return (rc, Volatile.Read(ref control[3]));
        }
        finally
        {
            StopTimer(timer);
            NativeMemory.Free(control);
        }
    }
    private static void StopTimer(Timer? timer)
    {
        if (timer == null) return;
        using var stopped = new ManualResetEvent(false);
        if (timer.Dispose(stopped)) stopped.WaitOne();
    }

    internal delegate int BulkDirCallback(
        IntPtr namePtr,
        int nameLen,
        uint objType,
        uint bsdFlags,
        long size,
        long mtimeSec,
        long mtimeNsec,
        long ctimeSec,
        long ctimeNsec,
        IntPtr context);

    internal static unsafe int EnumerateDirBulk(
        string path,
        delegate* unmanaged[Cdecl]<IntPtr, int, uint, uint, long, long, long, long, long, IntPtr, int> callback,
        IntPtr context)
        => me_enumerate_dir_bulk(path, callback, context);
    internal static void Trash(string path)
    {
        var error = Take(me_trash(path));
        if (error != null) throw new IOException(error);
    }
    private static string? Take(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(pointer); }
        finally { me_string_free(pointer); }
    }
    [DllImport(Library)] private static extern IntPtr me_user_home();
    [DllImport(Library)] private static extern IntPtr me_directory_entry_name([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern IntPtr me_display_name([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern IntPtr me_temporary_directory();
    [DllImport(Library)] private static extern IntPtr me_plist_value([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool me_open_file([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string? bundle);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool me_open_files([In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string[] paths, int count, [MarshalAs(UnmanagedType.LPUTF8Str)] string? bundle);
    [DllImport(Library)] private static extern void me_reveal_file([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern void me_reveal_files([In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string[] paths, int count);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool me_eject_volume([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr failure);
    [DllImport(Library)] private static extern void me_quicklook_show([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool me_quicklook_visible();
    [DllImport(Library)] private static extern void me_quicklook_close();
    [DllImport(Library)] private static extern IntPtr me_app_icon([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int size);
    [DllImport(Library)] private static extern IntPtr me_app_path([MarshalAs(UnmanagedType.LPUTF8Str)] string bundle);
    [DllImport(Library)] private static extern IntPtr me_default_app([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern IntPtr me_registered_apps([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern IntPtr me_metadata([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern void me_directory_packages(
        [In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string[] paths,
        int count, [Out] int[] statuses, [Out] IntPtr[] applicationPaths, [Out] long[] sizes);
    [DllImport(Library)] private static extern int me_directory_package([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr applicationPath);
    [DllImport(Library)] private static extern long me_application_size([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool me_volume_space(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, out long available, out long freeSpace, out long total);
    [DllImport(Library)] private static extern IntPtr me_owner_group([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern IntPtr me_xattr_names([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern IntPtr me_pick_test_directory([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern IntPtr me_storage_path([MarshalAs(UnmanagedType.I1)] bool cache);
    [DllImport(Library)] private static extern IntPtr me_real_path([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern IntPtr me_bookmark_create([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.I1)] bool explicitScope);
    [DllImport(Library)] private static extern IntPtr me_bookmark_open([MarshalAs(UnmanagedType.LPUTF8Str)] string bookmark, out IntPtr path, out IntPtr refreshed, [MarshalAs(UnmanagedType.I1)] out bool stale);
    [DllImport(Library)] private static extern void me_bookmark_close(IntPtr scope);
    [DllImport(Library)] private static extern int me_read_nofollow_file_type(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, out int type);
    [DllImport(Library)] private static extern IntPtr me_file_identity([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern IntPtr me_file_identity_handle(SafeFileHandle handle);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool me_volume_copy_caps(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, out ulong devOut, out int supportsRenameExcl, out int supportsClone);
    [DllImport(Library)] private static extern void me_configure_copy_fds(
        nint srcFd, nint dstFd, long fileSize, int useNoCache, int preallocate);
    [DllImport(Library)] private static extern int me_clone_file_nofollow(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string src, [MarshalAs(UnmanagedType.LPUTF8Str)] string dst);
    [DllImport(Library)] private static extern int me_fstat_check(
        SafeFileHandle handle, out ulong devOut, out ulong inoOut, out long sizeOut, out long mtimeSecOut, out long mtimeNsecOut);
    [DllImport(Library)] private static extern int me_fcopyfile_data(
        nint srcFd, nint dstFd, long fileSize, int useNoCache, nint progressCb, nint ctx, out long copiedOut);
    [DllImport(Library, SetLastError = true)] private static extern int me_open_copy_input([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library, SetLastError = true)] private static extern int me_open_copy_output([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int createNew);
    [DllImport(Library, SetLastError = true)] private static extern int me_open_regular_read([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool me_is_writable([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool me_can_empty_trash_direct([MarshalAs(UnmanagedType.LPUTF8Str)] string homePath);
    [DllImport(Library)] private static extern IntPtr me_trash_result([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr result);
    [DllImport(Library)] private static extern unsafe void me_trash_many_ex(IntPtr[] paths, int count, [Out] IntPtr[] outDestinations, [Out] IntPtr[] outErrors, [Out] int[]? outErrorCodes, [Out] int[]? outStates, int* cancelFlag, int* doneOut);
    [DllImport(Library)] private static extern int me_remove_recursive([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern unsafe int me_remove_tree_fast([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int* cancelFlag, int* doneOut);
    [DllImport(Library)] private static extern unsafe int me_empty_trash_direct([MarshalAs(UnmanagedType.LPUTF8Str)] string homePath, int* cancelFlag, int* doneOut, int* totalOut, int* failedOut);
    [DllImport(Library)] private static extern unsafe int me_enumerate_dir_bulk(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        delegate* unmanaged[Cdecl]<IntPtr, int, uint, uint, long, long, long, long, long, IntPtr, int> callback,
        IntPtr context);
    internal static bool IsDataless(string path)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrEmpty(path)) return false;
        try { return me_is_dataless(path); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }
    internal static IDisposable BeginDisableDatalessMaterialization()
    {
        if (!OperatingSystem.IsMacOS()) return DatalessPolicyScope.NoOp;
        try
        {
            var previous = me_get_dataless_materialization_policy();
            if (previous < 0) previous = 0; // IOPOL_MATERIALIZE_DATALESS_FILES_DEFAULT
            if (previous == 1) return DatalessPolicyScope.NoOp; // Already OFF
            return me_set_dataless_materialization_policy(1) == 0
                ? new DatalessPolicyScope(previous)
                : DatalessPolicyScope.NoOp;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return DatalessPolicyScope.NoOp;
        }
    }
    private sealed class DatalessPolicyScope(int previous) : IDisposable
    {
        internal static readonly IDisposable NoOp = new NoOpDisposable();
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { me_set_dataless_materialization_policy(previous); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        }
        private sealed class NoOpDisposable : IDisposable { public void Dispose() { } }
    }
    internal static string? ICloudDrivePath()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        try { return Take(me_icloud_drive_path()); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }
    internal static string? StartCloudDownload(string path)
    {
        if (!OperatingSystem.IsMacOS()) return "仅支持 macOS。";
        try { return Take(me_cloud_start_download(path)); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return ex.Message; }
    }
    internal static string? EvictCloudItem(string path)
    {
        if (!OperatingSystem.IsMacOS()) return "仅支持 macOS。";
        try { return Take(me_cloud_evict(path)); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return ex.Message; }
    }
    internal static (int State, string? Error) GetCloudDownloadState(string path)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrEmpty(path)) return (-1, null);
        try
        {
            var state = me_cloud_download_state(path, out var errorPtr);
            return (state, Take(errorPtr));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return (-1, null);
        }
    }
    [DllImport(Library)] private static extern IntPtr me_trash([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool me_is_dataless([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern int me_get_dataless_materialization_policy();
    [DllImport(Library)] private static extern int me_set_dataless_materialization_policy(int policy);
    [DllImport(Library)] private static extern IntPtr me_icloud_drive_path();
    [DllImport(Library)] private static extern IntPtr me_cloud_start_download([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern IntPtr me_cloud_evict([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    internal readonly record struct ICloudContainerInfo(string DocumentsPath, string DisplayName, long MtimeSec, long CtimeSec, bool IsCloudOnly);

    internal static ICloudContainerInfo[] EnumerateICloudContainers()
    {
        if (!OperatingSystem.IsMacOS()) return [];
        try
        {
            var raw = Take(me_enumerate_icloud_containers());
            if (string.IsNullOrWhiteSpace(raw)) return [];
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var list = new List<ICloudContainerInfo>(doc.RootElement.GetArrayLength());
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var path = item.GetProperty("path").GetString();
                var name = item.GetProperty("name").GetString();
                if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(name)) continue;
                var mtimeSec = item.TryGetProperty("mtimeSec", out var m) ? m.GetInt64() : 0;
                var ctimeSec = item.TryGetProperty("ctimeSec", out var c) ? c.GetInt64() : 0;
                var isCloudOnly = item.TryGetProperty("isCloudOnly", out var cloud) && cloud.GetBoolean();
                list.Add(new(path, name, mtimeSec, ctimeSec, isCloudOnly));
            }
            return list.ToArray();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or JsonException)
        {
            return [];
        }
    }
    internal static string? ICloudContainerDisplayName(string path)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrEmpty(path)) return null;
        try { return Take(me_icloud_container_display_name(path)); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }
    [DllImport(Library)] private static extern int me_cloud_download_state([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr outError);
    [DllImport(Library)] private static extern IntPtr me_enumerate_icloud_containers();
    [DllImport(Library)] private static extern IntPtr me_icloud_container_display_name([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern void me_string_free(IntPtr pointer);
}
