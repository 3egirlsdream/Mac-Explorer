using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Trait("Area", "BatchRename")]
[Trait("Kind", "Unit")]
[Collection("AwAUIViewsAndDialogs")]
public sealed class BatchRenameSafetyParityTests
{
    private static readonly Action<Action> SyncUi = static action => action();

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("..\\escape.txt")]
    [InlineData("sub/evil.txt")]
    [InlineData("sub\\evil.txt")]
    [InlineData("bad:name.txt")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("   ")]
    public async Task UnsafeTargetNamesAreBlockedFromExecutionAndNeverEscapeDirectory(string unsafeTarget)
    {
        using var access = new FeatureAccessScope(allowed: true);
        using var env = new TempRenameFixture();
        var sub = env.Subdirectory("work");
        var entry = await env.CreateFileAsync("work/alpha.txt", "ALPHA");

        var (rename, history, operation) = env.CreateServices();
        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            rename, operation, history, settingsService: null,
            [entry], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotEqual(0, modalId);
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            // 1. Attempt via template rule targeting full filename so the final name is actually unsafeTarget
            content.SetSelectedRuleType(BatchRenameRuleType.Template);
            content.MutateSelectedRule(r =>
            {
                r.Target = RenameTarget.FullName;
                r.TemplateText = unsafeTarget;
            });
            await AwaitPreviewAsync(content);

            Assert.NotNull(content.CurrentPlan);
            Assert.Equal(unsafeTarget, content.PreviewRows[0].Item.NewName);
            Assert.False(content.CurrentPlan!.CanExecute);
            Assert.False(content.CanApply);
            Assert.True(content.PreviewRows[0].HasIssue);

            var ruleExec = await content.ExecuteAsync();
            Assert.Null(ruleExec);
            Assert.True(File.Exists(entry.FullPath));
            Assert.Equal("ALPHA", await File.ReadAllTextAsync(entry.FullPath));
            Assert.Single(Directory.GetFiles(sub));
            Assert.Empty(Directory.GetFiles(env.Root));

            // 2. Attempt via manual per-row name override
            content.SetManualName(entry.FullPath, unsafeTarget);
            await AwaitPreviewAsync(content);

            Assert.Equal(unsafeTarget, content.PreviewRows[0].Item.NewName);
            Assert.False(content.CurrentPlan!.CanExecute);
            Assert.False(content.CanApply);
            Assert.True(content.PreviewRows[0].HasIssue);

            var manualExec = await content.ExecuteAsync();
            Assert.Null(manualExec);
            Assert.True(File.Exists(entry.FullPath));
            Assert.Empty(Directory.GetFiles(env.Root));
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("   ")]
    public async Task EmptyDotAndWhitespaceFinalNamesAreRejectedAcrossTemplateExtensionlessFolderAndManual(string unsafeTarget)
    {
        using var access = new FeatureAccessScope(allowed: true);
        using var env = new TempRenameFixture();
        var sub = env.Subdirectory("work");
        var fileWithExt = await env.CreateFileAsync("work/alpha.txt", "ALPHA");
        var extensionlessFile = await env.CreateFileAsync("work/plain", "PLAIN");
        var folderPath = env.Subdirectory("work/folder");
        var folderEntry = (await env.Files.GetEntryAsync(folderPath))!;

        var (rename, history, operation) = env.CreateServices();

        // Direct defense-in-depth check rejects empty/dot/dotdot/whitespace and path escapes
        Assert.NotNull(AwBatchRenameDialog.ValidateSafeTargetName(sub, unsafeTarget, Path.Combine(sub, unsafeTarget)));
        Assert.NotNull(AwBatchRenameDialog.ValidateSafeTargetName(sub, "safe.txt", Path.Combine(env.Root, "safe.txt")));

        // 1. Extensionless file with default RenameTarget.Name -> final name is literally unsafeTarget
        var (plainModalId, plainContent) = AwBatchRenameDialog.ShowForTest(
            rename, operation, history, settingsService: null,
            [extensionlessFile], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            await AwaitPreviewAsync(plainContent!);
            plainContent!.SetSelectedRuleType(BatchRenameRuleType.Template);
            plainContent.MutateSelectedRule(r => r.TemplateText = unsafeTarget);
            await AwaitPreviewAsync(plainContent);

            Assert.Equal(unsafeTarget, plainContent.PreviewRows[0].Item.NewName);
            Assert.False(plainContent.CurrentPlan!.CanExecute);
            Assert.False(plainContent.CanApply);
            Assert.True(plainContent.PreviewRows[0].HasIssue);
            Assert.Null(await plainContent.ExecuteAsync());
            Assert.True(File.Exists(extensionlessFile.FullPath));
            Assert.Empty(Directory.GetFiles(env.Root));
        }
        finally
        {
            if (plainModalId != 0) AwModalHost.Close(plainModalId);
        }

        // 2. Directory with default RenameTarget.Name -> final name is literally unsafeTarget
        var (dirModalId, dirContent) = AwBatchRenameDialog.ShowForTest(
            rename, operation, history, settingsService: null,
            [folderEntry], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            await AwaitPreviewAsync(dirContent!);
            dirContent!.SetSelectedRuleType(BatchRenameRuleType.Template);
            dirContent.MutateSelectedRule(r => r.TemplateText = unsafeTarget);
            await AwaitPreviewAsync(dirContent);

            Assert.Equal(unsafeTarget, dirContent.PreviewRows[0].Item.NewName);
            Assert.False(dirContent.CurrentPlan!.CanExecute);
            Assert.False(dirContent.CanApply);
            Assert.True(dirContent.PreviewRows[0].HasIssue);
            Assert.Null(await dirContent.ExecuteAsync());
            Assert.True(Directory.Exists(folderPath));
        }
        finally
        {
            if (dirModalId != 0) AwModalHost.Close(dirModalId);
        }

        // 3. Rule chain stripping extension then applying Template(Name) + manual override on file with extension
        var (chainModalId, chainContent) = AwBatchRenameDialog.ShowForTest(
            rename, operation, history, settingsService: null,
            [fileWithExt], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            await AwaitPreviewAsync(chainContent!);
            chainContent!.SetSelectedRuleType(BatchRenameRuleType.Extension);
            chainContent.MutateSelectedRule(r => r.ExtensionText = "");
            chainContent.AddRule(new BatchRenameRule
            {
                Type = BatchRenameRuleType.Template,
                Target = RenameTarget.Name,
                TemplateText = unsafeTarget
            });
            await AwaitPreviewAsync(chainContent);

            Assert.Equal(unsafeTarget, chainContent.PreviewRows[0].Item.NewName);
            Assert.False(chainContent.CurrentPlan!.CanExecute);
            Assert.False(chainContent.CanApply);
            Assert.True(chainContent.PreviewRows[0].HasIssue);
            Assert.Null(await chainContent.ExecuteAsync());

            chainContent.SetManualName(fileWithExt.FullPath, unsafeTarget);
            await AwaitPreviewAsync(chainContent);

            Assert.Equal(unsafeTarget, chainContent.PreviewRows[0].Item.NewName);
            Assert.False(chainContent.CurrentPlan!.CanExecute);
            Assert.False(chainContent.CanApply);
            Assert.True(chainContent.PreviewRows[0].HasIssue);
            Assert.Null(await chainContent.ExecuteAsync());
            Assert.True(File.Exists(fileWithExt.FullPath));
            Assert.Equal("ALPHA", await File.ReadAllTextAsync(fileWithExt.FullPath));
            Assert.Empty(Directory.GetFiles(env.Root));
        }
        finally
        {
            if (chainModalId != 0) AwModalHost.Close(chainModalId);
        }
    }

    [Fact]
    public async Task TemplatePreservingExtensionDistinguishesSafeInDirectoryNamesFromPathEscapes()
    {
        using var access = new FeatureAccessScope(allowed: true);
        using var env = new TempRenameFixture();
        var sub = env.Subdirectory("work");
        var entry = await env.CreateFileAsync("work/alpha.txt", "ALPHA");
        var (rename, history, operation) = env.CreateServices();

        // 1. Even when preserving extension (.txt), traversal / separator / colon stems stay blocked
        var (blockedId, blockedContent) = AwBatchRenameDialog.ShowForTest(
            rename, operation, history, settingsService: null,
            [entry], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            await AwaitPreviewAsync(blockedContent!);
            blockedContent!.SetSelectedRuleType(BatchRenameRuleType.Template);
            foreach (var dangerousStem in new[] { "../escape", "..\\escape", "sub/evil", "sub\\evil", "bad:name" })
            {
                blockedContent.MutateSelectedRule(r => r.TemplateText = dangerousStem);
                await AwaitPreviewAsync(blockedContent);

                Assert.False(blockedContent.CurrentPlan!.CanExecute);
                Assert.False(blockedContent.CanApply);
                Assert.True(blockedContent.PreviewRows[0].HasIssue);
                Assert.Null(await blockedContent.ExecuteAsync());
            }
            Assert.True(File.Exists(entry.FullPath));
            Assert.Empty(Directory.GetFiles(env.Root));
        }
        finally
        {
            if (blockedId != 0) AwModalHost.Close(blockedId);
        }

        // 2. Template(Target=Name) on alpha.txt preserves ".txt", yielding distinct in-directory filenames
        //    ("..txt", "...txt", "   .txt") rather than "." / ".." / "   "; verify final path never escapes work/.
        var normalizedSub = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sub));
        foreach (var (stemTemplate, expectedFinalName) in new[] { (".", "..txt"), ("..", "...txt"), ("   ", "   .txt") })
        {
            var currentEntry = (await env.Files.GetEntryAsync(entry.FullPath))!;
            var (modalId, content) = AwBatchRenameDialog.ShowForTest(
                rename, operation, history, settingsService: null,
                [currentEntry], postToUi: SyncUi, previewDebounceMs: 0);
            try
            {
                await AwaitPreviewAsync(content!);
                content!.SetSelectedRuleType(BatchRenameRuleType.Template);
                content.MutateSelectedRule(r => r.TemplateText = stemTemplate);
                await AwaitPreviewAsync(content);

                var item = content.PreviewRows[0].Item;
                Assert.Equal(expectedFinalName, item.NewName);
                Assert.Null(AwBatchRenameDialog.ValidateSafeTargetName(item.DirectoryPath, item.NewName, item.NewPath));

                var normalizedTarget = Path.GetFullPath(item.NewPath);
                var targetParent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(normalizedTarget) ?? string.Empty);
                Assert.Equal(normalizedSub, targetParent);
                Assert.Equal(expectedFinalName, Path.GetFileName(normalizedTarget));

                Assert.True(content.CurrentPlan!.CanExecute);
                Assert.True(content.CanApply);

                var result = await content.ExecuteAsync();
                Assert.NotNull(result);
                Assert.Equal(1, result!.SuccessCount);
                Assert.True(File.Exists(normalizedTarget));
                Assert.Equal("ALPHA", await File.ReadAllTextAsync(normalizedTarget));
                Assert.Single(Directory.GetFiles(sub));
                Assert.Empty(Directory.GetFiles(env.Root));

                Assert.True(await content.UndoAsync());
                Assert.True(File.Exists(entry.FullPath));
                Assert.Equal("ALPHA", await File.ReadAllTextAsync(entry.FullPath));
            }
            finally
            {
                if (modalId != 0) AwModalHost.Close(modalId);
            }
        }
    }

    [Fact]
    public async Task DuplicateTargetsAndExistingCollisionsBlockExecutionUntilResolved()
    {
        using var access = new FeatureAccessScope(allowed: true);
        using var env = new TempRenameFixture();
        var a = await env.CreateFileAsync("a.txt", "A");
        var b = await env.CreateFileAsync("b.txt", "B");
        var existing = await env.CreateFileAsync("taken.txt", "EXISTING");

        var (rename, history, operation) = env.CreateServices();
        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            rename, operation, history, settingsService: null,
            [a, b], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            // Both map to taken.txt -> existing collision + intra-batch duplicate
            content.SetSelectedRuleType(BatchRenameRuleType.Template);
            content.MutateSelectedRule(r => r.TemplateText = "taken");
            await AwaitPreviewAsync(content);

            Assert.False(content.CurrentPlan!.CanExecute);
            Assert.False(content.CanApply);
            Assert.All(content.PreviewRows, row => Assert.True(row.Item.HasConflict));
            Assert.Null(await content.ExecuteAsync());
            Assert.Equal("EXISTING", await File.ReadAllTextAsync(existing.FullPath));

            // Auto-resolve conflicts -> produces taken (2).txt and taken (3).txt without touching taken.txt
            content.ResolveConflicts();
            await AwaitPreviewAsync(content);

            Assert.True(content.CurrentPlan!.CanExecute);
            Assert.True(content.CanApply);
            Assert.Equal(new[] { "taken (2).txt", "taken (3).txt" }, content.PreviewRows.Select(r => r.NewName));

            var result = await content.ExecuteAsync();
            Assert.NotNull(result);
            Assert.Equal(2, result!.SuccessCount);
            Assert.Equal(0, result.FailedCount);
            Assert.Equal("EXISTING", await File.ReadAllTextAsync(existing.FullPath));
            Assert.Equal("A", await File.ReadAllTextAsync(Path.Combine(env.Root, "taken (2).txt")));
            Assert.Equal("B", await File.ReadAllTextAsync(Path.Combine(env.Root, "taken (3).txt")));
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Fact]
    public async Task ExcludeConflictsExcludesOnlyConflictingRowsAndRenamesSafeRows()
    {
        using var access = new FeatureAccessScope(allowed: true);
        using var env = new TempRenameFixture();
        var a = await env.CreateFileAsync("a.txt", "A");
        var b = await env.CreateFileAsync("b.txt", "B");
        var occupied = await env.CreateFileAsync("pre-a.txt", "OCCUPIED");

        var (rename, history, operation) = env.CreateServices();
        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            rename, operation, history, settingsService: null,
            [a, b], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            content.SetSelectedRuleType(BatchRenameRuleType.AddPrefix);
            content.MutateSelectedRule(r => r.PrefixText = "pre-");
            await AwaitPreviewAsync(content);

            Assert.True(content.PreviewRows[0].Item.HasConflict);
            Assert.False(content.PreviewRows[1].Item.HasConflict);
            Assert.False(content.CanApply);

            content.ExcludeConflicts();
            await AwaitPreviewAsync(content);

            Assert.False(content.PreviewRows[0].IsIncluded);
            Assert.True(content.PreviewRows[1].IsIncluded);
            Assert.True(content.CanApply);

            var result = await content.ExecuteAsync();
            Assert.NotNull(result);
            Assert.Equal(1, result!.SuccessCount);
            Assert.Equal("OCCUPIED", await File.ReadAllTextAsync(occupied.FullPath));
            Assert.True(File.Exists(a.FullPath));
            Assert.True(File.Exists(Path.Combine(env.Root, "pre-b.txt")));
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Fact]
    public async Task PreflightFailureSurfacesErrorWithoutSwallowingOrMutatingFiles()
    {
        using var access = new FeatureAccessScope(allowed: true);
        using var env = new TempRenameFixture();
        var a = await env.CreateFileAsync("a.txt", "A");
        var b = await env.CreateFileAsync("b.txt", "B");

        var (rename, history, operation) = env.CreateServices();
        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            rename, operation, history, settingsService: null,
            [a, b], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            content.SetSelectedRuleType(BatchRenameRuleType.AddPrefix);
            content.MutateSelectedRule(r => r.PrefixText = "new-");
            await AwaitPreviewAsync(content);
            Assert.True(content.CanApply);

            // Mutate target occupancy after preview (TOCTOU)
            await env.CreateFileAsync("new-b.txt", "INTRUDER");

            var result = await content.ExecuteAsync();
            Assert.Null(result);
            Assert.True(content.StatusIsError);
            Assert.Contains("已存在", content.StatusMessage);
            Assert.False(content.IsCompleted);
            Assert.True(File.Exists(a.FullPath));
            Assert.False(File.Exists(Path.Combine(env.Root, "new-a.txt")));
            Assert.Equal("INTRUDER", await File.ReadAllTextAsync(Path.Combine(env.Root, "new-b.txt")));
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Fact]
    public async Task PerItemFailureReportsAccurateOutcomeAndRetryPlusUndoShareOneHistoryBatch()
    {
        using var access = new FeatureAccessScope(allowed: true);
        using var env = new TempRenameFixture();
        var a = await env.CreateFileAsync("a.txt", "A");
        var b = await env.CreateFileAsync("b.txt", "B");

        var (rename, history, operation) = env.CreateServices();
        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            rename, operation, history, settingsService: null,
            [a, b], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            content.SetSelectedRuleType(BatchRenameRuleType.AddPrefix);
            content.MutateSelectedRule(r => r.PrefixText = "ok-");
            await AwaitPreviewAsync(content);

            env.Files.FailOnceOnName = "ok-b.txt";
            var firstResult = await content.ExecuteAsync();

            Assert.NotNull(firstResult);
            Assert.Equal(1, firstResult!.SuccessCount);
            Assert.Equal(1, firstResult.FailedCount);
            Assert.True(content.IsCompleted);
            Assert.True(content.StatusIsError);
            Assert.NotNull(content.HistoryBatchId);
            Assert.Equal(1, content.PendingItemCount);
            Assert.True(content.CanApply);
            Assert.Equal("已重命名", content.PreviewRows[0].StatusText);
            Assert.Contains("失败", content.PreviewRows[1].StatusText);
            Assert.Contains("injected permission failure", content.PreviewRows[1].ExecutionError);

            var firstBatchId = content.HistoryBatchId;

            // Retry pending item -> merges into the SAME undo batch
            var retryResult = await content.ExecuteAsync();
            Assert.NotNull(retryResult);
            Assert.Equal(1, retryResult!.SuccessCount);
            Assert.Equal(0, retryResult.FailedCount);
            Assert.Equal(firstBatchId, content.HistoryBatchId);
            Assert.Equal(0, content.PendingItemCount);
            Assert.Equal("A", await File.ReadAllTextAsync(Path.Combine(env.Root, "ok-a.txt")));
            Assert.Equal("B", await File.ReadAllTextAsync(Path.Combine(env.Root, "ok-b.txt")));

            // Single shared undo restores both files
            Assert.True(content.CanUndo);
            Assert.True(await content.UndoAsync());
            Assert.False(history.CanUndo);
            Assert.Null(content.HistoryBatchId);
            Assert.Equal("A", await File.ReadAllTextAsync(a.FullPath));
            Assert.Equal("B", await File.ReadAllTextAsync(b.FullPath));
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Fact]
    public async Task CyclicSwapAndSharedUndoPreserveFileContents()
    {
        using var access = new FeatureAccessScope(allowed: true);
        using var env = new TempRenameFixture();
        var a = await env.CreateFileAsync("a.txt", "CONTENT_A");
        var b = await env.CreateFileAsync("b.txt", "CONTENT_B");

        var (rename, history, operation) = env.CreateServices();
        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            rename, operation, history, settingsService: null,
            [a, b], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            content.SetManualName(a.FullPath, "b.txt");
            content.SetManualName(b.FullPath, "a.txt");
            await AwaitPreviewAsync(content);

            Assert.True(content.CanApply);
            var result = await content.ExecuteAsync();
            Assert.NotNull(result);
            Assert.Equal(2, result!.SuccessCount);
            Assert.Equal("CONTENT_B", await File.ReadAllTextAsync(a.FullPath));
            Assert.Equal("CONTENT_A", await File.ReadAllTextAsync(b.FullPath));

            Assert.True(await content.UndoAsync());
            Assert.Equal("CONTENT_A", await File.ReadAllTextAsync(a.FullPath));
            Assert.Equal("CONTENT_B", await File.ReadAllTextAsync(b.FullPath));
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Fact]
    public async Task CancelBeforeExecutePerformsZeroWritesAndBlocksLateExecution()
    {
        using var access = new FeatureAccessScope(allowed: true);
        using var env = new TempRenameFixture();
        var a = await env.CreateFileAsync("doc1.txt", "ONE");
        var b = await env.CreateFileAsync("doc2.txt", "TWO");

        var (rename, history, operation) = env.CreateServices();
        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            rename, operation, history, settingsService: null,
            [a, b], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            content.SetSelectedRuleType(BatchRenameRuleType.AddPrefix);
            content.MutateSelectedRule(r => r.PrefixText = "cancel-");
            await AwaitPreviewAsync(content);
            Assert.True(content.CanApply);

            content.CancelOrStop();
            Assert.True(content.IsClosed);
            Assert.False(content.CanApply);
            Assert.Null(await content.ExecuteAsync());

            Assert.Equal(0, env.Files.RenameCallCount);
            Assert.True(File.Exists(a.FullPath));
            Assert.True(File.Exists(b.FullPath));
            Assert.False(File.Exists(Path.Combine(env.Root, "cancel-doc1.txt")));
            Assert.False(history.CanUndo);
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Fact]
    public async Task InjectedBatchRenameServiceIsNeverDroppedAndNullServiceNeverFallsBackToDirectMove()
    {
        using var access = new FeatureAccessScope(allowed: true);
        using var env = new TempRenameFixture();
        var a = await env.CreateFileAsync("one.txt", "1");

        // 1. Custom injected IBatchRenameService MUST be used (not dropped)
        var (realRename, history, _) = env.CreateServices();
        var spy = new SpyBatchRenameService(realRename);
        var (spyId, spyContent) = AwBatchRenameDialog.ShowForTest(
            spy, operationService: null, historyService: history, settingsService: null,
            [a], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(spyContent);
            await AwaitPreviewAsync(spyContent!);
            Assert.True(spy.PreviewCalls >= 1);

            spyContent.SetSelectedRuleType(BatchRenameRuleType.AddSuffix);
            spyContent.MutateSelectedRule(r => r.SuffixText = "_v2");
            await AwaitPreviewAsync(spyContent);

            var result = await spyContent.ExecuteAsync();
            Assert.NotNull(result);
            Assert.Equal(1, spy.ExecuteCalls);
            Assert.True(File.Exists(Path.Combine(env.Root, "one_v2.txt")));
            Assert.True(await spyContent.UndoAsync());
            Assert.True(File.Exists(a.FullPath));
        }
        finally
        {
            if (spyId != 0) AwModalHost.Close(spyId);
        }

        // 2. Null service MUST refuse execution instead of calling File.Move
        var (nullId, nullContent) = AwBatchRenameDialog.ShowForTest(
            renameService: null, operationService: null, historyService: null, settingsService: null,
            [a], postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(nullContent);
            Assert.True(nullContent!.StatusIsError);
            Assert.False(nullContent.CanApply);
            Assert.Null(await nullContent.ExecuteAsync());
            Assert.True(File.Exists(a.FullPath));
        }
        finally
        {
            if (nullId != 0) AwModalHost.Close(nullId);
        }
    }

    [Fact]
    public async Task GatingBlocksArchiveTrashBrowseOnlyRemoteVirtualAndDeniedPremiumFeature()
    {
        using var env = new TempRenameFixture();
        var a = await env.CreateFileAsync("a.txt", "A");
        var b = await env.CreateFileAsync("b.txt", "B");
        var (rename, history, operation) = env.CreateServices();
        var provider = new SimpleServiceProvider(new Dictionary<Type, object?>
        {
            [typeof(IBatchRenameService)] = rename,
            [typeof(BatchRenameOperationService)] = operation,
            [typeof(IFileOperationHistoryService)] = history
        });

        // 1. Archive / Trash / BrowseOnly / Remote views disable multi-rename menu & block Show
        using (new FeatureAccessScope(allowed: true))
        {
            foreach (var mode in new[] { "archive", "trash", "browseOnly", "remoteView" })
            {
                using var vm = CreateViewModel(env.Files, mode);
                Assert.False(AwBatchRenameDialog.CanBatchRename(vm, [a, b]));

                var menu = AwContextMenuBuilder.BuildFileMenu(new ContextMenuContext
                {
                    FileList = vm,
                    Services = provider,
                    SelectedEntries = [a, b],
                    TargetEntry = a
                });
                // Dedicated archive menus intentionally omit rename; other denied contexts may disable it.
                Assert.DoesNotContain(menu, m => m.Shortcut == "↩" && !m.IsDisabled);

                var (blockedId, blockedContent) = AwBatchRenameDialog.ShowForTest(
                    rename, operation, history, null, [a, b], fileList: vm, postToUi: SyncUi);
                Assert.Equal(0, blockedId);
                Assert.Null(blockedContent);
            }

            // Virtual, remote-path, and non-qualified entries are rejected
            using var normalVm = CreateViewModel(env.Files, "normal");
            var virtualEntry = new FileSystemEntry { FullPath = a.FullPath, Name = a.Name, IsVirtual = true };
            var remoteEntry = new FileSystemEntry { FullPath = "sftp://srv/path/a.txt", Name = "a.txt" };
            var relativeEntry = new FileSystemEntry { FullPath = "relative/a.txt", Name = "a.txt" };

            Assert.False(AwBatchRenameDialog.CanBatchRename(normalVm, [a, virtualEntry]));
            Assert.False(AwBatchRenameDialog.CanBatchRename(normalVm, [a, remoteEntry]));
            Assert.False(AwBatchRenameDialog.CanBatchRename(normalVm, [a, relativeEntry]));

            // Valid local selection is enabled
            Assert.True(AwBatchRenameDialog.CanBatchRename(normalVm, [a, b]));
            var allowedMenu = AwContextMenuBuilder.BuildFileMenu(new ContextMenuContext
            {
                FileList = normalVm,
                Services = provider,
                SelectedEntries = [a, b],
                TargetEntry = a
            });
            var allowedRename = Assert.Single(allowedMenu, m => m.Shortcut == "↩");
            Assert.False(allowedRename.IsDisabled);
        }

        // 2. PremiumFeature.BatchRename denied blocks both Show and ContextMenu invocation
        using (new FeatureAccessScope(allowed: false))
        {
            using var vm = CreateViewModel(env.Files, "normal");
            var (deniedId, deniedContent) = AwBatchRenameDialog.ShowForTest(
                rename, operation, history, null, [a, b], fileList: vm, postToUi: SyncUi);
            Assert.Equal(0, deniedId);
            Assert.Null(deniedContent);

            var spy = new SpyBatchRenameService(rename);
            var deniedProvider = new SimpleServiceProvider(new Dictionary<Type, object?>
            {
                [typeof(IBatchRenameService)] = spy
            });
            var deniedCtx = new ContextMenuContext
            {
                FileList = vm,
                Services = deniedProvider,
                SelectedEntries = [a, b],
                TargetEntry = a
            };
            var deniedMenuId = AwContextMenuBuilder.TryInvokeBatchRenameFromMenu(deniedCtx, [a, b]);
            Assert.Equal(0, deniedMenuId);
            Assert.Equal(0, spy.PreviewCalls);
        }
    }

    [Fact]
    public async Task RuleChainCoversAllElevenRuleTypesPresetsAndRendersCleanly()
    {
        using var access = new FeatureAccessScope(allowed: true);
        using var env = new TempRenameFixture();
        var a = await env.CreateFileAsync("  DSC_10  Hello.JPG", "A");
        var b = await env.CreateFileAsync("  DSC_2   World.JPG", "B");

        var (rename, history, operation) = env.CreateServices();
        var settings = new InMemorySettings();
        var request = new BatchRenameRequest
        {
            Entries = [a, b],
            CapturedAt = new DateTime(2025, 5, 6),
            Options = new BatchRenameOptions { Sort = RenameSort.Name },
            Rules =
            [
                new BatchRenameRule { Type = BatchRenameRuleType.Cleanup, TrimWhitespace = true, CollapseWhitespace = true, NormalizeSeparators = true, Separator = "_" },
                new BatchRenameRule { Type = BatchRenameRuleType.FindReplace, FindText = "DSC_", ReplaceText = "", CaseSensitive = true },
                new BatchRenameRule { Type = BatchRenameRuleType.AddPrefix, PrefixText = "pre_" },
                new BatchRenameRule { Type = BatchRenameRuleType.AddSuffix, SuffixText = "_suf" },
                new BatchRenameRule { Type = BatchRenameRuleType.InsertText, Text = "X_", Placement = RenamePosition.Before },
                new BatchRenameRule { Type = BatchRenameRuleType.RemoveText, Position = 0, RemoveLength = 2 },
                new BatchRenameRule { Type = BatchRenameRuleType.Sequence, SequenceStart = 1, SequenceStep = 1, SequencePadding = 2, Placement = RenamePosition.After, Separator = "_" },
                new BatchRenameRule { Type = BatchRenameRuleType.Date, DateSource = RenameDateSource.Current, DateFormat = "yyyyMMdd", Placement = RenamePosition.After, Separator = "_" },
                new BatchRenameRule { Type = BatchRenameRuleType.CaseConversion, CaseMode = CaseConversionMode.Lowercase },
                new BatchRenameRule { Type = BatchRenameRuleType.Extension, ExtensionText = "png" }
            ]
        };

        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            rename, operation, history, settings,
            [a, b], initialRequest: request, postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            Assert.True(content.CurrentPlan!.CanExecute);
            // Natural sort puts DSC_2 before DSC_10
            Assert.Equal("pre_2_world_suf_01_20250506.png", content.PreviewRows[0].NewName);
            Assert.Equal("pre_10_hello_suf_02_20250506.png", content.PreviewRows[1].NewName);
            Assert.Equal(10, content.PreviewRows[0].Item.StepNames.Count);

            // Render smoke across rules & states
            Assert.NotNull(content.BuildForTest());

            // Save & re-apply preset
            Assert.True(content.SavePreset("我的规则"));
            Assert.Contains(content.AllPresets, p => p.Name == "我的规则");

            // Test Template rule + rule chain add/duplicate/move/remove
            content.AddRule(new BatchRenameRule { Type = BatchRenameRuleType.Template, TemplateText = "item_{n:000}" });
            await AwaitPreviewAsync(content);
            Assert.Equal("item_001.png", content.PreviewRows[0].NewName);
            Assert.Equal("item_002.png", content.PreviewRows[1].NewName);

            var countBefore = content.Rules.Count;
            content.DuplicateSelectedRule();
            Assert.Equal(countBefore + 1, content.Rules.Count);
            content.MoveSelectedRule(-1);
            content.RemoveSelectedRule();
            Assert.Equal(countBefore, content.Rules.Count);
            await AwaitPreviewAsync(content);

            var result = await content.ExecuteAsync();
            Assert.NotNull(result);
            Assert.Equal(2, result!.SuccessCount);
            Assert.NotNull(content.BuildForTest());
            Assert.True(await content.UndoAsync());
            Assert.True(File.Exists(a.FullPath));
            Assert.True(File.Exists(b.FullPath));
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    private static async Task AwaitPreviewAsync(AwBatchRenameDialog.BatchRenameContent content)
    {
        if (content.InFlightPreviewTask is { } task)
            await task;
    }

    private static FileListViewModel CreateViewModel(IFileService files, string mode)
    {
        var nav = new NavigationViewModel(files);
        if (mode == "archive") nav.IsArchiveView = true;
        else if (mode == "trash") nav.CurrentPath = files.TrashDirectory;
        else if (mode == "remoteView") nav.IsRemoteView = true;

        return new FileListViewModel(
            nav,
            new FileOpsViewModel(fileService: files),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            files)
        {
            IsBrowseOnly = mode == "browseOnly"
        };
    }

    private sealed class FeatureAccessScope : IDisposable
    {
        private readonly FeatureAccessService? _previous;
        private readonly FeatureAccessService _current;

        public FeatureAccessScope(bool allowed)
        {
            _previous = FeatureAccess.Current;
            _current = new FeatureAccessService(subscription: null, store: null, enabled: !allowed);
            FeatureAccess.Current = _current;
        }

        public void Dispose()
        {
            FeatureAccess.Current = _previous;
            _current.Dispose();
        }
    }

    private sealed class SpyBatchRenameService(IBatchRenameService inner) : IBatchRenameService
    {
        public int PreviewCalls { get; private set; }
        public int ExecuteCalls { get; private set; }

        public Task<BatchRenamePlan> GeneratePreviewAsync(BatchRenameRequest request, CancellationToken cancellationToken = default)
        {
            PreviewCalls++;
            return inner.GeneratePreviewAsync(request, cancellationToken);
        }

        public Task<BatchRenameResult> ExecuteAsync(BatchRenamePlan plan, IProgress<BatchRenameProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecuteCalls++;
            return inner.ExecuteAsync(plan, progress, cancellationToken);
        }

        public List<BatchRenamePreviewItem> GeneratePreview(IReadOnlyList<FileSystemEntry> entries, IReadOnlyList<BatchRenameRule> rules)
        {
            PreviewCalls++;
            return inner.GeneratePreview(entries, rules);
        }

        public Task<BatchRenameResult> ExecuteAsync(List<BatchRenamePreviewItem> previewItems, IProgress<BatchRenameProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecuteCalls++;
            return inner.ExecuteAsync(previewItems, progress, cancellationToken);
        }
    }

    private sealed class SimpleServiceProvider(Dictionary<Type, object?> services) : IServiceProvider
    {
        public object? GetService(Type serviceType) => services.GetValueOrDefault(serviceType);
    }

    private sealed class InMemorySettings : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.GetValueOrDefault(key);
        public T Get<T>(string key, T defaultValue) => defaultValue;
        public void Set(string key, string value) { _values[key] = value; SettingChanged?.Invoke(key); }
        public void Set<T>(string key, T value) { _values[key] = value?.ToString() ?? ""; SettingChanged?.Invoke(key); }
        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class TempRenameFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "fkfinder-aw-batchrename-" + Guid.NewGuid().ToString("N"));
        public TempLocalFileService Files { get; }

        public TempRenameFixture()
        {
            Directory.CreateDirectory(Root);
            Files = new TempLocalFileService(Root);
        }

        public string Subdirectory(string relative)
        {
            var dir = Path.Combine(Root, relative);
            Directory.CreateDirectory(dir);
            return dir;
        }

        public async Task<FileSystemEntry> CreateFileAsync(string relativePath, string content)
        {
            var fullPath = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            await File.WriteAllTextAsync(fullPath, content);
            return (await Files.GetEntryAsync(fullPath))!;
        }

        public (BatchRenameService Rename, FileOperationHistoryService History, BatchRenameOperationService Operation) CreateServices()
        {
            var rename = new BatchRenameService(Files);
            var history = new FileOperationHistoryService(Files, batchRename: rename);
            var operation = new BatchRenameOperationService(rename, history, new BackgroundTaskManager(null));
            return (rename, history, operation);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                    Directory.Delete(Root, recursive: true);
            }
            catch { }
        }
    }

    private sealed class TempLocalFileService(string root) : IFileService
    {
        public string? FailOnceOnName { get; set; }
        public Action? AfterRename { get; set; }
        public int RenameCallCount { get; private set; }

        public string HomeDirectory => root;
        public string RootDirectory => root;
        public string TrashDirectory => Path.Combine(root, ".Trash");

        public Task<FileSystemEntry?> GetEntryAsync(string path)
        {
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                return Task.FromResult<FileSystemEntry?>(new FileSystemEntry
                {
                    FullPath = path,
                    Name = info.Name,
                    Extension = info.Extension,
                    Size = info.Length,
                    Created = info.CreationTime,
                    LastModified = info.LastWriteTime,
                    IsDirectory = false
                });
            }
            if (Directory.Exists(path))
            {
                var info = new DirectoryInfo(path);
                return Task.FromResult<FileSystemEntry?>(new FileSystemEntry
                {
                    FullPath = path,
                    Name = info.Name,
                    Created = info.CreationTime,
                    LastModified = info.LastWriteTime,
                    IsDirectory = true
                });
            }
            return Task.FromResult<FileSystemEntry?>(null);
        }

        public Task<bool> ExistsAsync(string path)
            => Task.FromResult(File.Exists(path) || Directory.Exists(path));

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
        {
            if (!Directory.Exists(path))
                return Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
            var list = new List<FileSystemEntry>();
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(path))
            {
                var isDir = Directory.Exists(entryPath);
                list.Add(new FileSystemEntry
                {
                    FullPath = entryPath,
                    Name = Path.GetFileName(entryPath),
                    Extension = isDir ? "" : Path.GetExtension(entryPath),
                    IsDirectory = isDir
                });
            }
            return Task.FromResult<IReadOnlyList<FileSystemEntry>>(list);
        }

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return await GetDirectoryContentsAsync(path, cancellationToken);
        }

        public Task RenameAsync(string path, string newName)
        {
            RenameCallCount++;
            if (FailOnceOnName != null && string.Equals(newName, FailOnceOnName, StringComparison.Ordinal))
            {
                FailOnceOnName = null;
                throw new UnauthorizedAccessException("injected permission failure");
            }
            var dir = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("Missing parent directory");
            var dest = Path.Combine(dir, newName);
            var fullRoot = Path.GetFullPath(root);
            if (!Path.GetFullPath(dest).StartsWith(fullRoot, StringComparison.Ordinal))
                throw new InvalidOperationException($"Test sandbox violation: {dest}");
            if (Directory.Exists(path)) Directory.Move(path, dest);
            else File.Move(path, dest);
            AfterRename?.Invoke();
            return Task.CompletedTask;
        }

        public Task<string> CreateFolderAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool moveToTrash = true) => throw new NotSupportedException();
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => throw new NotSupportedException();
        public Task CopyAsync(string sourcePath, string destinationDirectory) => throw new NotSupportedException();
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? root;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => [root];
        public Task DeletePermanentlyAsync(string path) => throw new NotSupportedException();
        public Task EmptyTrashAsync() => throw new NotSupportedException();
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
