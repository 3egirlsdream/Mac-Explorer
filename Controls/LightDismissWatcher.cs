using System;
using System.Collections.Generic;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Non-blocking light-dismiss listener following AwAUI's official DismissableLayer pattern.
/// Subscribes to <see cref="InputManager.PreviewPointerDown"/> and <see cref="InputManager.PreviewKeyDown"/>
/// on the mounted <see cref="UIRoot"/> instead of rendering a full-screen <c>position:fixed;inset:0</c>
/// backdrop, so non-modal dropdowns, menus, and popovers never block clicks or drags across the window.
/// </summary>
public sealed class LightDismissWatcher : Component
{
    private UIRoot? _subscribedRoot;
    private Action<PointerEvent>? _pointerDownHandler;
    private Action<KeyEvent>? _keyDownHandler;

    /// <summary>Returns the popup surface element(s) whose subtree counts as "inside" the popup.</summary>
    public Func<Element?>? SurfaceGetter { get; set; }

    /// <summary>Optional additional "inside" elements (e.g. submenus or companion floating panels).</summary>
    public Func<IEnumerable<Element?>>? ExtraSurfaceGetter { get; set; }

    /// <summary>
    /// Elements excluded from outside-click dismissal (typically the trigger button(s) that toggle
    /// or switch this popup in their own <c>OnClick</c> handler).
    /// </summary>
    public Func<IEnumerable<Element?>>? ExcludedElementsGetter { get; set; }

    /// <summary>
    /// Optional handler for non-right pointer-down events outside the popup surface.
    /// Return <c>true</c> if handled (skips <see cref="OnDismiss"/>).
    /// </summary>
    public Func<PointerEvent, bool>? OnOutsidePointerDown { get; set; }

    /// <summary>Optional handler for right-button pointer-down events outside the popup surface.</summary>
    public Action<PointerEvent>? OnOutsideRightPointerDown { get; set; }

    /// <summary>When true, right-clicks outside the popup neither dismiss it nor are blocked.</summary>
    public bool IgnoreRightClick { get; set; }

    /// <summary>Whether pressing Escape dismisses the popup.</summary>
    public bool DismissOnEscape { get; set; } = true;

    /// <summary>Whether handled Escape events stop propagation and prevent default.</summary>
    public bool StopEscapePropagation { get; set; } = true;

    /// <summary>Optional custom key-down hook invoked before Escape dismissal.</summary>
    public Action<KeyEvent>? OnKeyDown { get; set; }

    /// <summary>Callback invoked when an outside interaction or Escape dismisses the popup.</summary>
    public Action? OnDismiss { get; set; }

    protected override bool CanAdoptProps(Component next) => next is LightDismissWatcher;

    protected override bool PropsEqual(Component next) => false;

    protected override void AdoptProps(Component next)
    {
        if (next is not LightDismissWatcher o) return;
        SurfaceGetter = o.SurfaceGetter;
        ExtraSurfaceGetter = o.ExtraSurfaceGetter;
        ExcludedElementsGetter = o.ExcludedElementsGetter;
        OnOutsidePointerDown = o.OnOutsidePointerDown;
        OnOutsideRightPointerDown = o.OnOutsideRightPointerDown;
        IgnoreRightClick = o.IgnoreRightClick;
        DismissOnEscape = o.DismissOnEscape;
        StopEscapePropagation = o.StopEscapePropagation;
        OnKeyDown = o.OnKeyDown;
        OnDismiss = o.OnDismiss;
        EnsureSubscribed();
    }

    protected override void OnMount()
    {
        base.OnMount();
        EnsureSubscribed();
    }

    protected override void OnUnmount()
    {
        Detach();
        base.OnUnmount();
    }

    protected override Node Build()
        => new Div { Style = "display:none;pointer-events:none;" };

    private void EnsureSubscribed()
    {
        var root = Root;
        if (ReferenceEquals(_subscribedRoot, root)) return;
        Detach();
        if (root == null) return;
        _pointerDownHandler = HandlePreviewPointerDown;
        _keyDownHandler = HandlePreviewKeyDown;
        root.Input.PreviewPointerDown += _pointerDownHandler;
        root.Input.PreviewKeyDown += _keyDownHandler;
        _subscribedRoot = root;
    }

    private void Detach()
    {
        if (_subscribedRoot != null)
        {
            if (_pointerDownHandler != null)
                _subscribedRoot.Input.PreviewPointerDown -= _pointerDownHandler;
            if (_keyDownHandler != null)
                _subscribedRoot.Input.PreviewKeyDown -= _keyDownHandler;
            _subscribedRoot = null;
        }
        _pointerDownHandler = null;
        _keyDownHandler = null;
    }

    internal void HandlePreviewPointerDown(PointerEvent e)
    {
        if (IsInside(SurfaceGetter?.Invoke(), e.Target, e.Position))
            return;
        if (IsInsideAny(ExtraSurfaceGetter?.Invoke(), e.Target, e.Position))
            return;
        if (IsInsideAny(ExcludedElementsGetter?.Invoke(), e.Target, e.Position))
            return;

        if (e.Button == PointerButtons.Right)
        {
            if (OnOutsideRightPointerDown != null)
            {
                OnOutsideRightPointerDown(e);
                return;
            }
            if (IgnoreRightClick)
                return;
        }

        if (OnOutsidePointerDown?.Invoke(e) == true)
            return;

        OnDismiss?.Invoke();
    }

    internal void HandlePreviewKeyDown(KeyEvent ke)
    {
        OnKeyDown?.Invoke(ke);
        if (ke.DefaultPrevented || ke.IsPropagationStopped) return;
        if (!DismissOnEscape || !string.Equals(ke.Key, "Escape", StringComparison.Ordinal))
            return;
        if (StopEscapePropagation)
        {
            ke.PreventDefault();
            ke.StopPropagation();
        }
        OnDismiss?.Invoke();
    }

    public static bool IsInside(Element? container, Element? target, Point position)
    {
        if (container == null) return false;
        if (target != null)
        {
            for (var cur = target; cur != null; cur = cur.Parent)
            {
                if (ReferenceEquals(cur, container))
                    return true;
            }
            return false;
        }
        return GlobalControls.IsPointInElement(container, position);
    }

    private static bool IsInsideAny(IEnumerable<Element?>? elements, Element? target, Point position)
    {
        if (elements == null) return false;
        foreach (var el in elements)
        {
            if (IsInside(el, target, position))
                return true;
        }
        return false;
    }
}
