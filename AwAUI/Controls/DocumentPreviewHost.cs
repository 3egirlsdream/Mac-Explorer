using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls;

internal interface IMacDocumentPreviewNativeAdapter
{
    bool IsSupported { get; }
    IntPtr Create(AwDocumentPreviewHost.KeyCallback callback, bool navigationKeys);
    int Load(IntPtr view, string path, bool isPdf);
    void Navigate(IntPtr view, int page, string text);
    void SetOccluded(IntPtr view, bool occluded);
    void ApplyAppearance(
        IntPtr view,
        bool dark,
        double cornerRadius,
        bool hasBottomCorners,
        double bottomCornerRadius,
        bool roundBottomLeft,
        bool roundBottomRight,
        double scrollbarWidth,
        uint thumb,
        uint hover,
        uint pressed);
    void RestoreFocus(IntPtr view, IntPtr ownerRootView);
    void Clear(IntPtr view);
    void Destroy(IntPtr view);
}

/// <summary>
/// Native macOS PDFKit (isPdf: true) / QLPreviewView (isPdf: false) document preview hosted inside
/// AwAUI's NativeViewHost reusing libMacExplorerNativeDrag.dylib with synchronized 8px scrollbar theming,
/// appearance updates, bottom corner masking, locked-PDF detection, key forwarding, and reload-on-prop-change.
/// </summary>
public sealed class AwDocumentPreviewHost : global::AwAUI.UI.Component, IDisposable
{
    private const string Library = "libMacExplorerNativeDrag.dylib";
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    private const uint LightScrollThumb = AppScrollBarTheme.LightIdleArgb;
    private const uint LightScrollHover = AppScrollBarTheme.LightHoverArgb;
    private const uint LightScrollPressed = AppScrollBarTheme.LightPressedArgb;
    private const uint DarkScrollThumb = AppScrollBarTheme.DarkIdleArgb;
    private const uint DarkScrollHover = AppScrollBarTheme.DarkHoverArgb;
    private const uint DarkScrollPressed = AppScrollBarTheme.DarkPressedArgb;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void KeyCallback(ushort keyCode);

    private readonly IMacDocumentPreviewNativeAdapter _nativeAdapter;
    private readonly Func<IntPtr>? _ownerNativeViewProvider;
    private readonly Func<bool>? _isUiThreadOverride;
    private readonly Action<Action>? _uiDispatcherOverride;

    private string _path;
    private bool _isPdf;
    private bool _navigationKeys;
    private volatile bool _occluded;
    private bool _hasExplicitOccluded;
    private bool _squareCorners;
    private double _cornerRadius = 10;
    private double _bottomCornerRadius;
    private bool _roundBottomLeft = true;
    private bool _roundBottomRight = true;
    private bool _hasBottomCorners;
    private Action<ushort>? _onKey;
    private Action<int>? _onLoadResult;

    private readonly KeyCallback _callback;
    private IntPtr _nsView;
    private IntPtr _cachedOwnerNativeView;
    private bool? _appliedOccluded;
    private string? _loadedPath;
    private bool _loadedIsPdf;
    private int _loadResult = -1;
    private bool _themeAtBuild;
    private volatile bool _disposed;
    private (int Page, string Text)? _pendingNavigate;
#if WINDOWS
    private WindowsPdfPages? _pdfPages;
#endif

    public int LoadResult => _loadResult;
    internal string FilePathForTest => _path;
    internal bool IsPdfForTest => _isPdf;
    internal bool IsOccludedForTest => _occluded;
    internal IntPtr NativeViewForTest => _nsView;
    internal (int Page, string Text)? PendingNavigateForTest => _pendingNavigate;
    internal void AdoptPropsForTest(AwDocumentPreviewHost next) => AdoptProps(next);
    internal bool CanAdoptPropsForTest(AwDocumentPreviewHost next) => CanAdoptProps(next);
    internal bool PropsEqualForTest(AwDocumentPreviewHost next) => PropsEqual(next);
    internal Node BuildForTest() => Build();
    internal void MountForTest() => OnMount();
    internal void UnmountForTest() => OnUnmount();
    internal Action<AwDocumentPreviewHost, bool>? OnBindingChanged { get; init; }

    protected override void OnMount()
    {
        base.OnMount();
        CaptureOwnerNativeViewHandle();
        OnBindingChanged?.Invoke(this, true);
    }

    public bool NavigationKeys
    {
        get => _navigationKeys;
        set => _navigationKeys = value;
    }

    public bool IsOccluded
    {
        get => _occluded;
        set => SetOccluded(value);
    }

    // The inline panel owns its viewport height and can be shorter than the standalone preview.
    internal bool FitPanelHeight { get; set; }

    public bool SquareCorners
    {
        get => _squareCorners;
        set => _squareCorners = value;
    }

    public double CornerRadius
    {
        get => _cornerRadius;
        set => _cornerRadius = value;
    }

    public bool RoundBottomLeft
    {
        get => _roundBottomLeft;
        set { _roundBottomLeft = value; _hasBottomCorners = true; }
    }

    public bool RoundBottomRight
    {
        get => _roundBottomRight;
        set { _roundBottomRight = value; _hasBottomCorners = true; }
    }

    public double BottomCornerRadius
    {
        get => _bottomCornerRadius;
        set { _bottomCornerRadius = value; _hasBottomCorners = true; }
    }

    public Action<int>? OnLoadResult
    {
        get => _onLoadResult;
        set => _onLoadResult = value;
    }

    public AwDocumentPreviewHost(string path, bool isPdf, Action<ushort>? onKey = null)
        : this(
            path,
            isPdf,
            onKey,
            nativeAdapter: null,
            ownerNativeViewProvider: null,
            isUiThread: null,
            uiDispatcher: null)
    {
    }

    internal AwDocumentPreviewHost(
        string path,
        bool isPdf,
        Action<ushort>? onKey,
        IMacDocumentPreviewNativeAdapter? nativeAdapter,
        Func<IntPtr>? ownerNativeViewProvider = null,
        Func<bool>? isUiThread = null,
        Action<Action>? uiDispatcher = null)
    {
        _path = path;
        _isPdf = isPdf;
        _navigationKeys = true;
        _themeAtBuild = ThemeStylesheet.IsDark;
        _onKey = onKey;
        _nativeAdapter = nativeAdapter ?? DefaultMacDocumentPreviewNativeAdapter.Instance;
        _ownerNativeViewProvider = ownerNativeViewProvider;
        _isUiThreadOverride = isUiThread;
        _uiDispatcherOverride = uiDispatcher;
        _callback = code => PostToUi(() =>
        {
            if (!_disposed && !_occluded && _nsView != IntPtr.Zero)
                _onKey?.Invoke(code);
        });
    }

    public void SetOccluded(bool occluded)
    {
        if (_disposed) return;

        _hasExplicitOccluded = true;
        _occluded = occluded;
        Interlocked.MemoryBarrier();

        if (_nsView == IntPtr.Zero)
            return;

        if (IsOnUiThread())
        {
            ApplyOcclusionOnUiThread();
            return;
        }

        PostToUi(ApplyOcclusionOnUiThread);
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is AwDocumentPreviewHost && !_disposed;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not AwDocumentPreviewHost next) return false;
        return string.Equals(_path, next._path, StringComparison.Ordinal)
               && _isPdf == next._isPdf
               && _navigationKeys == next._navigationKeys
               && (!next._hasExplicitOccluded || _occluded == next._occluded)
               && FitPanelHeight == next.FitPanelHeight
               && _squareCorners == next._squareCorners
               && Math.Abs(_cornerRadius - next._cornerRadius) < 0.1
               && _hasBottomCorners == next._hasBottomCorners
               && Math.Abs(_bottomCornerRadius - next._bottomCornerRadius) < 0.1
               && _roundBottomLeft == next._roundBottomLeft
               && _roundBottomRight == next._roundBottomRight
               && _themeAtBuild == next._themeAtBuild;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (_disposed || other is not AwDocumentPreviewHost next) return;
        var sourceChanged = !string.Equals(_path, next._path, StringComparison.Ordinal)
                            || _isPdf != next._isPdf;
        _path = next._path;
        _isPdf = next._isPdf;
        _navigationKeys = next._navigationKeys;
        FitPanelHeight = next.FitPanelHeight;
        _squareCorners = next._squareCorners;
        _cornerRadius = next._cornerRadius;
        _hasBottomCorners = next._hasBottomCorners;
        _bottomCornerRadius = next._bottomCornerRadius;
        _roundBottomLeft = next._roundBottomLeft;
        _roundBottomRight = next._roundBottomRight;
        _themeAtBuild = next._themeAtBuild;
        _onKey = next._onKey;
        _onLoadResult = next._onLoadResult;

        if (next._hasExplicitOccluded)
        {
            _hasExplicitOccluded = true;
            _occluded = next._occluded;
            Interlocked.MemoryBarrier();
        }

        if (sourceChanged)
        {
            _pendingNavigate = null;
#if WINDOWS
            if (!_isPdf || (_pdfPages != null && !string.Equals(_pdfPages.FilePath, _path, StringComparison.Ordinal)))
                _pdfPages = null;
#endif
        }

        if (_nsView != IntPtr.Zero)
        {
            if (sourceChanged)
                LoadCurrentDocument();
            ApplyAppearance();
            ApplyOcclusionOnUiThread();
        }
        if (sourceChanged && IsMounted) Invalidate();
    }

    public void NavigateTo(int page, string text = "")
    {
        if (_disposed) return;
        var query = text ?? string.Empty;
#if WINDOWS
        if (_isPdf)
        {
            if (_pdfPages != null)
            {
                _pendingNavigate = null;
                _pdfPages.NavigateTo(page, query);
            }
            else
            {
                _pendingNavigate = (page, query);
            }
            return;
        }
#endif
        if (_nativeAdapter.IsSupported)
        {
            if (_nsView != IntPtr.Zero && _loadResult == 1)
            {
                _pendingNavigate = null;
                try { _nativeAdapter.Navigate(_nsView, page, query); }
                catch { }
            }
            else if (_isPdf)
            {
                _pendingNavigate = (page, query);
            }
        }
        else if (_isPdf)
        {
            _pendingNavigate = (page, query);
        }
    }

    public void SetBottomCornerRadius(double radius, bool leftRounded, bool rightRounded)
    {
        _bottomCornerRadius = radius;
        _roundBottomLeft = leftRounded;
        _roundBottomRight = rightRounded;
        _hasBottomCorners = true;
        ApplyAppearance();
    }

    public void RefreshAppearance() => ApplyAppearance();

    protected override Node Build()
    {
        if (_disposed)
            return new Div { Style = "flex:1;" };

#if WINDOWS
        if (_isPdf)
        {
            if (_pdfPages == null || _pdfPages.FilePath != _path)
            {
                var pages = new WindowsPdfPages(_path) { Key = _path };
                _pdfPages = pages;
                pages.OnLoadResult = result =>
                {
                    if (_disposed || _pdfPages != pages) return;
                    _loadResult = result;
                    _onLoadResult?.Invoke(result);
                };
                if (_pendingNavigate is { } pending)
                {
                    _pendingNavigate = null;
                    pages.NavigateTo(pending.Page, pending.Text);
                }
            }
            return _pdfPages;
        }
        _pdfPages = null;
#endif
        if (!_nativeAdapter.IsSupported)
            return BuildStatusMessage("当前平台不支持原生文档预览");

        CaptureOwnerNativeViewHandle();
        EnsureNativeView();

        if (_nsView == IntPtr.Zero)
            return BuildStatusMessage("无法创建原生文档预览视图");

        if (_loadResult == 2)
            return BuildStatusMessage("此 PDF 已加密，请解锁后预览");

        if (_loadResult == 0)
            return BuildStatusMessage("无法读取或预览此文档");

        ApplyAppearance();
        ApplyOcclusionOnUiThread();

        var hostRadiusCss = _hasBottomCorners && _bottomCornerRadius > 0
            ? $"border-radius:0 0 {(_roundBottomRight ? _bottomCornerRadius : 0):0.#}px {(_roundBottomLeft ? _bottomCornerRadius : 0):0.#}px;overflow:hidden;"
            : (!_squareCorners && _cornerRadius > 0 ? $"border-radius:{_cornerRadius:0.#}px;overflow:hidden;" : "");

        return new NativeViewHost(new NativeViewHandle(_nsView, "NSView"))
        {
            Style = $"flex:1;width:100%;height:100%;min-height:{(FitPanelHeight ? 0 : 200)}px;{hostRadiusCss}"
        };
    }

    private static Div BuildStatusMessage(string message)
        => new()
        {
            Style = "flex:1;display:flex;align-items:center;justify-content:center;padding:20px;color:var(--text-muted);font-size:13px;",
            Children = { new Span(message) }
        };

    private void EnsureNativeView()
    {
        if (_nsView == IntPtr.Zero)
        {
            try
            {
                _nsView = _nativeAdapter.Create(_callback, _navigationKeys);
            }
            catch
            {
                _nsView = IntPtr.Zero;
                _loadResult = 0;
                return;
            }

            if (_nsView != IntPtr.Zero)
            {
                _appliedOccluded = null;
                Interlocked.MemoryBarrier();
                if (_occluded)
                    ApplyOcclusionOnUiThread();
                else
                    _appliedOccluded = false;
            }
        }

        if (_nsView != IntPtr.Zero
            && (!string.Equals(_loadedPath, _path, StringComparison.Ordinal) || _loadedIsPdf != _isPdf || _loadResult < 0))
        {
            LoadCurrentDocument();
        }
    }

    private void LoadCurrentDocument()
    {
        if (_disposed || _nsView == IntPtr.Zero) return;
        _loadedPath = _path;
        _loadedIsPdf = _isPdf;
        try
        {
            _loadResult = _nativeAdapter.Load(_nsView, _path, _isPdf);
        }
        catch
        {
            _loadResult = 0;
        }
        if (_occluded
            && ReferenceEquals(_nativeAdapter, DefaultMacDocumentPreviewNativeAdapter.Instance)
            && DefaultMacDocumentPreviewNativeAdapter.UsedFallbackVisibility)
        {
            try { ApplyNativeViewVisibilityFallback(_nsView, true); }
            catch { }
        }
        if (_loadResult == 1 && _isPdf && _pendingNavigate is { } pending && _nativeAdapter.IsSupported)
        {
            _pendingNavigate = null;
            try { _nativeAdapter.Navigate(_nsView, pending.Page, pending.Text); }
            catch { }
        }
        _onLoadResult?.Invoke(_loadResult);
    }

    private void ApplyAppearance()
    {
        if (_disposed || _nsView == IntPtr.Zero || !_nativeAdapter.IsSupported) return;
        var dark = ThemeStylesheet.IsDark;
        _themeAtBuild = dark;
        try
        {
            var radius = _squareCorners ? 0 : Math.Max(0, _cornerRadius);
            _nativeAdapter.ApplyAppearance(
                _nsView,
                dark,
                radius,
                _hasBottomCorners,
                _bottomCornerRadius,
                _roundBottomLeft,
                _roundBottomRight,
                8.0,
                dark ? DarkScrollThumb : LightScrollThumb,
                dark ? DarkScrollHover : LightScrollHover,
                dark ? DarkScrollPressed : LightScrollPressed);
        }
        catch { }
    }

    private void ApplyOcclusionOnUiThread()
    {
        if (_disposed)
            return;
        var view = _nsView;
        if (view == IntPtr.Zero || !_nativeAdapter.IsSupported)
            return;
        var desired = _occluded;
        if (_appliedOccluded == desired)
            return;
        try
        {
            _nativeAdapter.SetOccluded(view, desired);
            _appliedOccluded = desired;
        }
        catch { }
    }

    private bool IsOnUiThread()
    {
        if (_isUiThreadOverride != null)
            return _isUiThreadOverride();
        if (_uiDispatcherOverride != null)
            return false;
        return Dispatcher.UIThread.CheckAccess();
    }

    private void PostToUi(Action action)
    {
        if (_disposed) return;

        if (_uiDispatcherOverride != null)
        {
            _uiDispatcherOverride(action);
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                action();
        });
    }

    private void CaptureOwnerNativeViewHandle()
    {
        if (_ownerNativeViewProvider != null)
            return;
        var live = TryResolveLiveOwnerNativeViewHandle();
        if (live != IntPtr.Zero)
            _cachedOwnerNativeView = live;
    }

    private IntPtr ResolveOwnerNativeViewHandleForDispose(IntPtr cachedOwner)
    {
        if (_ownerNativeViewProvider != null)
            return _ownerNativeViewProvider();

        var live = TryResolveLiveOwnerNativeViewHandle();
        return live != IntPtr.Zero ? live : cachedOwner;
    }

    private IntPtr TryResolveLiveOwnerNativeViewHandle()
    {
        try
        {
#if !WINDOWS
            if (Root?.Host?.Window is global::AwAUI.MacOS.MacWindow directMacWindow
                && directMacWindow.ViewHandle != IntPtr.Zero)
            {
                return directMacWindow.ViewHandle;
            }

            if (Root?.Host?.TopLevel?.Host?.Window is global::AwAUI.MacOS.MacWindow topLevelMacWindow
                && topLevelMacWindow.ViewHandle != IntPtr.Zero)
            {
                return topLevelMacWindow.ViewHandle;
            }
#endif
        }
        catch { }

        return IntPtr.Zero;
    }

    protected override void OnUnmount()
    {
        OnBindingChanged?.Invoke(this, false);
        Dispose();
        base.OnUnmount();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pendingNavigate = null;
        var cachedOwner = _cachedOwnerNativeView;
        _cachedOwnerNativeView = IntPtr.Zero;
#if WINDOWS
        _pdfPages = null;
#endif
        var view = _nsView;
        _nsView = IntPtr.Zero;
        _appliedOccluded = null;
        if (view == IntPtr.Zero) return;
        try
        {
            var ownerRoot = ResolveOwnerNativeViewHandleForDispose(cachedOwner);
            _nativeAdapter.RestoreFocus(view, ownerRoot);
        }
        catch { }
        try
        {
            _nativeAdapter.Clear(view);
            _nativeAdapter.Destroy(view);
        }
        catch { }
        GC.KeepAlive(_callback);
    }

    private static void ApplyNativeViewVisibilityFallback(IntPtr nsView, bool occluded)
    {
        if (nsView == IntPtr.Zero || !OperatingSystem.IsMacOS()) return;
        var setHiddenSel = sel_registerName("setHidden:");
        var subviews = objc_msgSend(nsView, sel_registerName("subviews"));
        if (subviews != IntPtr.Zero)
        {
            var count = objc_msgSend_nuint_get(subviews, sel_registerName("count"));
            var objectAtIndexSel = sel_registerName("objectAtIndex:");
            for (nuint i = 0; i < count; i++)
            {
                var child = objc_msgSend_nuint_ret(subviews, objectAtIndexSel, i);
                if (child != IntPtr.Zero)
                    objc_msgSend_setBool(child, setHiddenSel, occluded);
            }
        }
        objc_msgSend_setBool(nsView, setHiddenSel, occluded);
    }

    private sealed class DefaultMacDocumentPreviewNativeAdapter : IMacDocumentPreviewNativeAdapter
    {
        public static readonly DefaultMacDocumentPreviewNativeAdapter Instance = new();
        private static int s_usedFallbackVisibility;

        public static bool UsedFallbackVisibility => Volatile.Read(ref s_usedFallbackVisibility) != 0;
        public bool IsSupported => OperatingSystem.IsMacOS();

        public IntPtr Create(KeyCallback callback, bool navigationKeys)
            => me_document_preview_create(callback, navigationKeys);

        public int Load(IntPtr view, string path, bool isPdf)
            => me_document_preview_load(view, path, isPdf);

        public void Navigate(IntPtr view, int page, string text)
            => me_document_preview_navigate(view, page, text);

        public void SetOccluded(IntPtr view, bool occluded)
        {
            try
            {
                me_document_preview_set_occluded(view, occluded);
            }
            catch (EntryPointNotFoundException)
            {
                Volatile.Write(ref s_usedFallbackVisibility, 1);
                ApplyNativeViewVisibilityFallback(view, occluded);
            }
        }

        public void ApplyAppearance(
            IntPtr view,
            bool dark,
            double cornerRadius,
            bool hasBottomCorners,
            double bottomCornerRadius,
            bool roundBottomLeft,
            bool roundBottomRight,
            double scrollbarWidth,
            uint thumb,
            uint hover,
            uint pressed)
        {
            me_document_preview_appearance(view, dark, cornerRadius);
            if (hasBottomCorners)
                me_document_preview_bottom_corners(view, bottomCornerRadius, roundBottomLeft, roundBottomRight);
            me_document_preview_scrollbars(view, scrollbarWidth, thumb, hover, pressed);
        }

        public void RestoreFocus(IntPtr view, IntPtr ownerRootView)
            => me_document_preview_restore_focus(view, ownerRootView);

        public void Clear(IntPtr view)
            => me_document_preview_clear(view);

        public void Destroy(IntPtr view)
            => me_document_preview_destroy(view);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr me_document_preview_create(KeyCallback callback, [MarshalAs(UnmanagedType.I1)] bool navigationKeys);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_document_preview_navigate(IntPtr view, int page, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int me_document_preview_load(IntPtr view, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.I1)] bool pdf);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_document_preview_set_occluded(IntPtr view, [MarshalAs(UnmanagedType.I1)] bool occluded);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_document_preview_restore_focus(IntPtr view, IntPtr root);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_document_preview_appearance(IntPtr view, [MarshalAs(UnmanagedType.I1)] bool dark, double radius);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_document_preview_bottom_corners(
        IntPtr view,
        double radius,
        [MarshalAs(UnmanagedType.I1)] bool leftRounded,
        [MarshalAs(UnmanagedType.I1)] bool rightRounded);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_document_preview_scrollbars(IntPtr view, double width, uint thumb, uint hover, uint pressed);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_document_preview_clear(IntPtr view);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_document_preview_destroy(IntPtr view);

    [DllImport(LibObjC)]
    private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr sel);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_setBool(IntPtr receiver, IntPtr sel, [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern nuint objc_msgSend_nuint_get(IntPtr receiver, IntPtr sel);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_nuint_ret(IntPtr receiver, IntPtr sel, nuint index);
}
