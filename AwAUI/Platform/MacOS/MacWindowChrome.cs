using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AwAUI.MacOS;

namespace MacExplorer.AwAUI.Platform.MacOS;

/// <summary>
/// Native macOS window chrome &amp; accessibility adapter bridging AwAUI MacWindow handles
/// to libMacExplorerNativeDrag.dylib, AppKit NSWindow, and NSWorkspace accessibility preferences.
/// Mirrors Platforms/MacOS/MacWindowChrome.cs: strips titled frame rim, hides native traffic
/// lights so 44px-centered custom lights stay aligned across resize/maximize/restore, and
/// attaches the restrained dual-layer WindowShadow.mm shadow.
/// </summary>
public static class MacWindowChromeBridge
{
    private const string NativeDragLibrary = "libMacExplorerNativeDrag.dylib";
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    private const nuint NsWindowStyleTitled = 1;
    private const nuint NsWindowStyleTexturedBackground = 1 << 8;
    private const nuint NsWindowStyleFullScreen = 1 << 14;
    private const nuint NsWindowCloseButton = 0;
    private const nuint NsWindowMiniaturizeButton = 1;
    private const nuint NsWindowZoomButton = 2;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CanDelayDragCallback(IntPtr nsView, double x, double y);

    private sealed class BrowserDragEntry(MacWindow window, Func<global::AwAUI.Point, bool> canDelay)
    {
        public readonly WeakReference<MacWindow> Window = new(window);
        public readonly Func<global::AwAUI.Point, bool> CanDelay = canDelay;
    }

    private static readonly CanDelayDragCallback BrowserDragCallback = OnCanDelayBrowserDrag;
    private static readonly Dictionary<IntPtr, BrowserDragEntry> BrowserDragEntries = new();
    private static readonly object BrowserDragLock = new();

    public static void PrepareBrowserDrag(MacWindow window, Func<global::AwAUI.Point, bool> canDelayAtWindowPoint)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var nsView = window.ViewHandle;
        if (nsView == IntPtr.Zero) return;
        lock (BrowserDragLock)
            BrowserDragEntries[nsView] = new BrowserDragEntry(window, canDelayAtWindowPoint);
        try
        {
            MacExplorerPrepareBrowserDrag(nsView, BrowserDragCallback);
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    public static void DetachBrowserDrag(MacWindow window)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var nsView = window.ViewHandle;
        if (nsView == IntPtr.Zero) return;
        lock (BrowserDragLock)
            BrowserDragEntries.Remove(nsView);
        try
        {
            MacExplorerDetachBrowserDrag(nsView);
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    private static int OnCanDelayBrowserDrag(IntPtr nsView, double x, double y)
    {
        BrowserDragEntry? entry;
        lock (BrowserDragLock)
        {
            if (!BrowserDragEntries.TryGetValue(nsView, out entry))
                return 0;
        }
        if (!entry.Window.TryGetTarget(out var window))
        {
            lock (BrowserDragLock) BrowserDragEntries.Remove(nsView);
            return 0;
        }
        try
        {
            var isFlipped = objc_msgSend_bool(nsView, sel_registerName("isFlipped")) != 0;
            var clientY = isFlipped ? y : window.ClientSize.Height - y;
            return entry.CanDelay(new global::AwAUI.Point((float)x, (float)clientY)) ? 1 : 0;
        }
        catch
        {
            return 0;
        }
    }

    internal const long PopupVisualEffectMaterial = 13L; // NSVisualEffectMaterialHUDWindow

    private static readonly Dictionary<IntPtr, IntPtr> PopupGlassViews = new();
    private static readonly object PopupGlassLock = new();

    public static void MakeWindowTransparentOnly(MacWindow window, double cornerRadius = 12d)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var nsView = window.ViewHandle;
        if (nsView == IntPtr.Zero) return;
        var nsWindow = window.WindowHandle != IntPtr.Zero ? window.WindowHandle : SendIntPtr(nsView, "window");
        if (nsWindow == IntPtr.Zero) return;
        SendBool(nsWindow, "setHasShadow:", false);
        SendBool(nsWindow, "setOpaque:", false);
        var clearColor = SendIntPtr(objc_getClass("NSColor"), "clearColor");
        if (clearColor != IntPtr.Zero)
            SendIntPtrArg(nsWindow, "setBackgroundColor:", clearColor);
        var clearCgColor = clearColor == IntPtr.Zero ? IntPtr.Zero : SendIntPtr(clearColor, "CGColor");
        ApplyClearLayer(nsView, clearCgColor, cornerRadius);
        var contentView = SendIntPtr(nsWindow, "contentView");
        if (contentView != IntPtr.Zero && contentView != nsView)
            ApplyClearLayer(contentView, clearCgColor, cornerRadius);
    }

    /// <summary>
    /// Returns the visible frame of the macOS screen containing (cgX, cgY) in CG top-left coordinates.
    /// Falls back to primary screen when outside all displays.
    /// </summary>
    public static global::AwAUI.Rect GetScreenVisibleFrameCgForPoint(double cgX, double cgY)
    {
        if (!OperatingSystem.IsMacOS())
            return new global::AwAUI.Rect(0, 0, 1440, 900);
        try
        {
            var screens = objc_msgSend(objc_getClass("NSScreen"), sel_registerName("screens"));
            var count = objc_msgSend_nuint_get(screens, sel_registerName("count"));
            if (count == 0) return new global::AwAUI.Rect(0, 0, 1440, 900);

            var primary = objc_msgSend_nuint_ret(screens, sel_registerName("objectAtIndex:"), 0);
            var primaryFrame = objc_msgSend_nsrect(primary, sel_registerName("frame"));
            var primaryBottom = primaryFrame.Y + primaryFrame.Height;
            var appKitPtY = primaryBottom - cgY;

            IntPtr target = primary;
            for (nuint i = 0; i < count; i++)
            {
                var scr = objc_msgSend_nuint_ret(screens, sel_registerName("objectAtIndex:"), i);
                var f = objc_msgSend_nsrect(scr, sel_registerName("frame"));
                if (cgX >= f.X && cgX <= f.X + f.Width && appKitPtY >= f.Y && appKitPtY <= f.Y + f.Height)
                {
                    target = scr;
                    break;
                }
            }

            var vis = objc_msgSend_nsrect(target, sel_registerName("visibleFrame"));
            var topCg = primaryBottom - (vis.Y + vis.Height);
            return new global::AwAUI.Rect((float)vis.X, (float)topCg, (float)vis.Width, (float)vis.Height);
        }
        catch
        {
            return new global::AwAUI.Rect(0, 0, 1440, 900);
        }
    }

    public static global::AwAUI.Point ScreenCgToWindowLocal(MacWindow window, double cgX, double cgY)
    {
        var winRect = GetWindowFrameScreenCg(window);
        return new global::AwAUI.Point((float)(cgX - winRect.X), (float)(cgY - winRect.Y));
    }

    public static bool IsApplicationActive()
    {
        if (!OperatingSystem.IsMacOS()) return true;
        try
        {
            var app = objc_msgSend(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
            return app != IntPtr.Zero && objc_msgSend_bool(app, sel_registerName("isActive")) != 0;
        }
        catch
        {
            return true;
        }
    }

    public static int GetFrontmostApplicationPid()
    {
        if (!OperatingSystem.IsMacOS()) return 0;
        try
        {
            var wsCls = objc_getClass("NSWorkspace");
            if (wsCls == IntPtr.Zero) return 0;
            var ws = objc_msgSend(wsCls, sel_registerName("sharedWorkspace"));
            if (ws == IntPtr.Zero) return 0;
            var app = objc_msgSend(ws, sel_registerName("frontmostApplication"));
            if (app == IntPtr.Zero) return 0;
            var pid = objc_msgSend_int(app, sel_registerName("processIdentifier"));
            return pid > 0 ? pid : 0;
        }
        catch
        {
            return 0;
        }
    }

    public static nuint GetPressedMouseButtons()
    {
        if (!OperatingSystem.IsMacOS()) return 0;
        try
        {
            return objc_msgSend_nuint_get(objc_getClass("NSEvent"), sel_registerName("pressedMouseButtons"));
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Configures a borderless transparent popup window (NSPopUpMenuWindowLevel = 101) backed by
    /// AwAUI's native <see cref="global::AwAUI.Platform.WindowBackdrop.Vibrancy"/> material, clipped
    /// to <paramref name="cornerRadius"/>, BEFORE the first rendered frame is revealed.
    /// Keeps the window at <c>alphaValue = 0</c> without attaching the outer shadow window so
    /// unrendered Metal drawables or intermediate resizes never flash black on screen.
    /// </summary>
    public static void ConfigurePopupGlassWindowBeforeRender(
        MacWindow popupWindow,
        double shadowMargin,
        double cornerRadius,
        double contentWidth,
        double contentHeight,
        bool isDark,
        bool hidesOnDeactivate = false)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var nsView = popupWindow.ViewHandle;
        if (nsView == IntPtr.Zero) return;
        var nsWindow = popupWindow.WindowHandle != IntPtr.Zero ? popupWindow.WindowHandle : SendIntPtr(nsView, "window");
        if (nsWindow == IntPtr.Zero) return;

        WithDisabledCoreAnimationActions(() =>
        {
            try { me_window_chrome_prepare(nsView); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }

            objc_msgSend_double_void(nsWindow, sel_registerName("setAlphaValue:"), 0.0);
            objc_msgSend_long(nsWindow, sel_registerName("setAnimationBehavior:"), 2L); // NSWindowAnimationBehaviorNone
            SendBool(nsWindow, "setHasShadow:", false);
            SendBool(nsWindow, "setOpaque:", false);
            var clearColor = SendIntPtr(objc_getClass("NSColor"), "clearColor");
            if (clearColor != IntPtr.Zero)
                SendIntPtrArg(nsWindow, "setBackgroundColor:", clearColor);
            var clearCgColor = clearColor == IntPtr.Zero ? IntPtr.Zero : SendIntPtr(clearColor, "CGColor");
            ApplyClearLayer(nsView, clearCgColor, cornerRadius);
            var contentView = SendIntPtr(nsWindow, "contentView");
            if (contentView != IntPtr.Zero && contentView != nsView)
                ApplyClearLayer(contentView, clearCgColor, cornerRadius);

            SendBool(nsWindow, "setHidesOnDeactivate:", hidesOnDeactivate);
            SendBool(nsWindow, "setIgnoresMouseEvents:", false);
            objc_msgSend_long(nsWindow, sel_registerName("setLevel:"), 101L); // NSPopUpMenuWindowLevel
            // MoveToActiveSpace (1<<1) | Transient (1<<3) | IgnoresCycle (1<<4)
            SendUnsignedInteger(nsWindow, "setCollectionBehavior:", (nuint)((1 << 1) | (1 << 3) | (1 << 4)));
            ConfigurePopupVisualEffectViews(nsWindow, contentView, nsView, cornerRadius, isDark);
        });
        _ = shadowMargin;
        _ = contentWidth;
        _ = contentHeight;
    }

    /// <summary>
    /// Attaches the already-rendered popup window to <paramref name="parentWindow"/>, reveals it
    /// atomically without CoreAnimation transitions, and attaches its outer <c>WindowShadow.mm</c> shadow.
    /// </summary>
    public static void RevealPopupGlassWindow(
        MacWindow popupWindow,
        MacWindow? parentWindow,
        double cornerRadius)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var nsView = popupWindow.ViewHandle;
        if (nsView == IntPtr.Zero) return;
        var nsWindow = popupWindow.WindowHandle != IntPtr.Zero ? popupWindow.WindowHandle : SendIntPtr(nsView, "window");
        if (nsWindow == IntPtr.Zero) return;

        WithDisabledCoreAnimationActions(() =>
        {
            if (parentWindow != null)
            {
                var parentNsWindow = parentWindow.WindowHandle != IntPtr.Zero
                    ? parentWindow.WindowHandle
                    : (parentWindow.ViewHandle != IntPtr.Zero ? SendIntPtr(parentWindow.ViewHandle, "window") : IntPtr.Zero);
                if (parentNsWindow != IntPtr.Zero && parentNsWindow != nsWindow)
                {
                    var currentParent = SendIntPtr(nsWindow, "parentWindow");
                    if (currentParent != parentNsWindow)
                    {
                        if (currentParent != IntPtr.Zero)
                            SendIntPtrArg(currentParent, "removeChildWindow:", nsWindow);
                        objc_msgSend_addChildWindow(parentNsWindow, sel_registerName("addChildWindow:ordered:"), nsWindow, 1L); // NSWindowAbove
                    }
                }
            }

            objc_msgSend_double_void(nsWindow, sel_registerName("setAlphaValue:"), 1.0);
            SendVoid(nsWindow, "orderFrontRegardless");
            try { me_window_shadow_update(nsView, cornerRadius, true); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            SendVoid(nsWindow, "invalidateShadow");
        });
    }

    public static void SetWindowAlpha(MacWindow window, double alpha)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var nsView = window.ViewHandle;
        if (nsView == IntPtr.Zero) return;
        var nsWindow = window.WindowHandle != IntPtr.Zero ? window.WindowHandle : SendIntPtr(nsView, "window");
        if (nsWindow == IntPtr.Zero) return;
        objc_msgSend_double_void(nsWindow, sel_registerName("setAlphaValue:"), Math.Clamp(alpha, 0.0, 1.0));
    }

    public static void PreparePopupGlassWindow(
        MacWindow popupWindow,
        MacWindow? parentWindow,
        double shadowMargin,
        double cornerRadius,
        double contentWidth,
        double contentHeight,
        bool isDark,
        bool hidesOnDeactivate = false)
    {
        ConfigurePopupGlassWindowBeforeRender(
            popupWindow,
            shadowMargin,
            cornerRadius,
            contentWidth,
            contentHeight,
            isDark,
            hidesOnDeactivate);
        RevealPopupGlassWindow(popupWindow, parentWindow, cornerRadius);
    }

    public static void UpdatePopupGlassViewFrame(
        MacWindow popupWindow,
        double shadowMargin,
        double cornerRadius,
        double contentWidth,
        double contentHeight,
        bool isDark,
        bool updateShadow = true)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var nsView = popupWindow.ViewHandle;
        if (nsView == IntPtr.Zero) return;
        var nsWindow = popupWindow.WindowHandle != IntPtr.Zero ? popupWindow.WindowHandle : SendIntPtr(nsView, "window");
        WithDisabledCoreAnimationActions(() =>
        {
            if (nsWindow != IntPtr.Zero)
            {
                var clearColor = SendIntPtr(objc_getClass("NSColor"), "clearColor");
                var clearCgColor = clearColor == IntPtr.Zero ? IntPtr.Zero : SendIntPtr(clearColor, "CGColor");
                ApplyClearLayer(nsView, clearCgColor, cornerRadius);
                var contentView = SendIntPtr(nsWindow, "contentView");
                if (contentView != IntPtr.Zero && contentView != nsView)
                    ApplyClearLayer(contentView, clearCgColor, cornerRadius);
                ConfigurePopupVisualEffectViews(nsWindow, contentView, nsView, cornerRadius, isDark);
            }
            if (updateShadow)
            {
                try { me_window_shadow_update(nsView, cornerRadius, true); }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
            }
        });
        _ = shadowMargin;
        _ = contentWidth;
        _ = contentHeight;
    }

    private static void ConfigurePopupVisualEffectViews(
        IntPtr nsWindow,
        IntPtr contentView,
        IntPtr nsView,
        double cornerRadius,
        bool isDark)
    {
        const long NsVisualEffectBlendingModeBehindWindow = 0L;
        const long NsVisualEffectStateActive = 1L;
        const nuint NsViewWidthSizable = 2;
        const nuint NsViewHeightSizable = 16;

        var appearance = CreateNamedAppearance(isDark ? "NSAppearanceNameDarkAqua" : "NSAppearanceNameAqua");
        if (appearance != IntPtr.Zero)
            SendIntPtrArg(nsWindow, "setAppearance:", appearance);

        var vfxClass = objc_getClass("NSVisualEffectView");
        if (vfxClass == IntPtr.Zero) return;

        var root = contentView != IntPtr.Zero ? contentView : nsView;
        if (root == IntPtr.Zero) return;

        var queue = new Queue<(IntPtr View, int Depth)>();
        queue.Enqueue((root, 0));
        if (nsView != IntPtr.Zero && nsView != root)
            queue.Enqueue((nsView, 0));

        var seen = new HashSet<IntPtr>();
        var configuredCount = 0;
        while (queue.Count > 0 && seen.Count < 64)
        {
            var (view, depth) = queue.Dequeue();
            if (view == IntPtr.Zero || !seen.Add(view)) continue;

            if (objc_msgSend_bool(view, sel_registerName("isKindOfClass:"), vfxClass) != 0)
            {
                // Non-activating popup windows (CanActivate = false) lose behind-window blur
                // unless NSVisualEffectView.state is forced to NSVisualEffectStateActive (1).
                // Use HUDWindow (13) matching Avalonia so any region extending outside the main
                // window gets genuine translucent behind-window vibrancy in Light and Dark modes.
                ApplyVisualEffectViewConfig(view, PopupVisualEffectMaterial, NsVisualEffectBlendingModeBehindWindow, NsVisualEffectStateActive, appearance, cornerRadius);
                configuredCount++;
            }

            if (depth >= 8) continue;
            var subviews = SendIntPtr(view, "subviews");
            if (subviews == IntPtr.Zero) continue;
            var count = objc_msgSend_nuint_get(subviews, sel_registerName("count"));
            for (nuint i = 0; i < count && i < 16; i++)
            {
                var child = objc_msgSend_nuint_ret(subviews, sel_registerName("objectAtIndex:"), i);
                if (child != IntPtr.Zero)
                    queue.Enqueue((child, depth + 1));
            }
        }

        // If AwAUI did not insert an NSVisualEffectView (e.g. TransparentBackground skipped it),
        // install a managed behind-window NSVisualEffectView underneath nsView inside contentView.
        if (configuredCount == 0 && contentView != IntPtr.Zero && contentView != nsView)
        {
            var bounds = objc_msgSend_nsrect(contentView, sel_registerName("bounds"));
            IntPtr fallback;
            lock (PopupGlassLock)
                PopupGlassViews.TryGetValue(nsWindow, out fallback);

            if (fallback != IntPtr.Zero && SendIntPtr(fallback, "superview") != contentView)
                fallback = IntPtr.Zero;

            if (fallback == IntPtr.Zero)
            {
                var allocated = SendIntPtr(vfxClass, "alloc");
                fallback = objc_msgSend_initWithFrame(allocated, sel_registerName("initWithFrame:"), bounds);
                if (fallback != IntPtr.Zero)
                {
                    SendUnsignedInteger(fallback, "setAutoresizingMask:", NsViewWidthSizable | NsViewHeightSizable);
                    var relativeView = SendIntPtr(nsView, "superview") == contentView ? nsView : IntPtr.Zero;
                    objc_msgSend_addSubview_positioned_relativeTo(
                        contentView,
                        sel_registerName("addSubview:positioned:relativeTo:"),
                        fallback,
                        -1L, // NSWindowBelow
                        relativeView);
                    lock (PopupGlassLock)
                        PopupGlassViews[nsWindow] = fallback;
                }
            }
            else
            {
                objc_msgSend_setRect(fallback, sel_registerName("setFrame:"), bounds);
            }

            if (fallback != IntPtr.Zero)
                ApplyVisualEffectViewConfig(fallback, PopupVisualEffectMaterial, NsVisualEffectBlendingModeBehindWindow, NsVisualEffectStateActive, appearance, cornerRadius);
        }
    }

    private static void ApplyVisualEffectViewConfig(
        IntPtr view,
        long material,
        long blendingMode,
        long state,
        IntPtr appearance,
        double cornerRadius)
    {
        objc_msgSend_long(view, sel_registerName("setMaterial:"), material);
        objc_msgSend_long(view, sel_registerName("setBlendingMode:"), blendingMode);
        objc_msgSend_long(view, sel_registerName("setState:"), state);
        if (appearance != IntPtr.Zero)
            SendIntPtrArg(view, "setAppearance:", appearance);
        SendBool(view, "setWantsLayer:", true);
        var layer = SendIntPtr(view, "layer");
        if (layer != IntPtr.Zero)
        {
            objc_msgSend_double_void(layer, sel_registerName("setCornerRadius:"), cornerRadius);
            SendBool(layer, "setMasksToBounds:", cornerRadius > 0);
        }
    }

    private static IntPtr CreateNamedAppearance(string appearanceName)
    {
        var nsAppearanceClass = objc_getClass("NSAppearance");
        var nsStringClass = objc_getClass("NSString");
        if (nsAppearanceClass == IntPtr.Zero || nsStringClass == IntPtr.Zero)
            return IntPtr.Zero;

        var utf8 = Marshal.StringToCoTaskMemUTF8(appearanceName);
        try
        {
            var nsName = objc_msgSend_intptr_ret(nsStringClass, sel_registerName("stringWithUTF8String:"), utf8);
            if (nsName == IntPtr.Zero) return IntPtr.Zero;
            return objc_msgSend_intptr_ret(nsAppearanceClass, sel_registerName("appearanceNamed:"), nsName);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    public static void DetachChildPopupWindow(MacWindow popupWindow, MacWindow? parentWindow, double preserveCornerRadius = 10d)
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            var nsView = popupWindow.ViewHandle;
            var nsWindow = popupWindow.WindowHandle != IntPtr.Zero
                ? popupWindow.WindowHandle
                : (nsView != IntPtr.Zero ? SendIntPtr(nsView, "window") : IntPtr.Zero);
            if (nsWindow != IntPtr.Zero)
                objc_msgSend_double_void(nsWindow, sel_registerName("setAlphaValue:"), 0.0);
            if (nsView != IntPtr.Zero)
            {
                try { me_window_shadow_update(nsView, preserveCornerRadius, false); }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
            }
            if (nsWindow == IntPtr.Zero) return;
            var currentParent = SendIntPtr(nsWindow, "parentWindow");
            if (currentParent != IntPtr.Zero)
                SendIntPtrArg(currentParent, "removeChildWindow:", nsWindow);
            else if (parentWindow != null)
            {
                var parentNsWindow = parentWindow.WindowHandle != IntPtr.Zero
                    ? parentWindow.WindowHandle
                    : (parentWindow.ViewHandle != IntPtr.Zero ? SendIntPtr(parentWindow.ViewHandle, "window") : IntPtr.Zero);
                if (parentNsWindow != IntPtr.Zero)
                    SendIntPtrArg(parentNsWindow, "removeChildWindow:", nsWindow);
            }
        }
        catch { }
    }

    /// <summary>
    /// Converts a logical window-space rectangle inside <paramref name="window"/> to macOS
    /// global CGEvent screen coordinates (origin at top-left of the primary display).
    /// </summary>
    public static global::AwAUI.Rect WindowRectToScreenCg(MacWindow window, global::AwAUI.Rect localRect)
    {
        if (!OperatingSystem.IsMacOS()) return localRect;
        try
        {
            var nsWindow = window.WindowHandle != IntPtr.Zero
                ? window.WindowHandle
                : (window.ViewHandle != IntPtr.Zero ? SendIntPtr(window.ViewHandle, "window") : IntPtr.Zero);
            if (nsWindow == IntPtr.Zero) return localRect;

            var screens = objc_msgSend(objc_getClass("NSScreen"), sel_registerName("screens"));
            var primary = objc_msgSend_nuint_ret(screens, sel_registerName("objectAtIndex:"), 0);
            var primaryFrame = objc_msgSend_nsrect(primary, sel_registerName("frame"));
            var winFrame = objc_msgSend_nsrect(nsWindow, sel_registerName("frame"));

            var winTopCg = primaryFrame.Y + primaryFrame.Height - (winFrame.Y + winFrame.Height);
            var winLeftCg = winFrame.X;
            return new global::AwAUI.Rect(
                (float)(winLeftCg + localRect.X),
                (float)(winTopCg + localRect.Y),
                localRect.Width,
                localRect.Height);
        }
        catch
        {
            return localRect;
        }
    }

    public static global::AwAUI.Point CurrentMouseScreenCg()
    {
        if (!OperatingSystem.IsMacOS()) return default;
        try
        {
            var nsPoint = objc_msgSend_nspoint(objc_getClass("NSEvent"), sel_registerName("mouseLocation"));
            var screens = objc_msgSend(objc_getClass("NSScreen"), sel_registerName("screens"));
            var primary = objc_msgSend_nuint_ret(screens, sel_registerName("objectAtIndex:"), 0);
            var primaryFrame = objc_msgSend_nsrect(primary, sel_registerName("frame"));
            return new global::AwAUI.Point(
                (float)nsPoint.X,
                (float)(primaryFrame.Y + primaryFrame.Height - nsPoint.Y));
        }
        catch
        {
            return default;
        }
    }

    public static (double X, double Y) CurrentMouseAppKit()
    {
        if (!OperatingSystem.IsMacOS()) return (0, 0);
        try
        {
            var nsPoint = objc_msgSend_nspoint(objc_getClass("NSEvent"), sel_registerName("mouseLocation"));
            return (nsPoint.X, nsPoint.Y);
        }
        catch
        {
            return (0, 0);
        }
    }

    public static global::AwAUI.Rect GetWindowFrameScreenCg(MacWindow window)
        => WindowRectToScreenCg(window, new global::AwAUI.Rect(0, 0, (float)window.ClientSize.Width, (float)window.ClientSize.Height));

    /// <summary>
    /// Returns visible native preview NSView rectangles in the main window's top-left logical
    /// client coordinates. AwAUI hosts macOS PDF/QuickLook/AVKit previews inside a NativeViewHost
    /// clip wrapper (<c>ViewHandle → clipView → MEDocumentPreview → PDFView/QLPreviewView</c>).
    /// The wrapper may stay visible while the actual preview is hidden/occluded, so this walks the
    /// real preview views, verifies every ancestor's hidden state and effective alpha, intersects
    /// the preview with all ancestor clip bounds and converts the result into root coordinates.
    /// CGWindowListCreateImage composites visible native previews into the window bitmap, so
    /// callers can exclude only those regions before deriving glass slices.
    /// </summary>
    public static global::AwAUI.Rect[] GetNativePreviewClientRects(MacWindow window)
    {
        if (!OperatingSystem.IsMacOS())
            return [];
        var root = window.ViewHandle;
        if (root == IntPtr.Zero)
            return [];

        try
        {
            var rootWindow = SendIntPtr(root, "window");
            if (rootWindow == IntPtr.Zero)
                return [];

            var rects = new List<global::AwAUI.Rect>();
            var visited = 0;
            CollectVisibleNativePreviewRects(root, root, rootWindow, 0, ref visited, rects);
            return rects.ToArray();
        }
        catch
        {
            return [];
        }
    }

    internal readonly record struct NativePreviewViewGeometry(
        double FrameX,
        double FrameY,
        double FrameWidth,
        double FrameHeight,
        double BoundsWidth,
        double BoundsHeight,
        bool Flipped,
        bool Hidden,
        double Alpha);

    /// <summary>
    /// Pure geometry/visibility step: converts the preview view's visible bounds up through
    /// <paramref name="chainFromPreviewToRoot"/> (preview first, root last) into top-left root
    /// coordinates. Any hidden node, non-positive alpha product, empty bounds or clip-out
    /// returns <c>default</c>, so hidden/occluded previews are never sanitized.
    /// </summary>
    internal static global::AwAUI.Rect ComputeVisibleNativePreviewClientRect(
        IReadOnlyList<NativePreviewViewGeometry> chainFromPreviewToRoot)
    {
        if (chainFromPreviewToRoot == null || chainFromPreviewToRoot.Count == 0)
            return default;

        var preview = chainFromPreviewToRoot[0];
        if (preview.Hidden
            || preview.Alpha <= 0.01
            || preview.BoundsWidth <= 0.5
            || preview.BoundsHeight <= 0.5)
        {
            return default;
        }

        var alpha = preview.Alpha;
        var left = 0.0;
        var top = 0.0;
        var right = preview.BoundsWidth;
        var bottom = preview.BoundsHeight;

        for (var i = 1; i < chainFromPreviewToRoot.Count; i++)
        {
            var parent = chainFromPreviewToRoot[i];
            var child = chainFromPreviewToRoot[i - 1];
            if (parent.Hidden || parent.Alpha <= 0.01)
                return default;
            alpha *= parent.Alpha;
            if (alpha <= 0.01
                || parent.BoundsWidth <= 0.5
                || parent.BoundsHeight <= 0.5)
            {
                return default;
            }

            var scaleX = child.BoundsWidth > 0.5 ? child.FrameWidth / child.BoundsWidth : 1.0;
            var scaleY = child.BoundsHeight > 0.5 ? child.FrameHeight / child.BoundsHeight : 1.0;
            var rectW = (right - left) * scaleX;
            var rectH = (bottom - top) * scaleY;
            var rectX = left * scaleX + child.FrameX;
            var rectY = parent.Flipped
                ? top * scaleY + child.FrameY
                : parent.BoundsHeight - (child.FrameY + child.FrameHeight) + top * scaleY;

            var clippedLeft = Math.Max(0.0, rectX);
            var clippedTop = Math.Max(0.0, rectY);
            var clippedRight = Math.Min(parent.BoundsWidth, rectX + rectW);
            var clippedBottom = Math.Min(parent.BoundsHeight, rectY + rectH);
            if (clippedRight - clippedLeft <= 0.5 || clippedBottom - clippedTop <= 0.5)
                return default;

            left = clippedLeft;
            top = clippedTop;
            right = clippedRight;
            bottom = clippedBottom;
        }

        return new global::AwAUI.Rect(
            (float)left,
            (float)top,
            (float)(right - left),
            (float)(bottom - top));
    }

    private static void CollectVisibleNativePreviewRects(
        IntPtr root,
        IntPtr view,
        IntPtr rootWindow,
        int depth,
        ref int visited,
        List<global::AwAUI.Rect> rects)
    {
        if (view == IntPtr.Zero || depth > 12 || visited >= 512)
            return;
        var subviews = SendIntPtr(view, "subviews");
        if (subviews == IntPtr.Zero)
            return;

        var count = objc_msgSend_nuint_get(subviews, sel_registerName("count"));
        for (nuint i = 0; i < count && i < 64 && visited < 512; i++)
        {
            var child = objc_msgSend_nuint_ret(subviews, sel_registerName("objectAtIndex:"), i);
            if (child == IntPtr.Zero)
                continue;
            visited++;

            var isPreview = IsNativePreviewContainerView(child) || IsNativePreviewContentView(child);
            if (isPreview)
            {
                if (SendIntPtr(child, "window") == rootWindow)
                {
                    var chain = BuildNativePreviewAncestorChain(child, root);
                    if (chain != null)
                    {
                        var rect = ComputeVisibleNativePreviewClientRect(chain);
                        if (rect.Width > 0.5f && rect.Height > 0.5f)
                            rects.Add(rect);
                    }
                }
                // Inner PDFView/QLPreviewView/AVPlayerView belong to the same preview host;
                // never descend into a preview view and emit duplicate overlapping rectangles.
                continue;
            }

            CollectVisibleNativePreviewRects(root, child, rootWindow, depth + 1, ref visited, rects);
        }
    }

    private static List<NativePreviewViewGeometry>? BuildNativePreviewAncestorChain(IntPtr view, IntPtr root)
    {
        var chain = new List<NativePreviewViewGeometry>();
        var current = view;
        var guard = 0;
        while (current != IntPtr.Zero && guard++ < 32)
        {
            var frame = objc_msgSend_nsrect(current, sel_registerName("frame"));
            var bounds = objc_msgSend_nsrect(current, sel_registerName("bounds"));
            var flipped = objc_msgSend_bool(current, sel_registerName("isFlipped")) != 0;
            var hidden = objc_msgSend_bool(current, sel_registerName("isHiddenOrHasHiddenAncestor")) != 0;
            var alpha = objc_msgSend_double(current, sel_registerName("alphaValue"));
            chain.Add(new NativePreviewViewGeometry(
                frame.X,
                frame.Y,
                frame.Width,
                frame.Height,
                bounds.Width,
                bounds.Height,
                flipped,
                hidden,
                alpha));
            if (current == root)
                return chain;
            current = SendIntPtr(current, "superview");
        }
        return null;
    }

    internal static global::AwAUI.Rect NormalizeNativePreviewClientRect(
        double frameX,
        double frameY,
        double frameWidth,
        double frameHeight,
        double rootX,
        double rootY,
        double rootWidth,
        double rootHeight,
        bool rootFlipped)
    {
        if (rootWidth <= 0.5 || rootHeight <= 0.5 || frameWidth <= 0.5 || frameHeight <= 0.5)
            return default;

        var relX = frameX - rootX;
        var relY = frameY - rootY;
        var top = rootFlipped ? relY : rootHeight - relY - frameHeight;
        var left = Math.Max(0.0, relX);
        var clampedTop = Math.Max(0.0, top);
        var right = Math.Min(rootWidth, relX + frameWidth);
        var bottom = Math.Min(rootHeight, top + frameHeight);
        if (right - left <= 0.5 || bottom - clampedTop <= 0.5)
            return default;

        return new global::AwAUI.Rect(
            (float)left,
            (float)clampedTop,
            (float)(right - left),
            (float)(bottom - clampedTop));
    }

    private static bool IsNativePreviewContainerView(IntPtr view)
        => IsViewKindOf(view, "MEDocumentPreview") || IsViewKindOf(view, "MEVideoPreview");

    private static bool IsNativePreviewContentView(IntPtr view)
        => IsViewKindOf(view, "QLPreviewView") || IsViewKindOf(view, "PDFView") || IsViewKindOf(view, "AVPlayerView");

    private static bool IsViewKindOf(IntPtr view, string className)
    {
        var cls = object_getClass(view);
        for (var depth = 0; cls != IntPtr.Zero && depth < 12; depth++)
        {
            var namePtr = class_getName(cls);
            if (namePtr != IntPtr.Zero)
            {
                var name = Marshal.PtrToStringUTF8(namePtr);
                if (string.Equals(name, className, StringComparison.Ordinal))
                    return true;
            }
            cls = class_getSuperclass(cls);
        }
        return false;
    }

    public static void SetWindowFrameScreenCg(MacWindow window, double cgX, double cgY, double width, double height)
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            var nsWindow = window.WindowHandle != IntPtr.Zero
                ? window.WindowHandle
                : (window.ViewHandle != IntPtr.Zero ? SendIntPtr(window.ViewHandle, "window") : IntPtr.Zero);
            if (nsWindow == IntPtr.Zero) return;
            var screens = objc_msgSend(objc_getClass("NSScreen"), sel_registerName("screens"));
            var primary = objc_msgSend_nuint_ret(screens, sel_registerName("objectAtIndex:"), 0);
            var primaryFrame = objc_msgSend_nsrect(primary, sel_registerName("frame"));
            var appKitY = primaryFrame.Y + primaryFrame.Height - (cgY + height);
            var rect = new NsRect(cgX, appKitY, width, height);
            objc_msgSend_setFrame_display(nsWindow, sel_registerName("setFrame:display:"), rect, true);
        }
        catch { }
    }

    public static void EnsureKeyAndFirstResponder(MacWindow window)
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            var nsView = window.ViewHandle;
            var nsWindow = window.WindowHandle != IntPtr.Zero
                ? window.WindowHandle
                : (nsView != IntPtr.Zero ? SendIntPtr(nsView, "window") : IntPtr.Zero);
            var app = objc_msgSend(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
            if (app != IntPtr.Zero)
                objc_msgSend_setBool(app, sel_registerName("activateIgnoringOtherApps:"), true);
            if (nsWindow != IntPtr.Zero)
            {
                objc_msgSend_intptr(nsWindow, sel_registerName("makeKeyAndOrderFront:"), IntPtr.Zero);
                if (nsView != IntPtr.Zero)
                    objc_msgSend_getBool_intptr(nsWindow, sel_registerName("makeFirstResponder:"), nsView);
            }
        }
        catch { }
    }

    public static string DescribeKeyState(MacWindow window)
    {
        if (!OperatingSystem.IsMacOS()) return "non-mac";
        try
        {
            var nsWindow = window.WindowHandle != IntPtr.Zero
                ? window.WindowHandle
                : (window.ViewHandle != IntPtr.Zero ? SendIntPtr(window.ViewHandle, "window") : IntPtr.Zero);
            var app = objc_msgSend(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
            var appActive = app != IntPtr.Zero && objc_msgSend_bool(app, sel_registerName("isActive")) != 0;
            var isKey = nsWindow != IntPtr.Zero && objc_msgSend_bool(nsWindow, sel_registerName("isKeyWindow")) != 0;
            var canKey = nsWindow != IntPtr.Zero && objc_msgSend_bool(nsWindow, sel_registerName("canBecomeKeyWindow")) != 0;
            var fr = nsWindow != IntPtr.Zero ? SendIntPtr(nsWindow, "firstResponder") : IntPtr.Zero;
            var sameView = fr == window.ViewHandle;
            var frClass = fr != IntPtr.Zero ? objc_msgSend(fr, sel_registerName("className")) : IntPtr.Zero;
            var frNamePtr = frClass != IntPtr.Zero ? objc_msgSend(frClass, sel_registerName("UTF8String")) : IntPtr.Zero;
            var frName = frNamePtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(frNamePtr) ?? "?" : "null";
            var nsClsName = "?";
            if (nsWindow != IntPtr.Zero)
            {
                var wc = object_getClass(nsWindow);
                var wn = wc != IntPtr.Zero ? class_getName(wc) : IntPtr.Zero;
                nsClsName = wn != IntPtr.Zero ? Marshal.PtrToStringUTF8(wn) ?? "?" : "?";
            }
            return $"cls={nsClsName} appActive={appActive} isKey={isKey} canKey={canKey} fr={frName} frIsView={sameView}";
        }
        catch (Exception ex) { return "err:" + ex.Message; }
    }

    public static void SetWindowLevel(MacWindow window, long level)
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            var nsWindow = window.WindowHandle != IntPtr.Zero
                ? window.WindowHandle
                : (window.ViewHandle != IntPtr.Zero ? SendIntPtr(window.ViewHandle, "window") : IntPtr.Zero);
            if (nsWindow != IntPtr.Zero)
                objc_msgSend_long(nsWindow, sel_registerName("setLevel:"), level);
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NsPoint(double x, double y)
    {
        public readonly double X = x;
        public readonly double Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NsRect(double x, double y, double width, double height)
    {
        public readonly double X = x;
        public readonly double Y = y;
        public readonly double Width = width;
        public readonly double Height = height;
    }

    private static int _awWindowKeyPatched;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static byte AlwaysReturnYes(IntPtr self, IntPtr sel) => 1;

    private static unsafe void EnsureAwAUIWindowCanBecomeKey(IntPtr nsWindow)
    {
        if (System.Threading.Interlocked.CompareExchange(ref _awWindowKeyPatched, 1, 0) != 0)
            return;
        try
        {
            var panelCls = objc_getClass("NSPanel");
            var targetCls = objc_getClass("AwAUIWindow");
            if (targetCls == IntPtr.Zero)
                targetCls = object_getClass(nsWindow);
            if (targetCls == IntPtr.Zero) return;
            // Never patch NSPanel / AwAUINonActivatingPanel used by FileDeliveryDropWindow!
            if (panelCls != IntPtr.Zero && objc_msgSend_bool(nsWindow, sel_registerName("isKindOfClass:"), panelCls) != 0)
            {
                System.Threading.Volatile.Write(ref _awWindowKeyPatched, 0);
                return;
            }
            delegate* unmanaged[Cdecl]<IntPtr, IntPtr, byte> fn = &AlwaysReturnYes;
            class_replaceMethod(targetCls, sel_registerName("canBecomeKeyWindow"), (IntPtr)fn, "c@:");
            class_replaceMethod(targetCls, sel_registerName("canBecomeMainWindow"), (IntPtr)fn, "c@:");
            var instCls = object_getClass(nsWindow);
            if (instCls != IntPtr.Zero && instCls != targetCls)
            {
                class_replaceMethod(instCls, sel_registerName("canBecomeKeyWindow"), (IntPtr)fn, "c@:");
                class_replaceMethod(instCls, sel_registerName("canBecomeMainWindow"), (IntPtr)fn, "c@:");
            }
        }
        catch
        {
            System.Threading.Volatile.Write(ref _awWindowKeyPatched, 0);
        }
    }

    public static void PrepareWindow(MacWindow window)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var nsView = window.ViewHandle;
        if (nsView == IntPtr.Zero) return;
        try
        {
            var nsWindow = window.WindowHandle != IntPtr.Zero ? window.WindowHandle : SendIntPtr(nsView, "window");
            me_window_chrome_prepare(nsView);
            if (nsWindow == IntPtr.Zero) return;

            HideStandardWindowButtons(nsWindow);

            var styleMask = (nuint)SendIntPtr(nsWindow, "styleMask");
            var isFullScreen = (styleMask & NsWindowStyleFullScreen) != 0;
            if (!isFullScreen && (styleMask & NsWindowStyleTitled) != 0)
            {
                SendUnsignedInteger(nsWindow, "setStyleMask:",
                    styleMask & ~(NsWindowStyleTitled | NsWindowStyleTexturedBackground));
            }
            EnsureAwAUIWindowCanBecomeKey(nsWindow);
            HideStandardWindowButtons(nsWindow);

            SendBool(nsWindow, "setHasShadow:", false);
            SendBool(nsWindow, "setOpaque:", false);

            var clearColor = SendIntPtr(objc_getClass("NSColor"), "clearColor");
            if (clearColor != IntPtr.Zero)
                SendIntPtrArg(nsWindow, "setBackgroundColor:", clearColor);
            var clearCgColor = clearColor == IntPtr.Zero ? IntPtr.Zero : SendIntPtr(clearColor, "CGColor");
            ApplyClearLayer(nsView, clearCgColor, isFullScreen ? 0d : 14d);

            var contentView = SendIntPtr(nsWindow, "contentView");
            if (contentView != IntPtr.Zero && contentView != nsView)
                ApplyClearLayer(contentView, clearCgColor, 0d);

            me_window_shadow_update(nsView, isFullScreen ? 0d : 14d, !isFullScreen);
            SendVoid(nsWindow, "invalidateShadow");

            if (SendIntPtr(nsWindow, "firstResponder") != nsView)
                objc_msgSend_getBool_intptr(nsWindow, sel_registerName("makeFirstResponder:"), nsView);
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    public static void SyncWindowChromeState(MacWindow macWindow, bool isFullScreen, bool isActive)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var nsView = macWindow.ViewHandle;
        if (nsView == IntPtr.Zero) return;
        try
        {
            var nsWindow = macWindow.WindowHandle != IntPtr.Zero ? macWindow.WindowHandle : SendIntPtr(nsView, "window");
            var radius = isFullScreen ? 0d : 14d;
            var clearColor = SendIntPtr(objc_getClass("NSColor"), "clearColor");
            var clearCgColor = clearColor == IntPtr.Zero ? IntPtr.Zero : SendIntPtr(clearColor, "CGColor");

            ApplyClearLayer(nsView, clearCgColor, radius);
            if (nsWindow != IntPtr.Zero)
            {
                var contentView = SendIntPtr(nsWindow, "contentView");
                if (contentView != IntPtr.Zero && contentView != nsView)
                    ApplyClearLayer(contentView, clearCgColor, 0d);
                HideStandardWindowButtons(nsWindow);
                SendBool(nsWindow, "setHasShadow:", false);
            }

            me_window_shadow_update(nsView, radius, !isFullScreen);
            if (nsWindow != IntPtr.Zero)
                SendVoid(nsWindow, "invalidateShadow");
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    public static void UpdateShadow(MacWindow window, double cornerRadius, bool visible)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var nsView = window.ViewHandle;
        if (nsView == IntPtr.Zero) return;
        try { me_window_shadow_update(nsView, cornerRadius, visible); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    public static bool IsFullScreen(MacWindow window)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            var nsWindow = window.WindowHandle != IntPtr.Zero
                ? window.WindowHandle
                : (window.ViewHandle != IntPtr.Zero ? SendIntPtr(window.ViewHandle, "window") : IntPtr.Zero);
            if (nsWindow == IntPtr.Zero) return false;
            var styleMask = (nuint)SendIntPtr(nsWindow, "styleMask");
            return (styleMask & NsWindowStyleFullScreen) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Subscribes to the exact NSWindow's did-resign-key and will-close notifications.
    /// The callback runs synchronously on the notification's posting thread (normally main)
    /// without requesting or waiting for a UI frame.
    /// </summary>
    public static IDisposable? ObserveWindowResignKey(global::AwAUI.UI.Window window, Action onResignKey)
    {
        if (!OperatingSystem.IsMacOS() || onResignKey == null || window.IsClosed) return null;
        if (window.Host?.Window is not MacWindow macWindow) return null;
        var nsView = macWindow.ViewHandle;
        if (nsView == IntPtr.Zero) return null;
        try
        {
            return WindowResignKeySubscription.TryCreate(nsView, onResignKey);
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    private sealed class WindowResignKeySubscription : IDisposable
    {
        private readonly WindowResignKeyCallback _callback;
        private readonly Action _onResignKey;
        private IntPtr _nativeHandle;
        private int _disposed;

        private WindowResignKeySubscription(IntPtr nsView, Action onResignKey)
        {
            _onResignKey = onResignKey;
            _callback = OnResignKey;
            _nativeHandle = me_window_resign_key_observe(nsView, _callback);
        }

        public static WindowResignKeySubscription? TryCreate(IntPtr nsView, Action onResignKey)
        {
            var subscription = new WindowResignKeySubscription(nsView, onResignKey);
            if (subscription._nativeHandle != IntPtr.Zero) return subscription;
            subscription.Dispose();
            return null;
        }

        private void OnResignKey()
        {
            if (System.Threading.Volatile.Read(ref _disposed) != 0) return;
            try { _onResignKey(); } catch { }
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0) return;
            var handle = _nativeHandle;
            _nativeHandle = IntPtr.Zero;
            if (handle != IntPtr.Zero)
            {
                try { me_window_resign_key_unobserve(handle); } catch { }
            }
            GC.KeepAlive(_callback);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void WindowResignKeyCallback();

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr me_window_resign_key_observe(IntPtr nsView, WindowResignKeyCallback callback);

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_window_resign_key_unobserve(IntPtr handle);

    public static bool? TryIsCurrentMouseDoubleClick()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        try
        {
            return MacExplorerCurrentLeftMouseClickCount() == 2;
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    /// <summary>
    /// Queries macOS NSWorkspace.sharedWorkspace.accessibilityDisplayShouldReduceMotion directly.
    /// </summary>
    public static bool PrefersReducedMotion
    {
        get
        {
            if (!OperatingSystem.IsMacOS()) return false;
            try
            {
                var cls = objc_getClass("NSWorkspace");
                if (cls == IntPtr.Zero) return false;
                var ws = objc_msgSend(cls, sel_registerName("sharedWorkspace"));
                if (ws == IntPtr.Zero) return false;
                return objc_msgSend_bool(ws, sel_registerName("accessibilityDisplayShouldReduceMotion")) != 0;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Queries macOS NSEvent.doubleClickInterval (clamped safely to [200ms, 1000ms]).
    /// </summary>
    public static int SystemDoubleClickIntervalMs
    {
        get
        {
            if (!OperatingSystem.IsMacOS()) return 500;
            try
            {
                var cls = objc_getClass("NSEvent");
                if (cls == IntPtr.Zero) return 500;
                var seconds = objc_msgSend_double(cls, sel_registerName("doubleClickInterval"));
                if (double.IsNaN(seconds) || seconds <= 0) return 500;
                return Math.Clamp((int)Math.Round(seconds * 1000.0), 200, 1000);
            }
            catch
            {
                return 500;
            }
        }
    }

    private static void HideStandardWindowButtons(IntPtr nsWindow)
    {
        var sel = sel_registerName("standardWindowButton:");
        foreach (var btnId in new[] { NsWindowCloseButton, NsWindowMiniaturizeButton, NsWindowZoomButton })
        {
            var btn = objc_msgSend_nuint_ret(nsWindow, sel, btnId);
            if (btn != IntPtr.Zero)
                SendBool(btn, "setHidden:", true);
        }
    }

    private static void WithDisabledCoreAnimationActions(Action action)
    {
        var caTransaction = objc_getClass("CATransaction");
        if (caTransaction == IntPtr.Zero)
        {
            action();
            return;
        }
        SendVoid(caTransaction, "begin");
        SendBool(caTransaction, "setDisableActions:", true);
        try
        {
            action();
        }
        finally
        {
            SendVoid(caTransaction, "commit");
        }
    }

    private static void ApplyClearLayer(IntPtr nsView, IntPtr clearCgColor, double cornerRadius)
    {
        SendBool(nsView, "setWantsLayer:", true);
        var layer = SendIntPtr(nsView, "layer");
        if (layer == IntPtr.Zero) return;
        ConfigureClearCaLayer(layer, clearCgColor, cornerRadius);
        var sublayers = SendIntPtr(layer, "sublayers");
        if (sublayers == IntPtr.Zero) return;
        var count = objc_msgSend_nuint_get(sublayers, sel_registerName("count"));
        for (nuint i = 0; i < count && i < 8; i++)
        {
            var sub = objc_msgSend_nuint_ret(sublayers, sel_registerName("objectAtIndex:"), i);
            if (sub != IntPtr.Zero)
                ConfigureClearCaLayer(sub, clearCgColor, cornerRadius);
        }
    }

    private static void ConfigureClearCaLayer(IntPtr layer, IntPtr clearCgColor, double cornerRadius)
    {
        SendBool(layer, "setOpaque:", false);
        if (clearCgColor != IntPtr.Zero)
            SendIntPtrArg(layer, "setBackgroundColor:", clearCgColor);
        objc_msgSend_double_void(layer, sel_registerName("setCornerRadius:"), cornerRadius);
        SendBool(layer, "setMasksToBounds:", cornerRadius > 0);
    }

    private static IntPtr SendIntPtr(IntPtr receiver, string selector)
        => receiver == IntPtr.Zero ? IntPtr.Zero : objc_msgSend(receiver, sel_registerName(selector));

    private static void SendVoid(IntPtr receiver, string selector)
    {
        if (receiver != IntPtr.Zero)
            objc_msgSend_void(receiver, sel_registerName(selector));
    }

    private static void SendBool(IntPtr receiver, string selector, bool value)
    {
        if (receiver != IntPtr.Zero)
            objc_msgSend_setBool(receiver, sel_registerName(selector), value);
    }

    private static void SendIntPtrArg(IntPtr receiver, string selector, IntPtr arg)
    {
        if (receiver != IntPtr.Zero && arg != IntPtr.Zero)
            objc_msgSend_intptr(receiver, sel_registerName(selector), arg);
    }

    private static void SendUnsignedInteger(IntPtr receiver, string selector, nuint value)
    {
        if (receiver != IntPtr.Zero)
            objc_msgSend_nuint(receiver, sel_registerName(selector), value);
    }

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_window_chrome_prepare(IntPtr nsView);

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_window_shadow_update(IntPtr nsView, double radius, [MarshalAs(UnmanagedType.I1)] bool visible);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeDragSessionCallback(IntPtr context, int phase, double x, double y, int operation);

    private static readonly NativeDragSessionCallback DragSessionCallback = OnNativeDragSession;

    private static global::AwAUI.Platform.DragDropEffects MapDragOperation(int operation)
        => (operation & 1) != 0 ? global::AwAUI.Platform.DragDropEffects.Copy
            : (operation & 16) != 0 ? global::AwAUI.Platform.DragDropEffects.Move
            : (operation & 2) != 0 ? global::AwAUI.Platform.DragDropEffects.Link
            : global::AwAUI.Platform.DragDropEffects.None;

    private static void OnNativeDragSession(IntPtr context, int phase, double x, double y, int operation)
    {
        if (context == IntPtr.Zero) return;
        var handle = GCHandle.FromIntPtr(context);
        try
        {
            var eff = MapDragOperation(operation);
            if (handle.Target is Action<int, double, double, global::AwAUI.Platform.DragDropEffects> onPhase)
            {
                onPhase(phase, x, y, eff);
            }
            else if (phase == 2 && handle.Target is Action<global::AwAUI.Platform.DragDropEffects> onEnded)
            {
                onEnded(eff);
            }
        }
        catch { }
        finally
        {
            if (phase == 2) handle.Free();
        }
    }

    public const double NativeDragImageDisplaySizePt = 64.0;

    /// <summary>
    /// Computes the AppKit dragging-frame origin so a <paramref name="displaySizePt"/>×<paramref name="displaySizePt"/>
    /// preview image is centered directly under the cursor in either flipped or unflipped NSView coordinates.
    /// </summary>
    public static (double OriginX, double OriginY) ComputeNativeDragFrameOrigin(
        double cursorViewX,
        double cursorViewY,
        double displaySizePt = NativeDragImageDisplaySizePt)
        => (cursorViewX - displaySizePt * 0.5, cursorViewY - displaySizePt * 0.5);

    /// <summary>
    /// Starts a genuine AppKit <c>NSDraggingSession</c> backed by real <c>NSURL</c> items via
    /// <c>MacExplorerBeginFileDragPixels</c>, preserving background window z-order and driving
    /// the menu bar File Delivery staging window automatically.
    /// </summary>
    public static bool TryBeginNativeFileDrag(
        global::AwAUI.UI.Element source,
        IReadOnlyList<string> paths,
        global::AwAUI.Platform.DragVisual? visual,
        global::AwAUI.Platform.DragDropEffects allowedEffects,
        Action<global::AwAUI.Platform.DragDropEffects>? onEnded)
    {
        if (!OperatingSystem.IsMacOS() || paths.Count == 0 || visual?.Image == null)
            return false;

        var macWindow = source.Root?.Host?.Window as MacWindow;
        var nsView = macWindow?.ViewHandle ?? IntPtr.Zero;
        if (nsView == IntPtr.Zero)
            return false;

        var mouse = CurrentMouseScreenCg();
        var winRect = GetWindowFrameScreenCg(macWindow!);
        var localPoint = new global::AwAUI.Point(mouse.X - winRect.X, mouse.Y - winRect.Y);
        var started = StartNativeFileDragCore(macWindow!, nsView, paths, visual, allowedEffects, localPoint, onEnded);
        if (started)
            visual.Image.Dispose();
        return started;
    }

    /// <summary>
    /// Starts a native AppKit <c>NSDraggingSession</c> from a <see cref="global::AwAUI.UI.Window"/>
    /// at <paramref name="windowPoint"/> and forwards every drag phase
    /// (<c>0=Started</c>, <c>1=Moved</c>, <c>2=Ended</c>), raw screen coordinates, and mapped
    /// <see cref="global::AwAUI.Platform.DragDropEffects"/> directly from <c>NativeFileDrag.mm</c>.
    /// </summary>
    public static bool TryBeginNativeFileDrag(
        global::AwAUI.UI.Window topLevel,
        IReadOnlyList<string> paths,
        bool copyOnly,
        global::AwAUI.Point windowPoint,
        Action<int, double, double, global::AwAUI.Platform.DragDropEffects>? onPhaseChanged,
        global::AwAUI.Platform.DragVisual? visual = null)
    {
        if (!OperatingSystem.IsMacOS() || paths.Count == 0)
            return false;

        var macWindow = topLevel.Host?.Window as MacWindow;
        var nsView = macWindow?.ViewHandle ?? IntPtr.Zero;
        if (nsView == IntPtr.Zero)
            return false;

        var ownsVisual = visual?.Image == null;
        if (ownsVisual)
        {
            var primaryIsDir = System.IO.Directory.Exists(paths[0]);
            visual = global::MacExplorer.AwAUI.Services.FileDragService.CreateDragVisual(paths, primaryIsDirectory: primaryIsDir);
        }
        if (visual?.Image == null)
            return false;

        var allowedEffects = copyOnly
            ? global::AwAUI.Platform.DragDropEffects.Copy
            : (global::AwAUI.Platform.DragDropEffects.Copy
                | global::AwAUI.Platform.DragDropEffects.Move
                | global::AwAUI.Platform.DragDropEffects.Link);

        var started = false;
        try
        {
            started = StartNativeFileDragCore(macWindow!, nsView, paths, visual, allowedEffects, windowPoint, onPhaseChanged);
            return started;
        }
        finally
        {
            if (ownsVisual || started)
                visual.Image.Dispose();
        }
    }

    private static bool StartNativeFileDragCore(
        MacWindow macWindow,
        IntPtr nsView,
        IReadOnlyList<string> paths,
        global::AwAUI.Platform.DragVisual visual,
        global::AwAUI.Platform.DragDropEffects allowedEffects,
        global::AwAUI.Point windowPoint,
        object? callbackTarget)
    {
        byte[] payload;
        using (var ms = new System.IO.MemoryStream())
        {
            foreach (var p in paths)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                var bytes = System.Text.Encoding.UTF8.GetBytes(p);
                ms.Write(bytes);
                ms.WriteByte(0);
            }
            payload = ms.ToArray();
        }
        if (payload.Length == 0 || visual.Image == null) return false;

        var bmp = visual.Image;
        var rgba = bmp.ToRgbaUnpremultiplied();
        if (rgba == null || rgba.Length < bmp.Width * bmp.Height * 4) return false;

        // Premultiply alpha for NSDeviceRGBColorSpace NSBitmapImageRep
        var premul = new byte[bmp.Width * bmp.Height * 4];
        for (var i = 0; i < premul.Length; i += 4)
        {
            var a = rgba[i + 3];
            premul[i] = (byte)((rgba[i] * a + 127) / 255);
            premul[i + 1] = (byte)((rgba[i + 1] * a + 127) / 255);
            premul[i + 2] = (byte)((rgba[i + 2] * a + 127) / 255);
            premul[i + 3] = a;
        }

        var isFlipped = objc_msgSend_bool(nsView, sel_registerName("isFlipped")) != 0;
        var nsWindow = macWindow.WindowHandle != IntPtr.Zero
            ? macWindow.WindowHandle
            : SendIntPtr(nsView, "window");

        double cursorViewX;
        double cursorViewY;
        if (nsWindow != IntPtr.Zero)
        {
            // Read AppKit logical-point frame & live mouse location directly — zero CG conversion or Retina scale mismatch.
            var winFrame = objc_msgSend_nsrect(nsWindow, sel_registerName("frame"));
            var mouseAppKit = objc_msgSend_nspoint(objc_getClass("NSEvent"), sel_registerName("mouseLocation"));
            cursorViewX = mouseAppKit.X - winFrame.X;
            cursorViewY = isFlipped
                ? (winFrame.Y + winFrame.Height - mouseAppKit.Y)
                : (mouseAppKit.Y - winFrame.Y);
        }
        else
        {
            var bounds = objc_msgSend_nsrect(nsView, sel_registerName("bounds"));
            var viewH = bounds.Height > 0 ? bounds.Height : macWindow.ClientSize.Height;
            cursorViewX = windowPoint.X;
            cursorViewY = isFlipped ? windowPoint.Y : viewH - windowPoint.Y;
        }

        var (dragX, dragY) = ComputeNativeDragFrameOrigin(cursorViewX, cursorViewY, NativeDragImageDisplaySizePt);

        var opMask = 0;
        if (allowedEffects.HasFlag(global::AwAUI.Platform.DragDropEffects.Copy)) opMask |= 1;
        if (allowedEffects.HasFlag(global::AwAUI.Platform.DragDropEffects.Link)) opMask |= 2;
        if (allowedEffects.HasFlag(global::AwAUI.Platform.DragDropEffects.Move)) opMask |= 16;

        GCHandle handle = default;
        var started = false;
        try
        {
            if (callbackTarget != null) handle = GCHandle.Alloc(callbackTarget);
            unsafe
            {
                fixed (byte* pxPtr = premul)
                {
                    started = MacExplorerBeginFileDragPixels(
                        nsView,
                        dragX,
                        dragY,
                        payload,
                        payload.Length,
                        (IntPtr)pxPtr,
                        bmp.Width,
                        bmp.Height,
                        bmp.Width * 4,
                        opMask,
                        callbackTarget != null ? GCHandle.ToIntPtr(handle) : IntPtr.Zero,
                        callbackTarget != null ? DragSessionCallback : null) != 0;
                }
            }
            return started;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        finally
        {
            if (!started && handle.IsAllocated) handle.Free();
        }
    }

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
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
        int operationMask,
        IntPtr callbackContext,
        NativeDragSessionCallback? callback);

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MacExplorerPrepareBrowserDrag(IntPtr nsView, CanDelayDragCallback callback);

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MacExplorerDetachBrowserDrag(IntPtr nsView);

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MacExplorerCurrentLeftMouseClickCount();

    [DllImport(LibObjC)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(LibObjC)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(LibObjC)]
    private static extern IntPtr object_getClass(IntPtr obj);

    [DllImport(LibObjC)]
    private static extern IntPtr class_getName(IntPtr cls);

    [DllImport(LibObjC)]
    private static extern IntPtr class_getSuperclass(IntPtr cls);

    [DllImport(LibObjC)]
    private static extern IntPtr class_replaceMethod(IntPtr cls, IntPtr sel, IntPtr imp, string types);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr sel);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern int objc_msgSend_int(IntPtr receiver, IntPtr sel);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern byte objc_msgSend_bool(IntPtr receiver, IntPtr sel);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern byte objc_msgSend_bool(IntPtr receiver, IntPtr sel, IntPtr arg);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void(IntPtr receiver, IntPtr sel);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_setBool(IntPtr receiver, IntPtr sel, [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool objc_msgSend_getBool_intptr(IntPtr receiver, IntPtr sel, IntPtr arg);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_intptr(IntPtr receiver, IntPtr sel, IntPtr arg);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_long(IntPtr receiver, IntPtr sel, long value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_nuint(IntPtr receiver, IntPtr sel, nuint value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_nuint_ret(IntPtr receiver, IntPtr sel, nuint value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern double objc_msgSend_double(IntPtr receiver, IntPtr sel);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_double_void(IntPtr receiver, IntPtr sel, double value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern NsRect objc_msgSend_nsrect(IntPtr receiver, IntPtr sel);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern NsPoint objc_msgSend_nspoint(IntPtr receiver, IntPtr sel);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_setFrame_display(IntPtr receiver, IntPtr sel, NsRect frame, [MarshalAs(UnmanagedType.I1)] bool display);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_initWithFrame(IntPtr receiver, IntPtr sel, NsRect frame);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_setRect(IntPtr receiver, IntPtr sel, NsRect rect);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern nuint objc_msgSend_nuint_get(IntPtr receiver, IntPtr sel);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_intptr_ret(IntPtr receiver, IntPtr sel, IntPtr arg);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_addChildWindow(IntPtr receiver, IntPtr sel, IntPtr child, long ordered);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_addSubview_positioned_relativeTo(IntPtr receiver, IntPtr sel, IntPtr subview, long place, IntPtr otherView);
}
