using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Platforms.MacOS;
using MacExplorer.Services;

namespace MacExplorer.Controls;

internal sealed class VideoPreviewHost : NativeControlHost, IDisposable
{
    private const string Library = "libMacExplorerNativeDrag.dylib";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void KeyCallback(ushort code);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StateCallback(int state);
    private readonly KeyCallback _keyCallback;
    private readonly StateCallback _stateCallback;
    private readonly bool _squareCorners;
    private (double Radius, bool Left, bool Right)? _bottomCorners;
    private readonly MemoryDiagnosticLifetime? _memoryLifetime;
    private Control[] _ancestors = [];
    private IntPtr _view;
    private bool _attached;
    private bool _disposed;

    internal VideoPreviewHost(Action<Key> onKey, Action<bool> onLoaded, bool squareCorners = false)
    {
        _squareCorners = squareCorners;
        _memoryLifetime = MemoryDiagnostics.Track(this, DiagnosticObjectKind.VideoPreview);
        Focusable = false;
        ActualThemeVariantChanged += (_, _) => ApplyAppearance();
        _keyCallback = code => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && IsEffectivelyVisible) onKey(MacKeyboardMonitor.FromKeyCode(code));
        });
        _stateCallback = state => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed) onLoaded(state == 1);
        });
    }

    internal void Load(string path)
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Native video preview host is macOS-only.");
        _view = me_video_preview_create(_keyCallback, _stateCallback);
        if (_view == IntPtr.Zero) throw new InvalidOperationException("Unable to create the native video view.");
        me_video_preview_load(_view, path);
    }

    internal void Play()
    {
        if (_disposed || _view == IntPtr.Zero || !OperatingSystem.IsMacOS()) return;
        var video = objc_msgSend(_view, sel_registerName("video"));
        if (video == IntPtr.Zero) return;
        var player = objc_msgSend(video, sel_registerName("player"));
        if (player != IntPtr.Zero) objc_msgSend_void(player, sel_registerName("play"));
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _attached = true;
        return new PlatformHandle(_view, "NSView");
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _memoryLifetime?.Link((TopLevel.GetTopLevel(this) as AppWindow)?.DiagnosticId ?? 0);
        _memoryLifetime?.SetState(DiagnosticObjectState.Attached);
        base.OnAttachedToVisualTree(e);
        _ancestors = this.GetVisualAncestors().OfType<Control>().ToArray();
        foreach (var ancestor in _ancestors) ancestor.PropertyChanged += OnAncestorChanged;
        ApplyAppearance();
        UpdateActive();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty) UpdateActive();
    }

    private void OnAncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty) UpdateActive();
    }

    private void UpdateActive()
    {
        if (_disposed || _view == IntPtr.Zero) return;
        var window = TopLevel.GetTopLevel(this) as Window;
        var active = IsVisible && _ancestors.All(ancestor => ancestor.IsVisible) && window is { IsVisible: true }
            && window.WindowState != WindowState.Minimized;
        me_video_preview_active(_view, active);
    }

    internal void RefreshAppearance() => ApplyAppearance();

    internal void SetBottomCornerRadius(double radius, bool left, bool right)
    {
        var next = (radius, left, right);
        if (_bottomCorners == next) return;
        _bottomCorners = next;
        ApplyAppearance();
    }

    internal void SetOccluded(bool occluded) => IsVisible = !occluded;

    private void ApplyAppearance()
    {
        if (_disposed || _view == IntPtr.Zero) return;
        var radius = this.TryFindResource("RadiusLg", out var value) && value is CornerRadius corners ? corners.TopLeft : 10;
        me_video_preview_appearance(_view, ActualThemeVariant == ThemeVariant.Dark, _squareCorners ? 0 : radius);
        if (_bottomCorners is { } bottom)
            me_video_preview_bottom_corners(_view, bottom.Radius, bottom.Left, bottom.Right);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        ReleaseView();
        _attached = false;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Dispose();
        base.OnDetachedFromVisualTree(e);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var ancestor in _ancestors) ancestor.PropertyChanged -= OnAncestorChanged;
        _ancestors = [];
        _memoryLifetime?.SetState(DiagnosticObjectState.Disposed);
        if (_view == IntPtr.Zero) return;
        if (TopLevel.GetTopLevel(this)?.TryGetPlatformHandle() is IMacOSTopLevelPlatformHandle root)
            me_video_preview_restore_focus(_view, root.NSView);
        me_video_preview_clear(_view);
        // Keep the NSView alive until Avalonia releases its native attachment.
        if (!_attached) ReleaseView();
    }

    private void ReleaseView()
    {
        if (_view == IntPtr.Zero) return;
        me_video_preview_destroy(_view);
        _view = IntPtr.Zero;
        GC.KeepAlive(_keyCallback);
        GC.KeepAlive(_stateCallback);
    }

    [DllImport(Library)] private static extern IntPtr me_video_preview_create(KeyCallback key, StateCallback state);
    [DllImport(Library)] private static extern void me_video_preview_load(IntPtr view, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Library)] private static extern void me_video_preview_active(IntPtr view, [MarshalAs(UnmanagedType.I1)] bool active);
    [DllImport(Library)] private static extern void me_video_preview_appearance(IntPtr view, [MarshalAs(UnmanagedType.I1)] bool dark, double radius);
    [DllImport(Library)] private static extern void me_video_preview_bottom_corners(IntPtr view, double radius, [MarshalAs(UnmanagedType.I1)] bool leftRounded, [MarshalAs(UnmanagedType.I1)] bool rightRounded);
    [DllImport(Library)] private static extern void me_video_preview_restore_focus(IntPtr view, IntPtr root);
    [DllImport(Library)] private static extern void me_video_preview_clear(IntPtr view);
    [DllImport(Library)] private static extern void me_video_preview_destroy(IntPtr view);
    [DllImport("/usr/lib/libobjc.A.dylib")] private static extern IntPtr sel_registerName(string name);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] private static extern void objc_msgSend_void(IntPtr receiver, IntPtr selector);
}
