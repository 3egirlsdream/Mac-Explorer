using MacExplorer.Indexing;
using MacExplorer.Services.Impl;
using MacExplorer.Tests;
using MacExplorer.Services.Search;
using P = MacExplorer.Platforms.Shared.NtfsIndexProtocol;
using C = MacExplorer.Services.Search.CompactNameIndex;
using Xunit;

namespace MacExplorer.UnitTests;

public sealed class SearchIndexRegressionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mx-index-").FullName;
    private readonly SearchOptions _options = new(false, false, false, true);
    private const uint Folder = (uint)FileAttributes.Directory;
    private sealed class Initials : IPinyinInitials
    {
        public string GetInitials(string name) => "bg";
    }
    private sealed class Changes : ISearchChangeSource
    {
        public Action<SearchChange>? Emit;
        public int Active;
        public IDisposable Watch(string root, ulong sinceEventId, Action<SearchChange> onChange, bool fullScanFollows)
        {
            Emit = onChange;
            Interlocked.Increment(ref Active);
            return new Handle(this);
        }
        private sealed class Handle(Changes owner) : IDisposable
        {
            public void Dispose() => Interlocked.Decrement(ref owner.Active);
        }
    }

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void ExactAfterManyPrefixesWins()
    {
        var builder = new C.StreamingMftBuilder(_dir);
        for (int i = 0; i < 20000; i++) builder.AddRecord((ulong)i + 10, 5, 0, $"target-{20000-i:D5}");
        builder.AddRecord(30000, 5, 0, "target");
        using var index = new C();
        index.SetSnapshot(builder.Finish(1, 2, 3));
        Assert.Equal(["target", "target-00001"], index.Search(_dir, SearchQuery.Parse("target"), _options, 2).Select(x => x.Name));
    }

    [Fact]
    public void MappedKeysSupportOffsetRunsAndGapsAcrossWordBoundaries()
    {
        foreach (var stride in new[] { 1, 3, 131 })
        {
            var builder = new C.StreamingMftBuilder(_dir, new Initials());
            for (int i = 1; i <= 1100; i++)
            {
                var name = i >= 63 && (i - 63) % stride == 0 ? $"报告{i:D4}" : $"doc{i:D4}";
                builder.AddRecord((ulong)i + 10, 5, 0, name);
            }
            var file = Path.Combine(_dir, $"{stride}.mxi");
            C.SaveSnapshot(file, builder.Finish(1, 2, 3));
            using var index = new C();
            index.SetSnapshot(C.TryLoadMappedSnapshot(file)!);
            var expected = Enumerable.Range(63, 1038).Where(i => (i - 63) % stride == 0)
                .Select(i => $"报告{i:D4}").ToArray();
            foreach (string term in new[] { "报告", "bg" })
                Assert.Equal(expected, index.Search(_dir, SearchQuery.Parse(term), _options, 1100).Select(x => x.Name));
        }
    }

    [Fact]
    public void MappedRenameAcrossBatchesPreservesLateParentAndPinyin()
    {
        var builder = new C.StreamingMftBuilder(_dir, new Initials());
        builder.AddRecord(10, 11, 0, "报告.txt");
        builder.AddRecord(11, 5, Folder, "old");
        builder.AddRecord(12, 5, Folder, ".private");
        var file = Path.Combine(_dir, "test.mxi");
        C.SaveSnapshot(file, builder.Finish(1, 2, 3));
        using var index = new C();
        index.SetSnapshot(C.TryLoadMappedSnapshot(file)!);
        index.ApplyUsnChanges([new(11, 5, "old", Folder, P.ReasonRenamedOldName, 0)], 4);
        index.ApplyUsnChanges([new(11, 12, "new", Folder, P.ReasonRenamedNewName, 0)], 5);
        Assert.True(index.SaveSnapshot(file));
        var scope = Path.Combine(_dir, ".private", "new");
        Assert.Equal(Path.Combine(scope, "报告.txt"), Assert.Single(index.Search(scope, SearchQuery.Parse("bg"), _options, 5)).Path);
        Assert.Empty(index.Search(_dir, SearchQuery.Parse("报告"), new(true, true, true, false), 5));
        index.SetSnapshot(C.CompactSnapshot(index.Current!));
        Assert.Single(index.Search(scope, SearchQuery.Parse("报告"), _options, 5));
        File.WriteAllBytes(file, File.ReadAllBytes(file)[..^1]);
        Assert.Null(C.TryLoadMappedSnapshot(file));
    }

    [Fact]
    public async Task ParentFirstRefreshAndChangedHiddenPolicySurviveReload()
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, "data")).FullName;
        Assert.True(MxiIndexPolicy.IsWithin(root, Path.GetPathRoot(root)!));
        var hidden = Directory.CreateDirectory(Path.Combine(root, ".hidden")).FullName;
        File.WriteAllText(Path.Combine(hidden, "inside.txt"), "abc");
        var changes = new Changes();
        using var store = new MxiFileIndexStore(new(), null, changes, _dir);
        await store.EnsureRootReadyAsync(root, false);
        await store.EnsureRootReadyAsync(root, true);
        Assert.Single(await store.QueryAsync(root, SearchQuery.Parse("inside"), _options, 5));
        var sub = Directory.CreateDirectory(Path.Combine(root, "new")).FullName;
        var deep = Directory.CreateDirectory(Path.Combine(sub, "deep")).FullName;
        File.WriteAllText(Path.Combine(deep, "fresh.txt"), "abc");
        changes.Emit!(new(sub, true, false, 11, Kind: SearchChangeKind.Created));
        await store.RefreshRootsAsync([root], true, false);
        Assert.Single(await store.QueryAsync(root, SearchQuery.Parse("fresh"), _options, 5));
        var moved = Path.Combine(root, "moved");
        Directory.Move(sub, moved);
        changes.Emit!(new(sub, true, false, 12, Kind: SearchChangeKind.Renamed));
        changes.Emit!(new(moved, true, false, 13, Kind: SearchChangeKind.Renamed));
        await store.RefreshRootsAsync([root], true, true);
        await store.EnsureRootReadyAsync(root, true);
        Assert.Equal(Path.Combine(moved, "deep", "fresh.txt"), Assert.Single(await store.QueryAsync(root, SearchQuery.Parse("fresh"), _options, 5)).Path);
        Directory.Delete(moved, true);
        changes.Emit!(new(root, true, true, 14));
        await store.RefreshRootsAsync([root], true, false);
        Assert.Empty(await store.QueryAsync(root, SearchQuery.Parse("fresh"), _options, 5));
    }

    [Fact]
    public async Task LastCancelledWaiterReleasesBuildAndWatcher()
    {
        var changes = new Changes();
        using var store = new MxiFileIndexStore(new(), null, changes, _dir);
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.ProgressChanged += () => { if (store.IsBuildingAny) { entered.TrySetResult(); gate.Wait(5000); } };
        using var cts = new CancellationTokenSource();
        var task = store.EnsureRootReadyAsync(_dir, false, cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        store.ReleaseInMemoryCache(false);
        gate.Set();
        for (int i = 0; i < 100 && (store.IsBuildingAny || changes.Active != 0); i++) await Task.Delay(20);
        Assert.False(store.HasReadyIndex(_dir));
        Assert.False(store.HasSnapshotOnDisk(_dir));
        Assert.Equal(0, changes.Active);
    }

    [Fact]
    public async Task FiftySessionsReleaseEveryWatcherAndAllowImmediateReopen()
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, "root")).FullName;
        File.WriteAllText(Path.Combine(root, "report.txt"), "test");
        var changes = new Changes();
        using var store = new MxiFileIndexStore(new(), null, changes, _dir);
        using var sessions = new SearchMemoryCoordinator(releaseDelay: TimeSpan.Zero, mxiStore: store);
        for (int i = 0; i < 50; i++)
        {
            using (sessions.AcquireSession(root, false))
            {
                using (sessions.AcquireSession(root, false))
                    Assert.True(await store.EnsureRootReadyAsync(root, false));
                Assert.Equal(1, changes.Active);
                Assert.Single(await store.QueryAsync(root, SearchQuery.Parse("report"), _options, 1));
            }
            Assert.Equal(0, changes.Active);
            Assert.False(store.HasReadyIndex(root));
        }
    }

    [Fact]
    public async Task StopDuringPolicyRebuildPreservesPreviousSnapshot()
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, "root")).FullName;
        using var store = new MxiFileIndexStore(new(), null, new Changes(), _dir);
        Assert.True(await store.EnsureRootReadyAsync(root, false));
        store.ReleaseInMemoryCache(false);
        var path = store.GetSnapshotPath(root);
        var previous = File.ReadAllBytes(path);
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.ProgressChanged += () => { if (store.IsBuildingAny) { entered.TrySetResult(); gate.Wait(5000); } };
        var task = store.RefreshRootsAsync([root], true, true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.StopIndexing();
        gate.Set();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(previous, File.ReadAllBytes(path));
    }

    [Fact]
    public void FailedPublicationDoesNotInvalidateLiveMapping()
    {
        var path = Path.Combine(_dir, "snapshot.mxi");
        File.WriteAllText(Path.Combine(_dir, "report.txt"), "data");
        using var index = new C();
        index.SetSnapshot(C.Build(_dir, new()));
        Assert.True(index.SaveSnapshot(path));
        var usage = index.GetMemoryUsage();
        Assert.Equal(new FileInfo(path).Length, usage.MappedBytes);
        Assert.True(usage.EstimatedManagedBytes > 0);
        Assert.True(usage.PeakBuildBatchBytes > 0);
        Assert.ThrowsAny<IOException>(() => index.SaveSnapshot(_dir));
        Assert.Single(index.Search(_dir, SearchQuery.Parse("report"), _options, 1));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => index.SaveSnapshot(path, cancelled.Token));
        Assert.Single(index.Search(_dir, SearchQuery.Parse("report"), _options, 1));
        File.WriteAllBytes(path + ".invalid", File.ReadAllBytes(path)[..^1]);
        Assert.Null(C.TryLoadMappedSnapshot(path + ".invalid"));
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, true, true)]
    public async Task LastWindowRespectsScopeAndExplicitRefresh(bool automatic, bool configured, bool manual, bool completes)
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, "root")).FullName;
        var settings = new InMemorySettingsService();
        SearchIndexSettings.SetEnabled(settings, automatic);
        SearchIndexSettings.SetScope(settings, StartupIndexScope.Custom);
        var scope = new GlobalSearchScopeService(settings);
        if (configured) scope.SetCustomFolders([root]);
        var changes = new Changes();
        using var store = new MxiFileIndexStore(new(), null, changes, _dir, settings, scope);
        using var sessions = new SearchMemoryCoordinator(releaseDelay: TimeSpan.Zero, mxiStore: store);
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.ProgressChanged += () => { if (store.IsBuildingAny) { entered.TrySetResult(); gate.Wait(5000); } };
        Task task;
        using (sessions.AcquireSession(root, false))
        {
            task = manual ? store.RefreshRootsAsync([root], false, true) : store.EnsureRootReadyAsync(root, false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        gate.Set();
        if (completes) await task;
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(completes, store.HasSnapshotOnDisk(root));
        Assert.False(store.HasReadyIndex(root));
        Assert.Equal(0, changes.Active);
    }

    [Fact]
    public async Task NestedFileOnlyNotificationAndOverflowReconcileMissingParents()
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, "root")).FullName;
        var changes = new Changes();
        var config = new IndexConfiguration { PendingLimit = 1, EventMergeDelay = TimeSpan.FromMilliseconds(10) };
        using var store = new MxiFileIndexStore(config, null, changes, _dir);
        Assert.True(await store.EnsureRootReadyAsync(root, false));
        string Write(string branch)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, branch, "nested"));
            var path = Path.Combine(folder.FullName, "leaf.txt");
            File.WriteAllText(path, "data");
            return path;
        }
        changes.Emit!(new(Write("one"), false, false, 100, Kind: SearchChangeKind.Created));
        await store.RefreshRootsAsync([root], false, false);
        Assert.Single(await store.QueryAsync(root, SearchQuery.Parse("leaf"), _options, 5));
        changes.Emit!(new(Write("two"), false, false, 101, Kind: SearchChangeKind.Created));
        changes.Emit!(new(Write("three"), false, false, 102, Kind: SearchChangeKind.Created));
        await store.RefreshRootsAsync([root], false, false);
        Assert.Equal(3, (await store.QueryAsync(root, SearchQuery.Parse("leaf"), _options, 5)).Count);
    }

    [Fact]
    public void RenameIntoUnindexedParentMarksTreeDeletedAndAdvancesCheckpoint()
    {
        var builder = new C.StreamingMftBuilder(_dir);
        builder.AddRecord(10, 5, Folder, "author");
        builder.AddRecord(11, 10, 0, "paper.txt");
        using var index = new C();
        index.SetSnapshot(builder.Finish(1, 1, 42));
        // Moving into excluded/unindexed parents (e.g. $Recycle.Bin, .git, node_modules) must not force full MFT rebuild.
        index.ApplyUsnChanges([new(10, 99, "unresolved", Folder, P.ReasonRenamedNewName, 0)], 43);
        Assert.Equal(43UL, index.Current!.Checkpoint);
        Assert.Empty(index.Search(_dir, SearchQuery.Parse("paper"), _options, 1));
    }

    [Fact]
    public void CyclicRenameMustNotRemoveOriginalTreeOrAdvanceCheckpoint()
    {
        var builder = new C.StreamingMftBuilder(_dir);
        builder.AddRecord(10, 5, Folder, "author");
        builder.AddRecord(11, 10, Folder, "nested");
        builder.AddRecord(12, 11, 0, "paper.txt");
        using var index = new C();
        index.SetSnapshot(builder.Finish(1, 1, 42));
        Assert.Throws<InvalidDataException>(() => index.ApplyUsnChanges(
            [new(10, 11, "author", Folder, P.ReasonRenamedNewName, 0)], 43));
        Assert.Equal(42UL, index.Current!.Checkpoint);
        Assert.Single(index.Search(_dir, SearchQuery.Parse("paper"), _options, 1));
    }
}
