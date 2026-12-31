using System;
using System.Collections.Generic;
using System.Globalization;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class SidebarParityTests
{
    [Fact]
    public void Default1240Width_MatchesOldAvalonia240PaneAnd228Surface()
    {
        var layout = FinderSidebarView.ResolveSidebarLayout(workspaceWidth: 1240, forceCompact: false, preferredPaneWidth: 0);

        Assert.False(layout.IsCompact);
        Assert.Equal(240, layout.PaneWidth);
        Assert.Equal(228, layout.SurfaceWidth);
        Assert.Equal(150, layout.MinPaneWidth);
        Assert.Equal(420, layout.MaxPaneWidth);
        Assert.Equal(48, layout.RailWidth);
        Assert.Equal("width:228px;min-width:228px;max-width:228px;",
            FinderSidebarView.BuildRootInlineStyle(isRailMode: false, layout.SurfaceWidth));
    }

    [Fact]
    public void CompactBreakpoint_SwitchesAt1180AndUses220Pane208Surface()
    {
        var wide = FinderSidebarView.ResolveSidebarLayout(workspaceWidth: 1180, forceCompact: false, preferredPaneWidth: 0);
        var narrow = FinderSidebarView.ResolveSidebarLayout(workspaceWidth: 1179, forceCompact: false, preferredPaneWidth: 0);

        Assert.False(wide.IsCompact);
        Assert.Equal(240, wide.PaneWidth);
        Assert.Equal(228, wide.SurfaceWidth);

        Assert.True(narrow.IsCompact);
        Assert.Equal(220, narrow.PaneWidth);
        Assert.Equal(208, narrow.SurfaceWidth);
    }

    [Fact]
    public void SplitPaneAndUnknownWidth_RespectForceCompactDefaults()
    {
        var splitWide = FinderSidebarView.ResolveSidebarLayout(workspaceWidth: 1240, forceCompact: true, preferredPaneWidth: 0);
        var unknownSingle = FinderSidebarView.ResolveSidebarLayout(workspaceWidth: 0, forceCompact: false, preferredPaneWidth: 0);
        var unknownSplit = FinderSidebarView.ResolveSidebarLayout(workspaceWidth: 0, forceCompact: true, preferredPaneWidth: 0);

        Assert.True(splitWide.IsCompact);
        Assert.Equal(220, splitWide.PaneWidth);
        Assert.Equal(208, splitWide.SurfaceWidth);

        Assert.False(unknownSingle.IsCompact);
        Assert.Equal(240, unknownSingle.PaneWidth);
        Assert.Equal(228, unknownSingle.SurfaceWidth);

        Assert.True(unknownSplit.IsCompact);
        Assert.Equal(220, unknownSplit.PaneWidth);
        Assert.Equal(208, unknownSplit.SurfaceWidth);
    }

    [Theory]
    [InlineData(600, false, 400, 320, 308, 150, 320)]
    [InlineData(460, true, 240, 180, 168, 150, 180)]
    [InlineData(400, true, 300, 150, 138, 150, 150)]
    [InlineData(200, true, 240, 136, 124, 136, 136)]
    public void NarrowAndSplitWidths_ClampMatchingResponsiveWorkspaceLayout(
        double workspaceWidth,
        bool forceCompact,
        int preferredPaneWidth,
        int expectedPaneWidth,
        int expectedSurfaceWidth,
        int expectedMinPaneWidth,
        int expectedMaxPaneWidth)
    {
        var layout = FinderSidebarView.ResolveSidebarLayout(workspaceWidth, forceCompact, preferredPaneWidth);

        Assert.True(layout.IsCompact);
        Assert.Equal(expectedPaneWidth, layout.PaneWidth);
        Assert.Equal(expectedSurfaceWidth, layout.SurfaceWidth);
        Assert.Equal(expectedMinPaneWidth, layout.MinPaneWidth);
        Assert.Equal(expectedMaxPaneWidth, layout.MaxPaneWidth);
    }

    [Fact]
    public void DragResize_ClampsTo150To420AndDynamicCompactLimit()
    {
        Assert.Equal(420, FinderSidebarView.ResolveDragPaneWidth(1240, false, startPaneWidth: 240, deltaX: 300f));
        Assert.Equal(150, FinderSidebarView.ResolveDragPaneWidth(1240, false, startPaneWidth: 240, deltaX: -200f));
        Assert.Equal(285, FinderSidebarView.ResolveDragPaneWidth(1240, false, startPaneWidth: 240, deltaX: 45f));

        // 500px compact: max pane width = max(150, 500 - 280) = 220
        Assert.Equal(220, FinderSidebarView.ResolveDragPaneWidth(500, true, startPaneWidth: 220, deltaX: 80f));
        Assert.Equal(180, FinderSidebarView.ResolveDragPaneWidth(500, true, startPaneWidth: 220, deltaX: -40f));
    }

    [Fact]
    public void Preferences_PrefersWorkspaceKeyAndSupportsLegacySidebarWidthFallback()
    {
        var settings = new InMemorySettingsService();
        Assert.Equal(0, FinderSidebarView.LoadPreferredWidth(settings));

        settings.Set(FinderSidebarView.LegacySidebarWidthSettingKey, "-10");
        Assert.Equal(0, FinderSidebarView.LoadPreferredWidth(settings));

        settings.Set(FinderSidebarView.LegacySidebarWidthSettingKey, "264");
        Assert.Equal(264, FinderSidebarView.LoadPreferredWidth(settings));

        WorkspaceSidebarPreferences.SetWidthDeferred(settings, 296);
        Assert.Equal(296, FinderSidebarView.LoadPreferredWidth(settings));
    }

    [Fact]
    public void CommitSidebarResize_PersistsViaWorkspaceSidebarPreferencesOnlyOnChange()
    {
        var settings = new InMemorySettingsService();
        settings.Set(FinderSidebarView.LegacySidebarWidthSettingKey, "250");
        var preferred = 0;

        Assert.False(FinderSidebarView.CommitSidebarResize(settings, startPaneWidth: 240, finalPaneWidth: 240, ref preferred));
        Assert.Equal(0, preferred);
        Assert.Equal(0, settings.DeferredWriteCount);
        Assert.Equal(0, WorkspaceSidebarPreferences.GetWidth(settings));

        Assert.True(FinderSidebarView.CommitSidebarResize(settings, startPaneWidth: 240, finalPaneWidth: 312, ref preferred));
        Assert.Equal(312, preferred);
        Assert.Equal(1, settings.DeferredWriteCount);
        Assert.Equal(WorkspaceSidebarPreferences.WidthKey, settings.LastDeferredKey);
        Assert.Equal("312", settings.LastDeferredValue);
        Assert.Equal(312, WorkspaceSidebarPreferences.GetWidth(settings));
        Assert.Equal(312, FinderSidebarView.LoadPreferredWidth(settings));
    }

    [Fact]
    public void CardLayoutThreshold_Preserves185AndRailMode48()
    {
        Assert.True(FinderSidebarView.IsCardLayoutEffective(isRailMode: false, useSidebarCardLayout: true, paneWidth: 240));
        Assert.True(FinderSidebarView.IsCardLayoutEffective(isRailMode: false, useSidebarCardLayout: true, paneWidth: 185));
        Assert.False(FinderSidebarView.IsCardLayoutEffective(isRailMode: false, useSidebarCardLayout: true, paneWidth: 184));
        Assert.False(FinderSidebarView.IsCardLayoutEffective(isRailMode: false, useSidebarCardLayout: true, paneWidth: 150));
        Assert.False(FinderSidebarView.IsCardLayoutEffective(isRailMode: true, useSidebarCardLayout: true, paneWidth: 240));
        Assert.False(FinderSidebarView.IsCardLayoutEffective(isRailMode: false, useSidebarCardLayout: false, paneWidth: 240));

        Assert.Equal(48, FinderSidebarView.RailSidebarWidth);
        Assert.Null(FinderSidebarView.BuildRootInlineStyle(isRailMode: true, surfaceWidth: 228));
    }

    [Fact]
    public void PersistRailModeChange_UpdatesWorkspaceOpenKeyOnlyWhenNotForceCompact()
    {
        var settings = new InMemorySettingsService();
        Assert.True(WorkspaceSidebarPreferences.IsOpen(settings));

        FinderSidebarView.PersistRailModeChange(settings, nextRailMode: true, forceCompact: false);
        Assert.False(WorkspaceSidebarPreferences.IsOpen(settings));

        FinderSidebarView.PersistRailModeChange(settings, nextRailMode: false, forceCompact: true);
        Assert.False(WorkspaceSidebarPreferences.IsOpen(settings));

        FinderSidebarView.PersistRailModeChange(settings, nextRailMode: false, forceCompact: false);
        Assert.True(WorkspaceSidebarPreferences.IsOpen(settings));
    }

    [Fact]
    public void SidebarInstance_AdaptsAcrossWideNarrowSplitAndPreservesPreferredWidth()
    {
        var settings = new InMemorySettingsService();
        var services = new SimpleServiceProvider(settings);
        var sidebar = new FinderSidebarView(
            fileList: null!,
            services: services,
            activePage: "Files",
            onNavigatePath: _ => { },
            onOpenPage: _ => { },
            onOpenPluginSurface: (_, _) => { });

        sidebar.WorkspaceWidth = 1240;
        Assert.False(sidebar.IsCompactLayout);
        Assert.Equal(240, sidebar.SidebarWidth);
        Assert.Equal(228, sidebar.SidebarSurfaceWidth);

        sidebar.IsMultiPane = true;
        Assert.True(sidebar.IsCompactLayout);
        Assert.Equal(220, sidebar.SidebarWidth);
        Assert.Equal(208, sidebar.SidebarSurfaceWidth);

        sidebar.IsMultiPane = false;
        sidebar.SidebarWidth = 340;
        Assert.Equal(340, sidebar.SidebarWidth);
        Assert.Equal(328, sidebar.SidebarSurfaceWidth);

        // Temporarily narrow workspace clamps active width without discarding preferred 340px.
        sidebar.WorkspaceWidth = 460;
        Assert.True(sidebar.IsCompactLayout);
        Assert.Equal(180, sidebar.SidebarWidth);
        Assert.Equal(168, sidebar.SidebarSurfaceWidth);

        sidebar.WorkspaceWidth = 1240;
        Assert.False(sidebar.IsCompactLayout);
        Assert.Equal(340, sidebar.SidebarWidth);
        Assert.Equal(328, sidebar.SidebarSurfaceWidth);

        sidebar.UpdateState(isRailMode: true);
        Assert.Equal(48, sidebar.SidebarSurfaceWidth);
    }

    [Fact]
    public void SidebarInstance_LoadsLegacySidebarWidthOnConstruction()
    {
        var settings = new InMemorySettingsService();
        settings.Set(FinderSidebarView.LegacySidebarWidthSettingKey, "272");
        var sidebar = new FinderSidebarView(
            fileList: null!,
            services: new SimpleServiceProvider(settings),
            activePage: "Files",
            onNavigatePath: _ => { },
            onOpenPage: _ => { },
            onOpenPluginSurface: (_, _) => { });

        sidebar.WorkspaceWidth = 1240;
        Assert.Equal(272, sidebar.SidebarWidth);
        Assert.Equal(260, sidebar.SidebarSurfaceWidth);
    }

    private sealed class SimpleServiceProvider(ISettingsService? settings) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(ISettingsService) ? settings : null;
    }

    private sealed class InMemorySettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public event Action<string>? SettingChanged;

        public int DeferredWriteCount { get; private set; }
        public string? LastDeferredKey { get; private set; }
        public string? LastDeferredValue { get; private set; }

        public string? Get(string key)
            => _values.TryGetValue(key, out var value) ? value : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw))
                return defaultValue;
            if (typeof(T) == typeof(string))
                return (T)(object)raw;
            if (typeof(T) == typeof(int) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
                return (T)(object)intVal;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var boolVal))
                return (T)(object)boolVal;
            return defaultValue;
        }

        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }

        public void SetDeferred(string key, string value)
        {
            DeferredWriteCount++;
            LastDeferredKey = key;
            LastDeferredValue = value;
            Set(key, value);
        }

        public void Set<T>(string key, T value)
        {
            var raw = value switch
            {
                null => string.Empty,
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? string.Empty
            };
            Set(key, raw);
        }

        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }
}
