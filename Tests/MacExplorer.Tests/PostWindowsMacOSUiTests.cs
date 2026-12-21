using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
public sealed class PostWindowsMacOSUiTests : FileListViewModelTestBase
{
    [AvaloniaFact]
    public void LazyPopupNameScope_PreservesAppWindowTitleBarControls()
    {
        var tabList = new ListBox { Name = "TabList" };
        var titleBarHost = new StackPanel { Children = { tabList } };
        var scope = new NameScope();
        scope.Register("TabList", tabList);
        scope.Complete();

        var window = new AppWindow { TitleBarContent = titleBarHost };
        NameScope.SetNameScope(window, scope);

        var overlay = new Border { Name = "LazyOverlay" };
        MutableOverlayNameScope.Register(window, "LazyOverlay", overlay);

        Assert.Same(tabList, window.FindControl<ListBox>("TabList"));
        Assert.Same(overlay, window.FindControl<Border>("LazyOverlay"));
    }

    [AvaloniaFact]
    public async Task SidebarLocationsOrder_PlacesNetworkAccordingToConfiguredOrder()
    {
        var tempRoot = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"me_net_order_{Guid.NewGuid():N}")).FullName;
        try
        {
            using var theme = new FastListTestTheme();
            var factory = new DatabaseConnectionFactory(Path.Combine(tempRoot, "settings.db"));
            using (var conn = factory.GetConnection())
                SqliteSchema.Initialize(conn);
            using var settings = new SettingsService(factory);
            var files = new FakeFileService(tempRoot);
            using var vm = CreateViewModel(files, settingsService: settings);

            var sidebar = new FinderSidebarView { DataContext = vm };
            sidebar.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml")));
            sidebar.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
            var window = new Window { Width = 260, Height = 700, Content = sidebar, RequestedThemeVariant = ThemeVariant.Light };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                var host = sidebar.FindControl<StackPanel>("LocationsItemsHost")!;
                var network = sidebar.FindControl<Border>("NetworkItem")!;
                var applications = sidebar.FindControl<Border>("ApplicationsItem")!;
                var trash = sidebar.FindControl<Border>("TrashItem")!;

                // Default order: ["disks", "network", "applications", "trash"]
                Assert.True(host.Children.IndexOf(network) < host.Children.IndexOf(applications));
                Assert.True(host.Children.IndexOf(applications) < host.Children.IndexOf(trash));

                // Move network after trash via settings.
                settings.Set(FileListViewModel.SidebarLocationsItemOrderSettingKey, "disks,applications,trash,network");
                vm.LoadSidebarVisibility();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.True(host.Children.IndexOf(trash) < host.Children.IndexOf(network));
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task MacFileService_BulkEnumerationHandles260PackagesCancelAndOldTimestamp()
    {
        Assert.SkipWhen(!OperatingSystem.IsMacOS(), "Requires macOS");
        var tempRoot = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"me_bulk_{Guid.NewGuid():N}")).FullName;
        try
        {
            for (var i = 0; i < 260; i++)
                Directory.CreateDirectory(Path.Combine(tempRoot, $"Pkg{i:D3}.app"));

            var oldFile = Path.Combine(tempRoot, "old.txt");
            File.WriteAllText(oldFile, "old");
            File.SetLastWriteTimeUtc(oldFile, new DateTime(1905, 1, 2, 3, 4, 5, DateTimeKind.Utc));

            var service = new MacFileService(paths =>
                paths.Select(_ => new Platforms.MacOS.MacSandboxNative.PackageInfo(false, null, 0)).ToArray());

            var all = await service.GetDirectoryContentsAsync(tempRoot);
            var oldEntry = Assert.Single(all, e => e.Name == "old.txt");
            Assert.Equal(DateTimeKind.Local, oldEntry.LastModified.Kind);
            Assert.Equal(261, all.Count);

            // Cancel inside package probe when 256th package triggers Flush() inside OnBulkDirEntry.
            using var cts = new CancellationTokenSource();
            var cancellingService = new MacFileService(paths =>
            {
                cts.Cancel();
                return paths.Select(_ => new Platforms.MacOS.MacSandboxNative.PackageInfo(false, null, 0)).ToArray();
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancellingService.GetDirectoryContentsAsync(tempRoot, cts.Token));
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [AvaloniaFact]
    public void CaptureVisualSnapshot_RendersNonEmptyPixelsAtRetinaScale()
    {
        const double scale = 2.0;
        var root = new Border
        {
            Width = 100,
            Height = 60,
            Background = Brushes.White,
            Child = new Border
            {
                Width = 40,
                Height = 20,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Background = Brushes.Red
            }
        };
        var window = new Window { Width = 120, Height = 80, Content = root };
        window.Show();
        try
        {
            root.Measure(new Size(100, 60));
            root.Arrange(new Rect(0, 0, 100, 60));
            using var bmp = ViewMotion.CaptureVisualSnapshot(root, root.Bounds.Size, scale);
            Assert.Equal(new PixelSize(200, 120), bmp.PixelSize);
            Assert.Equal(new Vector(96 * scale, 96 * scale), bmp.Dpi);
            Assert.Equal(new Size(100, 60), bmp.Size);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void CompactNameIndex_EnforcesPathBoundaryAndRoundTripsValidSnapshot()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"me_cni_{Guid.NewGuid():N}")).FullName;
        try
        {
            var workDir = Directory.CreateDirectory(Path.Combine(root, "Work")).FullName;
            Directory.CreateDirectory(Path.Combine(workDir, "2"));
            File.WriteAllText(Path.Combine(workDir, "2", "hit.txt"), "x");
            var siblingDir = Directory.CreateDirectory(Path.Combine(root, "Work2")).FullName;
            File.WriteAllText(Path.Combine(siblingDir, "hit.txt"), "y");

            var snap = MacExplorer.Services.Search.CompactNameIndex.Build(workDir, new IndexConfiguration(), null, CancellationToken.None);
            var idx = new MacExplorer.Services.Search.CompactNameIndex();
            idx.SetSnapshot(snap);

            var wrongPrefixHits = idx.Search(siblingDir, MacExplorer.Services.Search.SearchQuery.Parse("hit"),
                new MacExplorer.Services.Search.SearchOptions(true, true, true, false), 10, CancellationToken.None);
            Assert.Empty(wrongPrefixHits);

            var snapPath = Path.Combine(root, "valid.mxi");
            MacExplorer.Services.Search.CompactNameIndex.SaveSnapshot(snapPath, snap);
            Assert.NotNull(MacExplorer.Services.Search.CompactNameIndex.TryLoadSnapshot(snapPath));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task FileOperationHistoryService_RecordTrashBatch_CapturesSnapshotAndBlocksTamperedUndo()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"me_hist_{Guid.NewGuid():N}")).FullName;
        try
        {
            var origPath = Path.Combine(root, "orig.txt");
            var trashPath = Path.Combine(root, "trashed.txt");
            File.WriteAllText(trashPath, "original content");

            var history = new FileOperationHistoryService(new FakeFileService(root));
            await history.RecordTrashBatchAsync([(origPath, trashPath)]);
            var record = Assert.Single(history.Records);
            Assert.NotNull(record.Snapshot);

            File.Delete(trashPath);
            File.WriteAllText(trashPath, "tampered content with different length");
            var undo = await history.UndoAsync(record.Id);
            Assert.False(undo.Success);
            Assert.False(File.Exists(origPath));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task FileOperationHistoryService_MissingTrashSnapshotDisablesUndo()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"me_hist_missing_{Guid.NewGuid():N}")).FullName;
        try
        {
            var origPath = Path.Combine(root, "orig.txt");
            var missingTrashPath = Path.Combine(root, "missing-trash.txt");
            var history = new FileOperationHistoryService(new FakeFileService(root));

            await history.RecordTrashBatchAsync([(origPath, missingTrashPath)]);
            var batch = Assert.Single(history.Records);
            Assert.NotNull(batch.UnavailableReason);
            Assert.Null(batch.Snapshot);
            Assert.False(batch.CanUndo);
            Assert.False(await history.UndoLastAsync());

            var singleHistory = new FileOperationHistoryService(new FakeFileService(root));
            await singleHistory.RecordTrashAsync(origPath, missingTrashPath);
            var single = Assert.Single(singleHistory.Records);
            Assert.NotNull(single.UnavailableReason);
            Assert.Null(single.Snapshot);
            Assert.False(single.CanUndo);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
