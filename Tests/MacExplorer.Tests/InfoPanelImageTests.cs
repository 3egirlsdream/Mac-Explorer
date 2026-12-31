using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class InfoPanelImageTests
{
    private static readonly byte[] SampleJpgBytes =
    [
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46,
        0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01,
        0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9
    ];

    [Fact]
    public void CollapsedPreviewHeight_AdaptsToPanelHeight_MatchesLegacyFormula()
    {
        // 1240x760 embedded column view (~593px panel height) -> 593 * 0.42 = 249.06px (not hardcoded 280px).
        var (embMin, embMax) = InfoPanelView.ComputeCollapsedPreviewHeightBounds(593, embedded: true);
        Assert.Equal(160.0, embMin);
        Assert.Equal(249.06, embMax, 2);

        // Tall embedded panel caps at 280px.
        var (tallMin, tallMax) = InfoPanelView.ComputeCollapsedPreviewHeightBounds(800, embedded: true);
        Assert.Equal(160.0, tallMin);
        Assert.Equal(280.0, tallMax);

        // Short embedded panel shrinks both max and min together, floored at 120px.
        var (shortMin, shortMax) = InfoPanelView.ComputeCollapsedPreviewHeightBounds(320, embedded: true);
        Assert.Equal(134.4, shortMin, 2);
        Assert.Equal(134.4, shortMax, 2);

        var (tinyMin, tinyMax) = InfoPanelView.ComputeCollapsedPreviewHeightBounds(200, embedded: true);
        Assert.Equal(120.0, tinyMin);
        Assert.Equal(120.0, tinyMax);

        // Unmeasured panel falls back to legacy cap (280 embedded, 220 docked).
        var (unmeasuredEmbMin, unmeasuredEmbMax) = InfoPanelView.ComputeCollapsedPreviewHeightBounds(0, embedded: true);
        Assert.Equal(160.0, unmeasuredEmbMin);
        Assert.Equal(280.0, unmeasuredEmbMax);

        var (dockedMin, dockedMax) = InfoPanelView.ComputeCollapsedPreviewHeightBounds(593, embedded: false);
        Assert.Equal(160.0, dockedMin);
        Assert.Equal(220.0, dockedMax);

        var (dockedMidMin, dockedMidMax) = InfoPanelView.ComputeCollapsedPreviewHeightBounds(450, embedded: false);
        Assert.Equal(160.0, dockedMidMin);
        Assert.Equal(189.0, dockedMidMax, 2);
    }

    [Fact]
    public async Task EmbeddedImagePreview_AppliesAdaptiveMaxHeightToSurfaceAndImage()
    {
        var tempFile = CreateTempJpg();
        try
        {
            var entry = CreateEntry(tempFile, SampleJpgBytes.Length);
            var previewReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var uiSync = new object();

            var view = new InfoPanelView(entry, embedded: true);
            view.ConfigureForTesting(
                uiPost: action =>
                {
                    lock (uiSync) action();
                },
                hashCalculator: (_, _, _) => Task.FromResult<string?>(new string('a', 64)),
                onInvalidated: () =>
                {
                    if (view.ResolvedImagePreviewPath == tempFile)
                        previewReady.TrySetResult();
                });

            view.UpdatePanelHeight(593);
            view.MountForTesting();
            try
            {
                await WaitAsync(previewReady.Task);

                var root = view.BuildForTesting();
                var previewSurface = FindFirstDiv(root, d => d.Class.Text?.Contains("info-preview-surface", StringComparison.Ordinal) == true);
                Assert.NotNull(previewSurface);
                Assert.Contains("min-height:160px;", previewSurface!.Style.Text ?? "", StringComparison.Ordinal);
                Assert.Contains("max-height:249.06px;", previewSurface.Style.Text ?? "", StringComparison.Ordinal);

                var previewImage = previewSurface.Children.OfType<Image>().FirstOrDefault();
                Assert.NotNull(previewImage);
                Assert.Contains("max-height:249.06px;", previewImage!.Style.Text ?? "", StringComparison.Ordinal);
                Assert.Contains("object-fit:contain;", previewImage.Style.Text ?? "", StringComparison.Ordinal);
            }
            finally
            {
                view.UnmountForTesting();
            }
        }
        finally
        {
            TryDelete(tempFile);
        }
    }

    [Fact]
    public async Task SmallLocalImage_AutoComputesFullSha256_OffUiThread_AndCopiesFullHash()
    {
        var tempFile = CreateTempJpg();
        try
        {
            var expectedHash = Convert.ToHexStringLower(SHA256.HashData(SampleJpgBytes));
            var entry = CreateEntry(tempFile, SampleJpgBytes.Length);
            int mountThreadId = -1;
            int probeThreadId = -1;
            int hashThreadId = -1;
            bool probeOnPool = false;
            bool hashOnPool = false;
            string? copiedText = null;
            var hashReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var uiSync = new object();

            var view = new InfoPanelView(entry, embedded: true);
            view.ConfigureForTesting(
                uiPost: action =>
                {
                    lock (uiSync) action();
                },
                imageExists: (path, token) =>
                {
                    probeThreadId = Environment.CurrentManagedThreadId;
                    probeOnPool = Thread.CurrentThread.IsThreadPoolThread;
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult(File.Exists(path));
                },
                hashCalculator: (path, token, limit) =>
                {
                    hashThreadId = Environment.CurrentManagedThreadId;
                    hashOnPool = Thread.CurrentThread.IsThreadPoolThread;
                    return FileHashCalculator.ComputeAsync(path, token, limit);
                },
                copyText: text =>
                {
                    copiedText = text;
                    return Task.CompletedTask;
                },
                onInvalidated: () =>
                {
                    if (view.IsHashReady)
                        hashReady.TrySetResult();
                });

            // Mount on a dedicated non-pool thread so ThreadPool ID reuse can never make this flaky.
            var mountDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var mountThread = new Thread(() =>
            {
                try
                {
                    mountThreadId = Environment.CurrentManagedThreadId;
                    view.MountForTesting();
                    _ = view.BuildForTesting();
                    mountDone.TrySetResult();
                }
                catch (Exception ex)
                {
                    mountDone.TrySetException(ex);
                }
            }) { IsBackground = true };
            mountThread.Start();
            await WaitAsync(mountDone.Task);

            try
            {
                await WaitAsync(hashReady.Task);

                Assert.NotEqual(mountThreadId, probeThreadId);
                Assert.NotEqual(mountThreadId, hashThreadId);
                Assert.True(probeOnPool);
                Assert.True(hashOnPool);
                Assert.Equal(expectedHash, view.CurrentSha256);

                var hashRow = view.BuildHashRowForTesting();
                Assert.Equal("info-field-row with-trailing hash-row hash-ready", hashRow.Class.Text);

                var hashValueSpan = hashRow.Children.OfType<Span>()
                    .FirstOrDefault(s => s.Class.Text?.Contains("info-hash-value", StringComparison.Ordinal) == true);
                Assert.NotNull(hashValueSpan);
                var title = hashValueSpan!.Attributes["title"];
                Assert.NotNull(title);
                Assert.Equal(expectedHash, title);
                Assert.Equal(64, title.Length);

                var copyBtn = hashRow.Children.OfType<Div>()
                    .FirstOrDefault(d => d.Class.Text?.Contains("info-hash-copy", StringComparison.Ordinal) == true);
                Assert.NotNull(copyBtn);
                Assert.NotNull(copyBtn!.OnClick);

                await view.CopyHashForTestingAsync();
                Assert.Equal(expectedHash, copiedText);
            }
            finally
            {
                view.UnmountForTesting();
            }
        }
        finally
        {
            TryDelete(tempFile);
        }
    }

    [Fact]
    public async Task LargeLocalFile_DefersHashUntilRequested_AndUsesUnlimitedBudgetOnDemand()
    {
        var tempFile = CreateTempJpg();
        try
        {
            var expectedHash = new string('b', 64);
            long? observedLimit = null;
            var hashReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var uiSync = new object();

            var largeEntry = CreateEntry(tempFile, FileHashCalculator.AutomaticByteLimit + 1);
            var view = new InfoPanelView(largeEntry, embedded: true);
            view.ConfigureForTesting(
                uiPost: action =>
                {
                    lock (uiSync) action();
                },
                imageExists: (_, _) => Task.FromResult(true),
                hashCalculator: (_, _, limit) =>
                {
                    observedLimit = limit;
                    return Task.FromResult<string?>(expectedHash);
                },
                onInvalidated: () =>
                {
                    if (view.IsHashReady)
                        hashReady.TrySetResult();
                });

            view.MountForTesting();
            try
            {
                Assert.True(view.IsHashOnDemand);
                Assert.Equal(0, view.HashComputeInvocationCount);

                var onDemandRow = view.BuildHashRowForTesting();
                var computeBtn = onDemandRow.Children.OfType<Div>()
                    .FirstOrDefault(d => d.Class.Text?.Contains("info-hash-btn", StringComparison.Ordinal) == true);
                Assert.NotNull(computeBtn);
                Assert.DoesNotContain(onDemandRow.Children.OfType<Div>(),
                    d => d.Class.Text?.Contains("info-hash-copy", StringComparison.Ordinal) == true);

                view.TriggerHashActionForTesting();
                await WaitAsync(hashReady.Task);

                Assert.Equal(long.MaxValue, observedLimit);
                Assert.Equal(expectedHash, view.CurrentSha256);
                Assert.Equal(1, view.HashComputeInvocationCount);
            }
            finally
            {
                view.UnmountForTesting();
            }
        }
        finally
        {
            TryDelete(tempFile);
        }
    }

    [Fact]
    public async Task GrowingFileExceedingAutoLimit_FallsBackToOnDemand()
    {
        var tempFile = CreateTempJpg();
        try
        {
            var entry = CreateEntry(tempFile, 1024);
            var fellBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var uiSync = new object();

            var view = new InfoPanelView(entry, embedded: true);
            view.ConfigureForTesting(
                uiPost: action =>
                {
                    lock (uiSync) action();
                },
                imageExists: (_, _) => Task.FromResult(true),
                hashCalculator: (_, _, limit) =>
                {
                    Assert.Equal(FileHashCalculator.AutomaticByteLimit, limit);
                    return Task.FromResult<string?>(null);
                },
                onInvalidated: () =>
                {
                    if (view.IsHashOnDemand)
                        fellBack.TrySetResult();
                });

            view.MountForTesting();
            try
            {
                await WaitAsync(fellBack.Task);
                Assert.True(view.IsHashOnDemand);
                Assert.Null(view.CurrentSha256);
            }
            finally
            {
                view.UnmountForTesting();
            }
        }
        finally
        {
            TryDelete(tempFile);
        }
    }

    [Fact]
    public async Task SelectionSwitch_CancelsStaleTasks_AndPreventsCrossTalk()
    {
        var fileA = CreateTempJpg("a");
        var fileB = CreateTempJpg("b");
        try
        {
            var hashA = new string('1', 64);
            var hashB = new string('2', 64);
            var hashAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var probeAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hashACancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var probeACancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStaleHashA = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fileBReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var uiSync = new object();

            var entryA = CreateEntry(fileA, SampleJpgBytes.Length);
            var entryB = CreateEntry(fileB, SampleJpgBytes.Length);

            var view = new InfoPanelView(entryA, embedded: true);
            view.ConfigureForTesting(
                uiPost: action =>
                {
                    lock (uiSync) action();
                },
                imageExists: async (path, token) =>
                {
                    if (path == fileA)
                    {
                        probeAStarted.TrySetResult();
                        using var reg = token.Register(() => probeACancelled.TrySetResult());
                        await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                    }
                    return true;
                },
                hashCalculator: async (path, token, _) =>
                {
                    if (path == fileA)
                    {
                        hashAStarted.TrySetResult();
                        using var reg = token.Register(() => hashACancelled.TrySetResult());
                        // Return a stale hash even after cancellation to verify UI guard rejects it.
                        return await releaseStaleHashA.Task.ConfigureAwait(false);
                    }
                    return hashB;
                },
                onInvalidated: () =>
                {
                    if (view.CurrentSha256 == hashB && view.ResolvedImagePreviewPath == fileB)
                        fileBReady.TrySetResult();
                });

            view.MountForTesting();
            try
            {
                await WaitAsync(hashAStarted.Task);
                await WaitAsync(probeAStarted.Task);

                // Switch selection to File B while File A is still running.
                view.AdoptPropsForTesting(new InfoPanelView(entryB, embedded: true));

                await WaitAsync(hashACancelled.Task);
                await WaitAsync(probeACancelled.Task);
                await WaitAsync(fileBReady.Task);

                // Now let File A's stale hash return a value; it must NOT overwrite File B.
                releaseStaleHashA.TrySetResult(hashA);
                await Task.Delay(50);

                Assert.Equal(hashB, view.CurrentSha256);
                Assert.Equal(fileB, view.ResolvedImagePreviewPath);
            }
            finally
            {
                releaseStaleHashA.TrySetResult(null);
                view.UnmountForTesting();
            }
        }
        finally
        {
            TryDelete(fileA);
            TryDelete(fileB);
        }
    }

    [Fact]
    public async Task ManualHashCancel_CancelsInFlightHash_AndAllowsRetry()
    {
        var tempFile = CreateTempJpg();
        try
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var uiSync = new object();

            var entry = CreateEntry(tempFile, SampleJpgBytes.Length);
            var view = new InfoPanelView(entry, embedded: true);
            view.ConfigureForTesting(
                uiPost: action =>
                {
                    lock (uiSync) action();
                },
                imageExists: (_, _) => Task.FromResult(true),
                hashCalculator: async (_, token, _) =>
                {
                    started.TrySetResult();
                    using var reg = token.Register(() => cancelled.TrySetResult());
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                    return null;
                });

            view.MountForTesting();
            try
            {
                await WaitAsync(started.Task);
                Assert.True(view.IsHashComputing);

                // Clicking action button while computing cancels the hash.
                view.TriggerHashActionForTesting();
                await WaitAsync(cancelled.Task);

                Assert.True(view.IsHashCancelled);
                Assert.Null(view.CurrentSha256);
            }
            finally
            {
                view.UnmountForTesting();
            }
        }
        finally
        {
            TryDelete(tempFile);
        }
    }

    [Fact]
    public void CloudPlaceholderAndRemoteEntries_NeverReadDiskOrComputeHash()
    {
        var entries = new[]
        {
            new FileSystemEntry
            {
                Name = "cloud.jpg",
                FullPath = Path.Combine(Path.GetTempPath(), "cloud.jpg"),
                Extension = ".jpg",
                Size = 4096,
                IsCloudOnly = true
            },
            new FileSystemEntry
            {
                Name = "downloading.jpg",
                FullPath = Path.Combine(Path.GetTempPath(), "downloading.jpg"),
                Extension = ".jpg",
                Size = 4096,
                IsCloudDownloading = true
            },
            new FileSystemEntry
            {
                Name = ".photo.jpg.icloud",
                FullPath = Path.Combine(Path.GetTempPath(), ".photo.jpg.icloud"),
                Extension = ".icloud",
                Size = 128
            },
            new FileSystemEntry
            {
                Name = "remote.jpg",
                FullPath = "sftp://example.com/photos/remote.jpg",
                Extension = ".jpg",
                Size = 4096
            },
            new FileSystemEntry
            {
                Name = "smb.jpg",
                FullPath = "smb://nas.local/share/smb.jpg",
                Extension = ".jpg",
                Size = 4096
            },
            new FileSystemEntry
            {
                Name = "unc.jpg",
                FullPath = @"\\nas\share\unc.jpg",
                Extension = ".jpg",
                Size = 4096
            },
            new FileSystemEntry
            {
                Name = "virtual.jpg",
                FullPath = Path.Combine(Path.GetTempPath(), "virtual.jpg"),
                Extension = ".jpg",
                Size = 4096,
                IsVirtual = true
            }
        };

        foreach (var entry in entries)
        {
            Assert.False(InfoPanelView.IsLocalMaterializedFile(entry));
            Assert.False(InfoPanelView.CanHash(entry));

            var view = new InfoPanelView(entry, embedded: true);
            view.ConfigureForTesting(
                uiPost: action => action(),
                imageExists: (_, _) => throw new InvalidOperationException("Must not probe cloud/remote files."),
                hashCalculator: (_, _, _) => throw new InvalidOperationException("Must not hash cloud/remote files."));

            view.MountForTesting();
            try
            {
                Assert.Equal(0, view.FileProbeInvocationCount);
                Assert.Equal(0, view.HashComputeInvocationCount);
                Assert.Null(view.ResolvedImagePreviewPath);
                Assert.Null(view.CurrentSha256);

                var hashRow = view.BuildHashRowForTesting();
                Assert.Equal("info-field-row", hashRow.Class.Text);
                Assert.DoesNotContain(hashRow.Children.OfType<Div>(),
                    d => d.Class.Text?.Contains("info-hash-btn", StringComparison.Ordinal) == true
                      || d.Class.Text?.Contains("info-hash-copy", StringComparison.Ordinal) == true);
            }
            finally
            {
                view.UnmountForTesting();
            }
        }
    }

    private static string CreateTempJpg(string suffix = "")
    {
        var path = Path.Combine(Path.GetTempPath(), $"fkfinder-infopanel-{suffix}-{Guid.NewGuid():N}.jpg");
        File.WriteAllBytes(path, SampleJpgBytes);
        return path;
    }

    private static FileSystemEntry CreateEntry(string path, long size) => new()
    {
        Name = Path.GetFileName(path),
        FullPath = path,
        Extension = Path.GetExtension(path),
        Size = size,
        Created = DateTime.UtcNow,
        LastModified = DateTime.UtcNow
    };

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static async Task WaitAsync(Task task, int timeoutMs = 5000)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false);
        Assert.Same(task, completed);
        await task.ConfigureAwait(false);
    }

    private static Div? FindFirstDiv(Node node, Func<Div, bool> predicate)
    {
        if (node is Div div)
        {
            if (predicate(div)) return div;
            foreach (var child in div.Children)
            {
                var found = FindFirstDiv(child, predicate);
                if (found != null) return found;
            }
        }
        return null;
    }
}
