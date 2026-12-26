using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using MacExplorer.Services.Search;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Pure Win32 WM_COPYDATA IPC client for voidtools Everything 1.4 and 1.5a.
/// Zero external DLL dependency; uses a single hidden HWND_MESSAGE worker thread.
/// </summary>
internal static class WindowsEverythingIpcNative
{
    private const uint WM_USER = 0x0400;
    private const uint WM_COPYDATA = 0x004A;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_CLOSE = 0x0010;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private const uint EVERYTHING_IPC_GET_MAJOR_VERSION = 0;
    private const uint EVERYTHING_IPC_GET_MINOR_VERSION = 1;
    private const uint EVERYTHING_IPC_GET_REVISION = 2;
    private const uint EVERYTHING_IPC_IS_DB_LOADED = 401;

    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private const string MessageWindowClassName = "MExplorerEverythingIpcWindow";

    private static readonly (string WindowClass, string InstanceName)[] CandidateClasses =
    [
        ("EVERYTHING_TASKBAR_NOTIFICATION", ""),
        ("EVERYTHING_TASKBAR_NOTIFICATION_(1.5a)", "1.5a")
    ];

    private static readonly object LifecycleGate = new();
    private static readonly object RequestGate = new();
    private static readonly ConcurrentDictionary<uint, (IntPtr ExpectedSender, TaskCompletionSource<byte[]?> Tcs)> PendingReplies = new();

    private static Thread? _messageThread;
    private static IntPtr _messageHwnd;
    private static uint _messageThreadId;
    private static TaskCompletionSource<bool>? _windowReady;
    private static bool _shuttingDown;

    private static IntPtr FindEverythingWindow(out string instanceName)
    {
        foreach (var (cls, inst) in CandidateClasses)
        {
            var hwnd = FindWindowW(cls, null);
            if (hwnd != IntPtr.Zero)
            {
                instanceName = inst;
                return hwnd;
            }
        }
        instanceName = string.Empty;
        return IntPtr.Zero;
    }

    public static ExternalIndexProbeResult Probe(bool probeFolderSizes)
    {
        if (!OperatingSystem.IsWindows())
            return new ExternalIndexProbeResult(false, UnavailableReason: "Windows only");

        var hwnd = FindEverythingWindow(out var instanceName);
        if (hwnd == IntPtr.Zero)
            return new ExternalIndexProbeResult(false, UnavailableReason: MacExplorer.Services.Impl.LocalizationText.Get("search.backend.reason.no_everything"));

        if (SendMessageTimeoutW(hwnd, WM_USER, new IntPtr(EVERYTHING_IPC_IS_DB_LOADED), IntPtr.Zero, SMTO_ABORTIFHUNG, 500, out var dbLoaded) == IntPtr.Zero)
            return new ExternalIndexProbeResult(false, UnavailableReason: MacExplorer.Services.Impl.LocalizationText.Get("search.backend.reason.everything_timeout"));

        if (dbLoaded == IntPtr.Zero)
            return new ExternalIndexProbeResult(false, UnavailableReason: MacExplorer.Services.Impl.LocalizationText.Get("search.backend.reason.everything_loading"));

        var major = QueryUint(hwnd, EVERYTHING_IPC_GET_MAJOR_VERSION);
        var minor = QueryUint(hwnd, EVERYTHING_IPC_GET_MINOR_VERSION);
        var rev = QueryUint(hwnd, EVERYTHING_IPC_GET_REVISION);
        var version = major > 0 ? $"{major}.{minor}.{rev}" : null;

        var supportsFolderSizes = probeFolderSizes && ProbeFolderSizeSupport(hwnd);
        return new ExternalIndexProbeResult(
            IsAvailable: true,
            Version: version,
            InstanceName: string.IsNullOrEmpty(instanceName) ? null : instanceName,
            SupportsFolderSizes: supportsFolderSizes);
    }

    private static bool ProbeFolderSizeSupport(IntPtr everythingHwnd)
    {
        try
        {
            var list = SendQuerySync(
                everythingHwnd,
                "folder: C:\\",
                maxResults: 5,
                EverythingIpcPayloadParser.RequestSize | EverythingIpcPayloadParser.RequestAttributes,
                timeoutMs: 800);
            if (list == null || list.Items.Count == 0)
                return false;
            return list.Items.Any(i => i.IsDirectory && i.HasKnownSize);
        }
        catch
        {
            return false;
        }
    }

    public static Task<EverythingIpcPayloadParser.ParsedList?> QueryAsync(
        string everythingQuery,
        uint maxResults,
        uint requestFlags,
        int timeoutMs,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var hwnd = FindEverythingWindow(out _);
            if (hwnd == IntPtr.Zero)
                return null;
            return SendQuerySync(hwnd, everythingQuery, maxResults, requestFlags, timeoutMs);
        }, ct);
    }

    public static void Shutdown()
    {
        IntPtr hwnd;
        lock (LifecycleGate)
        {
            _shuttingDown = true;
            hwnd = _messageHwnd;
            _messageHwnd = IntPtr.Zero;
        }

        if (hwnd != IntPtr.Zero)
            PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

        foreach (var kv in PendingReplies)
        {
            if (PendingReplies.TryRemove(kv.Key, out var pending))
                pending.Tcs.TrySetResult(null);
        }
    }

    private static uint QueryUint(IntPtr hwnd, uint command)
    {
        var ok = SendMessageTimeoutW(hwnd, WM_USER, new IntPtr(command), IntPtr.Zero, SMTO_ABORTIFHUNG, 500, out var result);
        return ok == IntPtr.Zero ? 0 : unchecked((uint)result.ToInt64());
    }

    private static EverythingIpcPayloadParser.ParsedList? SendQuerySync(
        IntPtr everythingHwnd,
        string searchQuery,
        uint maxResults,
        uint requestFlags,
        int timeoutMs)
    {
        lock (RequestGate)
        {
            var replyHwnd = EnsureMessageWindow();
            if (replyHwnd == IntPtr.Zero)
                return null;

            var tcs = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            uint tag;
            do
            {
                tag = unchecked((uint)RandomNumberGenerator.GetInt32(1, int.MaxValue));
            }
            while (!PendingReplies.TryAdd(tag, (everythingHwnd, tcs)));
            try
            {
                var payload = EverythingIpcPayloadParser.BuildQuery2WPayload(
                    replyHwndLow32: unchecked((uint)replyHwnd.ToInt64()),
                    replyCopyDataMessage: tag,
                    searchFlags: 0,
                    offset: 0,
                    maxResults: maxResults,
                    requestFlags: requestFlags,
                    sortType: EverythingIpcPayloadParser.SortNameAscending,
                    searchQuery: searchQuery);

                unsafe
                {
                    fixed (byte* ptr = payload)
                    {
                        var cds = new COPYDATASTRUCT
                        {
                            dwData = new IntPtr(EverythingIpcPayloadParser.CopyDataQuery2W),
                            cbData = payload.Length,
                            lpData = new IntPtr(ptr)
                        };
                        var sent = SendMessageTimeoutW(
                            everythingHwnd,
                            WM_COPYDATA,
                            replyHwnd,
                            new IntPtr(&cds),
                            SMTO_ABORTIFHUNG,
                            (uint)Math.Max(500, timeoutMs),
                            out _);
                        if (sent == IntPtr.Zero)
                            return null;
                    }
                }

                if (!tcs.Task.Wait(timeoutMs))
                    return null;
                var replyBytes = tcs.Task.Result;
                if (replyBytes == null || replyBytes.Length == 0)
                    return null;

                return EverythingIpcPayloadParser.ParseList2(replyBytes, (int)Math.Min(maxResults, 10_000));
            }
            finally
            {
                PendingReplies.TryRemove(tag, out _);
            }
        }
    }

    private static IntPtr EnsureMessageWindow()
    {
        lock (LifecycleGate)
        {
            if (_shuttingDown)
                return IntPtr.Zero;
            if (_messageHwnd != IntPtr.Zero)
                return _messageHwnd;

            _windowReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _messageThread = new Thread(MessageLoop)
            {
                IsBackground = true,
                Name = "EverythingIpcWindow"
            };
            _messageThread.Start();
            var ready = _windowReady;
            if (!ready.Task.Wait(2000) || !ready.Task.Result)
                return IntPtr.Zero;
            return _messageHwnd;
        }
    }

    private static void MessageLoop()
    {
        _messageThreadId = GetCurrentThreadId();
        var hInstance = GetModuleHandleW(null);
        unsafe
        {
            var wndProc = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&WindowProc;
            fixed (char* className = MessageWindowClassName)
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = new IntPtr(wndProc),
                    hInstance = hInstance,
                    lpszClassName = new IntPtr(className)
                };
                RegisterClassExW(ref wc);

                var hwnd = CreateWindowExW(
                    0,
                    MessageWindowClassName,
                    string.Empty,
                    0,
                    0, 0, 0, 0,
                    HWND_MESSAGE,
                    IntPtr.Zero,
                    hInstance,
                    IntPtr.Zero);

                lock (LifecycleGate)
                {
                    _messageHwnd = hwnd;
                    _windowReady?.TrySetResult(hwnd != IntPtr.Zero);
                }

                if (hwnd == IntPtr.Zero)
                    return;

                while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
        }

        lock (LifecycleGate)
            _messageHwnd = IntPtr.Zero;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_COPYDATA && lParam != IntPtr.Zero)
        {
            var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
            var tag = unchecked((uint)cds.dwData.ToInt64());
            if (cds.cbData > 0 && cds.cbData <= 64 * 1024 * 1024 && cds.lpData != IntPtr.Zero
                && PendingReplies.TryGetValue(tag, out var pending)
                && wParam == pending.ExpectedSender
                && PendingReplies.TryRemove(tag, out pending))
            {
                var copy = new byte[cds.cbData];
                Marshal.Copy(cds.lpData, copy, 0, cds.cbData);
                pending.Tcs.TrySetResult(copy);
                return new IntPtr(1);
            }
        }
        else if (msg == WM_CLOSE)
        {
            DestroyWindow(hwnd);
            PostQuitMessage(0);
            return IntPtr.Zero;
        }
        else if (msg == WM_QUIT)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
