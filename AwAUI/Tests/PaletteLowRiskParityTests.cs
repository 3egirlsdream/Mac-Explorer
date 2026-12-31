using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using AwAUI;
using AwAUI.Css.Values;
using AwAUI.Desktop;
using AwAUI.Graphics;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using Xunit;
using HeadlessWindowHandle = AwAUI.Headless.HeadlessWindow;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class PaletteLowRiskParityTests
{
    [Fact]
    public void BackgroundPalette_StaticGeometry_30pxSwatches_TransparentReset_AndNativeCaret()
    {
        Assert.Equal(264f, AwSettingsView.BackgroundPaletteWidth);
        Assert.Equal(6f, AwSettingsView.BackgroundPaletteOuterPadding);
        Assert.Equal(276f, AwSettingsView.BackgroundPaletteFrameWidth);
        Assert.Equal(120f, AwSettingsView.BackgroundPaletteInnerHeight);
        Assert.Equal(132f, AwSettingsView.BackgroundPaletteEstimatedHeight);

        var palette = CreatePalette();
        var root = palette.BuildForTest();
        var surface = FindNode<Div>(root, "data-role", "background-palette-surface");
        Assert.Contains("padding:6px;", surface.Style.Text ?? "", StringComparison.Ordinal);

        var reset = FindNode<Div>(root, "data-role", "background-palette-reset");
        var resetClasses = SplitClasses(reset.Class);
        Assert.Contains("bg-palette-reset", resetClasses);
        Assert.Contains("ghost", resetClasses);
        Assert.DoesNotContain("secondary", resetClasses);
        var resetStyle = reset.Style.Text ?? "";
        Assert.Contains("background:transparent;", resetStyle, StringComparison.Ordinal);
        Assert.Contains("box-shadow:none;", resetStyle, StringComparison.Ordinal);
        Assert.Equal(0, reset.TabIndex);

        var swatches = FindAllNodes<Div>(root, "data-role", "background-palette-swatch");
        Assert.Equal(2, swatches.Count);
        Assert.Contains("color-palette-swatch", SplitClasses(swatches[0].Class));
        Assert.Contains("active", SplitClasses(swatches[0].Class));
        Assert.True(string.IsNullOrEmpty(swatches[0].Style.Text));
        var dot = FindNode<Div>(swatches[0], "data-role", "background-palette-dot");
        Assert.Contains("width:18px;height:18px;", dot.Style.Text ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("box-shadow", dot.Style.Text ?? "", StringComparison.Ordinal);

        var input = FindNode<Input>(root, "data-role", "background-palette-input");
        var inputStyle = input.Style.Text ?? "";
        Assert.Contains("height:28px;min-height:28px;padding:0 8px;", inputStyle, StringComparison.Ordinal);
        Assert.Contains("font-size:13px;line-height:13px;", inputStyle, StringComparison.Ordinal);
        Assert.Contains("caret-color:var(--input-caret);", inputStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("caret-color:transparent", inputStyle, StringComparison.Ordinal);
        Assert.Contains(input, surface.Children);
        Assert.Empty(FindAllNodes<DrawingSurface>(root));
        Assert.Null(typeof(AwSettingsView).Assembly.GetType("MacExplorer.AwAUI.Controls.AwInputCaretOverlay"));

        var css = AwSettingsView.SettingsLocalCssForTest;
        Assert.Contains("width: 30px;", css, StringComparison.Ordinal);
        Assert.Contains("height: 30px;", css, StringComparison.Ordinal);
        Assert.Contains("margin: 0 6px 6px 0;", css, StringComparison.Ordinal);
        Assert.Contains(".color-palette-swatch.active:hover", css, StringComparison.Ordinal);
        Assert.Contains("border-color: transparent;", css, StringComparison.Ordinal);
        Assert.Contains(".btn.bg-palette-reset:hover", css, StringComparison.Ordinal);
    }

    [Fact]
    public void BackgroundInlineStatus_EmptyIsDisplayNone_AndTextUses12x18Danger()
    {
        var method = typeof(AwSettingsView).GetMethod(
                         "BuildBackgroundInlineStatus",
                         BindingFlags.Static | BindingFlags.NonPublic)
                     ?? throw new MissingMethodException(nameof(AwSettingsView), "BuildBackgroundInlineStatus");

        var empty = (Div)method.Invoke(null, [null])!;
        Assert.Contains("display:none;", empty.Style.Text ?? "", StringComparison.Ordinal);

        var withText = (Div)method.Invoke(null, ["background failed"])!;
        var span = Assert.IsType<Span>(Assert.Single(withText.Children));
        var style = span.Style.Text ?? "";
        Assert.Contains("font-size:12px;", style, StringComparison.Ordinal);
        Assert.Contains("line-height:18px;", style, StringComparison.Ordinal);
        Assert.Contains("color:var(--danger);", style, StringComparison.Ordinal);
    }

    [Fact]
    public void BackgroundSection_WithoutError_DoesNotReserveSixPixelGap()
    {
        ThemeStylesheet.Apply(false, false);
        var settings = new FakeSettingsService();
        using var bg = new BackgroundThemeService(settings, "/virtual/palette-gap");
        var view = CreateView(settings, bg);
        using var fixture = new HeadlessFixture(view, 960f, 900f);
        fixture.RunFrame();
        fixture.RunFrame();

        var grid = FindLive<Element>(fixture.Root, "data-role", "background-preset-grid");
        Assert.NotNull(grid);
        var importRow = FindLive<Element>(fixture.Root, "data-role", "background-import-row");
        Assert.NotNull(importRow);
        var parents = BuildParentMap(fixture.Root.RootElement);
        Element? section = grid;
        while (parents.TryGetValue(section!, out var parent))
        {
            section = parent;
            if (section.Children.Count == 2
                && section.Children[1].ComputedStyle?.Display == CssDisplay.None
                && Descendants(section.Children[0]).Any(e => ReferenceEquals(e, importRow)))
                break;
        }
        Assert.NotNull(section);
        Assert.Equal(2, section!.Children.Count);
        Assert.Equal(CssDisplay.None, section.Children[1].ComputedStyle?.Display);

        var group = section.Children[0];
        var groupRect = group.GetBoundingClientRect();
        var sectionRect = section.GetBoundingClientRect();
        Assert.InRange(Math.Abs(sectionRect.Bottom - groupRect.Bottom), 0f, 0.5f);
    }

    [Fact]
    public void BackgroundPalette_Rendered_HoverRingDisappears_ResetTransparent_AndSwatchKeepsFocus()
    {
        ThemeStylesheet.Apply(false, false);
        EnsureSettingsCssRegistered();
        AppStyleSheets.RegisterOrUpdate(".color-palette-swatch { transition: none; }", "test.palette.lowrisk.no-transition");
        var palette = CreatePalette();
        using var fixture = new HeadlessFixture(
            new Div
            {
                Style = "width:264px;height:132px;background:#FFFFFF;",
                Children = { palette }
            },
            300f,
            180f);
        fixture.RunFrame();
        fixture.RunFrame();

        var activeSwatch = FindLive<Element>(fixture.Root, "data-role", "background-palette-swatch", "data-active", "true");
        Assert.NotNull(activeSwatch);
        var before = activeSwatch!.ComputedStyle!;
        Assert.Equal(2f, before.BorderTopWidth);
        Assert.True(ColorNear(before.ResolveColor(before.BorderTopColor), AccentColor()));
        var swatchRect = activeSwatch.GetBoundingClientRect();
        Assert.True(CountAccentPixels(fixture.Framebuffer, swatchRect) > 12);

        var inactiveSwatch = FindLive<Element>(fixture.Root, "data-role", "background-palette-swatch", "data-color", "#112233");
        Assert.NotNull(inactiveSwatch);
        var inactiveRect = inactiveSwatch!.GetBoundingClientRect();
        MovePointer(fixture, inactiveRect.Left + inactiveRect.Width / 2f, inactiveRect.Top + inactiveRect.Height / 2f);
        for (var i = 0; i < 2; i++) fixture.RunFrame();
        var inactiveHover = inactiveSwatch.ComputedStyle!;
        Assert.True(inactiveHover.ResolveColor(inactiveHover.BackgroundColor).A > 0.05f);
        Assert.True(inactiveHover.ResolveColor(inactiveHover.BorderTopColor).A <= 0.01f);

        MovePointer(fixture, swatchRect.Left + swatchRect.Width / 2f, swatchRect.Top + swatchRect.Height / 2f);
        for (var i = 0; i < 2; i++) fixture.RunFrame();
        var after = activeSwatch.ComputedStyle!;
        Assert.Equal(2f, after.BorderTopWidth);
        Assert.True(after.ResolveColor(after.BorderTopColor).A <= 0.01f);
        Assert.Equal(0, CountAccentPixels(fixture.Framebuffer, swatchRect));

        var reset = FindLive<Element>(fixture.Root, "data-role", "background-palette-reset");
        Assert.NotNull(reset);
        Assert.True(reset!.ComputedStyle!.ResolveColor(reset.ComputedStyle.BackgroundColor).A <= 0.01f);
        var resetRect = reset.GetBoundingClientRect();
        MovePointer(fixture, resetRect.Left + resetRect.Width / 2f, resetRect.Top + resetRect.Height / 2f);
        for (var i = 0; i < 2; i++) fixture.RunFrame();
        Assert.True(reset.ComputedStyle!.ResolveColor(reset.ComputedStyle.BackgroundColor).A <= 0.01f);

        var clickTarget = FindLive<Element>(
            fixture.Root,
            "data-role",
            "background-palette-swatch",
            "data-color",
            "#112233");
        Assert.NotNull(clickTarget);
        var clickRect = clickTarget!.GetBoundingClientRect();
        MovePointer(fixture, clickRect.Left + clickRect.Width / 2f, clickRect.Top + clickRect.Height / 2f);
        ClickPointer(fixture, clickRect.Left + clickRect.Width / 2f, clickRect.Top + clickRect.Height / 2f);
        fixture.RunFrame();
        fixture.RunFrame();
        var focused = fixture.Root.FocusManager.FocusedElement;
        Assert.NotNull(focused);
        Assert.Equal("background-palette-swatch", focused!.GetAttribute("data-role"));
        Assert.Equal("#112233", focused.GetAttribute("data-color"));
    }

    [Fact]
    public async Task BackgroundChooseImage_CancelAfterRebuild_RestoresChooseButtonFocus()
    {
        ThemeStylesheet.Apply(false, false);
        var settings = new FakeSettingsService();
        using var bg = new BackgroundThemeService(settings, "/virtual/palette-choose-focus");
        var view = CreateView(settings, bg);
        view.FeatureAccessTryUseOverride = _ => true;
        view.StorageProviderOverride = () => new FakeStorageProvider { FilesToReturn = [] };
        using var fixture = new HeadlessFixture(view, 960f, 900f);
        fixture.RunFrame();
        fixture.RunFrame();

        var choose = FindLive<Element>(fixture.Root, "data-role", "background-choose-image");
        Assert.NotNull(choose);
        Assert.True(choose!.Focus(new FocusOptions { FocusVisible = true }));
        fixture.RunFrame();

        var virtualChoose = FindNode<Div>(view.BuildAppearancePageForTest(), "data-role", "background-choose-image");
        Assert.NotNull(virtualChoose.OnClick);
        virtualChoose.OnClick!(new PointerEvent("click", false));
        await view.WaitLastBackgroundActionForTestAsync();
        for (var i = 0; i < 6; i++)
            fixture.RunFrame();

        var focused = fixture.Root.FocusManager.FocusedElement;
        Assert.NotNull(focused);
        Assert.Equal("background-choose-image", focused!.GetAttribute("data-role"));
        Assert.True(focused.IsFocused);
    }

    [Fact]
    public async Task BackgroundPalette_EscapeClose_RestoresPresetTileFocus_AndUsesFrameGeometry()
    {
        ThemeStylesheet.Apply(false, false);
        var settings = new FakeSettingsService();
        using var bg = new BackgroundThemeService(settings, "/virtual/palette-preset-focus");
        var view = CreateView(settings, bg);
        view.FeatureAccessTryUseOverride = _ => true;
        view.BackgroundThemeSelectPresetOverride = (service, id, _, _) =>
        {
            typeof(BackgroundThemeService)
                .GetProperty(nameof(BackgroundThemeService.Options))!
                .SetValue(service, service.Options with { PresetId = id, Enabled = true });
            return Task.CompletedTask;
        };
        view.BackgroundViewportSizeOverrideForTest = () => new global::AwAUI.Size(960f, 900f);
        view.BackgroundPresetAnchorRectOverrideForTest = _ => new global::AwAUI.Rect(120f, 420f, 200f, 66f);
        using var fixture = new HeadlessFixture(view, 960f, 900f);
        fixture.RunFrame();
        fixture.RunFrame();

        var page = view.BuildAppearancePageForTest();
        var tile = FindNode<Div>(page, "data-role", "background-preset-card");
        var presetId = tile.Attributes["data-preset-id"]?.ToString() ?? "";
        Assert.NotEmpty(presetId);
        Assert.NotNull(tile.OnClick);
        tile.OnClick!(new PointerEvent("click", false));
        await view.WaitLastBackgroundActionForTestAsync();
        for (var i = 0; i < 6; i++)
            fixture.RunFrame();

        var paletteInput = FindLive<InputElement>(fixture.Root, "data-role", "background-palette-input");
        Assert.NotNull(paletteInput);
        Assert.Same(paletteInput, fixture.Root.FocusManager.FocusedElement);

        var frameHost = FindLive<Element>(fixture.Root, "data-role", "background-palette-frame");
        var popover = FindLive<Element>(fixture.Root, "data-role", "background-palette-popover");
        Assert.NotNull(frameHost);
        Assert.NotNull(popover);
        Assert.Equal("276", frameHost!.GetAttribute("data-width"));
        Assert.Equal("264", popover!.GetAttribute("data-width"));
        Assert.InRange(Math.Abs(frameHost.GetBoundingClientRect().Width - 276f), 0f, 0.5f);
        Assert.InRange(Math.Abs(popover.GetBoundingClientRect().Width - 264f), 0f, 0.5f);
        Assert.InRange(Math.Abs(popover.GetBoundingClientRect().Height - 120f), 0f, 0.5f);
        Assert.InRange(Math.Abs(frameHost.GetBoundingClientRect().Height - 132f), 0f, 0.5f);

        fixture.Headless.TypeKey(PhysicalKey.Escape);
        for (var i = 0; i < 6; i++)
            fixture.RunFrame();

        var focused = fixture.Root.FocusManager.FocusedElement;
        Assert.NotNull(focused);
        Assert.Equal("background-preset-card", focused!.GetAttribute("data-role"));
        Assert.Equal(presetId, focused.GetAttribute("data-preset-id"));
    }

    [Fact]
    public void Slider_StaticStyleGeometry_DisabledOpacityComposite_AndValueNotDimmed()
    {
        ThemeStylesheet.Apply(false, false);
        var view = CreateView(new FakeSettingsService(), bg: null);
        var disabledRow = InvokeBuildSlider(view, value: 50, enabled: false, _ => { });
        Assert.DoesNotContain("opacity:", disabledRow.Style.Text ?? "", StringComparison.Ordinal);

        var disabledTrack = FindNode<Div>(disabledRow, "data-role", "background-opacity-slider");
        Assert.Contains("disabled", SplitClasses(disabledTrack.Class));
        Assert.Null(disabledTrack.TabIndex);
        var rail = FindNode<Div>(disabledTrack, "class", "bg-opacity-slider-rail");
        var fill = FindNode<Div>(disabledTrack, "class", "bg-opacity-slider-fill");
        var thumb = FindNode<Div>(disabledTrack, "class", "bg-opacity-slider-thumb");
        Assert.DoesNotContain("opacity", rail.Style.Text ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("opacity", fill.Style.Text ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("opacity", thumb.Style.Text ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("box-shadow:none", thumb.Style.Text ?? "", StringComparison.Ordinal);

        var value = FindNode<Span>(disabledRow, "data-role", "background-opacity-value");
        var valueStyle = value.Style.Text ?? "";
        Assert.DoesNotContain("opacity", valueStyle, StringComparison.Ordinal);
        Assert.Contains("font-size:12px;", valueStyle, StringComparison.Ordinal);
        Assert.Contains("line-height:18px;", valueStyle, StringComparison.Ordinal);
        Assert.Contains("color:var(--text-muted);", valueStyle, StringComparison.Ordinal);

        var css = AwSettingsView.SettingsLocalCssForTest;
        Assert.Contains(".bg-opacity-slider.disabled", css, StringComparison.Ordinal);
        Assert.Contains("opacity: var(--interaction-disabled-opacity);", css, StringComparison.Ordinal);
        Assert.Contains("width: 160px;", css, StringComparison.Ordinal);
        Assert.Contains("height: 24px;", css, StringComparison.Ordinal);
        Assert.Contains("left: 2px;", css, StringComparison.Ordinal);
        Assert.Contains("right: 2px;", css, StringComparison.Ordinal);
        Assert.Contains("top: 10px;", css, StringComparison.Ordinal);
        Assert.Contains("height: 4px;", css, StringComparison.Ordinal);
        Assert.Contains("top: 4px;", css, StringComparison.Ordinal);
        Assert.Contains("width: 16px;", css, StringComparison.Ordinal);
        Assert.Contains("border: 0.75px solid #DFDFE3;", css, StringComparison.Ordinal);
        Assert.Contains("background: #E1E4E9;", css, StringComparison.Ordinal);
        Assert.Contains("background: #2463D4;", css, StringComparison.Ordinal);
        Assert.Contains(".bg-opacity-slider.dark .bg-opacity-slider-rail", css, StringComparison.Ordinal);
        Assert.Contains(".bg-opacity-slider:hover .bg-opacity-slider-fill", css, StringComparison.Ordinal);
        Assert.Contains(".bg-opacity-slider:active .bg-opacity-slider-rail", css, StringComparison.Ordinal);
        Assert.Contains(".bg-opacity-slider:focus-visible .bg-opacity-slider-thumb", css, StringComparison.Ordinal);

        var enabledRow = InvokeBuildSlider(view, value: 50, enabled: true, _ => { });
        var enabledTrack = FindNode<Div>(enabledRow, "data-role", "background-opacity-slider");
        Assert.DoesNotContain("disabled", SplitClasses(enabledTrack.Class));
        Assert.Contains("width:160px;height:24px;", enabledTrack.Style.Text ?? "", StringComparison.Ordinal);
        var enabledThumb = FindNode<Div>(enabledTrack, "class", "bg-opacity-slider-thumb");
        Assert.Contains("left:72px;", enabledThumb.Style.Text ?? "", StringComparison.Ordinal);

        using var disabledFixture = new HeadlessFixture(
            new Div { Style = "width:240px;height:48px;background:#FFFFFF;", Children = { disabledRow } },
            260f,
            60f);
        disabledFixture.RunFrame();
        disabledFixture.RunFrame();
        var liveDisabledTrack = FindLive<Element>(disabledFixture.Root, "data-role", "background-opacity-slider");
        var liveDisabledRail = FindLive<Element>(disabledFixture.Root, "class", "bg-opacity-slider-rail");
        var liveDisabledThumb = FindLive<Element>(disabledFixture.Root, "class", "bg-opacity-slider-thumb");
        Assert.NotNull(liveDisabledTrack);
        Assert.NotNull(liveDisabledRail);
        Assert.NotNull(liveDisabledThumb);
        Assert.InRange(liveDisabledTrack!.ComputedStyle!.Opacity, 0.44f, 0.46f);
        Assert.Equal(1f, liveDisabledRail!.ComputedStyle!.Opacity);
        Assert.Equal(1f, liveDisabledThumb!.ComputedStyle!.Opacity);
        Assert.True(ColorNear(liveDisabledRail.ComputedStyle.ResolveColor(liveDisabledRail.ComputedStyle.BackgroundColor), global::AwAUI.Color.Parse("#ECEEF2")));
        Assert.True(ColorNear(liveDisabledThumb.ComputedStyle.ResolveColor(liveDisabledThumb.ComputedStyle.BackgroundColor), global::AwAUI.Color.Parse("#EBEDF2")));

        using var enabledFixture = new HeadlessFixture(
            new Div { Style = "width:240px;height:48px;background:#FFFFFF;", Children = { enabledRow } },
            260f,
            60f);
        enabledFixture.RunFrame();
        enabledFixture.RunFrame();
        var liveEnabledTrack = FindLive<Element>(enabledFixture.Root, "data-role", "background-opacity-slider");
        var liveEnabledRail = FindLive<Element>(enabledFixture.Root, "class", "bg-opacity-slider-rail");
        var liveEnabledFill = FindLive<Element>(enabledFixture.Root, "class", "bg-opacity-slider-fill");
        var liveEnabledThumb = FindLive<Element>(enabledFixture.Root, "class", "bg-opacity-slider-thumb");
        Assert.NotNull(liveEnabledTrack);
        Assert.Equal(1f, liveEnabledTrack!.ComputedStyle!.Opacity);
        var railRect = liveEnabledRail!.GetBoundingClientRect();
        Assert.InRange(Math.Abs(railRect.Width - 156f), 0f, 0.5f);
        Assert.InRange(Math.Abs(railRect.Height - 4f), 0f, 0.5f);
        Assert.InRange(Math.Abs(railRect.Left - 2f), 0f, 0.5f);
        Assert.True(ColorNear(liveEnabledRail.ComputedStyle.ResolveColor(liveEnabledRail.ComputedStyle.BackgroundColor), global::AwAUI.Color.Parse("#E1E4E9")));
        Assert.True(ColorNear(liveEnabledFill!.ComputedStyle.ResolveColor(liveEnabledFill.ComputedStyle.BackgroundColor), global::AwAUI.Color.Parse("#2463D4")));
        Assert.True(ColorNear(liveEnabledThumb!.ComputedStyle.ResolveColor(liveEnabledThumb.ComputedStyle.BackgroundColor), global::AwAUI.Color.Parse("#FDFDFE")));
        var thumbRect = liveEnabledThumb.GetBoundingClientRect();
        Assert.InRange(Math.Abs(thumbRect.Width - 16f), 0f, 0.5f);
        Assert.InRange(Math.Abs(thumbRect.Height - 16f), 0f, 0.5f);
    }

    [Fact]
    public void Slider_PointerMove_RequiresLeftButton_AndDragEmitsValues()
    {
        ThemeStylesheet.Apply(false, false);
        var view = CreateView(new FakeSettingsService(), bg: null);
        view.BackgroundSliderTrackRectOverrideForTest = () => new global::AwAUI.Rect(0f, 0f, 160f, 24f);
        var emitted = new List<int>();
        var row = InvokeBuildSlider(view, value: 10, enabled: true, emitted.Add);
        var track = FindNode<Div>(row, "data-role", "background-opacity-slider");
        Assert.NotNull(track.OnPointerDown);
        Assert.NotNull(track.OnPointerMove);
        Assert.NotNull(track.OnPointerUp);

        track.OnPointerDown!(CreatePointerEvent("pointerdown", 40f, PointerButtons.Left, PointerButtons.Left));
        Assert.Equal([25], emitted);
        track.OnPointerMove!(CreatePointerEvent("pointermove", 120f, PointerButtons.None, PointerButtons.None));
        Assert.Equal([25], emitted);
        track.OnPointerMove!(CreatePointerEvent("pointermove", 120f, PointerButtons.Right, PointerButtons.Right));
        Assert.Equal([25], emitted);
        track.OnPointerMove!(CreatePointerEvent("pointermove", 120f, PointerButtons.None, PointerButtons.Left));
        Assert.Equal([25, 75], emitted);
        track.OnPointerUp!(CreatePointerEvent("pointerup", 120f, PointerButtons.Left, PointerButtons.None));
        Assert.Equal([25, 75], emitted);
    }

    private static AwSettingsView CreateView(FakeSettingsService settings, BackgroundThemeService? bg)
    {
        var services = new FakeServiceProvider();
        services.Add<ISettingsService>(settings);
        var loc = new LocalizationService(settings, () => "zh-CN");
        services.Add<ILocalizationService>(loc);
        if (bg != null)
            services.Add(bg);
        return new AwSettingsView(null!, services, () => { }, initialSection: "appearance");
    }

    private static Div InvokeBuildSlider(AwSettingsView view, int value, bool enabled, Action<int> onChange)
    {
        var method = typeof(AwSettingsView).GetMethod(
                         "BuildSliderControl",
                         BindingFlags.Instance | BindingFlags.NonPublic)
                     ?? throw new MissingMethodException(nameof(AwSettingsView), "BuildSliderControl");
        return (Div)method.Invoke(view, [value, 0, 100, onChange, enabled, "opacity", "opacity tip"])!;
    }

    private static PointerEvent CreatePointerEvent(
        string type,
        float x,
        PointerButtons button,
        PointerButtons buttons,
        long pointerId = 1L)
    {
        var e = new PointerEvent(type, false);
        SetEventProperty(e, "Position", new global::AwAUI.Point(x, 0f));
        SetEventProperty(e, "Button", button);
        SetEventProperty(e, "Buttons", buttons);
        SetEventProperty(e, "PointerId", pointerId);
        return e;
    }

    private static void SetEventProperty<T>(object target, string propertyName, T value)
    {
        var property = target.GetType().GetProperty(
                           propertyName,
                           BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                       ?? throw new MissingMemberException(target.GetType().FullName, propertyName);
        property.SetValue(target, value);
    }

    private static AwBackgroundColorPalette CreatePalette() => new()
    {
        PresetId = "test-preset",
        Colors = ["#FFFFFF", "#112233"],
        SelectedColor = "#FFFFFF",
        DefaultColor = "#FFFFFF",
        Localize = key => key
    };

    private static void EnsureSettingsCssRegistered()
    {
        var settings = new FakeSettingsService();
        var services = new FakeServiceProvider();
        services.Add<ISettingsService>(settings);
        var loc = new LocalizationService(settings, () => "zh-CN");
        services.Add<ILocalizationService>(loc);
        var view = new AwSettingsView(null!, services, () => { }, initialSection: "general");
        _ = view.BuildShellForTest();
    }

    private static void MovePointer(HeadlessFixture fixture, float x, float y)
    {
        fixture.Headless.SendPointer(new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 1,
            position: new global::AwAUI.Point(x, y),
            changedButton: PointerButtons.None,
            buttons: PointerButtons.None,
            modifiers: KeyModifiers.None,
            timestamp: TimeSpan.Zero));
    }

    private static void ClickPointer(HeadlessFixture fixture, float x, float y)
    {
        var position = new global::AwAUI.Point(x, y);
        fixture.Headless.SendPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Mouse, 1, position, PointerButtons.Left, PointerButtons.Left,
            KeyModifiers.None, TimeSpan.Zero));
        fixture.Headless.SendPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Mouse, 1, position, PointerButtons.Left, PointerButtons.None,
            KeyModifiers.None, TimeSpan.Zero));
    }

    private static global::AwAUI.Color AccentColor()
    {
        ThemeStylesheet.Apply(false, false);
        return global::AwAUI.Color.Parse("#2463D4");
    }

    private static bool ColorNear(global::AwAUI.Color a, global::AwAUI.Color b)
        => Math.Abs(a.R - b.R) < 0.03f && Math.Abs(a.G - b.G) < 0.03f && Math.Abs(a.B - b.B) < 0.03f;

    private static int CountAccentPixels(Bitmap bitmap, global::AwAUI.Rect rect)
    {
        var count = 0;
        for (var y = (int)Math.Floor(rect.Top); y <= (int)Math.Ceiling(rect.Bottom); y++)
        {
            for (var x = (int)Math.Floor(rect.Left); x <= (int)Math.Ceiling(rect.Right); x++)
            {
                if (x < 0 || y < 0 || x >= bitmap.Width || y >= bitmap.Height)
                    continue;
                var px = bitmap.GetPixel(x, y);
                if (px.B > 0.7f && px.B < 0.92f && px.R < 0.25f && px.G > 0.3f && px.G < 0.5f)
                    count++;
            }
        }
        return count;
    }

    private static T? FindNode<T>(Node root, string? attribute, string? value) where T : ElementNode
        => FindAllNodes<T>(root, attribute, value).FirstOrDefault();

    private static List<T> FindAllNodes<T>(Node root, string? attribute = null, string? value = null) where T : ElementNode
    {
        var results = new List<T>();
        bool Matches(ElementNode node)
        {
            if (attribute == null)
                return true;
            if (string.Equals(attribute, "class", StringComparison.Ordinal))
            {
                var classText = node.Class.Text ?? "";
                return classText.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Any(cls => string.Equals(cls, value, StringComparison.Ordinal));
            }
            return string.Equals(node.Attributes[attribute]?.ToString(), value, StringComparison.Ordinal);
        }
        void Walk(Node node)
        {
            if (node is T typed && Matches(typed))
                results.Add(typed);
            if (node is ElementNode elementNode)
            {
                foreach (var child in elementNode.Children)
                    Walk(child);
            }
            else if (node is AwBackdropGlassSurface { Child: { } child })
            {
                Walk(child);
            }
        }
        Walk(root);
        return results;
    }

    private static T? FindLive<T>(
        UIRoot root,
        string attribute,
        string value,
        string? secondAttribute = null,
        string? secondValue = null)
        where T : Element
    {
        return Descendants(root.RootElement).OfType<T>().FirstOrDefault(element =>
            string.Equals(element.GetAttribute(attribute), value, StringComparison.Ordinal)
            && (secondAttribute == null
                || string.Equals(element.GetAttribute(secondAttribute), secondValue, StringComparison.Ordinal)));
    }

    private static Dictionary<Element, Element> BuildParentMap(Element root)
    {
        var map = new Dictionary<Element, Element>();
        void Walk(Element parent)
        {
            foreach (var child in parent.Children)
            {
                map[child] = parent;
                Walk(child);
            }
        }
        Walk(root);
        return map;
    }

    private static IEnumerable<Element> Descendants(Element root)
    {
        yield return root;
        foreach (var child in root.Children)
            foreach (var nested in Descendants(child))
                yield return nested;
    }

    private static string[] SplitClasses(ClassValue cls)
        => (cls.ToString() ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private sealed class HeadlessFixture : IDisposable
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo ApplicationCurrentField =
            typeof(Application).GetField("<Current>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(Application).FullName, "<Current>k__BackingField");

        private readonly HeadlessPlatform _platform;
        private readonly UIHost _bootstrapHost;
        private readonly UIHost _host;
        private readonly HeadlessWindowHandle _headlessWindow;
        private readonly Application? _previousApplication;

        public HeadlessFixture(Node content, float width, float height)
        {
            _platform = new HeadlessPlatform { DefaultScale = 1.0 };
            _bootstrapHost = AwAppBuilder.Create()
                .UsePlatform(_platform)
                .UseSoftwareRenderer()
                .CreateHost(new Div());

            var lifetime = new DesktopApplicationLifetime(
                _platform,
                new SoftwareRenderBackend(),
                _bootstrapHost.Root.TextEngine!);
            var application = new Application();
            typeof(Application).GetField("<Lifetime>k__BackingField", PrivateInstance)!
                .SetValue(application, lifetime);
            application.WindowManager = new DesktopWindowManager(lifetime);
            typeof(Application).GetField("<Styles>k__BackingField", PrivateInstance)!
                .SetValue(application, new List<global::AwAUI.Css.StyleSheet>());
            typeof(Application).GetField("_platformServices", PrivateInstance)!
                .SetValue(application, _bootstrapHost.Platform);

            _previousApplication = Application.Current;
            ApplicationCurrentField.SetValue(null, application);

            Window = new Window { Content = content };
            Window.Show();
            _host = Window.Host ?? throw new InvalidOperationException("Headless window did not create a UIHost.");
            _headlessWindow = (HeadlessWindowHandle)_host.Window;
            _headlessWindow.SetClientSize(new global::AwAUI.Size(width, height));
            _host.RunFrame();
        }

        public Window Window { get; }
        public UIRoot Root => _host.Root;
        public HeadlessWindowHandle Headless => _headlessWindow;
        public Bitmap Framebuffer => _headlessWindow.Framebuffer
            ?? throw new InvalidOperationException("No framebuffer.");

        public void RunFrame() => _host.RunFrame();

        public void Dispose()
        {
            try { Window.Close(); } catch { }
            try { _host.Dispose(); } catch { }
            try { _bootstrapHost.Dispose(); } catch { }
            ApplicationCurrentField.SetValue(null, _previousApplication);
        }
    }

    private sealed class FakeServiceProvider : IServiceProvider
    {
        private readonly Dictionary<Type, object> _map = [];
        public void Add<T>(T instance) where T : class => _map[typeof(T)] = instance;
        public object? GetService(Type serviceType) => _map.TryGetValue(serviceType, out var service) ? service : null;
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _store.TryGetValue(key, out var value) ? value : null;
        public T Get<T>(string key, T defaultValue)
        {
            if (!_store.TryGetValue(key, out var raw))
                return defaultValue;
            if (typeof(T) == typeof(string))
                return (T)(object)raw;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var flag))
                return (T)(object)flag;
            if (typeof(T) == typeof(int)
                && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                return (T)(object)number;
            return defaultValue;
        }
        public void Set(string key, string value)
        {
            _store[key] = value;
            SettingChanged?.Invoke(key);
        }
        public void Set<T>(string key, T value)
        {
            _store[key] = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            SettingChanged?.Invoke(key);
        }
        public Dictionary<string, string> GetAll() => new(_store, StringComparer.Ordinal);
    }

    private sealed class FakeStorageProvider : IStorageProvider
    {
        public bool CanOpen => true;
        public bool CanSave => false;
        public bool CanPickFolder => true;
        public IReadOnlyList<IStorageFile> FilesToReturn { get; set; } = [];
        public Task<IReadOnlyList<IStorageFile>> OpenFilePickerAsync(FilePickerOpenOptions options)
            => Task.FromResult(FilesToReturn);
        public Task<IStorageFile?> SaveFilePickerAsync(FilePickerSaveOptions options) => Task.FromResult<IStorageFile?>(null);
        public Task<IReadOnlyList<IStorageFolder>> OpenFolderPickerAsync(FolderPickerOpenOptions options)
            => Task.FromResult<IReadOnlyList<IStorageFolder>>([]);
        public Task<IStorageFolder?> TryGetFolderFromPathAsync(Uri folderPath) => Task.FromResult<IStorageFolder?>(null);
        public Task<IStorageFile?> TryGetFileFromPathAsync(Uri filePath) => Task.FromResult<IStorageFile?>(null);
    }
}
