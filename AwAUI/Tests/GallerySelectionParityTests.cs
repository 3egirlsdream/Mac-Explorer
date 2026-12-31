using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class GallerySelectionParityTests
{
    private static FileSystemEntry MakeFile(string dir, string name) => new()
    {
        Name = name,
        FullPath = $"{dir.TrimEnd('/')}/{name}",
        IsDirectory = false,
        Extension = System.IO.Path.GetExtension(name),
        Size = 128,
        LastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        Created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        IconKey = "file"
    };

    private static void FlushQueue(Queue<Action> queue)
    {
        var guard = 0;
        while (queue.Count > 0)
        {
            Assert.True(++guard <= 16, "Selection sync queue should not loop infinitely.");
            queue.Dequeue().Invoke();
        }
    }

    private static void CollectGalleryViews(Node? node, List<FileGalleryView> results)
    {
        if (node == null) return;
        if (node is FileGalleryView gallery)
        {
            results.Add(gallery);
            return;
        }
        if (node is WorkspacePaneGrid grid)
        {
            foreach (var pane in grid.Panes)
                CollectGalleryViews(pane, results);
            return;
        }
        if (node is Div div)
        {
            foreach (var child in div.Children)
                CollectGalleryViews(child, results);
        }
    }

    private static void CollectDivsByKeyPrefix(Node? node, string prefix, List<Div> results)
    {
        if (node == null) return;
        if (node is Div div)
        {
            if (div.Key?.ToString()?.StartsWith(prefix, StringComparison.Ordinal) == true)
                results.Add(div);
            foreach (var child in div.Children)
                CollectDivsByKeyPrefix(child, prefix, results);
        }
        else if (node is AwBackdropGlassSurface glass)
        {
            CollectDivsByKeyPrefix(glass.Child, prefix, results);
        }
    }

    private static FileListViewModel CreateInMemoryFileList(InMemoryFileService fileService)
    {
        var nav = new NavigationViewModel(fileService);
        var ops = new FileOpsViewModel(fileService: fileService);
        var search = new SearchViewModel();
        var archive = new ArchiveViewModel();
        var ai = new AiViewModel(isAnalysisSupported: false);
        var pins = new PinnedFoldersViewModel();
        var sortFilter = new SortFilterViewModel();
        return new FileListViewModel(nav, ops, search, archive, ai, pins, sortFilter, fileService);
    }

    [Fact]
    public void InitialMount_WithEmptySelection_SchedulesSyncOnceWithoutRenderReentrancy()
    {
        const string dir = "/virtual/dirA";
        var entries = new[] { MakeFile(dir, "a.bin"), MakeFile(dir, "b.bin"), MakeFile(dir, "c.bin") };
        var queue = new Queue<Action>();
        var synced = new List<string>();
        var userSelected = new List<string>();

        var view = new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = entries,
            EntriesVersion = 1,
            SelectedEntries = [],
            OnSelect = e => userSelected.Add(e.FullPath),
            OnSyncSelection = e => synced.Add(e.FullPath),
            SyncSelectionSchedulerForTests = queue.Enqueue
        };

        // Rendering must never synchronously re-enter OnSyncSelection or OnSelect.
        _ = view.RenderNodeTree();
        Assert.Empty(queue);
        Assert.Empty(synced);
        Assert.Empty(userSelected);
        Assert.Equal(0, view.ActiveIndexForTests);

        // Mount schedules an async sync (still not synchronous).
        view.SimulateMountForTests();
        Assert.Single(queue);
        Assert.Empty(synced);

        FlushQueue(queue);
        Assert.Equal(new[] { entries[0].FullPath }, synced);
        Assert.Empty(userSelected);

        // Unrelated prop update with unchanged empty selection must not duplicate-dispatch.
        var updated = view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = entries,
            EntriesVersion = 1,
            SelectedEntries = [],
            IsSidebarOpen = false,
            OnSelect = e => userSelected.Add(e.FullPath),
            OnSyncSelection = e => synced.Add(e.FullPath)
        });
        Assert.True(updated);
        FlushQueue(queue);
        Assert.Single(synced);

        // Feeding back the synced VM selection reaches steady state with zero extra dispatch.
        view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = entries,
            EntriesVersion = 1,
            SelectedEntry = entries[0],
            SelectedEntries = [entries[0]],
            SelectionAnchorPath = entries[0].FullPath,
            IsSidebarOpen = false,
            OnSelect = e => userSelected.Add(e.FullPath),
            OnSyncSelection = e => synced.Add(e.FullPath)
        });
        FlushQueue(queue);
        Assert.Single(synced);
    }

    [Fact]
    public void LoadingOrEmptyDirectory_SkipsSyncUntilLoadedWithRows()
    {
        const string dir = "/virtual/loading";
        var entries = new[] { MakeFile(dir, "first.bin"), MakeFile(dir, "second.bin") };
        var queue = new Queue<Action>();
        var synced = new List<string>();

        var view = new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = true,
            Entries = [],
            EntriesVersion = 1,
            SelectedEntries = [],
            OnSyncSelection = e => synced.Add(e.FullPath),
            SyncSelectionSchedulerForTests = queue.Enqueue
        };

        view.SimulateMountForTests();
        FlushQueue(queue);
        Assert.Empty(synced);

        // Partial batch while directory is still loading must not sync.
        view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = true,
            Entries = [entries[0]],
            EntriesVersion = 2,
            SelectedEntries = [],
            OnSyncSelection = e => synced.Add(e.FullPath)
        });
        FlushQueue(queue);
        Assert.Empty(synced);

        // Empty finished directory must not sync.
        view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = [],
            EntriesVersion = 3,
            SelectedEntries = [],
            OnSyncSelection = e => synced.Add(e.FullPath)
        });
        FlushQueue(queue);
        Assert.Empty(synced);
        Assert.Equal(-1, view.ActiveIndexForTests);

        // Loaded directory with rows syncs the first entry once.
        view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = entries,
            EntriesVersion = 4,
            SelectedEntries = [],
            OnSyncSelection = e => synced.Add(e.FullPath)
        });
        Assert.Single(queue);
        FlushQueue(queue);
        Assert.Equal(new[] { entries[0].FullPath }, synced);
    }

    [Fact]
    public void DirectoryChange_ResetsGalleryIndexAndReplacesInvalidOldSelection()
    {
        const string dirA = "/virtual/dirA";
        const string dirB = "/virtual/dirB";
        const string dirEmpty = "/virtual/dirEmpty";
        var entriesA = new[] { MakeFile(dirA, "a0.bin"), MakeFile(dirA, "a1.bin"), MakeFile(dirA, "a2.bin") };
        var entriesB = new[] { MakeFile(dirB, "b0.bin"), MakeFile(dirB, "b1.bin"), MakeFile(dirB, "b2.bin") };
        var queue = new Queue<Action>();
        var synced = new List<string>();

        var view = new FileGalleryView
        {
            CurrentDirectoryPath = dirA,
            IsDirectoryLoading = false,
            Entries = entriesA,
            EntriesVersion = 1,
            SelectedEntry = entriesA[2],
            SelectedEntries = [entriesA[2]],
            SelectionAnchorPath = entriesA[2].FullPath,
            OnSyncSelection = e => synced.Add(e.FullPath),
            SyncSelectionSchedulerForTests = queue.Enqueue
        };

        view.SimulateMountForTests();
        FlushQueue(queue);
        Assert.Equal(2, view.ActiveIndexForTests);
        Assert.Empty(synced);

        // Switch to dirB while stale selection from dirA is still present.
        view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dirB,
            IsDirectoryLoading = false,
            Entries = entriesB,
            EntriesVersion = 2,
            SelectedEntry = entriesA[2],
            SelectedEntries = [entriesA[2]],
            SelectionAnchorPath = entriesA[2].FullPath,
            OnSyncSelection = e => synced.Add(e.FullPath)
        });
        Assert.Equal(0, view.ActiveIndexForTests);
        Assert.Equal(entriesB[0].FullPath, view.ActiveEntryForTests?.FullPath);

        FlushQueue(queue);
        Assert.Equal(new[] { entriesB[0].FullPath }, synced);

        // Switch to empty directory resets cleanly without syncing.
        view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dirEmpty,
            IsDirectoryLoading = false,
            Entries = [],
            EntriesVersion = 3,
            SelectedEntries = [],
            OnSyncSelection = e => synced.Add(e.FullPath)
        });
        FlushQueue(queue);
        Assert.Equal(-1, view.ActiveIndexForTests);
        Assert.Single(synced);
    }

    [Fact]
    public void SameDirectory_RemovedEntryClampsCurrentIndexAndPreservesRememberedEntry()
    {
        const string dir = "/virtual/dirClamp";
        var entries = new[] { MakeFile(dir, "0.bin"), MakeFile(dir, "1.bin"), MakeFile(dir, "2.bin") };
        var queue = new Queue<Action>();
        var synced = new List<string>();

        var view = new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = entries,
            EntriesVersion = 1,
            SelectedEntry = entries[2],
            SelectedEntries = [entries[2]],
            SelectionAnchorPath = entries[2].FullPath,
            OnSyncSelection = e => synced.Add(e.FullPath),
            SyncSelectionSchedulerForTests = queue.Enqueue
        };

        view.SimulateMountForTests();
        FlushQueue(queue);
        Assert.Equal(2, view.ActiveIndexForTests);
        Assert.Empty(synced);

        // Deleting the last item in the same directory clamps index 2 -> 1.
        var shorter = new[] { entries[0], entries[1] };
        view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = shorter,
            EntriesVersion = 2,
            SelectedEntries = [],
            OnSyncSelection = e => synced.Add(e.FullPath)
        });
        Assert.Equal(1, view.ActiveIndexForTests);
        FlushQueue(queue);
        Assert.Equal(new[] { entries[1].FullPath }, synced);

        // Host accepts selection [entries[1]].
        view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = shorter,
            EntriesVersion = 2,
            SelectedEntry = entries[1],
            SelectedEntries = [entries[1]],
            SelectionAnchorPath = entries[1].FullPath,
            OnSyncSelection = e => synced.Add(e.FullPath)
        });
        FlushQueue(queue);
        Assert.Single(synced);

        // Clearing selection in the same directory while entries[1] still exists re-syncs entries[1].
        view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = shorter,
            EntriesVersion = 2,
            SelectedEntries = [],
            OnSyncSelection = e => synced.Add(e.FullPath)
        });
        Assert.Equal(1, view.ActiveIndexForTests);
        FlushQueue(queue);
        Assert.Equal(new[] { entries[1].FullPath, entries[1].FullPath }, synced);
    }

    [Fact]
    public void ValidMultiSelection_PrefersAnchorThenLast_AndDoesNotOverwriteSelection()
    {
        const string dir = "/virtual/multi";
        var entries = new[] { MakeFile(dir, "0.bin"), MakeFile(dir, "1.bin"), MakeFile(dir, "2.bin") };
        var queue = new Queue<Action>();
        var synced = new List<string>();

        var view = new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = entries,
            EntriesVersion = 1,
            SelectedEntry = entries[2],
            SelectedEntries = [entries[0], entries[1], entries[2]],
            SelectionAnchorPath = entries[1].FullPath,
            OnSyncSelection = e => synced.Add(e.FullPath),
            SyncSelectionSchedulerForTests = queue.Enqueue
        };

        view.SimulateMountForTests();
        FlushQueue(queue);

        Assert.Equal(1, view.ActiveIndexForTests);
        Assert.Equal(entries[1].FullPath, view.ActiveEntryForTests?.FullPath);
        Assert.True(view.IsMultiSelectionPreservedForTests);
        Assert.Empty(synced);

        var tree = view.RenderNodeTree();
        var heroes = new List<Div>();
        CollectDivsByKeyPrefix(tree, "hero:", heroes);
        var hero = Assert.Single(heroes);
        Assert.Equal($"hero:{entries[1].FullPath}", hero.Key);

        var tiles = new List<Div>();
        CollectDivsByKeyPrefix(tree, "gallery-tile:", tiles);
        if (tiles.Count > 0)
        {
            Assert.Equal(3, tiles.Count);
            Assert.All(tiles, tile => Assert.Equal("true", tile.Attributes["aria-selected"]));
        }

        // Without anchor, multi-selection prefers the last selected entry and stays preserved.
        view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = entries,
            EntriesVersion = 1,
            SelectedEntry = entries[0],
            SelectedEntries = [entries[0], entries[2]],
            SelectionAnchorPath = null,
            OnSyncSelection = e => synced.Add(e.FullPath)
        });
        FlushQueue(queue);
        Assert.Equal(2, view.ActiveIndexForTests);
        Assert.Equal(entries[2].FullPath, view.ActiveEntryForTests?.FullPath);
        Assert.Empty(synced);

        // Invalid old multi-selection (entries not present) is replaced via OnSyncSelection.
        var stale = new[] { MakeFile("/virtual/other", "x.bin"), MakeFile("/virtual/other", "y.bin") };
        view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = entries,
            EntriesVersion = 1,
            SelectedEntries = stale,
            SelectionAnchorPath = stale[0].FullPath,
            OnSyncSelection = e => synced.Add(e.FullPath)
        });
        FlushQueue(queue);
        Assert.Equal(new[] { entries[2].FullPath }, synced);
    }

    [Fact]
    public void RapidUpdates_CoalesceSync_AndCancelOnUnmountOrUserClick()
    {
        const string dir = "/virtual/coalesce";
        var entries = new[] { MakeFile(dir, "0.bin"), MakeFile(dir, "1.bin"), MakeFile(dir, "2.bin") };
        var queue = new Queue<Action>();
        var synced = new List<string>();
        var userSelected = new List<string>();

        var view = new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = [entries[0]],
            EntriesVersion = 1,
            SelectedEntries = [],
            OnSelect = e => userSelected.Add(e.FullPath),
            OnSyncSelection = e => synced.Add(e.FullPath),
            SyncSelectionSchedulerForTests = queue.Enqueue
        };

        view.SimulateMountForTests();
        view.SimulateUpdatePropsForTests(new FileGalleryView
        {
            CurrentDirectoryPath = dir,
            IsDirectoryLoading = false,
            Entries = entries,
            EntriesVersion = 2,
            SelectedEntries = [],
            OnSelect = e => userSelected.Add(e.FullPath),
            OnSyncSelection = e => synced.Add(e.FullPath)
        });

        // Coalesced to a single queued callback before flush.
        Assert.Single(queue);

        // Unmounting cancels the pending sync.
        view.SimulateUnmountForTests();
        FlushQueue(queue);
        Assert.Empty(synced);

        // Re-mount, queue sync, then user explicitly clicks item 2 -> cancels sync and keeps OnSelect.
        view.SimulateMountForTests();
        Assert.Single(queue);
        view.SelectFilmstripEntry(entries[2]);
        Assert.Equal(new[] { entries[2].FullPath }, userSelected);

        FlushQueue(queue);
        Assert.Empty(synced);
    }

    [Fact]
    public async Task MainShellView_InactiveGalleryPane_SyncsOnlyInactiveVmWithoutStealingFocus()
    {
        const string dirActive = "/virtual/pane-active";
        const string dirInactive = "/virtual/pane-inactive";
        var activeEntries = new[] { MakeFile(dirActive, "active0.bin"), MakeFile(dirActive, "active1.bin") };
        var inactiveEntries = new[] { MakeFile(dirInactive, "inactive0.bin"), MakeFile(dirInactive, "inactive1.bin") };

        var fileService = new InMemoryFileService(dirActive, new Dictionary<string, IReadOnlyList<FileSystemEntry>>(StringComparer.Ordinal)
        {
            [dirActive] = activeEntries,
            [dirInactive] = inactiveEntries
        });

        var flActive = CreateInMemoryFileList(fileService);
        var flInactive = CreateInMemoryFileList(fileService);
        var services = new ServiceCollection().BuildServiceProvider();
        var mainVm = new MainWindowViewModel(flActive);

        var shell = new MainShellView(
            mainVm,
            services,
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: fileService.TrashDirectory,
            initialReveal: false,
            allowSessionRestore: false,
            explicitSession: null);

        try
        {
            await shell.RestoredFolderTabsTask;

            flActive.SetViewMode(ViewMode.List);
            flActive.SelectEntry(activeEntries[0]);

            var tabActive = mainVm.SelectedTab!;
            await flInactive.PrepareRestoredDirectoryViewAsync(dirInactive);
            flInactive.Entries.Clear();
            foreach (var entry in inactiveEntries)
                flInactive.Entries.Add(entry);
            flInactive.ClearSelection();
            flInactive.SetViewMode(ViewMode.Gallery);

            var tabInactive = mainVm.AddTab(flInactive, select: false);
            mainVm.SetPaneLayout(PaneLayout.TwoColumns);
            shell.ActivatePaneTab(tabActive);

            Assert.Same(tabActive, mainVm.SelectedTab);
            Assert.Equal(0, mainVm.ActivePaneSlotIndex);
            Assert.Empty(flInactive.SelectedEntries);

            var tree = shell.BuildForTests();
            var galleries = new List<FileGalleryView>();
            CollectGalleryViews(tree, galleries);
            var inactiveGallery = Assert.Single(galleries, g => g.Key?.ToString() == $"gallery:{tabInactive.Id:N}");

            var queue = new Queue<Action>();
            inactiveGallery.SyncSelectionSchedulerForTests = queue.Enqueue;
            inactiveGallery.SimulateMountForTests();

            // Sync is deferred and must not mutate during mount.
            Assert.Single(queue);
            Assert.Empty(flInactive.SelectedEntries);

            FlushQueue(queue);

            // Inactive pane VM selection is synced without stealing active pane focus or corrupting active pane selection.
            Assert.Same(tabActive, mainVm.SelectedTab);
            Assert.Equal(0, mainVm.ActivePaneSlotIndex);
            Assert.Single(flActive.SelectedEntries);
            Assert.Equal(activeEntries[0].FullPath, flActive.SelectedEntries[0].FullPath);
            Assert.Single(flInactive.SelectedEntries);
            Assert.Equal(inactiveEntries[0].FullPath, flInactive.SelectedEntries[0].FullPath);
            Assert.Equal(inactiveEntries[0].FullPath, flInactive.SelectionAnchorPath);

            // Real user click on the inactive pane still activates that pane and selects the clicked entry.
            inactiveGallery.SelectFilmstripEntry(inactiveEntries[1]);
            Assert.Same(tabInactive, mainVm.SelectedTab);
            Assert.Single(flInactive.SelectedEntries);
            Assert.Equal(inactiveEntries[1].FullPath, flInactive.SelectedEntries[0].FullPath);
        }
        finally
        {
            shell.DisposeSessionForTests();
            flActive.Dispose();
            flInactive.Dispose();
            services.Dispose();
        }
    }

    [Fact]
    public async Task MainShellView_GalleryInitializer_PreservesValidMultiSelectionWithAnchorPriority()
    {
        const string dir = "/virtual/shell-multi";
        var entries = new[] { MakeFile(dir, "0.bin"), MakeFile(dir, "1.bin"), MakeFile(dir, "2.bin") };
        var fileService = new InMemoryFileService(dir, new Dictionary<string, IReadOnlyList<FileSystemEntry>>(StringComparer.Ordinal)
        {
            [dir] = entries
        });

        var fl = CreateInMemoryFileList(fileService);
        var services = new ServiceCollection().BuildServiceProvider();
        var mainVm = new MainWindowViewModel(fl);
        var shell = new MainShellView(
            mainVm,
            services,
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: fileService.TrashDirectory,
            initialReveal: false,
            allowSessionRestore: false,
            explicitSession: null);

        try
        {
            await shell.RestoredFolderTabsTask;
            fl.SetViewMode(ViewMode.Gallery);
            fl.SetSelection(entries, anchor: entries[1]);

            var tree = shell.BuildForTests();
            var galleries = new List<FileGalleryView>();
            CollectGalleryViews(tree, galleries);
            var gallery = Assert.Single(galleries);

            Assert.Equal(entries[1].FullPath, gallery.ActiveEntryForTests?.FullPath);
            Assert.Equal(entries[1].FullPath, gallery.SelectionAnchorPath);
            Assert.NotNull(gallery.SelectedEntries);
            Assert.Equal(3, gallery.SelectedEntries!.Count);

            var queue = new Queue<Action>();
            gallery.SyncSelectionSchedulerForTests = queue.Enqueue;
            gallery.SimulateMountForTests();
            FlushQueue(queue);

            // Multi-selection remains intact and untouched.
            Assert.Equal(3, fl.SelectedEntries.Count);
            Assert.Equal(entries[1].FullPath, fl.SelectionAnchorPath);
        }
        finally
        {
            shell.DisposeSessionForTests();
            fl.Dispose();
            services.Dispose();
        }
    }

    [Fact]
    public async Task MainShellView_MultipleWindows_SyncGallerySelectionIndependently()
    {
        const string dir1 = "/virtual/window1";
        const string dir2 = "/virtual/window2";
        var entries1 = new[] { MakeFile(dir1, "w1-0.bin"), MakeFile(dir1, "w1-1.bin") };
        var entries2 = new[] { MakeFile(dir2, "w2-0.bin"), MakeFile(dir2, "w2-1.bin") };

        var fs1 = new InMemoryFileService(dir1, new Dictionary<string, IReadOnlyList<FileSystemEntry>>(StringComparer.Ordinal)
        {
            [dir1] = entries1
        });
        var fs2 = new InMemoryFileService(dir2, new Dictionary<string, IReadOnlyList<FileSystemEntry>>(StringComparer.Ordinal)
        {
            [dir2] = entries2
        });

        var fl1 = CreateInMemoryFileList(fs1);
        var fl2 = CreateInMemoryFileList(fs2);
        var services = new ServiceCollection().BuildServiceProvider();
        var vm1 = new MainWindowViewModel(fl1);
        var vm2 = new MainWindowViewModel(fl2);

        var shell1 = new MainShellView(
            vm1,
            services,
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: fs1.TrashDirectory,
            initialReveal: false,
            allowSessionRestore: false,
            explicitSession: null);
        var shell2 = new MainShellView(
            vm2,
            services,
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: fs2.TrashDirectory,
            initialReveal: false,
            allowSessionRestore: false,
            explicitSession: null);

        try
        {
            await Task.WhenAll(shell1.RestoredFolderTabsTask, shell2.RestoredFolderTabsTask);
            fl1.SetViewMode(ViewMode.Gallery);
            fl2.SetViewMode(ViewMode.Gallery);
            fl1.ClearSelection();
            fl2.ClearSelection();

            var galleries1 = new List<FileGalleryView>();
            CollectGalleryViews(shell1.BuildForTests(), galleries1);
            var gallery1 = Assert.Single(galleries1);

            var galleries2 = new List<FileGalleryView>();
            CollectGalleryViews(shell2.BuildForTests(), galleries2);
            var gallery2 = Assert.Single(galleries2);

            var queue1 = new Queue<Action>();
            gallery1.SyncSelectionSchedulerForTests = queue1.Enqueue;
            gallery1.SimulateMountForTests();
            FlushQueue(queue1);

            Assert.Single(fl1.SelectedEntries);
            Assert.Equal(entries1[0].FullPath, fl1.SelectedEntries[0].FullPath);
            Assert.Empty(fl2.SelectedEntries);

            var queue2 = new Queue<Action>();
            gallery2.SyncSelectionSchedulerForTests = queue2.Enqueue;
            gallery2.SimulateMountForTests();
            FlushQueue(queue2);

            Assert.Single(fl2.SelectedEntries);
            Assert.Equal(entries2[0].FullPath, fl2.SelectedEntries[0].FullPath);
            Assert.Equal(entries1[0].FullPath, fl1.SelectedEntries[0].FullPath);
        }
        finally
        {
            shell1.DisposeSessionForTests();
            shell2.DisposeSessionForTests();
            fl1.Dispose();
            fl2.Dispose();
            services.Dispose();
        }
    }

    private sealed class InMemoryFileService : IFileService
    {
        private readonly Dictionary<string, IReadOnlyList<FileSystemEntry>> _directories;

        public InMemoryFileService(string trashDir, Dictionary<string, IReadOnlyList<FileSystemEntry>> directories)
        {
            TrashDirectory = trashDir;
            _directories = directories;
        }

        public string HomeDirectory => "/virtual/home";
        public string RootDirectory => "/virtual";
        public string TrashDirectory { get; }

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult(_directories.TryGetValue(path, out var entries) ? entries : (IReadOnlyList<FileSystemEntry>)[]);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path,
            int batchSize = 256,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_directories.TryGetValue(path, out var entries) && entries.Count > 0)
                yield return entries;
            await Task.CompletedTask;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(_directories.ContainsKey(path));
        public Task<string> CreateFolderAsync(string parentPath, string name) => Task.FromResult(CombinePath(parentPath, name));
        public Task<string> CreateFileAsync(string parentPath, string name) => Task.FromResult(CombinePath(parentPath, name));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => Task.FromResult(CombinePath(parentPath, name));
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => Task.CompletedTask;
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => Task.CompletedTask;
        public Task CopyAsync(string sourcePath, string destinationDirectory) => Task.CompletedTask;
        public string GetParentPath(string path) => System.IO.Path.GetDirectoryName(path) ?? RootDirectory;
        public string CombinePath(string directory, string name) => $"{directory.TrimEnd('/')}/{name}";
        public IReadOnlyList<string> GetVolumes() => [RootDirectory];
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }
}
