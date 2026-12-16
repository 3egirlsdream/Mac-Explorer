using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Serialization;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Memory")]
public sealed class TabHibernationTests : FileListViewModelTestBase
{
    [AvaloniaFact]
    public async Task HibernationProtectsVisibleAndHotTabsAndPersistsIdleTabToDisk()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-tab-hibernate-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-tab-folder-");
        try
        {
            var files = new FakeFileService(folderRoot.FullName);
            for (var i = 0; i < 20; i++)
            {
                files.Seed(new FileSystemEntry
                {
                    FullPath = Path.Combine(folderRoot.FullName, $"file-{i:D2}.txt"),
                    Name = $"file-{i:D2}.txt"
                });
            }

            var model = new MainWindowViewModel(CreateViewModel(files));
            var now = DateTime.UtcNow;

            // Create 6 tabs total: 1 visible + 3 hot background + 2 idle background candidates.
            var tabs = new List<ExplorerTabViewModel> { model.SelectedTab! };
            for (var i = 0; i < 5; i++)
                tabs.Add(model.AddTab(CreateViewModel(files), select: false));

            foreach (var tab in tabs)
                await tab.FileList.NavigateToAsync(folderRoot.FullName);

            tabs[0].LastActiveUtc = now; // visible
            tabs[1].LastActiveUtc = now.AddMinutes(-2); // hot #1
            tabs[2].LastActiveUtc = now.AddMinutes(-5); // hot #2
            tabs[3].LastActiveUtc = now.AddMinutes(-10); // hot #3
            tabs[4].LastActiveUtc = now.AddMinutes(-20); // idle candidate #1
            tabs[5].LastActiveUtc = now.AddMinutes(-30); // idle candidate #2

            // Select an entry on tabs[5] and save list scroll state to verify restoration.
            tabs[5].FileList.SetSelection([tabs[5].FileList.Entries[7]]);
            tabs[5].CachedListState = new FileListTabViewState(
                folderRoot.FullName, ViewMode.List, GroupField.None,
                new FileListScrollAnchor(tabs[5].FileList.Entries[7].FullPath, 120, 210),
                210, tabs[5].FileList.Entries[7].FullPath);

            var store = new TabHibernationStore(tempRoot.FullName);
            using var coordinator = new TabHibernationCoordinator(
                store,
                windowSessionId: "win-1",
                idleThreshold: TimeSpan.FromMinutes(15),
                hotBackgroundTabLimit: 3,
                maxTabsPerSweep: 2);

            var count = await coordinator.SweepAsync(model.Tabs, model.VisiblePanes, now);
            Assert.Equal(2, count);

            // Visible and hot tabs remain untouched in RAM.
            for (var i = 0; i <= 3; i++)
            {
                Assert.False(tabs[i].IsHibernated);
                Assert.Equal(20, tabs[i].FileList.Entries.Count);
            }

            // Idle tabs are hibernated, cleared from RAM, and persisted on disk while preserving header metadata.
            Assert.True(tabs[4].IsHibernated);
            Assert.True(tabs[5].IsHibernated);
            Assert.Empty(tabs[4].FileList.Entries);
            Assert.Empty(tabs[5].FileList.Entries);
            Assert.Equal(folderRoot.FullName, tabs[5].FileList.CurrentPath);
            Assert.False(string.IsNullOrWhiteSpace(tabs[5].Title));
            Assert.True(File.Exists(store.GetSnapshotPath("win-1", tabs[5].Id)));

            // Wake tabs[5] and verify entries, selection, scroll state, and temp file deletion.
            var woken = await coordinator.WakeTabAsync(tabs[5]);
            Assert.True(woken);
            Assert.False(tabs[5].IsHibernated);
            Assert.Equal(20, tabs[5].FileList.Entries.Count);
            Assert.Equal(Path.Combine(folderRoot.FullName, "file-07.txt"), Assert.Single(tabs[5].FileList.SelectedEntries).FullPath);
            Assert.Equal(210, tabs[5].CachedListState?.OffsetY);
            Assert.False(File.Exists(store.GetSnapshotPath("win-1", tabs[5].Id)));

            // Discarding a hibernated tab deletes its snapshot immediately.
            Assert.True(File.Exists(store.GetSnapshotPath("win-1", tabs[4].Id)));
            coordinator.DiscardTab(tabs[4]);
            Assert.False(tabs[4].IsHibernated);
            Assert.False(File.Exists(store.GetSnapshotPath("win-1", tabs[4].Id)));

            foreach (var tab in tabs)
            {
                tab.Dispose();
                tab.FileList.Dispose();
            }
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task SpecialAndVirtualTabsAreExcludedFromHibernation()
    {
        var files = new FakeFileService("/tmp/fk-special-tabs");
        using var homeVm = CreateViewModel(files);
        homeVm.GoHome();
        Assert.True(homeVm.IsHomePage);
        Assert.False(homeVm.CanHibernate);

        using var settingsVm = CreateViewModel(files);
        await settingsVm.NavigateToAsync(VirtualPath.Settings);
        Assert.False(settingsVm.CanHibernate);

        using var gitVm = CreateViewModel(files);
        await gitVm.NavigateToAsync(VirtualPath.Git);
        Assert.False(gitVm.CanHibernate);
    }

    [Fact]
    public async Task StoreUsesPidInSessionIdProtectsLiveProcessesAndExpiresOnlyOldLegacyDirs()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-orphan-store-");
        try
        {
            var now = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
            var generatedId = TabHibernationStore.CreateWindowSessionId();
            Assert.StartsWith($"p{Environment.ProcessId}-", generatedId);
            Assert.True(TabHibernationStore.TryParseProcessId(generatedId, out var parsedPid));
            Assert.Equal(Environment.ProcessId, parsedPid);

            var store = new TabHibernationStore(
                tempRoot.FullName,
                isProcessAlive: pid => pid == 4242,
                utcNow: () => now,
                legacyOrphanMaxAge: TimeSpan.FromHours(24));
            var snap = new TabHibernationSnapshot(
                TabHibernationSnapshot.CurrentVersion, Guid.NewGuid(), "/tmp/a", "a",
                null, null, [], [], [], [], -1, now);

            var activeFile = await store.WriteAsync("p1000-active", snap);
            var liveOtherPidFile = await store.WriteAsync("p4242-other-process", snap);
            var deadPidFile = await store.WriteAsync("p999999-dead", snap);
            var recentLegacyFile = await store.WriteAsync("legacy-recent", snap);
            var expiredLegacyFile = await store.WriteAsync("legacy-expired", snap);
            Assert.NotNull(activeFile);
            Assert.NotNull(liveOtherPidFile);
            Assert.NotNull(deadPidFile);
            Assert.NotNull(recentLegacyFile);
            Assert.NotNull(expiredLegacyFile);

            var recentDir = Path.GetDirectoryName(recentLegacyFile)!;
            File.SetLastWriteTimeUtc(recentLegacyFile, now.AddHours(-2));
            Directory.SetLastWriteTimeUtc(recentDir, now.AddHours(-2));

            var expiredDir = Path.GetDirectoryName(expiredLegacyFile)!;
            File.SetLastWriteTimeUtc(expiredLegacyFile, now.AddHours(-30));
            Directory.SetLastWriteTimeUtc(expiredDir, now.AddHours(-30));

            store.CleanupOrphanedSessions(["p1000-active"]);

            Assert.True(File.Exists(activeFile));
            Assert.True(File.Exists(liveOtherPidFile));
            Assert.False(Directory.Exists(Path.Combine(tempRoot.FullName, "p999999-dead")));
            Assert.True(File.Exists(recentLegacyFile));
            Assert.False(Directory.Exists(expiredDir));
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task ColumnTabSurvivesHibernationWakeAndSubsequentColumnRefresh()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-col-hib-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-col-folder-");
        try
        {
            var subDir = Path.Combine(folderRoot.FullName, "sub");
            Directory.CreateDirectory(subDir);
            var files = new FakeFileService(folderRoot.FullName);
            files.Seed(new FileSystemEntry
            {
                FullPath = subDir,
                Name = "sub",
                IsDirectory = true,
                IconKey = "folder"
            });
            files.Seed(new FileSystemEntry
            {
                FullPath = Path.Combine(subDir, "inside.txt"),
                Name = "inside.txt"
            });

            using var vm = CreateViewModel(files);
            await vm.RefreshAsync();
            vm.SetViewMode(ViewMode.Column);
            await vm.OpenColumnForFolderAsync(0, Assert.Single(vm.Entries));
            Assert.Equal(2, vm.MillerColumns.Count);

            var tab = new ExplorerTabViewModel(vm);
            var store = new TabHibernationStore(tempRoot.FullName);
            using var coordinator = new TabHibernationCoordinator(store, windowSessionId: "p1-col");

            Assert.True(await coordinator.HibernateTabAsync(tab));
            Assert.True(tab.IsHibernated);
            Assert.Empty(vm.MillerColumns);

            Assert.True(await coordinator.WakeTabAsync(tab));
            Assert.False(tab.IsHibernated);
            Assert.Equal(2, vm.MillerColumns.Count);

            // Must not throw ObjectDisposedException on _columnRefreshGate after waking.
            await vm.RefreshOpenColumnBranchesAsync();
            Assert.Equal(2, vm.MillerColumns.Count);
            Assert.Equal("inside.txt", Assert.Single(vm.MillerColumns[1].Entries).Name);
            tab.Dispose();
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task HibernateTabAsyncAbortsAndDeletesSnapshotIfTabBecomesVisibleDuringWrite()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-hib-race-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-hib-race-dir-");
        try
        {
            var files = new FakeFileService(folderRoot.FullName);
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(folderRoot.FullName, "a.txt"), Name = "a.txt" });

            var model = new MainWindowViewModel(CreateViewModel(files));
            var tab = model.AddTab(CreateViewModel(files), select: false);
            await tab.FileList.NavigateToAsync(folderRoot.FullName);

            var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowWriteFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var store = new TabHibernationStore(tempRoot.FullName)
            {
                AfterWriteAsync = async (_, _) =>
                {
                    writeStarted.TrySetResult();
                    await allowWriteFinish.Task;
                }
            };
            using var coordinator = new TabHibernationCoordinator(store, windowSessionId: "p1-race");

            var isVisible = false;
            var hibernateTask = coordinator.HibernateTabAsync(tab, _ => isVisible);
            await writeStarted.Task;

            // Snapshot file is now on disk, and user switches back to this tab mid-write.
            Assert.True(File.Exists(store.GetSnapshotPath("p1-race", tab.Id)));
            isVisible = true;
            allowWriteFinish.SetResult();

            Assert.False(await hibernateTask);
            Assert.False(tab.IsHibernated);
            Assert.NotEmpty(tab.FileList.Entries);
            Assert.False(File.Exists(store.GetSnapshotPath("p1-race", tab.Id)));

            foreach (var t in model.Tabs)
            {
                t.Dispose();
                t.FileList.Dispose();
            }
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task SweepAsyncPreventsReentrancyDuringConcurrentWrite()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-sweep-reenter-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-sweep-reenter-dir-");
        try
        {
            var files = new FakeFileService(folderRoot.FullName);
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(folderRoot.FullName, "a.txt"), Name = "a.txt" });
            var model = new MainWindowViewModel(CreateViewModel(files));
            var now = DateTime.UtcNow;
            var idle = model.AddTab(CreateViewModel(files), select: false);
            await idle.FileList.NavigateToAsync(folderRoot.FullName);
            idle.LastActiveUtc = now.AddMinutes(-30);

            var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowWriteFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var store = new TabHibernationStore(tempRoot.FullName)
            {
                AfterWriteAsync = async (_, _) =>
                {
                    writeStarted.TrySetResult();
                    await allowWriteFinish.Task;
                }
            };
            using var coordinator = new TabHibernationCoordinator(
                store,
                windowSessionId: "p1-reenter",
                idleThreshold: TimeSpan.FromMinutes(15),
                hotBackgroundTabLimit: 0,
                maxTabsPerSweep: 1);

            var firstSweep = coordinator.SweepAsync(model.Tabs, model.VisiblePanes, now);
            await writeStarted.Task;

            var secondSweep = await coordinator.SweepAsync(model.Tabs, model.VisiblePanes, now);
            Assert.Equal(0, secondSweep);

            allowWriteFinish.SetResult();
            Assert.Equal(1, await firstSweep);

            foreach (var t in model.Tabs)
            {
                t.Dispose();
                t.FileList.Dispose();
            }
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task WakeFromHibernationDoesNotOverwriteNewDirectoryIfUserNavigatedMidWake()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-wake-race-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-wake-race-dir-");
        try
        {
            var dirA = Path.Combine(folderRoot.FullName, "dirA");
            var dirB = Path.Combine(folderRoot.FullName, "dirB");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            var gateA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockA = false;

            var files = new FakeFileService(folderRoot.FullName)
            {
                BeforeEnumerate = async (path, ct) =>
                {
                    if (blockA && path == dirA)
                    {
                        startedA.TrySetResult();
                        await gateA.Task.WaitAsync(ct);
                    }
                }
            };
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(dirA, "old-a.txt"), Name = "old-a.txt" });
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(dirB, "new-b.txt"), Name = "new-b.txt" });

            using var vm = CreateViewModel(files);
            await vm.NavigateToAsync(dirA);
            vm.SetSelection([Assert.Single(vm.Entries)]);
            using var tab = new ExplorerTabViewModel(vm);

            var store = new TabHibernationStore(tempRoot.FullName);
            using var coordinator = new TabHibernationCoordinator(store, windowSessionId: "p1-wakerace");
            Assert.True(await coordinator.HibernateTabAsync(tab));

            blockA = true;
            var wakeTask = coordinator.WakeTabAsync(tab);
            await startedA.Task;

            // User navigates away to dirB before dirA enumeration completes.
            await vm.NavigateToAsync(dirB);
            gateA.TrySetResult();
            Assert.False(await wakeTask);

            Assert.Equal(dirB, vm.CurrentPath);
            Assert.Equal("new-b.txt", Assert.Single(vm.Entries).Name);
            Assert.Empty(vm.SelectedEntries);
            Assert.False(File.Exists(store.GetSnapshotPath(coordinator.WindowSessionId, tab.Id)));
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task HibernationPreservesHomePageHistorySoBackReturnsHome()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-home-hist-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-home-hist-dir-");
        try
        {
            var files = new FakeFileService(folderRoot.FullName);
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(folderRoot.FullName, "file.txt"), Name = "file.txt" });

            using var vm = CreateViewModel(files);
            vm.GoHome();
            Assert.True(vm.IsHomePage);
            await vm.NavigateToAsync(folderRoot.FullName);
            Assert.True(vm.CanGoBack);

            using var tab = new ExplorerTabViewModel(vm);
            var store = new TabHibernationStore(tempRoot.FullName);
            using var coordinator = new TabHibernationCoordinator(store, windowSessionId: "p1-homehist");

            Assert.True(await coordinator.HibernateTabAsync(tab));
            var writtenSnapshot = await store.ReadAsync("p1-homehist", tab.Id);
            Assert.NotNull(writtenSnapshot);
            Assert.True(writtenSnapshot.History.First().IsHomePage);

            Assert.True(await coordinator.WakeTabAsync(tab));
            Assert.True(vm.CanGoBack);
            await vm.NavigateBackAsync();
            Assert.True(vm.IsHomePage);

            // Backward-compatible deserialization when IsHomePage is omitted defaults to false (including AOT JsonTypeInfo).
            const string legacyJson = """{"Path":"/tmp/a","SelectedEntryPath":null,"SelectedEntryViewportY":null,"SelectedEntryScrollOffsetY":null}""";
            var legacyItem = JsonSerializer.Deserialize(legacyJson, MacExplorer.Serialization.AppJsonContext.Default.TabHibernationHistoryItem);
            Assert.NotNull(legacyItem);
            Assert.False(legacyItem.IsHomePage);
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task EnterHibernationClearsSortFilterBackingEntriesAndIgnoresSortChangesWhileHibernated()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-hib-sort-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-hib-sort-dir-");
        try
        {
            var files = new FakeFileService(folderRoot.FullName);
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(folderRoot.FullName, "a.txt"), Name = "a.txt" });
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(folderRoot.FullName, "b.txt"), Name = "b.txt" });

            using var vm = CreateViewModel(files);
            vm.GroupField = GroupField.Type;
            await vm.NavigateToAsync(folderRoot.FullName);
            Assert.Equal(2, vm.Entries.Count);
            Assert.NotEmpty(vm.Groups);

            var sortFilterField = typeof(FileListViewModel).GetField("_sortFilter", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var sortFilter = (SortFilterViewModel)sortFilterField.GetValue(vm)!;
            Assert.Equal(2, sortFilter.RawEntryCount);

            using var tab = new ExplorerTabViewModel(vm);
            var store = new TabHibernationStore(tempRoot.FullName);
            using var coordinator = new TabHibernationCoordinator(store, windowSessionId: "p1-sortclear");

            Assert.True(await coordinator.HibernateTabAsync(tab));
            Assert.Empty(vm.Entries);
            Assert.Empty(vm.Groups);
            Assert.Equal(0, sortFilter.RawEntryCount);

            // Sort/group changes while hibernated must not repopulate Entries.
            sortFilter.SortAscending = !sortFilter.SortAscending;
            Assert.Empty(vm.Entries);
            Assert.Empty(vm.Groups);

            Assert.True(await coordinator.WakeTabAsync(tab));
            Assert.Equal(2, vm.Entries.Count);
            Assert.Equal(2, sortFilter.RawEntryCount);
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task DirectNavigationOnHibernatedTabClearsHibernatedStateWithoutReverting()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-hib-directnav-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-hib-directnav-dir-");
        try
        {
            var dirA = Path.Combine(folderRoot.FullName, "dirA");
            var dirB = Path.Combine(folderRoot.FullName, "dirB");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            var files = new FakeFileService(folderRoot.FullName);
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(dirA, "a.txt"), Name = "a.txt" });
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(dirB, "b.txt"), Name = "b.txt" });

            using var vm = CreateViewModel(files);
            await vm.NavigateToAsync(dirA);
            using var tab = new ExplorerTabViewModel(vm);

            var store = new TabHibernationStore(tempRoot.FullName);
            using var coordinator = new TabHibernationCoordinator(store, windowSessionId: "p1-directnav");
            Assert.True(await coordinator.HibernateTabAsync(tab));
            Assert.True(vm.IsHibernated);

            // Navigating directly clears hibernated state and prevents stale snapshot overwrite.
            await vm.NavigateToAsync(dirB);
            Assert.False(vm.IsHibernated);
            Assert.Equal(dirB, vm.CurrentPath);
            Assert.Equal("b.txt", Assert.Single(vm.Entries).Name);

            Assert.False(await coordinator.WakeTabAsync(tab));
            Assert.Equal(dirB, vm.CurrentPath);
            Assert.Equal("b.txt", Assert.Single(vm.Entries).Name);
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }

    [Fact]
    public void TabHibernationStoreRejectsTraversalSessionIdsAndCleansUnregisteredSamePidOrphans()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-hib-store-");
        try
        {
            var store = new TabHibernationStore(tempRoot.FullName);
            Assert.Throws<ArgumentException>(() => store.GetSnapshotPath("../escape", Guid.NewGuid()));
            Assert.Throws<ArgumentException>(() => store.GetSnapshotPath("a/b", Guid.NewGuid()));

            var activeId = $"p{Environment.ProcessId}-active";
            var orphanSamePidId = $"p{Environment.ProcessId}-orphan";
            store.RegisterWindowSession(activeId);
            Directory.CreateDirectory(Path.Combine(tempRoot.FullName, activeId));
            Directory.CreateDirectory(Path.Combine(tempRoot.FullName, orphanSamePidId));

            store.CleanupOrphanedSessions();
            Assert.True(Directory.Exists(Path.Combine(tempRoot.FullName, activeId)));
            Assert.False(Directory.Exists(Path.Combine(tempRoot.FullName, orphanSamePidId)));
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task GoHomeRefreshAndHistoryNavigationClearHibernationStateAndSyncTabFlag()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-hib-actions-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-hib-actions-dir-");
        try
        {
            var dirA = Path.Combine(folderRoot.FullName, "dirA");
            var dirB = Path.Combine(folderRoot.FullName, "dirB");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            var files = new FakeFileService(folderRoot.FullName);
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(dirA, "a.txt"), Name = "a.txt" });
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(dirB, "b.txt"), Name = "b.txt" });

            var store = new TabHibernationStore(tempRoot.FullName);
            using var coordinator = new TabHibernationCoordinator(store, windowSessionId: "p1-actions");

            // 1) GoHome clears hibernation state on both FileListViewModel and ExplorerTabViewModel.
            using (var vm = CreateViewModel(files))
            using (var tab = new ExplorerTabViewModel(vm))
            {
                await vm.NavigateToAsync(dirA);
                Assert.True(await coordinator.HibernateTabAsync(tab));
                Assert.True(vm.IsHibernated);
                Assert.True(tab.IsHibernated);

                vm.GoHome();
                Assert.False(vm.IsHibernated);
                Assert.False(tab.IsHibernated);
                Assert.True(vm.IsHomePage);
            }

            // 2) RefreshAsync clears hibernation state and reloads entries.
            using (var vm = CreateViewModel(files))
            using (var tab = new ExplorerTabViewModel(vm))
            {
                await vm.NavigateToAsync(dirA);
                Assert.True(await coordinator.HibernateTabAsync(tab));
                await vm.RefreshAsync();
                Assert.False(vm.IsHibernated);
                Assert.False(tab.IsHibernated);
                Assert.Single(vm.Entries);
            }

            // 3) History GoBack clears hibernation state and keeps sort/filter reactive.
            using (var vm = CreateViewModel(files))
            using (var tab = new ExplorerTabViewModel(vm))
            {
                await vm.NavigateToAsync(dirA);
                await vm.NavigateToAsync(dirB);
                Assert.True(await coordinator.HibernateTabAsync(tab));

                await vm.NavigateBackAsync();
                Assert.False(vm.IsHibernated);
                Assert.False(tab.IsHibernated);
                Assert.Equal(dirA, vm.CurrentPath);
                Assert.Equal("a.txt", Assert.Single(vm.Entries).Name);
            }
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task HibernateTabAsyncAbortsWhenPathOrLastActiveChangesDuringWrite()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-hib-toctou-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-hib-toctou-dir-");
        try
        {
            var dirA = Path.Combine(folderRoot.FullName, "dirA");
            var dirB = Path.Combine(folderRoot.FullName, "dirB");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            var files = new FakeFileService(folderRoot.FullName);
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(dirA, "a.txt"), Name = "a.txt" });
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(dirB, "b.txt"), Name = "b.txt" });

            using var vm = CreateViewModel(files);
            await vm.NavigateToAsync(dirA);
            using var tab = new ExplorerTabViewModel(vm);

            var store = new TabHibernationStore(tempRoot.FullName)
            {
                AfterWriteAsync = async (_, _) =>
                {
                    tab.LastActiveUtc = tab.LastActiveUtc.AddSeconds(5);
                    await vm.NavigateToAsync(dirB);
                }
            };
            using var coordinator = new TabHibernationCoordinator(store, windowSessionId: "p1-toctou");

            Assert.False(await coordinator.HibernateTabAsync(tab));
            Assert.False(tab.IsHibernated);
            Assert.False(vm.IsHibernated);
            Assert.Equal(dirB, vm.CurrentPath);
            Assert.False(File.Exists(store.GetSnapshotPath(coordinator.WindowSessionId, tab.Id)));
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task FileListViewHidesEmptyStateWhileHibernatedAndSlotReuseResetsOffsetAndFocus()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-hib-view-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-hib-view-dir-");
        try
        {
            var dirA = Path.Combine(folderRoot.FullName, "dirA");
            var dirB = Path.Combine(folderRoot.FullName, "dirB");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            var files = new FakeFileService(folderRoot.FullName);
            for (var i = 0; i < 60; i++)
            {
                files.Seed(new FileSystemEntry { FullPath = Path.Combine(dirA, $"a-{i:D2}.txt"), Name = $"a-{i:D2}.txt" });
                files.Seed(new FileSystemEntry { FullPath = Path.Combine(dirB, $"b-{i:D2}.txt"), Name = $"b-{i:D2}.txt" });
            }

            using var vmA = CreateViewModel(files);
            using var vmB = CreateViewModel(files);
            await vmA.NavigateToAsync(dirA);
            await vmB.NavigateToAsync(dirB);
            using var tabA = new ExplorerTabViewModel(vmA);

            var store = new TabHibernationStore(tempRoot.FullName);
            using var coordinator = new TabHibernationCoordinator(store, windowSessionId: "p1-view");

            using var theme = new FastListTestTheme();
            var view = new FileListView { DataContext = vmA };
            var window = new Window { Width = 800, Height = 300, Content = view };
            try
            {
                window.Show();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var fastList = view.GetVisualDescendants().OfType<FastFileList>().Single();
                var emptyState = view.FindControl<StackPanel>("EmptyState")!;
                fastList.ScrollToOffset(320);
                fastList.KeyboardFocusPath = Path.Combine(dirA, "a-10.txt");
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.True(fastList.Offset.Y > 0);

                // Reusing the FileListView slot for vmB must clear prior scroll offset and keyboard focus path.
                view.DataContext = vmB;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, fastList.Offset.Y);
                Assert.Equal(0, fastList.Offset.X);
                Assert.Null(fastList.KeyboardFocusPath);

                // Switching to a hibernated tab with cleared Entries must NOT show the empty-folder placeholder.
                Assert.True(await coordinator.HibernateTabAsync(tabA));
                view.DataContext = vmA;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(vmA.Entries);
                Assert.False(emptyState.IsVisible);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task RejectedNavigationOnHibernatedTabPreservesSnapshotAndWakesCleanly()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-hib-reject-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-hib-reject-dir-");
        try
        {
            var files = new FakeFileService(folderRoot.FullName);
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(folderRoot.FullName, "keep.txt"), Name = "keep.txt" });

            using var vm = CreateViewModel(files, browseOnly: true);
            await vm.NavigateToAsync(folderRoot.FullName);
            vm.SetSelection([vm.Entries[0]]);
            using var tab = new ExplorerTabViewModel(vm);

            var store = new TabHibernationStore(tempRoot.FullName);
            using var coordinator = new TabHibernationCoordinator(store, windowSessionId: "p1-reject");

            Assert.True(await coordinator.HibernateTabAsync(tab));
            Assert.True(tab.IsHibernated);
            Assert.Empty(vm.Entries);

            // BrowseOnly rejects non-qualified virtual destinations early; hibernation and snapshot must survive.
            await vm.NavigateToAsync(VirtualPath.Settings);
            Assert.True(vm.IsHibernated);
            Assert.True(tab.IsHibernated);
            Assert.True(File.Exists(store.GetSnapshotPath("p1-reject", tab.Id)));

            Assert.True(await coordinator.WakeTabAsync(tab));
            Assert.False(tab.IsHibernated);
            Assert.Single(vm.Entries);
            Assert.Single(vm.SelectedEntries);
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task HibernationSnapshotPreservesSplitSidebarOpenState()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fk-hib-sidebar-");
        var folderRoot = Directory.CreateTempSubdirectory("fk-hib-sidebar-dir-");
        try
        {
            var files = new FakeFileService(folderRoot.FullName);
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(folderRoot.FullName, "doc.txt"), Name = "doc.txt" });

            using var vm = CreateViewModel(files);
            await vm.NavigateToAsync(folderRoot.FullName);
            using var tab = new ExplorerTabViewModel(vm) { IsSplitSidebarOpen = true };

            var store = new TabHibernationStore(tempRoot.FullName);
            using var coordinator = new TabHibernationCoordinator(store, windowSessionId: "p1-sidebar");

            Assert.True(await coordinator.HibernateTabAsync(tab));
            Assert.True(tab.IsHibernated);

            // Clear the in-memory flag to verify wake restores it from the persisted snapshot.
            tab.IsSplitSidebarOpen = false;
            Assert.True(await coordinator.WakeTabAsync(tab));
            Assert.False(tab.IsHibernated);
            Assert.True(tab.IsSplitSidebarOpen);
        }
        finally
        {
            if (tempRoot.Exists) tempRoot.Delete(true);
            if (folderRoot.Exists) folderRoot.Delete(true);
        }
    }
}
