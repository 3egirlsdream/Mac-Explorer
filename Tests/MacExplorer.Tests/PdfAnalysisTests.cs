using System.Diagnostics;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "PdfAnalysis")]
public sealed class PdfAnalysisTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("MACEXPLORER_TEST_ROOT") ?? Path.GetTempPath(), $"pdf-analysis-{Guid.NewGuid():N}");
    private readonly AiTagService _tags;
    private readonly SettingsService _settings;
    private readonly BackgroundTaskManager _tasks = new();
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public PdfAnalysisTests()
    {
        Directory.CreateDirectory(_root);
        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "index.db"));
        using (var connection = factory.GetConnection()) SqliteSchema.Initialize(connection);
        _tags = new AiTagService(factory);
        _settings = new SettingsService(factory);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task CacheIsSharedAcrossTabs_AndChangedFileReplacesOldText()
    {
        var entry = FileEntry("book.PDF");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var extractor = new Extractor(async (_, ct) => { entered.TrySetResult(); await release.Task.WaitAsync(ct); return Texts("旧版正文"); });
        using var service = new PdfAnalysisService(extractor, _tags);
        var first = Vm(service).TriggerImageAnalysisAsync([entry], _root, TestToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        var second = Vm(service).TriggerImageAnalysisAsync([entry], _root, TestToken);
        release.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(1, extractor.Calls);
        Assert.Equal([entry.FullPath], await _tags.SearchByTagAsync("正文"));
        await Vm(service).TriggerImageAnalysisAsync([entry], _root, TestToken);
        Assert.Equal(1, extractor.Calls);
        File.SetLastWriteTime(entry.FullPath, entry.LastModified.AddSeconds(5));
        extractor.Extract = (_, _) => Task.FromResult(Texts("新版内容"));
        await Vm(service).TriggerImageAnalysisAsync([Entry(entry.FullPath)], _root, TestToken);
        Assert.Equal(2, extractor.Calls);
        Assert.Empty(await _tags.SearchByTagAsync("旧版"));
        Assert.Single(await _tags.SearchByTagAsync("新版"));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task DifferentDocumentsShareOneExtractionSlot_AndWaitingRequestCanCancel()
    {
        var first = FileEntry("first.pdf");
        var second = FileEntry("second.pdf");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var extractor = new Extractor(async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Texts("串行处理");
        });
        using var service = new PdfAnalysisService(extractor, _tags);
        var running = service.AnalyzeAsync(first.FullPath, first.LastModified.Ticks, null, TestToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        using var waitingToken = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var waiting = service.AnalyzeAsync(second.FullPath, second.LastModified.Ticks, null, waitingToken.Token);
        Assert.Equal(1, extractor.Calls);
        waitingToken.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        release.SetResult();
        await running;
        Assert.False(await _tags.IsFileAnalyzedAsync(second.FullPath, second.LastModified.Ticks));
        await service.AnalyzeAsync(second.FullPath, second.LastModified.Ticks, null, TestToken);
        Assert.Equal(2, extractor.Calls);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task FailuresContinue_EmptyFilesComplete_AndMissingFilesAreCleaned()
    {
        var bad = FileEntry("bad.pdf");
        var blank = FileEntry("blank.pdf");
        var good = FileEntry("good.pdf");
        var extractor = new Extractor((path, _) => path == bad.FullPath
            ? throw new IOException("damaged") : Task.FromResult(path == blank.FullPath ? Texts() : Texts("采购订单", "采购订单")));
        using var service = new PdfAnalysisService(extractor, _tags);
        var vm = Vm(service);
        await vm.TriggerImageAnalysisAsync([bad, blank, good], _root, TestToken);
        Assert.False(await _tags.IsFileAnalyzedAsync(bad.FullPath, bad.LastModified.Ticks));
        Assert.True(await _tags.IsFileAnalyzedAsync(blank.FullPath, blank.LastModified.Ticks));
        Assert.Equal([good.FullPath], await _tags.SearchByTagAsync("采购"));
        Assert.Equal(BackgroundTaskState.Failed, Assert.Single(_tasks.Tasks).State);
        Assert.Contains("bad.pdf", _tasks.Tasks[0].ErrorDetail);
        // An empty/filtered listing must retain a PDF that still exists.
        await vm.TriggerImageAnalysisAsync([], _root, TestToken);
        Assert.Single(await _tags.SearchByTagAsync("采购"));
        File.Delete(good.FullPath);
        await vm.TriggerImageAnalysisAsync([], _root, TestToken);
        Assert.Empty(await _tags.SearchByTagAsync("采购"));
    }

    [Theory]
    [InlineData("navigation")]
    [InlineData("setting")]
    [InlineData("task")]
    [Trait("Kind", "Unit")]
    public async Task CancellationDoesNotCommit_AndCanRetry(string source)
    {
        var entry = FileEntry("cancel.pdf");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var extractor = new Extractor(async (_, ct) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return Texts(); });
        using var service = new PdfAnalysisService(extractor, _tags);
        using var navigation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var vm = Vm(service);
        var running = vm.TriggerImageAnalysisAsync([entry], _root, navigation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        if (source == "navigation") navigation.Cancel();
        else if (source == "setting") Vm(service).IsAiAnalysisEnabled = false; // another tab
        else _tasks.CancelTask(Assert.Single(_tasks.Tasks).Id);
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        Assert.False(await _tags.IsFileAnalyzedAsync(entry.FullPath, entry.LastModified.Ticks));
        if (source == "task") Assert.Equal(BackgroundTaskState.Cancelled, Assert.Single(_tasks.Tasks).State);
        else Assert.Empty(_tasks.Tasks);
        vm.IsAiAnalysisEnabled = false;
        vm.IsAiAnalysisEnabled = true;
        extractor.Extract = (_, _) => Task.FromResult(Texts("重试成功"));
        await vm.TriggerImageAnalysisAsync([entry], _root, TestToken);
        Assert.Single(await _tags.SearchByTagAsync("重试"));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task CopyRefreshReplacesImageAnalysisWithoutLeavingAUserCancelledTask()
    {
        var original = FileEntry("iis.png");
        var copy = FileEntry("iis-copy.png");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var images = new ImageAnalyzer(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return new ImageAnalysisResult();
        });
        var vm = new AiViewModel(aiTagService: _tags, taskManager: _tasks, settingsService: _settings,
            imageAnalysisService: images, isAnalysisSupported: true);
        var first = vm.TriggerImageAnalysisAsync([original], _root, TestToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        var refreshed = vm.TriggerImageAnalysisAsync([original, copy], _root, TestToken);
        await Task.WhenAll(first, refreshed).WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        Assert.Equal(BackgroundTaskState.Completed, Assert.Single(_tasks.Tasks).State);
        Assert.True(await _tags.IsFileAnalyzedAsync(original.FullPath, original.LastModified.Ticks));
        Assert.True(await _tags.IsFileAnalyzedAsync(copy.FullPath, copy.LastModified.Ticks));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task UserCancellingImageAnalysisKeepsTheCancelledTask()
    {
        var entry = FileEntry("user-cancel.png");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var images = new ImageAnalyzer(async (_, ct) =>
        {
            entered.SetResult(); await Task.Delay(Timeout.Infinite, ct); return new ImageAnalysisResult();
        });
        var vm = new AiViewModel(aiTagService: _tags, taskManager: _tasks, settingsService: _settings,
            imageAnalysisService: images, isAnalysisSupported: true);
        var running = vm.TriggerImageAnalysisAsync([entry], _root, TestToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        _tasks.CancelTask(Assert.Single(_tasks.Tasks).Id);
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        Assert.Equal(BackgroundTaskState.Cancelled, Assert.Single(_tasks.Tasks).State);
        Assert.False(await _tags.IsFileAnalyzedAsync(entry.FullPath, entry.LastModified.Ticks));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task ImageHelperTimeoutIsAFailureRatherThanUserCancellation()
    {
        var entry = FileEntry("timeout.png");
        var images = new ImageAnalyzer((_, _) => throw new TaskCanceledException("helper timed out"));
        var vm = new AiViewModel(aiTagService: _tags, taskManager: _tasks, settingsService: _settings,
            imageAnalysisService: images, isAnalysisSupported: true);
        await vm.TriggerImageAnalysisAsync([entry], _root, TestToken);
        var task = Assert.Single(_tasks.Tasks);
        Assert.Equal(BackgroundTaskState.Failed, task.State);
        Assert.Contains("helper timed out", task.ErrorDetail);
        Assert.False(await _tags.IsFileAnalyzedAsync(entry.FullPath, entry.LastModified.Ticks));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task ModifiedDuringExtractionIsNotCommitted_AndRemoteEntriesAreIgnored()
    {
        var entry = FileEntry("changed.pdf");
        var extractor = new Extractor((path, _) =>
        {
            File.SetLastWriteTime(path, entry.LastModified.AddSeconds(5));
            return Task.FromResult(Texts("过时结果"));
        });
        using var service = new PdfAnalysisService(extractor, _tags);
        await Vm(service).TriggerImageAnalysisAsync([entry,
            new() { FullPath = "sftp://host/remote.pdf", Extension = ".pdf" },
            new() { FullPath = Path.Combine(_root, "virtual.pdf"), Extension = ".pdf", IsVirtual = true }], _root, TestToken);
        Assert.Equal(1, extractor.Calls);
        Assert.Empty(await _tags.SearchByTagAsync("过时"));
        Assert.False(await _tags.IsFileAnalyzedAsync(entry.FullPath, entry.LastModified.Ticks));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task PdfTagsSurviveRename_AndDeleteWithDirectoryPrefix()
    {
        var entry = FileEntry("rename.pdf");
        using var service = new PdfAnalysisService(new Extractor((_, _) => Task.FromResult(Texts("目录检索"))), _tags);
        await service.AnalyzeAsync(entry.FullPath, entry.LastModified.Ticks, null, TestToken);
        var renamed = Path.Combine(_root, "renamed.pdf");
        File.Move(entry.FullPath, renamed);
        await _tags.UpdateFilePathAsync(entry.FullPath, renamed);
        Assert.Equal([renamed], await _tags.SearchByTagAsync("目录"));
        await _tags.DeleteAnalysisForPathPrefixAsync(_root);
        Assert.Empty(await _tags.SearchByTagAsync("目录"));
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task NativeHelperExtractsTextScansAndMixedPages_AndRejectsInvalidDocuments()
    {
        var repo = PluginTestEnvironment.Repository;
        var fixtures = Path.Combine(_root, "fixtures");
        await RunAsync("/usr/bin/xcrun", ["swift", Path.Combine(repo, "Tools/Testing/PdfFixtures.swift"), fixtures]);
        var helper = Path.Combine(PluginTestEnvironment.ApplicationOutput, "MacExplorer.ImageAnalysis");
        var extractor = new MacPdfTextExtractionService(helper, TimeSpan.FromSeconds(60));
        using var service = new PdfAnalysisService(extractor, _tags);
        foreach (var name in new[] { "text.pdf", "scan.pdf", "mixed.pdf", "blank.pdf" })
        {
            var entry = Entry(Path.Combine(fixtures, name));
            var updates = new List<PdfAnalysisProgress>();
            await service.AnalyzeAsync(entry.FullPath, entry.LastModified.Ticks, new ProgressSink(updates.Add), TestToken);
            Assert.True(await _tags.IsFileAnalyzedAsync(entry.FullPath, entry.LastModified.Ticks));
            Assert.Equal(updates[^1].TotalPages, updates[^1].CompletedPages);
            var tags = await _tags.GetTagsForFileAsync(entry.FullPath);
            if (name == "blank.pdf") Assert.Empty(tags);
            if (name is "text.pdf" or "mixed.pdf") Assert.Contains(tags, t => t.TagValue.Contains("原生文字测试"));
            if (name is "scan.pdf" or "mixed.pdf") Assert.Contains(tags, t => t.TagValue.Contains("4826"));
        }
        Assert.Equal(2, (await _tags.SearchByTagAsync("Native invoice")).Count);
        Assert.Equal(2, (await _tags.SearchByTagAsync("4826")).Count);
        foreach (var name in new[] { "locked.pdf", "corrupt.pdf", "oversized.pdf" })
        {
            var entry = Entry(Path.Combine(fixtures, name));
            await Assert.ThrowsAsync<IOException>(() => service.AnalyzeAsync(entry.FullPath, entry.LastModified.Ticks, null, TestToken));
            Assert.False(await _tags.IsFileAnalyzedAsync(entry.FullPath, entry.LastModified.Ticks));
        }
        // Existing image invocation/protocol still produces OCR text.
        var imageJson = await RunAsync(helper, [Path.Combine(fixtures, "scan.png")]);
        Assert.Contains("4826", imageJson);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task FailedBatchKeepsAnExactCountAndOnlyABoundedErrorSampleInHistory()
    {
        var entries = Enumerable.Range(0, 50).Select(n => FileEntry($"bad-{n:D2}.pdf")).ToArray();
        var extractor = new Extractor((_, _) => throw new IOException(new string('x', 8000)));
        using var service = new PdfAnalysisService(extractor, _tags);
        await Vm(service).TriggerImageAnalysisAsync(entries, _root, TestToken);
        var task = Assert.Single(_tasks.Tasks);
        Assert.Equal(BackgroundTaskState.Failed, task.State);
        Assert.Contains("50", task.ErrorMessage);
        Assert.Contains("bad-00.pdf", task.ErrorDetail);
        Assert.DoesNotContain("bad-49.pdf", task.ErrorDetail);
        Assert.True(task.ErrorDetail!.Length < 42_000);
    }

    [Theory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Kind", "Integration")]
    public async Task HungHelperIsKilledOnTimeoutOrCancellation(bool cancel)
    {
        var pidPath = Path.Combine(_root, "pid");
        var helper = Path.Combine(_root, "hung-helper");
        await File.WriteAllTextAsync(helper, $"#!/bin/sh\necho $$ > '{pidPath}'\nexec /bin/sleep 30\n", TestToken);
        File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var service = new MacPdfTextExtractionService(helper, TimeSpan.FromSeconds(3));
        var running = service.ExtractAsync("ignored.pdf", null, cancellation.Token);
        if (cancel)
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
            startup.CancelAfter(TimeSpan.FromSeconds(10));
            while (!File.Exists(pidPath) && !running.IsCompleted) await Task.Delay(10, startup.Token);
            Assert.True(File.Exists(pidPath), "Helper did not reach startup before timeout.");
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
        else await Assert.ThrowsAsync<TimeoutException>(() => running);
        var pid = int.Parse(await File.ReadAllTextAsync(pidPath, TestToken));
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Kind", "Unit")]
    public async Task ImageAnalysisHungHelperIsKilledOnTimeoutOrCancellation(bool cancel)
    {
        using var features = new GrantedFeatureAccess();
        var image = Path.Combine(_root, "sample.png");
        await File.WriteAllBytesAsync(image, [0x89, 0x50, 0x4E, 0x47], TestToken);
        var pidPath = Path.Combine(_root, "img-pid");
        var envPath = Path.Combine(_root, "img-env");
        var helper = Path.Combine(_root, "hung-image-helper");
        await File.WriteAllTextAsync(helper,
            $"#!/bin/sh\nprintf '%s' \"${MacHelperProcessGuard.ExitWithParentEnvVar}\" > '{envPath}'\necho $$ > '{pidPath}'\nexec /bin/sleep 30\n",
            TestToken);
        File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var service = new MacImageAnalysisService(helper, TimeSpan.FromSeconds(2));
        var running = service.AnalyzeImageAsync(image, cancellation.Token);
        if (cancel)
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
            startup.CancelAfter(TimeSpan.FromSeconds(10));
            while (!File.Exists(pidPath) && !running.IsCompleted) await Task.Delay(10, startup.Token);
            Assert.True(File.Exists(pidPath), "Helper did not reach startup before timeout.");
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
        else
        {
            await Assert.ThrowsAsync<TimeoutException>(() => running);
        }

        Assert.Equal("1", await File.ReadAllTextAsync(envPath, TestToken));
        var pid = int.Parse(await File.ReadAllTextAsync(pidPath, TestToken));
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task SwiftParentLifecycleGuardExitsWhenParentPipeClosesOrParentIsKilled()
    {
        var repo = PluginTestEnvironment.Repository;
        var stubSwift = Path.Combine(_root, "SleepStub.swift");
        var guardBinary = Path.Combine(_root, "helper-guard-test");
        await File.WriteAllTextAsync(stubSwift,
            """
            import Foundation
            if CommandLine.arguments.count > 1 {
                try? "ready".write(toFile: CommandLine.arguments[1], atomically: true, encoding: .utf8)
            }
            Thread.sleep(forTimeInterval: 30)
            """, TestToken);
        var helperSource = Path.Combine(repo, "Platforms/MacOS/HelperFileAccess.swift");
        var combinedSwift = Path.Combine(_root, "main.swift");
        await File.WriteAllTextAsync(combinedSwift,
            await File.ReadAllTextAsync(helperSource, TestToken) + "\n" + await File.ReadAllTextAsync(stubSwift, TestToken),
            TestToken);
        await RunAsync("/usr/bin/xcrun", ["swiftc", "-O", combinedSwift, "-o", guardBinary]);

        // 1. Closing the parent-bound stdin pipe exits the helper promptly.
        var pipeReadyPath = Path.Combine(_root, "pipe-ready");
        var start = new ProcessStartInfo(guardBinary)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(pipeReadyPath);
        MacHelperProcessGuard.ConfigureParentBoundHelper(start);
        using (var process = Process.Start(start)!)
        {
            using var waitReady = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
            waitReady.CancelAfter(TimeSpan.FromSeconds(10));
            while (!File.Exists(pipeReadyPath) && !process.HasExited) await Task.Delay(15, waitReady.Token);
            Assert.True(File.Exists(pipeReadyPath), "Guard binary did not reach ready state.");
            process.StandardInput.Close();
            await process.WaitForExitAsync(TestToken).WaitAsync(TimeSpan.FromSeconds(5), TestToken);
            Assert.True(process.HasExited);
        }

        // 2. Hard-killing an intermediate parent (SIGKILL) also terminates the child helper.
        var childPidPath = Path.Combine(_root, "grandchild-pid");
        var childReadyPath = Path.Combine(_root, "grandchild-ready");
        var parentScript = Path.Combine(_root, "parent-launcher.sh");
        await File.WriteAllTextAsync(parentScript,
            $"#!/bin/sh\n{MacHelperProcessGuard.ExitWithParentEnvVar}=1 '{guardBinary}' '{childReadyPath}' < /dev/null &\necho $! > '{childPidPath}'\nexec /bin/sleep 30\n",
            TestToken);
        File.SetUnixFileMode(parentScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var parent = Process.Start(new ProcessStartInfo(parentScript) { UseShellExecute = false })!;
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
            wait.CancelAfter(TimeSpan.FromSeconds(10));
            while (!File.Exists(childReadyPath) || !File.Exists(childPidPath) || string.IsNullOrWhiteSpace(await File.ReadAllTextAsync(childPidPath, wait.Token)))
                await Task.Delay(20, wait.Token);
            var childPid = int.Parse((await File.ReadAllTextAsync(childPidPath, TestToken)).Trim());
            parent.Kill(entireProcessTree: false);
            await parent.WaitForExitAsync(TestToken);

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                try { _ = Process.GetProcessById(childPid); }
                catch (ArgumentException) { return; }
                await Task.Delay(25, TestToken);
            }
            Assert.Fail($"Grandchild helper {childPid} survived parent SIGKILL.");
        }
        finally
        {
            if (!parent.HasExited) parent.Kill(entireProcessTree: true);
        }
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task DirectExtractionsShareOneHelperAndQueuedCancellationDoesNotLaunchAnother()
    {
        var pids = Path.Combine(_root, "helper-pids");
        var helper = Path.Combine(_root, "serial-helper");
        await File.WriteAllTextAsync(helper, $"#!/bin/sh\necho $$ >> '{pids}'\nexec /bin/sleep 30\n", TestToken);
        File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var extractor = new MacPdfTextExtractionService(helper, TimeSpan.FromSeconds(10));
        using var firstCancel = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var first = extractor.ExtractAsync("first.pdf", ct: firstCancel.Token);
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
            startup.CancelAfter(TimeSpan.FromSeconds(5));
            while (!File.Exists(pids)) await Task.Delay(10, startup.Token);
            using var queuedCancel = new CancellationTokenSource();
            var second = extractor.ExtractAsync("second.pdf", ct: queuedCancel.Token);
            queuedCancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(2), TestToken));
            Assert.Single(await File.ReadAllLinesAsync(pids, TestToken));
        }
        finally
        {
            firstCancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task BrokenProgressTerminatesTheHelperWithoutWaitingForItsIdleTimeout()
    {
        var pidPath = Path.Combine(_root, "broken-progress-pid");
        var helper = Path.Combine(_root, "broken-progress-helper");
        await File.WriteAllTextAsync(helper,
            $"#!/bin/sh\necho $$ > '{pidPath}'\nprintf 'PDF_PROGRESS invalid-json\\n' >&2\nexec /bin/sleep 30\n", TestToken);
        File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var extractor = new MacPdfTextExtractionService(helper, TimeSpan.FromSeconds(15));
        await Assert.ThrowsAsync<IOException>(() => extractor.ExtractAsync("ignored.pdf", ct: TestToken)
            .WaitAsync(TimeSpan.FromSeconds(3), TestToken));
        var pid = int.Parse(await File.ReadAllTextAsync(pidPath, TestToken));
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
    }

    private AiViewModel Vm(PdfAnalysisService service) => new(aiTagService: _tags, taskManager: _tasks, settingsService: _settings, pdfAnalysisService: service, isAnalysisSupported: true);
    private FileSystemEntry FileEntry(string name) { var path = Path.Combine(_root, name); File.WriteAllText(path, "fixture"); return Entry(path); }
    private static FileSystemEntry Entry(string path) => new() { FullPath = path, Name = Path.GetFileName(path), Extension = Path.GetExtension(path), LastModified = File.GetLastWriteTime(path) };
    private static IReadOnlyList<RecognizedText> Texts(params string[] values) => values.Select(t => new RecognizedText { Text = t, Confidence = 1 }).ToList();
    private sealed class ImageAnalyzer(Func<string, CancellationToken, Task<ImageAnalysisResult>> analyze) : IImageAnalysisService
    {
        public Task<ImageAnalysisResult> AnalyzeImageAsync(string path, CancellationToken ct = default) => analyze(path, ct);
        public float ComputeFaceDistance(byte[] first, byte[] second) => 0;
    }
    private sealed class Extractor(Func<string, CancellationToken, Task<IReadOnlyList<RecognizedText>>> extract) : IPdfTextExtractionService
    {
        public int Calls;
        public Func<string, CancellationToken, Task<IReadOnlyList<RecognizedText>>> Extract = extract;
        public Task<IReadOnlyList<RecognizedText>> ExtractAsync(string path, IProgress<PdfAnalysisProgress>? progress, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Extract(path, ct);
        }
    }
    private sealed class ProgressSink(Action<PdfAnalysisProgress> report) : IProgress<PdfAnalysisProgress>
    {
        public void Report(PdfAnalysisProgress progress) => report(progress);
    }
    private static async Task<string> RunAsync(string executable, string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestToken);
        var error = process.StandardError.ReadToEndAsync(TestToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(TestToken); } }
        Assert.True(process.ExitCode == 0, await error);
        return await output;
    }
    public void Dispose() { _tags.Dispose(); _settings.Dispose(); Directory.Delete(_root, true); }

}
