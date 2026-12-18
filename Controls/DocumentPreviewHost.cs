using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.Media;
using MacExplorer.Platforms.MacOS;
using MacExplorer.Services;

namespace MacExplorer.Controls;

/// <summary>Embeds a PDFKit or Quick Look document without changing application focus.</summary>
internal sealed class DocumentPreviewHost : NativeControlHost, IDisposable
{
    private const string Library = "libMacExplorerNativeDrag.dylib";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void KeyCallback(ushort keyCode);
    private readonly KeyCallback _keyCallback;
    private readonly bool _squareCorners;
    private IntPtr _view;
#if WINDOWS
    private MacExplorer.Platforms.Windows.Preview.WindowsWebView2Host? _winHost;
    private string? _winPath;
    private bool _winPdf;
#endif
    private bool _attached;
    private bool _disposed;
    private readonly MemoryDiagnosticLifetime? _memoryLifetime;

    internal DocumentPreviewHost(Action<Key> onKey, bool squareCorners = false)
    {
        _squareCorners = squareCorners;
        _memoryLifetime = MemoryDiagnostics.Track(this, DiagnosticObjectKind.DocumentPreview);
        Focusable = false;
        ActualThemeVariantChanged += (_, _) => ApplyAppearance();
#if WINDOWS
        if (OperatingSystem.IsWindows())
            _winHost = new MacExplorer.Platforms.Windows.Preview.WindowsWebView2Host(key =>
            {
                if (!_disposed && IsEffectivelyVisible)
                    onKey(key);
            });
#endif
        _keyCallback = code => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && _view != IntPtr.Zero && IsEffectivelyVisible)
                onKey(MacKeyboardMonitor.FromKeyCode(code));
        });
    }

    internal int Load(string path, bool pdf, bool navigationKeys)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            if (!File.Exists(path)) return 0;
            if (!pdf && !MacExplorer.Platforms.Windows.Preview.WindowsOfficeHtmlPreview.CanRender(path))
                return 0;
            if (!MacExplorer.Platforms.Windows.Preview.WindowsWebView2Host.IsRuntimeAvailable())
                return 0;
            _winPath = path;
            _winPdf = pdf;
            _winHost?.LoadDocument(path, pdf, ActualThemeVariant == ThemeVariant.Dark, ResolveScrollBarWidth());
            return 1;
        }
#endif
        _view = me_document_preview_create(_keyCallback, navigationKeys);
        if (_view == IntPtr.Zero) return 0;
        return me_document_preview_load(_view, path, pdf);
    }
    internal void NavigateTo(int page, string text)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            _winHost?.NavigateToPage(page);
            return;
        }
#endif
        if (!_disposed && _view != IntPtr.Zero) me_document_preview_navigate(_view, page, text);
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _attached = true;
#if WINDOWS
        if (OperatingSystem.IsWindows() && _winHost != null)
        {
            var hwnd = _winHost.CreateHostWindow(parent.Handle);
            SyncWindowsBounds();
            return new PlatformHandle(hwnd, "HWND");
        }
#endif
        return new PlatformHandle(_view, "NSView");
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
#if WINDOWS
        if (OperatingSystem.IsWindows())
            SyncWindowsBounds(arranged);
#endif
        return arranged;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
#if WINDOWS
        if (OperatingSystem.IsWindows() && change.Property == IsVisibleProperty)
            _winHost?.SetActive(IsVisible);
#endif
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _memoryLifetime?.Link((TopLevel.GetTopLevel(this) as AppWindow)?.DiagnosticId ?? 0);
        _memoryLifetime?.SetState(DiagnosticObjectState.Attached);
        base.OnAttachedToVisualTree(e);
        ApplyAppearance();
    }

    private void ApplyAppearance()
    {
        if (_disposed) return;
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            _winHost?.UpdateAppearance(ActualThemeVariant == ThemeVariant.Dark, ResolveScrollBarWidth());
            return;
        }
#endif
        if (_view == IntPtr.Zero) return;
        var radius = this.TryFindResource("RadiusLg", out var value) && value is CornerRadius corners
            ? corners.TopLeft : 10;
        me_document_preview_appearance(_view, ActualThemeVariant == ThemeVariant.Dark, _squareCorners ? 0 : radius);
        var width = ResolveScrollBarWidth();
        uint Color(string key) => this.TryFindResource(key, ActualThemeVariant, out var color) && color is ISolidColorBrush brush
            ? brush.Color.ToUInt32() : Colors.Gray.ToUInt32();
        me_document_preview_scrollbars(_view, width, Color("ScrollBarPanningThumbBackground"),
            Color("ScrollBarThumbFillPointerOver"), Color("ScrollBarThumbFillPressed"));
    }

    private double ResolveScrollBarWidth() =>
        this.TryFindResource("ScrollBarSize", ActualThemeVariant, out var size) && size is double pixels ? pixels : 8;

#if WINDOWS
    private void SyncWindowsBounds(Size? overrideSize = null)
    {
        if (_winHost == null) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var size = overrideSize ?? Bounds.Size;
        _winHost.UpdateBounds((int)Math.Max(1, Math.Round(size.Width * scale)), (int)Math.Max(1, Math.Round(size.Height * scale)));
    }
#endif

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        ReleaseView();
        _attached = false;
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        Dispose();
        base.OnDetachedFromVisualTree(e);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _memoryLifetime?.SetState(DiagnosticObjectState.Disposed);
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            _winHost?.Dispose();
            _winHost = null;
            return;
        }
#endif
        if (_view == IntPtr.Zero) return;
        if (TopLevel.GetTopLevel(this)?.TryGetPlatformHandle() is IMacOSTopLevelPlatformHandle root)
            me_document_preview_restore_focus(_view, root.NSView);
        me_document_preview_clear(_view);
        // Avalonia detaches immediately but destroys its attachment on a later UI turn.
        // Keep the NSView alive until DestroyNativeControlCore releases that attachment.
        if (!_attached) ReleaseView();
    }

    private void ReleaseView()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            _winHost?.Dispose();
            _winHost = null;
            return;
        }
#endif
        if (_view == IntPtr.Zero) return;
        me_document_preview_destroy(_view);
        _view = IntPtr.Zero;
        GC.KeepAlive(_keyCallback);
    }

    [DllImport(Library)] private static extern IntPtr me_document_preview_create(KeyCallback callback, [MarshalAs(UnmanagedType.I1)] bool navigationKeys);
    [DllImport(Library)] private static extern void me_document_preview_navigate(IntPtr view, int page, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Library)] private static extern int me_document_preview_load(IntPtr view, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.I1)] bool pdf);
    [DllImport(Library)] private static extern void me_document_preview_restore_focus(IntPtr view, IntPtr root);
    [DllImport(Library)] private static extern void me_document_preview_appearance(IntPtr view, [MarshalAs(UnmanagedType.I1)] bool dark, double radius);
    [DllImport(Library)] private static extern void me_document_preview_scrollbars(IntPtr view, double width, uint thumb, uint hover, uint pressed);
    [DllImport(Library)] private static extern void me_document_preview_clear(IntPtr view);
    [DllImport(Library)] private static extern void me_document_preview_destroy(IntPtr view);
}
