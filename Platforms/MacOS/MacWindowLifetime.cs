using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Platform;
using Avalonia.VisualTree;

namespace MacExplorer.Platforms.MacOS;

/// <summary>Releases retained macOS callbacks and stale accessibility wrappers after a window closes.</summary>
internal static class MacWindowLifetime
{
    private const string WrapperType = "Avalonia.Native.AvnAutomationPeer, Avalonia.Native";
    private const string PeerType = "Avalonia.Automation.Peers.AutomationPeer, Avalonia.Controls";
    private const string WrapperTableType =
        "System.Runtime.CompilerServices.ConditionalWeakTable`2[[" + PeerType + "],[" + WrapperType + "]]";
    private const string WrapperEntryType =
        "System.Collections.Generic.KeyValuePair`2[[" + PeerType + "],[" + WrapperType + "]]";

    private static readonly bool Supported = OperatingSystem.IsMacOS()
        && typeof(AvaloniaNativePlatformOptions).Assembly.GetName().Version == new Version(12, 2, 2, 0);
    private static readonly AutomationPeer DetachedPeer = new DisconnectedPeer();

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_inner")]
    private static extern ref AutomationPeer GetInner([UnsafeAccessorType(WrapperType)] object wrapper);

    // The native wrapper is internal. The constant closed generic names give the
    // trimmer and AOT compiler the concrete entry getters and Remove overload.
    private static class WrapperTable
    {
        internal static readonly IEnumerable Entries = GetEntries();
        internal static readonly MethodInfo Remove = Type.GetType(WrapperTableType, throwOnError: true)!
            .GetMethod(nameof(ConditionalWeakTable<AutomationPeer, object>.Remove), [typeof(AutomationPeer)])!;
        internal static readonly (PropertyInfo Key, PropertyInfo Value) Entry = GetEntryProperties();

        [DynamicDependency("s_wrappers", "Avalonia.Native.AvnAutomationPeer", "Avalonia.Native")]
        private static IEnumerable GetEntries() => (IEnumerable)Type.GetType(WrapperType, throwOnError: true)!
            .GetField("s_wrappers", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

        private static (PropertyInfo, PropertyInfo) GetEntryProperties()
        {
            var type = Type.GetType(WrapperEntryType, throwOnError: true)!;
            return (type.GetProperty(nameof(KeyValuePair<AutomationPeer, object>.Key))!,
                type.GetProperty(nameof(KeyValuePair<AutomationPeer, object>.Value))!);
        }
    }

    private sealed class DisconnectedPeer() : ControlAutomationPeer(new Control { IsVisible = false, IsEnabled = false })
    {
        protected override bool IsControlElementCore() => false;
        protected override bool IsContentElementCore() => false;
        protected override string GetNameCore() => string.Empty;
        protected override string GetClassNameCore() => string.Empty;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SetInputRoot")]
    private static extern void SetInputRoot(ITopLevelImpl platform, IInputRoot? root);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Input")]
    private static extern void SetInput(ITopLevelImpl platform, Action<RawInputEventArgs>? callback);

    private const string PaintCallbackType =
        "System.Action`1[[System.Nullable`1[[Avalonia.Platform.ITopLevelImpl+PaintOptions, Avalonia.Controls]]]]";

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Paint")]
    private static extern void SetPaint(ITopLevelImpl platform, [UnsafeAccessorType(PaintCallbackType)] object? callback);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Resized")]
    private static extern void SetResized(ITopLevelImpl platform, Action<Size, WindowResizeReason>? callback);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ScalingChanged")]
    private static extern void SetScalingChanged(ITopLevelImpl platform, Action<double>? callback);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_TransparencyLevelChanged")]
    private static extern void SetTransparencyLevelChanged(ITopLevelImpl platform, Action<WindowTransparencyLevel>? callback);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Closed")]
    private static extern void SetClosed(ITopLevelImpl platform, Action? callback);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_LostFocus")]
    private static extern void SetLostFocus(ITopLevelImpl platform, Action? callback);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Deactivated")]
    private static extern void SetDeactivated(IWindowBaseImpl platform, Action? callback);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Activated")]
    private static extern void SetActivated(IWindowBaseImpl platform, Action? callback);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_PositionChanged")]
    private static extern void SetPositionChanged(IWindowBaseImpl platform, Action<PixelPoint>? callback);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_WindowStateChanged")]
    private static extern void SetWindowStateChanged(IWindowImpl platform, Action<WindowState>? callback);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ExtendClientAreaToDecorationsChanged")]
    private static extern void SetExtendClientAreaToDecorationsChanged(IWindowImpl platform, Action<bool>? callback);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Closing")]
    private static extern void SetClosing(IWindowImpl platform, Func<WindowCloseReason, bool>? callback);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_GotInputWhenDisabled")]
    private static extern void SetGotInputWhenDisabled(IWindowImpl platform, Action? callback);

    public static void ReleaseAccessibility(Control root)
    {
        if (!Supported) return;
        var controls = root.GetVisualDescendants().OfType<Control>().Append(root).ToHashSet();
        var owned = new List<(AutomationPeer Peer, object Wrapper)>();
        foreach (var pair in WrapperTable.Entries)
        {
            var peer = (AutomationPeer)WrapperTable.Entry.Key.GetValue(pair)!;
            for (var current = peer; current != null; current = current.GetParent())
            {
                if (current is not ControlAutomationPeer control || !IsOwned(control.Owner, controls)) continue;
                owned.Add((peer, WrapperTable.Entry.Value.GetValue(pair)!));
                break;
            }
        }
        foreach (var (peer, wrapper) in owned)
        {
            WrapperTable.Remove.Invoke(WrapperTable.Entries, [peer]);
            // Native accessibility elements can outlive their NSWindow. Detach them
            // from the closed window's controls while keeping stale queries harmless.
            GetInner(wrapper) = DetachedPeer;
        }
    }

    public static void ReleaseClosedCallbacks(ITopLevelImpl? platform)
    {
        if (platform == null || platform.GetType().Assembly != typeof(AvaloniaNativePlatformOptions).Assembly) return;
        // Native WindowEvents can outlive the NSWindow and its managed window.
        SetInputRoot(platform, null);
        SetInput(platform, null);
        SetPaint(platform, null);
        SetResized(platform, null);
        SetScalingChanged(platform, null);
        SetTransparencyLevelChanged(platform, null);
        SetClosed(platform, null);
        SetLostFocus(platform, null);
        if (platform is IWindowBaseImpl windowBase)
        {
            SetDeactivated(windowBase, null);
            SetActivated(windowBase, null);
            SetPositionChanged(windowBase, null);
        }
        if (platform is IWindowImpl window)
        {
            SetWindowStateChanged(window, null);
            SetExtendClientAreaToDecorationsChanged(window, null);
            SetClosing(window, null);
            SetGotInputWhenDisabled(window, null);
        }
    }

    private static bool IsOwned(Control owner, HashSet<Control> controls)
    {
        for (Avalonia.Visual? visual = owner; visual != null; visual = visual.GetVisualParent())
        {
            if (visual is Control control && controls.Contains(control)) return true;
            if (visual is Control { TemplatedParent: Control parent } && controls.Contains(parent)) return true;
            // Carets and focus outlines live in the window's adorner layer, outside the view.
            if (AdornerLayer.GetAdornedElement(visual) is Control adorned && controls.Contains(adorned)) return true;
        }
        return false;
    }
}
