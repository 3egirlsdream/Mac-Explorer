using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Renci.SshNet;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class DeleteParityTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _homeDir;
    private readonly string _workspaceDir;
    private readonly string _fakeTrashDir;

    public DeleteParityTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"MacExplorer.DeleteParity.{Guid.NewGuid():N}");
        _homeDir = Path.Combine(_tempRoot, "home");
        _workspaceDir = Path.Combine(_tempRoot, "workspace");
        _fakeTrashDir = Path.Combine(_tempRoot, "fake-trash");
        Directory.CreateDirectory(_homeDir);
        Directory.CreateDirectory(_workspaceDir);
        Directory.CreateDirectory(_fakeTrashDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task TagView_Delete_RemovesTagOnly_WithoutDeletingFilesOrPrompting()
    {
        using var harness = CreateHarness();
        var filePath = CreateLocalFile("tagged.txt", "keep-me");
        var customTag = new FileTag("Urgent", FileTagCatalog.CustomTagColor, FileTagKind.Custom);
        harness.TagService.SeedTag(customTag, filePath);

        await harness.FileList.NavigateToTagAsync(customTag);
        Assert.True(harness.FileList.IsTagView);
        Assert.Equal("Urgent", harness.FileList.CurrentTag?.Name);

        var prompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(prompts, confirmResult: true);

        var entry = CreateEntry(filePath, isDirectory: false);
        var removedCount = await harness.Coordinator.DeleteSelectedAsync([entry], confirm: true, permanent: false);

        Assert.Equal(1, removedCount);
        Assert.Empty(prompts);
        Assert.True(File.Exists(filePath));
        Assert.Equal("keep-me", await File.ReadAllTextAsync(filePath));
        Assert.Empty(harness.LocalService.TrashedPaths);
        Assert.Empty(harness.LocalService.PermanentlyDeletedPaths);
        Assert.Single(harness.TagService.SetTagCalls);
        Assert.Equal(false, harness.TagService.SetTagCalls[0].Applied);
        Assert.Equal("Urgent", harness.TagService.SetTagCalls[0].Tag.Name);
        Assert.Equal([filePath], harness.TagService.SetTagCalls[0].Paths);
        Assert.False(harness.FileList.IsDeleteConfirmDialogVisible);
    }

    [Fact]
    public async Task RemoteDelete_AlwaysPromptsWithLegacyRemoteWarning_EvenWhenConfirmBeforeTrashDisabledAndConfirmFalse()
    {
        using var harness = CreateHarness();
        const string serverId = "srv1";
        var remoteDir = VirtualPath.BuildRemotePath(serverId, "/remote");
        var remoteFilePath = VirtualPath.BuildRemotePath(serverId, "/remote/report.log");
        harness.RemoteConnections.AddConnectedServer(serverId, "Test SFTP");
        harness.RemoteService.AddRemoteFile(serverId, "/remote/report.log", "remote-data");

        await harness.FileList.NavigateToAsync(remoteDir);
        Assert.True(harness.FileList.IsRemoteView);
        harness.FileList.ConfirmBeforeTrash = false;

        var remoteEntry = new FileSystemEntry
        {
            Name = "report.log",
            FullPath = remoteFilePath,
            IsDirectory = false,
            Extension = ".log"
        };

        var expectedMessage = LocalizationText.Get(
            "confirm.trash_remote_message",
            LocalizationText.Get("confirm.item_quote", remoteEntry.Name));

        // 1. Cancel must warn even when ConfirmBeforeTrash == false AND confirm == false,
        // and must leave remote file intact and clear pending dialog state.
        var cancelPrompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(cancelPrompts, confirmResult: false);

        var cancelledResult = await harness.Coordinator.DeleteSelectedAsync([remoteEntry], confirm: false, permanent: false);

        Assert.Equal(0, cancelledResult);
        var cancelPrompt = Assert.Single(cancelPrompts);
        Assert.Equal(LocalizationText.Get("ui.374"), cancelPrompt.Title);
        Assert.Equal(expectedMessage, cancelPrompt.Message);
        Assert.Equal(LocalizationText.Get("ui.006"), cancelPrompt.ConfirmLabel);
        Assert.Equal(LocalizationText.Get("ui.094"), cancelPrompt.CancelLabel);
        Assert.True(cancelPrompt.IsDanger);
        Assert.Empty(harness.RemoteService.DeletedPaths);
        Assert.False(harness.FileList.IsDeleteConfirmDialogVisible);
        Assert.Equal(0, harness.FileList.DeleteConfirmItemCount);
        Assert.Equal(string.Empty, harness.FileList.DeleteConfirmFirstItemName);
        Assert.False(harness.FileList.DeleteConfirmIncludesRemoteFiles);

        // 2. Confirm must delete remote file and clear pending state.
        var confirmPrompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(confirmPrompts, confirmResult: true);

        var confirmedResult = await harness.Coordinator.DeleteSelectedAsync([remoteEntry], confirm: false, permanent: false);

        Assert.Equal(1, confirmedResult);
        var confirmPrompt = Assert.Single(confirmPrompts);
        Assert.Equal(expectedMessage, confirmPrompt.Message);
        Assert.Equal([remoteFilePath], harness.RemoteService.DeletedPaths);
        Assert.False(harness.FileList.IsDeleteConfirmDialogVisible);
        Assert.Equal(0, harness.FileList.DeleteConfirmItemCount);
        Assert.False(harness.FileList.DeleteConfirmIncludesRemoteFiles);
    }

    [Fact]
    public async Task LocalTrash_ConfirmBeforeTrashEnabled_UsesLegacyMessage_AndCancelClearsPendingState()
    {
        using var harness = CreateHarness();
        var fileA = CreateLocalFile("alpha.txt", "content-a");
        var fileB = CreateLocalFile("beta.txt", "content-b");
        await harness.FileList.NavigateToAsync(_workspaceDir);
        harness.FileList.ConfirmBeforeTrash = true;

        var entryA = CreateEntry(fileA, isDirectory: false);
        var entryB = CreateEntry(fileB, isDirectory: false);

        var prompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(prompts, confirmResult: false);

        var cancelled = await harness.Coordinator.DeleteSelectedAsync([entryA], confirm: true, permanent: false);

        Assert.Equal(0, cancelled);
        var prompt = Assert.Single(prompts);
        Assert.Equal(LocalizationText.Get("ui.374"), prompt.Title);
        Assert.Equal(
            LocalizationText.Get("confirm.trash_message", LocalizationText.Get("confirm.item_quote", "alpha.txt")),
            prompt.Message);
        Assert.Equal(LocalizationText.Get("ui.006"), prompt.ConfirmLabel);
        Assert.Equal(LocalizationText.Get("ui.094"), prompt.CancelLabel);
        Assert.True(prompt.IsDanger);
        Assert.True(File.Exists(fileA));
        Assert.False(harness.FileList.IsDeleteConfirmDialogVisible);
        Assert.Equal(0, harness.FileList.DeleteConfirmItemCount);
        Assert.Equal(string.Empty, harness.FileList.DeleteConfirmFirstItemName);

        // Even if ConfirmDeleteSelectedAsync is called afterward, cancelled selection must never be deleted.
        await harness.FileList.ConfirmDeleteSelectedAsync();
        Assert.True(File.Exists(fileA));
        Assert.Empty(harness.LocalService.TrashedPaths);

        // Now confirm deleting B: only B should be trashed; A stays untouched.
        prompts.Clear();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(prompts, confirmResult: true);

        var deleted = await harness.Coordinator.DeleteSelectedAsync([entryB], confirm: true, permanent: false);

        Assert.Equal(1, deleted);
        Assert.Single(prompts);
        Assert.True(File.Exists(fileA));
        Assert.False(File.Exists(fileB));
        Assert.Equal([fileB], harness.LocalService.TrashedPaths);
        Assert.False(harness.FileList.IsDeleteConfirmDialogVisible);
    }

    [Fact]
    public async Task LocalTrash_ConfirmPromptThrows_ClearsPendingDeleteState()
    {
        using var harness = CreateHarness();
        var filePath = CreateLocalFile("boom.txt", "safe");
        await harness.FileList.NavigateToAsync(_workspaceDir);
        harness.FileList.ConfirmBeforeTrash = true;

        harness.Coordinator.ConfirmDeleteHookForTests = (_, _, _, _, _) =>
            Task.FromException<bool>(new InvalidOperationException("dialog-error"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Coordinator.DeleteSelectedAsync([CreateEntry(filePath, isDirectory: false)], confirm: true, permanent: false));

        Assert.False(harness.FileList.IsDeleteConfirmDialogVisible);
        Assert.Equal(0, harness.FileList.DeleteConfirmItemCount);
        Assert.Equal(string.Empty, harness.FileList.DeleteConfirmFirstItemName);
        Assert.True(File.Exists(filePath));

        // Subsequent ConfirmDeleteSelectedAsync must be a no-op.
        await harness.FileList.ConfirmDeleteSelectedAsync();
        Assert.True(File.Exists(filePath));
        Assert.Empty(harness.LocalService.TrashedPaths);
    }

    [Fact]
    public async Task LocalTrash_ConfirmBeforeTrashDisabled_TrashesDirectlyWithoutPrompt()
    {
        using var harness = CreateHarness();
        var filePath = CreateLocalFile("direct.txt", "bye");
        await harness.FileList.NavigateToAsync(_workspaceDir);
        harness.FileList.ConfirmBeforeTrash = false;

        var prompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(prompts, confirmResult: false);

        var deleted = await harness.Coordinator.DeleteSelectedAsync(
            [CreateEntry(filePath, isDirectory: false)],
            confirm: true,
            permanent: false);

        Assert.Equal(1, deleted);
        Assert.Empty(prompts);
        Assert.False(File.Exists(filePath));
        Assert.Equal([filePath], harness.LocalService.TrashedPaths);
    }

    [Fact]
    public async Task LocalTrash_WhenFileServiceThrows_DoesNotPrivatelyMoveFileToUndoTrashRoot()
    {
        using var harness = CreateHarness();
        var filePath = CreateLocalFile("do-not-move.txt", "precious-data");
        await harness.FileList.NavigateToAsync(_workspaceDir);
        harness.FileList.ConfirmBeforeTrash = true;

        harness.LocalService.TrashExceptionFactory = path =>
            new IOException($"Simulated trash failure for {Path.GetFileName(path)}");

        var undoTrashRoot = Path.Combine(Path.GetTempPath(), "MacExplorer.AwAUI.UndoTrash");
        var undoTrashEntriesBefore = Directory.Exists(undoTrashRoot)
            ? Directory.GetFileSystemEntries(undoTrashRoot, "*", SearchOption.AllDirectories)
                .ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        var prompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(prompts, confirmResult: true);

        var deleted = await harness.Coordinator.DeleteSelectedAsync(
            [CreateEntry(filePath, isDirectory: false)],
            confirm: true,
            permanent: false);

        Assert.Equal(0, deleted);
        Assert.Single(prompts);
        Assert.True(File.Exists(filePath));
        Assert.Equal("precious-data", await File.ReadAllTextAsync(filePath));
        Assert.Contains("Simulated trash failure", harness.FileList.StatusText, StringComparison.Ordinal);

        var undoTrashEntriesAfter = Directory.Exists(undoTrashRoot)
            ? Directory.GetFileSystemEntries(undoTrashRoot, "*", SearchOption.AllDirectories)
            : Array.Empty<string>();
        var newlyCreatedInUndoTrash = undoTrashEntriesAfter
            .Where(path => !undoTrashEntriesBefore.Contains(path))
            .ToArray();
        Assert.Empty(newlyCreatedInUndoTrash);
    }

    [Fact]
    public async Task LocalTrash_RecordsBackgroundTaskAndUndoHistory_AndUndoRestoresFile()
    {
        using var harness = CreateHarness();
        var filePath = CreateLocalFile("undoable.txt", "restore-me");
        await harness.FileList.NavigateToAsync(_workspaceDir);
        harness.FileList.ConfirmBeforeTrash = true;
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt([], confirmResult: true);

        var deleted = await harness.Coordinator.DeleteSelectedAsync(
            [CreateEntry(filePath, isDirectory: false)],
            confirm: true,
            permanent: false);

        Assert.Equal(1, deleted);
        Assert.False(File.Exists(filePath));

        var deleteTask = Assert.Single(harness.TaskManager.Tasks, t => t.Kind == BackgroundTaskKind.Delete);
        Assert.Equal(BackgroundTaskState.Completed, deleteTask.State);
        Assert.Contains(deleteTask.Items, r => r.Source == filePath && r.State == FileTaskItemState.Completed);

        Assert.True(harness.History.CanUndo);
        Assert.Contains(harness.History.Records, r =>
            r.Kind == FileOperationKind.MoveToTrash && r.OriginalPath == filePath);

        var undone = await harness.History.UndoLastAsync();

        Assert.True(undone);
        Assert.True(File.Exists(filePath));
        Assert.Equal("restore-me", await File.ReadAllTextAsync(filePath));
    }

    [Fact]
    public async Task TreeView_SelectingParentAndChild_DeduplicatesToParentOnly()
    {
        using var harness = CreateHarness();
        var parentDir = Path.Combine(_workspaceDir, "tree-parent");
        Directory.CreateDirectory(parentDir);
        var childFile = Path.Combine(parentDir, "nested.txt");
        File.WriteAllText(childFile, "nested");

        await harness.FileList.NavigateToAsync(_workspaceDir);
        harness.FileList.SetViewMode(ViewMode.Tree);
        harness.FileList.ConfirmBeforeTrash = true;

        var prompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(prompts, confirmResult: true);

        var parentEntry = CreateEntry(parentDir, isDirectory: true);
        var childEntry = CreateEntry(childFile, isDirectory: false);

        var deleted = await harness.Coordinator.DeleteSelectedAsync([parentEntry, childEntry], confirm: true, permanent: false);

        Assert.Equal(1, deleted);
        var prompt = Assert.Single(prompts);
        Assert.Equal(
            LocalizationText.Get("confirm.trash_message", LocalizationText.Get("confirm.item_quote", "tree-parent")),
            prompt.Message);
        Assert.Equal([parentDir], harness.LocalService.TrashedPaths);
        Assert.False(Directory.Exists(parentDir));
    }

    [Fact]
    public async Task BrowseOnlyAndVirtualEntries_AreBlockedWithoutPromptOrDeletion()
    {
        var filePath = CreateLocalFile("readonly.txt", "untouched");

        using (var browseOnlyHarness = CreateHarness(isBrowseOnly: true))
        {
            await browseOnlyHarness.FileList.NavigateToAsync(_workspaceDir);
            var prompts = new List<ConfirmPromptCall>();
            browseOnlyHarness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(prompts, confirmResult: true);

            var deleted = await browseOnlyHarness.Coordinator.DeleteSelectedAsync(
                [CreateEntry(filePath, isDirectory: false)],
                confirm: true,
                permanent: false);

            Assert.Equal(0, deleted);
            Assert.Empty(prompts);
            Assert.True(File.Exists(filePath));
            Assert.Empty(browseOnlyHarness.LocalService.TrashedPaths);
        }

        using (var normalHarness = CreateHarness())
        {
            await normalHarness.FileList.NavigateToAsync(_workspaceDir);
            var prompts = new List<ConfirmPromptCall>();
            normalHarness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(prompts, confirmResult: true);

            var virtualEntry = new FileSystemEntry
            {
                Name = "Virtual Folder",
                FullPath = $"{VirtualPath.AiFacePrefix}42",
                IsDirectory = true,
                IsVirtual = true
            };

            var deleted = await normalHarness.Coordinator.DeleteSelectedAsync([virtualEntry], confirm: true, permanent: false);

            Assert.Equal(0, deleted);
            Assert.Empty(prompts);
            Assert.Empty(normalHarness.LocalService.TrashedPaths);
        }
    }

    [Fact]
    public async Task CloudDriveBlockedDelete_IsBlockedWithoutPromptOrDeletion()
    {
        var filePath = CreateLocalFile("icloud-downloading.txt", "placeholder");
        var cloud = new FakeCloudDriveService([filePath]);

        using var harness = CreateHarness(cloudDrive: cloud);
        await harness.FileList.NavigateToAsync(_workspaceDir);
        harness.FileList.ConfirmBeforeTrash = false;

        var prompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(prompts, confirmResult: true);

        var entry = new FileSystemEntry
        {
            Name = "icloud-downloading.txt",
            FullPath = filePath,
            IsDirectory = false,
            IsCloudOnly = true,
            IsCloudDownloading = true
        };

        var deleted = await harness.Coordinator.DeleteSelectedAsync([entry], confirm: true, permanent: false);

        Assert.Equal(0, deleted);
        Assert.Empty(prompts);
        Assert.True(File.Exists(filePath));
        Assert.Empty(harness.LocalService.TrashedPaths);
    }

    [Fact]
    public async Task ArchiveView_ReadOnlyBlocksDelete_AndWritableZipPromptsAndDeletesEntry()
    {
        var zipPath = Path.Combine(_workspaceDir, "sample.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            using (var keepStream = archive.CreateEntry("keep.txt").Open())
            using (var keepWriter = new StreamWriter(keepStream))
                keepWriter.Write("stay");

            using (var removeStream = archive.CreateEntry("remove.txt").Open())
            using (var removeWriter = new StreamWriter(removeStream))
                removeWriter.Write("gone");
        }

        // 1. Non-writable archive format (.tar) enters archive view with CanModifyArchive == false
        // and blocks delete without prompting.
        var tarPath = Path.Combine(_workspaceDir, "readonly.tar");
        using (var tarStream = File.Create(tarPath))
        using (var tarWriter = new TarWriter(tarStream, TarEntryFormat.Pax))
        {
            var sourceForTar = CreateLocalFile("tar-item.txt", "tar-data");
            tarWriter.WriteEntry(sourceForTar, "tar-item.txt");
        }

        using (var tarHarness = CreateHarness())
        {
            await tarHarness.FileList.NavigateToAsync(ArchivePathHelper.Build(tarPath, ""));
            Assert.True(tarHarness.FileList.IsArchiveView);
            Assert.False(tarHarness.FileList.CanModifyArchive);

            var tarPrompts = new List<ConfirmPromptCall>();
            tarHarness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(tarPrompts, confirmResult: true);
            var tarEntry = Assert.Single(tarHarness.FileList.Entries, e => e.Name == "tar-item.txt");

            var tarDeleted = await tarHarness.Coordinator.DeleteSelectedAsync([tarEntry], confirm: true, permanent: false);
            Assert.Equal(0, tarDeleted);
            Assert.Empty(tarPrompts);
        }

        // 2. Writable ZIP archive prompts with legacy archive message even when ConfirmBeforeTrash == false
        // and confirm == false, clears state on cancel, and deletes only the targeted entry on confirm.
        using var harness = CreateHarness();
        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(zipPath, ""));
        Assert.True(harness.FileList.IsArchiveView);

        var removeEntry = Assert.Single(harness.FileList.Entries, e => e.Name == "remove.txt");

        if (!harness.FileList.CanModifyArchive)
        {
            // Non-writable environment (e.g. non-macOS or libzip unavailable): delete must stay safely blocked.
            var blockedPrompts = new List<ConfirmPromptCall>();
            harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(blockedPrompts, confirmResult: true);

            var blocked = await harness.Coordinator.DeleteSelectedAsync([removeEntry], confirm: true, permanent: false);
            Assert.Equal(0, blocked);
            Assert.Empty(blockedPrompts);
            return;
        }

        harness.FileList.ConfirmBeforeTrash = false;
        var expectedArchiveMessage = LocalizationText.Get(
            "archive.delete_entries_confirm",
            LocalizationText.Get("confirm.item_quote", "remove.txt"));

        var cancelPrompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(cancelPrompts, confirmResult: false);

        var cancelled = await harness.Coordinator.DeleteSelectedAsync([removeEntry], confirm: false, permanent: false);
        Assert.Equal(0, cancelled);
        var cancelPrompt = Assert.Single(cancelPrompts);
        Assert.Equal(expectedArchiveMessage, cancelPrompt.Message);
        Assert.False(harness.FileList.IsDeleteConfirmDialogVisible);
        Assert.False(harness.FileList.DeleteConfirmIncludesArchiveEntries);

        var confirmPrompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(confirmPrompts, confirmResult: true);

        var confirmed = await harness.Coordinator.DeleteSelectedAsync([removeEntry], confirm: false, permanent: false);
        Assert.Equal(1, confirmed);
        Assert.Single(confirmPrompts);
        Assert.False(harness.FileList.IsDeleteConfirmDialogVisible);

        using var verifyArchive = ZipFile.OpenRead(zipPath);
        Assert.Contains(verifyArchive.Entries, e => e.FullName == "keep.txt");
        Assert.DoesNotContain(verifyArchive.Entries, e => e.FullName == "remove.txt");
    }

    [Fact]
    public async Task PermanentDelete_UsesLegacyMessage_CancelsSafely_DeletesLocal_AndRejectsRemote()
    {
        using var harness = CreateHarness();
        var localFile = CreateLocalFile("perm.txt", "erase-me");
        await harness.FileList.NavigateToAsync(_workspaceDir);
        var localEntry = CreateEntry(localFile, isDirectory: false);

        var expectedMessage = LocalizationText.Get(
            "confirm.permanent_delete_message",
            LocalizationText.Get("confirm.item_quote", "perm.txt"));

        // Cancel permanent delete
        var cancelPrompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(cancelPrompts, confirmResult: false);

        var cancelled = await harness.Coordinator.DeleteSelectedAsync([localEntry], confirm: true, permanent: true);
        Assert.Equal(0, cancelled);
        var cancelPrompt = Assert.Single(cancelPrompts);
        Assert.Equal(LocalizationText.Get("ui.358"), cancelPrompt.Title);
        Assert.Equal(expectedMessage, cancelPrompt.Message);
        Assert.Equal(LocalizationText.Get("ui.358"), cancelPrompt.ConfirmLabel);
        Assert.True(cancelPrompt.IsDanger);
        Assert.True(File.Exists(localFile));
        Assert.Empty(harness.LocalService.PermanentlyDeletedPaths);

        // Confirm permanent delete
        var confirmPrompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(confirmPrompts, confirmResult: true);

        var deleted = await harness.Coordinator.DeleteSelectedAsync([localEntry], confirm: true, permanent: true);
        Assert.Equal(1, deleted);
        Assert.Single(confirmPrompts);
        Assert.False(File.Exists(localFile));
        Assert.Empty(harness.LocalService.TrashedPaths);
        Assert.Equal([localFile], harness.LocalService.PermanentlyDeletedPaths);

        // Remote permanent delete must be rejected without prompt
        var remotePrompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(remotePrompts, confirmResult: true);
        var remoteEntry = new FileSystemEntry
        {
            Name = "srv.txt",
            FullPath = VirtualPath.BuildRemotePath("srv1", "/srv.txt"),
            IsDirectory = false
        };

        var rejected = await harness.Coordinator.DeleteSelectedAsync([remoteEntry], confirm: true, permanent: true);
        Assert.Equal(0, rejected);
        Assert.Empty(remotePrompts);
        Assert.Equal(LocalizationText.Get("此项目无法永久删除"), harness.FileList.StatusText);
    }

    [Fact]
    public async Task PreExistingOpenConfirmationDialog_IsNotConfirmedOrCancelledBySubsequentCall()
    {
        using var harness = CreateHarness();
        var fileA = CreateLocalFile("pending-a.txt", "a");
        var fileB = CreateLocalFile("pending-b.txt", "b");
        await harness.FileList.NavigateToAsync(_workspaceDir);
        harness.FileList.ConfirmBeforeTrash = true;

        var entryA = CreateEntry(fileA, isDirectory: false);
        var entryB = CreateEntry(fileB, isDirectory: false);

        // Simulate an already-open delete confirmation dialog for entryA.
        await harness.FileList.RequestDeleteEntriesAsync([entryA]);
        Assert.True(harness.FileList.IsDeleteConfirmDialogVisible);
        Assert.Equal("pending-a.txt", harness.FileList.DeleteConfirmFirstItemName);

        var prompts = new List<ConfirmPromptCall>();
        harness.Coordinator.ConfirmDeleteHookForTests = CapturePrompt(prompts, confirmResult: true);

        var result = await harness.Coordinator.DeleteSelectedAsync([entryB], confirm: true, permanent: false);

        Assert.Equal(0, result);
        Assert.Empty(prompts);
        Assert.True(harness.FileList.IsDeleteConfirmDialogVisible);
        Assert.Equal("pending-a.txt", harness.FileList.DeleteConfirmFirstItemName);
        Assert.True(File.Exists(fileA));
        Assert.True(File.Exists(fileB));

        harness.FileList.CancelDeleteConfirmDialog();
        Assert.False(harness.FileList.IsDeleteConfirmDialogVisible);
    }

    // ── Helpers & Isolated Test Doubles ──

    private string CreateLocalFile(string name, string content)
    {
        var path = Path.Combine(_workspaceDir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static FileSystemEntry CreateEntry(string fullPath, bool isDirectory)
    {
        var name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return new FileSystemEntry
        {
            Name = name,
            FullPath = fullPath,
            IsDirectory = isDirectory,
            Extension = isDirectory ? string.Empty : Path.GetExtension(name)
        };
    }

    private static Func<string, string, string, string?, bool, Task<bool>> CapturePrompt(
        List<ConfirmPromptCall> calls,
        bool confirmResult)
        => (title, message, confirmLabel, cancelLabel, isDanger) =>
        {
            calls.Add(new ConfirmPromptCall(title, message, confirmLabel, cancelLabel, isDanger));
            return Task.FromResult(confirmResult);
        };

    private sealed record ConfirmPromptCall(
        string Title,
        string Message,
        string ConfirmLabel,
        string? CancelLabel,
        bool IsDanger);

    private DeleteTestHarness CreateHarness(
        bool isBrowseOnly = false,
        ICloudDriveService? cloudDrive = null)
    {
        var taskManager = new BackgroundTaskManager();
        var settings = new FakeSettingsService();
        var localService = new FakeLocalFileService(_homeDir, _tempRoot, _fakeTrashDir);
        var remoteService = new FakeRemoteFileService();
        var remoteConnections = new FakeRemoteConnectionService();
        var tagService = new FakeFileTagService();
        FileOperationHistoryService? history = null;

        var composite = new CompositeFileService(
            localService,
            remoteService,
            taskManager: taskManager,
            connections: remoteConnections,
            history: () => history,
            tags: tagService);
        history = new FileOperationHistoryService(
            composite,
            fileTagService: tagService,
            tasks: taskManager);

        var archiveService = new ArchiveService(taskManager);
        var navigation = new NavigationViewModel(composite);
        var fileOpsVm = new FileOpsViewModel(
            fileService: composite,
            taskManager: taskManager,
            fileOperationHistoryService: history,
            fileTagService: tagService);
        var searchVm = new SearchViewModel();
        var archiveVm = new ArchiveViewModel(archiveService, taskManager, fileService: composite);
        var aiVm = new AiViewModel(isAnalysisSupported: false);
        var pinnedVm = new PinnedFoldersViewModel(settingsService: settings);
        var sortFilterVm = new SortFilterViewModel(settingsService: settings);

        var fileList = new FileListViewModel(
            navigation,
            fileOpsVm,
            searchVm,
            archiveVm,
            aiVm,
            pinnedVm,
            sortFilterVm,
            composite,
            settingsService: settings,
            archiveService: archiveService,
            remoteConnectionService: remoteConnections,
            sftpFileService: remoteService,
            fileTagService: tagService)
        {
            IsBrowseOnly = isBrowseOnly
        };
        fileList.SetCloudDriveServiceForTests(cloudDrive ?? NoOpCloudDriveService.Instance);

        var services = new MinimalServiceProvider(new Dictionary<Type, object>
        {
            [typeof(IFileService)] = composite,
            [typeof(IBackgroundTaskManager)] = taskManager,
            [typeof(IFileOperationHistoryService)] = history,
            [typeof(IFileTagService)] = tagService,
            [typeof(ISettingsService)] = settings
        });

        var coordinator = new FileOperationsCoordinator(services, () => fileList);

        return new DeleteTestHarness(
            fileList,
            coordinator,
            localService,
            remoteService,
            remoteConnections,
            tagService,
            taskManager,
            history);
    }

    private sealed class DeleteTestHarness(
        FileListViewModel fileList,
        FileOperationsCoordinator coordinator,
        FakeLocalFileService localService,
        FakeRemoteFileService remoteService,
        FakeRemoteConnectionService remoteConnections,
        FakeFileTagService tagService,
        BackgroundTaskManager taskManager,
        FileOperationHistoryService history) : IDisposable
    {
        public FileListViewModel FileList { get; } = fileList;
        public FileOperationsCoordinator Coordinator { get; } = coordinator;
        public FakeLocalFileService LocalService { get; } = localService;
        public FakeRemoteFileService RemoteService { get; } = remoteService;
        public FakeRemoteConnectionService RemoteConnections { get; } = remoteConnections;
        public FakeFileTagService TagService { get; } = tagService;
        public BackgroundTaskManager TaskManager { get; } = taskManager;
        public FileOperationHistoryService History { get; } = history;

        public void Dispose() => FileList.Dispose();
    }

    private sealed class MinimalServiceProvider(IReadOnlyDictionary<Type, object> services) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => services.TryGetValue(serviceType, out var service) ? service : null;
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;

        public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw))
                return defaultValue;
            if (typeof(T) == typeof(string))
                return (T)(object)raw;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var b))
                return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(raw, out var i))
                return (T)(object)i;
            if (typeof(T).IsEnum && Enum.TryParse(typeof(T), raw, ignoreCase: true, out var e))
                return (T)e;
            return defaultValue;
        }

        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }

        public void Set<T>(string key, T value)
        {
            _values[key] = value?.ToString() ?? string.Empty;
            SettingChanged?.Invoke(key);
        }

        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    internal sealed class FakeLocalFileService(string homeDir, string rootDir, string fakeTrashDir) : IFileService, ITrashResultFileService
    {
        private readonly object _gate = new();
        public List<string> TrashedPaths { get; } = [];
        public List<string> PermanentlyDeletedPaths { get; } = [];
        public Func<string, Exception?>? TrashExceptionFactory { get; set; }

        public string HomeDirectory { get; } = homeDir;
        public string RootDirectory { get; } = rootDir;
        public string TrashDirectory { get; } = fakeTrashDir;

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
        {
            if (!Directory.Exists(path))
                return Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);

            var list = new List<FileSystemEntry>();
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(path))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var isDir = Directory.Exists(entryPath);
                list.Add(CreateEntry(entryPath, isDir));
            }
            return Task.FromResult<IReadOnlyList<FileSystemEntry>>(list);
        }

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path,
            int batchSize = 256,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var all = await GetDirectoryContentsAsync(path, cancellationToken).ConfigureAwait(false);
            yield return all;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path)
        {
            if (Directory.Exists(path))
                return Task.FromResult<FileSystemEntry?>(CreateEntry(path, isDirectory: true));
            if (File.Exists(path))
                return Task.FromResult<FileSystemEntry?>(CreateEntry(path, isDirectory: false));
            return Task.FromResult<FileSystemEntry?>(null);
        }

        public Task<bool> ExistsAsync(string path)
            => Task.FromResult(File.Exists(path) || Directory.Exists(path));

        public Task<string> CreateFolderAsync(string parentPath, string name)
        {
            var dest = Path.Combine(parentPath, name);
            Directory.CreateDirectory(dest);
            return Task.FromResult(dest);
        }

        public Task<string> CreateFileAsync(string parentPath, string name)
            => CreateFileWithContentAsync(parentPath, name, []);

        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content)
        {
            var dest = Path.Combine(parentPath, name);
            File.WriteAllBytes(dest, content);
            return Task.FromResult(dest);
        }

        public async Task DeleteAsync(string path, bool moveToTrash = true)
        {
            if (moveToTrash)
                await TrashWithResultAsync(path).ConfigureAwait(false);
            else
                await DeletePermanentlyAsync(path).ConfigureAwait(false);
        }

        public Task<string?> TrashWithResultAsync(string path)
        {
            if (TrashExceptionFactory?.Invoke(path) is { } ex)
                throw ex;

            Directory.CreateDirectory(TrashDirectory);
            var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var trashDest = Path.Combine(TrashDirectory, $"{Guid.NewGuid():N}-{name}");

            if (Directory.Exists(path))
                Directory.Move(path, trashDest);
            else if (File.Exists(path))
                File.Move(path, trashDest);
            else
                throw new FileNotFoundException(path);

            lock (_gate)
                TrashedPaths.Add(path);

            return Task.FromResult<string?>(trashDest);
        }

        public Task DeletePermanentlyAsync(string path)
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            else if (File.Exists(path))
                File.Delete(path);
            else
                throw new FileNotFoundException(path);

            lock (_gate)
                PermanentlyDeletedPaths.Add(path);

            return Task.CompletedTask;
        }

        public Task EmptyTrashAsync() => Task.CompletedTask;

        public Task RenameAsync(string path, string newName)
        {
            var parent = Path.GetDirectoryName(path) ?? throw new IOException("No parent directory");
            var dest = Path.Combine(parent, newName);
            if (Directory.Exists(path))
                Directory.Move(path, dest);
            else
                File.Move(path, dest);
            return Task.CompletedTask;
        }

        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false)
        {
            var name = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var dest = Path.Combine(destinationDirectory, name);
            if (Directory.Exists(sourcePath))
                Directory.Move(sourcePath, dest);
            else
                File.Move(sourcePath, dest, overwrite);
            return Task.CompletedTask;
        }

        public Task CopyAsync(string sourcePath, string destinationDirectory)
        {
            var name = Path.GetFileName(sourcePath);
            File.Copy(sourcePath, Path.Combine(destinationDirectory, name), overwrite: true);
            return Task.CompletedTask;
        }

        public string GetParentPath(string path)
            => Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? RootDirectory;

        public string CombinePath(string directory, string name) => Path.Combine(directory, name);

        public IReadOnlyList<string> GetVolumes() => [RootDirectory];

        public Task ResolveAppIconsAsync(
            IEnumerable<FileSystemEntry> entries,
            Action? onBatchResolved = null,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;

        public Task MoveWithProgressAsync(
            IReadOnlyList<string> sourcePaths,
            string destinationDirectory,
            IProgress<FileOperationProgress>? progress = null,
            CancellationToken ct = default)
            => Task.WhenAll(sourcePaths.Select(p => MoveAsync(p, destinationDirectory)));
    }

    private sealed class FakeRemoteConnectionService : IRemoteConnectionService
    {
        private readonly Dictionary<string, RemoteServerInfo> _servers = new(StringComparer.Ordinal);

        public Func<SftpHostKey, CancellationToken, Task<bool>>? ConfirmHostKeyAsync { get; set; }
        public Func<RemoteServerInfo, CancellationToken, Task<(string Passphrase, bool Remember)?>>? RequestPrivateKeyPassphraseAsync { get; set; }
        public string? CredentialLoadError => null;

        public event EventHandler<string>? ConnectionLost { add { } remove { } }
        public event EventHandler<string>? Reconnecting { add { } remove { } }
        public event EventHandler<string>? ReconnectFailed { add { } remove { } }

        public void AddConnectedServer(string serverId, string name)
        {
            _servers[serverId] = new RemoteServerInfo
            {
                Id = serverId,
                Name = name,
                Host = "example.invalid",
                IsConnected = true
            };
        }

        public SftpHostKey? GetTrustedHostKey(string host, int port) => null;
        public void ForgetHostKey(string host, int port) { }
        public void RetryCredentialMigration() { }
        public Task<SftpClient> GetOrConnectAsync(RemoteServerInfo server, CancellationToken ct = default)
            => Task.FromException<SftpClient>(new NotSupportedException());
        public Task<SftpClient> ConnectAsync(RemoteServerInfo server, CancellationToken ct = default)
            => Task.FromException<SftpClient>(new NotSupportedException());
        public void Disconnect(string serverId) { }
        public void DisconnectAll() { }
        public bool IsConnected(string serverId) => _servers.TryGetValue(serverId, out var s) && s.IsConnected;
        public SftpClient? GetClient(string serverId) => null;
        public IReadOnlyList<RemoteServerInfo> GetSavedServers() => _servers.Values.ToArray();
        public void SaveServer(RemoteServerInfo server) => _servers[server.Id] = server;
        public void RemoveServer(string serverId) => _servers.Remove(serverId);
    }

    private sealed class FakeRemoteFileService : IRemoteFileService
    {
        private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
        private string _currentServerId = "srv1";

        public List<string> DeletedPaths { get; } = [];

        public string HomeDirectory => "/";
        public string RootDirectory => "/";
        public string TrashDirectory => "/.Trash";

        public void SetCurrentServer(string serverId) => _currentServerId = serverId;
        public SftpClient? GetConnectedClient() => null;

        public void AddRemoteFile(string serverId, string remotePath, string content)
        {
            var virtualPath = VirtualPath.BuildRemotePath(serverId, remotePath);
            _files[virtualPath] = content;
        }

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
        {
            var dirVirtual = VirtualPath.IsRemotePath(path)
                ? path.TrimEnd('/')
                : VirtualPath.BuildRemotePath(_currentServerId, path).TrimEnd('/');
            var prefix = dirVirtual + "/";

            var entries = _files.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                .Select(k => new FileSystemEntry
                {
                    Name = k[prefix.Length..],
                    FullPath = k,
                    IsDirectory = false,
                    Extension = Path.GetExtension(k)
                })
                .ToArray();
            return Task.FromResult<IReadOnlyList<FileSystemEntry>>(entries);
        }

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path,
            int batchSize = 256,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return await GetDirectoryContentsAsync(path, cancellationToken).ConfigureAwait(false);
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path)
        {
            var key = NormalizeRemoteKey(path);
            if (!_files.ContainsKey(key))
                return Task.FromResult<FileSystemEntry?>(null);
            return Task.FromResult<FileSystemEntry?>(new FileSystemEntry
            {
                Name = Path.GetFileName(key),
                FullPath = key,
                IsDirectory = false
            });
        }

        public Task<bool> ExistsAsync(string path) => Task.FromResult(_files.ContainsKey(NormalizeRemoteKey(path)));
        public Task<string> CreateFolderAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => throw new NotSupportedException();

        public Task DeleteAsync(string path, bool moveToTrash = true)
        {
            var key = NormalizeRemoteKey(path);
            _files.Remove(key);
            DeletedPaths.Add(key);
            return Task.CompletedTask;
        }

        public async Task<string?> TrashWithResultAsync(string path)
        {
            await DeleteAsync(path, moveToTrash: false).ConfigureAwait(false);
            return null;
        }

        public Task DeletePermanentlyAsync(string path) => DeleteAsync(path, moveToTrash: false);
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => throw new NotSupportedException();
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => throw new NotSupportedException();
        public Task CopyAsync(string sourcePath, string destinationDirectory) => throw new NotSupportedException();

        public string GetParentPath(string path)
        {
            var idx = path.LastIndexOf('/');
            return idx <= 0 ? "/" : path[..idx];
        }

        public string CombinePath(string directory, string name)
            => directory.EndsWith('/') ? directory + name : directory + "/" + name;

        public IReadOnlyList<string> GetVolumes() => [];

        public Task ResolveAppIconsAsync(
            IEnumerable<FileSystemEntry> entries,
            Action? onBatchResolved = null,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public bool IsCrossVolume(string sourcePath, string destinationPath) => true;

        public Task MoveWithProgressAsync(
            IReadOnlyList<string> sourcePaths,
            string destinationDirectory,
            IProgress<FileOperationProgress>? progress = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        private string NormalizeRemoteKey(string path)
            => VirtualPath.IsRemotePath(path) ? path : VirtualPath.BuildRemotePath(_currentServerId, path);
    }

    private sealed class FakeFileTagService : IFileTagService
    {
        private readonly Dictionary<string, (FileTag Tag, HashSet<string> Paths)> _tags = new(StringComparer.OrdinalIgnoreCase);

        public sealed record SetTagCall(string[] Paths, FileTag Tag, bool Applied);
        public List<SetTagCall> SetTagCalls { get; } = [];

        public event EventHandler? TagsChanged { add { } remove { } }
        public event EventHandler<TagRenamedEventArgs>? TagRenamed { add { } remove { } }

        public void SeedTag(FileTag tag, params string[] paths)
        {
            _tags[tag.Name] = (tag, new HashSet<string>(paths, StringComparer.Ordinal));
        }

        public Task<FileTag> CreateTagAsync(string name, CancellationToken cancellationToken = default)
        {
            var tag = new FileTag(name, FileTagCatalog.CustomTagColor, FileTagKind.Custom);
            _tags[name] = (tag, new HashSet<string>(StringComparer.Ordinal));
            return Task.FromResult(tag);
        }

        public Task<FileTag> CreateChildTagAsync(string name, string? parentName, CancellationToken cancellationToken = default)
            => CreateTagAsync(name, cancellationToken);

        public Task MoveTagAsync(FileTag tag, string? parentName, int index, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameTagAsync(FileTag tag, string newName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteTagAsync(FileTag tag, CancellationToken cancellationToken = default) { _tags.Remove(tag.Name); return Task.CompletedTask; }
        public Task SetTagColorAsync(FileTag tag, int colorId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetTagPinnedAsync(FileTag tag, bool pinned, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<FileTag>> GetFileTagsAsync(string filePath, CancellationToken cancellationToken = default)
        {
            var result = _tags.Values
                .Where(item => item.Paths.Contains(filePath))
                .Select(item => item.Tag)
                .ToArray();
            return Task.FromResult<IReadOnlyList<FileTag>>(result);
        }

        public Task<TagSyncResult> SetTagAsync(IReadOnlyList<string> filePaths, FileTag tag, bool applied, CancellationToken cancellationToken = default)
        {
            var snapshot = filePaths.ToArray();
            SetTagCalls.Add(new SetTagCall(snapshot, tag, applied));
            if (!_tags.TryGetValue(tag.Name, out var bucket))
            {
                bucket = (tag, new HashSet<string>(StringComparer.Ordinal));
                _tags[tag.Name] = bucket;
            }
            foreach (var path in snapshot)
            {
                if (applied) bucket.Paths.Add(path);
                else bucket.Paths.Remove(path);
            }
            return Task.FromResult(new TagSyncResult(snapshot.Length, 0));
        }

        public Task<TagSyncResult> MoveTagMembershipAsync(IReadOnlyList<string> filePaths, FileTag sourceTag, FileTag targetTag, CancellationToken cancellationToken = default)
            => Task.FromResult(new TagSyncResult(filePaths.Count, 0));

        public Task<TagSyncResult> RetryPendingAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TagSyncResult(0, 0));

        public Task<IReadOnlyList<FileTag>> GetSidebarTagsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileTag>>(_tags.Values.Select(v => v.Tag).ToArray());

        public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(
                _tags.TryGetValue(tag.Name, out var bucket) ? bucket.Paths.ToArray() : []);

        public Task ReplaceFileTagsAsync(string filePath, IReadOnlyList<string> tags, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdatePathAsync(string oldPath, string newPath, CancellationToken cancellationToken = default)
        {
            foreach (var bucket in _tags.Values)
            {
                if (bucket.Paths.Remove(oldPath))
                    bucket.Paths.Add(newPath);
            }
            return Task.CompletedTask;
        }

        public Task CopyPathAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeletePathAsync(string path, CancellationToken cancellationToken = default)
        {
            foreach (var bucket in _tags.Values)
                bucket.Paths.Remove(path);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCloudDriveService(IEnumerable<string> blockedDeletePaths) : ICloudDriveService
    {
        private readonly HashSet<string> _blocked = new(blockedDeletePaths, StringComparer.Ordinal);

        public bool IsSupported => true;
        public string? ICloudDrivePath => null;

        public event Action<string, CloudItemState>? ItemStateChanged { add { } remove { } }

        public bool IsInICloudDrive(string path) => _blocked.Contains(path);
        public bool IsCloudOnly(string path) => _blocked.Contains(path);
        public bool IsDownloading(string path) => _blocked.Contains(path);
        public bool ShouldBlockAction(FileSystemEntry entry, CloudFileAction action)
            => action == CloudFileAction.Delete && _blocked.Contains(entry.FullPath);

        public Task<bool> EnsureDownloadedAsync(string path, Func<Task>? onReady = null, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task EvictAsync(string path, CancellationToken ct = default) => Task.CompletedTask;
    }
}
