using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MacExplorer.Views;

namespace MacExplorer.Platforms.MacOS;

internal static class MacNativeFileDrag
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DragCallback(IntPtr context, int phase, double x, double y, int operation);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CanDelayDragCallback(IntPtr nsView, double x, double y);

    private sealed class TrackedViewHandle(IntPtr nsView)
    {
        public IntPtr NsView = nsView;
    }

    private static readonly DragCallback SessionCallback = OnSession;
    private static readonly CanDelayDragCallback CanDelayBrowserDragCallback = OnCanDelayBrowserDrag;
    private static readonly Dictionary<IntPtr, WeakReference<MainWindow>> BrowserDragWindows = [];
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TopLevel, TrackedViewHandle> TrackedBrowserViews = new();
    private static readonly object BrowserDragLock = new();

    private static int OnCanDelayBrowserDrag(IntPtr nsView, double x, double y)
    {
        MainWindow? window = null;
        lock (BrowserDragLock)
        {
            if (BrowserDragWindows.TryGetValue(nsView, out var reference) && !reference.TryGetTarget(out window))
                BrowserDragWindows.Remove(nsView);
        }

        if (window == null)
            return 0;

        try
        {
            return window.CanBeginBackgroundFileDragAt(new Point(x, y)) ? 1 : 0;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"Background file drag hit-test failed: {ex}");
            return 0;
        }
    }

    internal static int TrackedBrowserDragCount
    {
        get
        {
            lock (BrowserDragLock)
                return BrowserDragWindows.Count;
        }
    }

    internal static void TrackBrowserWindow(MainWindow window, IntPtr nsView)
    {
        if (nsView == IntPtr.Zero)
            return;

        lock (BrowserDragLock)
        {
            if (TrackedBrowserViews.TryGetValue(window, out var tracked))
            {
                if (tracked.NsView != IntPtr.Zero && tracked.NsView != nsView)
                    BrowserDragWindows.Remove(tracked.NsView);
                tracked.NsView = nsView;
            }
            else
            {
                TrackedBrowserViews.Add(window, new TrackedViewHandle(nsView));
            }

            BrowserDragWindows[nsView] = new WeakReference<MainWindow>(window);
        }
    }

    internal static bool TryUntrackBrowserWindow(TopLevel topLevel, IntPtr liveNsView, out IntPtr trackedNsView)
    {
        var nsView = liveNsView;
        lock (BrowserDragLock)
        {
            if (TrackedBrowserViews.TryGetValue(topLevel, out var tracked))
            {
                TrackedBrowserViews.Remove(topLevel);
                if (nsView == IntPtr.Zero)
                    nsView = tracked.NsView;
                else if (tracked.NsView != IntPtr.Zero && tracked.NsView != nsView)
                    BrowserDragWindows.Remove(tracked.NsView);
            }

            if (nsView != IntPtr.Zero && BrowserDragWindows.Remove(nsView))
            {
                trackedNsView = nsView;
                return true;
            }
        }

        trackedNsView = IntPtr.Zero;
        return false;
    }

    internal static void PrepareWindow(TopLevel topLevel, IntPtr nsView)
    {
        if (!OperatingSystem.IsMacOS() || nsView == IntPtr.Zero || topLevel is not MainWindow mainWindow)
            return;

        TrackBrowserWindow(mainWindow, nsView);
        try
        {
            MacExplorerPrepareBrowserDrag(nsView, CanDelayBrowserDragCallback);
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    internal static void DetachWindow(TopLevel topLevel)
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var liveNsView = GetNSView(topLevel);
        if (!TryUntrackBrowserWindow(topLevel, liveNsView, out _))
            return;

        if (liveNsView == IntPtr.Zero)
            return;

        try
        {
            MacExplorerDetachBrowserDrag(liveNsView);
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    private static void OnSession(IntPtr context, int phase, double x, double y, int operation)
    {
        var handle = GCHandle.FromIntPtr(context);
        try
        {
            if (handle.Target is Action<FileDragSessionEvent> callback)
                callback(new((FileDragPhase)phase, new Point(x, y),
                    (operation & 1) != 0 ? DragDropEffects.Copy : (operation & 16) != 0 ? DragDropEffects.Move : DragDropEffects.None));
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError($"Native drag callback: {ex}"); }
        finally { if (phase == (int)FileDragPhase.Ended) handle.Free(); }
    }
    public static void Prepare(Bitmap preview)
    {
        using var pixels = CopyPreviewPixels(preview);
        using var buffer = pixels.Lock();
        MacExplorerPrepareFileDragPixels(buffer.Address, buffer.Size.Width, buffer.Size.Height, buffer.RowBytes);
    }

    private static WriteableBitmap CopyPreviewPixels(Bitmap preview)
    {
        var pixels = new WriteableBitmap(preview.PixelSize, new Vector(96, 96),
            PixelFormat.Rgba8888, AlphaFormat.Premul);
        try
        {
            using var buffer = pixels.Lock();
            preview.CopyPixels(buffer);
            return pixels;
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    public static bool TryBeginFileDrag(
        TopLevel topLevel,
        Point point,
        IReadOnlyList<string> paths,
        Bitmap preview,
        DragDropEffects allowedEffects,
        Action<FileDragSessionEvent>? callback = null)
    {
        if (!OperatingSystem.IsMacOS() || paths.Count == 0)
            return false;

        var nsView = GetNSView(topLevel);
        if (nsView == IntPtr.Zero)
            return false;

        var payload = EncodeNullSeparatedUtf8(paths);
        if (payload.Length == 0)
            return false;

        GCHandle callbackHandle = default;
        var started = false;
        try
        {
            if (callback != null) callbackHandle = GCHandle.Alloc(callback);
            using var pixels = CopyPreviewPixels(preview);
            using var buffer = pixels.Lock();
            // AppKit copies these pixels before returning; no encoded image or file is needed.
            started = MacExplorerBeginFileDragPixels(
                nsView,
                point.X,
                point.Y,
                payload,
                payload.Length,
                buffer.Address,
                buffer.Size.Width,
                buffer.Size.Height,
                buffer.RowBytes,
                ToNSDragOperation(allowedEffects),
                callback == null ? IntPtr.Zero : GCHandle.ToIntPtr(callbackHandle),
                callback == null ? null : SessionCallback) != 0;
            return started;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        finally { if (!started && callbackHandle.IsAllocated) callbackHandle.Free(); }
    }

    private static IntPtr GetNSView(TopLevel topLevel)
    {
        var handle = topLevel.TryGetPlatformHandle();
        if (handle is IMacOSTopLevelPlatformHandle macHandle)
            return macHandle.NSView;

        return handle != null && string.Equals(handle.HandleDescriptor, "NSView", StringComparison.Ordinal)
            ? handle.Handle
            : IntPtr.Zero;
    }

    private static byte[] EncodeNullSeparatedUtf8(IEnumerable<string> paths)
    {
        using var stream = new MemoryStream();
        foreach (var path in paths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            var bytes = Encoding.UTF8.GetBytes(path);
            stream.Write(bytes);
            stream.WriteByte(0);
        }

        return stream.ToArray();
    }

    private static int ToNSDragOperation(DragDropEffects effects)
    {
        var operations = 0;
        if (effects.HasFlag(DragDropEffects.Copy))
            operations |= 1; // NSDragOperationCopy
        if (effects.HasFlag(DragDropEffects.Link))
            operations |= 2; // NSDragOperationLink
        if (effects.HasFlag(DragDropEffects.Move))
            operations |= 16; // NSDragOperationMove
        return operations;
    }

    [DllImport("MacExplorerNativeDrag", EntryPoint = "MacExplorerPrepareBrowserDrag")]
    private static extern void MacExplorerPrepareBrowserDrag(IntPtr nsView, CanDelayDragCallback callback);

    [DllImport("MacExplorerNativeDrag", EntryPoint = "MacExplorerDetachBrowserDrag")]
    private static extern void MacExplorerDetachBrowserDrag(IntPtr nsView);

    [DllImport("MacExplorerNativeDrag", EntryPoint = "MacExplorerPrepareFileDragPixels")]
    private static extern void MacExplorerPrepareFileDragPixels(
        IntPtr previewPixels, int previewWidth, int previewHeight, int previewStride);

    [DllImport("MacExplorerNativeDrag", EntryPoint = "MacExplorerBeginFileDragPixels")]
    private static extern int MacExplorerBeginFileDragPixels(
        IntPtr nsView,
        double x,
        double y,
        byte[] pathsUtf8,
        int pathsByteLength,
        IntPtr previewPixels,
        int previewWidth,
        int previewHeight,
        int previewStride,
        int operationMask, IntPtr context, DragCallback? callback);
}
