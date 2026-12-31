using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class ArchiveContextMenuParityTests : IDisposable
{
    private const string FakeHomeDir = "/virtual-archive-ctx-tests/home";
    private const string FakeRootDir = "/virtual-archive-ctx-tests";
    private const string FakeTrashDir = "/virtual-archive-ctx-tests/trash";
    private const string FakeLocalDir = "/virtual-archive-ctx-tests/local";
    private const string FakeOtherLocalDir = "/virtual-archive-ctx-tests/other-local";
    private const string FakePickedOutDir = "/virtual-archive-ctx-tests/picked-out";
    private const string ReadOnlyTarPath = "/virtual-archive-ctx-tests/readonly.tar";
    private const string ReadOnlyZipPath = "/virtual-archive-ctx-tests/readonly.zip";
    private const string WritableZipPath = "/virtual-archive-ctx-tests/writable.zip";
    private const string OtherZipPath = "/virtual-archive-ctx-tests/other.zip";
    private const string LocalArchiveZipPath = "/virtual-archive-ctx-tests/local/release.zip";

    public ArchiveContextMenuParityTests()
    {
        AwContextMenuBuilder.ConfirmEmptyTrashHookForTests = null;
    }

    public void Dispose()
    {
        AwContextMenuBuilder.ConfirmEmptyTrashHookForTests = null;
    }

    [Fact]
    public async Task ReadOnlyArchive_FileAndBlankMenus_MatchExactLegacyItems_AndNeverHydrateLocalServices()
    {
        using var harness = CreateHarness();
        var fileEntry = CreateArchiveEntry(ReadOnlyTarPath, "readme.txt", isDirectory: false);
        var fileEntry2 = CreateArchiveEntry(ReadOnlyTarPath, "notes.txt", isDirectory: false);
        var dirEntry = CreateArchiveEntry(ReadOnlyTarPath, "sub/", isDirectory: true);
        harness.ArchiveService.Seed(ReadOnlyTarPath, "", [fileEntry, fileEntry2, dirEntry]);

        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(ReadOnlyTarPath, ""));
        Assert.True(harness.FileList.IsArchiveView);
        Assert.False(harness.FileList.CanModifyArchive);

        // 1. Single file in read-only archive -> exact [打开, 解压此文件]
        var singleFileCtx = CreateMenuContext(harness, target: fileEntry, selected: [fileEntry]);
        await AwContextMenuBuilder.HydrateContextAsync(singleFileCtx);
        Assert.Empty(harness.Services.RequestedServiceTypes);
        Assert.Empty(harness.ContextMenu.IsAppInstalledCalls);
        Assert.Empty(harness.ContextMenu.GetApplicationsForFileCalls);
        Assert.Empty(harness.ContextMenu.GetDefaultApplicationIconsCalls);

        var singleFileMenu = AwContextMenuBuilder.BuildFileMenu(singleFileCtx);
        Assert.Equal(
            [LocalizationText.Get("打开"), LocalizationText.Get("archive.extract_item")],
            singleFileMenu.Select(m => m.Label).ToArray());
        Assert.True(HasIcon(singleFileMenu[0], AppIcons.Open));
        Assert.True(HasIcon(singleFileMenu[1], AppIcons.Extract));
        Assert.DoesNotContain(singleFileMenu, m => m.Label is "拷贝" or "剪切" or "粘贴" or "删除" or "重命名" or "压缩" or "标签" or "打开方式" or "查看文件信息");

        // Trigger single file extraction -> routes through QueueArchiveExtraction (NamedFolder + OriginId)
        var extractSingleObserved = new TaskCompletionSource<(string ArchivePath, ArchiveExtractionOptions Options)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ArchiveService.OnExtractOptions = (archivePath, options) =>
            extractSingleObserved.TrySetResult((archivePath, options));

        InvokeEntry(singleFileMenu[1]);
        var singleExtract = await extractSingleObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ReadOnlyTarPath, singleExtract.ArchivePath);
        Assert.Equal(FakeRootDir, singleExtract.Options.Directory);
        Assert.Equal(ArchiveExtractionMode.NamedFolder, singleExtract.Options.Mode);
        Assert.Equal(["readme.txt"], singleExtract.Options.EntryKeys);

        var singleReq = Assert.Single(harness.TaskManager.RunRequests);
        Assert.Equal(BackgroundTaskKind.Extract, singleReq.Kind);
        Assert.Equal(harness.FileList.TaskOriginId, singleReq.OriginId);
        Assert.Equal([ReadOnlyTarPath], singleReq.Sources);
        Assert.Equal(FakeRootDir, singleReq.Destination);
        Assert.False(harness.FileService.HasAnyMutationCall);

        // 2. Single directory in read-only archive -> exact [打开, 解压所选到…]
        var singleDirCtx = CreateMenuContext(harness, target: dirEntry, selected: [dirEntry]);
        var singleDirMenu = AwContextMenuBuilder.BuildFileMenu(singleDirCtx);
        Assert.Equal(
            [LocalizationText.Get("打开"), LocalizationText.Get("archive.extract_selected")],
            singleDirMenu.Select(m => m.Label).ToArray());
        Assert.True(HasIcon(singleDirMenu[1], AppIcons.Extract));

        // Picker cancelled -> no additional extraction queued
        var pickerCancelledTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.FileList.PickArchiveDestinationOverrideForTests = () =>
        {
            pickerCancelledTcs.TrySetResult(true);
            return Task.FromResult<string?>(null);
        };
        InvokeEntry(singleDirMenu[1]);
        await pickerCancelledTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        Assert.Single(harness.TaskManager.RunRequests);

        // Picker returns destination -> queues CurrentFolder extraction with EntryKeys + RelativeTo
        var extractDirObserved = new TaskCompletionSource<(string ArchivePath, ArchiveExtractionOptions Options)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ArchiveService.OnExtractOptions = (archivePath, options) =>
            extractDirObserved.TrySetResult((archivePath, options));
        harness.FileList.PickArchiveDestinationOverrideForTests = () => Task.FromResult<string?>(FakePickedOutDir);

        InvokeEntry(singleDirMenu[1]);
        var dirExtract = await extractDirObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ReadOnlyTarPath, dirExtract.ArchivePath);
        Assert.Equal(FakePickedOutDir, dirExtract.Options.Directory);
        Assert.Equal(ArchiveExtractionMode.CurrentFolder, dirExtract.Options.Mode);
        Assert.Equal([ArchivePathHelper.Parse(dirEntry.FullPath).internalPath], dirExtract.Options.EntryKeys);
        Assert.Equal("", dirExtract.Options.RelativeTo);
        Assert.Equal(2, harness.TaskManager.RunRequests.Count);
        Assert.Equal(harness.FileList.TaskOriginId, harness.TaskManager.RunRequests[1].OriginId);

        // 3. Multi-selection in read-only archive -> exact [打开, 解压所选到…]
        var multiCtx = CreateMenuContext(harness, target: fileEntry, selected: [fileEntry, fileEntry2]);
        var multiMenu = AwContextMenuBuilder.BuildFileMenu(multiCtx);
        Assert.Equal(
            [LocalizationText.Get("打开"), LocalizationText.Get("archive.extract_selected")],
            multiMenu.Select(m => m.Label).ToArray());

        // 4. Read-only archive blank menu -> exact [刷新], zero local hydrate
        var roBlankCtx = CreateMenuContext(harness, target: null, selected: []);
        await AwContextMenuBuilder.HydrateContextAsync(roBlankCtx);
        Assert.Empty(harness.Services.RequestedServiceTypes);
        Assert.Empty(harness.ContextMenu.IsAppInstalledCalls);
        var roBlankMenu = AwContextMenuBuilder.BuildBlankMenu(roBlankCtx);
        var refreshItem = Assert.Single(roBlankMenu);
        Assert.Equal(LocalizationText.Get("刷新"), refreshItem.Label);
        Assert.True(HasIcon(refreshItem, AppIcons.Refresh));

        // 5. Read-only ZIP (CanModifyArchive == false) also gets exact read-only menus
        var roZipEntry = CreateArchiveEntry(ReadOnlyZipPath, "locked.txt", isDirectory: false);
        harness.ArchiveService.Seed(ReadOnlyZipPath, "", [roZipEntry]);
        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(ReadOnlyZipPath, ""));
        Assert.True(harness.FileList.IsArchiveView);
        Assert.False(harness.FileList.CanModifyArchive);

        var roZipMenu = AwContextMenuBuilder.BuildFileMenu(CreateMenuContext(harness, target: roZipEntry, selected: [roZipEntry]));
        Assert.Equal(
            [LocalizationText.Get("打开"), LocalizationText.Get("archive.extract_item")],
            roZipMenu.Select(m => m.Label).ToArray());
        var roZipBlank = AwContextMenuBuilder.BuildBlankMenu(CreateMenuContext(harness, target: null, selected: []));
        Assert.Equal([LocalizationText.Get("刷新")], roZipBlank.Select(m => m.Label).ToArray());
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    [Fact]
    public async Task WritableZip_FileMenu_ExposesLegacyEditActions_AndRoutesThroughProtectedAdapters()
    {
        using var harness = CreateHarness();
        var fileA = CreateArchiveEntry(WritableZipPath, "a.bin", isDirectory: false);
        var fileB = CreateArchiveEntry(WritableZipPath, "b.bin", isDirectory: false);
        harness.ArchiveService.Seed(WritableZipPath, "", [fileA, fileB]);

        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(WritableZipPath, ""));
        MarkWritableZip(harness.FileList);
        Assert.True(harness.FileList.IsArchiveView);
        Assert.True(harness.FileList.CanModifyArchive);

        // 1. Single file with empty clipboard -> [打开, 解压此文件, 拷贝, 粘贴(disabled), 删除]
        var emptyClipCtx = CreateMenuContext(harness, target: fileA, selected: [fileA]);
        await AwContextMenuBuilder.HydrateContextAsync(emptyClipCtx);
        Assert.Empty(harness.Services.RequestedServiceTypes);

        var singleMenu = AwContextMenuBuilder.BuildFileMenu(emptyClipCtx);
        Assert.Equal(
            [
                LocalizationText.Get("打开"),
                LocalizationText.Get("archive.extract_item"),
                LocalizationText.Get("拷贝"),
                LocalizationText.Get("粘贴"),
                LocalizationText.Get("ui.006")
            ],
            singleMenu.Select(m => m.Label).ToArray());
        Assert.True(singleMenu[2].IsQuickAction);
        Assert.True(singleMenu[3].IsQuickAction);
        Assert.True(singleMenu[4].IsQuickAction);
        Assert.True(singleMenu[3].IsDisabled);
        Assert.DoesNotContain(singleMenu, m => m.Label is "剪切" or "重命名" or "压缩" or "标签" or "打开方式" or "查看文件信息");

        // 2. Multi-selection with clipboard populated -> [打开, 解压所选到…, 拷贝, 粘贴(enabled), 删除]
        var incomingLocalPath = $"{FakeLocalDir}/incoming.txt";
        harness.Clipboard.SetInAppFiles([incomingLocalPath], ClipboardOperation.Copy);

        Task<int>? copyTask = null;
        Task<IReadOnlyList<string>>? pasteTask = null;
        Task<int>? deleteTask = null;
        var multiCtx = CreateMenuContext(
            harness,
            target: fileA,
            selected: [fileA, fileB],
            hasClipboardItems: true,
            onCopy: entries => copyTask = harness.Coordinator.CopySelectedAsync(entries),
            onPaste: () => pasteTask = harness.Coordinator.PasteAsync(harness.FileList.ActiveOperationDirectory),
            onDelete: entries => deleteTask = harness.Coordinator.DeleteSelectedAsync(entries, confirm: false, permanent: false));

        var multiMenu = AwContextMenuBuilder.BuildFileMenu(multiCtx);
        Assert.Equal(
            [
                LocalizationText.Get("打开"),
                LocalizationText.Get("archive.extract_selected"),
                LocalizationText.Get("拷贝"),
                LocalizationText.Get("粘贴"),
                LocalizationText.Get("ui.006")
            ],
            multiMenu.Select(m => m.Label).ToArray());
        Assert.False(multiMenu[3].IsDisabled);

        // Copy routes through protected coordinator -> CopyArchiveSelectionAsync -> CopyFilesAsync
        InvokeEntry(multiMenu[2]);
        Assert.NotNull(copyTask);
        Assert.Equal(2, await copyTask!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, harness.Clipboard.CopyFilesAsyncCallCount);
        Assert.Empty(harness.Clipboard.CopyFilesCalls);
        Assert.Empty(harness.Clipboard.CopyTextCalls);

        // Paste routes through protected coordinator -> PasteAsync -> RunZipMutationAsync
        harness.Clipboard.SetInAppFiles([incomingLocalPath], ClipboardOperation.Copy);
        var addedArchivePath = ArchivePathHelper.Build(WritableZipPath, "incoming.txt");
        harness.TaskManager.InterceptRunResult = (_, resultType) =>
        {
            if (resultType != typeof(IReadOnlyList<string>)) return null;
            harness.ArchiveService.AddEntry(WritableZipPath, "", CreateArchiveEntry(WritableZipPath, "incoming.txt", isDirectory: false));
            return (IReadOnlyList<string>)[addedArchivePath];
        };

        InvokeEntry(multiMenu[3]);
        Assert.NotNull(pasteTask);
        Assert.Equal([addedArchivePath], await pasteTask!.WaitAsync(TimeSpan.FromSeconds(5)));
        var pasteReq = Assert.Single(harness.TaskManager.RunRequests);
        Assert.Equal(BackgroundTaskKind.Generic, pasteReq.Kind);
        Assert.Equal(WritableZipPath, pasteReq.Destination);
        Assert.Equal(harness.FileList.TaskOriginId, pasteReq.OriginId);

        // Simulate reopening the menu after reload: a real ZIP revision is probed again, the fake path needs an injected revision.
        MarkWritableZip(harness.FileList);
        multiMenu = AwContextMenuBuilder.BuildFileMenu(multiCtx);
        // Delete routes through protected coordinator with legacy archive confirmation (cancel then confirm)
        var deletePrompts = new List<string>();
        harness.Coordinator.ConfirmDeleteHookForTests = (_, msg, _, _, _) =>
        {
            deletePrompts.Add(msg);
            return Task.FromResult(false);
        };
        InvokeEntry(multiMenu[4]);
        Assert.NotNull(deleteTask);
        Assert.Equal(0, await deleteTask!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(deletePrompts);
        Assert.Single(harness.TaskManager.RunRequests);

        var remaining = CreateArchiveEntry(WritableZipPath, "incoming.txt", isDirectory: false);
        harness.TaskManager.InterceptRunResult = (_, resultType) =>
        {
            if (resultType != typeof(bool)) return null;
            harness.ArchiveService.Seed(WritableZipPath, "", [remaining]);
            return true;
        };
        harness.Coordinator.ConfirmDeleteHookForTests = (_, msg, _, _, _) =>
        {
            deletePrompts.Add(msg);
            return Task.FromResult(true);
        };
        InvokeEntry(multiMenu[4]);
        Assert.Equal(2, await deleteTask!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, deletePrompts.Count);
        Assert.Equal(2, harness.TaskManager.RunRequests.Count);
        Assert.False(harness.FileService.HasAnyMutationCall);

        // 3. Fallback when ContextMenuContext callbacks are omitted: never leaks virtual path to CopyText or local Delete
        MarkWritableZip(harness.FileList);
        var fallbackCtx = CreateMenuContext(harness, target: remaining, selected: [remaining]);
        var fallbackMenu = AwContextMenuBuilder.BuildFileMenu(fallbackCtx);
        InvokeEntry(fallbackMenu[2]); // Copy fallback -> vm.CopySelectedAsync
        await Task.Delay(30);
        Assert.Equal(2, harness.Clipboard.CopyFilesAsyncCallCount);
        Assert.Empty(harness.Clipboard.CopyTextCalls);
        Assert.Empty(harness.Clipboard.CopyFilesCalls);

        InvokeEntry(fallbackMenu[4]); // Delete fallback -> vm.RequestDeleteEntriesAsync (opens VM confirm, never calls IFileService.DeleteAsync)
        await Task.Delay(30);
        Assert.True(harness.FileList.IsDeleteConfirmDialogVisible);
        harness.FileList.CancelDeleteConfirmDialog();
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    [Fact]
    public async Task WritableZip_BlankMenu_HydratesRealNewItemActions_WithoutGenericLocalHydrate()
    {
        using var harness = CreateHarness();
        harness.ContextMenu.InstalledBundleIds.Add("com.microsoft.Word");
        var zipEntry = CreateArchiveEntry(WritableZipPath, "existing.txt", isDirectory: false);
        harness.ArchiveService.Seed(WritableZipPath, "", [zipEntry]);

        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(WritableZipPath, ""));
        MarkWritableZip(harness.FileList);

        Task<string?>? createFolderTask = null;
        var blankCtx = CreateMenuContext(
            harness,
            target: null,
            selected: [],
            onNewFolder: () => createFolderTask = harness.Coordinator.CreateFolderAsync(harness.FileList.ActiveOperationDirectory));

        await AwContextMenuBuilder.HydrateContextAsync(blankCtx);

        // Hydrated real NewItemActions (probed Office app via VM's IContextMenuService),
        // WITHOUT resolving generic OpenWith / Tags / PinnedGroups / Git / Plugins services.
        Assert.True(blankCtx.ArchiveNewItemActionsHydrated);
        Assert.NotEmpty(harness.ContextMenu.IsAppInstalledCalls);
        Assert.Empty(harness.Services.RequestedServiceTypes);
        Assert.Null(blankCtx.AllTags);
        Assert.Null(blankCtx.GitContext);
        Assert.Null(blankCtx.CustomGroups);
        Assert.False(blankCtx.OpenWithHydrated);

        var blankMenu = AwContextMenuBuilder.BuildBlankMenu(blankCtx);
        var nonSeparators = blankMenu.Where(m => !IsSeparator(m)).ToArray();
        Assert.Equal(
            [LocalizationText.Get("新建"), LocalizationText.Get("粘贴"), LocalizationText.Get("刷新")],
            nonSeparators.Select(m => m.Label).ToArray());
        Assert.Contains(blankMenu, IsSeparator);
        Assert.True(nonSeparators[1].IsQuickAction);
        Assert.True(nonSeparators[1].IsDisabled);
        Assert.DoesNotContain(blankMenu, m => m.Label is "打开方式" or "复制路径" or "Git" or "在终端中打开");

        var newSub = nonSeparators[0].SubMenuItems;
        Assert.NotNull(newSub);
        var newFolderItem = Assert.Single(newSub!, s => !IsSeparator(s)
            && (s.Label == LocalizationText.Get("新建文件夹") || s.Label == LocalizationText.Get("文件夹")));
        Assert.Contains(newSub!, s => !IsSeparator(s)
            && (s.Label.Contains("Word", StringComparison.OrdinalIgnoreCase)
                || s.Label.Contains(".docx", StringComparison.OrdinalIgnoreCase)));

        harness.TaskManager.InterceptRunResult = (_, resultType) =>
        {
            if (resultType != typeof(string)) return null;
            const string name = "新建文件夹";
            harness.ArchiveService.AddEntry(WritableZipPath, "", CreateArchiveEntry(WritableZipPath, name + "/", isDirectory: true));
            return name;
        };
        InvokeEntry(newFolderItem);
        Assert.NotNull(createFolderTask);
        var created = await createFolderTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ArchivePathHelper.Build(WritableZipPath, "新建文件夹/"), created);
        Assert.Single(harness.TaskManager.RunRequests);
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    [Fact]
    public async Task ArchiveMenus_LateClicksAfterNavigationOrPermissionDrop_AreBlocked_AndStaleEntriesReturnEmpty()
    {
        using var harness = CreateHarness();
        var zipEntry = CreateArchiveEntry(WritableZipPath, "doc.txt", isDirectory: false);
        var otherEntry = CreateArchiveEntry(OtherZipPath, "other.txt", isDirectory: false);
        harness.ArchiveService.Seed(WritableZipPath, "", [zipEntry]);
        harness.ArchiveService.Seed(OtherZipPath, "", [otherEntry]);
        harness.Clipboard.SetInAppFiles([$"{FakeLocalDir}/incoming.txt"], ClipboardOperation.Copy);

        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(WritableZipPath, ""));
        MarkWritableZip(harness.FileList);

        var openCalls = 0;
        var copyCalls = 0;
        var pasteCalls = 0;
        var deleteCalls = 0;
        var newFolderCalls = 0;
        var refreshCalls = 0;

        var fileCtx = CreateMenuContext(
            harness,
            target: zipEntry,
            selected: [zipEntry],
            hasClipboardItems: true,
            onOpenFile: _ => openCalls++,
            onCopy: _ => copyCalls++,
            onPaste: () => pasteCalls++,
            onDelete: _ => deleteCalls++);
        var blankCtx = CreateMenuContext(
            harness,
            target: null,
            selected: [],
            hasClipboardItems: true,
            onNewFolder: () => newFolderCalls++,
            onPaste: () => pasteCalls++,
            onRefresh: () => refreshCalls++);

        var fileMenu = AwContextMenuBuilder.BuildFileMenu(fileCtx);
        var blankMenu = AwContextMenuBuilder.BuildBlankMenu(blankCtx);

        // Navigate away to a local directory AFTER building menus -> every late click must be blocked.
        await harness.FileList.NavigateToAsync(FakeLocalDir);
        Assert.False(harness.FileList.IsArchiveView);

        foreach (var item in fileMenu)
            InvokeEntry(item);
        foreach (var item in blankMenu.Where(m => !IsSeparator(m)))
        {
            InvokeEntry(item);
            if (item.SubMenuItems != null)
            {
                foreach (var sub in item.SubMenuItems.Where(s => !IsSeparator(s)))
                    InvokeEntry(sub);
            }
        }

        Assert.Equal(0, openCalls);
        Assert.Equal(0, copyCalls);
        Assert.Equal(0, pasteCalls);
        Assert.Equal(0, deleteCalls);
        Assert.Equal(0, newFolderCalls);
        Assert.Equal(0, refreshCalls);
        Assert.Empty(harness.TaskManager.RunRequests);
        Assert.Empty(harness.Clipboard.CopyFilesCalls);
        Assert.Equal(0, harness.Clipboard.CopyFilesAsyncCallCount);
        Assert.False(harness.FileService.HasAnyMutationCall);

        // A legitimate active archive menu may consult the shared shortcut registry;
        // no local app/tag/Git/operation service may be resolved by it or by stale hydration.
        Assert.All(harness.Services.RequestedServiceTypes, t => Assert.Equal(typeof(IShortcutService), t));
        harness.Services.RequestedServiceTypes.Clear();
        // Building a menu with a stale archive entry while on a local directory returns empty and never hydrates.
        var staleCtx = CreateMenuContext(harness, target: zipEntry, selected: [zipEntry]);
        await AwContextMenuBuilder.HydrateContextAsync(staleCtx);
        Assert.Empty(harness.Services.RequestedServiceTypes);
        Assert.Empty(AwContextMenuBuilder.BuildFileMenu(staleCtx));

        // Building a menu with an entry from another archive while inside WritableZipPath returns empty.
        await harness.FileList.NavigateToAsync(ArchivePathHelper.Build(WritableZipPath, ""));
        MarkWritableZip(harness.FileList);
        Assert.Empty(AwContextMenuBuilder.BuildFileMenu(CreateMenuContext(harness, target: otherEntry, selected: [otherEntry])));

        // Dropping writable permission after menu build blocks Copy/Paste/Delete late clicks.
        var writableMenu = AwContextMenuBuilder.BuildFileMenu(fileCtx);
        ClearWritableZip(harness.FileList);
        Assert.False(harness.FileList.CanModifyArchive);
        InvokeEntry(writableMenu[2]); // Copy
        InvokeEntry(writableMenu[3]); // Paste
        InvokeEntry(writableMenu[4]); // Delete
        Assert.Equal(0, copyCalls);
        Assert.Equal(0, pasteCalls);
        Assert.Equal(0, deleteCalls);
        Assert.Empty(harness.TaskManager.RunRequests);
    }

    [Fact]
    public async Task TrashBlankMenu_ShowsOnlyEmptyTrash_ConfirmsAndCancels_AndGuardsStaleNavigation()
    {
        using var harness = CreateHarness();
        await harness.FileList.NavigateToAsync(FakeTrashDir);
        Assert.True(harness.FileList.IsTrashActive);

        var trashCtx = CreateMenuContext(harness, target: null, selected: []);
        await AwContextMenuBuilder.HydrateContextAsync(trashCtx);
        Assert.Empty(harness.Services.RequestedServiceTypes);
        Assert.Empty(harness.ContextMenu.IsAppInstalledCalls);

        var trashMenu = AwContextMenuBuilder.BuildBlankMenu(trashCtx);
        var emptyItem = Assert.Single(trashMenu);
        Assert.Equal(LocalizationText.Get("清倒废纸篓"), emptyItem.Label);
        Assert.True(HasIcon(emptyItem, AppIcons.Delete));

        // 1. User cancels confirmation -> EmptyTrashAsync is never called.
        var cancelPrompted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        AwContextMenuBuilder.ConfirmEmptyTrashHookForTests = (_, message, _, _) =>
        {
            cancelPrompted.TrySetResult(message);
            return Task.FromResult(false);
        };
        InvokeEntry(emptyItem);
        var cancelMessage = await cancelPrompted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(string.IsNullOrWhiteSpace(cancelMessage));
        await Task.Delay(30);
        Assert.Equal(0, harness.FileService.EmptyTrashCallCount);

        // 2. User navigates away WHILE confirm dialog is open -> even confirming does not empty trash.
        var confirmGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogOpened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        AwContextMenuBuilder.ConfirmEmptyTrashHookForTests = (_, _, _, _) =>
        {
            dialogOpened.TrySetResult(true);
            return confirmGate.Task;
        };
        InvokeEntry(emptyItem);
        await dialogOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.FileList.NavigateToAsync(FakeLocalDir);
        Assert.False(harness.FileList.IsTrashActive);
        confirmGate.TrySetResult(true);
        await Task.Delay(30);
        Assert.Equal(0, harness.FileService.EmptyTrashCallCount);

        // 3. Late click after already leaving Trash -> never prompts or empties trash.
        var latePromptCount = 0;
        AwContextMenuBuilder.ConfirmEmptyTrashHookForTests = (_, _, _, _) =>
        {
            latePromptCount++;
            return Task.FromResult(true);
        };
        InvokeEntry(emptyItem);
        await Task.Delay(30);
        Assert.Equal(0, latePromptCount);
        Assert.Equal(0, harness.FileService.EmptyTrashCallCount);

        // 4. Back in Trash and user confirms -> EmptyTrashFromMenuAsync(false) empties trash once.
        await harness.FileList.NavigateToAsync(FakeTrashDir);
        Assert.True(harness.FileList.IsTrashActive);
        var freshTrashMenu = AwContextMenuBuilder.BuildBlankMenu(CreateMenuContext(harness, target: null, selected: []));
        var emptiedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.FileService.OnEmptyTrash = () => emptiedTcs.TrySetResult(true);
        AwContextMenuBuilder.ConfirmEmptyTrashHookForTests = (_, _, _, _) => Task.FromResult(true);

        InvokeEntry(Assert.Single(freshTrashMenu));
        await emptiedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, harness.FileService.EmptyTrashCallCount);
    }

    [Fact]
    public async Task OrdinaryArchiveFile_ExtractSubmenu_HasFourModes_RoutesThroughSharedQueue_AndGuardsNavigationAndCancel()
    {
        using var harness = CreateHarness();
        await harness.FileList.NavigateToAsync(FakeLocalDir);
        Assert.False(harness.FileList.IsArchiveView);

        var zipEntry = new FileSystemEntry
        {
            Name = "release.zip",
            FullPath = LocalArchiveZipPath,
            IsDirectory = false,
            Extension = ".zip"
        };

        var ctx = CreateMenuContext(harness, target: zipEntry, selected: [zipEntry]);
        var menu = AwContextMenuBuilder.BuildFileMenu(ctx);
        var extractMenu = Assert.Single(menu, m => m.Label == LocalizationText.Get("解压"));
        Assert.NotNull(extractMenu.SubMenuItems);
        var sub = extractMenu.SubMenuItems!;

        Assert.Equal(
            [
                LocalizationText.Get("解压到当前文件夹"),
                LocalizationText.Get("解压到 {0}", "release"),
                LocalizationText.Get("archive.smart_extract"),
                LocalizationText.Get("archive.extract_elsewhere")
            ],
            sub.Select(s => s.Label).ToArray());

        // Modes 1..3 route through FileListViewModel.Archive.cs QueueArchiveExtraction (with TaskOriginId, never raw bypassed RunExtract)
        var expectedModes = new[]
        {
            ArchiveExtractionMode.CurrentFolder,
            ArchiveExtractionMode.NamedFolder,
            ArchiveExtractionMode.Smart
        };

        for (var i = 0; i < expectedModes.Length; i++)
        {
            var observed = new TaskCompletionSource<(string ArchivePath, ArchiveExtractionOptions Options)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            harness.ArchiveService.OnExtractOptions = (archivePath, options) =>
                observed.TrySetResult((archivePath, options));

            InvokeEntry(sub[i]);
            var result = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(LocalArchiveZipPath, result.ArchivePath);
            Assert.Equal(FakeLocalDir, result.Options.Directory);
            Assert.Equal(expectedModes[i], result.Options.Mode);
            Assert.Null(result.Options.EntryKeys);

            var req = harness.TaskManager.RunRequests[i];
            Assert.Equal(BackgroundTaskKind.Extract, req.Kind);
            Assert.Equal(harness.FileList.TaskOriginId, req.OriginId);
            Assert.Equal([LocalArchiveZipPath], req.Sources);
            Assert.Equal(FakeLocalDir, req.Destination);
        }

        // Mode 4 (select folder): picked destination -> Smart mode to picked folder via QueueArchiveExtraction
        var pickedObserved = new TaskCompletionSource<(string ArchivePath, ArchiveExtractionOptions Options)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ArchiveService.OnExtractOptions = (archivePath, options) =>
            pickedObserved.TrySetResult((archivePath, options));
        harness.FileList.PickArchiveDestinationOverrideForTests = () => Task.FromResult<string?>(FakePickedOutDir);

        InvokeEntry(sub[3]);
        var pickedResult = await pickedObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LocalArchiveZipPath, pickedResult.ArchivePath);
        Assert.Equal(FakePickedOutDir, pickedResult.Options.Directory);
        Assert.Equal(ArchiveExtractionMode.Smart, pickedResult.Options.Mode);
        Assert.Equal(4, harness.TaskManager.RunRequests.Count);
        Assert.Equal(harness.FileList.TaskOriginId, harness.TaskManager.RunRequests[3].OriginId);

        // Mode 4: picker cancelled (null) -> zero new extraction queued
        var cancelCalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.FileList.PickArchiveDestinationOverrideForTests = () =>
        {
            cancelCalled.TrySetResult(true);
            return Task.FromResult<string?>(null);
        };
        InvokeEntry(sub[3]);
        await cancelCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        Assert.Equal(4, harness.TaskManager.RunRequests.Count);

        // Mode 4: picker throws OperationCanceledException -> cleanly cancelled, zero new extraction
        var throwCalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.FileList.PickArchiveDestinationOverrideForTests = () =>
        {
            throwCalled.TrySetResult(true);
            return Task.FromException<string?>(new OperationCanceledException());
        };
        InvokeEntry(sub[3]);
        await throwCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        Assert.Equal(4, harness.TaskManager.RunRequests.Count);

        // Mode 4: navigating away while picker is open cancels extraction (start-navigation guard)
        var pickerStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pickerResultGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.FileList.PickArchiveDestinationOverrideForTests = () =>
        {
            pickerStarted.TrySetResult(true);
            return pickerResultGate.Task;
        };
        InvokeEntry(sub[3]);
        await pickerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await harness.FileList.NavigateToAsync(FakeOtherLocalDir);
        pickerResultGate.TrySetResult(FakePickedOutDir);
        await Task.Delay(30);
        Assert.Equal(4, harness.TaskManager.RunRequests.Count);

        // Late click on any of the 4 extract modes after navigating away -> blocked!
        harness.FileList.PickArchiveDestinationOverrideForTests = () => Task.FromResult<string?>(FakePickedOutDir);
        for (var i = 0; i < sub.Count; i++)
            InvokeEntry(sub[i]);
        await Task.Delay(30);
        Assert.Equal(4, harness.TaskManager.RunRequests.Count);
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    [Fact]
    public async Task VirtualEntriesAndVirtualBlankPages_NeverLeakToLocalServices_AndExposeOnlySafeMenus()
    {
        using var harness = CreateHarness();
        await harness.FileList.NavigateToAsync(FakeLocalDir);

        // 1. Virtual AI face cluster entry -> [打开, 重命名], zero local hydrate
        var faceEntry = new FileSystemEntry
        {
            Name = "Person 1",
            FullPath = $"{VirtualPath.AiFacePrefix}7",
            IsDirectory = true,
            IsVirtual = true,
            VirtualFolderType = "face",
            VirtualFolderKey = "7"
        };
        var faceCtx = CreateMenuContext(harness, target: faceEntry, selected: [faceEntry]);
        await AwContextMenuBuilder.HydrateContextAsync(faceCtx);
        Assert.Empty(harness.Services.RequestedServiceTypes);
        var faceMenu = AwContextMenuBuilder.BuildFileMenu(faceCtx);
        Assert.Equal(
            [LocalizationText.Get("打开"), LocalizationText.Get("重命名")],
            faceMenu.Select(m => m.Label).ToArray());

        // 2. Non-face virtual entry -> [打开] only, zero local hydrate
        var categoryEntry = new FileSystemEntry
        {
            Name = "Nature",
            FullPath = $"{VirtualPath.AiPrefix}scene:nature",
            IsDirectory = true,
            IsVirtual = true,
            VirtualFolderType = "category"
        };
        var catCtx = CreateMenuContext(harness, target: categoryEntry, selected: [categoryEntry]);
        await AwContextMenuBuilder.HydrateContextAsync(catCtx);
        Assert.Empty(harness.Services.RequestedServiceTypes);
        var catMenu = AwContextMenuBuilder.BuildFileMenu(catCtx);
        Assert.Equal([LocalizationText.Get("打开")], catMenu.Select(m => m.Label).ToArray());

        // 3. Home blank page -> empty menu, zero local hydrate
        harness.FileList.GoHome();
        var homeBlankCtx = CreateMenuContext(harness, target: null, selected: []);
        await AwContextMenuBuilder.HydrateContextAsync(homeBlankCtx);
        Assert.Empty(harness.Services.RequestedServiceTypes);
        Assert.Empty(AwContextMenuBuilder.BuildBlankMenu(homeBlankCtx));
        Assert.False(harness.FileService.HasAnyMutationCall);
    }

    // ── Helpers & Pure-Fake Test Doubles (Zero Real Filesystem Mutations) ──

    private static ContextMenuContext CreateMenuContext(
        ArchiveMenuTestHarness harness,
        FileSystemEntry? target,
        IReadOnlyList<FileSystemEntry> selected,
        bool hasClipboardItems = false,
        Action<FileSystemEntry>? onOpenFile = null,
        Action<IReadOnlyList<FileSystemEntry>>? onCopy = null,
        Action? onPaste = null,
        Action<IReadOnlyList<FileSystemEntry>>? onDelete = null,
        Action? onNewFolder = null,
        Action<string>? onNewFile = null,
        Action? onRefresh = null) => new()
    {
        FileList = harness.FileList,
        Services = harness.Services,
        TargetEntry = target,
        SelectedEntries = selected,
        HasClipboardItems = hasClipboardItems,
        OnOpenFile = onOpenFile,
        OnCopy = onCopy,
        OnPaste = onPaste,
        OnDelete = onDelete,
        OnNewFolder = onNewFolder,
        OnNewFile = onNewFile,
        OnRefresh = onRefresh
    };

    private static void InvokeEntry(ContextMenuEntry entry)
    {
        var actionProp = typeof(ContextMenuEntry)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .FirstOrDefault(p => p.PropertyType == typeof(Action));
        Assert.NotNull(actionProp);
        var callback = actionProp!.GetValue(entry) as Action;
        Assert.NotNull(callback);
        callback!();
    }

    private static bool IsSeparator(ContextMenuEntry entry)
    {
        var prop = typeof(ContextMenuEntry).GetProperty("IsSeparator", BindingFlags.Instance | BindingFlags.Public);
        return prop?.PropertyType == typeof(bool) && (bool)prop.GetValue(entry)!;
    }

    private static bool HasIcon(ContextMenuEntry entry, string expectedSvg)
        => typeof(ContextMenuEntry)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Any(p => p.PropertyType == typeof(string)
                      && string.Equals(p.GetValue(entry) as string, expectedSvg, StringComparison.Ordinal));

    private static void MarkWritableZip(FileListViewModel fileList)
    {
        var method = typeof(FileListViewModel).GetMethod(
            "SetWritableZipRevision",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var fakeRevision = new ZipRevision(new FileIdentitySnapshot("fake-zip-id", ""), 256, DateTime.UnixEpoch);
        method!.Invoke(fileList, [fakeRevision]);
    }

    private static void ClearWritableZip(FileListViewModel fileList)
    {
        var method = typeof(FileListViewModel).GetMethod(
            "SetWritableZipRevision",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(fileList, [null]);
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

    private static ArchiveMenuTestHarness CreateHarness()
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

        var services = new SpyServiceProvider(new Dictionary<Type, object>
        {
            [typeof(IFileService)] = fileService,
            [typeof(IArchiveService)] = archiveService,
            [typeof(IClipboardService)] = clipboard,
            [typeof(IContextMenuService)] = contextMenu,
            [typeof(IBackgroundTaskManager)] = taskManager,
            [typeof(ISettingsService)] = settings
        });

        var coordinator = new FileOperationsCoordinator(services, () => fileList);

        return new ArchiveMenuTestHarness(
            fileList,
            coordinator,
            services,
            fileService,
            archiveService,
            clipboard,
            contextMenu,
            taskManager);
    }

    private sealed class ArchiveMenuTestHarness(
        FileListViewModel fileList,
        FileOperationsCoordinator coordinator,
        SpyServiceProvider services,
        FakeFileService fileService,
        FakeArchiveService archiveService,
        FakeClipboardService clipboard,
        FakeContextMenuService contextMenu,
        FakeBackgroundTaskManager taskManager) : IDisposable
    {
        public FileListViewModel FileList { get; } = fileList;
        public FileOperationsCoordinator Coordinator { get; } = coordinator;
        public SpyServiceProvider Services { get; } = services;
        public FakeFileService FileService { get; } = fileService;
        public FakeArchiveService ArchiveService { get; } = archiveService;
        public FakeClipboardService Clipboard { get; } = clipboard;
        public FakeContextMenuService ContextMenu { get; } = contextMenu;
        public FakeBackgroundTaskManager TaskManager { get; } = taskManager;

        public void Dispose() => FileList.Dispose();
    }

    private sealed class SpyServiceProvider(IReadOnlyDictionary<Type, object> services) : IServiceProvider
    {
        private readonly object _gate = new();
        public List<Type> RequestedServiceTypes { get; } = [];

        public object? GetService(Type serviceType)
        {
            lock (_gate)
                RequestedServiceTypes.Add(serviceType);
            return services.TryGetValue(serviceType, out var service) ? service : null;
        }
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
        public List<(string ArchivePath, ArchiveExtractionOptions Options)> ExtractOptionsCalls { get; } = [];
        public Action<string, ArchiveExtractionOptions>? OnExtractOptions { get; set; }

        public void Seed(string archivePath, string internalPath, IEnumerable<FileSystemEntry> entries)
            => _entries[(archivePath, internalPath.Trim('/'))] = [.. entries];

        public void AddEntry(string archivePath, string internalPath, FileSystemEntry entry)
        {
            var key = (archivePath, internalPath.Trim('/'));
            if (!_entries.TryGetValue(key, out var list)) _entries[key] = list = [];
            list.Add(entry);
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
            => throw new InvalidOperationException("Direct legacy ExtractAsync(path, dest) should not be called.");

        public Task<string?> ExtractAsync(
            string archivePath,
            ArchiveExtractionOptions options,
            IProgress<ArchiveProgress>? progress = null,
            CancellationToken ct = default,
            string? password = null)
        {
            ExtractOptionsCalls.Add((archivePath, options));
            OnExtractOptions?.Invoke(archivePath, options);
            return Task.FromResult<string?>(null);
        }

        public Task<string> ExtractEntryToTempAsync(string archivePath, string entryKey, string? password = null)
            => throw new InvalidOperationException("Real temp extraction should not run in fake unit test.");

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
        public List<string> CopyTextCalls { get; } = [];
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
            CopyFilesAsyncCallCount++;
            _entry = new ClipboardEntry
            {
                SourcePaths = ["/virtual-archive-ctx-tests/staged/copied-entry"],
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

        public Task CopyTextAsync(string text)
        {
            CopyTextCalls.Add(text);
            return Task.CompletedTask;
        }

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
        public List<string> GetApplicationsForFileCalls { get; } = [];
        public List<IReadOnlyList<string>> GetDefaultApplicationIconsCalls { get; } = [];
        public HashSet<string> InstalledBundleIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsAppInstalled(string bundleIdentifier)
        {
            lock (_gate)
                IsAppInstalledCalls.Add(bundleIdentifier);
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
        {
            lock (_gate)
                GetApplicationsForFileCalls.Add(filePath);
            return Task.FromResult<IReadOnlyList<RegisteredApp>>([]);
        }

        public Task<ContextMenuIconGroup> GetDefaultApplicationIconsAsync(IReadOnlyList<string> filePaths)
        {
            lock (_gate)
                GetDefaultApplicationIconsCalls.Add(filePaths);
            return Task.FromResult(new ContextMenuIconGroup([], false));
        }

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
        public int EmptyTrashCallCount { get; private set; }
        public Action? OnEmptyTrash { get; set; }

        public bool HasAnyMutationCall
            => CreateFolderCalls.Count > 0
               || CreateFileCalls.Count > 0
               || DeleteCalls.Count > 0
               || PermanentDeleteCalls.Count > 0
               || CopyCalls.Count > 0
               || MoveCalls.Count > 0
               || RenameCalls.Count > 0
               || EmptyTrashCallCount > 0;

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

        public Task EmptyTrashAsync()
        {
            EmptyTrashCallCount++;
            OnEmptyTrash?.Invoke();
            return Task.CompletedTask;
        }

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
