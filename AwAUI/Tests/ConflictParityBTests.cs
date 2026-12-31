using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class ConflictParityBTests : IDisposable
{
    public ConflictParityBTests()
    {
        AwModalHost.CloseAll();
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var v)) return defaultValue;
            if (typeof(T) == typeof(string)) return (T)(object)v;
            if (typeof(T) == typeof(bool) && bool.TryParse(v, out var b)) return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(v, out var i)) return (T)(object)i;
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

    private static LocalizationService UseLanguage(string languageId)
    {
        var settings = new FakeSettingsService();
        settings.Set(LocalizationService.SettingKey, languageId);
        return new LocalizationService(settings, () => languageId);
    }

    private static FileSystemEntry MakeFile(
        string fullPath,
        long size = 2048,
        DateTime? modified = null,
        bool isDirectory = false)
    {
        var name = Path.GetFileName(fullPath);
        return new FileSystemEntry
        {
            FullPath = fullPath,
            Name = name,
            IsDirectory = isDirectory,
            Size = isDirectory ? 0 : size,
            LastModified = modified ?? new DateTime(2026, 5, 10, 14, 30, 0, DateTimeKind.Local),
            Extension = isDirectory ? string.Empty : Path.GetExtension(name),
            IconKey = isDirectory ? "folder" : "file-generic"
        };
    }

    private static FileConflict MakeFileConflict(
        string name = "report.pdf",
        bool sourceDir = false,
        bool destDir = false,
        bool isRemote = false,
        bool canReplace = true,
        bool isMove = false)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var srcPath = isRemote
            ? $"sftp://files.example.com/incoming/{name}"
            : Path.Combine(home, "Downloads", name);
        var dstPath = isRemote
            ? $"sftp://files.example.com/archive/{name}"
            : Path.Combine(home, "Documents", name);

        return new FileConflict(
            MakeFile(srcPath, size: 4096, modified: new DateTime(2026, 5, 12, 9, 15, 0, DateTimeKind.Local), isDirectory: sourceDir),
            MakeFile(dstPath, size: 1024, modified: new DateTime(2026, 5, 1, 8, 0, 0, DateTimeKind.Local), isDirectory: destDir),
            IsMove: isMove,
            IsRemote: isRemote)
        {
            CanReplace = canReplace
        };
    }

    private static async Task<AwModalEntry> WaitForModalAsync(long? excludeId = null, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            var snap = AwModalHost.Snapshot();
            for (var i = snap.Count - 1; i >= 0; i--)
            {
                if (excludeId == null || snap[i].Id != excludeId.Value)
                    return snap[i];
            }
            await Task.Delay(5);
        }
        throw new TimeoutException("Timed out waiting for conflict modal.");
    }

    private static void Walk(Node? node, Action<Node> visitor)
    {
        if (node == null) return;
        visitor(node);
        if (node is AwBackdropGlassSurface glass)
        {
            Walk(glass.Child, visitor);
            return;
        }
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                Walk(child, visitor);
        }
    }

    private static List<string> CollectText(Node? root)
    {
        var output = new List<string>();
        Walk(root, node =>
        {
            if (node is TextNode tn && !string.IsNullOrEmpty(tn.Text))
                output.Add(tn.Text);
            else if (node is Text t && !string.IsNullOrEmpty(t.Content))
                output.Add(t.Content);
        });
        return output;
    }

    private static ElementNode? FindByAttribute(Node? root, string key, string value)
    {
        ElementNode? found = null;
        Walk(root, node =>
        {
            if (found != null) return;
            if (node is ElementNode el && el.Attributes[key]?.ToString() == value)
                found = el;
        });
        return found;
    }

    private static void Click(ElementNode node)
    {
        var div = Assert.IsType<Div>(node);
        Assert.NotNull(div.OnClick);
        div.OnClick!.Invoke(null!);
    }

    [Fact]
    public async Task ResolveConflictAsync_Opens616ModalWithIconAndDualColumnMetadata()
    {
        using var _ = UseLanguage("zh-CN");
        var resolver = new AwFileConflictResolver();
        var conflict = MakeFileConflict("QuarterlyReport.pdf");

        var pending = resolver.ResolveAsync(conflict, CancellationToken.None);
        var entry = await WaitForModalAsync();

        Assert.Equal(616, entry.Width);
        Assert.Equal(780, entry.MaxHeight);
        Assert.False(entry.ScrollBody);
        Assert.Equal(LocalizationText.Get("conflict.title"), entry.Title);

        var content = Assert.IsType<ConflictContent>(entry.ContentFactory(() => AwModalHost.Close(entry.Id)));
        var tree = content.BuildForTest();

        // 52x52 file icon
        var iconNode = FindByAttribute(tree, "data-role", "conflict-file-icon");
        var iconImg = Assert.IsType<Image>(iconNode);
        Assert.Equal(52.0, Convert.ToDouble((object?)iconImg.Width));
        Assert.Equal(52.0, Convert.ToDouble((object?)iconImg.Height));
        Assert.NotNull(iconImg.Source);

        // Dual-column comparison at default 616px width
        var comparison = FindByAttribute(tree, "data-role", "conflict-comparison");
        Assert.NotNull(comparison);
        Assert.Equal("columns", comparison!.Attributes["data-layout"]);

        // Metadata values & full-path tooltips
        var srcSize = FindByAttribute(tree, "data-role", "conflict-source-size");
        var dstSize = FindByAttribute(tree, "data-role", "conflict-destination-size");
        var srcMod = FindByAttribute(tree, "data-role", "conflict-source-modified");
        var dstMod = FindByAttribute(tree, "data-role", "conflict-destination-modified");
        var srcLoc = FindByAttribute(tree, "data-role", "conflict-source-location");
        var dstLoc = FindByAttribute(tree, "data-role", "conflict-destination-location");
        Assert.NotNull(srcSize);
        Assert.NotNull(dstSize);
        Assert.NotNull(srcMod);
        Assert.NotNull(dstMod);
        Assert.NotNull(srcLoc);
        Assert.NotNull(dstLoc);

        Assert.Equal(conflict.Source.FormattedSize, string.Join("", CollectText(srcSize)));
        Assert.Equal(conflict.Destination.FormattedSize, string.Join("", CollectText(dstSize)));
        Assert.Equal(conflict.Source.ModifiedText, string.Join("", CollectText(srcMod)));
        Assert.Equal(conflict.Destination.ModifiedText, string.Join("", CollectText(dstMod)));
        if (!string.IsNullOrEmpty(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
            Assert.StartsWith("~", string.Join("", CollectText(srcLoc)), StringComparison.Ordinal);
        Assert.Equal(Path.GetDirectoryName(conflict.Source.FullPath), srcLoc!.Attributes["title"]);
        Assert.Equal(Path.GetDirectoryName(conflict.Destination.FullPath), dstLoc!.Attributes["title"]);

        // No type-mismatch or remote warnings for same-type local conflict
        Assert.Null(FindByAttribute(tree, "data-role", "conflict-different-types-warning"));
        Assert.Null(FindByAttribute(tree, "data-role", "conflict-remote-warning"));

        // KeepBoth is marked default and resolves the task
        var keepBtn = FindByAttribute(tree, "data-action", "keep-both");
        Assert.NotNull(keepBtn);
        Assert.Equal("true", keepBtn!.Attributes["data-default"]);
        Click(keepBtn);

        var decision = await pending;
        Assert.Equal(new FileConflictDecision(FileConflictAction.KeepBoth, ApplyToRemaining: false), decision);
        Assert.False(AwModalHost.HasOpenModal);
    }

    [Fact]
    public void FormatLocation_AbbreviatesHomeAndPreservesRemoteScheme()
    {
        var home = Path.Combine(Path.DirectorySeparatorChar.ToString(), "Users", "tester");
        var (homeDisplay, homeFull) = ConflictContent.FormatLocation(Path.Combine(home, "notes.txt"), home);
        Assert.Equal("~", homeDisplay);
        Assert.Equal(home, homeFull);

        var subDir = Path.Combine(home, "Projects", "App");
        var (subDisplay, subFull) = ConflictContent.FormatLocation(Path.Combine(subDir, "README.md"), home);
        Assert.Equal("~" + Path.DirectorySeparatorChar + Path.Combine("Projects", "App"), subDisplay);
        Assert.Equal(subDir, subFull);

        var (remoteDisplay, remoteFull) = ConflictContent.FormatLocation("sftp://nas.local/share/docs/spec.pdf", home);
        Assert.Equal("sftp://nas.local/share/docs", remoteDisplay);
        Assert.Equal("sftp://nas.local/share/docs", remoteFull);
    }

    [Fact]
    public async Task DifferentTypesAndRemote_ShowsWarningsAndDisablesReplaceOlder()
    {
        using var _ = UseLanguage("zh-CN");
        var conflict = MakeFileConflict("Assets", sourceDir: false, destDir: true, isRemote: true, canReplace: true);

        var pending = AwCoreDialogs.ResolveConflictAsync(conflict, CancellationToken.None);
        var entry = await WaitForModalAsync();
        var content = Assert.IsType<ConflictContent>(entry.ContentFactory(() => AwModalHost.Close(entry.Id)));
        var tree = content.BuildForTest();

        var diffWarn = FindByAttribute(tree, "data-role", "conflict-different-types-warning");
        var remoteWarn = FindByAttribute(tree, "data-role", "conflict-remote-warning");
        Assert.NotNull(diffWarn);
        Assert.NotNull(remoteWarn);
        Assert.Equal(LocalizationText.Get("conflict.different-types"), string.Join("", CollectText(diffWarn)));
        Assert.Equal(LocalizationText.Get("远程修改不可撤销。"), string.Join("", CollectText(remoteWarn)));

        // Open replace split-button menu and verify ReplaceOlder is disabled
        var toggle = FindByAttribute(tree, "data-action", "replace-menu-toggle");
        Assert.NotNull(toggle);
        Click(toggle!);
        Assert.True(content.IsReplaceMenuOpen);

        var openTree = content.BuildForTest();
        var replaceOlder = FindByAttribute(openTree, "data-action", "replace-older");
        Assert.NotNull(replaceOlder);
        Assert.Equal("true", replaceOlder!.Attributes["aria-disabled"]);

        // Clicking disabled ReplaceOlder must not resolve the conflict
        Click(replaceOlder);
        Assert.False(pending.IsCompleted);

        // Clicking primary Replace resolves with Replace
        var replaceBtn = FindByAttribute(openTree, "data-action", "replace");
        Assert.NotNull(replaceBtn);
        Assert.Equal(LocalizationText.Get("conflict.Replace"), string.Join("", CollectText(replaceBtn)));
        Click(replaceBtn!);

        var decision = await pending;
        Assert.Equal(new FileConflictDecision(FileConflictAction.Replace, ApplyToRemaining: false), decision);
    }

    [Fact]
    public async Task DirectoryMerge_UsesMergeLabel_AndReplaceOlderSucceedsWithApplyAll()
    {
        using var _ = UseLanguage("zh-CN");
        var conflict = MakeFileConflict("Photos", sourceDir: true, destDir: true, isRemote: false, canReplace: true);

        var pending = AwCoreDialogs.ResolveConflictAsync(conflict, CancellationToken.None);
        var entry = await WaitForModalAsync();
        var content = Assert.IsType<ConflictContent>(entry.ContentFactory(() => AwModalHost.Close(entry.Id)));
        var tree = content.BuildForTest();

        // Directory + directory uses conflict.merge
        var replaceBtn = FindByAttribute(tree, "data-action", "replace");
        Assert.NotNull(replaceBtn);
        Assert.Equal(LocalizationText.Get("conflict.merge"), string.Join("", CollectText(replaceBtn)));

        // Check apply-to-remaining
        var applyAll = FindByAttribute(tree, "data-role", "conflict-apply-all");
        Assert.NotNull(applyAll);
        Assert.Equal("false", applyAll!.Attributes["aria-checked"]);
        Click(applyAll);

        // Open replace dropdown and pick ReplaceOlder
        var toggle = FindByAttribute(content.BuildForTest(), "data-action", "replace-menu-toggle");
        Assert.NotNull(toggle);
        Click(toggle!);

        var openTree = content.BuildForTest();
        var checkedApplyAll = FindByAttribute(openTree, "data-role", "conflict-apply-all");
        Assert.Equal("true", checkedApplyAll!.Attributes["aria-checked"]);

        var replaceOlder = FindByAttribute(openTree, "data-action", "replace-older");
        Assert.NotNull(replaceOlder);
        Assert.Equal("false", replaceOlder!.Attributes["aria-disabled"]);
        Click(replaceOlder);

        var decision = await pending;
        Assert.Equal(new FileConflictDecision(FileConflictAction.ReplaceOlder, ApplyToRemaining: true), decision);
        Assert.False(AwModalHost.HasOpenModal);
    }

    [Fact]
    public async Task CanReplaceFalse_OmitsReplaceSplitButton()
    {
        using var _ = UseLanguage("zh-CN");
        var conflict = MakeFileConflict("locked.bin", canReplace: false);

        var pending = AwCoreDialogs.ResolveConflictAsync(conflict, CancellationToken.None);
        var entry = await WaitForModalAsync();
        var content = Assert.IsType<ConflictContent>(entry.ContentFactory(() => AwModalHost.Close(entry.Id)));
        var tree = content.BuildForTest();

        Assert.Null(FindByAttribute(tree, "data-action", "replace-split"));
        Assert.Null(FindByAttribute(tree, "data-action", "replace"));
        Assert.NotNull(FindByAttribute(tree, "data-action", "cancel"));
        Assert.NotNull(FindByAttribute(tree, "data-action", "skip"));
        Assert.NotNull(FindByAttribute(tree, "data-action", "keep-both"));

        Click(FindByAttribute(tree, "data-action", "skip")!);
        var decision = await pending;
        Assert.Equal(new FileConflictDecision(FileConflictAction.Skip, ApplyToRemaining: false), decision);
    }

    [Fact]
    public async Task CancelAndSkipAreSeparated_CancelDismissAndCloseAllThrowOperationCanceledException()
    {
        using var _ = UseLanguage("zh-CN");
        var conflict = MakeFileConflict("doc.txt");

        // 1. Skip returns FileConflictAction.Skip (not cancelled)
        var skipTask = AwCoreDialogs.ResolveConflictAsync(conflict, CancellationToken.None);
        var skipEntry = await WaitForModalAsync();
        var skipContent = Assert.IsType<ConflictContent>(skipEntry.ContentFactory(() => AwModalHost.Close(skipEntry.Id)));
        Click(FindByAttribute(skipContent.BuildForTest(), "data-action", "skip")!);
        var skipDecision = await skipTask;
        Assert.Equal(FileConflictAction.Skip, skipDecision.Action);

        // 2. Cancel button throws OperationCanceledException
        var cancelTask = AwCoreDialogs.ResolveConflictAsync(conflict, CancellationToken.None);
        var cancelEntry = await WaitForModalAsync();
        var cancelContent = Assert.IsType<ConflictContent>(cancelEntry.ContentFactory(() => AwModalHost.Close(cancelEntry.Id)));
        Click(FindByAttribute(cancelContent.BuildForTest(), "data-action", "cancel")!);
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelTask);
        Assert.False(AwModalHost.HasOpenModal);

        // 3. DismissTop (Escape / backdrop / close button) throws OperationCanceledException
        var dismissTask = AwCoreDialogs.ResolveConflictAsync(conflict, CancellationToken.None);
        await WaitForModalAsync();
        AwModalHost.DismissTop();
        await Assert.ThrowsAsync<OperationCanceledException>(() => dismissTask);
        Assert.False(AwModalHost.HasOpenModal);

        // 4. CloseAll (window closing) throws OperationCanceledException
        var closeAllTask = AwCoreDialogs.ResolveConflictAsync(conflict, CancellationToken.None);
        await WaitForModalAsync();
        AwModalHost.CloseAll();
        await Assert.ThrowsAsync<OperationCanceledException>(() => closeAllTask);
        Assert.False(AwModalHost.HasOpenModal);
    }

    [Fact]
    public async Task EnterConfirm_DefaultsToKeepBothAndPreservesApplyAll()
    {
        using var _ = UseLanguage("zh-CN");
        var conflict = MakeFileConflict("notes.md");

        var pending = AwCoreDialogs.ResolveConflictAsync(conflict, CancellationToken.None);
        var entry = await WaitForModalAsync();
        var content = Assert.IsType<ConflictContent>(entry.ContentFactory(() => AwModalHost.Close(entry.Id)));

        Click(FindByAttribute(content.BuildForTest(), "data-role", "conflict-apply-all")!);
        Assert.NotNull(entry.OnEnterConfirm);
        entry.OnEnterConfirm!.Invoke();

        var decision = await pending;
        Assert.Equal(new FileConflictDecision(FileConflictAction.KeepBoth, ApplyToRemaining: true), decision);
        Assert.False(AwModalHost.HasOpenModal);
    }

    [Fact]
    public void NarrowWindow_ReflowsComparisonAndFooterIndependently_AndRestoresWhenWidened()
    {
        using var _ = UseLanguage("zh-CN");
        var conflict = MakeFileConflict("archive.zip");
        var content = new ConflictContent(conflict, false, _ => { }, _ => { }, () => { });

        // Wide (default 616px modal -> 584px content): 2 columns + inline footer
        content.SetMeasuredWidthForTest(584);
        var wideTree = content.BuildForTest();
        Assert.False(content.IsComparisonNarrow);
        Assert.False(content.AreFooterActionsStacked);
        Assert.Equal("columns", FindByAttribute(wideTree, "data-role", "conflict-comparison")!.Attributes["data-layout"]);
        Assert.Equal("inline", FindByAttribute(wideTree, "data-role", "conflict-footer")!.Attributes["data-footer-layout"]);

        // Medium narrow (520px < 570px): comparison stacks, footer stays inline (independent breakpoint!)
        content.SetMeasuredWidthForTest(520);
        var midTree = content.BuildForTest();
        Assert.True(content.IsComparisonNarrow);
        Assert.False(content.AreFooterActionsStacked);
        Assert.Equal("stacked", FindByAttribute(midTree, "data-role", "conflict-comparison")!.Attributes["data-layout"]);
        Assert.Equal("inline", FindByAttribute(midTree, "data-role", "conflict-footer")!.Attributes["data-footer-layout"]);

        // Very narrow (340px): both comparison and footer stack
        content.SetMeasuredWidthForTest(340);
        var narrowTree = content.BuildForTest();
        Assert.True(content.IsComparisonNarrow);
        Assert.True(content.AreFooterActionsStacked);
        Assert.Equal("stacked", FindByAttribute(narrowTree, "data-role", "conflict-comparison")!.Attributes["data-layout"]);
        Assert.Equal("stacked", FindByAttribute(narrowTree, "data-role", "conflict-footer")!.Attributes["data-footer-layout"]);

        // Widen back (584px): both restore cleanly to wide layout
        content.SetMeasuredWidthForTest(584);
        var restoredTree = content.BuildForTest();
        Assert.False(content.IsComparisonNarrow);
        Assert.False(content.AreFooterActionsStacked);
        Assert.Equal("columns", FindByAttribute(restoredTree, "data-role", "conflict-comparison")!.Attributes["data-layout"]);
        Assert.Equal("inline", FindByAttribute(restoredTree, "data-role", "conflict-footer")!.Attributes["data-footer-layout"]);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("zh-Hant")]
    [InlineData("en")]
    [InlineData("fr")]
    public async Task AllFourLanguages_RenderLocalizedConflictStrings(string languageId)
    {
        using var _ = UseLanguage(languageId);
        var mixedRemote = MakeFileConflict("item.bin", sourceDir: false, destDir: true, isRemote: true, canReplace: true);

        var pending = AwCoreDialogs.ResolveConflictAsync(mixedRemote, CancellationToken.None);
        var entry = await WaitForModalAsync();
        Assert.Equal(LocalizationText.Get("conflict.title"), entry.Title);

        var content = Assert.IsType<ConflictContent>(entry.ContentFactory(() => AwModalHost.Close(entry.Id)));
        Click(FindByAttribute(content.BuildForTest(), "data-action", "replace-menu-toggle")!);
        var texts = CollectText(content.BuildForTest());
        var joined = string.Join(" | ", texts);

        Assert.Contains(LocalizationText.Get("conflict.heading"), joined);
        Assert.Contains(LocalizationText.Get("conflict.source"), joined);
        Assert.Contains(LocalizationText.Get("conflict.destination"), joined);
        Assert.Contains(LocalizationText.Get("大小"), joined);
        Assert.Contains(LocalizationText.Get("修改时间"), joined);
        Assert.Contains(LocalizationText.Get("位置"), joined);
        Assert.Contains(LocalizationText.Get("conflict.different-types"), joined);
        Assert.Contains(LocalizationText.Get("远程修改不可撤销。"), joined);
        Assert.Contains(LocalizationText.Get("conflict.apply-all"), joined);
        Assert.Contains(LocalizationText.Get("conflict.cancel"), joined);
        Assert.Contains(LocalizationText.Get("conflict.Skip"), joined);
        Assert.Contains(LocalizationText.Get("conflict.Replace"), joined);
        Assert.Contains(LocalizationText.Get("conflict.ReplaceOlder"), joined);
        Assert.Contains(LocalizationText.Get("conflict.KeepBoth"), joined);

        if (languageId == "en")
        {
            Assert.Equal("Resolve name conflicts", entry.Title);
            Assert.Contains("Cancel task", joined);
            Assert.Contains("Keep both", joined);
        }
        else if (languageId == "fr")
        {
            Assert.Equal("Résoudre les conflits de noms", entry.Title);
            Assert.Contains("Annuler la tâche", joined);
            Assert.Contains("Conserver les deux", joined);
        }

        AwModalHost.DismissTop();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);

        // Also verify folder merge localized label
        var dirMerge = MakeFileConflict("Album", sourceDir: true, destDir: true);
        var dirContent = new ConflictContent(dirMerge, false, _ => { }, _ => { }, () => { });
        var dirTexts = string.Join(" | ", CollectText(dirContent.BuildForTest()));
        Assert.Contains(LocalizationText.Get("conflict.merge"), dirTexts);
    }

    [Fact]
    public async Task CancellationToken_AfterModalOpens_ThrowsOperationCanceledAndClosesModal()
    {
        using var _ = UseLanguage("zh-CN");
        using var cts = new CancellationTokenSource();
        var conflict = MakeFileConflict("video.mp4");

        var pending = AwCoreDialogs.ResolveConflictAsync(conflict, cts.Token);
        await WaitForModalAsync();

        // Yield past initial method return to verify CancellationTokenRegistration was NOT disposed prematurely
        await Task.Delay(30);
        Assert.False(pending.IsCompleted);
        Assert.True(AwModalHost.HasOpenModal);

        cts.Cancel();

        var ex = await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.False(AwModalHost.HasOpenModal);
    }

    [Fact]
    public async Task PreCancelledToken_ThrowsImmediatelyWithoutOpeningModal()
    {
        using var _ = UseLanguage("zh-CN");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => AwCoreDialogs.ResolveConflictAsync(MakeFileConflict("already.txt"), cts.Token));
        Assert.False(AwModalHost.HasOpenModal);
    }

    [Fact]
    public async Task ConcurrentRequests_SerializeAndAllowQueuedCancellationWithoutDisruptingActiveModal()
    {
        using var _ = UseLanguage("zh-CN");
        using var cts2 = new CancellationTokenSource();

        var task1 = AwCoreDialogs.ResolveConflictAsync(MakeFileConflict("first.txt"), CancellationToken.None);
        var modal1 = await WaitForModalAsync();

        var task2 = AwCoreDialogs.ResolveConflictAsync(MakeFileConflict("second.txt"), cts2.Token);
        var task3 = AwCoreDialogs.ResolveConflictAsync(MakeFileConflict("third.txt"), CancellationToken.None);

        // Give queued tasks a chance to hit the serialization gate
        await Task.Delay(30);
        Assert.Single(AwModalHost.Snapshot());
        Assert.Equal(modal1.Id, AwModalHost.Snapshot()[0].Id);

        // Cancel queued task2 -> must cancel immediately without closing modal1
        cts2.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => task2);
        Assert.Single(AwModalHost.Snapshot());
        Assert.Equal(modal1.Id, AwModalHost.Snapshot()[0].Id);

        // Resolve modal1 -> modal3 should open next
        modal1.OnEnterConfirm!.Invoke();
        var decision1 = await task1;
        Assert.Equal(FileConflictAction.KeepBoth, decision1.Action);

        var modal3 = await WaitForModalAsync(excludeId: modal1.Id);
        var content3 = Assert.IsType<ConflictContent>(modal3.ContentFactory(() => AwModalHost.Close(modal3.Id)));
        Click(FindByAttribute(content3.BuildForTest(), "data-action", "skip")!);

        var decision3 = await task3;
        Assert.Equal(FileConflictAction.Skip, decision3.Action);
        Assert.False(AwModalHost.HasOpenModal);
    }

    [Fact]
    public async Task ConcurrentCancellationDismissAndConfirm_RaceCleanlyWithoutOrphanedModals()
    {
        using var _ = UseLanguage("zh-CN");
        var conflict = MakeFileConflict("race.bin");

        for (var i = 0; i < 20; i++)
        {
            using var cts = new CancellationTokenSource();
            var task = AwCoreDialogs.ResolveConflictAsync(conflict, cts.Token);
            var modal = await WaitForModalAsync();

            var tCancel = Task.Run(() => cts.Cancel());
            var tDismiss = Task.Run(() => AwModalHost.CloseAll());
            var tConfirm = Task.Run(() => modal.OnEnterConfirm?.Invoke());
            await Task.WhenAll(tCancel, tDismiss, tConfirm);

            try
            {
                var decision = await task.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(FileConflictAction.KeepBoth, decision.Action);
            }
            catch (OperationCanceledException)
            {
                // Valid race outcome
            }

            Assert.False(AwModalHost.HasOpenModal);
        }
    }
}
