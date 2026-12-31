using System;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Native macOS AVKit (AVPlayerView) video preview hosted inside AwAUI's NativeViewHost
/// reusing libMacExplorerNativeDrag.dylib's me_video_preview_* exports with async readiness,
/// appearance sync, corner masking, key forwarding, and focus restoration.
/// </summary>
public sealed class AwVideoPreviewHost : global::AwAUI.UI.Component, IDisposable
{
    private const string Library = "libMacExplorerNativeDrag.dylib";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void KeyCallback(ushort keyCode);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StateCallback(int state);

    private string _path;
    private bool _squareCorners;
    private double _cornerRadius = 10;
    private double _bottomCornerRadius;
    private bool _roundBottomLeft = true;
    private bool _roundBottomRight = true;
    private bool _hasBottomCorners;
    private bool _active = true;
    private bool _autoPlay;
    private Action<ushort>? _onKey;
    private Action<bool>? _onLoaded;

    private readonly KeyCallback _keyCallback;
    private readonly StateCallback _stateCallback;
    private IntPtr _nsView;
    private string? _loadedPath;
    private bool _ready;
    private bool _failed;
    private bool _themeAtBuild;
    private bool _disposed;

    public bool IsReady => !_disposed && _ready;
    public bool IsFailed => _failed;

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

    public bool Active
    {
        get => _active;
        set
        {
            _active = value;
            UpdateActive();
        }
    }

    public bool AutoPlay
    {
        get => _autoPlay;
        set => _autoPlay = value;
    }

    public AwVideoPreviewHost(string path, Action<ushort>? onKey = null, Action<bool>? onLoaded = null)
    {
        _path = path;
        _themeAtBuild = ThemeStylesheet.IsDark;
        _onKey = onKey;
        _onLoaded = onLoaded;
        _keyCallback = code => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && _nsView != IntPtr.Zero)
                _onKey?.Invoke(code);
        });
        _stateCallback = state => Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            if (state == 1)
            {
                _ready = true;
                _failed = false;
                if (_autoPlay && _active) Play();
                _onLoaded?.Invoke(true);
            }
            else if (state == 2)
            {
                _ready = false;
                _failed = true;
                _onLoaded?.Invoke(false);
            }
            if (IsMounted) Invalidate();
        });
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is AwVideoPreviewHost && !_disposed;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not AwVideoPreviewHost next) return false;
        return string.Equals(_path, next._path, StringComparison.Ordinal)
               && FitPanelHeight == next.FitPanelHeight
               && _squareCorners == next._squareCorners
               && Math.Abs(_cornerRadius - next._cornerRadius) < 0.1
               && _hasBottomCorners == next._hasBottomCorners
               && Math.Abs(_bottomCornerRadius - next._bottomCornerRadius) < 0.1
               && _roundBottomLeft == next._roundBottomLeft
               && _roundBottomRight == next._roundBottomRight
               && _active == next._active
               && _autoPlay == next._autoPlay
               && _themeAtBuild == next._themeAtBuild;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not AwVideoPreviewHost next) return;
        var sourceChanged = !string.Equals(_path, next._path, StringComparison.Ordinal);
        _path = next._path;
        FitPanelHeight = next.FitPanelHeight;
        _squareCorners = next._squareCorners;
        _cornerRadius = next._cornerRadius;
        _hasBottomCorners = next._hasBottomCorners;
        _bottomCornerRadius = next._bottomCornerRadius;
        _roundBottomLeft = next._roundBottomLeft;
        _roundBottomRight = next._roundBottomRight;
        _active = next._active;
        _autoPlay = next._autoPlay;
        _themeAtBuild = next._themeAtBuild;
        _onKey = next._onKey;
        _onLoaded = next._onLoaded;

        if (_nsView != IntPtr.Zero)
        {
            if (sourceChanged)
                LoadCurrentVideo();
            ApplyAppearance();
            UpdateActive();
        }
        if (sourceChanged && IsMounted) Invalidate();
    }

    public void Play()
    {
        if (_disposed || _nsView == IntPtr.Zero || !OperatingSystem.IsMacOS()) return;
        try
        {
            var video = objc_msgSend(_nsView, sel_registerName("video"));
            if (video == IntPtr.Zero) return;
            var player = objc_msgSend(video, sel_registerName("player"));
            if (player != IntPtr.Zero)
                objc_msgSend_void(player, sel_registerName("play"));
        }
        catch { }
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
        if (!OperatingSystem.IsMacOS() || _disposed)
            return new Div { Style = "flex:1;" };

        EnsureNativeView();
        if (_nsView == IntPtr.Zero || _failed)
            return new Div { Style = "flex:1;" };

        ApplyAppearance();
        UpdateActive();

        var hostRadiusCss = _hasBottomCorners && _bottomCornerRadius > 0
            ? $"border-radius:0 0 {(_roundBottomRight ? _bottomCornerRadius : 0):0.#}px {(_roundBottomLeft ? _bottomCornerRadius : 0):0.#}px;overflow:hidden;"
            : (!_squareCorners && _cornerRadius > 0 ? $"border-radius:0 0 {_cornerRadius:0.#}px {_cornerRadius:0.#}px;overflow:hidden;" : "");

        return new NativeViewHost(new NativeViewHandle(_nsView, "NSView"))
        {
            Style = _ready
                ? $"flex:1;width:100%;height:100%;min-height:{(FitPanelHeight ? 0 : 200)}px;{hostRadiusCss}"
                : "position:absolute;left:-9999px;top:-9999px;width:1px;height:1px;"
        };
    }

    private void EnsureNativeView()
    {
        if (_nsView == IntPtr.Zero)
        {
            try
            {
                _nsView = me_video_preview_create(_keyCallback, _stateCallback);
            }
            catch
            {
                _nsView = IntPtr.Zero;
                _failed = true;
                _onLoaded?.Invoke(false);
                return;
            }
        }

        if (_nsView != IntPtr.Zero && !string.Equals(_loadedPath, _path, StringComparison.Ordinal))
            LoadCurrentVideo();
    }

    private void LoadCurrentVideo()
    {
        if (_disposed || _nsView == IntPtr.Zero) return;
        _loadedPath = _path;
        _ready = false;
        _failed = false;
        try
        {
            me_video_preview_load(_nsView, _path);
        }
        catch
        {
            _failed = true;
            _onLoaded?.Invoke(false);
        }
    }

    private void UpdateActive()
    {
        if (_disposed || _nsView == IntPtr.Zero || !OperatingSystem.IsMacOS()) return;
        try { me_video_preview_active(_nsView, _active && _ready); }
        catch { }
    }

    private void ApplyAppearance()
    {
        if (_disposed || _nsView == IntPtr.Zero || !OperatingSystem.IsMacOS()) return;
        var dark = ThemeStylesheet.IsDark;
        _themeAtBuild = dark;
        try
        {
            var radius = _squareCorners ? 0 : Math.Max(0, _cornerRadius);
            me_video_preview_appearance(_nsView, dark, radius);
            if (_hasBottomCorners)
                me_video_preview_bottom_corners(_nsView, _bottomCornerRadius, _roundBottomLeft, _roundBottomRight);
        }
        catch { }
    }

    protected override void OnUnmount()
    {
        Dispose();
        base.OnUnmount();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ready = false;
        if (_nsView == IntPtr.Zero) return;
        try
        {
            var handle = App.DesktopLifetime.MainWindow?.TryGetPlatformHandle();
            if (handle is { HandleDescriptor: "NSView" } mac && mac.Handle != IntPtr.Zero)
                me_video_preview_restore_focus(_nsView, mac.Handle);
        }
        catch { }
        try
        {
            me_video_preview_clear(_nsView);
            me_video_preview_destroy(_nsView);
        }
        catch { }
        _nsView = IntPtr.Zero;
        GC.KeepAlive(_keyCallback);
        GC.KeepAlive(_stateCallback);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr me_video_preview_create(KeyCallback key, StateCallback state);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_video_preview_load(IntPtr view, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_video_preview_active(IntPtr view, [MarshalAs(UnmanagedType.I1)] bool active);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_video_preview_appearance(IntPtr view, [MarshalAs(UnmanagedType.I1)] bool dark, double radius);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_video_preview_bottom_corners(
        IntPtr view,
        double radius,
        [MarshalAs(UnmanagedType.I1)] bool leftRounded,
        [MarshalAs(UnmanagedType.I1)] bool rightRounded);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_video_preview_restore_focus(IntPtr view, IntPtr root);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_video_preview_clear(IntPtr view);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_video_preview_destroy(IntPtr view);

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void(IntPtr receiver, IntPtr selector);
}
