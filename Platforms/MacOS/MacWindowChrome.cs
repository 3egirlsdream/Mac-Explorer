using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Media;
using Avalonia.Styling;

namespace MacExplorer.Platforms.MacOS;

internal static class MacWindowChrome
{
    private const string NativeDragLibrary = "libMacExplorerNativeDrag";
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    // Keep this aligned with the previously verified Mac Catalyst implementation:
    // NSVisualEffectMaterialHUDWindow provides the continuous window material.
    private const nint NsVisualEffectMaterialHudWindow = 13;
    private const nint NsVisualEffectBlendingModeBehindWindow = 0;
    private const nuint NsWindowStyleTitled = 1;
    private const nuint NsWindowStyleTexturedBackground = 1 << 8;
    private const nuint NsWindowStyleFullScreen = 1 << 14;
    private const nuint NsViewWidthSizable = 2;
    private const nuint NsViewHeightSizable = 16;
    private sealed class TrackedViewHandle(IntPtr nsView)
    {
        public IntPtr NsView = nsView;
    }

    private static readonly Dictionary<IntPtr, IntPtr> VisualEffectViews = [];
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TopLevel, TrackedViewHandle> TrackedVibrancyViews = new();
    private static readonly object VisualEffectViewsLock = new();

    internal static bool PrefersReducedMotion => OperatingSystem.IsMacOS() && objc_msgSend_getBool(
        SendIntPtr(GetClass("NSWorkspace"), "sharedWorkspace"), GetSelector("accessibilityDisplayShouldReduceMotion"));

    internal static int GetDisplayRefreshRate(TopLevel? topLevel, int maxFps = 120)
    {
        var ceiling = Math.Max(30, maxFps);
        if (!OperatingSystem.IsMacOS())
            return Math.Clamp(60, 30, ceiling);

        try
        {
            var nsView = topLevel == null ? IntPtr.Zero : GetNSView(topLevel);
            var nsWindow = nsView == IntPtr.Zero ? IntPtr.Zero : SendIntPtr(nsView, "window");
            var screen = nsWindow == IntPtr.Zero ? IntPtr.Zero : SendIntPtr(nsWindow, "screen");
            if (screen == IntPtr.Zero)
                screen = SendIntPtr(GetClass("NSScreen"), "mainScreen");
            if (screen != IntPtr.Zero && RespondsToSelector(screen, "maximumFramesPerSecond"))
            {
                var fps = (int)SendIntPtr(screen, "maximumFramesPerSecond");
                if (fps > 0)
                    return Math.Clamp(fps, 30, ceiling);
            }
        }
        catch
        {
            // Fall back to 60 Hz when AppKit screen metadata is unavailable.
        }

        return Math.Clamp(60, 30, ceiling);
    }

    private static bool RespondsToSelector(IntPtr receiver, string selectorName)
        => receiver != IntPtr.Zero && objc_msgSend_getBool_intptr(
            receiver, GetSelector("respondsToSelector:"), GetSelector(selectorName));

    public static void PrepareToShow(TopLevel topLevel)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var nsView = GetNSView(topLevel);
        if (nsView == IntPtr.Zero) return;
        try
        {
            // Install custom view subclasses before KVO creates its own notifying subclass.
            MacFileDeliveryStatusItem.PrepareWindow(topLevel, nsView);
            MacNativeFileDrag.PrepareWindow(topLevel, nsView);
            me_window_chrome_prepare(nsView);
            ApplyDialogBackground(topLevel, nsView);
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    public static void MakeTransparent(TopLevel topLevel)
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var nsView = GetNSView(topLevel);
        if (nsView == IntPtr.Zero)
            return;

        try
        {
            var nsWindow = SendIntPtr(nsView, "window");
            if (nsWindow == IntPtr.Zero)
                return;

            if (topLevel is Controls.AppWindow window)
            {
                MacFileDeliveryStatusItem.PrepareWindow(topLevel, nsView);
                MacNativeFileDrag.PrepareWindow(topLevel, nsView);
                me_window_chrome_prepare(nsView);
                // WindowServer adds a dark rim even to borderless windows with a shadow.
                // AppWindow supplies the themed outline; retain resize and modal behavior.
                var styleMask = (nuint)SendIntPtr(nsWindow, "styleMask");
                if ((styleMask & NsWindowStyleFullScreen) == 0 && (styleMask & NsWindowStyleTitled) != 0)
                    SendUnsignedInteger(nsWindow, "setStyleMask:",
                        styleMask & ~(NsWindowStyleTitled | NsWindowStyleTexturedBackground));
                SendBool(nsWindow, "setHasShadow:", false);
                var radius = topLevel.TryFindResource("RadiusXl", out var value) && value is CornerRadius corners
                    ? corners.TopLeft : 14;
                me_window_shadow_update(nsView, radius,
                    window.IsVisible && window.WindowState is WindowState.Normal or WindowState.Maximized);
            }

            var clearColor = SendIntPtr(GetClass("NSColor"), "clearColor");
            var clearCgColor = clearColor == IntPtr.Zero ? IntPtr.Zero : SendIntPtr(clearColor, "CGColor");

            SendBool(nsWindow, "setOpaque:", false);
            SendIntPtrArg(nsWindow, "setBackgroundColor:", clearColor);
            ApplyClearLayer(nsView, clearCgColor);

            var contentView = SendIntPtr(nsWindow, "contentView");
            if (contentView != IntPtr.Zero && contentView != nsView)
                ApplyClearLayer(contentView, clearCgColor);

            ApplyDialogBackground(topLevel, nsView);
            SendVoid(nsWindow, "invalidateShadow");

            // Changing the native window style can leave AppKit's keyboard focus on the window itself.
            if (topLevel is Controls.AppWindow { IsActive: true }
                && SendIntPtr(nsWindow, "firstResponder") == nsWindow)
                objc_msgSend_getBool_intptr(nsWindow, GetSelector("makeFirstResponder:"), nsView);
        }
        catch (DllNotFoundException)
        {
            // Non-macOS or restricted runtime; Avalonia's managed transparency hint remains in effect.
        }
        catch (EntryPointNotFoundException)
        {
            // Same fallback as above.
        }
    }

    private static void ApplyDialogBackground(TopLevel topLevel, IntPtr nsView)
    {
        if (topLevel is not Controls.DialogWindow window) return;
        var brushKey = window.ExtendContentToTop ? "DialogContentBrush" : "WindowBackgroundBrush";
        if (!window.TryFindResource(brushKey, window.ActualThemeVariant, out var brush)
            || brush is not ISolidColorBrush solid) return;
        var radius = window.WindowState != WindowState.FullScreen
            && window.TryFindResource("RadiusXl", out var value) && value is CornerRadius corners
                ? corners.TopLeft : 0;
        var color = solid.Color;
        me_window_background_update(nsView, color.R / 255d, color.G / 255d, color.B / 255d,
            color.A / 255d * solid.Opacity, radius);
    }

    public static bool IsCurrentMouseDoubleClick() =>
        OperatingSystem.IsMacOS() && MacExplorerCurrentLeftMouseClickCount() == 2;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ZoomCompletionCallback(IntPtr context,
        [MarshalAs(UnmanagedType.I1)] bool completed,
        [MarshalAs(UnmanagedType.I1)] bool maximized);

    private static readonly ZoomCompletionCallback OnZoomCompletedCallback = OnNativeZoomCompleted;

    private static void OnNativeZoomCompleted(IntPtr context, bool completed, bool maximized)
    {
        if (context == IntPtr.Zero) return;
        var handle = GCHandle.FromIntPtr(context);
        try
        {
            if (completed && handle.Target is Action<bool> action)
                action(maximized);
        }
        finally
        {
            handle.Free();
        }
    }

    public static bool TryToggleZoom(Controls.AppWindow window, Action<bool> onCompleted)
    {
        if (!OperatingSystem.IsMacOS() || window.WindowState == WindowState.FullScreen)
            return false;

        var nsView = GetNSView(window);
        if (nsView == IntPtr.Zero)
            return false;

        var handle = GCHandle.Alloc(onCompleted);
        try
        {
            var currentlyMaximized = window.WindowState == WindowState.Maximized;
            var started = me_window_toggle_zoom(nsView, currentlyMaximized,
                !PrefersReducedMotion, OnZoomCompletedCallback, GCHandle.ToIntPtr(handle));
            if (!started)
            {
                handle.Free();
                return false;
            }
            if (!currentlyMaximized && !PrefersReducedMotion)
            {
                // Let Avalonia commit the single resized frame at `visibleFrame`,
                // then launch the 120fps CoreAnimation GPU expand.
                window.RequestAnimationFrame(_ =>
                {
                    if (!window.IsVisible) return;
                    var currentView = GetNSView(window);
                    if (currentView != IntPtr.Zero) me_window_zoom_commit_expand(currentView);
                });
            }
            return true;
        }
        catch (DllNotFoundException)
        {
            handle.Free();
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            handle.Free();
            return false;
        }
    }

    public static void SetVibrancy(TopLevel topLevel, bool enabled, double alpha)
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var nsView = GetNSView(topLevel);
        if (nsView == IntPtr.Zero)
            return;

        try
        {
            MakeTransparent(topLevel);

            var nsWindow = SendIntPtr(nsView, "window");
            var contentView = nsWindow == IntPtr.Zero ? IntPtr.Zero : SendIntPtr(nsWindow, "contentView");
            if (contentView == IntPtr.Zero)
                return;

            IntPtr effectView;
            if (enabled)
                effectView = GetOrCreateVisualEffectView(topLevel, nsView, contentView);
            else
            {
                lock (VisualEffectViewsLock) VisualEffectViews.TryGetValue(nsView, out effectView);
            }
            if (effectView != IntPtr.Zero)
            {
                SendDouble(effectView, "setAlphaValue:", Math.Clamp(alpha, 0, 1));
                SendBool(effectView, "setHidden:", !enabled);
            }
        }
        catch (DllNotFoundException)
        {
            // Native vibrancy is optional; the managed window remains usable without it.
        }
        catch (EntryPointNotFoundException)
        {
            // Same fallback as above on restricted or incompatible runtimes.
        }
    }

    public static void RemoveVibrancy(TopLevel topLevel)
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var liveNsView = GetNSView(topLevel);
        if (!TryUntrackVisualEffectView(topLevel, liveNsView, out var effectView))
            return;

        // Avalonia clears PlatformImpl before firing Closed, so the native NSWindow/contentView
        // (which owns the NSVisualEffectView subview) may already be deallocated.
        if (liveNsView == IntPtr.Zero)
            return;

        try
        {
            SendVoid(effectView, "removeFromSuperview");
        }
        catch (DllNotFoundException)
        {
            // The window is already closing; there is no managed fallback work to do.
        }
        catch (EntryPointNotFoundException)
        {
            // Same as above.
        }
    }

    internal static int TrackedVibrancyCount
    {
        get
        {
            lock (VisualEffectViewsLock)
                return VisualEffectViews.Count;
        }
    }

    internal static void TrackVisualEffectView(TopLevel topLevel, IntPtr nsView, IntPtr effectView)
    {
        lock (VisualEffectViewsLock)
            TrackVisualEffectViewLocked(topLevel, nsView, effectView);
    }

    internal static bool TryUntrackVisualEffectView(TopLevel topLevel, IntPtr liveNsView, out IntPtr effectView)
    {
        var nsView = liveNsView;
        lock (VisualEffectViewsLock)
        {
            if (TrackedVibrancyViews.TryGetValue(topLevel, out var tracked))
            {
                TrackedVibrancyViews.Remove(topLevel);
                if (nsView == IntPtr.Zero)
                    nsView = tracked.NsView;
                else if (tracked.NsView != IntPtr.Zero && tracked.NsView != nsView)
                    VisualEffectViews.Remove(tracked.NsView);
            }

            if (nsView != IntPtr.Zero && VisualEffectViews.Remove(nsView, out effectView))
                return true;
        }

        effectView = IntPtr.Zero;
        return false;
    }

    private static void TrackVisualEffectViewLocked(TopLevel topLevel, IntPtr nsView, IntPtr effectView)
    {
        if (TrackedVibrancyViews.TryGetValue(topLevel, out var tracked))
        {
            if (tracked.NsView != IntPtr.Zero && tracked.NsView != nsView)
                VisualEffectViews.Remove(tracked.NsView);
            tracked.NsView = nsView;
        }
        else
        {
            TrackedVibrancyViews.Add(topLevel, new TrackedViewHandle(nsView));
        }

        VisualEffectViews[nsView] = effectView;
    }

    private static IntPtr GetOrCreateVisualEffectView(TopLevel topLevel, IntPtr nsView, IntPtr contentView)
    {
        lock (VisualEffectViewsLock)
        {
            if (VisualEffectViews.TryGetValue(nsView, out var existing))
            {
                TrackVisualEffectViewLocked(topLevel, nsView, existing);
                return existing;
            }

            var visualEffectClass = GetClass("NSVisualEffectView");
            if (visualEffectClass == IntPtr.Zero)
                return IntPtr.Zero;

            var effectView = SendIntPtr(SendIntPtr(visualEffectClass, "alloc"), "init");
            if (effectView == IntPtr.Zero)
                return IntPtr.Zero;

            SendInteger(effectView, "setMaterial:", NsVisualEffectMaterialHudWindow);
            SendInteger(effectView, "setBlendingMode:", NsVisualEffectBlendingModeBehindWindow);
            SendInteger(effectView, "setState:", 0);
            SendRect(effectView, "setFrame:", GetRect(contentView, "bounds"));
            SendUnsignedInteger(effectView, "setAutoresizingMask:", NsViewWidthSizable | NsViewHeightSizable);
            SendSubviewBelow(contentView, effectView);
            SendVoid(effectView, "release");
            TrackVisualEffectViewLocked(topLevel, nsView, effectView);
            return effectView;
        }
    }

    private static void ApplyClearLayer(IntPtr nsView, IntPtr clearCgColor)
    {
        SendBool(nsView, "setWantsLayer:", true);

        var layer = SendIntPtr(nsView, "layer");
        if (layer == IntPtr.Zero)
            return;

        SendBool(layer, "setOpaque:", false);
        if (clearCgColor != IntPtr.Zero)
            SendIntPtrArg(layer, "setBackgroundColor:", clearCgColor);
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

    private static IntPtr GetClass(string name)
        => objc_getClass(name);

    private static IntPtr GetSelector(string name)
        => sel_registerName(name);

    private static IntPtr SendIntPtr(IntPtr receiver, string selector)
        => receiver == IntPtr.Zero ? IntPtr.Zero : objc_msgSend(receiver, GetSelector(selector));

    private static void SendVoid(IntPtr receiver, string selector)
    {
        if (receiver != IntPtr.Zero)
            objc_msgSend_void(receiver, GetSelector(selector));
    }

    private static void SendBool(IntPtr receiver, string selector, bool value)
    {
        if (receiver != IntPtr.Zero)
            objc_msgSend_bool(receiver, GetSelector(selector), value);
    }

    private static void SendIntPtrArg(IntPtr receiver, string selector, IntPtr value)
    {
        if (receiver != IntPtr.Zero && value != IntPtr.Zero)
            objc_msgSend_intptr(receiver, GetSelector(selector), value);
    }

    private static void SendInteger(IntPtr receiver, string selector, nint value)
    {
        if (receiver != IntPtr.Zero)
            objc_msgSend_nint(receiver, GetSelector(selector), value);
    }

    private static void SendUnsignedInteger(IntPtr receiver, string selector, nuint value)
    {
        if (receiver != IntPtr.Zero)
            objc_msgSend_nuint(receiver, GetSelector(selector), value);
    }

    private static void SendDouble(IntPtr receiver, string selector, double value)
    {
        if (receiver != IntPtr.Zero)
            objc_msgSend_double(receiver, GetSelector(selector), value);
    }

    private static NSRect GetRect(IntPtr receiver, string selector)
    {
        if (receiver == IntPtr.Zero)
            return default;

        var nativeSelector = GetSelector(selector);
        // x86-64 returns the 32-byte NSRect through a hidden first argument.
        // Normal objc_msgSend would mistake that buffer for the receiver (#20).
        // ARM64 uses objc_msgSend with its separate struct-return register.
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            objc_msgSend_getRect_stret(out var rect, receiver, nativeSelector);
            return rect;
        }

        return objc_msgSend_getRect(receiver, nativeSelector);
    }

    private static void SendRect(IntPtr receiver, string selector, NSRect value)
    {
        if (receiver != IntPtr.Zero)
            objc_msgSend_setRect(receiver, GetSelector(selector), value);
    }

    private static void SendSubviewBelow(IntPtr receiver, IntPtr subview)
    {
        if (receiver != IntPtr.Zero && subview != IntPtr.Zero)
            objc_msgSend_addSubviewBelow(receiver, GetSelector("addSubview:positioned:relativeTo:"), subview, -1, IntPtr.Zero);
    }

    [DllImport(LibObjC)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(NativeDragLibrary)]
    private static extern int MacExplorerCurrentLeftMouseClickCount();

    [DllImport(NativeDragLibrary)]
    private static extern void me_window_chrome_prepare(IntPtr nsView);

    [DllImport(NativeDragLibrary)]
    private static extern void me_window_background_update(IntPtr nsView, double red, double green,
        double blue, double alpha, double cornerRadius);

    [DllImport(NativeDragLibrary)]
    private static extern void me_window_shadow_update(IntPtr nsView, double cornerRadius,
        [MarshalAs(UnmanagedType.I1)] bool enabled);

    [DllImport(NativeDragLibrary)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool me_window_toggle_zoom(IntPtr nsView,
        [MarshalAs(UnmanagedType.I1)] bool currentlyMaximized,
        [MarshalAs(UnmanagedType.I1)] bool animate,
        ZoomCompletionCallback completion,
        IntPtr context);

    [DllImport(NativeDragLibrary)]
    private static extern void me_window_zoom_commit_expand(IntPtr nsView);

    [DllImport(LibObjC)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool objc_msgSend_getBool(IntPtr receiver, IntPtr selector);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool objc_msgSend_getBool_intptr(IntPtr receiver, IntPtr selector, IntPtr argument);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void(IntPtr receiver, IntPtr selector);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_bool(
        IntPtr receiver,
        IntPtr selector,
        [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_intptr(IntPtr receiver, IntPtr selector, IntPtr value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_nint(IntPtr receiver, IntPtr selector, nint value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_nuint(IntPtr receiver, IntPtr selector, nuint value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_double(IntPtr receiver, IntPtr selector, double value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern NSRect objc_msgSend_getRect(IntPtr receiver, IntPtr selector);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend_stret")]
    private static extern void objc_msgSend_getRect_stret(out NSRect result, IntPtr receiver, IntPtr selector);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_setRect(IntPtr receiver, IntPtr selector, NSRect value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_addSubviewBelow(
        IntPtr receiver,
        IntPtr selector,
        IntPtr subview,
        nint positioned,
        IntPtr relativeTo);

    [StructLayout(LayoutKind.Sequential)]
    private struct NSRect
    {
        public double X;
        public double Y;
        public double Width;
        public double Height;
    }

}
