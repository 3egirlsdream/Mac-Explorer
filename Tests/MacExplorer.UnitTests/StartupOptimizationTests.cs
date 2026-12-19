using MacExplorer.Models;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.UnitTests;

public sealed class StartupOptimizationTests : IDisposable
{
    private readonly string _tempDir;

    public StartupOptimizationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "mexplorer_startup_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void StartupSnapshotService_RoundTripsAndPreservesFields()
    {
        var path = Path.Combine(_tempDir, "startup_snapshot_v1.json");
        using (var writer = new StartupSnapshotService(path))
        {
            Assert.Null(writer.GetSnapshot());
            writer.Update(s => s with
            {
                LocalVolumes = [new VolumeInfo { Path = @"D:\", DisplayName = "Data (D:)" }],
                Disks = [new DiskInfo { Identity = "id1", Path = @"C:\", Name = "OS (C:)", Format = "NTFS", TotalBytes = 1000, FreeBytes = 400 }],
                PinnedFolders = [new SnapshotPinnedFolder(1, 0, @"C:\Work", "Work", 0, true)],
                PinnedGroups = [new SnapshotPinnedGroup(2, "Projects", 0)],
                SidebarTags = [new FileTag("Important", "#FF0000", FileTagKind.Custom, IsPinned: true)],
                FrequentFolders = [new SnapshotFolderRow(
                    new SnapshotEntry(@"C:\Repo", "Repo", "", true, 0, DateTime.UtcNow, DateTime.UtcNow),
                    DateTime.UtcNow,
                    "main")],
                CollectionEntries = [new SnapshotEntry(@"C:\Doc.pdf", "Doc.pdf", ".pdf", false, 4096, DateTime.UtcNow, DateTime.UtcNow)]
            });
            writer.FlushNow();
        }

        Assert.True(File.Exists(path));
        using var reader = new StartupSnapshotService(path);
        var loaded = reader.GetSnapshot();
        Assert.NotNull(loaded);
        Assert.Equal(StartupSnapshot.CurrentVersion, loaded.Version);
        Assert.Single(loaded.LocalVolumes);
        Assert.Equal(@"D:\", loaded.LocalVolumes[0].Path);
        Assert.Single(loaded.Disks);
        Assert.Equal("NTFS", loaded.Disks[0].Format);
        Assert.Single(loaded.PinnedFolders);
        Assert.Equal("Work", loaded.PinnedFolders[0].DisplayName);
        Assert.Single(loaded.PinnedGroups);
        Assert.Single(loaded.SidebarTags);
        Assert.Equal("main", loaded.FrequentFolders[0].GitBranch);
        Assert.Equal(4096, loaded.CollectionEntries[0].Size);
    }

    [Fact]
    public void StartupSnapshotService_ReturnsNullForCorruptOrOutdatedFile()
    {
        var corruptPath = Path.Combine(_tempDir, "corrupt.json");
        File.WriteAllText(corruptPath, "{not valid json");
        using (var corrupt = new StartupSnapshotService(corruptPath))
            Assert.Null(corrupt.GetSnapshot());

        var outdatedPath = Path.Combine(_tempDir, "outdated.json");
        File.WriteAllText(outdatedPath, "{\"Version\":999}");
        using (var outdated = new StartupSnapshotService(outdatedPath))
            Assert.Null(outdated.GetSnapshot());
    }

    [Fact]
    public void SnapshotEntry_RoundTripsFileSystemEntry()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var original = new FileSystemEntry
        {
            FullPath = @"C:\Temp\report.pdf",
            Name = "report.pdf",
            Extension = ".pdf",
            IsDirectory = false,
            Size = 12345,
            LastModified = now.ToLocalTime(),
            Created = now.AddDays(-1).ToLocalTime(),
            IsReadable = true
        };

        var roundTripped = SnapshotEntry.FromEntry(original).ToEntry();
        Assert.Equal(original.FullPath, roundTripped.FullPath);
        Assert.Equal(original.Name, roundTripped.Name);
        Assert.Equal(original.Extension, roundTripped.Extension);
        Assert.Equal(original.IsDirectory, roundTripped.IsDirectory);
        Assert.Equal(original.Size, roundTripped.Size);
        Assert.Equal(original.IsReadable, roundTripped.IsReadable);
    }

#if WINDOWS
    [Fact]
    public void WindowsVolumeSnapshotCache_ReusesSnapshotUntilInvalidated()
    {
        Platforms.Windows.Native.WindowsVolumeSnapshotCache.Invalidate();
        var first = Platforms.Windows.Native.WindowsVolumeSnapshotCache.GetOrScanLocal();
        var second = Platforms.Windows.Native.WindowsVolumeSnapshotCache.GetOrScanLocal();
        Assert.Same(first, second);
        Assert.NotEmpty(first.LocalDisks);

        Platforms.Windows.Native.WindowsVolumeSnapshotCache.Invalidate();
        Assert.Null(Platforms.Windows.Native.WindowsVolumeSnapshotCache.TryGetCachedLocal());
    }
#endif

    [Fact]
    public void SidebarAppearance_ControlsLiveBlurRadiusAndKeepsBackwardCompat()
    {
        var surface = new MacExplorer.Controls.BackdropGlassSurface();
        MacExplorer.Controls.SidebarAppearance.Apply(surface, dark: false, useLiveBackdropBlur: false);
        Assert.Equal(0, surface.BlurRadius);

        MacExplorer.Controls.SidebarAppearance.Apply(surface, dark: true, useLiveBackdropBlur: false);
        Assert.Equal(0, surface.BlurRadius);

        MacExplorer.Controls.SidebarAppearance.Apply(surface, dark: false, useLiveBackdropBlur: true);
        Assert.Equal(18, surface.BlurRadius);

        MacExplorer.Controls.SidebarAppearance.Apply(surface, dark: true);
        Assert.Equal(24, surface.BlurRadius);
    }

    [Fact]
    public void SidebarAppearance_MatchesPopupGlassDefaults()
    {
        var surface = new MacExplorer.Controls.BackdropGlassSurface();
        var expectedShadow = Avalonia.Media.BoxShadows.Parse("0 2 9 0 #24000000");

        MacExplorer.Controls.SidebarAppearance.Apply(surface, dark: false, useLiveBackdropBlur: true);
        Assert.Equal(Avalonia.Media.Color.Parse("#66FFFFFF"), surface.SurfaceColor);
        Assert.Equal(18, surface.BlurRadius);
        Assert.Equal(new Avalonia.Thickness(0.5), surface.BorderThickness);
        Assert.Equal(Avalonia.Media.Color.Parse("#80FFFFFF"), Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(surface.BorderBrush).Color);
        Assert.Equal(expectedShadow, surface.BoxShadow);

        MacExplorer.Controls.SidebarAppearance.Apply(surface, dark: true, useLiveBackdropBlur: true);
        Assert.Equal(Avalonia.Media.Color.Parse("#CC30302F"), surface.SurfaceColor);
        Assert.Equal(24, surface.BlurRadius);
        Assert.Equal(new Avalonia.Thickness(0.5), surface.BorderThickness);
        Assert.Equal(Avalonia.Media.Color.Parse("#1AFFFFFF"), Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(surface.BorderBrush).Color);
        Assert.Equal(expectedShadow, surface.BoxShadow);
    }

    [Fact]
    public void SidebarAppearance_RenderBackdropBitmap_IsPreBlurredAndOpaque()
    {
        using var light = MacExplorer.Controls.SidebarAppearance.RenderBackdropBitmap(dark: false);
        using var dark = MacExplorer.Controls.SidebarAppearance.RenderBackdropBitmap(dark: true);
        Assert.Equal(MacExplorer.Controls.SidebarAppearance.BackdropTextureWidth, light.Width);
        Assert.Equal(MacExplorer.Controls.SidebarAppearance.BackdropTextureHeight, light.Height);
        Assert.Equal(255, light.GetPixel(0, 0).Alpha);
        Assert.Equal(255, light.GetPixel(light.Width - 1, light.Height - 1).Alpha);
        Assert.Equal(255, dark.GetPixel(0, 0).Alpha);
        Assert.Equal(255, dark.GetPixel(dark.Width - 1, dark.Height - 1).Alpha);
    }

    [Fact]
    public void KeepRunningBackground_ShutdownModeAndStayAliveRules()
    {
        Assert.Equal(Avalonia.Controls.ShutdownMode.OnLastWindowClose, App.ResolveWindowsShutdownMode(keepRunningBackground: false));
        Assert.Equal(Avalonia.Controls.ShutdownMode.OnExplicitShutdown, App.ResolveWindowsShutdownMode(keepRunningBackground: true));

        Assert.False(App.ShouldStayAliveOnMainWindowClose(keepRunningBackground: false, isExplicitExitRequested: false, isShuttingDown: false, hasRemainingMainWindows: false));
        Assert.True(App.ShouldStayAliveOnMainWindowClose(keepRunningBackground: true, isExplicitExitRequested: false, isShuttingDown: false, hasRemainingMainWindows: false));
        Assert.False(App.ShouldStayAliveOnMainWindowClose(keepRunningBackground: true, isExplicitExitRequested: true, isShuttingDown: false, hasRemainingMainWindows: false));
        Assert.False(App.ShouldStayAliveOnMainWindowClose(keepRunningBackground: true, isExplicitExitRequested: false, isShuttingDown: true, hasRemainingMainWindows: false));
        Assert.False(App.ShouldStayAliveOnMainWindowClose(keepRunningBackground: true, isExplicitExitRequested: false, isShuttingDown: false, hasRemainingMainWindows: true));
    }

    [Fact]
    public void HomeDashboard_CreateMetaHoverSlot_MaterializesButtonsOnceOnHover()
    {
        var row = new Avalonia.Controls.Border();
        var calls = 0;
        var slot = MacExplorer.Views.HomeDashboard.CreateMetaHoverSlot(row, "刚刚", () =>
        {
            calls++;
            return [new Avalonia.Controls.Button()];
        });

        Assert.Equal(0, calls);
        Assert.Single(slot.Children);
        Assert.IsType<Avalonia.Controls.TextBlock>(slot.Children[0]);

        var pointerEvent = new Avalonia.Input.PointerEventArgs(
            Avalonia.Input.InputElement.PointerEnteredEvent,
            row,
            new Avalonia.Input.Pointer(1, Avalonia.Input.PointerType.Mouse, isPrimary: true),
            row,
            default,
            0,
            new Avalonia.Input.PointerPointProperties(),
            Avalonia.Input.KeyModifiers.None);
        row.RaiseEvent(pointerEvent);

        Assert.Equal(1, calls);
        Assert.Equal(2, slot.Children.Count);
        Assert.IsType<Avalonia.Controls.StackPanel>(slot.Children[1]);

        row.RaiseEvent(pointerEvent);
        Assert.Equal(1, calls);
        Assert.Equal(2, slot.Children.Count);
    }

    [Fact]
    public void Localization_Round3TrayAndBackgroundKeysExistInAllFourLanguages()
    {
        string[] keys =
        [
            "settings.keep_running_background",
            "settings.keep_running_background.description",
            "tray.open",
            "tray.new_window",
            "tray.quit"
        ];
        string[] files = ["zh-CN.json", "zh-Hant.json", "en.json", "fr.json"];
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));

        foreach (var file in files)
        {
            var path = Path.Combine(root, "Languages", file);
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var strings = doc.RootElement.GetProperty("strings");
            foreach (var key in keys)
            {
                Assert.True(strings.TryGetProperty(key, out var val), $"Missing {key} in {file}");
                Assert.False(string.IsNullOrWhiteSpace(val.GetString()), $"Empty {key} in {file}");
            }
        }
    }

    [Fact]
    public void MutableOverlayNameScope_AllowsRegistrationAfterCompletedBaseScope()
    {
        var owner = new Avalonia.Controls.Border();
        var existing = new Avalonia.Controls.TextBlock { Name = "Existing" };
        owner.Child = existing;
        var lazy = new Avalonia.Controls.Button();
        var baseScope = new Avalonia.Controls.NameScope();
        baseScope.Register("Existing", existing);
        baseScope.Complete();
        Avalonia.Controls.NameScope.SetNameScope(owner, baseScope);

        MacExplorer.Controls.MutableOverlayNameScope.Register(owner, "LazyButton", lazy);

        var scope = Avalonia.Controls.NameScope.GetNameScope(owner);
        Assert.NotNull(scope);
        Assert.Same(existing, scope.Find("Existing"));
        Assert.Same(lazy, scope.Find("LazyButton"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
