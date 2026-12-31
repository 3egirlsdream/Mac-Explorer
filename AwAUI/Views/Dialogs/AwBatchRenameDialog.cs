using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Serialization;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views.Dialogs;

/// <summary>
/// Safe AwAUI batch rename workbench aligned with <c>Views/Dialogs/BatchRenameDialog.axaml.cs</c>
/// and <c>ViewModels/FileListViewModel.BatchRename.cs</c>:
/// enforces view/target/PremiumFeature gating, delegates preview/validation to
/// <see cref="IBatchRenameService"/>, executes via <see cref="BatchRenameOperationService"/>
/// (or <see cref="IBatchRenameService"/> + <see cref="IFileOperationHistoryService"/>),
/// supports all 11 rule types in an ordered rule chain, presets, conflict resolution,
/// per-item manual override, accurate per-item outcomes, retry, and shared batch undo.
/// Never performs direct <c>File.Move</c> / <c>Directory.Move</c>.
/// </summary>
public static class AwBatchRenameDialog
{
    private const string PresetsSettingKey = "batch-rename.presets";
    private const int DefaultPreviewRowCap = 100;

    private static readonly string[] DateFormatChoices =
    [
        "yyyy-MM-dd",
        "yyyyMMdd",
        "yyyyMMdd_HHmmss",
        "yyyy-MM-dd_HH-mm-ss"
    ];

    /// <summary>
    /// Matches <c>FileListViewModel.IsBatchRenameTarget</c>: only non-virtual, fully-qualified local paths.
    /// </summary>
    public static bool IsBatchRenameTarget(FileSystemEntry? entry)
        => entry != null
            && !entry.IsVirtual
            && Path.IsPathFullyQualified(entry.FullPath)
            && !VirtualPath.IsRemotePath(entry.FullPath);

    /// <summary>
    /// Matches <c>FileListViewModel.CanBatchRename</c>: blocks browse-only, archive, trash, remote views,
    /// empty selections, and any virtual/remote/non-qualified entry.
    /// </summary>
    public static bool CanBatchRename(FileListViewModel? fileList, IReadOnlyList<FileSystemEntry>? entries)
    {
        if (entries == null || entries.Count == 0)
            return false;
        if (fileList != null && (fileList.IsBrowseOnly || fileList.IsArchiveView || fileList.IsTrashActive || fileList.IsRemoteView))
            return false;
        for (var i = 0; i < entries.Count; i++)
        {
            if (!IsBatchRenameTarget(entries[i]))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Defense-in-depth validation ensuring target names contain no path separators, traversal segments,
    /// invalid characters, or directory escapes.
    /// </summary>
    internal static string? ValidateSafeTargetName(string? directoryPath, string? newName, string? newPath)
    {
        if (string.IsNullOrWhiteSpace(newName) || newName is "." or "..")
            return "文件名不能为空或为 . / ..";
        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || newName.Contains('/')
            || newName.Contains('\\')
            || newName.Contains(':'))
            return "包含非法文件名字符";
        if (Encoding.UTF8.GetByteCount(newName) > 255)
            return "文件名过长";
        if (string.IsNullOrWhiteSpace(directoryPath)
            || !Path.IsPathFullyQualified(directoryPath)
            || VirtualPath.IsRemotePath(directoryPath))
            return "仅支持本地文件和文件夹";

        var expectedPath = Path.Combine(directoryPath, newName);
        if (!string.Equals(newPath, expectedPath, StringComparison.Ordinal))
            return "目标路径不属于原目录";

        var normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        var normalizedTarget = Path.GetFullPath(expectedPath);
        var targetParent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(normalizedTarget) ?? string.Empty);
        if (string.Equals(normalizedTarget, normalizedDir, StringComparison.Ordinal)
            || !string.Equals(targetParent, normalizedDir, StringComparison.Ordinal)
            || !string.Equals(Path.GetFileName(normalizedTarget), newName, StringComparison.Ordinal))
            return "目标路径不属于原目录";

        return null;
    }

    /// <summary>
    /// Opens the AwAUI batch rename modal if premium access and target/view gates pass.
    /// Returns the modal ID, or <c>0</c> if blocked by gating.
    /// </summary>
    public static long Show(
        IBatchRenameService? renameService,
        IReadOnlyList<FileSystemEntry> entries,
        Action? onCompleted = null,
        BatchRenameOperationService? operationService = null,
        IFileOperationHistoryService? historyService = null,
        ISettingsService? settingsService = null,
        FileListViewModel? fileList = null,
        BatchRenameRequest? initialRequest = null)
        => ShowCore(
            renameService,
            operationService,
            historyService,
            settingsService,
            entries,
            fileList,
            initialRequest,
            onCompleted,
            postToUi: null,
            previewDebounceMs: 150,
            resolveFromAppServices: true,
            out _);

    internal static (long ModalId, BatchRenameContent? Content) ShowForTest(
        IBatchRenameService? renameService,
        BatchRenameOperationService? operationService,
        IFileOperationHistoryService? historyService,
        ISettingsService? settingsService,
        IReadOnlyList<FileSystemEntry> entries,
        FileListViewModel? fileList = null,
        BatchRenameRequest? initialRequest = null,
        Action? onCompleted = null,
        Action<Action>? postToUi = null,
        int previewDebounceMs = 0)
    {
        var id = ShowCore(
            renameService,
            operationService,
            historyService,
            settingsService,
            entries,
            fileList,
            initialRequest,
            onCompleted,
            postToUi,
            previewDebounceMs,
            resolveFromAppServices: false,
            out var content);
        return (id, content);
    }

    private static long ShowCore(
        IBatchRenameService? renameService,
        BatchRenameOperationService? operationService,
        IFileOperationHistoryService? historyService,
        ISettingsService? settingsService,
        IReadOnlyList<FileSystemEntry>? entries,
        FileListViewModel? fileList,
        BatchRenameRequest? initialRequest,
        Action? onCompleted,
        Action<Action>? postToUi,
        int previewDebounceMs,
        bool resolveFromAppServices,
        out BatchRenameContent? content)
    {
        content = null;

        if (!FeatureAccess.TryUse(PremiumFeature.BatchRename))
            return 0;

        var effectiveEntries = initialRequest?.Entries ?? entries ?? [];
        if (!CanBatchRename(fileList, effectiveEntries))
        {
            var message = LocalizationText.Get("请选择可重命名的本地文件或文件夹");
            if (fileList != null)
                fileList.StatusText = message;
            ToastManager.Show(message, "warning");
            return 0;
        }

        var diRename = resolveFromAppServices ? App.Services?.GetService<IBatchRenameService>() : null;
        var resolvedRename = renameService ?? diRename;
        var resolvedOperation = operationService;
        if (resolveFromAppServices && resolvedOperation == null && (renameService == null || ReferenceEquals(renameService, diRename)))
            resolvedOperation = App.Services?.GetService<BatchRenameOperationService>();
        var resolvedHistory = historyService ?? (resolveFromAppServices ? App.Services?.GetService<IFileOperationHistoryService>() : null);
        var resolvedSettings = settingsService ?? (resolveFromAppServices ? App.Services?.GetService<ISettingsService>() : null);

        var request = initialRequest != null
            ? initialRequest.Snapshot()
            : new BatchRenameRequest
            {
                Entries = effectiveEntries.DistinctBy(e => e.FullPath, StringComparer.Ordinal).ToArray(),
                Rules = [new BatchRenameRule()],
                Options = new BatchRenameOptions()
            }.Snapshot();

        long id = 0;
        var created = new BatchRenameContent(
            resolvedRename,
            resolvedOperation,
            resolvedHistory,
            resolvedSettings,
            fileList,
            request,
            onCompleted,
            onRequestClose: () =>
            {
                var closeId = Volatile.Read(ref id);
                if (closeId != 0)
                    AwModalHost.Close(closeId);
            },
            postToUi,
            previewDebounceMs);

        var shownId = AwModalHost.Show(
            LocalizationText.Get("批量重命名"),
            _ => created,
            width: 1160,
            maxHeight: 720,
            subtitle: LocalizationText.Get("{0} 项", request.Entries.Count),
            onDismiss: created.HandleDismissed,
            onEnterConfirm: created.TryExecuteFromKeyboard,
            fixedHeight: 720,
            scrollBody: false,
            onEscape: created.TryHandleEscape);

        Volatile.Write(ref id, shownId);
        created.BindModal(shownId, AwModalHost.GetScope(shownId));
        created.StartInitialPreview();
        content = created;
        return shownId;
    }

    internal sealed class BatchRenameContent : global::AwAUI.UI.Component
    {
        private readonly IBatchRenameService? _rename;
        private readonly BatchRenameOperationService? _operation;
        private readonly IFileOperationHistoryService? _history;
        private readonly ISettingsService? _settings;
        private readonly FileListViewModel? _fileList;
        private readonly Action? _onCompleted;
        private readonly Action _onRequestClose;
        private readonly Action<Action>? _postToUi;
        private readonly int _previewDebounceMs;

        private readonly List<BatchRenameRule> _rules = [];
        private readonly HashSet<string> _excluded = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _manualNames = new(StringComparer.Ordinal);
        private readonly List<BatchRenamePreset> _savedPresets = [];
        private readonly Dictionary<string, string> _numericDrafts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _numericErrors = new(StringComparer.Ordinal);
        private readonly HashSet<string> _successfulPaths = new(StringComparer.Ordinal);
        private readonly HashSet<string> _failedPaths = new(StringComparer.Ordinal);
        private readonly HashSet<string> _pendingPaths = new(StringComparer.Ordinal);

        private IReadOnlyList<FileSystemEntry> _entries;
        private List<BatchRenamePreviewRow> _rows = [];
        private List<BatchRenamePreviewItem> _pendingItems = [];
        private BatchRenameOptions _options;
        private BatchRenamePlan? _plan;
        private BatchRenameResult? _lastResult;
        private DateTime _capturedAt;
        private bool _multipleDirectories;

        private long _modalId;
        private ModalKeyboardScope? _keyboardScope;
        private CancellationTokenSource? _previewCts;
        private CancellationTokenSource? _executeCts;
        private Task? _inFlightPreviewTask;
        private Task? _inFlightExecuteTask;
        private int _previewVersion;

        private sealed record DropdownOption(string Key, string Label, bool IsSelected, Action OnSelect, string? Tooltip = null);

        private sealed record OpenDropdownSpec(
            string Id,
            IReadOnlyList<DropdownOption> Options,
            float MinWidth,
            bool AlignRight);

        private string? _openDropdownId;
        private OpenDropdownSpec? _activeDropdownSpec;
        private readonly Dictionary<string, Ref<Element>> _dropdownTriggerRefs = new(StringComparer.Ordinal);
        private readonly Ref<Element> _activeDropdownMenuRef = new();
        private readonly List<Ref<Element>> _ruleRowRefs = [];
        private int _pendingRuleFocusIndex = -1;

        private int _selectedRuleIndex;
        private int _filterIndex; // 0=全部 1=有变化 2=冲突 3=失败 4=问题
        private int _stepIndex;   // 0=最终结果 1..N=第k步
        private string? _selectedPresetName;
        private bool _showSavePresetRow;
        private string _savePresetDraft = "";
        private bool _showAdvancedOptions;
        private bool _showAllPreviewRows;
        private bool _customDateFormatMode;
        private readonly Ref<Element> _rowEditorRef = new();
        private bool _focusRowEditor;
        private string? _editingRowPath;
        private string _editingRowDraft = "";

        private bool _previewing;
        private bool _executing;
        private bool _undoing;
        private bool _completed;
        private bool _closed;
        private double _progressPercent;
        private string _statusMessage = "";
        private string _statusDetail = "";
        private bool _statusIsError;
        private Guid? _historyId;

        public BatchRenameContent(
            IBatchRenameService? rename,
            BatchRenameOperationService? operation,
            IFileOperationHistoryService? history,
            ISettingsService? settings,
            FileListViewModel? fileList,
            BatchRenameRequest request,
            Action? onCompleted,
            Action onRequestClose,
            Action<Action>? postToUi,
            int previewDebounceMs)
        {
            _rename = rename;
            _operation = operation;
            _history = history;
            _settings = settings;
            _fileList = fileList;
            _onCompleted = onCompleted;
            _onRequestClose = onRequestClose;
            _postToUi = postToUi;
            _previewDebounceMs = Math.Max(0, previewDebounceMs);

            request = request.Snapshot();
            _entries = request.Entries;
            _options = request.Options;
            _capturedAt = request.CapturedAt;
            _multipleDirectories = _entries
                .Select(entry => Path.GetDirectoryName(entry.FullPath))
                .Distinct(StringComparer.Ordinal)
                .Take(2)
                .Count() > 1;
            _excluded.UnionWith(request.ExcludedPaths);
            foreach (var pair in request.ManualNames)
                _manualNames[pair.Key] = pair.Value;

            foreach (var rule in request.Rules.Count > 0 ? request.Rules : [new BatchRenameRule()])
            {
                if (rule.ApplyToExtension)
                {
                    rule.Target = RenameTarget.FullName;
                    rule.ApplyToExtension = false;
                }
                _rules.Add(rule);
            }
            _selectedRuleIndex = 0;
            SyncRuleEditorState();
            LoadPresets();
        }

        // ── Internal inspection & test API ──
        internal IReadOnlyList<BatchRenameRule> Rules => _rules;
        internal BatchRenameRule SelectedRule => _rules[Math.Clamp(_selectedRuleIndex, 0, _rules.Count - 1)];
        internal int SelectedRuleIndex => _selectedRuleIndex;
        internal BatchRenameOptions Options => _options;
        internal BatchRenamePlan? CurrentPlan => _plan;
        internal IReadOnlyList<BatchRenamePreviewRow> PreviewRows => _rows;
        internal BatchRenameResult? LastResult => _lastResult;
        internal Guid? HistoryBatchId => _historyId;
        internal bool IsPreviewing => _previewing;
        internal bool IsExecuting => _executing;
        internal bool IsCompleted => _completed;
        internal bool IsClosed => _closed;
        internal bool HasNumericErrors => _numericErrors.Count > 0;
        internal string StatusMessage => _statusMessage;
        internal string StatusDetail => _statusDetail;
        internal bool StatusIsError => _statusIsError;
        internal int PendingItemCount => _pendingItems.Count;
        internal Task? InFlightPreviewTask => _inFlightPreviewTask;
        internal Task? InFlightExecuteTask => _inFlightExecuteTask;
        internal IReadOnlyList<BatchRenamePreset> AllPresets => BuiltInPresets().Concat(_savedPresets).ToArray();
        internal int FilterIndex => _filterIndex;
        internal int StepIndex => _stepIndex;
        internal string? SelectedPresetName => _selectedPresetName;
        internal string? OpenDropdownId => _openDropdownId;

        internal bool CanApply
        {
            get
            {
                if (_closed || _executing || _previewing || _undoing)
                    return false;
                if (_completed)
                    return _pendingItems.Count > 0;
                return _plan is { CanExecute: true }
                    && !HasNumericErrors
                    && (_operation != null || _rename != null);
            }
        }

        internal bool CanUndo => _historyId.HasValue && _history != null && !_executing && !_undoing;

        internal void BindModal(long modalId, ModalKeyboardScope? scope)
        {
            Volatile.Write(ref _modalId, modalId);
            _keyboardScope = scope;
        }

        internal void StartInitialPreview() => _ = QueuePreviewAsync();

        internal Node BuildForTest() => Build();

        protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
            => ReferenceEquals(this, other);

        protected override bool PropsEqual(global::AwAUI.UI.Component other)
            => ReferenceEquals(this, other);

        protected override void OnUnmount()
        {
            HandleDismissed();
            base.OnUnmount();
        }

        internal void HandleDismissed()
        {
            if (_closed) return;
            _closed = true;
            CancelCtsSafe(_previewCts);
            CancelCtsSafe(_executeCts);
        }

        internal void CancelOrStop()
        {
            if (_executing)
            {
                CancelCtsSafe(_executeCts);
                RequestRefresh();
                return;
            }
            if (_closed) return;
            _closed = true;
            CancelCtsSafe(_previewCts);
            CancelCtsSafe(_executeCts);
            _onRequestClose();
        }

        internal bool TryHandleEscape()
        {
            if (_openDropdownId != null)
            {
                CloseDropdown();
                return true;
            }
            if (_editingRowPath != null)
            {
                CancelInlineRowEdit();
                return true;
            }
            if (_showSavePresetRow)
            {
                _showSavePresetRow = false;
                _savePresetDraft = "";
                RequestRefresh();
                return true;
            }
            if (_executing)
            {
                CancelCtsSafe(_executeCts);
                RequestRefresh();
                return true;
            }
            return false;
        }

        internal void TryExecuteFromKeyboard()
        {
            if (_openDropdownId != null || _showSavePresetRow)
                return;
            // The modal routes Enter from single-line inputs here before OnSubmit.
            if (_editingRowPath is { } path)
            {
                if (_rowEditorRef.Current?.IsFocused == true) CommitInlineRowEdit(path);
                return;
            }
            if (!CanApply)
                return;
            _ = ExecuteAsync();
        }

        // ── Rule chain manipulation ──

        internal void AddRule(BatchRenameRule? rule = null)
        {
            if (_executing || _completed) return;
            _selectedPresetName = null;
            var added = rule ?? new BatchRenameRule();
            _rules.Add(added);
            _selectedRuleIndex = _rules.Count - 1;
            SyncRuleEditorState();
            _ = QueuePreviewAsync();
        }

        internal void DuplicateSelectedRule()
        {
            if (_executing || _completed || _rules.Count == 0) return;
            _selectedPresetName = null;
            var copy = SelectedRule.Clone();
            var insertAt = Math.Clamp(_selectedRuleIndex + 1, 0, _rules.Count);
            _rules.Insert(insertAt, copy);
            _selectedRuleIndex = insertAt;
            SyncRuleEditorState();
            _ = QueuePreviewAsync();
        }

        internal void RemoveSelectedRule()
        {
            if (_executing || _completed || _rules.Count == 0) return;
            _selectedPresetName = null;
            var idx = Math.Clamp(_selectedRuleIndex, 0, _rules.Count - 1);
            _rules.RemoveAt(idx);
            if (_rules.Count == 0)
                _rules.Add(new BatchRenameRule());
            _selectedRuleIndex = Math.Clamp(idx, 0, _rules.Count - 1);
            SyncRuleEditorState();
            _ = QueuePreviewAsync();
        }

        internal void MoveSelectedRule(int delta)
        {
            if (_executing || _completed || _rules.Count <= 1) return;
            var from = _selectedRuleIndex;
            var to = from + delta;
            if (from < 0 || to < 0 || to >= _rules.Count) return;
            _selectedPresetName = null;
            var item = _rules[from];
            _rules.RemoveAt(from);
            _rules.Insert(to, item);
            _selectedRuleIndex = to;
            SyncRuleEditorState();
            _ = QueuePreviewAsync();
        }

        internal void SelectRule(int index, bool focusRow = false)
        {
            if (index < 0 || index >= _rules.Count) return;
            _selectedRuleIndex = index;
            SyncRuleEditorState();
            UpdateSteps();
            _pendingRuleFocusIndex = focusRow && IsMounted ? index : -1;
            RequestRefresh();
        }

        private void HandleRuleRowKeyDown(KeyEvent ke, int index)
        {
            if (ke == null || ke.DefaultPrevented || ke.IsPropagationStopped) return;
            if (ke.Modifiers != AwKeyModifiers.None || _rules.Count == 0) return;
            if (IsEnterKey(ke) || IsSpaceKey(ke))
            {
                ke.PreventDefault();
                ke.StopPropagation();
                SelectRule(Math.Clamp(index, 0, _rules.Count - 1), focusRow: true);
                return;
            }
            if (ke.Key is not ("ArrowUp" or "ArrowDown" or "Home" or "End")) return;

            ke.PreventDefault();
            ke.StopPropagation();
            var current = Math.Clamp(index, 0, _rules.Count - 1);
            var next = ke.Key switch
            {
                "Home" => 0,
                "End" => _rules.Count - 1,
                "ArrowUp" => Math.Clamp(current <= 0 ? 0 : current - 1, 0, _rules.Count - 1),
                _ => Math.Clamp(current + 1, 0, _rules.Count - 1)
            };
            if (next == _selectedRuleIndex)
            {
                ScheduleRuleRowFocus(next);
                return;
            }
            SelectRule(next, focusRow: true);
        }

        private void ScheduleRuleRowFocus(int index, int attempt = 0)
        {
            if (index < 0 || index >= _rules.Count) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || _rules.Count == 0) return;
                var targetIndex = Math.Clamp(index, 0, _rules.Count - 1);
                if (targetIndex < _ruleRowRefs.Count && _ruleRowRefs[targetIndex].Current is { } row)
                {
                    if (!row.IsFocused) row.Focus();
                    return;
                }
                if (attempt < 4)
                    ScheduleRuleRowFocus(targetIndex, attempt + 1);
            }, attempt == 0
                ? DispatcherPriority.Loaded
                : DispatcherPriority.Background);
        }

        internal void ToggleRuleEnabled(int index)
        {
            if (_executing || _completed || index < 0 || index >= _rules.Count) return;
            _selectedPresetName = null;
            _rules[index].IsEnabled = !_rules[index].IsEnabled;
            _ = QueuePreviewAsync();
        }

        internal void SetSelectedRuleType(BatchRenameRuleType type)
        {
            if (_executing || _completed) return;
            var rule = SelectedRule;
            if (rule.Type == type) return;
            _selectedPresetName = null;
            rule.Type = type;
            SyncRuleEditorState();
            _ = QueuePreviewAsync();
        }

        internal void MutateSelectedRule(Action<BatchRenameRule> mutate)
        {
            if (_executing || _completed) return;
            _selectedPresetName = null;
            mutate(SelectedRule);
            _ = QueuePreviewAsync();
        }

        internal void SetManualName(string originalPath, string newName)
        {
            if (_executing || _completed) return;
            _manualNames[originalPath] = newName;
            _editingRowPath = null;
            _editingRowDraft = "";
            _ = QueuePreviewAsync();
        }

        internal void ResetManualName(string originalPath)
        {
            if (_executing || _completed) return;
            if (_manualNames.Remove(originalPath))
                _ = QueuePreviewAsync();
        }

        internal void SetRowIncluded(string originalPath, bool included)
        {
            if (_executing || _completed) return;
            if (included) _excluded.Remove(originalPath);
            else _excluded.Add(originalPath);
            _ = QueuePreviewAsync();
        }

        internal void ExcludeConflicts()
        {
            if (_executing || _completed) return;
            var changed = false;
            foreach (var row in _rows.Where(r => r.Item.HasConflict))
                changed |= _excluded.Add(row.Item.OriginalPath);
            if (changed)
                _ = QueuePreviewAsync();
        }

        internal void ResolveConflicts()
        {
            if (_executing || _completed) return;
            _options.ResolveConflicts = true;
            _ = QueuePreviewAsync();
        }

        internal void SetSort(RenameSort sort, bool? descending = null)
        {
            if (_executing || _completed) return;
            _selectedPresetName = null;
            _options.Sort = sort;
            if (descending.HasValue)
                _options.Descending = descending.Value;
            _ = QueuePreviewAsync();
        }

        internal void ApplyPreset(BatchRenamePreset preset)
        {
            if (_executing || _completed) return;
            _rules.Clear();
            foreach (var rule in preset.Rules)
                _rules.Add(rule.Clone());
            if (_rules.Count == 0)
                _rules.Add(new BatchRenameRule());
            _options = preset.Options.Clone();
            _selectedRuleIndex = 0;
            _selectedPresetName = preset.Name;
            SyncRuleEditorState();
            _ = QueuePreviewAsync();
        }

        internal bool SavePreset(string name)
        {
            if (_settings == null || string.IsNullOrWhiteSpace(name))
                return false;
            var trimmed = name.Trim();
            var preset = new BatchRenamePreset
            {
                Name = trimmed,
                Rules = _rules.Select(r => r.Clone()).ToList(),
                Options = _options.Clone()
            };
            _savedPresets.RemoveAll(p => string.Equals(p.Name, trimmed, StringComparison.Ordinal));
            _savedPresets.Add(preset);
            _settings.Set(PresetsSettingKey, JsonSerializer.Serialize(_savedPresets, AppJsonContext.Default.ListBatchRenamePreset));
            _selectedPresetName = trimmed;
            _showSavePresetRow = false;
            _savePresetDraft = "";
            RequestRefresh();
            return true;
        }

        private void SyncRuleEditorState()
        {
            _openDropdownId = null;
            _numericDrafts.Clear();
            _numericErrors.Clear();
            if (_rules.Count == 0) return;
            var rule = SelectedRule;
            _customDateFormatMode = Array.IndexOf(DateFormatChoices, rule.DateFormat) < 0;
            _showAdvancedOptions = rule.Target != RenameTarget.Name
                || rule.AppliesTo != RenameAppliesTo.All
                || rule.FileExtensions.Length > 0;
        }

        // ── Preview pipeline via IBatchRenameService ──

        internal Task QueuePreviewAsync()
        {
            if (_closed || _executing || _completed)
                return Task.CompletedTask;

            CancelCtsSafe(_previewCts);
            var cts = new CancellationTokenSource();
            _previewCts = cts;
            var token = cts.Token;
            var version = Interlocked.Increment(ref _previewVersion);

            if (_rename == null)
            {
                _plan = null;
                _previewing = false;
                _statusMessage = LocalizationText.Get("批量重命名服务不可用");
                _statusIsError = true;
                RequestRefresh();
                return Task.CompletedTask;
            }

            _plan = null;
            _previewing = true;
            _statusMessage = LocalizationText.Get("正在更新预览…");
            _statusIsError = false;
            RequestRefresh();

            var request = new BatchRenameRequest
            {
                Entries = _entries,
                Rules = _rules.ToArray(),
                Options = _options,
                ExcludedPaths = _excluded,
                ManualNames = _manualNames,
                CapturedAt = _capturedAt
            }.Snapshot();

            var task = RunPreviewCoreAsync(request, version, token);
            _inFlightPreviewTask = task;
            return task;
        }

        private async Task RunPreviewCoreAsync(BatchRenameRequest request, int version, CancellationToken token)
        {
            try
            {
                if (_previewDebounceMs > 0)
                    await Task.Delay(_previewDebounceMs, token).ConfigureAwait(false);

                var plan = await _rename!.GeneratePreviewAsync(request, token).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                    return;

                // Defense-in-depth safety check on every included target in the returned plan.
                foreach (var item in plan.Items)
                {
                    if (!item.IsIncluded || item.HasError)
                        continue;
                    var safetyError = ValidateSafeTargetName(item.DirectoryPath, item.NewName, item.NewPath);
                    if (safetyError != null)
                    {
                        item.HasError = true;
                        item.ErrorReason = safetyError;
                    }
                }

                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                RunOnUi(() =>
                {
                    try
                    {
                        if (_closed || token.IsCancellationRequested || version != Volatile.Read(ref _previewVersion) || _executing || _completed)
                            return;

                        var expanded = _rows.Where(r => r.IsExpanded)
                            .Select(r => r.Item.OriginalPath)
                            .ToHashSet(StringComparer.Ordinal);
                        _plan = plan;
                        _previewing = false;
                        _rows = plan.Items
                            .Select(i => new BatchRenamePreviewRow(i) { ShowDirectory = _multipleDirectories })
                            .ToList();
                        foreach (var row in _rows)
                            row.IsExpanded = expanded.Contains(row.Item.OriginalPath);

                        UpdateSteps();
                        UpdatePreviewStatus();
                        if (IsMounted) Invalidate();
                    }
                    finally
                    {
                        done.TrySetResult();
                    }
                });
                await done.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                RunOnUi(() =>
                {
                    try
                    {
                        if (_closed || version != Volatile.Read(ref _previewVersion))
                            return;
                        _previewing = false;
                        _plan = null;
                        _statusMessage = ex.Message;
                        _statusDetail = ex.Message;
                        _statusIsError = true;
                        if (IsMounted) Invalidate();
                    }
                    finally
                    {
                        done.TrySetResult();
                    }
                });
                await done.Task.ConfigureAwait(false);
            }
        }

        private void UpdatePreviewStatus()
        {
            if (_plan == null || _executing || _completed)
                return;

            var included = _plan.Items.Where(i => i.IsIncluded).ToArray();
            var changed = included.Count(i => i.IsChanged && !i.HasError && !i.HasConflict);
            var issues = included.Count(i => i.HasError || i.HasConflict);

            if (HasNumericErrors)
            {
                _statusMessage = _numericErrors.Values.First();
                _statusIsError = true;
            }
            else
            {
                _statusMessage = LocalizationText.Get("{0} 项 · {1} 项变化", included.Length, changed)
                    + (issues > 0 ? LocalizationText.Get(" · {0} 项问题", issues) : "");
                _statusIsError = issues > 0;
            }

            if (issues > 0)
            {
                var issueLines = included
                    .Where(i => i.HasError || i.HasConflict)
                    .Take(5)
                    .Select(i => $"{i.OriginalName}：{i.ErrorReason}");
                _statusDetail = string.Join(Environment.NewLine, issueLines);
            }
            else if (!_statusIsError)
            {
                _statusDetail = "";
            }
        }

        private void UpdateSteps()
        {
            if (_stepIndex > _rules.Count)
                _stepIndex = 0;
            var step = _stepIndex - 1;
            foreach (var row in _rows)
                row.UpdateSteps(_rules, _selectedRuleIndex, step);
        }

        // ── Execution pipeline via BatchRenameOperationService / IBatchRenameService ──

        internal Task<BatchRenameResult?> ExecuteAsync()
        {
            if (_closed || _executing || _previewing || _undoing)
                return Task.FromResult<BatchRenameResult?>(null);

            if (_editingRowPath is { } path && CommitInlineRowEdit(path))
                return Task.FromResult<BatchRenameResult?>(null);

            if (!FeatureAccess.TryUse(PremiumFeature.BatchRename))
            {
                _statusMessage = LocalizationText.Get("access.required", FeatureAccess.FeatureName(PremiumFeature.BatchRename));
                _statusIsError = true;
                RequestRefresh();
                return Task.FromResult<BatchRenameResult?>(null);
            }

            if (!_completed && (_plan?.CanExecute != true || HasNumericErrors))
                return Task.FromResult<BatchRenameResult?>(null);

            if (_operation == null && _rename == null)
            {
                _statusMessage = LocalizationText.Get("批量重命名服务不可用");
                _statusDetail = _statusMessage;
                _statusIsError = true;
                RequestRefresh();
                return Task.FromResult<BatchRenameResult?>(null);
            }

            var targets = _completed ? _pendingItems.ToList() : _plan!.Items.ToList();
            if (targets.Count == 0)
            {
                CancelOrStop();
                return Task.FromResult<BatchRenameResult?>(null);
            }

            // Final defense-in-depth validation on all included items before touching disk.
            foreach (var item in targets.Where(i => i.IsIncluded))
            {
                if (item.HasError || item.HasConflict)
                {
                    _statusMessage = item.ErrorReason;
                    _statusDetail = $"{item.OriginalName}：{item.ErrorReason}";
                    _statusIsError = true;
                    RequestRefresh();
                    return Task.FromResult<BatchRenameResult?>(null);
                }
                if (!item.IsChanged)
                    continue;
                if (!IsBatchRenameTarget(item.Entry ?? new FileSystemEntry { FullPath = item.OriginalPath, Name = item.OriginalName }))
                {
                    _statusMessage = LocalizationText.Get("请选择可重命名的本地文件或文件夹");
                    _statusDetail = _statusMessage;
                    _statusIsError = true;
                    RequestRefresh();
                    return Task.FromResult<BatchRenameResult?>(null);
                }
                var invalid = ValidateSafeTargetName(item.DirectoryPath, item.NewName, item.NewPath);
                if (invalid != null)
                {
                    item.HasError = true;
                    item.ErrorReason = invalid;
                    _statusMessage = invalid;
                    _statusDetail = $"{item.OriginalName}：{invalid}";
                    _statusIsError = true;
                    RequestRefresh();
                    return Task.FromResult<BatchRenameResult?>(null);
                }
            }

            _executing = true;
            CancelCtsSafe(_previewCts);
            _executeCts = new CancellationTokenSource();
            var token = _executeCts.Token;
            var historyId = _historyId;
            _progressPercent = 0;
            _statusMessage = LocalizationText.Get("正在重命名…");
            _statusDetail = "";
            _statusIsError = false;
            foreach (var row in _rows) row.IsEditable = false;
            RequestRefresh();

            var task = ExecuteCoreAsync(targets, historyId, token);
            _inFlightExecuteTask = task;
            return task;
        }

        private async Task<BatchRenameResult?> ExecuteCoreAsync(
            List<BatchRenamePreviewItem> targets,
            Guid? historyId,
            CancellationToken token)
        {
            var acceptingProgress = true;
            var progress = new Progress<BatchRenameProgress>(update =>
            {
                if (!acceptingProgress) return;
                RunOnUi(() =>
                {
                    if (!acceptingProgress || _closed || !_executing) return;
                    _progressPercent = update.Percent;
                    _statusMessage = LocalizationText.Get("已处理 {0}/{1}", update.CompletedCount, update.TotalCount);
                    if (IsMounted) Invalidate();
                });
            });

            BatchRenameResult? result = null;
            Exception? error = null;
            var cancelledBeforeStart = false;

            try
            {
                if (_operation != null)
                {
                    result = await _operation.ExecuteAsync(targets, token, historyId, progress).ConfigureAwait(false);
                }
                else
                {
                    result = await _rename!.ExecuteAsync(targets, progress, token).ConfigureAwait(false);
                    if (_history != null && result.SuccessfulItems.Count > 0)
                        result.HistoryBatchId = await _history.RecordBatchRenameAsync(result.SuccessfulItems, historyId).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                cancelledBeforeStart = true;
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                acceptingProgress = false;
            }

            var uiDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shouldRefreshView = false;

            RunOnUi(() =>
            {
                try
                {
                    _executing = false;
                    _progressPercent = 0;

                    if (result != null)
                    {
                        _lastResult = result;
                        _historyId = result.HistoryBatchId ?? _historyId;
                        foreach (var item in result.SuccessfulItems)
                            _successfulPaths.Add(item.OriginalPath);

                        _pendingItems = targets
                            .Where(i => i.IsIncluded && i.IsChanged && !i.HasError && !i.HasConflict && !_successfulPaths.Contains(i.OriginalPath))
                            .ToList();
                        _pendingPaths.Clear();
                        _pendingPaths.UnionWith(_pendingItems.Select(i => i.OriginalPath));

                        var failures = result.FailedItems.ToDictionary(i => i.OriginalPath, i => i.ExecutionError, StringComparer.Ordinal);
                        _failedPaths.Clear();
                        _failedPaths.UnionWith(failures.Keys);
                        _completed = true;

                        foreach (var row in _rows)
                        {
                            row.IsEditable = false;
                            row.ExecutionError = failures.GetValueOrDefault(row.Item.OriginalPath) ?? "";
                            row.StatusText = _successfulPaths.Contains(row.Item.OriginalPath)
                                ? LocalizationText.Get("已重命名")
                                : _failedPaths.Contains(row.Item.OriginalPath)
                                    ? LocalizationText.Get("失败：{0}", row.ExecutionError)
                                    : _pendingPaths.Contains(row.Item.OriginalPath)
                                        ? LocalizationText.Get("已停止")
                                        : row.Item.Status;
                        }

                        _statusMessage = LocalizationText.Get("成功 {0} 项", _successfulPaths.Count)
                            + (_pendingItems.Count > 0 ? LocalizationText.Get(" · 未完成 {0} 项", _pendingItems.Count) : "")
                            + (result.Warnings.Count > 0 ? LocalizationText.Get(" · {0} 项同步提示", result.Warnings.Count) : "");
                        _statusDetail = string.Join(Environment.NewLine, result.Errors.Concat(result.Warnings));
                        _statusIsError = result.FailedCount > 0 || result.Errors.Count > 0;
                        shouldRefreshView = _successfulPaths.Count > 0;
                    }
                    else if (cancelledBeforeStart)
                    {
                        _statusMessage = LocalizationText.Get("已停止，尚未开始重命名");
                        _statusDetail = "";
                        _statusIsError = false;
                        foreach (var row in _rows) row.IsEditable = true;
                    }
                    else if (error != null)
                    {
                        _statusMessage = error.Message;
                        _statusDetail = error.Message;
                        _statusIsError = true;
                        foreach (var row in _rows) row.IsEditable = !_completed;
                    }

                    if (IsMounted) Invalidate();
                }
                finally
                {
                    uiDone.TrySetResult();
                }
            });

            await uiDone.Task.ConfigureAwait(false);

            if (shouldRefreshView)
            {
                _onCompleted?.Invoke();
                if (_fileList != null)
                {
                    try { await _fileList.RefreshAsync().ConfigureAwait(false); }
                    catch { }
                }
            }

            return result;
        }

        // ── Shared Undo pipeline via IFileOperationHistoryService ──

        internal async Task<bool> UndoAsync()
        {
            if (_historyId is not { } id || _history == null || _executing || _undoing)
                return false;

            _undoing = true;
            RequestRefresh();

            bool undone;
            string? undoError = null;
            try
            {
                undone = await _history.UndoBatchAsync(id).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                undone = false;
                undoError = ex.Message;
            }

            var uiDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RunOnUi(() =>
            {
                try
                {
                    _undoing = false;
                    if (undone)
                    {
                        _historyId = null;
                        _pendingItems.Clear();
                        _pendingPaths.Clear();
                        _statusMessage = LocalizationText.Get("已撤销本次重命名");
                        _statusDetail = "";
                        _statusIsError = false;
                        foreach (var row in _rows.Where(r => _successfulPaths.Contains(r.Item.OriginalPath)))
                            row.StatusText = LocalizationText.Get("已恢复原名");
                    }
                    else
                    {
                        _statusMessage = undoError ?? LocalizationText.Get("部分项目未能恢复，请检查原名称是否被占用");
                        _statusDetail = _statusMessage;
                        _statusIsError = true;
                    }
                    if (IsMounted) Invalidate();
                }
                finally
                {
                    uiDone.TrySetResult();
                }
            });
            await uiDone.Task.ConfigureAwait(false);

            if (undone)
            {
                _onCompleted?.Invoke();
                if (_fileList != null)
                {
                    try { await _fileList.RefreshAsync().ConfigureAwait(false); }
                    catch { }
                }
            }

            return undone;
        }

        // ── Presets ──

        private void LoadPresets()
        {
            _savedPresets.Clear();
            if (_settings?.Get(PresetsSettingKey) is string json)
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize(json, AppJsonContext.Default.ListBatchRenamePreset);
                    if (loaded != null) _savedPresets.AddRange(loaded);
                }
                catch (JsonException) { }
            }
        }

        private static IEnumerable<BatchRenamePreset> BuiltInPresets()
        {
            yield return new BatchRenamePreset
            {
                Name = "照片日期编号",
                Rules = [new BatchRenameRule { Type = BatchRenameRuleType.Template, TemplateText = "照片_{taken:yyyyMMdd}_{n:000}" }],
                Options = new BatchRenameOptions { Sort = RenameSort.PhotoTaken }
            };
            yield return new BatchRenamePreset
            {
                Name = "项目编号",
                Rules = [new BatchRenameRule { Type = BatchRenameRuleType.Template, TemplateText = "项目_{n:000}" }]
            };
            yield return new BatchRenamePreset
            {
                Name = "清理下载名称",
                Rules = [new BatchRenameRule { Type = BatchRenameRuleType.Cleanup }]
            };
        }

        private static bool TemplateHas(BatchRenameRule rule, params string[] names)
            => Regex.Matches(rule.TemplateText, @"\{([^{}:]+)(?::[^{}]*)?\}", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))
                .Any(match => names.Contains(match.Groups[1].Value));

        // Blur, submit and the confirm button may all fire for the same editor.
        private bool CommitInlineRowEdit(string path)
        {
            if (_closed || _executing || _completed || _editingRowPath != path) return false;
            var row = _rows.FirstOrDefault(r => r.Item.OriginalPath == path);
            if (row == null || row.NewName == _editingRowDraft)
            {
                CancelInlineRowEdit();
                return false;
            }
            SetManualName(path, _editingRowDraft);
            return true;
        }

        private void CancelInlineRowEdit()
        {
            _editingRowPath = null;
            _editingRowDraft = "";
            RequestRefresh();
        }

        private void RequestRefresh()
        {
            if (!IsMounted) return;
            RunOnUi(() =>
            {
                if (IsMounted) Invalidate();
            });
        }

        private void RunOnUi(Action action)
        {
            if (_postToUi != null)
            {
                _postToUi(action);
                return;
            }
            if (Dispatcher.UIThread.CheckAccess())
                action();
            else
                Dispatcher.UIThread.Post(action);
        }

        private static void CancelCtsSafe(CancellationTokenSource? cts)
        {
            if (cts == null) return;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void CloseDropdown()
        {
            if (_openDropdownId == null) return;
            _openDropdownId = null;
            RequestRefresh();
        }

        // ── UI Build ──

        protected override Node Build()
        {
            var dark = ThemeStylesheet.IsDark;
            var editable = !_executing && !_completed && !_closed;
            _activeDropdownSpec = null;

            var root = new Div
            {
                Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;overflow:hidden;gap:10px;padding-top:10px;box-sizing:border-box;"
            };
            root.Attributes["data-role"] = "batch-rename-dialog";

            // 1. Top presets & sort bar
            root.Children.Add(BuildTopOptionsBar(editable));

            if (_showSavePresetRow && editable)
                root.Children.Add(BuildSavePresetBar());

            // 2. Main 3-pane workbench: Rules | Rule Editor | Preview
            var body = new Div
            {
                Style = "display:flex;flex-direction:row;flex:1;min-height:0;min-width:0;gap:12px;padding:2px 16px;overflow:hidden;"
            };
            body.Attributes["data-role"] = "batch-rename-body";
            body.Children.Add(BuildRulesPane(editable));
            body.Children.Add(BuildEditorPane(editable));
            body.Children.Add(BuildPreviewPane(editable, dark));
            root.Children.Add(body);

            // 3. Progress bar (executing) & error/warning detail banner
            if (_executing)
            {
                var pct = Math.Clamp(_progressPercent, 0, 100);
                var track = new Div
                {
                    Style = "height:3px;margin:0 16px;border-radius:2px;background:var(--dialog-divider);overflow:hidden;flex-shrink:0;"
                };
                track.Children.Add(new Div
                {
                    Style = $"height:100%;width:{pct:0.#}%;background:var(--accent);border-radius:2px;"
                });
                root.Children.Add(track);
            }

            if (!string.IsNullOrWhiteSpace(_statusDetail))
            {
                var bannerBg = _statusIsError
                    ? (dark ? "rgba(248,113,113,0.12)" : "rgba(229,38,54,0.08)")
                    : (dark ? "rgba(251,191,36,0.12)" : "rgba(217,119,6,0.08)");
                var bannerFg = _statusIsError ? "var(--danger)" : "var(--text-secondary)";
                var detailBox = new Div
                {
                    Style = $"margin:0 16px;padding:6px 10px;border-radius:8px;background:{bannerBg};max-height:68px;overflow-y:auto;flex-shrink:0;"
                };
                var detailSpan = new Span(_statusDetail)
                {
                    Style = $"font-size:11.5px;color:{bannerFg};line-height:1.4;white-space:pre-wrap;word-break:break-word;"
                };
                detailSpan.Attributes["data-role"] = "batch-rename-detail";
                detailBox.Children.Add(detailSpan);
                root.Children.Add(detailBox);
            }

            // 4. Footer bar
            root.Children.Add(BuildFooterBar());

            // 5. Floating dropdown menu overlay (fixed above modal card to prevent overflow clipping)
            if (_activeDropdownSpec is { } activeDropdown)
                AddOpenDropdownOverlay(root, activeDropdown, dark);
            else if (_openDropdownId != null)
                _openDropdownId = null;

            AwModalHost.RegisterComponentContent(this, root, _keyboardScope);
            if (_keyboardScope != null)
            {
                _keyboardScope.IsSubmenuOpen = () => _openDropdownId != null;
                _keyboardScope.SubmenuRootRef = _openDropdownId != null ? _activeDropdownMenuRef : null;
            }
            return root;
        }

        private Div BuildTopOptionsBar(bool editable)
        {
            var bar = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:10px;padding:0 16px;flex-shrink:0;flex-wrap:wrap;"
            };

            // Preset compact dropdown (matching BatchRenameDialog.axaml PresetCombo)
            var presetRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-wrap:wrap;min-width:0;" };
            var presetLabel = LocalizationText.Get("ui.439");
            var presetPlaceholder = LocalizationText.Get("ui.440");
            presetRow.Children.Add(new Span(presetLabel) { Style = "font-size:12px;color:var(--text-primary);flex-shrink:0;" });

            var presetOptions = AllPresets
                .Select(preset =>
                {
                    var captured = preset;
                    var isSelected = string.Equals(_selectedPresetName, preset.Name, StringComparison.Ordinal);
                    return new DropdownOption(preset.Name, preset.Name, isSelected, () => ApplyPreset(captured));
                })
                .ToArray();
            var hasPreset = !string.IsNullOrEmpty(_selectedPresetName)
                && presetOptions.Any(o => o.IsSelected);

            presetRow.Children.Add(BuildCompactDropdown(
                id: "preset",
                options: presetOptions,
                displayText: hasPreset ? _selectedPresetName! : presetPlaceholder,
                isPlaceholder: !hasPreset,
                enabled: editable,
                ariaLabel: presetLabel,
                dataRole: "batch-preset-dropdown",
                widthCss: "width:210px;min-width:160px;",
                minPopupWidth: 210f,
                alignRight: false));

            if (_settings != null)
            {
                presetRow.Children.Add(ActionButton(
                    LocalizationText.Get("ui.657"),
                    () =>
                    {
                        _openDropdownId = null;
                        _showSavePresetRow = !_showSavePresetRow;
                        _savePresetDraft = "";
                        RequestRefresh();
                    },
                    "secondary",
                    compact: true,
                    iconPath: AppIcons.Save,
                    iconSize: 12,
                    title: LocalizationText.Get("ui.441"),
                    enabled: editable));
            }
            bar.Children.Add(presetRow);

            // Sort selector
            var sortRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-wrap:wrap;min-width:0;" };
            sortRow.Children.Add(new Span("排序") { Style = "font-size:12px;color:var(--text-muted);flex-shrink:0;" });
            var sortBar = GlobalControls.SegmentedBar(
                [
                    (RenameSort.Input, "输入", null, "按选择顺序"),
                    (RenameSort.Name, "名称", null, "按名称自然排序"),
                    (RenameSort.Created, "创建", null, "按创建时间排序"),
                    (RenameSort.Modified, "修改", null, "按修改时间排序"),
                    (RenameSort.PhotoTaken, "拍摄", null, "按拍摄时间排序")
                ],
                _options.Sort == RenameSort.Manual ? RenameSort.Input : _options.Sort,
                s => { if (editable) SetSort(s); },
                containerClass: "segmented-control");
            if (!editable)
                AppendStyle(sortBar, "opacity:0.6;pointer-events:none;");
            sortRow.Children.Add(sortBar);

            sortRow.Children.Add(ActionButton(
                _options.Descending ? "降序" : "升序",
                () => SetSort(_options.Sort, !_options.Descending),
                "ghost",
                compact: true,
                enabled: editable && _options.Sort is not (RenameSort.Input or RenameSort.Manual)));
            bar.Children.Add(sortRow);

            return bar;
        }

        private Div BuildSavePresetBar()
        {
            var wrap = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:8px;padding:6px 16px;flex-shrink:0;"
            };
            var group = new Div
            {
                Class = "settings-group",
                Style = "flex:1;display:flex;flex-direction:row;align-items:center;padding:4px 10px;gap:8px;"
            };
            group.Children.Add(new global::AwAUI.UI.Input
            {
                InputType = "text",
                Value = _savePresetDraft,
                Placeholder = LocalizationText.Get("预设名称"),
                Style = "flex:1;height:26px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12.5px;caret-color:var(--input-caret);",
                OnInput = e => _savePresetDraft = e.Value ?? "",
                OnSubmit = e =>
                {
                    var text = e.Value ?? _savePresetDraft;
                    if (!string.IsNullOrWhiteSpace(text))
                        SavePreset(text);
                }
            });
            group.Children.Add(ActionButton("取消", () => { _showSavePresetRow = false; RequestRefresh(); }, "ghost", compact: true));
            group.Children.Add(ActionButton("保存", () => SavePreset(_savePresetDraft), "primary", compact: true));
            wrap.Children.Add(group);
            return wrap;
        }

        private Div BuildRulesPane(bool editable)
        {
            var pane = new Div
            {
                Class = "settings-group",
                Style = "width:186px;flex:0 1 186px;min-width:152px;display:flex;flex-direction:column;min-height:0;overflow:hidden;"
            };
            pane.Attributes["data-role"] = "batch-rules-pane";

            // Header
            var header = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:8px 10px;border-bottom:1px solid var(--dialog-divider);flex-shrink:0;"
            };
            header.Children.Add(new Span("规则") { Style = "font-size:12px;font-weight:600;color:var(--text-secondary);" });
            var actions = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:2px;" };
            actions.Children.Add(ActionButton(null, () => AddRule(), "ghost", iconPath: AppIcons.Plus, iconSize: 13, title: "添加规则", isIconOnly: true, enabled: editable));
            actions.Children.Add(ActionButton(null, DuplicateSelectedRule, "ghost", iconPath: AppIcons.Copy, iconSize: 13, title: "复制规则", isIconOnly: true, enabled: editable));
            actions.Children.Add(ActionButton(null, RemoveSelectedRule, "ghost", iconPath: AppIcons.Delete, iconSize: 13, title: "删除规则", isIconOnly: true, enabled: editable));
            header.Children.Add(actions);
            pane.Children.Add(header);

            // Rules list
            _ruleRowRefs.Clear();
            var list = new Div
            {
                TabIndex = -1,
                Style = "flex:1;min-height:0;overflow-y:auto;overflow-x:hidden;display:flex;flex-direction:column;padding:6px;gap:4px;"
            };
            list.Attributes["role"] = "listbox";
            list.Attributes["aria-label"] = "规则";
            list.Attributes["data-role"] = "batch-rule-list";
            for (var i = 0; i < _rules.Count; i++)
            {
                var idx = i;
                var rule = _rules[idx];
                var isSelected = idx == _selectedRuleIndex;
                var rowBg = isSelected ? "var(--interaction-selected)" : "transparent";
                var rowRef = new Ref<Element>();
                _ruleRowRefs.Add(rowRef);
                var row = new Div
                {
                    Ref = rowRef,
                    TabIndex = 0,
                    Style = $"display:flex;flex-direction:row;align-items:center;gap:6px;padding:6px 8px;border-radius:7px;background:{rowBg};cursor:pointer;flex-shrink:0;",
                    OnClick = _ => SelectRule(idx),
                    OnKeyDown = ke => HandleRuleRowKeyDown(ke, idx)
                };
                row.Attributes["role"] = "option";
                row.Attributes["aria-selected"] = isSelected ? "true" : "false";
                row.Attributes["aria-label"] = $"规则 {idx + 1}：{rule.Label}";
                row.Attributes["data-role"] = "batch-rule-row";
                row.Attributes["data-rule-index"] = idx.ToString(CultureInfo.InvariantCulture);
                row.Attributes["data-modal-activate"] = "true";

                var check = BuildCheckbox(rule.IsEnabled, editable, () => ToggleRuleEnabled(idx), "启用规则");
                row.Children.Add(check);

                var labelColor = rule.IsEnabled ? "var(--text-primary)" : "var(--text-muted)";
                row.Children.Add(new Span($"{idx + 1}. {rule.Label}")
                {
                    Style = $"flex:1;font-size:12px;color:{labelColor};overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                list.Children.Add(row);
            }
            pane.Children.Add(list);

            // Reorder footer
            var footer = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:4px;padding:6px 8px;border-top:1px solid var(--dialog-divider);flex-shrink:0;"
            };
            footer.Children.Add(ActionButton(null, () => MoveSelectedRule(-1), "ghost", iconPath: AppIcons.ChevronUp, iconSize: 13, title: "上移规则", isIconOnly: true, enabled: editable && _selectedRuleIndex > 0));
            footer.Children.Add(ActionButton(null, () => MoveSelectedRule(1), "ghost", iconPath: AppIcons.ChevronDown, iconSize: 13, title: "下移规则", isIconOnly: true, enabled: editable && _selectedRuleIndex < _rules.Count - 1));
            pane.Children.Add(footer);

            if (IsMounted && _pendingRuleFocusIndex >= 0)
            {
                var focusIndex = _pendingRuleFocusIndex;
                _pendingRuleFocusIndex = -1;
                ScheduleRuleRowFocus(focusIndex);
            }

            return pane;
        }

        private Div BuildEditorPane(bool editable)
        {
            var pane = new Div
            {
                Class = "settings-group",
                Style = "width:280px;flex:0 1 280px;min-width:224px;display:flex;flex-direction:column;min-height:0;overflow:hidden;"
            };
            pane.Attributes["data-role"] = "batch-editor-pane";
            if (_rules.Count == 0)
                return pane;

            var scroll = new Div
            {
                Style = "flex:1;min-height:0;overflow-y:auto;overflow-x:hidden;display:flex;flex-direction:column;"
            };
            scroll.Attributes["data-role"] = "batch-editor-scroll";

            var fields = new Div
            {
                Style = "display:flex;flex-direction:column;flex-shrink:0;padding:4px 0;"
            };

            var rule = SelectedRule;

            // Rule Type compact dropdown (matching BatchRenameDialog.axaml.cs Field("规则", type))
            var ruleTypeOptions = Enum.GetValues<BatchRenameRuleType>()
                .Select(t => (t, new BatchRenameRule { Type = t }.Label))
                .ToArray();
            fields.Children.Add(EditorDropdownRow(
                "rule-type",
                "规则",
                ruleTypeOptions,
                rule.Type,
                SetSelectedRuleType,
                editable,
                dataRole: "batch-rule-type-dropdown"));

            // Rule-specific fields
            switch (rule.Type)
            {
                case BatchRenameRuleType.FindReplace:
                    fields.Children.Add(EditorTextRow("查找", "原文本或正则", rule.FindText, v => MutateSelectedRule(r => r.FindText = v), editable, "batch-find-input"));
                    fields.Children.Add(EditorTextRow("替换为", "新文本", rule.ReplaceText, v => MutateSelectedRule(r => r.ReplaceText = v), editable, "batch-replace-input"));
                    fields.Children.Add(EditorCheckRow("useRegex", "正则表达式", rule.UseRegex, v => MutateSelectedRule(r => r.UseRegex = v), editable));
                    fields.Children.Add(EditorCheckRow("caseSensitive", "区分大小写", rule.CaseSensitive, v => MutateSelectedRule(r => r.CaseSensitive = v), editable));
                    fields.Children.Add(EditorNumberRow("matchOccurrence", "匹配序号", rule.MatchOccurrence, -1, 100000, v => MutateSelectedRule(r => r.MatchOccurrence = v), editable, "0 为全部，1 为第一处，-1 为最后一处"));
                    break;

                case BatchRenameRuleType.AddPrefix:
                    fields.Children.Add(EditorTextRow("前缀", "添加到名称前", rule.PrefixText, v => MutateSelectedRule(r => r.PrefixText = v), editable, "batch-prefix-input"));
                    break;

                case BatchRenameRuleType.AddSuffix:
                    fields.Children.Add(EditorTextRow("后缀", "添加到名称后", rule.SuffixText, v => MutateSelectedRule(r => r.SuffixText = v), editable, "batch-suffix-input"));
                    break;

                case BatchRenameRuleType.InsertText:
                    fields.Children.Add(EditorTextRow("文本", "要插入的文本", rule.Text, v => MutateSelectedRule(r => r.Text = v), editable));
                    AddPlacementFields(fields, rule, includeSeparator: false, editable);
                    break;

                case BatchRenameRuleType.RemoveText:
                    fields.Children.Add(EditorNumberRow("removePosition", "起始位置", rule.Position, 0, 100000, v => MutateSelectedRule(r => r.Position = v), editable, "从 0 开始，按完整字符计算"));
                    fields.Children.Add(EditorNumberRow("removeLength", "删除字符", rule.RemoveLength, 0, 100000, v => MutateSelectedRule(r => r.RemoveLength = v), editable));
                    break;

                case BatchRenameRuleType.Template:
                    fields.Children.Add(EditorTextRow("名称模板", "{name}_{n:000}", rule.TemplateText, v => MutateSelectedRule(r => r.TemplateText = v), editable, "batch-template-input"));
                    var tokenRow = new Div
                    {
                        Style = "padding:6px 10px;border-bottom:1px solid var(--dialog-divider);display:flex;flex-direction:row;flex-wrap:wrap;gap:4px;"
                    };
                    foreach (var (lbl, tok) in new[] { ("名称", "{name}"), ("目录", "{parent}"), ("编号", "{n}"), ("拍摄日期", "{taken:yyyyMMdd}"), ("修改日期", "{modified:yyyyMMdd}") })
                    {
                        var capturedTok = tok;
                        tokenRow.Children.Add(ActionButton(lbl, () => MutateSelectedRule(r => r.TemplateText += capturedTok), "ghost", compact: true, enabled: editable));
                    }
                    fields.Children.Add(tokenRow);
                    if (TemplateHas(rule, "n", "编号"))
                        AddSequenceFields(fields, rule, editable);
                    if (TemplateHas(rule, "date", "日期", "taken", "拍摄日期", "created", "创建日期", "modified", "修改日期"))
                        AddDateFields(fields, rule, editable);
                    break;

                case BatchRenameRuleType.Sequence:
                    AddSequenceFields(fields, rule, editable);
                    AddPlacementFields(fields, rule, includeSeparator: true, editable);
                    break;

                case BatchRenameRuleType.Date:
                    AddDateFields(fields, rule, editable);
                    AddPlacementFields(fields, rule, includeSeparator: true, editable);
                    break;

                case BatchRenameRuleType.CaseConversion:
                    fields.Children.Add(EditorDropdownRow(
                        "case-mode",
                        "转换",
                        [
                            (CaseConversionMode.Uppercase, "大写"),
                            (CaseConversionMode.Lowercase, "小写"),
                            (CaseConversionMode.TitleCase, "单词首字母大写")
                        ],
                        rule.CaseMode,
                        mode => MutateSelectedRule(r => r.CaseMode = mode),
                        editable,
                        dataRole: "batch-case-mode-dropdown"));
                    break;

                case BatchRenameRuleType.Cleanup:
                    fields.Children.Add(EditorCheckRow("trimWhitespace", "去首尾空白", rule.TrimWhitespace, v => MutateSelectedRule(r => r.TrimWhitespace = v), editable));
                    fields.Children.Add(EditorCheckRow("collapseWhitespace", "合并空格", rule.CollapseWhitespace, v => MutateSelectedRule(r => r.CollapseWhitespace = v), editable));
                    fields.Children.Add(EditorCheckRow("normalizeSeparators", "统一分隔符", rule.NormalizeSeparators, v => MutateSelectedRule(r => r.NormalizeSeparators = v), editable));
                    if (rule.NormalizeSeparators)
                        fields.Children.Add(EditorTextRow("分隔符", "_", rule.Separator, v => MutateSelectedRule(r => r.Separator = v), editable));
                    break;

                case BatchRenameRuleType.Extension:
                    fields.Children.Add(EditorTextRow("扩展名", "留空移除扩展名", rule.ExtensionText, v => MutateSelectedRule(r => r.ExtensionText = v), editable));
                    break;
            }

            // Advanced section toggle
            void ToggleAdvanced()
            {
                _showAdvancedOptions = !_showAdvancedOptions;
                RequestRefresh();
            }
            var advToggle = new Div
            {
                TabIndex = 0,
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:8px 10px;cursor:pointer;",
                OnClick = _ => ToggleAdvanced(),
                OnKeyDown = ke =>
                {
                    if (ke == null || ke.DefaultPrevented || ke.IsPropagationStopped) return;
                    if (ke.Modifiers != AwKeyModifiers.None || (!IsSpaceKey(ke) && !IsEnterKey(ke))) return;
                    ke.PreventDefault();
                    ke.StopPropagation();
                    ToggleAdvanced();
                }
            };
            advToggle.Attributes["role"] = "button";
            advToggle.Attributes["aria-label"] = "更多选项";
            advToggle.Attributes["aria-expanded"] = _showAdvancedOptions ? "true" : "false";
            advToggle.Attributes["data-modal-activate"] = "true";
            advToggle.Attributes["data-role"] = "batch-advanced-toggle";
            advToggle.Children.Add(new Span("更多选项") { Style = "font-size:12px;color:var(--text-secondary);font-weight:500;" });
            advToggle.Children.Add(FluentIcon.Create(_showAdvancedOptions ? AppIcons.ChevronUp : AppIcons.ChevronDown, 12, ThemeStylesheet.IsDark ? "#9CA3AF" : "#6B7280"));
            fields.Children.Add(advToggle);

            if (_showAdvancedOptions)
            {
                if (rule.Type != BatchRenameRuleType.Extension)
                {
                    fields.Children.Add(EditorDropdownRow(
                        "target",
                        "作用部分",
                        [
                            (RenameTarget.Name, "名称"),
                            (RenameTarget.Extension, "扩展名"),
                            (RenameTarget.FullName, "完整文件名")
                        ],
                        rule.Target,
                        t => MutateSelectedRule(r => r.Target = t),
                        editable,
                        dataRole: "batch-target-dropdown"));
                }
                fields.Children.Add(EditorDropdownRow(
                    "applies-to",
                    "项目类型",
                    [
                        (RenameAppliesTo.All, "文件与文件夹"),
                        (RenameAppliesTo.Files, "仅文件"),
                        (RenameAppliesTo.Folders, "仅文件夹")
                    ],
                    rule.AppliesTo,
                    a => MutateSelectedRule(r => r.AppliesTo = a),
                    editable,
                    dataRole: "batch-applies-to-dropdown"));
                fields.Children.Add(EditorTextRow("文件类型", "如 jpg,png", rule.FileExtensions, v => MutateSelectedRule(r => r.FileExtensions = v), editable));
            }

            scroll.Children.Add(fields);
            pane.Children.Add(scroll);
            return pane;
        }

        private void AddSequenceFields(Div pane, BatchRenameRule rule, bool editable)
        {
            pane.Children.Add(EditorNumberRow("seqStart", "起始编号", rule.SequenceStart, 0, int.MaxValue, v => MutateSelectedRule(r => r.SequenceStart = v), editable));
            pane.Children.Add(EditorNumberRow("seqStep", "步长", rule.SequenceStep, 1, 10000, v => MutateSelectedRule(r => r.SequenceStep = v), editable));
            if (rule.Type != BatchRenameRuleType.Template || rule.TemplateText.Contains("{n}") || rule.TemplateText.Contains("{编号}"))
                pane.Children.Add(EditorNumberRow("seqPadding", "位数", rule.SequencePadding, 0, 12, v => MutateSelectedRule(r => r.SequencePadding = v), editable));
            if (_multipleDirectories || _options.RestartPerDirectory)
            {
                pane.Children.Add(EditorDropdownRow(
                    "seq-restart",
                    "编号范围",
                    [
                        (false, "整批连续"),
                        (true, "按目录重新开始")
                    ],
                    _options.RestartPerDirectory,
                    v =>
                    {
                        _selectedPresetName = null;
                        _options.RestartPerDirectory = v;
                        _ = QueuePreviewAsync();
                    },
                    editable,
                    dataRole: "batch-seq-restart-dropdown"));
            }
        }

        private void AddDateFields(Div pane, BatchRenameRule rule, bool editable)
        {
            if (rule.Type != BatchRenameRuleType.Template || TemplateHas(rule, "date", "日期"))
            {
                pane.Children.Add(EditorDropdownRow(
                    "date-source",
                    "日期来源",
                    [
                        (RenameDateSource.Current, "当前时间"),
                        (RenameDateSource.Created, "创建时间"),
                        (RenameDateSource.Modified, "修改时间"),
                        (RenameDateSource.PhotoTaken, "拍摄时间")
                    ],
                    rule.DateSource,
                    src => MutateSelectedRule(r => r.DateSource = src),
                    editable,
                    dataRole: "batch-date-source-dropdown"));
            }

            var needsFormat = rule.Type != BatchRenameRuleType.Template
                || new[] { "date", "日期", "taken", "拍摄日期", "created", "创建日期", "modified", "修改日期" }
                    .Any(field => rule.TemplateText.Contains("{" + field + "}", StringComparison.Ordinal));
            if (needsFormat)
            {
                const string customKey = "__custom__";
                var fmtChoices = DateFormatChoices
                    .Select(choice => (choice, choice))
                    .Append((customKey, "自定义…"))
                    .ToArray();
                var activeFmt = _customDateFormatMode || Array.IndexOf(DateFormatChoices, rule.DateFormat) < 0
                    ? customKey
                    : rule.DateFormat;

                pane.Children.Add(EditorDropdownRow(
                    "date-format",
                    "日期格式",
                    fmtChoices,
                    activeFmt,
                    selected =>
                    {
                        if (string.Equals(selected, customKey, StringComparison.Ordinal))
                        {
                            _customDateFormatMode = true;
                            RequestRefresh();
                        }
                        else
                        {
                            _customDateFormatMode = false;
                            MutateSelectedRule(r => r.DateFormat = selected);
                        }
                    },
                    editable,
                    dataRole: "batch-date-format-dropdown"));

                if (_customDateFormatMode)
                    pane.Children.Add(EditorTextRow("自定义格式", "yyyy-MM-dd", rule.DateFormat, v => MutateSelectedRule(r => r.DateFormat = v), editable));
            }

            if ((rule.DateSource == RenameDateSource.PhotoTaken && (rule.Type != BatchRenameRuleType.Template || TemplateHas(rule, "date", "日期")))
                || (rule.Type == BatchRenameRuleType.Template && TemplateHas(rule, "taken", "拍摄日期")))
            {
                pane.Children.Add(EditorCheckRow("fallbackToModified", "缺失时用修改时间", rule.FallbackToModified, v => MutateSelectedRule(r => r.FallbackToModified = v), editable));
            }
        }

        private void AddPlacementFields(Div pane, BatchRenameRule rule, bool includeSeparator, bool editable)
        {
            pane.Children.Add(EditorDropdownRow(
                "placement",
                "放置位置",
                [
                    (RenamePosition.Before, "名称之前"),
                    (RenamePosition.After, "名称之后"),
                    (RenamePosition.AtPosition, "指定位置")
                ],
                rule.Placement,
                p => MutateSelectedRule(r => r.Placement = p),
                editable,
                dataRole: "batch-placement-dropdown"));
            if (rule.Placement == RenamePosition.AtPosition)
                pane.Children.Add(EditorNumberRow("insertPos", "字符位置", rule.Position, 0, 100000, v => MutateSelectedRule(r => r.Position = v), editable, "从 0 开始"));
            if (includeSeparator)
                pane.Children.Add(EditorTextRow("分隔符", "_", rule.Separator, v => MutateSelectedRule(r => r.Separator = v), editable));
        }

        private Div BuildPreviewPane(bool editable, bool dark)
        {
            var pane = new Div
            {
                Style = "flex:1 1 260px;min-width:200px;display:flex;flex-direction:column;min-height:0;gap:6px;overflow:hidden;"
            };
            pane.Attributes["data-role"] = "batch-preview-pane";

            // Filter & Step compact dropdowns (matching BatchRenameDialog.axaml FilterCombo + StepCombo)
            var toolbar = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap;flex-shrink:0;"
            };

            var filterLabels = new[]
            {
                LocalizationText.Get("ui.461"),
                LocalizationText.Get("ui.462"),
                LocalizationText.Get("ui.463"),
                LocalizationText.Get("ui.464"),
                LocalizationText.Get("ui.465")
            };
            var clampedFilter = Math.Clamp(_filterIndex, 0, filterLabels.Length - 1);
            var filterOptions = filterLabels
                .Select((lbl, idx) =>
                {
                    var captured = idx;
                    return new DropdownOption(
                        idx.ToString(CultureInfo.InvariantCulture),
                        lbl,
                        idx == clampedFilter,
                        () => { _filterIndex = captured; RequestRefresh(); });
                })
                .ToArray();

            toolbar.Children.Add(BuildCompactDropdown(
                id: "preview-filter",
                options: filterOptions,
                displayText: filterLabels[clampedFilter],
                isPlaceholder: false,
                enabled: !_closed,
                ariaLabel: "筛选项目",
                dataRole: "batch-filter-dropdown",
                widthCss: "min-width:130px;",
                minPopupWidth: 130f,
                alignRight: false));

            // StepCombo is ALWAYS visible (single rule and multi-rule) with "最终结果" + step-by-step entries
            var stepOptions = new List<DropdownOption>(_rules.Count + 1);
            var clampedStep = Math.Clamp(_stepIndex, 0, _rules.Count);
            var finalLabel = LocalizationText.Get("最终结果");
            stepOptions.Add(new DropdownOption(
                "0",
                finalLabel,
                clampedStep == 0,
                () =>
                {
                    _stepIndex = 0;
                    UpdateSteps();
                    RequestRefresh();
                }));
            for (var i = 0; i < _rules.Count; i++)
            {
                var stepNum = i + 1;
                var label = $"第 {stepNum} 步 · {_rules[i].Label}";
                stepOptions.Add(new DropdownOption(
                    stepNum.ToString(CultureInfo.InvariantCulture),
                    label,
                    clampedStep == stepNum,
                    () =>
                    {
                        _stepIndex = stepNum;
                        UpdateSteps();
                        RequestRefresh();
                    }));
            }

            toolbar.Children.Add(BuildCompactDropdown(
                id: "preview-step",
                options: stepOptions,
                displayText: stepOptions[clampedStep].Label,
                isPlaceholder: false,
                enabled: !_closed,
                ariaLabel: LocalizationText.Get("ui.467"),
                dataRole: "batch-step-dropdown",
                widthCss: "min-width:130px;max-width:240px;",
                minPopupWidth: 160f,
                alignRight: true,
                tooltip: LocalizationText.Get("ui.466")));

            pane.Children.Add(toolbar);

            // Preview card
            var card = new Div
            {
                Class = "settings-group",
                Style = "flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;overflow:hidden;"
            };

            // Column headers
            var colHeader = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:8px;padding:6px 10px;border-bottom:1px solid var(--dialog-divider);font-size:11px;color:var(--text-muted);flex-shrink:0;"
            };
            colHeader.Children.Add(new Div { Style = "width:16px;flex-shrink:0;" });
            colHeader.Children.Add(new Span(LocalizationText.Get("ui.468")) { Style = "flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
            var nameHeading = new Span(clampedStep > 0
                ? LocalizationText.Get("第 {0} 步结果", clampedStep)
                : LocalizationText.Get("ui.469"))
            {
                Style = "flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            };
            nameHeading.Attributes["data-role"] = "batch-preview-name-heading";
            colHeader.Children.Add(nameHeading);
            colHeader.Children.Add(new Span(LocalizationText.Get("ui.470")) { Style = "width:80px;text-align:right;flex-shrink:0;" });
            colHeader.Children.Add(new Div { Style = "width:24px;flex-shrink:0;" });
            card.Children.Add(colHeader);

            // Filtered rows
            var filtered = _rows.Where(row => _filterIndex switch
            {
                1 => row.Item.IsChanged,
                2 => row.Item.HasConflict,
                3 => _completed && _failedPaths.Contains(row.Item.OriginalPath),
                4 => row.HasIssue,
                _ => true
            }).ToList();

            var list = new Div
            {
                Style = "flex:1;min-height:0;overflow-y:auto;overflow-x:hidden;display:flex;flex-direction:column;"
            };
            list.Attributes["data-role"] = "batch-preview-list";
            if (filtered.Count == 0)
            {
                list.Children.Add(new Span(_previewing ? "正在计算预览…" : "没有符合筛选条件的项目")
                {
                    Style = "padding:24px;text-align:center;font-size:12px;color:var(--text-muted);"
                });
            }
            else
            {
                var visibleCount = _showAllPreviewRows ? filtered.Count : Math.Min(filtered.Count, DefaultPreviewRowCap);
                for (var i = 0; i < visibleCount; i++)
                    list.Children.Add(BuildPreviewRow(filtered[i], editable, dark, isLast: i == visibleCount - 1 && visibleCount == filtered.Count));

                if (visibleCount < filtered.Count)
                {
                    var moreRow = new Div
                    {
                        Style = "padding:8px 10px;display:flex;flex-direction:row;align-items:center;justify-content:center;gap:8px;flex-shrink:0;"
                    };
                    moreRow.Children.Add(new Span($"已显示前 {visibleCount} 项，共 {filtered.Count} 项") { Style = "font-size:11.5px;color:var(--text-muted);" });
                    moreRow.Children.Add(ActionButton("显示全部", () => { _showAllPreviewRows = true; RequestRefresh(); }, "ghost", compact: true));
                    list.Children.Add(moreRow);
                }
            }
            card.Children.Add(list);
            pane.Children.Add(card);

            // Conflict & photo-sort-fallback helper actions
            var includedItems = _plan?.Items.Where(i => i.IsIncluded).ToArray() ?? [];
            var hasConflicts = !_completed && includedItems.Any(i => i.HasConflict);
            var showPhotoFallback = !_completed
                && _options.Sort == RenameSort.PhotoTaken
                && (_options.PhotoSortFallbackToModified || includedItems.Any(i => i.ErrorReason == "缺少用于排序的拍摄时间"));

            if (hasConflicts || showPhotoFallback)
            {
                var helperBar = new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-wrap:wrap;flex-shrink:0;"
                };
                if (hasConflicts)
                {
                    helperBar.Children.Add(ActionButton("排除冲突项", ExcludeConflicts, "ghost", compact: true, enabled: editable));
                    helperBar.Children.Add(ActionButton("自动编号解决冲突", ResolveConflicts, "ghost", compact: true, enabled: editable));
                }
                if (showPhotoFallback)
                {
                    helperBar.Children.Add(BuildLabeledCheckbox(
                        "photoSortFallback",
                        LocalizationText.Get("ui.477"),
                        _options.PhotoSortFallbackToModified,
                        editable,
                        v =>
                        {
                            _selectedPresetName = null;
                            _options.PhotoSortFallbackToModified = v;
                            _ = QueuePreviewAsync();
                        }));
                }
                pane.Children.Add(helperBar);
            }

            return pane;
        }

        private Div BuildPreviewRow(BatchRenamePreviewRow row, bool editable, bool dark, bool isLast)
        {
            var border = isLast ? "" : "border-bottom:1px solid var(--dialog-divider);";
            var container = new Div { Style = $"display:flex;flex-direction:column;flex-shrink:0;{border}" };
            container.Attributes["data-role"] = "batch-preview-row";
            container.Attributes["data-path"] = row.Item.OriginalPath;

            var main = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:8px;padding:6px 10px;min-height:32px;"
            };

            // Include checkbox
            main.Children.Add(BuildCheckbox(row.IsIncluded, editable && row.IsEditable, () => SetRowIncluded(row.Item.OriginalPath, !row.IsIncluded), "包含此项"));

            // Original name (matching old RenameDiffText Before=DisplayedName After=OriginalName)
            var origCol = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:row;align-items:center;gap:5px;overflow:hidden;" };
            origCol.Children.Add(FluentIcon.Create(row.Item.SourceIsDirectory ? AppIcons.Folder : AppIcons.NewFile, 13, dark ? "#9CA3AF" : "#6B7280"));
            var origDiffWrap = new Div { Style = "flex:1;min-width:0;overflow:hidden;" };
            origDiffWrap.Attributes["title"] = row.OriginalName;
            origDiffWrap.Attributes["data-role"] = "batch-preview-original";
            origDiffWrap.Children.Add(BuildDiffText(row.DisplayedName, row.OriginalName, muted: !row.IsIncluded));
            origCol.Children.Add(origDiffWrap);
            main.Children.Add(origCol);

            // New name (diff or inline manual input)
            var isEditingThis = editable && string.Equals(_editingRowPath, row.Item.OriginalPath, StringComparison.Ordinal);
            var newCol = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:row;align-items:center;gap:4px;overflow:hidden;" };
            if (isEditingThis)
            {
                var input = new global::AwAUI.UI.Input
                {
                    InputType = "text",
                    Ref = _rowEditorRef,
                    Value = _editingRowDraft,
                    Style = "flex:1;height:24px;padding:0 6px;border-radius:5px;border:1px solid var(--accent);outline:none;background:var(--surface-elevated);color:var(--text-primary);font-size:12px;caret-color:var(--input-caret);",
                    OnInput = e =>
                    {
                        if (_editingRowPath == row.Item.OriginalPath) _editingRowDraft = e.Value ?? "";
                    },
                    OnSubmit = e =>
                    {
                        if (_editingRowPath != row.Item.OriginalPath) return;
                        _editingRowDraft = e.Value ?? _editingRowDraft;
                        CommitInlineRowEdit(row.Item.OriginalPath);
                    },
                    OnBlur = _ => CommitInlineRowEdit(row.Item.OriginalPath)
                };
                newCol.Children.Add(input);
                if (_focusRowEditor && IsMounted)
                {
                    _focusRowEditor = false;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsMounted || _closed || _editingRowPath != row.Item.OriginalPath) return;
                        if (_rowEditorRef.Current is InputElement editor && editor.Focus())
                            editor.SelectAll();
                    }, DispatcherPriority.Loaded);
                }
                newCol.Children.Add(ActionButton("确定", () => CommitInlineRowEdit(row.Item.OriginalPath), "primary", compact: true));
            }
            else
            {
                var diffWrap = new Div
                {
                    Style = "flex:1;min-width:0;overflow:hidden;cursor:pointer;",
                    OnClick = editable && row.IsEditable ? _ =>
                    {
                        _stepIndex = 0;
                        if (_editingRowPath is { } previous) CommitInlineRowEdit(previous);
                        _focusRowEditor = true;
                        _editingRowPath = row.Item.OriginalPath;
                        _editingRowDraft = row.NewName;
                        RequestRefresh();
                    } : null
                };
                diffWrap.Attributes["title"] = editable ? $"{row.DisplayedName}（点击手动修改）" : row.DisplayedName;
                diffWrap.Attributes["data-role"] = "batch-preview-new";
                diffWrap.Children.Add(BuildDiffText(row.OriginalName, row.DisplayedName, muted: !row.IsIncluded));
                newCol.Children.Add(diffWrap);

                if (row.IsManual && editable)
                {
                    newCol.Children.Add(ActionButton(null, () => ResetManualName(row.Item.OriginalPath), "ghost", iconPath: AppIcons.ArrowUndo, iconSize: 11, title: "恢复规则结果", isIconOnly: true));
                }
            }
            main.Children.Add(newCol);

            // Status + expand toggle
            var statusColor = row.HasIssue ? "var(--danger)" : "var(--text-muted)";
            var statusSpan = new Span(row.StatusText)
            {
                Style = $"width:80px;text-align:right;font-size:11px;color:{statusColor};overflow:hidden;text-overflow:ellipsis;white-space:nowrap;flex-shrink:0;"
            };
            statusSpan.Attributes["title"] = row.StatusText;
            main.Children.Add(statusSpan);

            main.Children.Add(ActionButton(
                null,
                () => { row.IsExpanded = !row.IsExpanded; RequestRefresh(); },
                "ghost",
                iconPath: row.IsExpanded ? AppIcons.ChevronUp : AppIcons.ChevronDown,
                iconSize: 11,
                title: "展开步骤详情",
                isIconOnly: true));

            container.Children.Add(main);

            if (row.ShowDirectory)
            {
                container.Children.Add(new Span(row.DirectoryPath)
                {
                    Style = "padding:0 10px 4px 36px;font-size:10.5px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
            }

            if (row.IsExpanded)
            {
                var details = new Div
                {
                    Style = "padding:4px 12px 8px 36px;display:flex;flex-direction:column;gap:3px;font-size:11px;color:var(--text-secondary);"
                };
                details.Children.Add(new Span($"目录：{row.DirectoryPath}") { Style = "color:var(--text-muted);word-break:break-all;" });
                foreach (var step in row.Steps)
                {
                    var stepLine = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;" };
                    stepLine.Children.Add(new Span($"{step.Number}. {step.Label}") { Style = "color:var(--text-muted);flex-shrink:0;" });
                    stepLine.Children.Add(BuildDiffText(step.Before, step.After));
                    if (!string.IsNullOrEmpty(step.State))
                        stepLine.Children.Add(new Span($"({step.State})") { Style = "color:var(--text-muted);flex-shrink:0;" });
                    details.Children.Add(stepLine);
                }
                container.Children.Add(details);
            }

            return container;
        }

        private Div BuildFooterBar()
        {
            var footer = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:10px;padding:10px 16px 14px 16px;border-top:1px solid var(--dialog-divider);flex-shrink:0;"
            };
            footer.Attributes["data-role"] = "batch-rename-footer";

            // Status button (left)
            var statusBtn = ActionButton(
                string.IsNullOrWhiteSpace(_statusMessage) ? " " : _statusMessage,
                () =>
                {
                    _filterIndex = _completed ? (_failedPaths.Count > 0 ? 3 : 0) : 4;
                    RequestRefresh();
                },
                "ghost",
                compact: true);
            statusBtn.Attributes["data-role"] = "batch-rename-status";
            AppendStyle(statusBtn, "flex:0 1 auto;min-width:0;max-width:520px;overflow:hidden;justify-content:flex-start;");
            if (statusBtn.Children.FirstOrDefault() is Span statusText)
                statusText.Style = "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;min-width:0;";
            if (_statusIsError)
                AppendStyle(statusBtn, "color:var(--danger);");
            footer.Children.Add(statusBtn);

            // Action buttons (right)
            var right = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;" };

            if (_historyId.HasValue && _history != null)
            {
                var undoBtn = ActionButton(
                    _undoing ? "正在撤销…" : LocalizationText.Get("ui.482"),
                    () => _ = UndoAsync(),
                    "ghost",
                    compact: true,
                    iconPath: AppIcons.ArrowUndo,
                    iconSize: 13,
                    enabled: CanUndo);
                undoBtn.Attributes["data-action"] = "undo";
                right.Children.Add(undoBtn);
            }

            var cancelLabel = _executing
                ? LocalizationText.Get("停止")
                : _completed
                    ? LocalizationText.Get("完成")
                    : LocalizationText.Get("取消");
            var cancelBtn = ActionButton(cancelLabel, CancelOrStop, "secondary", compact: true);
            cancelBtn.Attributes["data-action"] = "cancel";
            right.Children.Add(cancelBtn);

            if (!_completed || _pendingItems.Count > 0)
            {
                var changedCount = _plan?.Items.Count(i => i.IsIncluded && i.IsChanged && !i.HasError && !i.HasConflict) ?? 0;
                var applyLabel = _executing
                    ? LocalizationText.Get("正在重命名…")
                    : _completed
                        ? LocalizationText.Get("重试未完成项")
                        : LocalizationText.Get("重命名 {0} 项", changedCount);
                var applyBtn = ActionButton(applyLabel, () => _ = ExecuteAsync(), "primary", compact: true, enabled: CanApply);
                applyBtn.Attributes["data-action"] = "apply";
                if (!CanApply)
                    applyBtn.Attributes["aria-disabled"] = "true";
                right.Children.Add(applyBtn);
            }

            footer.Children.Add(right);
            return footer;
        }

        // ── Compact field helpers ──

        private static Div ActionButton(
            string? label,
            Action onClick,
            string variant = "secondary",
            bool compact = false,
            string? iconPath = null,
            float iconSize = 15,
            string? title = null,
            bool isIconOnly = false,
            bool enabled = true,
            string? extraClass = null)
        {
            var button = GlobalControls.Button(
                label, onClick, variant, compact, iconPath, iconSize, title, isIconOnly, enabled, extraClass);
            var accessibleLabel = title ?? label;
            if (!string.IsNullOrWhiteSpace(accessibleLabel))
                button.Attributes["aria-label"] = accessibleLabel;
            button.Attributes["role"] = "button";
            button.Attributes["aria-disabled"] = enabled ? "false" : "true";
            if (!enabled)
            {
                button.TabIndex = -1;
                return button;
            }

            button.TabIndex = 0;
            button.OnKeyDown ??= ke =>
            {
                if (ke == null || ke.DefaultPrevented || ke.IsPropagationStopped) return;
                if (ke.Modifiers != AwKeyModifiers.None || (!IsSpaceKey(ke) && !IsEnterKey(ke))) return;
                ke.PreventDefault();
                ke.StopPropagation();
                button.OnClick?.Invoke(null!);
            };
            return button;
        }

        private static bool IsSpaceKey(KeyEvent ke)
            => ke.Key is " " or "Space" or "Spacebar";

        private static bool IsEnterKey(KeyEvent ke)
            => string.Equals(ke.Key, "Enter", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ke.Key, "Return", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ke.Key, "NumpadEnter", StringComparison.OrdinalIgnoreCase);

        private static Div BuildCheckbox(bool isChecked, bool enabled, Action onToggle, string ariaLabel)
        {
            var box = new Div
            {
                TabIndex = enabled ? 0 : -1,
                Style = isChecked
                    ? "width:16px;height:16px;border-radius:4px;background:var(--input-caret);display:flex;align-items:center;justify-content:center;flex-shrink:0;cursor:pointer;"
                    : "width:16px;height:16px;border-radius:4px;background:var(--checkbox-surface);display:flex;align-items:center;justify-content:center;flex-shrink:0;cursor:pointer;",
                OnClick = enabled ? e => { e?.StopPropagation(); onToggle(); } : null,
                OnKeyDown = enabled ? ke =>
                {
                    if (ke == null || ke.DefaultPrevented || ke.IsPropagationStopped) return;
                    if (ke.Modifiers != AwKeyModifiers.None || (!IsSpaceKey(ke) && !IsEnterKey(ke))) return;
                    ke.PreventDefault();
                    ke.StopPropagation();
                    onToggle();
                } : null
            };
            box.Attributes["role"] = "checkbox";
            box.Attributes["aria-checked"] = isChecked ? "true" : "false";
            box.Attributes["aria-label"] = ariaLabel;
            box.Attributes["aria-disabled"] = enabled ? "false" : "true";
            box.Attributes["data-modal-activate"] = "true";
            if (!enabled)
                AppendStyle(box, "opacity:var(--interaction-disabled-opacity);pointer-events:none;cursor:default;");
            if (isChecked)
                box.Children.Add(FluentIcon.Create(AppIcons.Checkmark, 11, "#FFFFFF"));
            return box;
        }

        private static Div BuildLabeledCheckbox(string fieldKey, string label, bool isChecked, bool enabled, Action<bool> onChanged)
        {
            void Toggle()
            {
                if (!enabled) return;
                onChanged(!isChecked);
            }

            var wrap = new Div
            {
                Style = enabled
                    ? "display:inline-flex;flex-direction:row;align-items:center;gap:8px;cursor:pointer;outline:none;min-width:0;"
                    : "display:inline-flex;flex-direction:row;align-items:center;gap:8px;cursor:default;outline:none;min-width:0;opacity:var(--interaction-disabled-opacity);pointer-events:none;",
                OnClick = enabled ? e => { e?.StopPropagation(); Toggle(); } : null,
                OnKeyDown = enabled ? ke =>
                {
                    if (ke == null || ke.Modifiers != AwKeyModifiers.None) return;
                    if (IsSpaceKey(ke))
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        Toggle();
                    }
                } : null
            };
            if (enabled)
                wrap.TabIndex = 0;
            wrap.Attributes["role"] = "checkbox";
            wrap.Attributes["aria-checked"] = isChecked ? "true" : "false";
            wrap.Attributes["aria-label"] = label;
            wrap.Attributes["aria-disabled"] = enabled ? "false" : "true";
            wrap.Attributes["data-modal-activate"] = "true";
            wrap.Attributes["data-role"] = "batch-checkbox";
            wrap.Attributes["data-field"] = fieldKey;

            var box = new Div
            {
                Style = isChecked
                    ? "width:16px;height:16px;border-radius:4px;background:var(--input-caret);display:flex;align-items:center;justify-content:center;flex-shrink:0;"
                    : "width:16px;height:16px;border-radius:4px;background:var(--checkbox-surface);display:flex;align-items:center;justify-content:center;flex-shrink:0;"
            };
            if (isChecked)
                box.Children.Add(FluentIcon.Create(AppIcons.Checkmark, 11, "#FFFFFF"));

            wrap.Children.Add(box);
            wrap.Children.Add(new Span(label)
            {
                Style = "font-size:12px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            });
            return wrap;
        }

        private Div BuildCompactDropdown(
            string id,
            IReadOnlyList<DropdownOption> options,
            string displayText,
            bool isPlaceholder,
            bool enabled,
            string ariaLabel,
            string dataRole,
            string? widthCss = null,
            float minPopupWidth = 130f,
            bool alignRight = false,
            string? tooltip = null,
            bool inlineSurface = false)
        {
            var isOpen = string.Equals(_openDropdownId, id, StringComparison.Ordinal);
            if (isOpen && !enabled)
            {
                _openDropdownId = null;
                isOpen = false;
            }
            if (isOpen)
                _activeDropdownSpec = new OpenDropdownSpec(id, options, minPopupWidth, alignRight);

            if (!_dropdownTriggerRefs.TryGetValue(id, out var triggerRef))
            {
                triggerRef = new Ref<Element>();
                _dropdownTriggerRefs[id] = triggerRef;
            }

            var surfaceCss = inlineSurface
                ? "height:28px;min-height:28px;padding:0 4px 0 6px;border-radius:6px;background:transparent;box-shadow:none;"
                : "height:28px;min-height:28px;padding:0 8px 0 10px;border-radius:7px;background:var(--surface-elevated);box-shadow:var(--shadow-control);";
            var disabledCss = enabled ? "cursor:pointer;" : "cursor:default;opacity:var(--interaction-disabled-opacity);pointer-events:none;";

            var trigger = new Div
            {
                Ref = triggerRef,
                Style = $"{widthCss}{surfaceCss}{disabledCss}display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;box-sizing:border-box;outline:none;flex-shrink:0;",
                OnClick = enabled ? e =>
                {
                    e?.StopPropagation();
                    _openDropdownId = isOpen ? null : id;
                    RequestRefresh();
                } : null,
                OnKeyDown = enabled ? ke =>
                {
                    if (ke == null || ke.Modifiers != AwKeyModifiers.None) return;
                    if (ke.Key == "Escape" && isOpen)
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        CloseDropdown();
                        return;
                    }
                    if (IsSpaceKey(ke) || IsEnterKey(ke))
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        _openDropdownId = isOpen ? null : id;
                        RequestRefresh();
                        return;
                    }
                    if (ke.Key is "ArrowDown" or "ArrowUp")
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        if (!isOpen)
                        {
                            _openDropdownId = id;
                            RequestRefresh();
                        }
                        else if (options.Count > 0)
                        {
                            var curIdx = -1;
                            for (var i = 0; i < options.Count; i++)
                            {
                                if (options[i].IsSelected) { curIdx = i; break; }
                            }
                            var nextIdx = ke.Key == "ArrowDown"
                                ? Math.Min(options.Count - 1, curIdx + 1)
                                : Math.Max(0, curIdx <= 0 ? 0 : curIdx - 1);
                            options[nextIdx].OnSelect();
                            RequestRefresh();
                        }
                    }
                } : null
            };
            if (enabled)
                trigger.TabIndex = 0;
            trigger.Attributes["role"] = "combobox";
            trigger.Attributes["aria-haspopup"] = "listbox";
            trigger.Attributes["aria-expanded"] = isOpen ? "true" : "false";
            trigger.Attributes["aria-disabled"] = enabled ? "false" : "true";
            trigger.Attributes["aria-label"] = ariaLabel;
            trigger.Attributes["data-modal-activate"] = "true";
            trigger.Attributes["data-role"] = dataRole;
            trigger.Attributes["data-dropdown-id"] = id;
            if (!string.IsNullOrEmpty(tooltip))
                trigger.Attributes["title"] = tooltip;

            var labelColor = isPlaceholder ? "var(--text-muted)" : "var(--text-primary)";
            trigger.Children.Add(new Span(displayText)
            {
                Style = $"flex:1 1 0;min-width:0;font-size:12px;color:{labelColor};white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            });
            trigger.Children.Add(FluentIcon.CreatePathIcon(
                isOpen ? AppIcons.ChevronUp : AppIcons.ChevronDown,
                11,
                ThemeStylesheet.IsDark ? "#9CA3AF" : "#59606B"));
            return trigger;
        }

        private void AddOpenDropdownOverlay(Div root, OpenDropdownSpec spec, bool dark)
        {
            // Dismiss backdrop outside the dropdown popup
            var backdrop = new Div
            {
                Style = "position:fixed;inset:0;z-index:8600;background:transparent;outline:none;",
                OnClick = e =>
                {
                    e?.StopPropagation();
                    if (e != null)
                    {
                        foreach (var kv in _dropdownTriggerRefs)
                        {
                            if (GlobalControls.IsPointInElement(kv.Value.Current, e.Position))
                            {
                                _openDropdownId = string.Equals(_openDropdownId, kv.Key, StringComparison.Ordinal) ? null : kv.Key;
                                RequestRefresh();
                                return;
                            }
                        }
                    }
                    CloseDropdown();
                },
                OnKeyDown = ke =>
                {
                    if (ke?.Key == "Escape")
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        CloseDropdown();
                    }
                }
            };
            backdrop.Attributes["data-role"] = "batch-dropdown-backdrop";
            root.Children.Add(backdrop);

            var anchor = _dropdownTriggerRefs.TryGetValue(spec.Id, out var rf)
                ? (rf.Current?.GetBoundingClientRect() ?? default)
                : default;
            var vp = Root?.ViewportSize ?? default;
            var vpW = vp.Width > 1f ? vp.Width : 1280f;
            var vpH = vp.Height > 1f ? vp.Height : 800f;

            string posStyle;
            if (anchor.Width > 0.5f && anchor.Height > 0.5f)
            {
                var menuW = MathF.Max(spec.MinWidth, anchor.Width);
                var estH = Math.Min(260f, Math.Max(1, spec.Options.Count) * 28f + 10f);
                var openBelow = anchor.Bottom + 4f + estH <= vpH - 12f;
                var top = openBelow ? anchor.Bottom + 4f : MathF.Max(12f, anchor.Top - estH - 4f);
                var rawLeft = spec.AlignRight ? anchor.Right - menuW : anchor.Left;
                var left = Math.Clamp(rawLeft, 12f, MathF.Max(12f, vpW - menuW - 12f));
                posStyle = $"position:fixed;top:{top:0.#}px;left:{left:0.#}px;min-width:{menuW:0.#}px;max-width:300px;z-index:8601;";
            }
            else
            {
                var alignCss = spec.AlignRight ? "right:24px;" : "left:24px;";
                posStyle = $"position:fixed;top:48px;{alignCss}min-width:{spec.MinWidth:0.#}px;max-width:300px;z-index:8601;";
            }

            var menuInner = new Div
            {
                Ref = _activeDropdownMenuRef,
                Style = "position:relative;z-index:1;width:100%;max-height:260px;overflow-y:auto;overflow-x:hidden;padding:4px;display:flex;flex-direction:column;gap:1px;box-sizing:border-box;",
                OnClick = e => e?.StopPropagation()
            };
            menuInner.Attributes["role"] = "listbox";
            menuInner.Attributes["data-role"] = "batch-dropdown-menu";
            menuInner.Attributes["data-dropdown-id"] = spec.Id;

            var checkColor = dark ? "#8AB4FF" : "#2463D4";
            foreach (var opt in spec.Options)
            {
                var captured = opt;
                void Choose()
                {
                    _openDropdownId = null;
                    captured.OnSelect();
                    RequestRefresh();
                }

                var row = new Div
                {
                    TabIndex = 0,
                    Class = opt.IsSelected ? "plugin-select-option selected" : "plugin-select-option",
                    Style = $"height:26px;min-height:26px;padding:0 8px;border-radius:6px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;cursor:pointer;flex-shrink:0;outline:none;{(opt.IsSelected ? "background:var(--interaction-selected);font-weight:500;" : "font-weight:400;")}",
                    OnClick = e => { e?.StopPropagation(); Choose(); },
                    OnKeyDown = ke =>
                    {
                        if (ke == null || ke.Modifiers != AwKeyModifiers.None) return;
                        if (ke.Key == "Escape")
                        {
                            ke.PreventDefault();
                            ke.StopPropagation();
                            CloseDropdown();
                        }
                        else if (IsSpaceKey(ke) || IsEnterKey(ke))
                        {
                            ke.PreventDefault();
                            ke.StopPropagation();
                            Choose();
                        }
                    }
                };
                row.Attributes["role"] = "option";
                row.Attributes["aria-selected"] = opt.IsSelected ? "true" : "false";
                row.Attributes["data-modal-activate"] = "true";
                row.Attributes["data-role"] = "batch-dropdown-option";
                row.Attributes["data-dropdown-id"] = spec.Id;
                row.Attributes["data-option-key"] = opt.Key;
                if (!string.IsNullOrEmpty(opt.Tooltip))
                    row.Attributes["title"] = opt.Tooltip;

                row.Children.Add(new Span(opt.Label)
                {
                    Style = "font-size:12px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0;"
                });
                if (opt.IsSelected)
                    row.Children.Add(FluentIcon.Create(AppIcons.Checkmark, 12, checkColor));
                menuInner.Children.Add(row);
            }

            root.Children.Add(AwBackdropGlassSurface.CreatePopupHost(
                menuInner,
                posStyle,
                cornerRadius: 10f,
                isDarkOverride: dark));
        }

        private Div EditorDropdownRow<T>(
            string id,
            string label,
            IReadOnlyList<(T Value, string Label)> options,
            T active,
            Action<T> onSelect,
            bool editable,
            string? dataRole = null)
        {
            var row = new Div
            {
                Class = "settings-row",
                Style = "min-height:36px;padding:4px 10px;gap:8px;border-bottom:1px solid var(--dialog-divider);"
            };
            row.Children.Add(new Span(label) { Style = "width:74px;flex-shrink:0;font-size:12px;color:var(--text-primary);" });

            var activeLabel = options.FirstOrDefault(o => EqualityComparer<T>.Default.Equals(o.Value, active)).Label
                ?? options.FirstOrDefault().Label
                ?? "";
            var dropdownOptions = options
                .Select(o =>
                {
                    var captured = o.Value;
                    var isSelected = EqualityComparer<T>.Default.Equals(o.Value, active);
                    return new DropdownOption(
                        o.Value?.ToString() ?? o.Label,
                        o.Label,
                        isSelected,
                        () => { if (editable) onSelect(captured); });
                })
                .ToArray();

            var dropdown = BuildCompactDropdown(
                id: id,
                options: dropdownOptions,
                displayText: activeLabel,
                isPlaceholder: false,
                enabled: editable,
                ariaLabel: label,
                dataRole: dataRole ?? $"batch-dropdown-{id}",
                widthCss: "flex:1;min-width:0;",
                minPopupWidth: 168f,
                alignRight: false,
                inlineSurface: true);
            row.Children.Add(dropdown);
            return row;
        }

        private static Div EditorTextRow(string label, string placeholder, string value, Action<string> onChanged, bool editable, string? dataRole = null)
        {
            var row = new Div
            {
                Class = "settings-row",
                Style = "min-height:36px;padding:4px 10px;gap:8px;border-bottom:1px solid var(--dialog-divider);"
            };
            row.Children.Add(new Span(label) { Style = "width:74px;flex-shrink:0;font-size:12px;color:var(--text-primary);" });
            var input = new global::AwAUI.UI.Input
            {
                InputType = "text",
                Value = value,
                Placeholder = placeholder,
                Disabled = !editable,
                ReadOnly = !editable,
                Style = editable
                    ? "flex:1;height:26px;padding:0 4px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12px;text-align:right;caret-color:var(--input-caret);"
                    : "flex:1;height:26px;padding:0 4px;border:none;outline:none;background:transparent;color:var(--text-muted);font-size:12px;text-align:right;pointer-events:none;opacity:0.6;",
                OnInput = editable ? e => onChanged(e.Value ?? "") : null
            };
            input.Attributes["aria-label"] = label;
            if (dataRole != null)
                input.Attributes["data-role"] = dataRole;
            row.Children.Add(input);
            return row;
        }

        private Div EditorNumberRow(string key, string label, int currentValue, int min, int max, Action<int> onValidValue, bool editable, string? tip = null)
        {
            var text = _numericDrafts.TryGetValue(key, out var draft)
                ? draft
                : currentValue.ToString(CultureInfo.InvariantCulture);
            var hasErr = _numericErrors.ContainsKey(key);
            var iconColor = ThemeStylesheet.IsDark ? "#9CA3AF" : "#59606B";

            void StepBy(int delta)
            {
                if (!editable) return;
                var baseVal = Math.Clamp(currentValue, min, max);
                var next = (int)Math.Clamp((long)baseVal + delta, min, max);
                _numericDrafts.Remove(key);
                _numericErrors.Remove(key);
                if (next != currentValue)
                    onValidValue(next);
                else
                {
                    UpdatePreviewStatus();
                    RequestRefresh();
                }
            }

            var row = new Div
            {
                Class = "settings-row",
                Style = "min-height:36px;padding:4px 10px;gap:8px;border-bottom:1px solid var(--dialog-divider);"
            };
            row.Attributes["data-role"] = "batch-number-row";
            row.Attributes["data-field"] = key;

            var lbl = new Span(label) { Style = "width:74px;flex-shrink:0;font-size:12px;color:var(--text-primary);" };
            if (tip != null) lbl.Attributes["title"] = tip;
            row.Children.Add(lbl);

            var borderColor = hasErr ? "var(--danger)" : "var(--border-color)";
            var surfaceOpacity = editable ? "" : "opacity:var(--interaction-disabled-opacity);pointer-events:none;";
            var surface = new Div
            {
                Style = $"flex:1;min-width:0;height:28px;min-height:28px;border-radius:4px;border:1px solid {borderColor};background:transparent;display:flex;flex-direction:row;align-items:stretch;overflow:hidden;box-sizing:border-box;{surfaceOpacity}"
            };
            if (tip != null) surface.Attributes["title"] = tip;

            var input = new global::AwAUI.UI.Input
            {
                InputType = "text",
                Value = text,
                Disabled = !editable,
                ReadOnly = !editable,
                Style = editable
                    ? $"flex:1;min-width:0;height:26px;padding:0 6px;border:none;outline:none;background:transparent;color:{(hasErr ? "var(--danger)" : "var(--text-primary)")};font-size:12px;text-align:center;caret-color:var(--input-caret);"
                    : "flex:1;min-width:0;height:26px;padding:0 6px;border:none;outline:none;background:transparent;color:var(--text-muted);font-size:12px;text-align:center;pointer-events:none;",
                OnInput = editable ? e =>
                {
                    var raw = e.Value ?? "";
                    _numericDrafts[key] = raw;
                    if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                        && parsed >= min && parsed <= max)
                    {
                        _numericErrors.Remove(key);
                        onValidValue(parsed);
                    }
                    else
                    {
                        _numericErrors[key] = $"{label}需要 {min}–{max} 范围内的整数";
                        UpdatePreviewStatus();
                        RequestRefresh();
                    }
                } : null,
                OnKeyDown = editable ? ke =>
                {
                    if (ke == null || ke.Modifiers != AwKeyModifiers.None) return;
                    if (ke.Key == "ArrowUp")
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        StepBy(1);
                    }
                    else if (ke.Key == "ArrowDown")
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        StepBy(-1);
                    }
                } : null
            };
            input.Attributes["aria-label"] = label;
            input.Attributes["aria-valuemin"] = min.ToString(CultureInfo.InvariantCulture);
            input.Attributes["aria-valuemax"] = max.ToString(CultureInfo.InvariantCulture);
            input.Attributes["aria-valuenow"] = currentValue.ToString(CultureInfo.InvariantCulture);
            input.Attributes["aria-invalid"] = hasErr ? "true" : "false";
            input.Attributes["aria-disabled"] = editable ? "false" : "true";
            input.Attributes["data-role"] = "batch-number-input";
            input.Attributes["data-field"] = key;
            if (tip != null) input.Attributes["title"] = tip;
            surface.Children.Add(input);

            var canInc = editable && (hasErr || currentValue < max);
            var canDec = editable && (hasErr || currentValue > min);

            var spinnerPanel = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:stretch;flex-shrink:0;"
            };

            var incBtn = new Div
            {
                Class = canInc ? "btn ghost compact" : "btn ghost compact disabled",
                Style = $"width:24px;min-width:24px;height:26px;min-height:26px;padding:0;border-radius:0;display:flex;align-items:center;justify-content:center;flex-shrink:0;{(canInc ? "cursor:pointer;" : "opacity:0.4;pointer-events:none;cursor:default;")}",
                OnClick = canInc ? e => { e?.StopPropagation(); StepBy(1); } : null
            };
            incBtn.Attributes["role"] = "button";
            incBtn.Attributes["aria-label"] = "增加";
            incBtn.Attributes["aria-disabled"] = canInc ? "false" : "true";
            incBtn.Attributes["title"] = "增加";
            incBtn.Attributes["data-role"] = "batch-number-inc";
            incBtn.Attributes["data-field"] = key;
            incBtn.Children.Add(FluentIcon.CreatePathIcon(AppIcons.ChevronUp, 11, iconColor));
            spinnerPanel.Children.Add(incBtn);

            var decBtn = new Div
            {
                Class = canDec ? "btn ghost compact" : "btn ghost compact disabled",
                Style = $"width:24px;min-width:24px;height:26px;min-height:26px;padding:0;border-radius:0;display:flex;align-items:center;justify-content:center;flex-shrink:0;{(canDec ? "cursor:pointer;" : "opacity:0.4;pointer-events:none;cursor:default;")}",
                OnClick = canDec ? e => { e?.StopPropagation(); StepBy(-1); } : null
            };
            decBtn.Attributes["role"] = "button";
            decBtn.Attributes["aria-label"] = "减少";
            decBtn.Attributes["aria-disabled"] = canDec ? "false" : "true";
            decBtn.Attributes["title"] = "减少";
            decBtn.Attributes["data-role"] = "batch-number-dec";
            decBtn.Attributes["data-field"] = key;
            decBtn.Children.Add(FluentIcon.CreatePathIcon(AppIcons.ChevronDown, 11, iconColor));
            spinnerPanel.Children.Add(decBtn);

            surface.Children.Add(spinnerPanel);
            row.Children.Add(surface);
            return row;
        }

        private static Div EditorCheckRow(string fieldKey, string label, bool isChecked, Action<bool> onChanged, bool editable)
        {
            var row = new Div
            {
                Class = "settings-row",
                Style = "min-height:36px;padding:4px 10px;gap:8px;border-bottom:1px solid var(--dialog-divider);"
            };
            row.Children.Add(new Div { Style = "width:74px;flex-shrink:0;" });
            var right = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:row;align-items:center;" };
            right.Children.Add(BuildLabeledCheckbox(fieldKey, label, isChecked, editable, onChanged));
            row.Children.Add(right);
            return row;
        }

        /// <summary>
        /// Matches <c>Controls/RenameDiffText.cs</c>: displays <paramref name="after"/> with only the
        /// differing middle segment emphasized in bold blue accent (<c>var(--accent)</c>) and no background pill.
        /// </summary>
        private static Node BuildDiffText(string before, string after, bool muted = false)
        {
            before ??= "";
            after ??= "";
            var normalColor = muted ? "var(--text-muted)" : "var(--text-primary)";

            var prefix = 0;
            var suffix = 0;
            var minLen = Math.Min(before.Length, after.Length);
            while (prefix < minLen && before[prefix] == after[prefix]) prefix++;
            while (suffix < minLen - prefix && before[^(suffix + 1)] == after[^(suffix + 1)]) suffix++;

            var beforeBoundaries = StringInfo.ParseCombiningCharacters(before);
            var afterBoundaries = StringInfo.ParseCombiningCharacters(after);
            static bool IsBoundary(int[] boundaries, int position, int length) =>
                position == length || Array.BinarySearch(boundaries, position) >= 0;
            while (prefix > 0 && (!IsBoundary(beforeBoundaries, prefix, before.Length)
                || !IsBoundary(afterBoundaries, prefix, after.Length)))
                prefix--;
            while (suffix > 0 && (!IsBoundary(beforeBoundaries, before.Length - suffix, before.Length)
                || !IsBoundary(afterBoundaries, after.Length - suffix, after.Length)))
                suffix--;

            var diffLen = after.Length - prefix - suffix;
            if (diffLen <= 0)
            {
                return new Span(after)
                {
                    Style = $"font-size:12px;color:{normalColor};white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                };
            }

            var commonPre = after[..prefix];
            var diffPart = after.Substring(prefix, diffLen);
            var commonSuf = suffix > 0 ? after[^suffix..] : "";

            var line = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;flex-wrap:nowrap;overflow:hidden;font-size:12px;gap:0;white-space:nowrap;"
            };
            if (commonPre.Length > 0)
                line.Children.Add(new Span(commonPre) { Style = $"color:{normalColor};" });

            var diffSpan = new Span(diffPart)
            {
                Style = "color:var(--accent);font-weight:600;"
            };
            diffSpan.Attributes["data-role"] = "batch-diff-accent";
            line.Children.Add(diffSpan);

            if (commonSuf.Length > 0)
                line.Children.Add(new Span(commonSuf) { Style = $"color:{normalColor};" });
            return line;
        }

        private static void AppendStyle(Div el, string extra)
        {
            if (string.IsNullOrEmpty(extra)) return;
            var current = el.Style.Text;
            el.Style = string.IsNullOrEmpty(current)
                ? extra
                : $"{current.TrimEnd(';')};{extra}";
        }
    }
}
