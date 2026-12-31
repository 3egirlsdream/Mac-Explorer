using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Copilot;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class BatchRenameKeyboardAndCopilotParityTests : IDisposable
{
    private static readonly Action<Action> SyncUi = static action => action();
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    private readonly string _virtualDir = Path.Combine(
        Path.GetTempPath(), $"__awaui-round70-batch-rename-{Guid.NewGuid():N}__");

    public BatchRenameKeyboardAndCopilotParityTests()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    [Fact]
    public async Task RuleRows_Checkboxes_AndActionButtons_AreKeyboardReachable()
    {
        using var access = new FeatureAccessScope(allowed: true);
        var files = CreateFiles("alpha.txt", "beta.txt");
        var spy = new NoRenameBatchService(new BatchRenameService(files));
        var request = new BatchRenameRequest
        {
            Entries = files.Entries,
            Rules = [new BatchRenameRule { Type = BatchRenameRuleType.Template, TemplateText = "item_{n:000}" }],
            Options = new BatchRenameOptions()
        };
        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            spy, null, null, null, files.Entries,
            fileList: null, initialRequest: request, onCompleted: null,
            postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            var initial = content!.BuildForTest();
            var apply = FindByDataAction(initial, "apply");
            Assert.Equal(0, apply.TabIndex);
            Assert.Equal("button", apply.Attributes["role"]);
            Assert.Equal("false", apply.Attributes["aria-disabled"]);
            Assert.False(string.IsNullOrWhiteSpace(apply.Attributes["aria-label"]));
            Assert.NotNull(apply.OnKeyDown);

            var presetTrigger = RequireDivByRole(initial, "batch-preset-dropdown");
            Assert.Equal("true", presetTrigger.Attributes["data-modal-activate"]);
            Assert.Equal(0, presetTrigger.TabIndex);

            var addRule = RequireButtonByLabel(initial, "添加规则");
            PressKey(addRule, "Enter");
            Assert.Equal(2, content.Rules.Count);

            var withTwoRules = content.BuildForTest();
            var ruleRows = FindByRole(withTwoRules, "batch-rule-row");
            Assert.Equal(2, ruleRows.Count);
            Assert.All(ruleRows, row =>
            {
                Assert.Equal(0, row.TabIndex);
                Assert.Equal("option", row.Attributes["role"]);
                Assert.Equal("true", row.Attributes["data-modal-activate"]);
                Assert.NotNull(row.OnKeyDown);
            });
            Assert.Contains(ruleRows, row => row.Attributes["aria-selected"] == "true");

            ruleRows[0].OnClick!(null!);
            Assert.Equal(0, content.SelectedRuleIndex);
            PressKey(ruleRows[0], "ArrowDown");
            Assert.Equal(1, content.SelectedRuleIndex);
            PressKey(ruleRows[0], "Enter");
            Assert.Equal(0, content.SelectedRuleIndex);

            var checkbox = ruleRows[0].Children.OfType<Div>()
                .First(el => string.Equals(el.Attributes["role"], "checkbox", StringComparison.Ordinal));
            Assert.Equal(0, checkbox.TabIndex);
            Assert.Equal("true", checkbox.Attributes["data-modal-activate"]);
            Assert.NotNull(checkbox.OnKeyDown);
            Assert.True(content.Rules[0].IsEnabled);
            PressKey(checkbox, "Space");
            Assert.False(content.Rules[0].IsEnabled);

            var duplicate = RequireButtonByLabel(withTwoRules, "复制规则");
            PressKey(duplicate, "Space");
            Assert.Equal(3, content.Rules.Count);

            var withThreeRules = content.BuildForTest();
            var moveUp = RequireButtonByLabel(withThreeRules, "上移规则");
            Assert.Equal(0, moveUp.TabIndex);
            Assert.NotNull(moveUp.OnKeyDown);
            var selectedBeforeMove = content.SelectedRuleIndex;
            PressKey(moveUp, "Enter");
            Assert.Equal(selectedBeforeMove - 1, content.SelectedRuleIndex);

            var delete = RequireButtonByLabel(content.BuildForTest(), "删除规则");
            PressKey(delete, "Enter");
            Assert.Equal(2, content.Rules.Count);

            var cancel = FindByDataAction(content.BuildForTest(), "cancel");
            Assert.Equal(0, cancel.TabIndex);
            Assert.Equal("button", cancel.Attributes["role"]);
            Assert.NotNull(cancel.OnKeyDown);
            PressKey(cancel, "Enter");
            Assert.True(content.IsClosed);
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Fact]
    public void ModalHost_ExplicitModalActivateControl_ReceivesKeyboardActivation()
    {
        var clicked = 0;
        var control = new Div
        {
            OnClick = _ => clicked++
        };
        control.Attributes["data-modal-activate"] = "true";
        control.Attributes["role"] = "checkbox";
        var root = new Div();
        root.Children.Add(control);
        var scope = new ModalKeyboardScope();

        AwModalHost.EnhanceModalNode(scope, root);

        Assert.Equal(0, control.TabIndex);
        Assert.Equal("checkbox", control.Attributes["role"]);
        Assert.NotNull(control.OnKeyDown);
        PressKey(control, "Enter");
        PressKey(control, "Space");
        Assert.Equal(2, clicked);
    }

    [Fact]
    public async Task CopilotBatchRenameRequest_FailsWithoutSubscriberPermissionOrLivePane()
    {
        using var access = new FeatureAccessScope(allowed: true);
        var files = CreateFiles("alpha.txt", "beta.txt");
        var registry = CreateRegistry(files);
        using var pane = CreatePane(files, files.Entries);
        var request = new BatchRenameRequest
        {
            Entries = files.Entries,
            Rules = [new BatchRenameRule { Type = BatchRenameRuleType.AddPrefix, PrefixText = "x_" }]
        };

        // No RequestBatchRename subscriber: fail instead of reporting a dialog that never opened.
        Assert.False(pane.TryRaiseRequestBatchRename(request));
        Assert.Null(pane.PendingBatchRenameRequest);
        var noSubscriber = await registry.ExecuteReadAsync("ui.batch-rename-dialog", "{}", pane);
        Assert.False(noSubscriber.Success);
        Assert.False(string.IsNullOrWhiteSpace(noSubscriber.Message));
        Assert.Null(pane.PendingBatchRenameRequest);
        var uiNoSubscriber = await registry.ExecuteUiAsync("ui.batch-rename-dialog", "{}", pane);
        Assert.False(uiNoSubscriber.Success);
        Assert.Null(pane.PendingBatchRenameRequest);

        // Permission denied: clear any pending request and never claim success.
        var opened = 0;
        void Handler() => opened++;
        pane.RequestBatchRename += Handler;
        try
        {
            Assert.True(pane.TryRaiseRequestBatchRename(request));
            Assert.NotNull(pane.PendingBatchRenameRequest);
            using var deniedAccess = new FeatureAccessScope(allowed: false);
            var denied = await registry.ExecuteReadAsync("ui.batch-rename-dialog", "{}", pane);
            Assert.False(denied.Success);
            Assert.Null(pane.PendingBatchRenameRequest);
            // The earlier direct TryRaise invoked the test subscriber once; the denied Copilot request adds none.
            Assert.Equal(1, opened);
        }
        finally
        {
            pane.RequestBatchRename -= Handler;
        }

        // Disposed pane: return a failure result and leave no queued request.
        var disposedFiles = CreateFiles("gamma.txt");
        var disposedPane = CreatePane(disposedFiles, disposedFiles.Entries);
        disposedPane.RequestBatchRename += () => opened++;
        Assert.True(disposedPane.TryRaiseRequestBatchRename(request));
        Assert.NotNull(disposedPane.PendingBatchRenameRequest);
        disposedPane.Dispose();
        var disposed = await registry.ExecuteReadAsync("ui.batch-rename-dialog", "{}", disposedPane);
        Assert.False(disposed.Success);
        Assert.Null(disposedPane.PendingBatchRenameRequest);

        // Valid pane/subscriber: the registry still reports success and the subscriber consumes pending state.
        using var goodPane = CreatePane(files, files.Entries);
        var consumed = 0;
        goodPane.RequestBatchRename += () =>
        {
            var pending = goodPane.TakeBatchRenameRequest();
            Assert.NotNull(pending);
            consumed++;
        };
        var success = await registry.ExecuteReadAsync("ui.batch-rename-dialog", "{}", goodPane);
        Assert.True(success.Success);
        Assert.Equal(1, consumed);
        Assert.Null(goodPane.PendingBatchRenameRequest);
    }

    private static async Task AwaitPreviewAsync(AwBatchRenameDialog.BatchRenameContent content)
    {
        if (content.InFlightPreviewTask is { } task)
            await task;
    }

    private static AppCapabilityRegistry CreateRegistry(IFileService files)
        => new(
            files,
            null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!, null!, null!,
            batchRename: new BatchRenameService(files),
            batchRenameOperation: null!);

    private static FileListViewModel CreatePane(IFileService files, IReadOnlyList<FileSystemEntry> entries)
    {
        var pane = new FileListViewModel(
            new NavigationViewModel(files),
            new FileOpsViewModel(fileService: files),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(isAnalysisSupported: false),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            files);
        pane.Entries = new ObservableCollection<FileSystemEntry>(entries);
        pane.SetSelection(entries);
        return pane;
    }

    private InMemoryLocalFileService CreateFiles(params string[] names)
    {
        var entries = names.Select(name => new FileSystemEntry
        {
            FullPath = Path.Combine(_virtualDir, name),
            Name = name,
            Extension = Path.GetExtension(name),
            Size = 128,
            Created = new DateTime(2026, 1, 1),
            LastModified = new DateTime(2026, 1, 2),
            IsDirectory = false
        }).ToArray();
        return new InMemoryLocalFileService(_virtualDir, entries);
    }

    private static Node BuildNode(Component component)
        => (Node)(ComponentBuildMethod.Invoke(component, null)
            ?? throw new InvalidOperationException($"{component.GetType().Name}.Build() returned null."));

    private static List<ElementNode> FlattenElements(Node? root)
    {
        var list = new List<ElementNode>();
        Walk(root, list);
        return list;

        static void Walk(Node? node, List<ElementNode> results)
        {
            if (node == null) return;
            if (node is AwBackdropGlassSurface glass)
            {
                Walk(glass.Child, results);
                return;
            }
            if (node is Component component)
            {
                Walk(BuildNode(component), results);
                return;
            }
            if (node is ElementNode element)
            {
                results.Add(element);
                foreach (var child in element.Children)
                    Walk(child, results);
            }
        }
    }

    private static Div FindByDataAction(Node root, string action)
        => FlattenElements(root).OfType<Div>()
            .FirstOrDefault(el => string.Equals(el.Attributes["data-action"], action, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Data action '{action}' not found.");

    private static Div RequireDivByRole(Node root, string role)
        => FlattenElements(root).OfType<Div>()
            .FirstOrDefault(el => string.Equals(el.Attributes["data-role"], role, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Data role '{role}' not found.");

    private static List<Div> FindByRole(Node root, string role)
        => FlattenElements(root).OfType<Div>()
            .Where(el => string.Equals(el.Attributes["data-role"], role, StringComparison.Ordinal))
            .ToList();

    private static Div RequireButtonByLabel(Node root, string label)
        => FlattenElements(root).OfType<Div>()
            .FirstOrDefault(el => string.Equals(el.Attributes["aria-label"], label, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Button '{label}' not found.");

    private static void PressKey(ElementNode element, string key)
    {
        Assert.NotNull(element.OnKeyDown);
        var ke = new KeyEvent("keydown");
        typeof(KeyEvent).GetProperty(nameof(ke.Key))!.SetValue(ke, key);
        element.OnKeyDown!(ke);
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

    private sealed class NoRenameBatchService(IBatchRenameService inner) : IBatchRenameService
    {
        public int ExecuteCalls { get; private set; }

        public Task<BatchRenamePlan> GeneratePreviewAsync(
            BatchRenameRequest request, CancellationToken cancellationToken = default)
            => inner.GeneratePreviewAsync(request, cancellationToken);

        public List<BatchRenamePreviewItem> GeneratePreview(
            IReadOnlyList<FileSystemEntry> entries, IReadOnlyList<BatchRenameRule> rules)
            => inner.GeneratePreview(entries, rules);

        public Task<BatchRenameResult> ExecuteAsync(
            BatchRenamePlan plan, IProgress<BatchRenameProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ExecuteCalls++;
            throw new InvalidOperationException("Real rename must not execute in keyboard parity tests.");
        }

        public Task<BatchRenameResult> ExecuteAsync(
            List<BatchRenamePreviewItem> previewItems, IProgress<BatchRenameProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ExecuteCalls++;
            throw new InvalidOperationException("Real rename must not execute in keyboard parity tests.");
        }
    }

    private sealed class InMemoryLocalFileService(string root, IReadOnlyList<FileSystemEntry> entries) : IFileService
    {
        private readonly Dictionary<string, FileSystemEntry> _byPath =
            entries.ToDictionary(e => e.FullPath, StringComparer.Ordinal);

        public IReadOnlyList<FileSystemEntry> Entries { get; } = entries;
        public string HomeDirectory => root;
        public string RootDirectory => root;
        public string TrashDirectory => Path.Combine(root, ".Trash");

        public Task<FileSystemEntry?> GetEntryAsync(string path)
            => Task.FromResult(_byPath.GetValueOrDefault(path));

        public Task<bool> ExistsAsync(string path)
            => Task.FromResult(_byPath.ContainsKey(path));

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(
            string path, CancellationToken cancellationToken = default)
            => Task.FromResult(Entries);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return Entries;
        }

        public Task RenameAsync(string path, string newName) => throw new NotSupportedException();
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
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory,
            IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
