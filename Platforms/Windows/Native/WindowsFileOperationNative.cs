using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Services;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// NativeAOT-compatible Win32 IFileOperation batch Recycle Bin executor with exact $Recycle.Bin
/// destination tracking (enabling Windows undo) plus parallel permanent directory tree removal.
/// </summary>
internal static unsafe class WindowsFileOperationNative
{
    private static readonly Guid CLSID_FileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid IID_IFileOperation = new("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8");
    private static readonly Guid IID_IFileOperationProgressSink = new("04b0f1a7-9490-44bc-96e1-4296a31252e2");
    private static readonly Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-c000-000000000046");

    private const uint CLSCTX_ALL = 23;
    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private const uint SIGDN_FILESYSPATH = 0x80058000;

    private const uint FOF_SILENT = 0x0004;
    private const uint FOF_NOCONFIRMATION = 0x0010;
    private const uint FOF_ALLOWUNDO = 0x0040;
    private const uint FOF_NOERRORUI = 0x0400;
    private const uint FOF_WANTNUKEWARNING = 0x4000;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;
    private const uint FOFX_ADDUNDORECORD = 0x20000000;

    private const int S_OK = 0;
    private const int E_NOINTERFACE = unchecked((int)0x80004002);

    private sealed class ProgressSinkState
    {
        public readonly Dictionary<string, (string? TrashPath, int Hr)> Results = new(StringComparer.OrdinalIgnoreCase);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SinkComObject
    {
        public IntPtr* VTable;
        public int RefCount;
        public IntPtr StateHandle;
    }

    private static readonly IntPtr* SinkVTable = AllocateSinkVTable();

    private static IntPtr* AllocateSinkVTable()
    {
        var table = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(WindowsFileOperationNative), 19 * sizeof(IntPtr));
        table[0] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, Guid*, IntPtr*, int>)&SinkQueryInterface;
        table[1] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint>)&SinkAddRef;
        table[2] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint>)&SinkRelease;
        table[3] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, int>)&SinkNoOp0; // StartOperations
        table[4] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, int, int>)&SinkNoOp1; // FinishOperations
        table[5] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint, IntPtr, IntPtr, int>)&SinkNoOp3; // PreRenameItem
        table[6] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint, IntPtr, IntPtr, int, IntPtr, int>)&SinkNoOp5; // PostRenameItem
        table[7] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint, IntPtr, IntPtr, IntPtr, int>)&SinkNoOp4; // PreMoveItem
        table[8] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint, IntPtr, IntPtr, IntPtr, int, IntPtr, int>)&SinkNoOp6; // PostMoveItem
        table[9] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint, IntPtr, IntPtr, IntPtr, int>)&SinkNoOp4; // PreCopyItem
        table[10] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint, IntPtr, IntPtr, IntPtr, int, IntPtr, int>)&SinkNoOp6; // PostCopyItem
        table[11] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint, IntPtr, int>)&SinkNoOp2; // PreDeleteItem
        table[12] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint, IntPtr, int, IntPtr, int>)&SinkPostDeleteItem;
        table[13] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint, IntPtr, IntPtr, IntPtr, uint, int>)&SinkNoOp5U; // PreNewItem
        table[14] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint, IntPtr, IntPtr, IntPtr, uint, int, IntPtr, int>)&SinkNoOp7; // PostNewItem
        table[15] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, uint, uint, int>)&SinkNoOp2U; // UpdateProgress
        table[16] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, int>)&SinkNoOp0; // ResetTimer
        table[17] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, int>)&SinkNoOp0; // PauseTimer
        table[18] = (IntPtr)(delegate* unmanaged[Stdcall]<SinkComObject*, int>)&SinkNoOp0; // ResumeTimer
        return table;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SinkQueryInterface(SinkComObject* self, Guid* riid, IntPtr* ppv)
    {
        if (ppv == null) return unchecked((int)0x80004003);
        var id = *riid;
        if (id == IID_IUnknown || id == IID_IFileOperationProgressSink)
        {
            Interlocked.Increment(ref self->RefCount);
            *ppv = (IntPtr)self;
            return S_OK;
        }
        *ppv = IntPtr.Zero;
        return E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint SinkAddRef(SinkComObject* self) => (uint)Interlocked.Increment(ref self->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint SinkRelease(SinkComObject* self)
    {
        var count = Interlocked.Decrement(ref self->RefCount);
        if (count == 0)
        {
            if (self->StateHandle != IntPtr.Zero)
                GCHandle.FromIntPtr(self->StateHandle).Free();
            NativeMemory.Free(self);
        }
        return (uint)count;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SinkNoOp0(SinkComObject* _) => S_OK;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SinkNoOp1(SinkComObject* _, int _1) => S_OK;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SinkNoOp2(SinkComObject* _, uint _1, IntPtr _2) => S_OK;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SinkNoOp2U(SinkComObject* _, uint _1, uint _2) => S_OK;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SinkNoOp3(SinkComObject* _, uint _1, IntPtr _2, IntPtr _3) => S_OK;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SinkNoOp4(SinkComObject* _, uint _1, IntPtr _2, IntPtr _3, IntPtr _4) => S_OK;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SinkNoOp5(SinkComObject* _, uint _1, IntPtr _2, IntPtr _3, int _4, IntPtr _5) => S_OK;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SinkNoOp5U(SinkComObject* _, uint _1, IntPtr _2, IntPtr _3, IntPtr _4, uint _5) => S_OK;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SinkNoOp6(SinkComObject* _, uint _1, IntPtr _2, IntPtr _3, IntPtr _4, int _5, IntPtr _6) => S_OK;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SinkNoOp7(SinkComObject* _, uint _1, IntPtr _2, IntPtr _3, IntPtr _4, uint _5, int _6, IntPtr _7) => S_OK;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SinkPostDeleteItem(SinkComObject* self, uint dwFlags, IntPtr psiItem, int hrDelete, IntPtr psiNewlyCreated)
    {
        try
        {
            var src = GetShellItemPath(psiItem);
            if (!string.IsNullOrEmpty(src) && self->StateHandle != IntPtr.Zero)
            {
                var dst = psiNewlyCreated != IntPtr.Zero ? GetShellItemPath(psiNewlyCreated) : null;
                var state = (ProgressSinkState)GCHandle.FromIntPtr(self->StateHandle).Target!;
                state.Results[src] = (dst, hrDelete);
            }
        }
        catch { }
        return S_OK;
    }

    private static string? GetShellItemPath(IntPtr shellItem)
    {
        if (shellItem == IntPtr.Zero) return null;
        IntPtr psz = IntPtr.Zero;
        var vtable = *(IntPtr**)shellItem;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vtable[5])(shellItem, SIGDN_FILESYSPATH, &psz);
        if (hr < 0 || psz == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(psz); }
        finally { CoTaskMemFree(psz); }
    }

    public static Task<IReadOnlyList<BatchTrashResult>> RecycleBatchAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0)
            return Task.FromResult<IReadOnlyList<BatchTrashResult>>([]);

        var tcs = new TaskCompletionSource<IReadOnlyList<BatchTrashResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                tcs.TrySetResult(RecycleBatchOnSta(paths));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "MExplorer.IFileOperation"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static IReadOnlyList<BatchTrashResult> RecycleBatchOnSta(IReadOnlyList<string> paths)
    {
        var initHr = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED);
        var shouldUninit = initHr >= 0;
        IntPtr fileOp = IntPtr.Zero;
        SinkComObject* sink = null;
        uint cookie = 0;
        try
        {
            var clsid = CLSID_FileOperation;
            var iid = IID_IFileOperation;
            var hr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_ALL, ref iid, out fileOp);
            if (hr < 0 || fileOp == IntPtr.Zero)
                throw new IOException($"无法初始化 Windows 回收站操作组件 (0x{hr:X8})。");

            var opVtable = *(IntPtr**)fileOp;
            var flags = FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE | FOFX_ADDUNDORECORD | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOF_WANTNUKEWARNING;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)opVtable[5])(fileOp, flags);
            if (hr < 0)
                throw new IOException($"设置回收站标志失败 (0x{hr:X8})。");

            var sinkState = new ProgressSinkState();
            sink = (SinkComObject*)NativeMemory.AllocZeroed((nuint)sizeof(SinkComObject));
            sink->VTable = SinkVTable;
            sink->RefCount = 1;
            sink->StateHandle = GCHandle.ToIntPtr(GCHandle.Alloc(sinkState));

            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint*, int>)opVtable[3])(fileOp, (IntPtr)sink, &cookie);
            if (hr < 0) cookie = 0;

            var queued = new List<string>(paths.Count);
            var preErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var iidItem = IID_IShellItem;
            foreach (var rawPath in paths)
            {
                var full = Path.GetFullPath(rawPath);
                if (!File.Exists(full) && !Directory.Exists(full))
                    continue;

                var itemHr = SHCreateItemFromParsingName(full, IntPtr.Zero, ref iidItem, out var shellItem);
                if (itemHr < 0 || shellItem == IntPtr.Zero)
                {
                    preErrors[full] = $"无法访问项目 (0x{itemHr:X8})";
                    continue;
                }
                try
                {
                    // Slot 18: DeleteItem(IShellItem* psiItem, IFileOperationProgressSink* pfopsItem)
                    var delHr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)opVtable[18])(fileOp, shellItem, IntPtr.Zero);
                    if (delHr < 0)
                        preErrors[full] = $"加入回收站队列失败 (0x{delHr:X8})";
                    else
                        queued.Add(full);
                }
                finally
                {
                    ReleaseCom(shellItem);
                }
            }

            int performHr = S_OK;
            int aborted = 0;
            if (queued.Count > 0)
            {
                // Slot 21: PerformOperations()
                performHr = ((delegate* unmanaged[Stdcall]<IntPtr, int>)opVtable[21])(fileOp);
                // Slot 22: GetAnyOperationsAborted(BOOL* pfAnyOperationsAborted)
                ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)opVtable[22])(fileOp, &aborted);
            }

            if (cookie != 0)
            {
                ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)opVtable[4])(fileOp, cookie);
                cookie = 0;
            }

            var results = new List<BatchTrashResult>(paths.Count);
            foreach (var rawPath in paths)
            {
                var full = Path.GetFullPath(rawPath);
                if (preErrors.TryGetValue(full, out var preErr))
                {
                    results.Add(new BatchTrashResult(rawPath, null, preErr));
                    continue;
                }
                if (sinkState.Results.TryGetValue(full, out var entry))
                {
                    if (entry.Hr >= 0)
                        results.Add(new BatchTrashResult(rawPath, entry.TrashPath, null));
                    else
                        results.Add(new BatchTrashResult(rawPath, null, $"移入回收站失败 (0x{entry.Hr:X8})"));
                    continue;
                }
                if (!File.Exists(full) && !Directory.Exists(full))
                {
                    results.Add(new BatchTrashResult(rawPath, null, null));
                }
                else
                {
                    var err = aborted != 0
                        ? "回收站操作已取消。"
                        : $"移入回收站失败 (0x{performHr:X8})。";
                    results.Add(new BatchTrashResult(rawPath, null, err));
                }
            }
            return results;
        }
        finally
        {
            if (fileOp != IntPtr.Zero)
            {
                if (cookie != 0)
                {
                    var opVtable = *(IntPtr**)fileOp;
                    ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)opVtable[4])(fileOp, cookie);
                }
                ReleaseCom(fileOp);
            }
            if (sink != null)
                ReleaseCom((IntPtr)sink);
            if (shouldUninit)
                CoUninitialize();
        }
    }

    /// <summary>
    /// Fast parallel permanent deletion for large Windows directory trees.
    /// Avoids single-threaded FileInfo enumeration and clears read-only flags before unlink.
    /// </summary>
    public static void DeleteTreeFast(string rootDirectory)
    {
        if (!Directory.Exists(rootDirectory)) return;

        // If root itself is a reparse point / symlink / junction, remove only the link.
        if ((File.GetAttributes(rootDirectory) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(rootDirectory, recursive: false);
            return;
        }

        var dirsBottomUp = new List<string>(64);
        var filesToDelete = new ConcurrentBag<string>();
        var frontier = new ConcurrentQueue<string>();
        frontier.Enqueue(rootDirectory);

        var enumOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
            BufferSize = 64 * 1024
        };

        var dirLevels = new List<List<string>> { new() { rootDirectory } };
        while (true)
        {
            var currentLevel = dirLevels[^1];
            var nextLevel = new ConcurrentBag<string>();
            Parallel.ForEach(currentLevel, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) }, dir =>
            {
                var enumerable = new FileSystemEnumerable<(string Path, bool IsDir, bool IsReparse, bool IsReadOnly)>(
                    dir,
                    (ref FileSystemEntry e) => (e.ToFullPath(), e.IsDirectory, (e.Attributes & FileAttributes.ReparsePoint) != 0, (e.Attributes & FileAttributes.ReadOnly) != 0),
                    enumOptions);
                foreach (var item in enumerable)
                {
                    if (item.IsDir && !item.IsReparse)
                    {
                        nextLevel.Add(item.Path);
                    }
                    else if (item.IsDir && item.IsReparse)
                    {
                        Directory.Delete(item.Path, recursive: false);
                    }
                    else
                    {
                        if (item.IsReadOnly)
                        {
                            try { File.SetAttributes(item.Path, FileAttributes.Normal); } catch { }
                        }
                        File.Delete(item.Path);
                    }
                }
            });
            if (nextLevel.IsEmpty) break;
            dirLevels.Add(new List<string>(nextLevel));
        }

        // Remove directories bottom-up so every parent is empty when deleted.
        for (var level = dirLevels.Count - 1; level >= 0; level--)
        {
            var batch = dirLevels[level];
            if (batch.Count >= 8)
            {
                Parallel.ForEach(batch, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) }, RemoveDir);
            }
            else
            {
                foreach (var dir in batch) RemoveDir(dir);
            }
        }
    }

    private static void RemoveDir(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: false);
        }
        catch (UnauthorizedAccessException)
        {
            try { File.SetAttributes(dir, FileAttributes.Normal); } catch { }
            Directory.Delete(dir, recursive: false);
        }
    }

    private static void ReleaseCom(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)ptr)[2])(ptr);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, out IntPtr ppv);
}
