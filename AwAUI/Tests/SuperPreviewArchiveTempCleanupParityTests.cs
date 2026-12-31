using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SuperPreviewArchiveTempCleanupParityTests : IDisposable
{
    private static readonly FieldInfo PendingBeforeAttachField =
        typeof(Dispatcher).GetField("PendingBeforeAttach", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("PendingBeforeAttach queue not found.");
    private static readonly FieldInfo CleanupClosedField =
        typeof(SuperPreviewView).GetField("_cleanupClosed", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("_cleanupClosed field not found.");

    private readonly string _tempRoot =
        Directory.CreateTempSubdirectory("fk-awaui-superpreview-temp-").FullName;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of isolated test data.
        }
    }

    [Fact]
    public async Task SuperPreview_DoesNotDeleteUnconfirmedArchiveTempPath_OnClose()
    {
        var archivePath = Path.Combine(_tempRoot, "sample.zip");
        File.WriteAllBytes(archivePath, []);

        // Looks exactly like an archive temp root, but the archive service does not own it.
        var victimRoot = Path.Combine(
            _tempRoot, "MacExplorer-archive-temp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(victimRoot);
        var victimPath = Path.Combine(victimRoot, "victim.txt");
        File.WriteAllText(victimPath, "must survive");

        var archive = new UnconfirmedArchiveService(archivePath, victimPath);
        var previousServices = App.Services;
        await using var provider = new ServiceCollection()
            .AddSingleton<IArchiveService>(archive)
            .BuildServiceProvider();
        App.Services = provider;

        var view = new SuperPreviewView(
            new FileSystemEntry
            {
                Name = "sample.zip",
                FullPath = archivePath,
                Extension = ".zip",
                IconKey = "file-archive"
            },
            () => { });
        var mounted = false;

        try
        {
            _ = view.BuildForTests();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                view.MountForTests();
                mounted = true;
            });
            DrainDispatcher();
            await WaitUntilUiAsync(() =>
                string.Equals(view.SelectedExtractedPathForTests, victimPath, StringComparison.Ordinal));

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                view.UnmountForTests();
                mounted = false;
            });

            Assert.True(File.Exists(victimPath),
                "A path returned by an archive service must not be deleted unless that service confirms ownership.");
        }
        finally
        {
            if (mounted)
                await Dispatcher.UIThread.InvokeAsync(() => view.UnmountForTests());
            App.Services = previousServices!;
        }
    }

    [Fact]
    public async Task ArchiveService_OnlyReleasesItsOwnGeneratedGuidTempRoot()
    {
        var archivePath = Path.Combine(_tempRoot, "owned.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("hello.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("hello");
        }

        var service = new ArchiveService();
        var extracted = await service.ExtractEntryToTempAsync(archivePath, "hello.txt");
        var extractedRoot = Path.GetDirectoryName(extracted)!;
        Assert.True(ArchiveTemporaryPath.IsOwnedGuidRoot(extractedRoot, RuntimePaths.TemporaryDirectory));

        var unownedRoot = Path.Combine(
            RuntimePaths.TemporaryDirectory, ArchiveTemporaryPath.FolderName, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(unownedRoot);
        var unownedVictim = Path.Combine(unownedRoot, "victim.txt");
        File.WriteAllText(unownedVictim, "keep");
        var outsideVictim = Path.Combine(_tempRoot, "outside.txt");
        File.WriteAllText(outsideVictim, "keep");

        try
        {
            Assert.False(service.TryReleaseTemporaryPreviewFile(unownedVictim));
            Assert.True(File.Exists(unownedVictim));
            Assert.False(service.TryReleaseTemporaryPreviewFile(unownedRoot));
            Assert.True(File.Exists(unownedVictim));
            Assert.False(service.TryReleaseTemporaryPreviewFile(outsideVictim));
            Assert.True(File.Exists(outsideVictim));

            Assert.True(service.TryReleaseTemporaryPreviewFile(extracted));
            Assert.False(Directory.Exists(extractedRoot));
            Assert.False(service.TryReleaseTemporaryPreviewFile(extracted));
        }
        finally
        {
            try { if (Directory.Exists(unownedRoot)) Directory.Delete(unownedRoot, true); } catch { }
            try { if (Directory.Exists(extractedRoot)) Directory.Delete(extractedRoot, true); } catch { }
            if (File.Exists(outsideVictim)) File.Delete(outsideVictim);
        }
    }

    [Fact]
    public async Task SuperPreview_SwitchAndClose_CancelAndReleaseOnlyOwnedArchiveTemps()
    {
        var archivePath = Path.Combine(_tempRoot, "switch-close.zip");
        File.WriteAllBytes(archivePath, []);
        var fake = new OwnedFakeArchiveService(archivePath, "first.txt", "second.txt");
        var previousServices = App.Services;
        await using var provider = new ServiceCollection()
            .AddSingleton<IArchiveService>(fake)
            .BuildServiceProvider();
        App.Services = provider;

        var view = new SuperPreviewView(
            new FileSystemEntry
            {
                Name = "switch-close.zip",
                FullPath = archivePath,
                Extension = ".zip",
                IconKey = "file-archive"
            },
            () => { });
        var mounted = false;

        try
        {
            _ = view.BuildForTests();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                view.MountForTests();
                mounted = true;
            });
            DrainDispatcher();

            await fake.FirstRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var secondFullPath = ArchivePathHelper.Build(archivePath, "second.txt");
            await WaitUntilUiAsync(() => view.SelectVisibleEntryForTests(secondFullPath));

            // The first service ignores cancellation and returns its temp path late.
            var firstRoot = fake.Complete("first.txt");
            await WaitUntilAsync(() => fake.WasReleased("first.txt"));
            Assert.False(Directory.Exists(firstRoot));

            await fake.SecondRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                view.UnmountForTests();
                mounted = false;
            });

            // Closing while the second extraction is in flight must still release its late result.
            var secondRoot = fake.Complete("second.txt");
            await WaitUntilAsync(() => fake.WasReleased("second.txt"));
            Assert.False(Directory.Exists(secondRoot));
            Assert.Equal(0, view.TrackedTemporaryFileCountForTests);
        }
        finally
        {
            if (mounted)
                await Dispatcher.UIThread.InvokeAsync(() => view.UnmountForTests());
            fake.ReleaseRemaining();
            App.Services = previousServices!;
        }
    }

    [Fact]
    public async Task SuperPreview_NestedArchiveCollapseAndReexpand_KeepsChildrenUsable()
    {
        var outerPath = Path.Combine(_tempRoot, "outer.zip");
        File.WriteAllBytes(outerPath, []);
        var fake = new NestedOwnedArchiveService(outerPath);
        var previousServices = App.Services;
        await using var provider = new ServiceCollection()
            .AddSingleton<IArchiveService>(fake)
            .BuildServiceProvider();
        App.Services = provider;

        var view = new SuperPreviewView(
            new FileSystemEntry
            {
                Name = "outer.zip",
                FullPath = outerPath,
                Extension = ".zip",
                IconKey = "file-archive"
            },
            () => { });
        var mounted = false;

        try
        {
            _ = view.BuildForTests();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                view.MountForTests();
                mounted = true;
            });
            DrainDispatcher();

            var innerPath = ArchivePathHelper.Build(outerPath, "inner.zip");
            await WaitUntilUiAsync(() => view.VisibleEntryExistsForTests(innerPath));

            await Dispatcher.UIThread.InvokeAsync(() =>
                Assert.True(view.ToggleVisibleEntryForTests(innerPath)));
            await WaitUntilAsync(() => fake.InnerExtractionPath is not null);
            var childPath = ArchivePathHelper.Build(fake.InnerExtractionPath!, "child.txt");
            await WaitUntilUiAsync(() => view.VisibleEntryExistsForTests(childPath));

            await Dispatcher.UIThread.InvokeAsync(() =>
                Assert.True(view.ToggleVisibleEntryForTests(innerPath)));
            await Dispatcher.UIThread.InvokeAsync(() =>
                Assert.False(view.VisibleEntryExistsForTests(childPath)));

            await Dispatcher.UIThread.InvokeAsync(() =>
                Assert.True(view.ToggleVisibleEntryForTests(innerPath)));
            await WaitUntilUiAsync(() => view.SelectVisibleEntryNamedForTests("child.txt"));
            await WaitUntilUiAsync(() =>
                view.SelectedExtractedPathForTests is { } selected && File.Exists(selected));

            var selectedPath = view.SelectedExtractedPathForTests!;
            Assert.Equal("child.txt", Path.GetFileName(selectedPath));
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                view.UnmountForTests();
                mounted = false;
            });
            Assert.False(File.Exists(selectedPath));
            Assert.Equal(0, view.TrackedTemporaryFileCountForTests);
        }
        finally
        {
            if (mounted)
                await Dispatcher.UIThread.InvokeAsync(() => view.UnmountForTests());
            fake.ReleaseRemaining();
            App.Services = previousServices!;
        }
    }

    [Fact]
    public async Task SuperPreview_LateNestedExtraction_IsReleasedWhenCleanupAlreadyClosed()
    {
        var outerPath = Path.Combine(_tempRoot, "late-outer.zip");
        File.WriteAllBytes(outerPath, []);
        var fake = new NestedOwnedArchiveService(outerPath, deferInnerExtraction: true);
        var previousServices = App.Services;
        await using var provider = new ServiceCollection()
            .AddSingleton<IArchiveService>(fake)
            .BuildServiceProvider();
        App.Services = provider;

        var view = new SuperPreviewView(
            new FileSystemEntry
            {
                Name = "late-outer.zip",
                FullPath = outerPath,
                Extension = ".zip",
                IconKey = "file-archive"
            },
            () => { });
        var mounted = false;

        try
        {
            _ = view.BuildForTests();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                view.MountForTests();
                mounted = true;
            });
            DrainDispatcher();

            var innerPath = ArchivePathHelper.Build(outerPath, "inner.zip");
            await WaitUntilUiAsync(() => view.VisibleEntryExistsForTests(innerPath));
            await Dispatcher.UIThread.InvokeAsync(() =>
                Assert.True(view.ToggleVisibleEntryForTests(innerPath)));
            await fake.InnerRequested.WaitAsync(TimeSpan.FromSeconds(5));
            var temporaryInnerPath = fake.InnerExtractionPath
                ?? throw new InvalidOperationException("Nested archive temp path was not created.");

            await Dispatcher.UIThread.InvokeAsync(() => CleanupClosedField.SetValue(view, true));
            fake.CompleteInnerExtraction();

            await WaitUntilAsync(() => fake.WasReleased(temporaryInnerPath));
            Assert.False(File.Exists(temporaryInnerPath));
            Assert.Equal(0, view.TrackedTemporaryFileCountForTests);
        }
        finally
        {
            if (mounted)
                await Dispatcher.UIThread.InvokeAsync(() => view.UnmountForTests());
            fake.ReleaseRemaining();
            App.Services = previousServices!;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await Dispatcher.UIThread.InvokeAsync(predicate))
                return;
            await Task.Delay(10);
        }
        Assert.True(await Dispatcher.UIThread.InvokeAsync(predicate), "Timed out waiting for UI state.");
    }

    private static async Task WaitUntilUiAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            DrainDispatcher();
            if (await Dispatcher.UIThread.InvokeAsync(predicate))
                return;
            await Task.Delay(10).ConfigureAwait(false);
        }
        DrainDispatcher();
        Assert.True(await Dispatcher.UIThread.InvokeAsync(predicate), "Timed out waiting for UI state.");
    }

    private static void DrainDispatcher()
    {
        if (PendingBeforeAttachField.GetValue(null) is not ConcurrentQueue<Action> queue)
            return;
        while (queue.TryDequeue(out var action))
            action();
    }

    private sealed class UnconfirmedArchiveService(string archivePath, string extractedPath) : IArchiveService
    {
        public bool IsArchiveFile(string filePath)
            => string.Equals(filePath, archivePath, StringComparison.Ordinal);

        public Task<IReadOnlyList<FileSystemEntry>> GetArchiveContentsAsync(
            string path, string internalPath = "", string? password = null)
        {
            var entry = new FileSystemEntry
            {
                Name = "victim.txt",
                FullPath = ArchivePathHelper.Build(path, "victim.txt"),
                Extension = ".txt",
                IconKey = "file-text"
            };
            return Task.FromResult<IReadOnlyList<FileSystemEntry>>([entry]);
        }

        public Task ExtractAsync(
            string path, string destinationPath, IProgress<ArchiveProgress>? progress = null,
            CancellationToken ct = default, string? password = null)
            => throw new NotSupportedException();

        public Task<string> ExtractEntryToTempAsync(
            string path, string entryKey, string? password = null)
            => Task.FromResult(extractedPath);

        public bool IsEncrypted(string path) => false;

        public Task<string> CompressAsync(
            CompressOptions options, IProgress<ArchiveProgress>? progress = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class OwnedFakeArchiveService : IArchiveService
    {
        private readonly string _archivePath;
        private readonly string[] _keys;
        private readonly ConcurrentDictionary<string, (string Path, string Root, TaskCompletionSource<string> Completion)> _extractions = new();
        private readonly ConcurrentBag<string> _released = [];

        public OwnedFakeArchiveService(string archivePath, params string[] keys)
        {
            _archivePath = archivePath;
            _keys = keys;
        }

        public TaskCompletionSource<bool> FirstRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> SecondRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsArchiveFile(string filePath)
            => string.Equals(filePath, _archivePath, StringComparison.Ordinal);

        public Task<IReadOnlyList<FileSystemEntry>> GetArchiveContentsAsync(
            string path, string internalPath = "", string? password = null)
        {
            IReadOnlyList<FileSystemEntry> entries = _keys.Select(key => new FileSystemEntry
            {
                Name = key,
                FullPath = ArchivePathHelper.Build(path, key),
                Extension = ".txt",
                IconKey = "file-text"
            }).ToArray();
            return Task.FromResult(entries);
        }

        public Task ExtractAsync(
            string path, string destinationPath, IProgress<ArchiveProgress>? progress = null,
            CancellationToken ct = default, string? password = null)
            => throw new NotSupportedException();

        public Task<string> ExtractEntryToTempAsync(
            string path, string entryKey, string? password = null)
        {
            if (entryKey == _keys[0])
                FirstRequested.TrySetResult(true);
            else if (entryKey == _keys[1])
                SecondRequested.TrySetResult(true);

            var root = ArchiveTemporaryPath.CreateRoot(Path.GetTempPath());
            Directory.CreateDirectory(root);
            var extractedPath = Path.Combine(root, Path.GetFileName(entryKey));
            File.WriteAllText(extractedPath, entryKey);
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _extractions[entryKey] = (extractedPath, root, completion);
            return completion.Task;
        }

        public string Complete(string entryKey)
        {
            var item = _extractions[entryKey];
            item.Completion.TrySetResult(item.Path);
            return item.Root;
        }

        public bool WasReleased(string entryKey)
            => _extractions[entryKey].Path is { } path && _released.Contains(path);

        public bool TryReleaseTemporaryPreviewFile(string path)
        {
            var match = _extractions.Values.FirstOrDefault(item =>
                string.Equals(item.Path, path, StringComparison.Ordinal));
            if (string.IsNullOrEmpty(match.Root))
                return false;
            if (!ArchiveTemporaryPath.IsOwnedGuidRoot(match.Root, Path.GetTempPath())
                || !ArchiveTemporaryPath.Contains(match.Root, path))
                return false;
            if (!Directory.Exists(match.Root))
                return true;
            try
            {
                Directory.Delete(match.Root, recursive: true);
                _released.Add(path);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void ReleaseRemaining()
        {
            foreach (var item in _extractions.Values)
            {
                try { if (Directory.Exists(item.Root)) Directory.Delete(item.Root, true); } catch { }
            }
        }

        public bool IsEncrypted(string path) => false;

        public Task<string> CompressAsync(
            CompressOptions options, IProgress<ArchiveProgress>? progress = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class NestedOwnedArchiveService : IArchiveService
    {
        private readonly string _outerArchivePath;
        private readonly bool _deferInnerExtraction;
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _ownedRoots = new(StringComparer.Ordinal);
        private readonly HashSet<string> _released = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource<bool> _innerRequested =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string> _innerCompletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _innerExtractionPath;

        public NestedOwnedArchiveService(string outerArchivePath, bool deferInnerExtraction = false)
        {
            _outerArchivePath = outerArchivePath;
            _deferInnerExtraction = deferInnerExtraction;
        }

        public Task InnerRequested => _innerRequested.Task;

        public string? InnerExtractionPath
        {
            get
            {
                lock (_gate) return _innerExtractionPath;
            }
        }

        public bool IsArchiveFile(string filePath)
            => filePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

        public Task<IReadOnlyList<FileSystemEntry>> GetArchiveContentsAsync(
            string archivePath, string internalPath = "", string? password = null)
        {
            if (string.Equals(archivePath, _outerArchivePath, StringComparison.Ordinal)
                && string.IsNullOrEmpty(internalPath))
            {
                IReadOnlyList<FileSystemEntry> entries =
                [
                    new FileSystemEntry
                    {
                        Name = "inner.zip",
                        FullPath = ArchivePathHelper.Build(archivePath, "inner.zip"),
                        Extension = ".zip",
                        IconKey = "file-archive"
                    }
                ];
                return Task.FromResult(entries);
            }

            if (OwnsPath(archivePath))
            {
                if (!File.Exists(archivePath))
                    return Task.FromException<IReadOnlyList<FileSystemEntry>>(
                        new FileNotFoundException("Nested archive is missing.", archivePath));
                IReadOnlyList<FileSystemEntry> entries =
                [
                    new FileSystemEntry
                    {
                        Name = "child.txt",
                        FullPath = ArchivePathHelper.Build(archivePath, "child.txt"),
                        Extension = ".txt",
                        IconKey = "file-text",
                        Size = 5
                    }
                ];
                return Task.FromResult(entries);
            }

            return Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
        }

        public Task ExtractAsync(
            string path, string destinationPath, IProgress<ArchiveProgress>? progress = null,
            CancellationToken ct = default, string? password = null)
            => throw new NotSupportedException();

        public Task<string> ExtractEntryToTempAsync(
            string archivePath, string entryKey, string? password = null)
        {
            if (string.Equals(archivePath, _outerArchivePath, StringComparison.Ordinal)
                && string.Equals(entryKey, "inner.zip", StringComparison.Ordinal))
            {
                var extractedPath = CreateTempFile("inner.zip", "nested archive");
                lock (_gate) _innerExtractionPath = extractedPath;
                _innerRequested.TrySetResult(true);
                return _deferInnerExtraction ? _innerCompletion.Task : Task.FromResult(extractedPath);
            }

            if (string.Equals(entryKey, "child.txt", StringComparison.Ordinal) && OwnsPath(archivePath))
            {
                if (!File.Exists(archivePath))
                    return Task.FromException<string>(
                        new FileNotFoundException("Nested archive is missing.", archivePath));
                return Task.FromResult(CreateTempFile("child.txt", "child"));
            }

            return Task.FromException<string>(new FileNotFoundException("Archive entry is missing.", entryKey));
        }

        public void CompleteInnerExtraction()
        {
            string path;
            lock (_gate)
                path = _innerExtractionPath
                       ?? throw new InvalidOperationException("Inner extraction was not requested.");
            _innerCompletion.TrySetResult(path);
        }

        public bool WasReleased(string path)
        {
            lock (_gate) return _released.Contains(path);
        }

        public bool TryReleaseTemporaryPreviewFile(string path)
        {
            string? root;
            lock (_gate) _ownedRoots.TryGetValue(path, out root);
            if (root == null) return false;
            if (!ArchiveTemporaryPath.IsOwnedGuidRoot(root, Path.GetTempPath())
                || !ArchiveTemporaryPath.Contains(root, path))
                return false;
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
            catch
            {
                return false;
            }
            lock (_gate) _released.Add(path);
            return true;
        }

        public void ReleaseRemaining()
        {
            string[] roots;
            lock (_gate) roots = _ownedRoots.Values.Distinct(StringComparer.Ordinal).ToArray();
            foreach (var root in roots)
            {
                try
                {
                    if (ArchiveTemporaryPath.IsOwnedGuidRoot(root, Path.GetTempPath())
                        && Directory.Exists(root))
                        Directory.Delete(root, recursive: true);
                }
                catch { }
            }
        }

        public bool IsEncrypted(string path) => false;

        public Task<string> CompressAsync(
            CompressOptions options,
            IProgress<ArchiveProgress>? progress = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        private string CreateTempFile(string fileName, string contents)
        {
            var root = ArchiveTemporaryPath.CreateRoot(Path.GetTempPath());
            Directory.CreateDirectory(root);
            var extractedPath = Path.Combine(root, fileName);
            File.WriteAllText(extractedPath, contents);
            lock (_gate) _ownedRoots[extractedPath] = root;
            return extractedPath;
        }

        private bool OwnsPath(string path)
        {
            lock (_gate) return _ownedRoots.ContainsKey(path);
        }
    }
}
