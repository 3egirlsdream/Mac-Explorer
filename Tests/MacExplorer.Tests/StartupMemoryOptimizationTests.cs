using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LiquidGlassAvaloniaUI;
using MacExplorer.Controls;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "StartupMemory")]
public sealed class StartupMemoryOptimizationTests : FileListViewModelTestBase, IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(RuntimePaths.TestRoot ?? Path.GetTempPath(), "fk-startup-mem-" + Guid.NewGuid().ToString("N"))).FullName;

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private DatabaseConnectionFactory CreateDatabase()
    {
        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "db", Guid.NewGuid().ToString("N") + ".db"));
        using var conn = factory.GetConnection();
        SqliteSchema.Initialize(conn);
        return factory;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        catch { }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void EmptyLiquidGlassSurfaceSkipsBackdropCaptureAndFilterSurface()
    {
        var surface = new LiquidGlassInteractiveSurface
        {
            Width = 80,
            Height = 28,
            BackdropOpacity = 0,
            TintColor = Colors.Transparent,
            SurfaceColor = Colors.Transparent,
            HighlightOpacity = 0,
            ShadowEnabled = false,
            InnerShadowEnabled = false
        };
        var window = new Window
        {
            Width = 200,
            Height = 120,
            Content = new Grid
            {
                Background = Brushes.White,
                Children = { surface }
            }
        };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var before = LiquidGlassDiagnostics.Snapshot;

            using var rtb = new RenderTargetBitmap(new PixelSize(200, 120), new Vector(96, 96));
            rtb.Render(window);
            Dispatcher.UIThread.RunJobs();

            var after = LiquidGlassDiagnostics.Snapshot;
            var lgAsm = typeof(LiquidGlassSurface).Assembly;
            var tryGetSnapshot = lgAsm
                .GetType("LiquidGlassAvaloniaUI.LiquidGlassBackdropProvider")!
                .GetMethod("TryGetSnapshot", BindingFlags.Public | BindingFlags.Static)!;

            Assert.Null(tryGetSnapshot.Invoke(null, [surface]));
            Assert.Equal(before.FilterCpuSurfaces, after.FilterCpuSurfaces);
            Assert.Equal(before.FilterGpuSurfaces, after.FilterGpuSurfaces);

            // Enabling opacity activates normal snapshot capture and rendering.
            surface.BackdropOpacity = 0.85;
            rtb.Render(window);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(tryGetSnapshot.Invoke(null, [surface]));
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void LiquidGlassDrawOperationShortCircuitsZeroOpacityWithoutAllocatingSurface()
    {
        var lgAsm = typeof(LiquidGlassSurface).Assembly;
        var snapshotType = lgAsm.GetType("LiquidGlassAvaloniaUI.LiquidGlassBackdropSnapshot")!;
        var drawParamsType = lgAsm.GetType("LiquidGlassAvaloniaUI.LiquidGlassDrawParameters")!;
        var drawOpType = lgAsm.GetType("LiquidGlassAvaloniaUI.LiquidGlassDrawOperation")!;

        var info = new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var srcSurface = SKSurface.Create(info);
        srcSurface.Canvas.Clear(SKColors.CornflowerBlue);
        using var srcImage = srcSurface.Snapshot();
        var snapshot = Activator.CreateInstance(
            snapshotType,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null,
            [srcImage, default(PixelPoint), new PixelSize(64, 64), 1.0],
            null)!;

        try
        {
            var method = drawOpType.GetMethod("GetOrCreateFilteredBackdrop", BindingFlags.NonPublic | BindingFlags.Static)!;

            var before = LiquidGlassDiagnostics.Snapshot;
            var parameters = Activator.CreateInstance(drawParamsType)!;
            drawParamsType.GetProperty("BackdropOpacity")!.SetValue(parameters, 0.0);
            drawParamsType.GetProperty("BlurRadius")!.SetValue(parameters, 12.0);
            drawParamsType.GetProperty("CornerRadius")!.SetValue(parameters, new CornerRadius(8));

            var result = method.Invoke(
                null,
                [snapshot, parameters, null, SKMatrix.Identity, new SKSize(64, 64)])!;

            var after = LiquidGlassDiagnostics.Snapshot;
            var resultImage = (SKImage)result.GetType().GetProperty("Image")!.GetValue(result)!;
            Assert.NotNull(resultImage);
            Assert.Equal(1, resultImage.Width);
            Assert.Equal(1, resultImage.Height);
            Assert.Equal(before.FilterCpuSurfaces, after.FilterCpuSurfaces);
            Assert.Equal(before.FilterGpuSurfaces, after.FilterGpuSurfaces);
            Assert.Null(snapshotType.GetField("_filtered", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(snapshot));

            var maxConst = (int)snapshotType
                .GetField("MaxFilteredEntries", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetRawConstantValue()!;
            Assert.Equal(8, maxConst);
        }
        finally
        {
            (snapshot as IDisposable)?.Dispose();
        }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void SidebarBackdropUsesSmallTextureAndRecoversCleanlyAfterReleaseBitmap()
    {
        using var rawLight = SidebarAppearance.RenderBackdropBitmap(dark: false);
        using var rawDark = SidebarAppearance.RenderBackdropBitmap(dark: true);
        Assert.Equal(SidebarAppearance.BackdropTextureWidth, rawLight.Width);
        Assert.Equal(SidebarAppearance.BackdropTextureHeight, rawLight.Height);
        Assert.Equal(130, rawLight.Width);
        Assert.Equal(110, rawLight.Height);
        Assert.Equal(rawLight.Info.Size, rawDark.Info.Size);
        Assert.True(rawLight.ByteCount <= 64 * 1024);

        using var light = SidebarAppearance.CreateBackdropBitmap(dark: false);
        Assert.NotNull(light);
        // Under real Skia PixelSize is 130x110; Avalonia headless drawing stub maps IntPtr constructors to 1x1.
        Assert.True(light.PixelSize.Width == 130 || light.PixelSize.Width == 1);

        var backdrop = new SidebarBackdrop { Width = 220, Height = 300 };
        var window = new Window { Width = 260, Height = 340, Content = backdrop };
        var bitmapField = typeof(SidebarBackdrop).GetField("_bitmap", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try
        {
            window.Show();
            using var rtb = new RenderTargetBitmap(new PixelSize(260, 340), new Vector(96, 96));
            rtb.Render(window);
            Assert.NotNull(bitmapField.GetValue(backdrop));

            backdrop.IsVisible = false;
            backdrop.ReleaseBitmap();
            Assert.Null(bitmapField.GetValue(backdrop));

            backdrop.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            rtb.Render(window);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(bitmapField.GetValue(backdrop));
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task SqliteConnectionsUseCompactPageCacheAndDeferLowFrequencyHandles()
    {
        var factory = CreateDatabase();
        using (var conn = factory.GetConnection())
        {
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA cache_size;";
            Assert.Equal(-512L, Convert.ToInt64(pragma.ExecuteScalar()));
        }

        // Low-frequency services should not open persistent SQLite connections on construction.
        using (var frequent = new FrequentFolderService(factory, _root))
        using (var rating = new RatingService(factory))
        using (var ai = new AiTagService(factory))
        using (var openWith = new OpenWithAppService(factory))
        {
            Assert.Null(typeof(FrequentFolderService).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(frequent));
            Assert.Null(typeof(RatingService).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rating));
            Assert.Null(typeof(AiTagService).GetField("_connectionInstance", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(ai));
            Assert.Null(typeof(OpenWithAppService).GetField("_connectionInstance", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(openWith));

            // Calling GetAllAsync / RecordVisitAsync lazily opens and serves normally.
            var apps = await openWith.GetAllAsync();
            Assert.NotNull(apps);
            Assert.NotNull(typeof(OpenWithAppService).GetField("_connectionInstance", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(openWith));

            var ratingBefore = rating.GetRatingCached("/nonexistent");
            Assert.Equal(0, ratingBefore);
            Assert.Null(typeof(RatingService).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rating));

            await rating.SetRatingAsync("/tmp/rating-test.txt", 4);
            Assert.NotNull(typeof(RatingService).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rating));
        }

        var indexDbPath = Path.Combine(_root, "index.db");
        using var index = new SqliteFileIndex(indexDbPath, factory);
        var writeConnField = typeof(SqliteFileIndex).GetField("_writeConnection", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Null(writeConnField.GetValue(index));
        await index.AddEntryAsync(new FileSystemEntry { FullPath = Path.Combine(_root, "f.txt"), Name = "f.txt" });
        Assert.NotNull(writeConnField.GetValue(index));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void HomeFileImage24PtIconDoesNotOversampleTo64PxAt1X()
    {
        var entry = new FileSystemEntry { Name = "doc.txt", FullPath = "/tmp/doc.txt", Extension = ".txt" };
        var image = new HomeFileImage(entry, 24, (_, _, _) => Task.FromResult<ThumbnailResult?>(null));
        var pixelSizeMethod = typeof(HomeFileImage).GetMethod("PixelSize", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pixels = (int)pixelSizeMethod.Invoke(image, null)!;
        Assert.Equal(32, pixels);
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void LazyContextMenuDefersCreationUntilContextRequested()
    {
        var button = new Button { Width = 100, Height = 30 };
        var window = InputAppearanceTests.CreateWindow(button, false, 240);
        var builds = 0;

        try
        {
            HomeItemActions.AttachLazyContextMenu(button, () =>
            {
                builds++;
                var menu = new ContextMenu();
                menu.Items.Add(new MenuItem { Header = "Open" });
                return menu;
            });

            Assert.Null(button.ContextMenu);
            Assert.Equal(0, builds);

            Dispatcher.UIThread.RunJobs();
            Assert.Null(button.ContextMenu);
            Assert.Equal(0, builds);

            var args = new ContextRequestedEventArgs();
            button.RaiseEvent(args);
            Assert.Equal(1, builds);
            Assert.NotNull(button.ContextMenu);
        }
        finally
        {
            button.ContextMenu?.Close();
            window.Close();
        }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task FileTagServiceCachedCollectionsSkipMdfindAndOnlyVerifyRequestedSubset()
    {
        var factory = CreateDatabase();
        var fileA = Path.Combine(_root, "alpha.txt");
        var fileB = Path.Combine(_root, "beta.txt");
        await File.WriteAllTextAsync(fileA, "a", Ct);
        await File.WriteAllTextAsync(fileB, "b", Ct);

        var dirAccess = new DirectoryAccess(Path.Combine(_root, "access.json"), true, internalRoots: [_root]);
        using var accessScope = DirectoryAccess.UseForTests(dirAccess);

        var store = new CountingTagStore();
        store.Files[fileA] = [new NativeFileTag("重要", 6)];
        store.Files[fileB] = [new NativeFileTag("重要", 6)];
        var finder = new CountingFinderQuery(store);

        using var service = new FileTagService(factory, finder, store: store);
        var red = (await service.GetSidebarTagsAsync(Ct)).First();
        await service.SetTagAsync([fileA, fileB], red, true, Ct);
        await service.RetryPendingAsync(Ct);

        store.ReadCount = 0;
        finder.QueryCount = 0;
        var changedEvents = 0;
        service.TagsChanged += (_, _) => changedEvents++;

        // DB-first homepage snapshot triggers zero mdfind calls and zero xattr reads.
        var snapshot = await service.GetCachedCollectionsSnapshotAsync(Ct);
        Assert.Equal(0, finder.QueryCount);
        Assert.Equal(0, store.ReadCount);
        Assert.Contains(snapshot.Memberships, m => m.FilePath == fileA);
        Assert.Contains(snapshot.Memberships, m => m.FilePath == fileB);

        // Lightweight visible check touches only the visible slice without firing redundant TagsChanged.
        var visibleChanged = await service.VerifyCachedPathsAsync([fileA], Ct);
        Assert.False(visibleChanged);
        Assert.Equal(1, store.ReadCount);
        Assert.Equal(0, changedEvents);

        // Background Finder reconciliation skips TagsChanged when membership matches DB,
        // and notifies once when Finder discovers an external change.
        store.ReadCount = 0;
        finder.QueryCount = 0;
        var reconciledUnchanged = await service.ReconcileFinderTagsAsync(Ct);
        Assert.False(reconciledUnchanged);
        Assert.True(finder.QueryCount > 0);
        Assert.Equal(0, changedEvents);

        store.Files[fileB] = [new NativeFileTag("工作", 4)];
        var reconciledChanged = await service.ReconcileFinderTagsAsync(Ct);
        Assert.True(reconciledChanged);
        Assert.Equal(1, changedEvents);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task LazyOmniboxProviderDefersFactoryUntilFirstQuery()
    {
        var creations = 0;
        var inner = new StubOmniboxProvider("Search", 10);
        var lazy = new OmniboxService.LazyOmniboxProvider("Search", 10, () =>
        {
            creations++;
            return inner;
        });

        Assert.Equal("Search", lazy.Name);
        Assert.Equal(10, lazy.Priority);
        Assert.False(lazy.IsMaterialized);
        Assert.Equal(0, creations);

        OmniboxService.ClearProviders();
        try
        {
            OmniboxService.RegisterProvider(lazy);
            Assert.False(lazy.IsMaterialized);

            var files = new FakeFileService(_root);
            using var vm = CreateViewModel(files);
            var results = await OmniboxService.GetSuggestionsAsync(vm, "doc", Ct);
            Assert.True(lazy.IsMaterialized);
            Assert.Equal(1, creations);
            Assert.Single(results);
        }
        finally
        {
            OmniboxService.ClearProviders();
        }
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MacExplorer.csproj")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate MacExplorer.csproj from test base directory.");
    }

    private static bool ContainsStyleClass(IStyle style, string className)
    {
        switch (style)
        {
            case Style s:
                return s.Selector?.ToString().Contains(className, StringComparison.Ordinal) == true;
            case StyleInclude include:
                return include.Source?.OriginalString.Contains(className, StringComparison.OrdinalIgnoreCase) == true
                    || ContainsStyleClass(include.Loaded, className);
            case IEnumerable<IStyle> group:
                return group.Any(child => ContainsStyleClass(child, className));
            default:
                return false;
        }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void SplitFeatureStylesAreScopedAndToastStylesAttachLazilyWithoutDuplication()
    {
        var repoRoot = FindRepoRoot();
        var appXamlText = File.ReadAllText(Path.Combine(repoRoot, "App.axaml"));
        var stylesXamlText = File.ReadAllText(Path.Combine(repoRoot, "Assets", "Styles.axaml"));
        var componentXamlText = File.ReadAllText(Path.Combine(repoRoot, "Assets", "ComponentStyles.axaml"));
        var componentStyles = (Styles)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml"));

        Assert.DoesNotContain("VerticalTabBarStyles.axaml", appXamlText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HomeStyles.axaml", appXamlText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SidebarStyles.axaml", stylesXamlText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GalleryStyles.axaml", componentXamlText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CopilotStyles.axaml", componentXamlText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ToastStyles.axaml", componentXamlText, StringComparison.OrdinalIgnoreCase);

        Assert.False(ContainsStyleClass(componentStyles, "gallery-stage"));
        Assert.False(ContainsStyleClass(componentStyles, "copilot-tool-card"));
        Assert.False(componentStyles.TryGetResource("ToastSurfaceColor", null, out _));

        var window = InputAppearanceTests.CreateWindow(new Border(), false, 480);
        try
        {
            Assert.False(window.TryGetResource("ToastSurfaceColor", ThemeVariant.Light, out _));
            var manager = AppToast.For(window);
            var second = AppToast.For(window);
            Assert.Same(manager, second);
            Assert.Empty(window.Styles.OfType<MacExplorer.Assets.ToastStyles>());
            Assert.Single(manager.Styles.OfType<MacExplorer.Assets.ToastStyles>());
            Assert.True(manager.TryGetResource("ToastSurfaceColor", ThemeVariant.Light, out _));
        }
        finally
        {
            window.Close();
        }

        Assert.True(ContainsStyleClass(new VerticalTabBar().Styles, "vertical-tab-surface"));
        Assert.True(ContainsStyleClass(new CopilotPanelView().Styles, "copilot-tool-card"));
        Assert.True(ContainsStyleClass(new FileGalleryView().Styles, "gallery-stage"));
        Assert.True(ContainsStyleClass(new PreviewActionBar().Styles, "gallery-floating-bar"));
        var previousServices = App.Services;
        using (var sp = new Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider())
        {
            App.Services = sp;
            try { Assert.True(ContainsStyleClass(new SuperPreviewView().Styles, "gallery-stage")); }
            finally { App.Services = previousServices; }
        }
        Assert.True(ContainsStyleClass(new HomeView().Styles, "home-card-surface"));
        Assert.True(ContainsStyleClass(new HomeFolderTransition(new Border(), new Border()).Styles, "home-glass"));
        Assert.True(ContainsStyleClass(new FinderSidebarView().Styles, "sidebar-item"));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void SearchSchemaInitializeKeepsCompactCacheOnAlreadyInitializedDatabase()
    {
        var factory = CreateDatabase();
        using var conn = factory.GetConnection();
        Assert.True(SearchSchema.Initialize(conn));

        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA cache_size;";
        Assert.Equal(-512L, Convert.ToInt64(pragma.ExecuteScalar()));

        // Re-running on an already initialized DB must preserve compact cache_size.
        Assert.True(SearchSchema.Initialize(conn));
        Assert.Equal(-512L, Convert.ToInt64(pragma.ExecuteScalar()));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void SearchSchemaLegacyMigrationRebuildsFtsTablesWhenLegacySearchNamesExisted()
    {
        var factory = CreateDatabase();
        using var conn = factory.GetConnection();
        using (var setup = conn.CreateCommand())
        {
            setup.CommandText = """
                CREATE TABLE search_entries(
                    id INTEGER PRIMARY KEY,
                    path TEXT NOT NULL UNIQUE,
                    name TEXT NOT NULL,
                    parent_path TEXT NOT NULL,
                    extension TEXT NOT NULL,
                    extension_key TEXT NOT NULL,
                    name_key TEXT NOT NULL,
                    parent_key TEXT NOT NULL,
                    initials_key TEXT NOT NULL,
                    size INTEGER NOT NULL,
                    is_directory INTEGER NOT NULL,
                    is_hidden INTEGER NOT NULL,
                    is_symbolic_link INTEGER NOT NULL,
                    created_ticks INTEGER NOT NULL,
                    modified_ticks INTEGER NOT NULL,
                    scan_id INTEGER NOT NULL
                );
                CREATE VIRTUAL TABLE search_names USING fts5(name_key, initials_key, content='search_entries', content_rowid='id', tokenize='trigram');
                INSERT INTO search_entries VALUES(1, '/tmp/legacy/report.pdf', 'report.pdf', '/tmp/legacy', '.pdf', '.pdf', 'report.pdf', '/tmp/legacy', 'rp', 128, 0, 0, 0, 1, 1, 1);
                """;
            setup.ExecuteNonQuery();
        }

        Assert.True(SearchSchema.Initialize(conn));

        using var check = conn.CreateCommand();
        check.CommandText = "SELECT count(*) FROM search_names WHERE search_names MATCH 'report'";
        Assert.Equal(1L, Convert.ToInt64(check.ExecuteScalar()));
        check.CommandText = "SELECT count(*) FROM search_paths WHERE search_paths MATCH 'legacy'";
        Assert.Equal(1L, Convert.ToInt64(check.ExecuteScalar()));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task LazyOmniboxProviderRecoversAfterTransientInitializationFailure()
    {
        var attempts = 0;
        var provider = new OmniboxService.LazyOmniboxProvider("transient", 1, () =>
        {
            if (++attempts == 1)
                throw new InvalidOperationException("transient init error");
            return new StubOmniboxProvider("transient", 1);
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetSuggestionsAsync(null!, "q", Ct));
        Assert.False(provider.IsMaterialized);

        var results = await provider.GetSuggestionsAsync(null!, "q", Ct);
        Assert.True(provider.IsMaterialized);
        Assert.Equal(2, attempts);
        Assert.Single(results);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task FileTagServiceVerifyCachedPathsRaisesTagsChangedWhenExternalTagsDiffer()
    {
        var factory = CreateDatabase();
        var filePath = Path.Combine(_root, "verify-changed.txt");
        await File.WriteAllTextAsync(filePath, "hello", Ct);

        var dirAccess = new DirectoryAccess(Path.Combine(_root, "verify-access.json"), true, internalRoots: [_root]);
        using var accessScope = DirectoryAccess.UseForTests(dirAccess);

        var store = new CountingTagStore();
        store.Files[filePath] = [new NativeFileTag("重要", 6)];
        var finder = new CountingFinderQuery(store);

        using var service = new FileTagService(factory, finder, store: store);
        var red = (await service.GetSidebarTagsAsync(Ct)).First();
        await service.SetTagAsync([filePath], red, true, Ct);
        await service.RetryPendingAsync(Ct);

        // External Finder edit changes tag.
        store.Files[filePath] = [new NativeFileTag("工作", 4)];

        var tagsChangedCount = 0;
        service.TagsChanged += (_, _) => tagsChangedCount++;

        var changed = await service.VerifyCachedPathsAsync([filePath], Ct);
        Assert.True(changed);
        Assert.Equal(1, tagsChangedCount);
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task MainWindowDefersHiddenHeavyOverlaysUntilOpened()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync(entries: 0);
        var window = fixture.Window;

        Assert.Null(window.FindControl<SuperPreviewView>("SuperPreviewControl"));
        Assert.Null(window.FindControl<VerticalTabBar>("VerticalTabBarControl"));
        Assert.Null(window.FindControl<Avalonia.Controls.Primitives.Popup>("PaneLayoutPopup"));
        Assert.Null(window.FindControl<Border>("TaskOverlayPanel"));
        Assert.Null(window.FindControl<Border>("GlobalSearchOverlay"));
        Assert.Null(window.FindControl<Border>("CopilotPanel"));

        // Preserved static MainWindow elements remain resolvable.
        Assert.NotNull(window.FindControl<ListBox>("TabList"));
        Assert.NotNull(window.FindControl<Border>("RootLayout"));

        // Title bar buttons inside AppWindow.TitleBarContent must still match title-nav-button styles.
        foreach (var buttonName in new[] { "NewTabButton", "GroupPresetsButton", "PaneLayoutButton" })
        {
            var btn = Assert.IsAssignableFrom<Button>(window.FindControl<Button>(buttonName));
            var bg = Assert.IsAssignableFrom<ISolidColorBrush>(btn.Background);
            Assert.Equal(0, bg.Color.A);
            Assert.Equal(32, btn.Width);
            Assert.Equal(32, btn.Height);
            Assert.Equal(new Thickness(0), btn.Padding);
        }

        window.EnsureSuperPreviewForTesting();
        Assert.NotNull(window.FindControl<SuperPreviewView>("SuperPreviewControl"));

        window.EnsureTaskOverlayForTesting();
        Assert.NotNull(window.FindControl<Border>("TaskOverlayPanel"));

        window.EnsureGlobalSearchOverlayForTesting();
        Assert.NotNull(window.FindControl<Border>("GlobalSearchOverlay"));

        window.EnsureCopilotPanelForTesting();
        Assert.NotNull(window.FindControl<Border>("CopilotPanel"));
        Assert.NotNull(window.FindControl<Border>("CopilotAttachmentDropZone"));

        window.EnsurePaneLayoutPopupForTesting();
        var panePopup = Assert.IsType<Avalonia.Controls.Primitives.Popup>(
            window.FindControl<Avalonia.Controls.Primitives.Popup>("PaneLayoutPopup"));
        panePopup.IsOpen = true;
        Dispatcher.UIThread.RunJobs();
        try
        {
            var layoutChoice = panePopup.Child!.GetVisualDescendants().OfType<Button>()
                .First(b => b.Classes.Contains("layout-choice"));
            Assert.Equal(0, Assert.IsAssignableFrom<ISolidColorBrush>(layoutChoice.Background).Color.A);
            Assert.Equal(64, layoutChoice.Height);
            var layoutIcon = layoutChoice.GetVisualDescendants().OfType<PaneLayoutIcon>().First();
            Assert.Equal(52, layoutIcon.Width);
        }
        finally
        {
            panePopup.IsOpen = false;
        }

        // Verify FinderToolbar popup buttons inside SortPopup/MorePanelPopup match ancestor-scoped styles.
        var toolbar = window.GetVisualDescendants().OfType<FinderToolbar>().FirstOrDefault();
        if (toolbar != null)
        {
            var sortPopup = toolbar.FindControl<Avalonia.Controls.Primitives.Popup>("SortPopup");
            if (sortPopup != null)
            {
                sortPopup.IsOpen = true;
                Dispatcher.UIThread.RunJobs();
                try
                {
                    var sortBtn = sortPopup.Child!.GetVisualDescendants().OfType<Button>()
                        .First(b => b.Classes.Contains("sort-option-item"));
                    Assert.Equal(0, Assert.IsAssignableFrom<ISolidColorBrush>(sortBtn.Background).Color.A);
                }
                finally { sortPopup.IsOpen = false; }
            }
        }

        window.EnsureVerticalTabBarForTesting();
        Assert.NotNull(window.FindControl<VerticalTabBar>("VerticalTabBarControl"));
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public async Task BackgroundThemeReleasesRawTextureOnSteadyStateIdleAndRebuildsOnDemand()
    {
        using var access = new GrantedFeatureAccess();
        var themeDir = Path.Combine(_root, "bg-themes");
        var settings = new ShortcutMemorySettings();
        using var service = new BackgroundThemeService(settings, themeDir);
        using var bmp = new SKBitmap(240, 160);
        bmp.Erase(SKColors.Teal);
        using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 90);
        await service.ImportAsync(new MemoryStream(encoded.ToArray()), "bg.png", Ct);

        var window = new AppWindow { Width = 400, Height = 300 };
        using var controller = new WindowBackgroundTheme(window, service);
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrameChanged() { if (controller.IsActive) rendered.TrySetResult(); }
        controller.FrameChanged += OnFrameChanged;
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            if (!controller.IsActive)
                await rendered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Dispatcher.UIThread.RunJobs();

            Assert.True(controller.IsActive);
            Assert.True(service.HasFullArtwork);
            var fullBytes = ((IMemoryDiagnosticSource)service).GetMemoryState().Bytes;

            // Idle trim drops the heavy raw texture even with an active consumer when no render is in flight,
            // while keeping previews & IsActive intact.
            service.TrimMemory(DateTime.UtcNow.AddMinutes(5));
            Assert.False(service.HasFullArtwork);
            Assert.True(service.IsActive);
            Assert.True(controller.IsActive);
            Assert.True(((IMemoryDiagnosticSource)service).GetMemoryState().Bytes < fullBytes);

            // Re-acquiring full artwork on demand transparently reloads texture for resize/re-render.
            using var reloaded = await service.AcquireFullArtworkAsync(Ct);
            Assert.NotNull(reloaded);
            Assert.NotNull(reloaded.Texture);
            Assert.True(service.HasFullArtwork);
        }
        finally
        {
            controller.FrameChanged -= OnFrameChanged;
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public async Task EnablingBackgroundThemeReplacesSidebarBackdropWithoutRenderPassInvalidationOrPrematureTransparency()
    {
        using var access = new GrantedFeatureAccess();
        var themeDir = Path.Combine(_root, "bg-enable");
        var settings = new ShortcutMemorySettings();
        using var service = new BackgroundThemeService(settings, themeDir);
        using var bmp = new SKBitmap(240, 160);
        bmp.Erase(SKColors.SteelBlue);
        using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 90);
        await service.ImportAsync(new MemoryStream(encoded.ToArray()), "bg.png", Ct);
        service.Update(false, 40);

        var backdrop = new SidebarBackdrop { Width = 220, Height = 300 };
        var window = new AppWindow { Width = 400, Height = 300, Content = backdrop };
        using var controller = new WindowBackgroundTheme(window, service);
        var bitmapField = typeof(SidebarBackdrop).GetField("_bitmap", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrameChanged() { if (controller.IsActive) rendered.TrySetResult(); }
        controller.FrameChanged += OnFrameChanged;

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame();
            Dispatcher.UIThread.RunJobs();

            // Before enabling theme, fallback sidebar bitmap is present and surfaces stay opaque.
            Assert.NotNull(bitmapField.GetValue(backdrop));
            Assert.False(window.Resources.ContainsKey("WorkspaceTabBrush"));
            Assert.False(window.Resources.ContainsKey("WorkspaceContentBrush"));

            // Re-enabling starts async full-texture load & composition; surfaces must not turn
            // transparent before Frame is ready (prevents the dark-gray tab intermediate state).
            service.Update(true, 40);
            Assert.Null(controller.Frame);
            Assert.False(window.Resources.ContainsKey("WorkspaceTabBrush"));
            Assert.False(window.Resources.ContainsKey("WorkspaceContentBrush"));

            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Dispatcher.UIThread.RunJobs();

            // Once Frame is ready, surfaces & chrome flip atomically and rendering SidebarBackdrop
            // inside the compositor pass releases _bitmap without invalidating during Render.
            Assert.True(controller.IsActive);
            Assert.Equal(Brushes.Transparent, window.Resources["WorkspaceTabBrush"]);
            Assert.Equal(Brushes.Transparent, window.Resources["WorkspaceContentBrush"]);
            Assert.True(window.Classes.Contains("background-themed"));

            window.CaptureRenderedFrame();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(bitmapField.GetValue(backdrop));
        }
        finally
        {
            controller.FrameChanged -= OnFrameChanged;
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void AppWindowShowUpgradeDoesNotEagerlyAttachToastStyles()
    {
        var window = new AppWindow { Width = 400, Height = 300 };
        try
        {
            window.ShowUpgrade(PremiumFeature.BackgroundThemes);
            Assert.Empty(window.Styles.OfType<MacExplorer.Assets.ToastStyles>());
            Assert.False(window.TryGetResource("ToastSurfaceColor", ThemeVariant.Light, out _));
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public async Task SqliteFileIndexReadMethodsThrowObjectDisposedAfterDispose()
    {
        var dbPath = Path.Combine(_root, "disposed-index.db");
        var index = new SqliteFileIndex(dbPath);
        index.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => index.GetDirectoryContentsAsync("/tmp"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => index.GetEntryAsync("/tmp/a.txt"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => index.SearchByNameAsync("test"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => index.IsDirectoryFreshAsync("/tmp", TimeSpan.FromMinutes(1)));
        Assert.Throws<ObjectDisposedException>(() => index.GetCachedIcon("/Applications/Finder.app"));
    }

    [Fact]
    public async Task FileTagServiceDisposeSynchronizesCleanlyWithConcurrentVerifyAndReconcile()
    {
        var factory = CreateDatabase();
        var fileA = Path.Combine(_root, "tag-dispose-a.txt");
        var fileB = Path.Combine(_root, "tag-dispose-b.txt");
        File.WriteAllText(fileA, "a");
        File.WriteAllText(fileB, "b");

        var firstReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstReadToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingStore = new BlockingTagStore(firstReadStarted, allowFirstReadToFinish);
        var service = new FileTagService(factory, store: blockingStore);

        await service.SetTagAsync([fileA, fileB], FileTagCatalog.FinderColors[0], applied: true, Ct);
        blockingStore.Arm();

        var verifyTask = Task.Run(() => service.VerifyCachedPathsAsync([fileA, fileB], Ct), Ct);
        await firstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        var disposeTask = Task.Run(() => service.Dispose(), Ct);
        allowFirstReadToFinish.SetResult();

        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        _ = await verifyTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.False(await service.VerifyCachedPathsAsync([fileA], Ct));
        Assert.False(await service.ReconcileFinderTagsAsync(Ct));
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public async Task MainWindowOcclusionCounterDoesNotLeakOnActivateOrClose()
    {
        var setOccluded = typeof(MainWindow).GetMethod("SetWindowOccluded", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var onActivated = typeof(MainWindow).GetMethod("OnActivated", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var countField = typeof(MainWindow).GetField("s_occludedWindowCount", BindingFlags.Static | BindingFlags.NonPublic)!;
        var initialCount = (int)countField.GetValue(null)!;

        using var theme = new FastListTestTheme();
        await using (var fixture = await TabCacheFixture.CreateAsync(entries: 0))
        {
            var window = fixture.Window;
            setOccluded.Invoke(window, [true]);
            Assert.Equal(initialCount + 1, (int)countField.GetValue(null)!);

            onActivated.Invoke(window, [window, EventArgs.Empty]);
            Assert.Equal(initialCount, (int)countField.GetValue(null)!);

            setOccluded.Invoke(window, [true]);
            Assert.Equal(initialCount + 1, (int)countField.GetValue(null)!);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(initialCount, (int)countField.GetValue(null)!);
    }

    private sealed class BlockingTagStore(TaskCompletionSource firstReadStarted, TaskCompletionSource releaseFirstRead) : IFileTagStore
    {
        private int _armed;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public async Task<IReadOnlyList<NativeFileTag>> ReadAsync(string filePath, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                firstReadStarted.TrySetResult();
                await releaseFirstRead.Task.WaitAsync(cancellationToken);
            }
            return [new NativeFileTag(FileTagCatalog.FinderColors[0].Name, FileTagCatalog.FinderColors[0].ColorId)];
        }

        public Task WriteAsync(string filePath, IReadOnlyList<NativeFileTag> tags, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class CountingTagStore : IFileTagStore
    {
        public Dictionary<string, List<NativeFileTag>> Files { get; } = new(StringComparer.Ordinal);
        public int ReadCount { get; set; }

        public Task<IReadOnlyList<NativeFileTag>> ReadAsync(string filePath, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return Task.FromResult<IReadOnlyList<NativeFileTag>>(Files.GetValueOrDefault(filePath)?.ToArray() ?? []);
        }

        public Task WriteAsync(string filePath, IReadOnlyList<NativeFileTag> tags, CancellationToken cancellationToken = default)
        {
            Files[filePath] = tags.ToList();
            return Task.CompletedTask;
        }
    }

    private sealed class CountingFinderQuery(CountingTagStore store) : IFinderTagQueryService
    {
        public int QueryCount { get; set; }

        public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default)
        {
            QueryCount++;
            var matches = store.Files
                .Where(pair => pair.Value.Any(t => string.Equals(t.Name, tag.Name, StringComparison.OrdinalIgnoreCase)))
                .Select(pair => pair.Key)
                .ToArray();
            return Task.FromResult<IReadOnlyList<string>>(matches);
        }
    }

    private sealed class StubOmniboxProvider(string name, int priority) : IOmniboxProvider
    {
        public string Name => name;
        public int Priority => priority;

        public Task<IReadOnlyList<OmniboxSuggestion>> GetSuggestionsAsync(
            FileListViewModel viewModel, string input, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<OmniboxSuggestion>>(
            [
                new OmniboxSuggestion(OmniboxSuggestionKind.Path, input, "", Path.Combine("/tmp", input), Assets.Icons.Folder, "#888888")
            ]);
    }
}
