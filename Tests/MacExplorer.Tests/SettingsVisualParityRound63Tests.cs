using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.IO;
using SkiaSharp;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Serialization;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SettingsVisualParityRound63Tests
{
    // ==================== 1. SHELL GEOMETRY, ABOUT PLACEMENT & LOCAL NAV CLASS ====================

    [Fact]
    public void Shell_NavRailWidth212Outer232_CenteredMaxWidth780_AndAboutFollowsLastNavInScroll()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var view = CreateView(settings, loc, initialSection: "general");

        var shell = view.BuildShellForTest();

        // Rail inner width 212 + margin-left 12 + margin-right 8 == 232px outer column (matches SettingsStyles.axaml)
        var rail = FindByRole<Div>(shell, "settings-nav-rail");
        var railStyle = rail.Style.Text ?? "";
        Assert.Contains("width:212px;", railStyle, StringComparison.Ordinal);
        Assert.Contains("margin:12px 8px 12px 12px;", railStyle, StringComparison.Ordinal);

        // Content scroll host centers page container; standard page max-width 780 centered
        var scrollHost = FindByRole<Div>(shell, "settings-content-scroll");
        Assert.Contains("align-items:center;", scrollHost.Style.Text ?? "", StringComparison.Ordinal);
        var pageContainer = FindByRole<Div>(shell, "settings-page-container");
        var pageStyle = pageContainer.Style.Text ?? "";
        Assert.Contains("max-width:780px;", pageStyle, StringComparison.Ordinal);
        Assert.Contains("margin:0 auto;", pageStyle, StringComparison.Ordinal);
        Assert.Contains("align-self:center;", pageStyle, StringComparison.Ordinal);

        // Plugins page preserves max-width 980 centered
        view.SelectSection("plugins");
        var pluginsPage = FindByRole<Div>(view.BuildShellForTest(), "settings-page-container");
        Assert.Contains("max-width:980px;", pluginsPage.Style.Text ?? "", StringComparison.Ordinal);
        Assert.Contains("margin:0 auto;", pluginsPage.Style.Text ?? "", StringComparison.Ordinal);

        // About divider + About nav item live INSIDE settings-nav-list immediately after shortcuts (not pinned bottom)
        var navList = FindByRole<Div>(shell, "settings-nav-list");
        Assert.Equal("tablist", navList.Attributes["role"]);
        Assert.Equal("vertical", navList.Attributes["aria-orientation"]);
        Assert.Equal(13, navList.Children.Count); // 11 sections + 1 divider + 1 about

        var shortcutsNode = Assert.IsType<Div>(navList.Children[10]);
        var dividerNode = Assert.IsType<Div>(navList.Children[11]);
        var aboutNode = Assert.IsType<Div>(navList.Children[12]);
        Assert.Equal("shortcuts", shortcutsNode.Attributes["data-section"]);
        Assert.Equal("settings-about-divider", dividerNode.Attributes["data-role"]);
        Assert.Equal("about", aboutNode.Attributes["data-section"]);
    }

    [Fact]
    public void NavItems_UseLocalClassWithoutBlueActiveOutline_PreserveGlobalSidebar_AndSupportKeyboard()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var view = CreateView(settings, loc, initialSection: "general");
        var focusedNavs = new List<string>();
        view.OnNavItemFocusedForTest = id => focusedNavs.Add(id);

        var shell = view.BuildShellForTest();
        var navItems = FindAllByRole<Div>(shell, "settings-nav-item");
        Assert.Equal(12, navItems.Count);

        foreach (var item in navItems)
        {
            var classes = SplitClasses(item.Class);
            Assert.Contains("settings-nav-item", classes);
            Assert.DoesNotContain("sidebar-item", classes);
            Assert.Equal("tab", item.Attributes["role"]);
            Assert.Equal(0, item.TabIndex);
        }

        // Local stylesheet removes active outline while keeping keyboard focus-visible ring,
        // and global .sidebar-item.active remains untouched for other views.
        var localCss = AwSettingsView.SettingsLocalCssForTest;
        Assert.Contains(".settings-nav-item.active", localCss, StringComparison.Ordinal);
        Assert.Contains("box-shadow: none;", localCss, StringComparison.Ordinal);
        Assert.Contains(".settings-nav-item:focus-visible", localCss, StringComparison.Ordinal);
        Assert.Contains("var(--focus-outline-shadow)", localCss, StringComparison.Ordinal);
        Assert.Contains(".sidebar-item.active", ThemeStylesheet.BaseCss, StringComparison.Ordinal);
        Assert.Contains("var(--sidebar-selected-outline)", ThemeStylesheet.BaseCss, StringComparison.Ordinal);

        // Keyboard navigation: ArrowDown -> appearance, End -> about, Home -> general, Enter/Space activate
        var generalNav = navItems[0];
        Assert.Equal("true", generalNav.Attributes["aria-selected"]);
        generalNav.OnKeyDown!(CreateKeyEvent("ArrowDown"));
        Assert.Equal("appearance", view.ActiveSectionForTest);
        Assert.Equal("appearance", focusedNavs[^1]);

        var updatedNavs = FindAllByRole<Div>(view.BuildShellForTest(), "settings-nav-item");
        Assert.Equal("true", updatedNavs[1].Attributes["aria-selected"]);
        updatedNavs[1].OnKeyDown!(CreateKeyEvent("End"));
        Assert.Equal("about", view.ActiveSectionForTest);
        Assert.Equal("about", focusedNavs[^1]);

        var aboutNav = FindAllByRole<Div>(view.BuildShellForTest(), "settings-nav-item")[^1];
        aboutNav.OnKeyDown!(CreateKeyEvent("Home"));
        Assert.Equal("general", view.ActiveSectionForTest);
        Assert.Equal("general", focusedNavs[^1]);

        updatedNavs[2].OnKeyDown!(CreateKeyEvent(" "));
        Assert.Equal("display", view.ActiveSectionForTest);
    }

    // ==================== 2. APPEARANCE 3x3 COMPACT GRID & ENABLE TOGGLE GUARD ====================

    [Fact]
    public void Appearance_HasExactly9PresetCardsIn3x3Grid_CompactLayout_AndToggleDisabledWhenNoBackground()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        using var bg = new BackgroundThemeService(settings, "/virtual/themes");
        var view = CreateView(settings, loc, bgService: bg);

        var page = view.BuildAppearancePageForTest();

        // Preset grid strictly 3x3 (9 cards) — no 10th "默认纯色" tile in the grid
        var grid = FindByRole<Div>(page, "background-preset-grid");
        Assert.Contains("repeat(3, minmax(0, 1fr))", grid.Style.Text ?? "", StringComparison.Ordinal);
        Assert.Equal(9, grid.Children.Count);
        var presetCards = FindAllByRole<Div>(grid, "background-preset-card");
        Assert.Equal(9, presetCards.Count);
        Assert.Null(TryFindByRole<Div>(grid, "background-default-solid"));

        // Import row and opacity row present in the same compact card
        Assert.NotNull(TryFindByRole<Div>(page, "background-import-row"));
        Assert.NotNull(TryFindByRole<Div>(page, "background-opacity-row"));

        // Background enable toggle is DISABLED when no stored image or preset exists
        var toggleHost = FindByRole<Div>(page, "background-enable-toggle");
        var sw = Assert.IsType<CompactSwitchView>(toggleHost.Children[0]);
        Assert.False(sw.IsEnabled);
        Assert.False(sw.IsChecked);

        var track = sw.BuildTrackForTest();
        Assert.Equal("true", track.Attributes["aria-disabled"]);
        Assert.Null(track.TabIndex);
        track.OnKeyDown?.Invoke(CreateKeyEvent(" "));
        Assert.False(bg.Options.Enabled);
        Assert.False(settings.Get("themed_backdrop_enabled", false));
    }

    [Fact]
    public async Task Appearance_ToggleOffPreservesStoredCustomImageWithoutReset_AndToggleOnRespectsFeatureGate()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var initial = new BackgroundThemeOptions
        {
            Enabled = true,
            PresetId = "",
            ImageFile = "0123456789abcdef0123456789abcdef.png",
            DisplayName = "wallpaper.png",
            Strength = 62,
            TextureStrength = 28
        };
        settings.Set(BackgroundThemeService.SettingKey, JsonSerializer.Serialize(initial, AppJsonContext.Default.BackgroundThemeOptions));
        settings.Set("themed_backdrop_enabled", true);

        var dir = Path.Combine(Path.GetTempPath(), "aw-theme-synthetic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
        using (var pixels = new SKBitmap(32, 24))
        {
            pixels.Erase(SKColors.CornflowerBlue);
            using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
            using var output = File.Create(Path.Combine(dir, initial.ImageFile));
            png.SaveTo(output);
        }
        using var bg = new BackgroundThemeService(settings, dir);
        await bg.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(bg.Image);
        var gateAllow = false;
        var gateChecks = 0;
        var view = CreateView(settings, loc, bgService: bg);
        view.FeatureAccessTryUseOverride = f =>
        {
            Assert.Equal(PremiumFeature.BackgroundThemes, f);
            gateChecks++;
            return gateAllow;
        };

        // Stored custom image enables the toggle
        var pageOn = view.BuildAppearancePageForTest();
        var swOn = Assert.IsType<CompactSwitchView>(FindByRole<Div>(pageOn, "background-enable-toggle").Children[0]);
        Assert.True(swOn.IsEnabled);
        Assert.True(swOn.IsChecked);

        // Toggle OFF safely disables without Reset() or deleting stored image metadata
        swOn.BuildTrackForTest().OnKeyDown?.Invoke(CreateKeyEvent(" "));
        Assert.False(bg.Options.Enabled);
        Assert.Equal("0123456789abcdef0123456789abcdef.png", bg.Options.ImageFile);
        Assert.Equal("wallpaper.png", bg.Options.DisplayName);
        Assert.Equal(62, bg.Options.Strength);
        Assert.Equal(28, bg.Options.TextureStrength);

        // Toggle stays enabled (stored image still present) and checks feature gate when turning back ON
        var pageOff = view.BuildAppearancePageForTest();
        var swOff = Assert.IsType<CompactSwitchView>(FindByRole<Div>(pageOff, "background-enable-toggle").Children[0]);
        Assert.True(swOff.IsEnabled);
        Assert.False(swOff.IsChecked);

        swOff.BuildTrackForTest().OnKeyDown?.Invoke(CreateKeyEvent(" "));
        Assert.Equal(1, gateChecks);
        Assert.False(bg.Options.Enabled);

        // When feature gate permits, toggling ON re-enables without losing stored image or strength
        gateAllow = true;
        var swOffRetry = Assert.IsType<CompactSwitchView>(FindByRole<Div>(view.BuildAppearancePageForTest(), "background-enable-toggle").Children[0]);
        swOffRetry.BuildTrackForTest().OnKeyDown?.Invoke(CreateKeyEvent(" "));
        Assert.Equal(2, gateChecks);
        Assert.True(bg.Options.Enabled);
        Assert.Equal("0123456789abcdef0123456789abcdef.png", bg.Options.ImageFile);
        Assert.Equal(62, bg.Options.Strength);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Appearance_StoredButMissingImageDoesNotEnableSwitch()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var initial = new BackgroundThemeOptions { Enabled = false, ImageFile = "0123456789abcdef0123456789abcdef.png", DisplayName = "missing.png" };
        settings.Set(BackgroundThemeService.SettingKey, JsonSerializer.Serialize(initial, AppJsonContext.Default.BackgroundThemeOptions));
        using var bg = new BackgroundThemeService(settings, Path.Combine(Path.GetTempPath(), "aw-theme-missing-" + Guid.NewGuid().ToString("N")));
        await bg.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(bg.Image);
        var sw = Assert.IsType<CompactSwitchView>(FindByRole<Div>(CreateView(settings, loc, bgService: bg).BuildAppearancePageForTest(), "background-enable-toggle").Children[0]);
        Assert.False(sw.IsEnabled);
        Assert.False(sw.IsChecked);
        sw.BuildTrackForTest().OnKeyDown?.Invoke(CreateKeyEvent(" "));
        Assert.False(bg.Options.Enabled);
    }

    [Fact]
    public void Appearance_ColorPalette_CommitsOnlyValidHexAndTwoStageEscape()
    {
        var selected = new List<string>(); var reset = 0; var close = 0;
        var palette = new AwBackgroundColorPalette
        {
            PresetId = "synthetic", SelectedColor = "#112233", DefaultColor = "#445566", Colors = ["#112233", "#AABBCC"],
            OnColorChanged = selected.Add, OnResetRequested = () => reset++, OnCloseRequested = () => close++, Localize = x => x
        };
        var body = palette.BuildForTest();
        var input = FindByRole<Input>(body, "background-palette-input");
        input.OnInput!(new InputEvent("input", "#abcdef"));
        Assert.Empty(selected);
        input.OnKeyDown!(CreateKeyEvent("Enter"));
        Assert.Equal(new[] { "#ABCDEF" }, selected);
        input.OnInput!(new InputEvent("input", "#INVALID"));
        input.OnKeyDown!(CreateKeyEvent("Enter"));
        Assert.NotNull(palette.ErrorTextForTest);
        Assert.Equal("#ABCDEF", palette.CommittedColorForTest);
        input.OnKeyDown!(CreateKeyEvent("Escape"));
        Assert.Equal(0, close);
        Assert.Equal("#ABCDEF", palette.DraftTextForTest);
        Assert.Null(palette.ErrorTextForTest);
        FindByRole<Div>(palette.BuildForTest(), "background-palette-reset").OnClick!(null!);
        Assert.Equal(1, reset);
        Assert.Equal("#445566", palette.CommittedColorForTest);
        input.OnKeyDown!(CreateKeyEvent("Escape"));
        Assert.Equal(1, close);
    }

    // ==================== 3. DISPLAY FOLDER PREVIEW 80x80, RADIO KEYBOARD, DISABLED & CLASSIC PHOTO ====================

    [Fact]
    public void Display_FolderPreviewsAre80x80_RadioKeyboardMovesSelectionAndFocus_AndRespectsDisabledAndFeatureGate()
    {
        var settings = new FakeSettingsService();
        settings.Set(FolderPhotoCoverStyles.SettingKey, FolderPhotoCoverStyles.Value(FolderPhotoCoverStyle.Default));
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var view = CreateView(settings, loc, initialSection: "display");

        var focusedIndices = new List<int>();
        view.OnFolderStyleFocusedForTest = i => focusedIndices.Add(i);

        var page = view.BuildDisplayPageForTest();

        // Radiogroup semantics + 6 options + 80x80 preview images
        var picker = FindByRole<Div>(page, "folder-style-picker");
        Assert.Equal("radiogroup", picker.Attributes["role"]);
        Assert.Contains("max-width:660px;", picker.Style.Text ?? "", StringComparison.Ordinal);

        var options = FindAllByRole<Div>(picker, "folder-style-option");
        Assert.Equal(6, options.Count);
        Assert.Equal("true", options[0].Attributes["aria-checked"]);
        Assert.Equal(0, options[0].TabIndex);
        Assert.Equal(-1, options[1].TabIndex);

        var allPreviewImages = FindAllNodes<Image>(picker);
        Assert.Equal(9, allPreviewImages.Count); // 3 pair styles (6 imgs) + 3 portfolio styles (3 imgs)
        foreach (var img in allPreviewImages)
        {
            Assert.Equal(80, img.Width);
            Assert.Equal(80, img.Height);
            Assert.Contains("width:80px;height:80px;", img.Style.Text ?? "", StringComparison.Ordinal);
        }

        // Disable Frosted (index 1) -> ArrowRight from Default (0) skips disabled Frosted to Skeuomorphic (2) and moves focus
        view.IsFolderStyleDisabledOverride = s => s == FolderPhotoCoverStyle.Frosted;
        var pageWithDisabled = view.BuildDisplayPageForTest();
        var optsWithDisabled = FindAllByRole<Div>(pageWithDisabled, "folder-style-option");
        Assert.Equal("true", optsWithDisabled[1].Attributes["aria-disabled"]);
        Assert.Null(optsWithDisabled[1].TabIndex);
        Assert.Null(optsWithDisabled[1].OnClick);
        Assert.Null(optsWithDisabled[1].OnKeyDown);

        optsWithDisabled[0].OnKeyDown!(CreateKeyEvent("ArrowRight"));
        Assert.Equal(FolderPhotoCoverStyle.Skeuomorphic, view.SelectedFolderStyleForTest);
        Assert.Equal(2, focusedIndices[^1]);
        Assert.Equal("skeuomorphic", settings.Get(FolderPhotoCoverStyles.SettingKey));

        // Feature gating blocks Portfolio (index 3) without mutating style or settings
        var gateBlockedCalls = 0;
        view.FolderStyleFeatureGateOverride = s =>
        {
            if (s == FolderPhotoCoverStyle.Portfolio)
            {
                gateBlockedCalls++;
                return false;
            }
            return true;
        };
        var optsAfterMove = FindAllByRole<Div>(view.BuildDisplayPageForTest(), "folder-style-option");
        optsAfterMove[2].OnKeyDown!(CreateKeyEvent("ArrowRight"));
        Assert.Equal(1, gateBlockedCalls);
        Assert.Equal(FolderPhotoCoverStyle.Skeuomorphic, view.SelectedFolderStyleForTest);
        Assert.Equal("skeuomorphic", settings.Get(FolderPhotoCoverStyles.SettingKey));

        // End key selects PortfolioWindowsYellow (index 5) and focuses index 5; Enter/Space on index 0 selects Default
        view.FolderStyleFeatureGateOverride = null;
        optsAfterMove[2].OnKeyDown!(CreateKeyEvent("End"));
        Assert.Equal(FolderPhotoCoverStyle.PortfolioWindowsYellow, view.SelectedFolderStyleForTest);
        Assert.Equal(5, focusedIndices[^1]);

        var optsAtEnd = FindAllByRole<Div>(view.BuildDisplayPageForTest(), "folder-style-option");
        optsAtEnd[0].OnKeyDown!(CreateKeyEvent("Enter"));
        Assert.Equal(FolderPhotoCoverStyle.Default, view.SelectedFolderStyleForTest);
        Assert.Equal(0, focusedIndices[^1]);

        optsAtEnd[2].OnKeyDown!(CreateKeyEvent(" "));
        Assert.Equal(FolderPhotoCoverStyle.Skeuomorphic, view.SelectedFolderStyleForTest);
        Assert.Equal(2, focusedIndices[^1]);
    }

    [Fact]
    public void Display_PortfolioStyleDisablesFolderPhotoCoversToggle_AndClassicReenablesIt()
    {
        var settings = new FakeSettingsService();
        settings.Set(FolderPhotoCoverStyles.SettingKey, FolderPhotoCoverStyles.Value(FolderPhotoCoverStyle.PortfolioMacBlue));
        settings.Set("folder_photo_covers_enabled", false);
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var view = CreateView(settings, loc, initialSection: "display");

        // PortfolioMacBlue -> photo covers toggle is genuinely disabled
        var portfolioPage = view.BuildDisplayPageForTest();
        var toggleHost = FindByRole<Div>(portfolioPage, "folder-photo-covers-toggle");
        var sw = Assert.IsType<CompactSwitchView>(toggleHost.Children[0]);
        Assert.False(sw.IsEnabled);
        var track = sw.BuildTrackForTest();
        Assert.Equal("true", track.Attributes["aria-disabled"]);
        Assert.Null(track.TabIndex);

        track.OnKeyDown?.Invoke(CreateKeyEvent(" "));
        Assert.False(view.FolderPhotoCoversForTest);
        Assert.False(settings.Get("folder_photo_covers_enabled", false));

        // Switching to Default (Classic) re-enables the toggle
        var defaultOpt = FindAllByRole<Div>(portfolioPage, "folder-style-option")[0];
        defaultOpt.OnClick!(null!);
        Assert.Equal(FolderPhotoCoverStyle.Default, view.SelectedFolderStyleForTest);

        var classicPage = view.BuildDisplayPageForTest();
        var classicSw = Assert.IsType<CompactSwitchView>(FindByRole<Div>(classicPage, "folder-photo-covers-toggle").Children[0]);
        Assert.True(classicSw.IsEnabled);
        classicSw.BuildTrackForTest().OnKeyDown?.Invoke(CreateKeyEvent(" "));
        Assert.True(view.FolderPhotoCoversForTest);
    }

    [Fact]
    public void Display_ClassicPhotoThumbnailUsesDistinctCacheKeyBetweenFallbackAndLoaded_NoFileScan()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var view = CreateView(settings, loc, initialSection: "display");

        try
        {
            AwSettingsView.SetFolderPreviewCacheForTest(FolderPhotoCoverStyle.Default, photo: false, null);
            AwSettingsView.SetFolderPreviewCacheForTest(FolderPhotoCoverStyle.Default, photo: true, null);

            var fallbackPage = view.BuildDisplayPageForTest();
            var fallbackEmpty = FindPreviewImage(fallbackPage, "folder-preview-empty", FolderPhotoCoverStyle.Default);
            var fallbackPhoto = FindPreviewImage(fallbackPage, "folder-preview-photo", FolderPhotoCoverStyle.Default);
            Assert.Equal("fallback", fallbackEmpty.Attributes["data-preview-state"]);
            Assert.Equal("fallback", fallbackPhoto.Attributes["data-preview-state"]);
            var fallbackPhotoKey = fallbackPhoto.Attributes["data-source-key"];

            // Populate in-memory valid 1x1 PNG preview bytes (zero filesystem scan)
            byte[] emptyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a8b8AAAAASUVORK5CYII=");
            byte[] photoPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
            AwSettingsView.SetFolderPreviewCacheForTest(FolderPhotoCoverStyle.Default, photo: false, emptyPng);
            AwSettingsView.SetFolderPreviewCacheForTest(FolderPhotoCoverStyle.Default, photo: true, photoPng);

            var loadedPage = view.BuildDisplayPageForTest();
            var loadedEmpty = FindPreviewImage(loadedPage, "folder-preview-empty", FolderPhotoCoverStyle.Default);
            var loadedPhoto = FindPreviewImage(loadedPage, "folder-preview-photo", FolderPhotoCoverStyle.Default);
            Assert.Equal("loaded", loadedEmpty.Attributes["data-preview-state"]);
            Assert.Equal("loaded", loadedPhoto.Attributes["data-preview-state"]);
            Assert.NotEqual(fallbackPhotoKey, loadedPhoto.Attributes["data-source-key"]);
            Assert.NotEqual(loadedEmpty.Attributes["data-source-key"], loadedPhoto.Attributes["data-source-key"]);
        }
        finally
        {
            AwSettingsView.SetFolderPreviewCacheForTest(FolderPhotoCoverStyle.Default, photo: false, null);
            AwSettingsView.SetFolderPreviewCacheForTest(FolderPhotoCoverStyle.Default, photo: true, null);
        }
    }

    // ==================== 4. INTEGRATIONS PARITY (NO AIRDROP PROMO, NO EMPTY SEND BUTTON) ====================

    [Fact]
    public void Integrations_RemovesAirDropPromoAndEmptySendButton_PreservesRawPathAndRealReceiveAction()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var ls = new FakeLocalSendService
        {
            Enabled = true,
            ReceiveDirectory = "/virtual/Users/demo/Downloads"
        };
        var receiveOpens = 0;
        var view = CreateView(settings, loc, localSend: ls);
        view.OnOpenLocalSendReceive = () => receiveOpens++;

        var page = view.BuildIntegrationsPageForTest();

        // No Settings-only AirDrop promo row and no Settings-only empty-list send dialog button
        var allTexts = CollectSpanTexts(page);
        Assert.DoesNotContain(allTexts, t => t.Contains("AirDrop", StringComparison.OrdinalIgnoreCase) || t.Contains("隔空投送", StringComparison.Ordinal));
        Assert.DoesNotContain(allTexts, t => t.Contains("发送弹窗", StringComparison.Ordinal));
        Assert.Null(TryFindByRole<Div>(page, "localsend-send"));

        // Receive directory displayed directly without home-path sanitization mismatch
        var dirSpan = FindByRole<Span>(page, "localsend-directory-text");
        Assert.Equal("/virtual/Users/demo/Downloads", dirSpan.Attributes["title"]);
        Assert.Equal("/virtual/Users/demo/Downloads", dirSpan.Attributes["data-text"]);

        // Real choose-directory and receive actions remain wired
        Assert.NotNull(FindByRole<Div>(page, "localsend-choose-directory").OnClick);
        var recvBtn = FindByRole<Div>(page, "localsend-receive");
        Assert.NotNull(recvBtn.OnClick);
        recvBtn.OnClick!(null!);
        Assert.Equal(1, receiveOpens);
    }

    // ==================== HELPERS & FAKES ====================

    private static AwSettingsView CreateView(
        FakeSettingsService settings,
        ILocalizationService loc,
        BackgroundThemeService? bgService = null,
        ILocalSendService? localSend = null,
        string initialSection = "general")
    {
        var services = new FakeServiceProvider();
        services.Add<ISettingsService>(settings);
        services.Add<ILocalizationService>(loc);
        if (bgService != null) services.Add(bgService);
        if (localSend != null) services.Add(localSend);
        return new AwSettingsView(null!, services, () => { }, initialSection: initialSection);
    }

    private static KeyEvent CreateKeyEvent(string key)
    {
        var e = new KeyEvent("keydown");
        typeof(KeyEvent).GetProperty(nameof(e.Key))!.SetValue(e, key);
        return e;
    }

    private static string[] SplitClasses(ClassValue cls)
        => (cls.ToString() ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static T FindByRole<T>(Node root, string role) where T : ElementNode
    {
        var found = TryFindByRole<T>(root, role);
        Assert.NotNull(found);
        return found!;
    }

    private static T? TryFindByRole<T>(Node root, string role) where T : ElementNode
    {
        if (root is T typed && string.Equals(typed.Attributes["data-role"], role, StringComparison.Ordinal))
            return typed;
        if (root is ElementNode element)
        {
            foreach (var child in element.Children)
            {
                var hit = TryFindByRole<T>(child, role);
                if (hit != null) return hit;
            }
        }
        return null;
    }

    private static List<T> FindAllByRole<T>(Node root, string role) where T : ElementNode
    {
        var results = new List<T>();
        CollectByRole(root, role, results);
        return results;
    }

    private static void CollectByRole<T>(Node node, string role, List<T> results) where T : ElementNode
    {
        if (node is T typed && string.Equals(typed.Attributes["data-role"], role, StringComparison.Ordinal))
            results.Add(typed);
        if (node is ElementNode element)
        {
            foreach (var child in element.Children)
                CollectByRole(child, role, results);
        }
    }

    private static List<T> FindAllNodes<T>(Node root) where T : Node
    {
        var results = new List<T>();
        CollectNodes(root, results);
        return results;
    }

    private static void CollectNodes<T>(Node node, List<T> results) where T : Node
    {
        if (node is T typed) results.Add(typed);
        if (node is ElementNode element)
        {
            foreach (var child in element.Children)
                CollectNodes(child, results);
        }
    }

    private static Image FindPreviewImage(Node root, string role, FolderPhotoCoverStyle style)
    {
        var match = FindAllByRole<Image>(root, role)
            .FirstOrDefault(i => string.Equals(i.Attributes["data-style"], style.ToString(), StringComparison.Ordinal));
        Assert.NotNull(match);
        return match!;
    }

    private static List<string> CollectSpanTexts(Node root)
    {
        var texts = new List<string>();
        CollectNodeTexts(root, texts);
        return texts;
    }

    private static void CollectNodeTexts(Node node, List<string> texts)
    {
        if (node.GetType().GetProperty("Text")?.GetValue(node) is string s && !string.IsNullOrEmpty(s))
            texts.Add(s);
        if (node is ElementNode element)
        {
            if (element.Attributes["data-text"] is { Length: > 0 } dt)
                texts.Add(dt);
            if (element.Attributes["data-label"] is { Length: > 0 } dl)
                texts.Add(dl);
            foreach (var child in element.Children)
                CollectNodeTexts(child, texts);
        }
    }

    private sealed class FakeServiceProvider : IServiceProvider
    {
        private readonly Dictionary<Type, object> _map = [];
        public void Add<T>(T instance) where T : class => _map[typeof(T)] = instance;
        public object? GetService(Type serviceType) => _map.TryGetValue(serviceType, out var svc) ? svc : null;
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;

        public string? Get(string key) => _store.TryGetValue(key, out var val) ? val : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_store.TryGetValue(key, out var raw)) return defaultValue;
            if (typeof(T) == typeof(string)) return (T)(object)raw;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var b)) return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return (T)(object)i;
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

    private sealed class FakeLocalSendService : ILocalSendService
    {
        public bool Enabled { get; set; } = true;
        public string? LastError { get; set; }
        public int ListeningPort { get; set; } = 53317;
        public string Alias { get; set; } = "Test-Mac";
        public string ReceiveDirectory { get; set; } = "/virtual/Downloads";
        public Func<LocalSendIncomingRequest, CancellationToken, Task<LocalSendReceiveDecision>>? ConfirmReceiveAsync { get; set; }
        public Func<CancellationToken, Task<string?>>? RequestPinAsync { get; set; }
        public Task StartReceivingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopReceivingAsync() => Task.CompletedTask;
        public Task SetEnabledAsync(bool enabled) { Enabled = enabled; return Task.CompletedTask; }
        public Task<LocalSendDevice> ConnectByAddressAsync(string address, int port, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SendAsync(LocalSendDevice device, IReadOnlyList<string> paths) => Task.CompletedTask;
    }
}
