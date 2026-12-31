using System;
using System.Collections.Generic;
using AwAUI;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Styles;
using Xunit;
using AwPointerButtons = global::AwAUI.Platform.PointerButtons;
using AwRole = global::AwAUI.UI.Role;

namespace MacExplorer.AwAUI.Tests;

public sealed class CompactSwitchTests
{
    [Fact]
    public void AccessibilityAndFocusAttributes_MatchSwitchSemantics()
    {
        var sw = new CompactSwitchView
        {
            IsChecked = false,
            IsEnabled = true,
            AriaLabel = "Enable startup restore"
        };

        var track = sw.BuildTrackForTest();
        Assert.Equal(AwRole.Switch, track.Role);
        Assert.Equal("switch", track.Attributes["role"]);
        Assert.Equal("false", track.Attributes["aria-checked"]);
        Assert.Equal("false", track.Attributes["aria-disabled"]);
        Assert.Equal("Enable startup restore", track.Attributes["aria-label"]);
        Assert.Equal(0, track.TabIndex);
        Assert.DoesNotContain("on", SplitClasses(track.Class));

        DispatchFocus(track);
        var focused = sw.BuildTrackForTest();
        Assert.True(sw.IsFocused);
        Assert.Contains("focused", SplitClasses(focused.Class));

        DispatchBlur(focused);
        var blurred = sw.BuildTrackForTest();
        Assert.False(sw.IsFocused);
        Assert.DoesNotContain("focused", SplitClasses(blurred.Class));
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("Space")]
    public void KeyboardSpace_TogglesAndConsumesEvent(string spaceKey)
    {
        var toggled = new List<bool>();
        var sw = new CompactSwitchView
        {
            IsChecked = false,
            OnToggle = v => toggled.Add(v)
        };

        var track = sw.BuildTrackForTest();
        var keyDown = CreateKeyEvent(spaceKey);
        track.OnKeyDown?.Invoke(keyDown);

        Assert.Equal([true], toggled);
        Assert.True(sw.IsChecked);

        var updated = sw.BuildTrackForTest();
        Assert.Equal("true", updated.Attributes["aria-checked"]);
        Assert.Contains("on", SplitClasses(updated.Class));

        // Second Space toggles back off
        var secondKey = CreateKeyEvent(spaceKey);
        updated.OnKeyDown?.Invoke(secondKey);
        Assert.Equal([true, false], toggled);
        Assert.False(sw.IsChecked);
        Assert.Equal("false", sw.BuildTrackForTest().Attributes["aria-checked"]);
    }

    [Fact]
    public void KeyboardNonSpaceAndDisabled_DoNotToggle()
    {
        var toggled = new List<bool>();
        var sw = new CompactSwitchView
        {
            IsChecked = false,
            OnToggle = v => toggled.Add(v)
        };

        var track = sw.BuildTrackForTest();
        track.OnKeyDown?.Invoke(CreateKeyEvent("Enter"));
        Assert.Empty(toggled);
        Assert.False(sw.IsChecked);

        var disabled = new CompactSwitchView
        {
            IsChecked = false,
            IsEnabled = false,
            OnToggle = v => toggled.Add(v)
        };
        var disabledTrack = disabled.BuildTrackForTest();
        Assert.Null(disabledTrack.TabIndex);
        Assert.Equal("true", disabledTrack.Attributes["aria-disabled"]);
        Assert.Contains("disabled", SplitClasses(disabledTrack.Class));

        disabledTrack.OnKeyDown?.Invoke(CreateKeyEvent(" "));
        disabledTrack.OnClick?.Invoke(CreatePointerEvent(18f, 10f));
        Assert.Empty(toggled);
        Assert.False(disabled.IsChecked);
    }

    [Fact]
    public void ClickReleaseFollowedBySyntheticClick_DoesNotDoubleTrigger()
    {
        var toggled = new List<bool>();
        var sw = new CompactSwitchView
        {
            IsChecked = false,
            OnToggle = v => toggled.Add(v)
        };

        var track = sw.BuildTrackForTest();
        track.OnPointerDown?.Invoke(CreatePointerEvent(18f, 10f, pointerId: 1));
        Assert.True(sw.IsPressed);
        Assert.Contains("pressed", SplitClasses(sw.BuildTrackForTest().Class));

        track.OnPointerUp?.Invoke(CreatePointerEvent(19f, 10f, pointerId: 1));
        // Framework emits a synthetic Click immediately after PointerUp on the same element.
        track.OnClick?.Invoke(CreatePointerEvent(19f, 10f, pointerId: 1));

        Assert.Equal([true], toggled);
        Assert.True(sw.IsChecked);
        Assert.False(sw.IsPressed);
        Assert.False(sw.IsDragging);
    }

    [Fact]
    public void DragToOtherEnd_TracksKnobAndCommitsOnceWithoutTrailingClickDuplicate()
    {
        var toggled = new List<bool>();
        var sw = new CompactSwitchView
        {
            IsChecked = false,
            OnToggle = v => toggled.Add(v)
        };

        var track = sw.BuildTrackForTest();
        track.OnPointerDown?.Invoke(CreatePointerEvent(8f, 10f, pointerId: 7));
        track.OnPointerMove?.Invoke(CreatePointerEvent(22f, 10f, pointerId: 7));

        Assert.True(sw.IsDragging);
        Assert.Equal(14f, sw.CurrentKnobOffset, 2);
        var draggingTrack = sw.BuildTrackForTest();
        Assert.Contains("dragging", SplitClasses(draggingTrack.Class));
        var knob = Assert.IsType<Div>(draggingTrack.Children[0]);
        Assert.Contains("translateX(14px)", knob.Style.Text);
        Assert.Contains("transition:none", knob.Style.Text);
        // Not committed mid-drag
        Assert.Empty(toggled);

        track.OnPointerUp?.Invoke(CreatePointerEvent(24f, 10f, pointerId: 7));
        track.OnClick?.Invoke(CreatePointerEvent(24f, 10f, pointerId: 7));

        Assert.Equal([true], toggled);
        Assert.True(sw.IsChecked);
        Assert.False(sw.IsDragging);
        Assert.False(sw.IsPressed);
        Assert.Equal("true", sw.BuildTrackForTest().Attributes["aria-checked"]);
    }

    [Fact]
    public void DragFromOnToOff_CommitsOffOnce()
    {
        var toggled = new List<bool>();
        var sw = new CompactSwitchView
        {
            IsChecked = true,
            OnToggle = v => toggled.Add(v)
        };

        var track = sw.BuildTrackForTest();
        track.OnPointerDown?.Invoke(CreatePointerEvent(28f, 10f, pointerId: 9));
        track.OnPointerMove?.Invoke(CreatePointerEvent(14f, 10f, pointerId: 9));
        Assert.True(sw.IsDragging);
        Assert.Equal(2f, sw.CurrentKnobOffset, 2);

        track.OnPointerUp?.Invoke(CreatePointerEvent(14f, 10f, pointerId: 9));
        track.OnClick?.Invoke(CreatePointerEvent(14f, 10f, pointerId: 9));

        Assert.Equal([false], toggled);
        Assert.False(sw.IsChecked);
    }

    [Fact]
    public void DragPastMidpointAndBackToStart_CancelsToggleEvenWithTrailingClick()
    {
        var toggled = new List<bool>();
        var sw = new CompactSwitchView
        {
            IsChecked = false,
            OnToggle = v => toggled.Add(v)
        };

        var track = sw.BuildTrackForTest();
        track.OnPointerDown?.Invoke(CreatePointerEvent(8f, 10f, pointerId: 11));
        track.OnPointerMove?.Invoke(CreatePointerEvent(24f, 10f, pointerId: 11));
        Assert.True(sw.IsDragging);
        Assert.Equal(16f, sw.CurrentKnobOffset, 2);

        // Drag back to the off side before releasing
        track.OnPointerMove?.Invoke(CreatePointerEvent(10f, 10f, pointerId: 11));
        Assert.Equal(2f, sw.CurrentKnobOffset, 2);

        track.OnPointerUp?.Invoke(CreatePointerEvent(10f, 10f, pointerId: 11));
        track.OnClick?.Invoke(CreatePointerEvent(10f, 10f, pointerId: 11));

        Assert.Empty(toggled);
        Assert.False(sw.IsChecked);
        Assert.False(sw.IsDragging);
        Assert.Equal(0f, sw.CurrentKnobOffset, 2);
    }

    [Fact]
    public void DragBackFromOn_CancelsToggle()
    {
        var toggled = new List<bool>();
        var sw = new CompactSwitchView
        {
            IsChecked = true,
            OnToggle = v => toggled.Add(v)
        };

        var track = sw.BuildTrackForTest();
        track.OnPointerDown?.Invoke(CreatePointerEvent(28f, 10f, pointerId: 12));
        track.OnPointerMove?.Invoke(CreatePointerEvent(10f, 10f, pointerId: 12));
        track.OnPointerMove?.Invoke(CreatePointerEvent(26f, 10f, pointerId: 12));
        track.OnPointerUp?.Invoke(CreatePointerEvent(26f, 10f, pointerId: 12));
        track.OnClick?.Invoke(CreatePointerEvent(26f, 10f, pointerId: 12));

        Assert.Empty(toggled);
        Assert.True(sw.IsChecked);
        Assert.Equal(16f, sw.CurrentKnobOffset, 2);
    }

    [Fact]
    public void PointerCancelAndHoverFeedback_UpdateStatesCleanly()
    {
        var toggled = new List<bool>();
        var sw = new CompactSwitchView
        {
            IsChecked = false,
            OnToggle = v => toggled.Add(v)
        };

        var track = sw.BuildTrackForTest();
        track.OnPointerEnter?.Invoke(CreatePointerEvent(10f, 10f));
        Assert.True(sw.IsHovered);
        Assert.Contains("hovered", SplitClasses(sw.BuildTrackForTest().Class));

        // Right button must not press or toggle
        track.OnPointerDown?.Invoke(CreatePointerEvent(10f, 10f, button: AwPointerButtons.Right, pointerId: 3));
        Assert.False(sw.IsPressed);

        // Left drag canceled by OS/window
        track.OnPointerDown?.Invoke(CreatePointerEvent(8f, 10f, pointerId: 4));
        track.OnPointerMove?.Invoke(CreatePointerEvent(24f, 10f, pointerId: 4));
        Assert.True(sw.IsDragging);

        track.OnPointerCancel?.Invoke(CreatePointerEvent(24f, 10f, pointerId: 4));
        Assert.False(sw.IsPressed);
        Assert.False(sw.IsDragging);
        Assert.Empty(toggled);
        Assert.False(sw.IsChecked);

        track.OnPointerLeave?.Invoke(CreatePointerEvent(0f, 0f));
        Assert.False(sw.IsHovered);
        Assert.DoesNotContain("hovered", SplitClasses(sw.BuildTrackForTest().Class));
    }

    [Fact]
    public void StandaloneAccessibilityClick_TogglesOnce()
    {
        var toggled = new List<bool>();
        var sw = new CompactSwitchView
        {
            IsChecked = false,
            OnToggle = v => toggled.Add(v)
        };

        var track = sw.BuildTrackForTest();
        track.OnClick?.Invoke(CreatePointerEvent(18f, 10f));

        Assert.Equal([true], toggled);
        Assert.True(sw.IsChecked);
    }

    [Fact]
    public void GlobalControlsFactoryAndThemeStylesheet_PreserveApiAndCoverAllStates()
    {
        var received = new List<bool>();
        Div host = GlobalControls.CompactToggleSwitch(true, v => received.Add(v));
        Assert.Equal("toggle-switch-host", host.Class);
        var sw = Assert.Single(host.Children) as CompactSwitchView;
        Assert.NotNull(sw);
        Assert.True(sw!.IsChecked);
        Assert.True(sw.IsEnabled);

        sw.BuildTrackForTest().OnKeyDown?.Invoke(CreateKeyEvent(" "));
        Assert.Equal([false], received);

        var css = ThemeStylesheet.BaseCss;
        Assert.Contains(".toggle-switch:active", css);
        Assert.Contains(".toggle-switch.on:active", css);
        Assert.Contains(".toggle-switch:focus-visible", css);
        Assert.Contains(".toggle-switch.dragging .toggle-knob", css);
        Assert.Contains(".toggle-switch.disabled", css);
        Assert.Contains("var(--switch-off-pressed)", css);
        Assert.Contains("var(--switch-on-pressed)", css);
        Assert.Contains("var(--focus-ring)", css);
    }

    private static string[] SplitClasses(ClassValue cls)
        => (cls.ToString() ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static PointerEvent CreatePointerEvent(
        float x, float y, AwPointerButtons button = AwPointerButtons.Left, long pointerId = 1L)
    {
        var e = new PointerEvent("pointerdown");
        typeof(PointerEvent).GetProperty(nameof(e.Position))!.SetValue(e, new Point(x, y));
        typeof(PointerEvent).GetProperty(nameof(e.Button))!.SetValue(e, button);
        typeof(PointerEvent).GetProperty(nameof(e.PointerId))!.SetValue(e, pointerId);
        return e;
    }

    private static KeyEvent CreateKeyEvent(string key)
    {
        var e = new KeyEvent("keydown");
        typeof(KeyEvent).GetProperty(nameof(e.Key))!.SetValue(e, key);
        return e;
    }

    private static void DispatchFocus(Div track)
        => track.OnFocus?.Invoke(new FocusEvent("focus", false));

    private static void DispatchBlur(Div track)
        => track.OnBlur?.Invoke(new FocusEvent("blur", false));
}
