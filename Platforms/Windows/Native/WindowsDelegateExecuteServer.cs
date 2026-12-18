#if WINDOWS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using MacExplorer.Platforms.Windows.Services;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Out-of-process COM LocalServer32 implementing IClassFactory + IExecuteCommand +
/// IObjectWithSelection + IInitializeCommand so Windows Shell calls like
/// SHOpenFolderAndSelectItems ("打开文件所在位置" in Chrome / WeChat / Shortcuts / Task Manager)
/// deliver the EXACT selected file paths directly to MExplorer instead of stripping them to the folder.
/// </summary>
internal sealed unsafe class WindowsDelegateExecuteServer : IDisposable
{
    public const string DelegateExecuteCliArgument = "--delegate-execute";
    public const string ClsidString = "{8F4B9A21-7D3E-4C12-9A58-3E2B1F6C0D4E}";
    public static readonly Guid Clsid = new(ClsidString);

    private static readonly Guid IidIClassFactory = new("00000001-0000-0000-C000-000000000046");
    private static readonly Guid IidIExecuteCommand = new("7F9185B0-CB92-43C5-80A9-92277A4F7B54");
    private static readonly Guid IidIObjectWithSelection = new("1C9CD5BB-98E9-4491-A60F-31AACC72B83C");
    private static readonly Guid IidIInitializeCommand = new("85075ACF-231F-40EA-9610-D26B7B98F670");

    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private const uint CLSCTX_LOCAL_SERVER = 4;
    private const uint REGCLS_MULTIPLEUSE = 1;
    private const uint SIGDN_FILESYSPATH = 0x80058000;
    private const uint SIGDN_DESKTOPABSOLUTEPARSING = 0x80028000;
    private const int S_OK = 0;
    private const int E_NOINTERFACE = unchecked((int)0x80004002);
    private const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);

    private readonly Action<IReadOnlyList<string>, string?> _onExecute;
    private readonly DelegateExecuteComWrappers _wrappers = new();
    private uint _registrationCookie;
    private IntPtr _factoryComPtr;
    private bool _disposed;

    public WindowsDelegateExecuteServer(Action<IReadOnlyList<string>, string?> onExecute)
    {
        _onExecute = onExecute ?? throw new ArgumentNullException(nameof(onExecute));
    }

    public bool IsRegistered => _registrationCookie != 0;

    public bool Register()
    {
        if (_disposed || _registrationCookie != 0)
            return _registrationCookie != 0;

        try
        {
            CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED);
            var factory = new CommandClassFactory(_wrappers, _onExecute);
            _factoryComPtr = _wrappers.GetOrCreateComInterfaceForObject(factory, CreateComInterfaceFlags.None);
            var clsid = Clsid;
            var hr = CoRegisterClassObject(ref clsid, _factoryComPtr, CLSCTX_LOCAL_SERVER, REGCLS_MULTIPLEUSE, out var cookie);
            if (hr >= 0)
            {
                _registrationCookie = cookie;
                return true;
            }
            if (_factoryComPtr != IntPtr.Zero)
            {
                Marshal.Release(_factoryComPtr);
                _factoryComPtr = IntPtr.Zero;
            }
        }
        catch { }

        return false;
    }

    public void Unregister()
    {
        if (_registrationCookie != 0)
        {
            try { CoRevokeClassObject(_registrationCookie); } catch { }
            _registrationCookie = 0;
        }
        if (_factoryComPtr != IntPtr.Zero)
        {
            try { Marshal.Release(_factoryComPtr); } catch { }
            _factoryComPtr = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unregister();
    }

    /// <summary>
    /// Standalone entry point when Windows COM launches "MExplorer.exe --delegate-execute"
    /// while no main MExplorer process is currently running.
    /// </summary>
    public static int RunStandaloneServer()
    {
        var executed = new ManualResetEventSlim(false);
        var currentThreadId = GetCurrentThreadId();
        using var server = new WindowsDelegateExecuteServer((paths, directory) =>
        {
            try
            {
                DispatchPathsToMExplorer(paths, directory);
            }
            finally
            {
                executed.Set();
                PostThreadMessageW(currentThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
        });

        if (!server.Register())
            return 1;

        // Safety timer so an orphaned COM activation never lingers in the background.
        using var timeout = new Timer(_ =>
        {
            if (!executed.IsSet)
                PostThreadMessageW(currentThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }, null, TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        server.Unregister();
        return 0;
    }

    internal static void DispatchPathsToMExplorer(IReadOnlyList<string> paths, string? directory)
    {
        var args = BuildLaunchArgs(paths, directory);
        if (args.Length == 1 && WindowsDefaultAppService.IsVirtualShellTarget(args[0]))
        {
            WindowsDefaultAppService.TryForwardVirtualShellArgument(args);
            return;
        }

        if (WindowsSingleInstanceBridge.TryForwardToRunningInstance(args))
            return;

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return;

        try
        {
            var psi = new ProcessStartInfo(exePath) { UseShellExecute = false };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);
            Process.Start(psi);
        }
        catch { }
    }

    internal static string[] BuildLaunchArgs(IReadOnlyList<string> paths, string? directory)
    {
        if (paths.Count > 0)
        {
            var first = paths[0];
            if (WindowsDefaultAppService.IsHomeShellTarget(first))
                return [first];
            if (WindowsDefaultAppService.IsVirtualShellTarget(first))
                return [first];

            if (File.Exists(first))
                return ["/select", Path.GetFullPath(first)];

            if (Directory.Exists(first))
            {
                // If Windows Shell set a different parent directory (e.g. SHOpenFolderAndSelectItems
                // targeting a folder inside its parent), select the folder in its parent; otherwise open it.
                var full = Path.GetFullPath(first);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    var parent = Path.GetDirectoryName(full);
                    if (!string.IsNullOrEmpty(parent)
                        && string.Equals(
                            Path.TrimEndingDirectorySeparator(parent),
                            Path.TrimEndingDirectorySeparator(directory),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return ["/select", full];
                    }
                }
                return [full];
            }
        }

        if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            return [Path.GetFullPath(directory)];

        return [];
    }

    private sealed class CommandClassFactory
    {
        public DelegateExecuteComWrappers Wrappers { get; }
        public Action<IReadOnlyList<string>, string?> OnExecute { get; }

        public CommandClassFactory(DelegateExecuteComWrappers wrappers, Action<IReadOnlyList<string>, string?> onExecute)
        {
            Wrappers = wrappers;
            OnExecute = onExecute;
        }
    }

    private sealed class ExecuteCommandInstance
    {
        public Action<IReadOnlyList<string>, string?> OnExecute { get; }
        public List<string> SelectedPaths { get; } = new();
        public string? Directory { get; set; }
        public string? Parameters { get; set; }

        public ExecuteCommandInstance(Action<IReadOnlyList<string>, string?> onExecute)
        {
            OnExecute = onExecute;
        }
    }

    private sealed class DelegateExecuteComWrappers : ComWrappers
    {
        private static readonly ComInterfaceEntry* s_factoryEntries;
        private static readonly ComInterfaceEntry* s_commandEntries;

        static DelegateExecuteComWrappers()
        {
            GetIUnknownImpl(out var fpQueryInterface, out var fpAddRef, out var fpRelease);

            // IClassFactory vtable (5 slots)
            var factoryVtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(DelegateExecuteComWrappers), sizeof(IntPtr) * 5);
            factoryVtbl[0] = fpQueryInterface;
            factoryVtbl[1] = fpAddRef;
            factoryVtbl[2] = fpRelease;
            factoryVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)&FactoryCreateInstance;
            factoryVtbl[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&FactoryLockServer;

            s_factoryEntries = (ComInterfaceEntry*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(DelegateExecuteComWrappers), sizeof(ComInterfaceEntry));
            s_factoryEntries[0] = new ComInterfaceEntry { IID = IidIClassFactory, Vtable = (IntPtr)factoryVtbl };

            // IExecuteCommand vtable (10 slots)
            var execVtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(DelegateExecuteComWrappers), sizeof(IntPtr) * 10);
            execVtbl[0] = fpQueryInterface;
            execVtbl[1] = fpAddRef;
            execVtbl[2] = fpRelease;
            execVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, int>)&ExecSetKeyState;
            execVtbl[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&ExecSetParameters;
            execVtbl[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, long, int>)&ExecSetPosition;
            execVtbl[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&ExecSetShowWindow;
            execVtbl[7] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&ExecSetNoShowUI;
            execVtbl[8] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&ExecSetDirectory;
            execVtbl[9] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&ExecExecute;

            // IObjectWithSelection vtable (5 slots)
            var selVtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(DelegateExecuteComWrappers), sizeof(IntPtr) * 5);
            selVtbl[0] = fpQueryInterface;
            selVtbl[1] = fpAddRef;
            selVtbl[2] = fpRelease;
            selVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&SelSetSelection;
            selVtbl[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)&SelGetSelection;

            // IInitializeCommand vtable (4 slots)
            var initVtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(DelegateExecuteComWrappers), sizeof(IntPtr) * 4);
            initVtbl[0] = fpQueryInterface;
            initVtbl[1] = fpAddRef;
            initVtbl[2] = fpRelease;
            initVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)&InitInitialize;

            s_commandEntries = (ComInterfaceEntry*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(DelegateExecuteComWrappers), sizeof(ComInterfaceEntry) * 3);
            s_commandEntries[0] = new ComInterfaceEntry { IID = IidIExecuteCommand, Vtable = (IntPtr)execVtbl };
            s_commandEntries[1] = new ComInterfaceEntry { IID = IidIObjectWithSelection, Vtable = (IntPtr)selVtbl };
            s_commandEntries[2] = new ComInterfaceEntry { IID = IidIInitializeCommand, Vtable = (IntPtr)initVtbl };
        }

        protected override ComInterfaceEntry* ComputeVtables(object obj, CreateComInterfaceFlags flags, out int count)
        {
            if (obj is CommandClassFactory)
            {
                count = 1;
                return s_factoryEntries;
            }
            if (obj is ExecuteCommandInstance)
            {
                count = 3;
                return s_commandEntries;
            }
            count = 0;
            return null;
        }

        protected override object? CreateObject(IntPtr externalComObject, CreateObjectFlags flags) => null;
        protected override void ReleaseObjects(System.Collections.IEnumerable objects) { }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int FactoryCreateInstance(IntPtr thisPtr, IntPtr pUnkOuter, Guid* riid, IntPtr* ppvObject)
        {
            if (ppvObject == null) return unchecked((int)0x80004003);
            *ppvObject = IntPtr.Zero;
            if (pUnkOuter != IntPtr.Zero) return CLASS_E_NOAGGREGATION;

            try
            {
                var factory = ComInterfaceDispatch.GetInstance<CommandClassFactory>((ComInterfaceDispatch*)thisPtr);
                var instance = new ExecuteCommandInstance(factory.OnExecute);
                var comPtr = factory.Wrappers.GetOrCreateComInterfaceForObject(instance, CreateComInterfaceFlags.None);
                try
                {
                    var hr = Marshal.QueryInterface(comPtr, *riid, out var target);
                    if (hr < 0) return hr;
                    *ppvObject = target;
                    return S_OK;
                }
                finally
                {
                    Marshal.Release(comPtr);
                }
            }
            catch
            {
                return unchecked((int)0x80004005);
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int FactoryLockServer(IntPtr thisPtr, int fLock) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int ExecSetKeyState(IntPtr thisPtr, uint grfKeyState) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int ExecSetParameters(IntPtr thisPtr, IntPtr pszParameters)
        {
            try
            {
                var cmd = ComInterfaceDispatch.GetInstance<ExecuteCommandInstance>((ComInterfaceDispatch*)thisPtr);
                cmd.Parameters = pszParameters != IntPtr.Zero ? Marshal.PtrToStringUni(pszParameters) : null;
            }
            catch { }
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int ExecSetPosition(IntPtr thisPtr, long pt) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int ExecSetShowWindow(IntPtr thisPtr, int nShow) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int ExecSetNoShowUI(IntPtr thisPtr, int fNoShowUI) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int ExecSetDirectory(IntPtr thisPtr, IntPtr pszDirectory)
        {
            try
            {
                var cmd = ComInterfaceDispatch.GetInstance<ExecuteCommandInstance>((ComInterfaceDispatch*)thisPtr);
                cmd.Directory = pszDirectory != IntPtr.Zero ? Marshal.PtrToStringUni(pszDirectory) : null;
            }
            catch { }
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int ExecExecute(IntPtr thisPtr)
        {
            try
            {
                var cmd = ComInterfaceDispatch.GetInstance<ExecuteCommandInstance>((ComInterfaceDispatch*)thisPtr);
                cmd.OnExecute(cmd.SelectedPaths.ToArray(), cmd.Directory);
                return S_OK;
            }
            catch
            {
                return unchecked((int)0x80004005);
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int SelSetSelection(IntPtr thisPtr, IntPtr psia)
        {
            try
            {
                var cmd = ComInterfaceDispatch.GetInstance<ExecuteCommandInstance>((ComInterfaceDispatch*)thisPtr);
                cmd.SelectedPaths.Clear();
                if (psia == IntPtr.Zero)
                    return S_OK;

                var vtbl = *(IntPtr**)psia;
                var getCount = (delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)vtbl[7];
                var getItemAt = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)vtbl[8];
                if (getCount(psia, out var count) < 0 || count == 0)
                    return S_OK;

                for (uint i = 0; i < count; i++)
                {
                    if (getItemAt(psia, i, out var item) < 0 || item == IntPtr.Zero)
                        continue;
                    try
                    {
                        var path = ReadShellItemPath(item);
                        if (!string.IsNullOrWhiteSpace(path))
                            cmd.SelectedPaths.Add(path);
                    }
                    finally
                    {
                        Marshal.Release(item);
                    }
                }
            }
            catch { }
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int SelGetSelection(IntPtr thisPtr, Guid* riid, IntPtr* ppv)
        {
            if (ppv != null) *ppv = IntPtr.Zero;
            return E_NOINTERFACE;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int InitInitialize(IntPtr thisPtr, IntPtr pszCommandName, IntPtr ppb) => S_OK;

        private static string? ReadShellItemPath(IntPtr shellItem)
        {
            var vtbl = *(IntPtr**)shellItem;
            var getDisplayName = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)vtbl[5];

            if (getDisplayName(shellItem, SIGDN_FILESYSPATH, out var ptr) >= 0 && ptr != IntPtr.Zero)
            {
                try { return Marshal.PtrToStringUni(ptr); }
                finally { Marshal.FreeCoTaskMem(ptr); }
            }

            if (getDisplayName(shellItem, SIGDN_DESKTOPABSOLUTEPARSING, out ptr) >= 0 && ptr != IntPtr.Zero)
            {
                try { return Marshal.PtrToStringUni(ptr); }
                finally { Marshal.FreeCoTaskMem(ptr); }
            }

            return null;
        }
    }

    private const uint WM_QUIT = 0x0012;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern int CoRegisterClassObject(ref Guid rclsid, IntPtr pUnk, uint dwClsContext, uint flags, out uint lpdwRegister);

    [DllImport("ole32.dll")]
    private static extern int CoRevokeClassObject(uint dwRegister);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
#endif
