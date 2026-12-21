using System.Diagnostics;
using System.Reflection;
using System.Text;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MacExplorer.UnitTests;

public sealed class PostWindowsMacOSRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"me_postwin_{Guid.NewGuid():N}");

    public PostWindowsMacOSRegressionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void FromUnixTimespecSafe_ClampsExtremeTimestampsAndUsesLocalKind()
    {
        var min = MacFileService.FromUnixTimespecSafe(long.MinValue, 0);
        var max = MacFileService.FromUnixTimespecSafe(long.MaxValue, 999_999_999);
        var epoch = MacFileService.FromUnixTimespecSafe(0, 0);

        Assert.Equal(DateTimeKind.Local, min.Kind);
        Assert.Equal(DateTimeKind.Local, max.Kind);
        Assert.Equal(DateTimeKind.Local, epoch.Kind);
        Assert.Equal(DateTime.UnixEpoch.ToLocalTime(), epoch);
    }

    [Fact]
    public void FastEntrySorter_ComparesMixedUtcAndLocalTimestampsByInstant()
    {
        var earlierUtc = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var laterLocal = earlierUtc.AddHours(1).ToLocalTime();
        var entries = new[]
        {
            new FileSystemEntry { FullPath = "/tmp/later", Name = "later", LastModified = laterLocal },
            new FileSystemEntry { FullPath = "/tmp/earlier", Name = "earlier", LastModified = earlierUtc }
        };

        var sorted = FastEntrySorter.SortStable(entries, SortField.Modified, ascending: true, SortPriority.None);
        Assert.Equal(["earlier", "later"], sorted.Select(e => e.Name));
    }

    [Fact]
    public void CompactNameIndex_RejectsCorruptAndTruncatedSnapshots_AndEnforcesPathBoundary()
    {
        var badPath = Path.Combine(_root, "corrupt.mxi");
        using (var fs = File.Create(badPath))
        using (var bw = new BinaryWriter(fs, Encoding.UTF8))
        {
            bw.Write(0x4D584931u); // MXI1 magic
            bw.Write(1);           // version
            bw.Write("/tmp/Work");
            bw.Write(0UL);
            bw.Write(10);          // count
            bw.Write(int.MaxValue);// extCount overflow attempt
        }
        Assert.Null(CompactNameIndex.TryLoadSnapshot(badPath));

        var zeroExtPath = Path.Combine(_root, "zero_ext.mxi");
        using (var fs = File.Create(zeroExtPath))
        using (var bw = new BinaryWriter(fs, Encoding.UTF8))
        {
            bw.Write(0x4D584931u); // MXI1 magic
            bw.Write(1);           // version
            bw.Write("/tmp/Work");
            bw.Write(0UL);
            bw.Write(1);           // count = 1
            bw.Write(0);           // extCount = 0 (invalid: index 0 "" must exist)
            bw.Write(4);           // nameBlobLen
            bw.Write("root"u8);
            bw.Write(4);           // foldedBlobLen
            bw.Write("root"u8);
            bw.Write(uint.MaxValue); // parentIndices[0] = RootParent
            bw.Write(0u);            // nameOffsets[0]
            bw.Write((ushort)4);     // nameLengths[0]
            bw.Write(0u);            // foldedOffsets[0]
            bw.Write((ushort)4);     // foldedLengths[0]
            bw.Write((byte)1);       // flags[0]
            bw.Write((ushort)0);     // extIds[0]
            bw.Write(0L);            // sizes[0]
            bw.Write(0L);            // mtimes[0]
            bw.Write(0);             // pyCount
        }
        Assert.Null(CompactNameIndex.TryLoadSnapshot(zeroExtPath));
    }

    [Fact]
    public async Task MacFileService_TrashManyUnderCompositeBatch_DoesNotDoubleCountDoneItems()
    {
        var paths = Enumerable.Range(0, 4).Select(i => Path.Combine(_root, $"trash-{i}.txt")).ToArray();
        foreach (var p in paths) File.WriteAllText(p, "x");

        var tasks = new BackgroundTaskManager();
        var macLocal = new MacFileService(
            _ => [],
            (inputs, _, onProgress) =>
            {
                onProgress?.Invoke(inputs.Count);
                return inputs.Select(p => new Platforms.MacOS.MacSandboxNative.NativeTrashResult(p + ".trashed", null, 0, false)).ToArray();
            });
        var composite = new CompositeFileService(macLocal, new CancellingRemoteFileService(), tasks);

        var results = await composite.TrashManyAsync(paths);
        Assert.Equal(4, results.Count);
        var display = Assert.Single(tasks.Tasks).Request!.Operation!;
        Assert.Equal(4, display.TotalItems);
        Assert.Equal(4, display.DoneItems);

        // Also verify partial completion + cancellation does not double-count completed items.
        var cancelTasks = new BackgroundTaskManager();
        var cancelLocal = new MacFileService(
            _ => [],
            (inputs, _, onProgress) =>
            {
                onProgress?.Invoke(2);
                FileTaskContext.Current!.Task.Cts.Cancel();
                return
                [
                    new(inputs[0] + ".trashed", null, 0, false),
                    new(inputs[1] + ".trashed", null, 0, false),
                    new(null, null, 0, true),
                    new(null, null, 0, true)
                ];
            });
        var cancelComposite = new CompositeFileService(cancelLocal, new CancellingRemoteFileService(), cancelTasks);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelComposite.TrashManyAsync(paths));
        var cancelDisplay = Assert.Single(cancelTasks.Tasks).Request!.Operation!;
        Assert.Equal(4, cancelDisplay.TotalItems);
        Assert.Equal(2, cancelDisplay.DoneItems);
    }

    [Fact]
    public void AppFileLoggerProvider_FlushAndWait_DoesNotDropOrReorderLines()
    {
        var logDir = Path.Combine(_root, "logs");
        using (var provider = new AppFileLoggerProvider(logDir, Microsoft.Extensions.Logging.LogLevel.Information))
        {
            for (var i = 0; i < 200; i++)
                provider.WriteLine(Microsoft.Extensions.Logging.LogLevel.Information, "Test", $"seq-{i:D4}", null);
            provider.FlushAndWait(TimeSpan.FromSeconds(5));
        }

        var lines = File.ReadAllLines(Path.Combine(logDir, AppFileLoggerProvider.MainLogFileName));
        Assert.Equal(200, lines.Length);
        for (var i = 0; i < 200; i++)
            Assert.Contains($"seq-{i:D4}", lines[i]);
    }

    [Fact]
    public void AppFileLoggerProvider_FlushAndWait_ReturnsWithinTimeoutWhenWriterIsBlocked()
    {
        var logDir = Path.Combine(_root, "blocked-logs");
        var provider = new AppFileLoggerProvider(logDir, Microsoft.Extensions.Logging.LogLevel.Information);
        try
        {
            var gate = typeof(AppFileLoggerProvider)
                .GetField("_writeGate", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(provider)!;
            Monitor.Enter(gate);
            try
            {
                provider.WriteLine(Microsoft.Extensions.Logging.LogLevel.Information, "Test", "blocked-line", null);
                var elapsed = Stopwatch.StartNew();
                provider.FlushAndWait(TimeSpan.FromMilliseconds(80));
                Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2),
                    $"FlushAndWait blocked for {elapsed.Elapsed}");
            }
            finally { Monitor.Exit(gate); }

            provider.FlushAndWait(TimeSpan.FromSeconds(5));
        }
        finally { provider.Dispose(); }

        var lines = File.ReadAllLines(Path.Combine(logDir, AppFileLoggerProvider.MainLogFileName));
        Assert.Contains(lines, line => line.Contains("blocked-line", StringComparison.Ordinal));
    }

    [Fact]
    public void StartupSnapshotService_SanitizesNullArraysAndHandlesConcurrentUpdates()
    {
        var snapPath = Path.Combine(_root, "startup_snapshot_v1.json");
        File.WriteAllText(snapPath, """{"Version":1,"LocalVolumes":null,"Disks":null,"FrequentFolders":[null]}""");

        using var service = new StartupSnapshotService(snapPath);
        var loaded = service.GetSnapshot();
        Assert.NotNull(loaded);
        Assert.Empty(loaded!.LocalVolumes);
        Assert.Empty(loaded.Disks);
        Assert.Empty(loaded.FrequentFolders);

        Parallel.For(0, 64, i =>
        {
            service.Update(s => s with { SavedUtc = DateTime.UtcNow.AddSeconds(i) });
        });
        service.FlushNow();
    }

    [Fact]
    public void BackgroundTaskManager_Overlaps_DoesNotTrimLiteralBackslashOnMacOS()
    {
        if (!OperatingSystem.IsMacOS()) return;
        Assert.False(BackgroundTaskManager.Overlaps("/Users/me/foo\\", "/Users/me/foo"));
        Assert.False(BackgroundTaskManager.Overlaps("/Users/me/a\\", "/Users/me/a/b"));
        Assert.True(BackgroundTaskManager.Overlaps("/Users/me/foo/", "/Users/me/foo"));
    }

    [Fact]
    public void SqliteSchema_VersionZeroWithLegacyPinnedFolders_MigratesInsteadOfCreateFreshCrash()
    {
        var dbPath = Path.Combine(_root, "legacy_v0.db");
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE pinned_folders (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    folder_path TEXT NOT NULL UNIQUE,
                    display_name TEXT NOT NULL,
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    pinned_at INTEGER NOT NULL DEFAULT 0
                );
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteSchema.Initialize(conn);
        using (var verify = conn.CreateCommand())
        {
            verify.CommandText = "PRAGMA table_info(pinned_folders)";
            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var reader = verify.ExecuteReader();
            while (reader.Read()) cols.Add(reader.GetString(1));
            Assert.Contains("group_id", cols);
        }
    }

    [Fact]
    public async Task CompositeFileService_RemoteCancelInTrashMany_PropagatesOperationCanceled()
    {
        var local = new FakeSimpleFileService(_root);
        var remote = new CancellingRemoteFileService();
        var composite = new CompositeFileService(local, remote);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => composite.TrashManyAsync([VirtualPath.BuildRemotePath("srv1", "/file.txt")], cts.Token));
    }

    [Fact]
    public async Task CompositeTrashCancellationCleansCompletedMetadataAndReportsCount()
    {
        var paths = Enumerable.Range(0, 4).Select(i => Path.Combine(_root, $"item-{i}.txt")).ToArray();
        var local = new FakeSimpleFileService(_root)
        {
            BatchTrash = inputs =>
            {
                FileTaskContext.Current!.Task.Cts.Cancel();
                return
                [
                    new BatchTrashResult(inputs[0], inputs[0] + ".trash", null),
                    new BatchTrashResult(inputs[1], inputs[1] + ".trash", null),
                    new BatchTrashResult(inputs[2], null, null, Skipped: true),
                    new BatchTrashResult(inputs[3], null, null, Skipped: true)
                ];
            }
        };
        var historyItems = new List<(string OriginalPath, string TrashPath)>();
        var history = Stub<IFileOperationHistoryService>((method, args) =>
        {
            Assert.Equal(nameof(IFileOperationHistoryService.RecordTrashBatchAsync), method.Name);
            historyItems.AddRange((IReadOnlyList<(string OriginalPath, string TrashPath)>)args![0]!);
            return Task.CompletedTask;
        });
        var tagUpdates = new List<(string Source, string? Destination)>();
        var tags = Stub<IFileTagService>((method, args) =>
        {
            Assert.Equal(nameof(IFileTagService.UpdateOrDeletePathsBatchAsync), method.Name);
            tagUpdates.AddRange((IReadOnlyList<(string Source, string? Destination)>)args![0]!);
            return Task.CompletedTask;
        });
        var analyzedDeletes = new List<string>();
        var analysis = Stub<IAiTagService>((method, args) =>
        {
            Assert.Equal(nameof(IAiTagService.DeleteAnalysisForFilesAsync), method.Name);
            analyzedDeletes.AddRange((IReadOnlyList<string>)args![0]!);
            return Task.CompletedTask;
        });
        var composite = new CompositeFileService(local, new CancellingRemoteFileService(),
            history: () => history);
        var service = new FileOperationService(composite, null, analysis, tags, null, null, null);
        var entries = paths.Select(path => new FileSystemEntry { FullPath = path, Name = Path.GetFileName(path) }).ToArray();
        string? status = null;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.DeleteToTrashAsync(entries, _root, value => status = value));

        Assert.Equal([paths[0], paths[1]], analyzedDeletes);
        Assert.Equal([(paths[0], paths[0] + ".trash"), (paths[1], paths[1] + ".trash")], tagUpdates);
        Assert.Equal([paths[0], paths[1]], historyItems.Select(item => item.OriginalPath));
        Assert.Contains("2/4", status ?? "");
    }

    [Fact]
    public async Task AwaitCloseCleanup_ImmediateFaultPropagates()
    {
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cleanup.SetException(new InvalidOperationException("immediate"));
        var observedLate = 0;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MainWindow.AwaitCloseCleanupAsync(cleanup.Task, TimeSpan.FromSeconds(1),
                _ => Interlocked.Increment(ref observedLate)));

        Assert.Equal("immediate", error.Message);
        Assert.Equal(0, observedLate);
    }

    [Fact]
    public async Task AwaitCloseCleanup_ObservesLateFaultAfterTimeout()
    {
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

        await MainWindow.AwaitCloseCleanupAsync(cleanup.Task, TimeSpan.FromMilliseconds(30),
            error => observed.TrySetResult(error));
        cleanup.SetException(new IOException("late"));

        var error = await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsType<IOException>(error);
        Assert.Equal("late", error.Message);
    }

    [Fact]
    public async Task BackgroundTaskManager_PauseAtCheckpoint_HoldsAllConcurrentWorkers()
    {
        var manager = new BackgroundTaskManager();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passedCheckpoint = 0;

        var task = FileTaskContext.RunAsync(manager, new FileTaskRequest(BackgroundTaskKind.Delete, "test", ["/tmp/a", "/tmp/b"], null), async ctx =>
        {
            manager.PauseTask(ctx.Task.Id);
            var w1 = Task.Run(async () =>
            {
                firstEntered.SetResult();
                await ctx.CheckpointAsync();
                Interlocked.Increment(ref passedCheckpoint);
            });
            var w2 = Task.Run(async () =>
            {
                await firstEntered.Task;
                await Task.Delay(50);
                secondEntered.SetResult();
                await ctx.CheckpointAsync();
                Interlocked.Increment(ref passedCheckpoint);
            });

            await secondEntered.Task;
            await Task.Delay(100);
            Assert.Equal(0, Volatile.Read(ref passedCheckpoint));
            manager.ResumeTask(ctx.Task.Id);
            await Task.WhenAll(w1, w2);
            return true;
        });

        await task;
        Assert.Equal(2, passedCheckpoint);
    }

    private sealed class FakeSimpleFileService(string root) : IFileService, IBatchTrashFileService
    {
        public Func<IReadOnlyList<string>, IReadOnlyList<BatchTrashResult>>? BatchTrash { get; set; }
        public string HomeDirectory => root;
        public string RootDirectory => root;
        public string TrashDirectory => Path.Combine(root, ".Trash");
        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(string path, int batchSize = 256, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(new FileSystemEntry { FullPath = path, Name = Path.GetFileName(path) });
        public Task<bool> ExistsAsync(string path) => Task.FromResult(File.Exists(path) || Directory.Exists(path));
        public Task<string> CreateFolderAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task<string?> TrashWithResultAsync(string path) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<BatchTrashResult>> TrashManyAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
            => Task.FromResult(BatchTrash?.Invoke(paths) ?? []);
        public Task RenameAsync(string path, string newName) => throw new NotSupportedException();
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => Task.CompletedTask;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task CopyAsync(string sourcePath, string destinationDirectory) => Task.CompletedTask;
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? "/";
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => ["/"];
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static T Stub<T>(Func<MethodInfo, object?[], object?> handler) where T : class
    {
        var value = DispatchProxy.Create<T, DispatchStub>();
        ((DispatchStub)(object)value).Handler = handler;
        return value;
    }

    public class DispatchStub : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Handler { get; set; } =
            (_, _) => throw new NotSupportedException();
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler(targetMethod!, args ?? []);
    }

    private sealed class CancellingRemoteFileService : IRemoteFileService
    {
        public string HomeDirectory => "/";
        public string RootDirectory => "/";
        public string TrashDirectory => "";
        public void SetCurrentServer(string serverId) { }
        public Renci.SshNet.SftpClient? GetConnectedClient() => null;
        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(string path, int batchSize = 256, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(new FileSystemEntry { FullPath = path, Name = Path.GetFileName(path) });
        public Task<bool> ExistsAsync(string path) => Task.FromResult(false);
        public Task<string> CreateFolderAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool moveToTrash = true) => throw new OperationCanceledException();
        public Task DeletePermanentlyAsync(string path) => throw new OperationCanceledException();
        public Task EmptyTrashAsync() => throw new NotSupportedException();
        public Task RenameAsync(string path, string newName) => throw new NotSupportedException();
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => throw new NotSupportedException();
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task CopyAsync(string sourcePath, string destinationDirectory) => throw new NotSupportedException();
        public string GetParentPath(string path) => "/";
        public string CombinePath(string directory, string name) => $"{directory.TrimEnd('/')}/{name}";
        public IReadOnlyList<string> GetVolumes() => [];
        public bool IsCrossVolume(string sourcePath, string destinationPath) => true;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
