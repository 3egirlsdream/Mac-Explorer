using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class WindowsCaptionTests
{
    private sealed class FakeWindowTarget : IWindowCaptionTarget
    {
        public global::AwAUI.Platform.WindowState WindowState { get; set; } = global::AwAUI.Platform.WindowState.Normal;
        public bool IsActive { get; set; } = true;
        public bool RequiresPolling => false;
        public int MinimizeCalls { get; private set; }
        public int ToggleMaximizeCalls { get; private set; }
        public int CloseCalls { get; private set; }

        public void Minimize()
        {
            MinimizeCalls++;
            WindowState = global::AwAUI.Platform.WindowState.Minimized;
        }

        public void ToggleMaximize()
        {
            ToggleMaximizeCalls++;
            WindowState = WindowState == global::AwAUI.Platform.WindowState.Maximized
                ? global::AwAUI.Platform.WindowState.Normal
                : global::AwAUI.Platform.WindowState.Maximized;
        }

        public void Close() => CloseCalls++;
    }

    [Fact]
    public void Build_WithNullWindow_RendersThreeCaptionButtonsSafely()
    {
        var node = WindowsCaptionButtons.Build(null, dark: false);
        var view = Assert.IsType<WindowsCaptionButtonsView>(node);

        var root = view.RenderTree();
        Assert.Equal(WindowsCaptionButtons.ControlsName, root.Attributes["name"]);
        Assert.Contains("win-caption-controls", root.Class.Text ?? "");
        Assert.Contains("gap:12px", root.Style.Text ?? "");
        Assert.Contains("margin:0 11px 0 6px", root.Style.Text ?? "");
        Assert.Equal(3, root.Children.Count);

        var min = FindByName(root, WindowsCaptionButtons.MinimizeButtonName);
        var max = FindByName(root, WindowsCaptionButtons.MaximizeButtonName);
        var close = FindByName(root, WindowsCaptionButtons.CloseButtonName);

        Assert.Equal(WindowsCaptionButtons.MinimizeTooltip, min.Attributes["title"]);
        Assert.Equal(WindowsCaptionButtons.MaximizeTooltip, max.Attributes["title"]);
        Assert.Equal(WindowsCaptionButtons.CloseTooltip, close.Attributes["title"]);
        Assert.Contains("width:32px", min.Style.Text ?? "");
        Assert.Contains("height:32px", min.Style.Text ?? "");
        Assert.Contains("border-radius:5px", min.Style.Text ?? "");
        Assert.Contains("win-caption-close", close.Class.Text ?? "");

        // Clicking with a null window must remain a safe no-op.
        InvokeEvent(min.OnClick);
        InvokeEvent(max.OnClick);
        InvokeEvent(close.OnClick);
        view.Cleanup();
        Assert.True(view.IsDisposed);
    }

    [Theory]
    [InlineData(false, "#4A505A", "#ECEEF2", "#1D1D1F", "#E2E5EC", "#BF3B43")]
    [InlineData(true, "#B8BEC8", "#2B3038", "#ECEEF2", "#353B45", "#C42B1C")]
    public void ThemeStates_ApplyDefaultHoverPressedAndLeaveColors(
        bool dark,
        string defaultGlyph,
        string hoverBg,
        string hoverGlyph,
        string pressedBg,
        string closeHoverBg)
    {
        var target = new FakeWindowTarget();
        using var view = WindowsCaptionButtons.CreateForTesting(target, dark);

        var root = view.RenderTree();
        var min = FindByName(root, WindowsCaptionButtons.MinimizeButtonName);
        var close = FindByName(root, WindowsCaptionButtons.CloseButtonName);

        Assert.Contains("background:transparent", min.Style.Text ?? "");
        Assert.Contains($"color:{defaultGlyph}", min.Style.Text ?? "");
        Assert.Contains($"color:{defaultGlyph}", close.Style.Text ?? "");

        // Hover minimize
        InvokeEvent(min.OnPointerEnter);
        min = FindByName(view.RenderTree(), WindowsCaptionButtons.MinimizeButtonName);
        Assert.Contains($"background:{hoverBg}", min.Style.Text ?? "");
        Assert.Contains($"color:{hoverGlyph}", min.Style.Text ?? "");

        // Right-click must not enter pressed state
        InvokeEvent(min.OnPointerDown, PointerButtons.Right);
        Assert.Equal(CaptionButtonKind.None, view.PressedButton);

        // Left-click enters pressed state
        InvokeEvent(min.OnPointerDown, PointerButtons.Left);
        min = FindByName(view.RenderTree(), WindowsCaptionButtons.MinimizeButtonName);
        Assert.Contains($"background:{pressedBg}", min.Style.Text ?? "");
        Assert.Contains($"color:{hoverGlyph}", min.Style.Text ?? "");

        // Leave resets both hover & pressed
        InvokeEvent(min.OnPointerLeave);
        min = FindByName(view.RenderTree(), WindowsCaptionButtons.MinimizeButtonName);
        Assert.Contains("background:transparent", min.Style.Text ?? "");
        Assert.Contains($"color:{defaultGlyph}", min.Style.Text ?? "");

        // Hover & press close button
        InvokeEvent(close.OnPointerEnter);
        close = FindByName(view.RenderTree(), WindowsCaptionButtons.CloseButtonName);
        Assert.Contains($"background:{closeHoverBg}", close.Style.Text ?? "");
        Assert.Contains("color:#FFFFFF", close.Style.Text ?? "");

        InvokeEvent(close.OnPointerDown, PointerButtons.Left);
        close = FindByName(view.RenderTree(), WindowsCaptionButtons.CloseButtonName);
        Assert.Contains("background:#A32E38", close.Style.Text ?? "");
        Assert.Contains("color:#FFFFFF", close.Style.Text ?? "");

        // Container pointer leave also cleans up hover & pressed
        InvokeEvent(view.RenderTree().OnPointerLeave);
        Assert.Equal(CaptionButtonKind.None, view.HoveredButton);
        Assert.Equal(CaptionButtonKind.None, view.PressedButton);
    }

    [Fact]
    public void PointerDownAndClick_StopPropagationToPreventTitlebarDrag()
    {
        var target = new FakeWindowTarget();
        using var view = WindowsCaptionButtons.CreateForTesting(target, dark: false);
        var root = view.RenderTree();

        Assert.True(WasPropagationStopped(InvokeEvent(root.OnPointerDown, PointerButtons.Left)));

        foreach (var buttonName in new[]
        {
            WindowsCaptionButtons.MinimizeButtonName,
            WindowsCaptionButtons.MaximizeButtonName,
            WindowsCaptionButtons.CloseButtonName
        })
        {
            var currentRoot = view.RenderTree();
            var button = FindByName(currentRoot, buttonName);
            Assert.True(WasPropagationStopped(InvokeEvent(button.OnPointerDown, PointerButtons.Left)));
            Assert.True(WasPropagationStopped(InvokeEvent(button.OnPointerUp, PointerButtons.Left)));
        }

        var min = FindByName(view.RenderTree(), WindowsCaptionButtons.MinimizeButtonName);
        Assert.True(WasPropagationStopped(InvokeEvent(min.OnClick)));
        Assert.Equal(1, target.MinimizeCalls);
    }

    [Fact]
    public void MaximizeButton_TogglesBetweenMaximizeAndRestoreIconAndTooltip()
    {
        var target = new FakeWindowTarget();
        using var view = WindowsCaptionButtons.CreateForTesting(target, dark: false);

        var max = FindByName(view.RenderTree(), WindowsCaptionButtons.MaximizeButtonName);
        Assert.Equal(WindowsCaptionButtons.MaximizeTooltip, max.Attributes["title"]);
        Assert.DoesNotContain("is-maximized", max.Class.Text ?? "");
        Assert.Equal(WindowsCaptionButtons.MaximizeGlyphName, GetGlyph(max).Attributes["name"]);

        InvokeEvent(max.OnClick);
        Assert.Equal(1, target.ToggleMaximizeCalls);
        Assert.Equal(global::AwAUI.Platform.WindowState.Maximized, target.WindowState);

        var restored = FindByName(view.RenderTree(), WindowsCaptionButtons.MaximizeButtonName);
        Assert.Equal(WindowsCaptionButtons.RestoreTooltip, restored.Attributes["title"]);
        Assert.Contains("is-maximized", restored.Class.Text ?? "");
        Assert.Equal(WindowsCaptionButtons.RestoreGlyphName, GetGlyph(restored).Attributes["name"]);

        InvokeEvent(restored.OnClick);
        Assert.Equal(2, target.ToggleMaximizeCalls);
        Assert.Equal(global::AwAUI.Platform.WindowState.Normal, target.WindowState);

        var normalAgain = FindByName(view.RenderTree(), WindowsCaptionButtons.MaximizeButtonName);
        Assert.Equal(WindowsCaptionButtons.MaximizeTooltip, normalAgain.Attributes["title"]);
        Assert.Equal(WindowsCaptionButtons.MaximizeGlyphName, GetGlyph(normalAgain).Attributes["name"]);
    }

    [Fact]
    public void InactiveWindow_DimsButtonsUnlessHovered()
    {
        var target = new FakeWindowTarget { IsActive = false };
        using var view = WindowsCaptionButtons.CreateForTesting(target, dark: true);

        var min = FindByName(view.RenderTree(), WindowsCaptionButtons.MinimizeButtonName);
        Assert.Contains("opacity:0.6", min.Style.Text ?? "");
        Assert.Contains("is-inactive", min.Class.Text ?? "");

        InvokeEvent(min.OnPointerEnter);
        var hoveredMin = FindByName(view.RenderTree(), WindowsCaptionButtons.MinimizeButtonName);
        Assert.Contains("opacity:1", hoveredMin.Style.Text ?? "");

        target.IsActive = true;
        InvokeEvent(hoveredMin.OnPointerLeave);
        var activeMin = FindByName(view.RenderTree(), WindowsCaptionButtons.MinimizeButtonName);
        Assert.Contains("opacity:1", activeMin.Style.Text ?? "");
        Assert.DoesNotContain("is-inactive", activeMin.Class.Text ?? "");
    }

    [Fact]
    public void CloseAndDispose_CleanUpStateAndIgnoreSubsequentActions()
    {
        var target = new FakeWindowTarget();
        var view = WindowsCaptionButtons.CreateForTesting(target, dark: false);

        var close = FindByName(view.RenderTree(), WindowsCaptionButtons.CloseButtonName);
        InvokeEvent(close.OnPointerEnter);
        InvokeEvent(close.OnPointerDown, PointerButtons.Left);

        Assert.True(WasPropagationStopped(InvokeEvent(close.OnClick)));
        Assert.Equal(1, target.CloseCalls);
        Assert.Equal(CaptionButtonKind.None, view.HoveredButton);
        Assert.Equal(CaptionButtonKind.None, view.PressedButton);

        // Unmount / exit cleanup detaches target and makes subsequent clicks & Dispose idempotent no-ops.
        ((IDisposable)view).Dispose();
        Assert.True(view.IsDisposed);
        InvokeEvent(close.OnClick);
        ((IDisposable)view).Dispose();
        Assert.Equal(1, target.CloseCalls);
    }

    private static ElementNode FindByName(ElementNode root, string name)
    {
        foreach (var child in root.Children.OfType<ElementNode>())
        {
            if (child.Attributes["name"] == name)
                return child;
        }
        throw new InvalidOperationException($"Element '{name}' not found.");
    }

    private static ElementNode GetGlyph(ElementNode button)
        => button.Children.OfType<ElementNode>().Single();

    private static object InvokeEvent<T>(Action<T>? handler, PointerButtons button = PointerButtons.Left)
        where T : class
    {
        Assert.NotNull(handler);
        var evt = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        SetPointerButton(evt, button);
        handler!(evt);
        return evt;
    }

    private static void SetPointerButton(object evt, PointerButtons button)
    {
        var type = evt.GetType();
        var prop = type.GetProperty("Button", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop is { CanWrite: true } && prop.PropertyType == typeof(PointerButtons))
        {
            prop.SetValue(evt, button);
            return;
        }

        for (var cur = type; cur is not null; cur = cur.BaseType)
        {
            var field = cur.GetField("<Button>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? cur.GetField("_button", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? cur.GetField("Button", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field is not null && field.FieldType == typeof(PointerButtons))
            {
                field.SetValue(evt, button);
                return;
            }
        }
    }

    private static bool WasPropagationStopped(object evt)
    {
        var prop = evt.GetType().GetProperty("IsPropagationStopped", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(prop);
        return Assert.IsType<bool>(prop!.GetValue(evt));
    }
}
