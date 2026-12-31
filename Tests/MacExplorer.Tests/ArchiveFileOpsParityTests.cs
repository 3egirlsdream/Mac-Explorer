using System.Reflection;
using System.Runtime.CompilerServices;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class ArchiveFileOpsParityTests
{
    private const string FakeHomeDir = "/virtual-archive-tests/home";
    private const string FakeRootDir = "/virtual-archive-tests";
    private const string FakeTrashDir = "/virtual-archive-tests/trash";
    private const string FakeLocalDir = "/virtual-archive-tests/local";
    private const string ReadOnlyTarPath = "/virtual-archive-tests/readonly.tar";
    private const string ReadOnlyZipPath = "/virtual-archive-tests/readonly.zip";
    private const string WritableZipPath = "/virtual-archive-tests/writable.zip";
    private const string OtherZipPath = "/virtual-archive-tests/other.zip";

    [Fact]
    public async Task ReadOnlyArchive_CopyAndCut_AreBlocked_WithoutTouchingClipboardOrLocalFs()
    {
        using var harness = CreateHarness();
        var tarEntry = CreateArchiveEntry(ReadOnlyTarPath, "readme.txt", isDirectory: false);
        harness.ArchiveService.Seed(ReadOnlyTarPath, "", [tarEntry]);

        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(ReadOnlyTarPath, ""));
        Assert.True(harness.FileList.IsArchiveView);
        Assert.False(harness.FileList.CanModifyArchive);

        var copied = await harness.Coordinator.CopySelectedAsync([tarEntry]);
        var cut = await harness.Coordinator.CutSelectedAsync([tarEntry]);

        Assert.Equal(0, copied);
        Assert.Equal(0, cut);
        Assert.Empty(harness.Clipboard.CopyFilesCalls);
        Assert.Equal(0, harness.Clipboard.CopyFilesAsyncCallCount);
        Assert.Empty(harness.Clipboard.CutFilesCalls);
        Assert.Empty(harness.Coordinator.ClipboardPaths);
        Assert.False(harness.Coordinator.IsCutOperation);
        Assert.Empty(harness.FileList.CutPaths);
        Assert.False(harness.FileService.HasAnyMutationCall);

        // Read-only ZIP (CanModifyArchive == false) must also stay blocked and never fall back to raw clipboard.
        var roZipEntry = CreateArchiveEntry(ReadOnlyZipPath, "locked.txt", isDirectory: false);
        harness.ArchiveService.Seed(ReadOnlyZipPath, "", [roZipEntry]);

        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(ReadOnlyZipPath, ""));
        Assert.True(harness.FileList.IsArchiveView);
        Assert.False(harness.FileList.CanModifyArchive);

        Assert.Equal(0, await harness.Coordinator.CopySelectedAsync([roZipEntry]));
        Assert.Equal(0, await harness.Coordinator.CutSelectedAsync([roZipEntry]));
        Assert.Empty(harness.Clipboard.CopyFilesCalls);
        Assert.Equal(0, harness.Clipboard.CopyFilesAsyncCallCount);
        Assert.Empty(harness.Clipboard.CutFilesCalls);
        Assert.Empty(harness.Coordinator.ClipboardPaths);
        Assert.Empty(harness.FileList.CutPaths);
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    [Fact]
    public async Task WritableZip_Copy_RoutesThroughSharedVmAdapter_AndCutRemainsBlocked()
    {
        using var harness = CreateHarness();
        var zipEntry = CreateArchiveEntry(WritableZipPath, "notes.txt", isDirectory: false);
        harness.ArchiveService.Seed(WritableZipPath, "", [zipEntry]);

        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(WritableZipPath, ""));
        MarkWritableZip(harness.FileList);
        Assert.True(harness.FileList.IsArchiveView);
        Assert.True(harness.FileList.CanModifyArchive);

        var copied = await harness.Coordinator.CopySelectedAsync([zipEntry]);

        Assert.Equal(1, copied);
        Assert.Equal(1, harness.Clipboard.CopyFilesAsyncCallCount);
        Assert.Empty(harness.Clipboard.CopyFilesCalls);
        Assert.DoesNotContain(harness.Coordinator.ClipboardPaths, ArchivePathHelper.IsArchivePath);
        Assert.Contains(harness.FileList.SelectedEntries, e => e.FullPath == zipEntry.FullPath);
        Assert.False(harness.FileService.HasAnyMutationCall);

        // Archive cut is unsupported even inside a writable ZIP.
        var cut = await harness.Coordinator.CutSelectedAsync([zipEntry]);

        Assert.Equal(0, cut);
        Assert.Empty(harness.Clipboard.CutFilesCalls);
        Assert.False(harness.Coordinator.IsCutOperation);
        Assert.Empty(harness.FileList.CutPaths);
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    [Fact]
    public async Task StaleAndVirtualPaths_CopyAndCut_AreBlocked_AndNeverLeakToClipboard()
    {
        using var harness = CreateHarness();
        var staleArchiveEntry = CreateArchiveEntry(WritableZipPath, "stale.txt", isDirectory: false);

        // 1. Active view is a non-archive local path; stale archive entry must never reach clipboard.
        await harness.FileList.NavigateToAsync(FakeLocalDir);
        Assert.False(harness.FileList.IsArchiveView);

        Assert.Equal(0, await harness.Coordinator.CopySelectedAsync([staleArchiveEntry]));
        Assert.Equal(0, await harness.Coordinator.CutSelectedAsync([staleArchiveEntry]));
        Assert.Empty(harness.Clipboard.CopyFilesCalls);
        Assert.Equal(0, harness.Clipboard.CopyFilesAsyncCallCount);
        Assert.Empty(harness.Clipboard.CutFilesCalls);
        Assert.Empty(harness.Coordinator.ClipboardPaths);
        Assert.Empty(harness.FileList.CutPaths);

        // 2. Non-archive virtual & sentinel entries must be excluded by ExtractValidPaths.
        FileSystemEntry[] virtualEntries =
        [
            new() { Name = "Face", FullPath = $"{VirtualPath.AiFacePrefix}7", IsDirectory = true, IsVirtual = true },
            new() { Name = "Tag", FullPath = TagPathHelper.Build("Work", FileTagKind.Custom), IsDirectory = true },
            new() { Name = "AI", FullPath = VirtualPath.AiPeople, IsDirectory = true },
            new() { Name = "Plugin", FullPath = VirtualPath.BuildPluginPath("demo", "main"), IsDirectory = true },
            new() { Name = "Home", FullPath = VirtualPath.Home, IsDirectory = true },
            new() { Name = "Disks", FullPath = VirtualPath.Disks, IsDirectory = true },
            new() { Name = "Network", FullPath = VirtualPath.Network, IsDirectory = true },
            new() { Name = "Git", FullPath = VirtualPath.Git, IsDirectory = true },
            new() { Name = "Settings", FullPath = VirtualPath.Settings, IsDirectory = true },
            new() { Name = "Trash", FullPath = VirtualPath.SystemTrash, IsDirectory = true }
        ];

        Assert.Equal(0, await harness.Coordinator.CopySelectedAsync(virtualEntries));
        Assert.Equal(0, await harness.Coordinator.CutSelectedAsync(virtualEntries));
        Assert.Empty(harness.Clipboard.CopyFilesCalls);
        Assert.Empty(harness.Clipboard.CutFilesCalls);
        Assert.Empty(harness.Coordinator.ClipboardPaths);

        // 3. Inside writable ZIP subfolder, stale entries from another archive, parent folder, or local path are blocked.
        var subEntry = CreateArchiveEntry(WritableZipPath, "sub/inside.txt", isDirectory: false);
        var rootEntry = CreateArchiveEntry(WritableZipPath, "root.txt", isDirectory: false);
        var otherArchiveEntry = CreateArchiveEntry(OtherZipPath, "sub/other.txt", isDirectory: false);
        var staleLocalEntry = new FileSystemEntry { Name = "doc.txt", FullPath = $"{FakeLocalDir}/doc.txt" };
        harness.ArchiveService.Seed(WritableZipPath, "sub", [subEntry]);

        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(WritableZipPath, "sub"));
        MarkWritableZip(harness.FileList);

        Assert.Equal(0, await harness.Coordinator.CopySelectedAsync([otherArchiveEntry]));
        Assert.Equal(0, await harness.Coordinator.CopySelectedAsync([rootEntry]));
        Assert.Equal(0, await harness.Coordinator.CopySelectedAsync([staleLocalEntry]));
        Assert.Equal(0, harness.Clipboard.CopyFilesAsyncCallCount);
        Assert.Empty(harness.Clipboard.CopyFilesCalls);

        // 4. Remote paths remain supported outside archive view.
        await harness.FileList.NavigateToAsync(FakeLocalDir);
        var remoteEntry = new FileSystemEntry
        {
            Name = "remote.txt",
            FullPath = VirtualPath.BuildRemotePath("srv1", "/docs/remote.txt")
        };
        Assert.Equal(1, await harness.Coordinator.CopySelectedAsync([remoteEntry]));
        Assert.Single(harness.Clipboard.CopyFilesCalls);
        Assert.Equal([remoteEntry.FullPath], harness.Clipboard.CopyFilesCalls[0]);
    }

    [Fact]
    public async Task ArchivePaste_ReadOnlyAndStaleBlocked_WritableZipRoutesThroughVmAdapter_AndVirtualSourceNeverHitsLocalFs()
    {
        using var harness = CreateHarness();
        var incomingLocalPath = $"{FakeLocalDir}/incoming.txt";
        harness.Clipboard.SetInAppFiles([incomingLocalPath], ClipboardOperation.Copy);

        // 1. Read-only archive rejects paste with zero mutation tasks and zero local calls.
        var tarEntry = CreateArchiveEntry(ReadOnlyTarPath, "keep.txt", isDirectory: false);
        harness.ArchiveService.Seed(ReadOnlyTarPath, "", [tarEntry]);
        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(ReadOnlyTarPath, ""));
        Assert.False(harness.FileList.CanModifyArchive);

        var roResult = await harness.Coordinator.PasteAsync(ArchivePathHelper.Build(ReadOnlyTarPath, ""));
        Assert.Empty(roResult);
        Assert.Empty(harness.TaskManager.RunRequests);
        Assert.False(harness.FileService.HasAnyMutationCall);

        // 2. Stale archive target while active view is on a local directory is blocked.
        await harness.FileList.NavigateToAsync(FakeLocalDir);
        var staleResult = await harness.Coordinator.PasteAsync(ArchivePathHelper.Build(WritableZipPath, ""));
        Assert.Empty(staleResult);
        Assert.Empty(harness.TaskManager.RunRequests);
        Assert.False(harness.FileService.HasAnyMutationCall);

        // 3. Writable ZIP delegates through FileListViewModel.PasteAsync -> AddFilesToZipAsync -> RunZipMutationAsync.
        var existingZipEntry = CreateArchiveEntry(WritableZipPath, "existing.txt", isDirectory: false);
        harness.ArchiveService.Seed(WritableZipPath, "", [existingZipEntry]);
        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(WritableZipPath, ""));
        MarkWritableZip(harness.FileList);

        var addedArchivePath = ArchivePathHelper.Build(WritableZipPath, "incoming.txt");
        harness.TaskManager.InterceptRunResult = (request, resultType) =>
        {
            if (resultType == typeof(IReadOnlyList<string>))
            {
                harness.ArchiveService.AddEntry(WritableZipPath, "", CreateArchiveEntry(WritableZipPath, "incoming.txt", isDirectory: false));
                return (IReadOnlyList<string>)[addedArchivePath];
            }
            return null;
        };

        var pasted = await harness.Coordinator.PasteAsync(ArchivePathHelper.Build(WritableZipPath, ""));

        Assert.Equal([addedArchivePath], pasted);
        var req = Assert.Single(harness.TaskManager.RunRequests);
        Assert.Equal(BackgroundTaskKind.Generic, req.Kind);
        Assert.Equal(WritableZipPath, req.Destination);
        Assert.Equal(harness.FileList.TaskOriginId, req.OriginId);
        Assert.Equal([incomingLocalPath], req.Sources);
        Assert.False(harness.FileService.HasAnyMutationCall);

        // 4. Poisoned archive virtual path on clipboard must never hit local FS when pasting into an existing local dir.
        await harness.FileList.NavigateToAsync(FakeLocalDir);
        harness.Clipboard.SetInAppFiles([ArchivePathHelper.Build(WritableZipPath, "secret.txt")], ClipboardOperation.Copy);

        var blockedLocalPaste = await harness.Coordinator.PasteAsync(Path.GetTempPath());
        Assert.Empty(blockedLocalPaste);
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    [Fact]
    public async Task ArchiveDelete_ReadOnlyAndStaleBlocked_WritableZipRoutesThroughVmAdapter()
    {
        using var harness = CreateHarness();
        var tarEntry = CreateArchiveEntry(ReadOnlyTarPath, "locked.txt", isDirectory: false);
        harness.ArchiveService.Seed(ReadOnlyTarPath, "", [tarEntry]);

        var prompts = new List<string>();
        harness.Coordinator.ConfirmDeleteHookForTests = (_, message, _, _, _) =>
        {
            prompts.Add(message);
            return Task.FromResult(true);
        };

        // 1. Read-only archive blocks delete without prompting or calling local FS.
        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(ReadOnlyTarPath, ""));
        Assert.Equal(0, await harness.Coordinator.DeleteSelectedAsync([tarEntry], confirm: false, permanent: false));
        Assert.Empty(prompts);
        Assert.Empty(harness.TaskManager.RunRequests);
        Assert.False(harness.FileService.HasAnyMutationCall);

        // 2. Stale archive entry when active view is a local directory (even with ConfirmBeforeTrash == false)
        // must never reach local trash/delete.
        await harness.FileList.NavigateToAsync(FakeLocalDir);
        harness.FileList.ConfirmBeforeTrash = false;
        var staleZipEntry = CreateArchiveEntry(WritableZipPath, "ghost.txt", isDirectory: false);

        Assert.Equal(0, await harness.Coordinator.DeleteSelectedAsync([staleZipEntry], confirm: false, permanent: false));
        Assert.Empty(prompts);
        Assert.Empty(harness.TaskManager.RunRequests);
        Assert.False(harness.FileService.HasAnyMutationCall);

        // 3. Stale entry from another ZIP while viewing writable ZIP is blocked.
        var zipEntry = CreateArchiveEntry(WritableZipPath, "remove.txt", isDirectory: false);
        var otherZipEntry = CreateArchiveEntry(OtherZipPath, "other.txt", isDirectory: false);
        harness.ArchiveService.Seed(WritableZipPath, "", [zipEntry]);
        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(WritableZipPath, ""));
        MarkWritableZip(harness.FileList);

        Assert.Equal(0, await harness.Coordinator.DeleteSelectedAsync([otherZipEntry], confirm: false, permanent: false));
        Assert.Empty(prompts);
        Assert.Empty(harness.TaskManager.RunRequests);

        // 4. Writable ZIP prompts with legacy archive confirmation and routes through RunZipMutationAsync.
        harness.FileList.ConfirmBeforeTrash = false;
        harness.Coordinator.ConfirmDeleteHookForTests = (_, message, _, _, _) =>
        {
            prompts.Add(message);
            return Task.FromResult(false);
        };

        var cancelled = await harness.Coordinator.DeleteSelectedAsync([zipEntry], confirm: false, permanent: false);
        Assert.Equal(0, cancelled);
        Assert.Single(prompts);
        Assert.Equal(
            LocalizationText.Get("archive.delete_entries_confirm", LocalizationText.Get("confirm.item_quote", zipEntry.Name)),
            prompts[0]);
        Assert.False(harness.FileList.IsDeleteConfirmDialogVisible);
        Assert.Empty(harness.TaskManager.RunRequests);

        harness.TaskManager.InterceptRunResult = (_, resultType) =>
        {
            if (resultType == typeof(bool))
            {
                harness.ArchiveService.RemoveEntry(WritableZipPath, "", zipEntry.FullPath);
                return true;
            }
            return null;
        };
        harness.Coordinator.ConfirmDeleteHookForTests = (_, message, _, _, _) =>
        {
            prompts.Add(message);
            return Task.FromResult(true);
        };

        var deleted = await harness.Coordinator.DeleteSelectedAsync([zipEntry], confirm: false, permanent: false);
        Assert.Equal(1, deleted);
        Assert.Equal(2, prompts.Count);
        var req = Assert.Single(harness.TaskManager.RunRequests);
        Assert.Equal(BackgroundTaskKind.Generic, req.Kind);
        Assert.Equal(WritableZipPath, req.Destination);
        Assert.Equal(harness.FileList.TaskOriginId, req.OriginId);
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    [Fact]
    public async Task CreateNewFolderAndFile_ReadOnlyAndStaleArchivePaths_BlockedWithZeroLocalCalls()
    {
        using var harness = CreateHarness();
        var tarDir = ArchivePathHelper.Build(ReadOnlyTarPath, "");
        var roZipDir = ArchivePathHelper.Build(ReadOnlyZipPath, "");
        var writableZipDir = ArchivePathHelper.Build(WritableZipPath, "");
        var writableZipSubDir = ArchivePathHelper.Build(WritableZipPath, "sub");

        harness.ArchiveService.Seed(ReadOnlyTarPath, "", [CreateArchiveEntry(ReadOnlyTarPath, "a.txt", false)]);
        harness.ArchiveService.Seed(ReadOnlyZipPath, "", [CreateArchiveEntry(ReadOnlyZipPath, "a.txt", false)]);
        harness.ArchiveService.Seed(WritableZipPath, "", [CreateArchiveEntry(WritableZipPath, "a.txt", false)]);

        // 1. Read-only TAR and read-only ZIP block creation before loading actions or touching local FS.
        await harness.FileList.NavigateToAsync(tarDir);
        Assert.Null(await harness.Coordinator.CreateFolderAsync(tarDir));
        Assert.Null(await harness.Coordinator.CreateFileAsync(tarDir, ".txt"));

        await harness.FileList.NavigateToAsync(roZipDir);
        Assert.Null(await harness.Coordinator.CreateFolderAsync(roZipDir));
        Assert.Null(await harness.Coordinator.CreateFileAsync(roZipDir, ".md"));

        // 2. Stale archive path after switching back to a local directory is blocked with zero local calls.
        await harness.FileList.NavigateToAsync(FakeLocalDir);
        Assert.Null(await harness.Coordinator.CreateFolderAsync(writableZipDir));
        Assert.Null(await harness.Coordinator.CreateFileAsync(writableZipDir, ".txt"));

        // 3. Stale subfolder or stale local path while in writable ZIP root is blocked.
        await harness.FileList.NavigateToAsync(writableZipDir);
        MarkWritableZip(harness.FileList);
        Assert.Null(await harness.Coordinator.CreateFolderAsync(writableZipSubDir));
        Assert.Null(await harness.Coordinator.CreateFileAsync(writableZipSubDir, ".json"));
        Assert.Null(await harness.Coordinator.CreateFolderAsync(FakeLocalDir));
        Assert.Null(await harness.Coordinator.CreateFileAsync(FakeLocalDir, ".txt"));

        Assert.Empty(harness.ContextMenu.IsAppInstalledCalls);
        Assert.Empty(harness.TaskManager.RunRequests);
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    [Fact]
    public async Task CreateNewFolder_WritableZip_ReusesSharedNewItemActionsAndVmAdapter_WithoutLocalCalls()
    {
        var selectedPaths = new List<string>();
        var pendingRenamePaths = new List<string>();
        using var harness = CreateHarness(
            onSelectPath: selectedPaths.Add,
            onPendingRename: pendingRenamePaths.Add);

        var zipRoot = ArchivePathHelper.Build(WritableZipPath, "");
        harness.ArchiveService.Seed(WritableZipPath, "", [CreateArchiveEntry(WritableZipPath, "existing.txt", false)]);
        await harness.FileList.NavigateToAsync(zipRoot);
        MarkWritableZip(harness.FileList);

        harness.TaskManager.InterceptRunResult = (_, resultType) =>
        {
            if (resultType == typeof(string))
            {
                const string key = "新建文件夹";
                harness.ArchiveService.AddEntry(WritableZipPath, "", CreateArchiveEntry(WritableZipPath, key + "/", isDirectory: true));
                return key;
            }
            return null;
        };

        var created = await harness.Coordinator.CreateFolderAsync(zipRoot);

        var expectedPath = ArchivePathHelper.Build(WritableZipPath, "新建文件夹/");
        Assert.Equal(expectedPath, created);
        Assert.NotEmpty(harness.ContextMenu.IsAppInstalledCalls);
        var req = Assert.Single(harness.TaskManager.RunRequests);
        Assert.Equal(BackgroundTaskKind.Generic, req.Kind);
        Assert.Equal(WritableZipPath, req.Destination);
        Assert.Equal(harness.FileList.TaskOriginId, req.OriginId);
        Assert.Equal([expectedPath], selectedPaths);
        Assert.Equal([expectedPath], pendingRenamePaths);
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    [Theory]
    [InlineData(".txt", "未命名.txt")]
    [InlineData(".md", "未命名.md")]
    [InlineData(".docx", "未命名.docx")]
    [InlineData(".custom", "未命名.custom")]
    public async Task CreateNewFile_WritableZip_ReusesSharedNewItemActionsAndVmAdapter_WithoutLocalCalls(
        string extension,
        string createdKey)
    {
        var selectedPaths = new List<string>();
        var pendingRenamePaths = new List<string>();
        using var harness = CreateHarness(
            onSelectPath: selectedPaths.Add,
            onPendingRename: pendingRenamePaths.Add);

        harness.ContextMenu.InstalledBundleIds.Add("com.microsoft.Word");
        var zipRoot = ArchivePathHelper.Build(WritableZipPath, "");
        harness.ArchiveService.Seed(WritableZipPath, "", [CreateArchiveEntry(WritableZipPath, "existing.txt", false)]);
        await harness.FileList.NavigateToAsync(zipRoot);
        MarkWritableZip(harness.FileList);

        harness.TaskManager.InterceptRunResult = (_, resultType) =>
        {
            if (resultType == typeof(string))
            {
                harness.ArchiveService.AddEntry(WritableZipPath, "", CreateArchiveEntry(WritableZipPath, createdKey, isDirectory: false));
                return createdKey;
            }
            return null;
        };

        var created = await harness.Coordinator.CreateFileAsync(zipRoot, extension);

        var expectedPath = ArchivePathHelper.Build(WritableZipPath, createdKey);
        Assert.Equal(expectedPath, created);
        Assert.NotEmpty(harness.ContextMenu.IsAppInstalledCalls);
        var req = Assert.Single(harness.TaskManager.RunRequests);
        Assert.Equal(BackgroundTaskKind.Generic, req.Kind);
        Assert.Equal(WritableZipPath, req.Destination);
        Assert.Equal(harness.FileList.TaskOriginId, req.OriginId);
        Assert.Equal([expectedPath], selectedPaths);
        Assert.Equal([expectedPath], pendingRenamePaths);
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    [Fact]
    public async Task CreateNewFolder_WritableZip_GuardsFocusSwitchDuringLoadNewItemActionsAsync()
    {
        var selectedPaths = new List<string>();
        var pendingRenamePaths = new List<string>();
        using var secondaryHarness = CreateHarness();
        await secondaryHarness.FileList.NavigateToAsync(FakeLocalDir);

        FileListViewModel? activeList = null;
        using var harness = CreateHarness(
            activeListOverride: () => activeList!,
            onSelectPath: selectedPaths.Add,
            onPendingRename: pendingRenamePaths.Add);
        activeList = harness.FileList;

        var zipRoot = ArchivePathHelper.Build(WritableZipPath, "");
        harness.ArchiveService.Seed(WritableZipPath, "", [CreateArchiveEntry(WritableZipPath, "existing.txt", false)]);
        await harness.FileList.NavigateToAsync(zipRoot);
        MarkWritableZip(harness.FileList);

        var enteredLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseLoad = new ManualResetEventSlim(false);
        harness.ContextMenu.OnIsAppInstalled = _ =>
        {
            enteredLoad.TrySetResult();
            releaseLoad.Wait(TimeSpan.FromSeconds(5));
        };

        var createTask = harness.Coordinator.CreateFolderAsync(zipRoot);
        await enteredLoad.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Switch focus to another pane while LoadNewItemActionsAsync is still running.
        activeList = secondaryHarness.FileList;
        releaseLoad.Set();

        var created = await createTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(created);
        Assert.Empty(harness.TaskManager.RunRequests);
        Assert.Empty(selectedPaths);
        Assert.Empty(pendingRenamePaths);
        Assert.False(harness.FileService.HasAnyMutationCall);
        Assert.False(secondaryHarness.FileService.HasAnyMutationCall);
    }

    [Fact]
    public async Task CreateNewFile_WritableZip_GuardsPathSwitchDuringLoadNewItemActionsAsync()
    {
        var selectedPaths = new List<string>();
        var pendingRenamePaths = new List<string>();
        using var harness = CreateHarness(
            onSelectPath: selectedPaths.Add,
            onPendingRename: pendingRenamePaths.Add);

        var zipRoot = ArchivePathHelper.Build(WritableZipPath, "");
        var zipSub = ArchivePathHelper.Build(WritableZipPath, "sub");
        harness.ArchiveService.Seed(WritableZipPath, "", [CreateArchiveEntry(WritableZipPath, "existing.txt", false)]);
        harness.ArchiveService.Seed(WritableZipPath, "sub", [CreateArchiveEntry(WritableZipPath, "sub/child.txt", false)]);
        await harness.FileList.NavigateToAsync(zipRoot);
        MarkWritableZip(harness.FileList);

        var enteredLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseLoad = new ManualResetEventSlim(false);
        harness.ContextMenu.OnIsAppInstalled = _ =>
        {
            enteredLoad.TrySetResult();
            releaseLoad.Wait(TimeSpan.FromSeconds(5));
        };

        var createTask = harness.Coordinator.CreateFileAsync(zipRoot, ".txt");
        await enteredLoad.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Navigate the active pane to a different archive path while LoadNewItemActionsAsync is in flight.
        await harness.FileList.NavigateToAsync(zipSub);
        MarkWritableZip(harness.FileList);
        releaseLoad.Set();

        var created = await createTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(created);
        Assert.Empty(harness.TaskManager.RunRequests);
        Assert.Empty(selectedPaths);
        Assert.Empty(pendingRenamePaths);
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    // ── Pure-Fake Harness & Test Doubles (Zero Real Filesystem Mutations) ──

    private static void MarkWritableZip(FileListViewModel fileList)
    {
        var method = typeof(FileListViewModel).GetMethod(
            "SetWritableZipRevision",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var fakeRevision = new ZipRevision(new FileIdentitySnapshot("fake-zip-id", ""), 256, DateTime.UnixEpoch);
        method!.Invoke(fileList, [fakeRevision]);
    }

    private static FileSystemEntry CreateArchiveEntry(string archivePath, string internalPath, bool isDirectory)
    {
        var trimmed = internalPath.TrimEnd('/');
        var name = Path.GetFileName(trimmed);
        return new FileSystemEntry
        {
            Name = name,
            FullPath = ArchivePathHelper.Build(archivePath, internalPath),
            IsDirectory = isDirectory,
            Extension = isDirectory ? string.Empty : Path.GetExtension(name)
        };
    }

    private static ArchiveTestHarness CreateHarness(
        Func<FileListViewModel>? activeListOverride = null,
        Action<string>? onSelectPath = null,
        Action<string>? onPendingRename = null)
    {
        var fileService = new FakeFileService(FakeHomeDir, FakeRootDir, FakeTrashDir);
        var archiveService = new FakeArchiveService();
        var clipboard = new FakeClipboardService();
        var contextMenu = new FakeContextMenuService();
        var taskManager = new FakeBackgroundTaskManager();
        var settings = new FakeSettingsService();

        var navigation = new NavigationViewModel(fileService);
        var fileOpsVm = new FileOpsViewModel(
            clipboardService: clipboard,
            fileService: fileService,
            taskManager: taskManager);
        var searchVm = new SearchViewModel();
        var archiveVm = new ArchiveViewModel(archiveService, taskManager, fileService: fileService);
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
            fileService,
            contextMenuService: contextMenu,
            clipboardService: clipboard,
            settingsService: settings,
            archiveService: archiveService);
        fileList.SetCloudDriveServiceForTests(NoOpCloudDriveService.Instance);

        var services = new MinimalServiceProvider(new Dictionary<Type, object>
        {
            [typeof(IFileService)] = fileService,
            [typeof(IArchiveService)] = archiveService,
            [typeof(IClipboardService)] = clipboard,
            [typeof(IContextMenuService)] = contextMenu,
            [typeof(IBackgroundTaskManager)] = taskManager,
            [typeof(ISettingsService)] = settings
        });

        var coordinator = new FileOperationsCoordinator(
            services,
            activeListOverride ?? (() => fileList),
            onSelectPath: onSelectPath,
            onPendingRename: onPendingRename);

        return new ArchiveTestHarness(fileList, coordinator, fileService, archiveService, clipboard, contextMenu, taskManager);
    }

    private sealed class ArchiveTestHarness(
        FileListViewModel fileList,
        FileOperationsCoordinator coordinator,
        FakeFileService fileService,
        FakeArchiveService archiveService,
        FakeClipboardService clipboard,
        FakeContextMenuService contextMenu,
        FakeBackgroundTaskManager taskManager) : IDisposable
    {
        public FileListViewModel FileList { get; } = fileList;
        public FileOperationsCoordinator Coordinator { get; } = coordinator;
        public FakeFileService FileService { get; } = fileService;
        public FakeArchiveService ArchiveService { get; } = archiveService;
        public FakeClipboardService Clipboard { get; } = clipboard;
        public FakeContextMenuService ContextMenu { get; } = contextMenu;
        public FakeBackgroundTaskManager TaskManager { get; } = taskManager;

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
            if (!_values.TryGetValue(key, out var raw)) return defaultValue;
            if (typeof(T) == typeof(string)) return (T)(object)raw;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var b)) return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(raw, out var i)) return (T)(object)i;
            if (typeof(T).IsEnum && Enum.TryParse(typeof(T), raw, ignoreCase: true, out var e)) return (T)e;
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

    private sealed class FakeArchiveService : IArchiveService
    {
        private readonly Dictionary<(string ArchivePath, string InternalPath), List<FileSystemEntry>> _entries = new();

        public void Seed(string archivePath, string internalPath, IEnumerable<FileSystemEntry> entries)
            => _entries[(archivePath, internalPath.Trim('/'))] = [.. entries];

        public void AddEntry(string archivePath, string internalPath, FileSystemEntry entry)
        {
            var key = (archivePath, internalPath.Trim('/'));
            if (!_entries.TryGetValue(key, out var list))
                _entries[key] = list = [];
            list.Add(entry);
        }

        public void RemoveEntry(string archivePath, string internalPath, string fullPath)
        {
            var key = (archivePath, internalPath.Trim('/'));
            if (_entries.TryGetValue(key, out var list))
                list.RemoveAll(e => string.Equals(e.FullPath, fullPath, StringComparison.Ordinal));
        }

        public bool IsArchiveFile(string filePath)
            => filePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
               || filePath.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)
               || filePath.EndsWith(".7z", StringComparison.OrdinalIgnoreCase);

        public Task<IReadOnlyList<FileSystemEntry>> GetArchiveContentsAsync(
            string archivePath,
            string internalPath = "",
            string? password = null)
        {
            var key = (archivePath, (internalPath ?? string.Empty).Trim('/'));
            return Task.FromResult<IReadOnlyList<FileSystemEntry>>(
                _entries.TryGetValue(key, out var list) ? [.. list] : []);
        }

        public Task ExtractAsync(
            string archivePath,
            string destinationPath,
            IProgress<ArchiveProgress>? progress = null,
            CancellationToken ct = default,
            string? password = null)
            => throw new InvalidOperationException("Real extraction should not run in fake unit test.");

        public Task<string> ExtractEntryToTempAsync(string archivePath, string entryKey, string? password = null)
            => throw new InvalidOperationException("Real extraction should not run in fake unit test.");

        public bool IsEncrypted(string archivePath) => false;

        public Task<string> CompressAsync(
            CompressOptions options,
            IProgress<ArchiveProgress>? progress = null,
            CancellationToken ct = default)
            => throw new InvalidOperationException("Real compression should not run in fake unit test.");
    }

    private sealed class FakeClipboardService : IClipboardService
    {
        private ClipboardEntry? _entry;

        public List<string[]> CopyFilesCalls { get; } = [];
        public List<(string[] Paths, FileTag? SourceTag)> CutFilesCalls { get; } = [];
        public int CopyFilesAsyncCallCount { get; private set; }

        public Task<bool>? PendingFileCopy => null;
        public bool HasClipboardFiles => _entry is { IsEmpty: false };
        public bool HasPasteableContent => _entry is { IsEmpty: false };

        public void SetInAppFiles(IEnumerable<string> paths, ClipboardOperation operation, FileTag? sourceTag = null)
        {
            _entry = new ClipboardEntry
            {
                SourcePaths = [.. paths],
                Operation = operation,
                SourceTag = sourceTag
            };
        }

        public void CopyFiles(string[] paths)
        {
            CopyFilesCalls.Add([.. paths]);
            _entry = new ClipboardEntry { SourcePaths = [.. paths], Operation = ClipboardOperation.Copy };
        }

        public Task<bool> CopyFilesAsync(Func<Task<string[]>> prepare)
        {
            // Intercept async staging without invoking prepare() so zero real temp directories are created.
            CopyFilesAsyncCallCount++;
            _entry = new ClipboardEntry
            {
                SourcePaths = ["/virtual-archive-tests/staged/copied-entry"],
                Operation = ClipboardOperation.Copy
            };
            return Task.FromResult(true);
        }

        public void CutFiles(string[] paths, FileTag? sourceTag = null)
        {
            CutFilesCalls.Add(([.. paths], sourceTag));
            _entry = new ClipboardEntry
            {
                SourcePaths = [.. paths],
                Operation = ClipboardOperation.Cut,
                SourceTag = sourceTag
            };
        }

        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task PasteFilesAsync(string targetDirectory) => Task.CompletedTask;
        public ClipboardPasteKind GetPasteKind() => _entry is { IsEmpty: false } ? ClipboardPasteKind.InAppFiles : ClipboardPasteKind.None;
        public bool TryAdoptExternalFiles() => false;
        public ClipboardImageData? ReadExternalImage() => null;
        public ClipboardEntry? GetClipboardEntry() => _entry;
        public void Clear() => _entry = null;
    }

    private sealed class FakeContextMenuService : IContextMenuService
    {
        private readonly object _gate = new();
        public List<string> IsAppInstalledCalls { get; } = [];
        public HashSet<string> InstalledBundleIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Action<string>? OnIsAppInstalled { get; set; }

        public bool IsAppInstalled(string bundleIdentifier)
        {
            lock (_gate)
                IsAppInstalledCalls.Add(bundleIdentifier);
            OnIsAppInstalled?.Invoke(bundleIdentifier);
            return InstalledBundleIds.Contains(bundleIdentifier);
        }

        public Task<IReadOnlyList<ContextMenuAction>> GetFileContextMenuActionsAsync(FileSystemEntry entry)
            => Task.FromResult<IReadOnlyList<ContextMenuAction>>([]);
        public Task<IReadOnlyList<ContextMenuAction>> GetBackgroundContextMenuActionsAsync(string currentDirectory)
            => Task.FromResult<IReadOnlyList<ContextMenuAction>>([]);
        public Task<IReadOnlyList<ContextMenuAction>> GetTrashFileContextMenuActionsAsync(FileSystemEntry entry)
            => Task.FromResult<IReadOnlyList<ContextMenuAction>>([]);
        public Task<IReadOnlyList<ContextMenuAction>> GetTrashBackgroundContextMenuActionsAsync()
            => Task.FromResult<IReadOnlyList<ContextMenuAction>>([]);
        public Task<IReadOnlyList<RegisteredApp>> GetApplicationsForFileAsync(string filePath)
            => Task.FromResult<IReadOnlyList<RegisteredApp>>([]);
        public Task<ContextMenuIconGroup> GetDefaultApplicationIconsAsync(IReadOnlyList<string> filePaths)
            => Task.FromResult(new ContextMenuIconGroup([], false));
        public Task<IReadOnlyList<ContextMenuAction>> GetOpenWithActionsAsync(string filePath)
            => Task.FromResult<IReadOnlyList<ContextMenuAction>>([]);
        public Task<IReadOnlyList<ContextMenuAction>> GetTopLevelOpenWithActionsAsync(string path)
            => Task.FromResult<IReadOnlyList<ContextMenuAction>>([]);
    }

    private sealed class FakeBackgroundTaskManager : IBackgroundTaskManager
    {
        private readonly List<BackgroundTaskInfo> _tasks = [];
        private readonly List<FileTaskRequest> _runRequests = [];

        public IReadOnlyList<BackgroundTaskInfo> Tasks => _tasks;
        public IReadOnlyList<FileTaskRequest> RunRequests => _runRequests;
        public event Action? TasksChanged;

        public Func<FileTaskRequest, Type, object?>? InterceptRunResult { get; set; }

        public Task<T> RunAsync<T>(
            FileTaskRequest request,
            Func<FileTaskContext, Task<T>> execute,
            CancellationToken cancellationToken = default)
        {
            _runRequests.Add(request);
            var info = new BackgroundTaskInfo
            {
                Kind = request.Kind,
                Label = request.Label,
                Request = request,
                OriginId = request.OriginId,
                State = BackgroundTaskState.Completed
            };
            _tasks.Add(info);
            TasksChanged?.Invoke();

            if (InterceptRunResult != null)
            {
                var intercepted = InterceptRunResult(request, typeof(T));
                if (intercepted is T typed)
                    return Task.FromResult(typed);
            }

            return FileTaskContext.RunUnmanagedAsync(execute, cancellationToken);
        }

        public BackgroundTaskInfo AddTask(string label, Func<Task>? onCompleted = null)
            => AddTask(label, BackgroundTaskKind.Generic, onCompleted);

        public BackgroundTaskInfo AddTask(
            string label,
            BackgroundTaskKind kind,
            Func<Task>? onCompleted = null,
            Func<Task>? retryAction = null)
        {
            var info = new BackgroundTaskInfo { Label = label, Kind = kind, OnCompleted = onCompleted, RetryAction = retryAction };
            _tasks.Add(info);
            TasksChanged?.Invoke();
            return info;
        }

        public void UpdateProgress(string taskId, double progress, string currentFile, string? label = null) { }
        public void CompleteTask(string taskId) { }
        public void FailTask(string taskId, string error, string? errorDetail = null) { }
        public void CancelTask(string taskId) { }
        public void RetryTask(string taskId) { }
        public void MinimizeTask(string taskId) { }
        public void RemoveTask(string taskId) { }
    }

    private sealed class FakeFileService(string homeDir, string rootDir, string trashDir) : IFileService
    {
        public List<(string ParentPath, string Name)> CreateFolderCalls { get; } = [];
        public List<(string ParentPath, string Name)> CreateFileCalls { get; } = [];
        public List<string> DeleteCalls { get; } = [];
        public List<string> PermanentDeleteCalls { get; } = [];
        public List<(string Source, string Destination)> CopyCalls { get; } = [];
        public List<(string Source, string Destination)> MoveCalls { get; } = [];
        public List<(string Path, string NewName)> RenameCalls { get; } = [];

        public bool HasAnyMutationCall
            => CreateFolderCalls.Count > 0
               || CreateFileCalls.Count > 0
               || DeleteCalls.Count > 0
               || PermanentDeleteCalls.Count > 0
               || CopyCalls.Count > 0
               || MoveCalls.Count > 0
               || RenameCalls.Count > 0;

        public string HomeDirectory { get; } = homeDir;
        public string RootDirectory { get; } = rootDir;
        public string TrashDirectory { get; } = trashDir;

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path,
            int batchSize = 256,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return [];
            await Task.CompletedTask;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(false);

        public Task<string> CreateFolderAsync(string parentPath, string name)
        {
            CreateFolderCalls.Add((parentPath, name));
            return Task.FromResult(CombinePath(parentPath, name));
        }

        public Task<string> CreateFileAsync(string parentPath, string name)
        {
            CreateFileCalls.Add((parentPath, name));
            return Task.FromResult(CombinePath(parentPath, name));
        }

        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content)
        {
            CreateFileCalls.Add((parentPath, name));
            return Task.FromResult(CombinePath(parentPath, name));
        }

        public Task DeleteAsync(string path, bool moveToTrash = true)
        {
            DeleteCalls.Add(path);
            return Task.CompletedTask;
        }

        public Task DeletePermanentlyAsync(string path)
        {
            PermanentDeleteCalls.Add(path);
            return Task.CompletedTask;
        }

        public Task EmptyTrashAsync() => Task.CompletedTask;

        public Task RenameAsync(string path, string newName)
        {
            RenameCalls.Add((path, newName));
            return Task.CompletedTask;
        }

        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false)
        {
            MoveCalls.Add((sourcePath, destinationDirectory));
            return Task.CompletedTask;
        }

        public Task CopyAsync(string sourcePath, string destinationDirectory)
        {
            CopyCalls.Add((sourcePath, destinationDirectory));
            return Task.CompletedTask;
        }

        public string GetParentPath(string path) => RootDirectory;
        public string CombinePath(string directory, string name) => $"{directory.TrimEnd('/')}/{name}";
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
        {
            foreach (var src in sourcePaths)
                MoveCalls.Add((src, destinationDirectory));
            return Task.CompletedTask;
        }
    }
}
