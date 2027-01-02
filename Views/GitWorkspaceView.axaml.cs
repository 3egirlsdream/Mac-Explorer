using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AvaloniaKey = Avalonia.Input.Key;
using AvaloniaKeyEventArgs = Avalonia.Input.KeyEventArgs;
using AvaloniaKeyModifiers = Avalonia.Input.KeyModifiers;
using AwAUI.UI;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;
using AwPhysicalKey = global::AwAUI.Platform.PhysicalKey;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Full 3-pane Git Workspace view matching Views/GitWorkspaceView.axaml &amp; Assets/GitWorkspaceStyles.axaml 1:1:
/// 244px Repositories pane (count + Refresh/PullAll/Add + search + 全部/有变更/待同步 filter pills) |
/// 316px Changes/History pane (Pull/Push/Refresh/Folder/Terminal + Staged/Unstaged with hover stage/discard + docked commit box) |
/// * Diff preview pane powered by AwA.Arc.DiffEditor.
/// </summary>
public sealed class GitWorkspaceView : global::AwAUI.UI.Component
{
    private const string SheetName = "macexplorer.git-workspace";
    private static bool _stylesRegistered;

    private readonly IServiceProvider _services;
    private readonly string _currentPath;
    private readonly Ref<Element> _commitInputWrapRef = new();
    public Action? OnAddRepositoryRequest { get; set; }
    public Action<GitWorkspaceView?>? OnBind { get; set; }
    public Func<string, Task>? OpenDirectory { get; set; }
    private IGitWorkspaceService? _workspace;
    private IGitStatusService? _statusService;
    private IApplicationLauncherService? _launcher;
    private IShortcutService? _shortcuts;
    private IClipboardService? _clipboard;
    private Action? _changedHandler;
    private Task _lastActionTask = Task.CompletedTask;

    private readonly Guid _ownerId = Guid.NewGuid();
    private readonly object _lifecycleSync = new();
    private bool _isViewMounted;
    private bool _isActive;
    private long _mountGeneration;
    private long _contextGeneration;
    private long _busyOwnerId;
    private long _nextBusyOpId;
    private CancellationTokenSource? _activeDiscardCts;

    private List<GitRepositorySummary> _repos = [];
    private string? _selectedRoot;
    private string _repoSearch = "";
    private string _repoFilter = "all"; // "all" | "dirty" | "sync"
    private string _activeTab = "changes"; // "changes" | "history"
    private bool _stagedExpanded = true;
    private bool _unstagedExpanded = true;
    private bool _sideBySide = true;
    private bool _loaded;
    private bool _discardConfirmationPending;
    private string? _statusMessage;
    private bool _statusIsError;

    private bool IsBusy => Volatile.Read(ref _busyOwnerId) != 0;

    private bool IsViewMounted
    {
        get
        {
            lock (_lifecycleSync)
                return _isViewMounted;
        }
    }

    public bool IsActive
    {
        get
        {
            lock (_lifecycleSync)
                return _isViewMounted && _isActive;
        }
    }

    private string _commitMessage = "";
    private string? _selectedChangePath;
    private bool _selectedChangeStaged;
    private string _selectedChangeStatus = "M";
    private string _diffTitle = "";
    private string _diffPath = "";
    private string _diffOriginal = "";
    private string _diffModified = "";
    private string _diffLanguage = "plaintext";
    private int _diffAdded;
    private int _diffRemoved;
    private bool _hasDiff;

    private List<GitCommit> _commits = [];
    private bool _historyHasMore;
    private string? _fileHistoryPath;
    private string? _selectedCommitId;
    private GitCommit? _selectedCommit;
    private bool _hasCommitBanner;
    private List<GitCommitFile> _commitFiles = [];
    private string? _selectedCommitFilePath;
    private int _diffRequestVersion;

    private IReadOnlyList<ContextMenuEntry>? _contextMenuItems;
    private float _contextMenuX;
    private float _contextMenuY;

    static GitWorkspaceView()
    {
        EnsureStyles();
    }

    internal static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate("""
.git-pane {
  background: var(--workspace-content-bg);
  display: flex;
  flex-direction: column;
  min-height: 0;
  overflow: hidden;
}
.git-pane-header {
  padding: 12px 12px 10px 12px;
  border-bottom: 1px solid var(--workspace-divider);
  display: flex;
  flex-direction: column;
  gap: 8px;
  flex-shrink: 0;
}
.git-search-box {
  height: 28px;
  padding: 0 8px;
  border-radius: 7px;
  background: var(--surface-muted);
  box-shadow: var(--shadow-settings);
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 6px;
}
.git-filter-track {
  display: flex;
  flex-direction: row;
  align-items: center;
  padding: 2px;
  gap: 2px;
  border-radius: 7px;
  background: var(--view-mode-bg);
}
.git-filter-btn {
  flex: 1;
  height: 22px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  padding: 0 6px;
  border-radius: 5px;
  font-size: 11.5px;
  color: var(--text-secondary);
  cursor: pointer;
  white-space: nowrap;
  transition: background-color 120ms ease, color 120ms ease;
}
.git-filter-btn:hover {
  color: var(--text-primary);
}
.git-filter-btn.active {
  background: var(--view-mode-selected);
  color: var(--text-primary);
  box-shadow: var(--shadow-pill-active);
  font-weight: 500;
}
.git-repo-row {
  padding: 8px 10px;
  margin-bottom: 2px;
  border-radius: 8px;
  display: flex;
  flex-direction: column;
  gap: 4px;
  cursor: pointer;
  transition: background-color 110ms ease;
}
.git-repo-row:hover {
  background: var(--interaction-hover);
}
.git-repo-row.selected {
  background: var(--interaction-selected);
}
.git-count-badge {
  min-width: 18px;
  height: 18px;
  padding: 0 6px;
  border-radius: 999px;
  background: var(--git-warning-bg);
  color: var(--warning);
  font-size: 10px;
  font-weight: 600;
  display: inline-flex;
  align-items: center;
  justify-content: center;
}
.git-count-badge.conflict {
  background: var(--git-danger-bg);
  color: var(--danger);
}
.git-file-row {
  min-height: 30px;
  padding: 3px 6px;
  margin-bottom: 1px;
  border-radius: 7px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 7px;
  cursor: pointer;
  transition: background-color 110ms ease;
}
.git-file-row:hover {
  background: var(--interaction-hover);
}
.git-file-row.selected {
  background: var(--interaction-selected);
}
.git-row-actions {
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 2px;
  opacity: 0;
  transition: opacity 100ms ease;
  flex-shrink: 0;
}
.git-file-row:hover .git-row-actions,
.git-file-row.selected .git-row-actions {
  opacity: 1;
}
.git-row-action-btn {
  width: 20px;
  height: 20px;
  border-radius: 4px;
  display: flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
}
.git-row-action-btn:hover {
  background: var(--interaction-pressed);
}
.git-status-badge {
  width: 18px;
  height: 18px;
  border-radius: 4px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  font-family: var(--font-mono);
  font-size: 10px;
  font-weight: 600;
  background: var(--git-warning-bg);
  color: var(--warning);
  flex-shrink: 0;
}
.git-status-badge.added {
  background: var(--git-success-bg);
  color: var(--success);
}
.git-status-badge.deleted,
.git-status-badge.conflict {
  background: var(--git-danger-bg);
  color: var(--danger);
}
.git-status-badge.renamed {
  background: var(--interaction-selected);
  color: var(--accent);
}
.git-status-badge.untracked {
  background: var(--surface-muted);
  color: var(--text-muted);
}
.git-commit-box {
  padding: 10px;
  border-top: 1px solid var(--workspace-divider);
  background: var(--workspace-content-bg);
  display: flex;
  flex-direction: column;
  gap: 8px;
  flex-shrink: 0;
}
.git-commit-input-wrap {
  border-radius: 7px;
  background: var(--surface-muted);
  box-shadow: var(--shadow-settings);
  padding: 6px 8px;
  display: flex;
  min-height: 54px;
}
.git-commit-row {
  padding: 7px 9px;
  margin-bottom: 2px;
  border-radius: 8px;
  display: flex;
  flex-direction: column;
  gap: 3px;
  cursor: pointer;
}
.git-commit-row:hover {
  background: var(--interaction-hover);
}
.git-commit-row.selected {
  background: var(--interaction-selected);
}
.git-diff-header {
  min-height: 44px;
  padding: 7px 12px;
  background: var(--workspace-content-bg);
  border-bottom: 1px solid var(--workspace-divider);
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 10px;
  flex-shrink: 0;
}
.git-banner {
  padding: 9px 10px;
  border-radius: 8px;
  box-shadow: var(--shadow-sm);
  display: flex;
  flex-direction: column;
  gap: 5px;
  font-size: 11px;
}
.git-banner.danger {
  background: var(--git-danger-bg);
  color: var(--danger);
}
.git-banner.warning {
  background: var(--git-warning-bg);
  color: var(--warning);
}
.git-commit-banner {
  padding: 6px 12px;
  border-bottom: 1px solid var(--workspace-divider);
  background: var(--surface-muted);
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  flex-shrink: 0;
}
.git-scope-chip {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  gap: 5px;
  padding: 2px 6px 2px 8px;
  border-radius: 6px;
  background: var(--interaction-selected);
  color: var(--accent);
  font-size: 11px;
  font-weight: 500;
  max-width: 100%;
}
.git-branch-chip {
  padding: 2px 7px;
  border-radius: 4px;
  background: var(--surface-muted);
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  gap: 4px;
  max-width: 150px;
  font-family: var(--font-mono);
  font-size: 11px;
  color: var(--text-secondary);
}
""", SheetName);
    }

    public GitWorkspaceView(IServiceProvider services, string currentPath)
    {
        _services = services;
        _currentPath = currentPath;
    }

    internal string ActiveTab => Volatile.Read(ref _activeTab);
    internal string? SelectedRoot => Volatile.Read(ref _selectedRoot);
    internal string? FileHistoryPath => _fileHistoryPath;
    internal string? SelectedCommitFullId => _selectedCommit?.Id;
    internal string? LastToastMessageForTest { get; private set; }
    internal bool IsContextMenuOpenForTest => _contextMenuItems is { Count: > 0 };
    internal bool IsBusyForTest => IsBusy;
    internal bool IsDiscardConfirmationPendingForTest => Volatile.Read(ref _discardConfirmationPending);
    internal bool IsViewMountedForTest => IsViewMounted;
    internal bool IsActiveForTest => IsActive;
    internal long MountGenerationForTest
    {
        get
        {
            lock (_lifecycleSync)
                return _mountGeneration;
        }
    }
    internal Func<string, string?, Task<string?>>? FolderPickerOverrideForTest { get; set; }
    internal Action<string>? RememberDirectoryAccessOverrideForTest { get; set; }
    internal string CommitMessage
    {
        get => _commitMessage;
        set => _commitMessage = value ?? "";
    }
    internal Task LastActionTask => _lastActionTask;

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is GitWorkspaceView next
           && ReferenceEquals(_services, next._services)
           && string.Equals(_currentPath, next._currentPath, StringComparison.Ordinal);

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not GitWorkspaceView next) return;
        OnAddRepositoryRequest = next.OnAddRepositoryRequest;
        OnBind = next.OnBind;
        OpenDirectory = next.OpenDirectory;
        OnBind?.Invoke(this);
    }

    protected override void OnMount()
    {
        base.OnMount();
        lock (_lifecycleSync)
        {
            _isViewMounted = true;
            _isActive = true;
            _mountGeneration++;
            _contextGeneration++;
        }

        var workspace = _services.GetService<IGitWorkspaceService>();
        Volatile.Write(ref _workspace, workspace);
        _statusService = _services.GetService<IGitStatusService>();
        _launcher = _services.GetService<IApplicationLauncherService>();
        _shortcuts = _services.GetService<IShortcutService>();
        _clipboard = _services.GetService<IClipboardService>();

        if (workspace != null)
        {
            _changedHandler = () => Dispatcher.UIThread.Post(() =>
            {
                if (!IsViewMounted) return;
                SyncReposFromWorkspace();
                if (IsMounted) Invalidate();
            });
            workspace.Changed += _changedHandler;
        }

        OnBind?.Invoke(this);

        if (!_loaded)
        {
            _loaded = true;
            TriggerLoadInitial();
        }
    }

    protected override void OnUnmount()
    {
        CancellationTokenSource? activeDiscardCts;
        lock (_lifecycleSync)
        {
            _isViewMounted = false;
            _isActive = false;
            _mountGeneration++;
            _contextGeneration++;
            activeDiscardCts = _activeDiscardCts;
            _activeDiscardCts = null;
        }
        CancelQuietly(activeDiscardCts);

        var workspace = Volatile.Read(ref _workspace);
        if (workspace != null && _changedHandler != null)
            workspace.Changed -= _changedHandler;
        _changedHandler = null;
        _contextMenuItems = null;
        OnBind?.Invoke(null);
        base.OnUnmount();
    }

    public void SetActive(bool active)
    {
        CancellationTokenSource? activeDiscardCts = null;
        lock (_lifecycleSync)
        {
            if (!_isViewMounted)
            {
                _isActive = false;
                return;
            }
            if (_isActive == active)
                return;

            _isActive = active;
            _contextGeneration++;
            if (!active)
            {
                activeDiscardCts = _activeDiscardCts;
                _activeDiscardCts = null;
            }
        }

        if (activeDiscardCts != null)
            CancelQuietly(activeDiscardCts);
    }

    private bool TryBeginBusy(out long opId)
    {
        var candidate = Interlocked.Increment(ref _nextBusyOpId);
        if (Interlocked.CompareExchange(ref _busyOwnerId, candidate, 0) == 0)
        {
            opId = candidate;
            return true;
        }
        opId = 0;
        return false;
    }

    private void EndBusy(long opId)
    {
        if (opId != 0)
            Interlocked.CompareExchange(ref _busyOwnerId, 0, opId);
    }

    private void SetSelectedRoot(string? root)
    {
        lock (_lifecycleSync)
        {
            if (string.Equals(_selectedRoot, root, StringComparison.Ordinal))
                return;
            Volatile.Write(ref _selectedRoot, root);
            _contextGeneration++;
        }
    }

    private void SetActiveTab(string tab)
    {
        lock (_lifecycleSync)
        {
            if (string.Equals(_activeTab, tab, StringComparison.Ordinal))
                return;
            Volatile.Write(ref _activeTab, tab);
            _contextGeneration++;
        }
    }

    private bool IsViewActiveForDiscard()
    {
        lock (_lifecycleSync)
        {
            return _isViewMounted
                && _isActive
                && Volatile.Read(ref _workspace) != null
                && string.Equals(Volatile.Read(ref _activeTab), "changes", StringComparison.Ordinal);
        }
    }

    private GitDiscardLifecycleToken CaptureDiscardToken(string root)
    {
        lock (_lifecycleSync)
            return new GitDiscardLifecycleToken(_ownerId, _mountGeneration, _contextGeneration, root);
    }

    private bool IsDiscardTokenValid(GitDiscardLifecycleToken token)
    {
        lock (_lifecycleSync)
            return IsDiscardTokenValidLocked(token);
    }

    private bool IsDiscardTokenValidLocked(GitDiscardLifecycleToken token)
    {
        if (!_isViewMounted
            || !_isActive
            || Volatile.Read(ref _workspace) == null
            || !string.Equals(Volatile.Read(ref _activeTab), "changes", StringComparison.Ordinal))
        {
            return false;
        }

        var selectedRoot = Volatile.Read(ref _selectedRoot);
        if (string.IsNullOrEmpty(selectedRoot))
            return false;

        var current = new GitDiscardLifecycleToken(_ownerId, _mountGeneration, _contextGeneration, selectedRoot);
        return token.Matches(current);
    }

    private CancellationTokenSource? CreateDiscardOperationCts(GitDiscardLifecycleToken token)
    {
        lock (_lifecycleSync)
        {
            if (!IsDiscardTokenValidLocked(token))
                return null;

            var cts = new CancellationTokenSource();
            _activeDiscardCts = cts;
            return cts;
        }
    }

    private void ClearDiscardOperationCts(CancellationTokenSource? cts)
    {
        if (cts == null) return;
        lock (_lifecycleSync)
        {
            if (ReferenceEquals(_activeDiscardCts, cts))
                _activeDiscardCts = null;
        }
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts == null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal void MountForTest() => OnMount();
    internal void UnmountForTest() => OnUnmount();
    internal void SetActiveForTest(bool active) => SetActive(active);
    internal void SwitchToHistoryTabForTest() => SwitchToHistoryTab();
    internal void SwitchToChangesTabForTest() => SwitchToChangesTab();

    internal void SelectRepoForTest(string root) => SelectRepo(root);

    internal Task SelectChangeForTestAsync(string root, string relPath, bool staged, string status = "M")
        => LoadChangeDiffAsync(root, relPath, staged, status);

    internal Task SelectCommitForTestAsync(string root, GitCommit commit)
        => SelectCommitAsync(root, commit);

    internal Task SelectCommitFileForTestAsync(string root, string commitId, string relPath)
        => LoadCommitFileDiffAsync(root, commitId, relPath);

    internal Task DiscardEntryForTestAsync(GitChangeEntry entry)
        => ConfirmAndDiscardEntryAsync(entry);

    internal Task DiscardPathsForTestAsync(IReadOnlyList<string> relPaths)
        => ConfirmAndDiscardPathsAsync(relPaths);

    internal Task ApplyMutationForTestAsync(IReadOnlyList<string> relPaths, GitMutation mutation)
        => ApplyMutationAsync(relPaths, mutation);

    /// <summary>
    /// Host-callable window tunnel shortcut handler mirroring Views/GitWorkspaceView.axaml.cs (lines 414–473).
    /// Returns <c>true</c> when the key event was handled by the Git workspace.
    /// </summary>
    public bool HandleWindowKeyDown(KeyEvent ke)
    {
        if (ke == null || ke.IsComposing || ke.DefaultPrevented)
            return false;

        var isCommitInput = IsCommitInputTarget(ke.Target);
        var isTextInput = isCommitInput || ShortcutDispatcher.IsTextInputElement(ke.Target);
        var handled = HandleKeyDown(NormalizeAwKey(ke), ke.Modifiers, isTextInput, isCommitInput);
        if (handled)
        {
            ke.PreventDefault();
            ke.StopPropagation();
        }
        return handled;
    }

    internal bool HandleKeyDown(
        string key,
        AwKeyModifiers modifiers,
        bool isTextInput = false,
        bool isCommitInput = false)
    {
        if (_contextMenuItems != null
            && modifiers == AwKeyModifiers.None
            && (string.Equals(key, "Escape", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "Esc", StringComparison.OrdinalIgnoreCase)))
        {
            DismissContextMenu();
            return true;
        }

        var shortcuts = ResolveShortcutService();
        if (shortcuts?.IsRecording == true)
            return false;

        if (!ShortcutDispatcher.TryMapKey(key, out var mappedKey))
            return false;

        var args = new AvaloniaKeyEventArgs
        {
            Key = mappedKey,
            KeyModifiers = ShortcutDispatcher.MapModifiers(modifiers)
        };

        if (isCommitInput && _activeTab == "changes" && TryHandleCommitInputArgs(shortcuts, args))
            return true;

        if (isTextInput)
        {
            if (IsTextEditingGesture(args))
                return false;
            if (!HasShortcutModifier(args.KeyModifiers) && !IsFunctionKey(args.Key))
                return false;
            if (IsTextNavigationKey(args.Key))
                return false;
        }

        if (MatchesShortcut(shortcuts, ShortcutIds.GitChanges, args))
        {
            SwitchToChangesTab();
            return true;
        }
        if (MatchesShortcut(shortcuts, ShortcutIds.GitHistory, args))
        {
            SwitchToHistoryTab();
            return true;
        }
        if (MatchesShortcut(shortcuts, ShortcutIds.GitPull, args))
        {
            TrackAction(PullAsync());
            return true;
        }
        if (MatchesShortcut(shortcuts, ShortcutIds.GitPush, args))
        {
            TrackAction(PushAsync());
            return true;
        }
        if (MatchesShortcut(shortcuts, ShortcutIds.GitReload, args))
        {
            TrackAction(RefreshAllReposAsync());
            return true;
        }
        if (MatchesShortcut(shortcuts, ShortcutIds.GitRefresh, args))
        {
            TrackAction(RefreshActiveAsync());
            return true;
        }
        if (!isTextInput
            && _activeTab == "changes"
            && MatchesShortcut(shortcuts, ShortcutIds.GitStage, args)
            && GetSelectedChangeEntry() is { IsConflicted: false } change)
        {
            TrackAction(ApplyMutationAsync([change.Path], change.Staged ? GitMutation.Unstage : GitMutation.Stage));
            return true;
        }

        return false;
    }

    private void OnCommitInputKeyDown(KeyEvent ke)
    {
        if (ke == null || ke.IsComposing || ke.DefaultPrevented || _activeTab != "changes")
            return;

        var shortcuts = ResolveShortcutService();
        if (shortcuts?.IsRecording == true)
            return;

        if (!ShortcutDispatcher.TryMapKey(NormalizeAwKey(ke), out var mappedKey))
            return;

        var args = new AvaloniaKeyEventArgs
        {
            Key = mappedKey,
            KeyModifiers = ShortcutDispatcher.MapModifiers(ke.Modifiers)
        };

        if (TryHandleCommitInputArgs(shortcuts, args))
        {
            ke.PreventDefault();
            ke.StopPropagation();
        }
    }

    private bool TryHandleCommitInputArgs(IShortcutService? shortcuts, AvaloniaKeyEventArgs args)
    {
        if (MatchesShortcut(shortcuts, ShortcutIds.GitCommit, args))
        {
            TrackAction(CommitAsync(pushAfter: false));
            return true;
        }
        if (args.Key != AvaloniaKey.Enter)
            return false;

        var mods = args.KeyModifiers;
        if ((mods & (AvaloniaKeyModifiers.Meta | AvaloniaKeyModifiers.Control)) == 0
            || (mods & AvaloniaKeyModifiers.Shift) == 0)
        {
            return false;
        }

        TrackAction(CommitAsync(pushAfter: true));
        return true;
    }

    private IShortcutService? ResolveShortcutService()
        => _shortcuts ??= _services.GetService<IShortcutService>();

    private bool IsCommitInputTarget(object? target)
    {
        if (target is not Element el)
            return false;

        var wrapEl = _commitInputWrapRef.Current;
        for (Element? cur = el; cur != null; cur = cur.Parent)
        {
            if (wrapEl != null && ReferenceEquals(cur, wrapEl))
                return true;
            if (cur.GetAttribute("data-git-commit-input") == "true")
            {
                return true;
            }
        }
        return false;
    }

    private static string NormalizeAwKey(KeyEvent ke)
    {
        var effectiveKey = ke.Key;
        if (string.IsNullOrEmpty(effectiveKey) && ke.PhysicalKey == AwPhysicalKey.Space)
            return "Space";
        if (ke.PhysicalKey == AwPhysicalKey.Space && effectiveKey is " " or "Spacebar")
            return "Space";
        return effectiveKey ?? "";
    }

    private static bool MatchesShortcut(IShortcutService? shortcuts, string id, AvaloniaKeyEventArgs args)
    {
        if (shortcuts != null && (shortcuts.Definitions.Count == 0 || HasShortcutDefinition(shortcuts, id)))
            return shortcuts.Matches(id, args);

        return MatchesDefaultGitShortcut(id, args);
    }

    private static bool HasShortcutDefinition(IShortcutService shortcuts, string id)
    {
        var defs = shortcuts.Definitions;
        for (var i = 0; i < defs.Count; i++)
        {
            if (string.Equals(defs[i].Id, id, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool MatchesDefaultGitShortcut(string id, AvaloniaKeyEventArgs args)
    {
        var cmd = OperatingSystem.IsMacOS() ? AvaloniaKeyModifiers.Meta : AvaloniaKeyModifiers.Control;
        const AvaloniaKeyModifiers shift = AvaloniaKeyModifiers.Shift;
        return id switch
        {
            ShortcutIds.GitChanges => args.Key == AvaloniaKey.D1 && args.KeyModifiers == cmd,
            ShortcutIds.GitHistory => args.Key == AvaloniaKey.D2 && args.KeyModifiers == cmd,
            ShortcutIds.GitPull => args.Key == AvaloniaKey.P && args.KeyModifiers == (cmd | shift),
            ShortcutIds.GitPush => args.Key == AvaloniaKey.U && args.KeyModifiers == (cmd | shift),
            ShortcutIds.GitRefresh => args.Key == AvaloniaKey.R && args.KeyModifiers == cmd,
            ShortcutIds.GitReload => args.Key == AvaloniaKey.R && args.KeyModifiers == (cmd | shift),
            ShortcutIds.GitStage => args.Key == AvaloniaKey.Space && args.KeyModifiers == AvaloniaKeyModifiers.None,
            ShortcutIds.GitCommit => args.Key == AvaloniaKey.Enter && args.KeyModifiers == cmd,
            _ => false
        };
    }

    private static bool IsTextEditingGesture(AvaloniaKeyEventArgs e)
        => e.Key is AvaloniaKey.C or AvaloniaKey.X or AvaloniaKey.V or AvaloniaKey.A or AvaloniaKey.Z
           && (e.KeyModifiers is AvaloniaKeyModifiers.Meta or AvaloniaKeyModifiers.Control
               || (e.Key == AvaloniaKey.Z && e.KeyModifiers is (AvaloniaKeyModifiers.Meta | AvaloniaKeyModifiers.Shift)
                   or (AvaloniaKeyModifiers.Control | AvaloniaKeyModifiers.Shift)));

    private static bool HasShortcutModifier(AvaloniaKeyModifiers mods)
        => (mods & (AvaloniaKeyModifiers.Meta | AvaloniaKeyModifiers.Control | AvaloniaKeyModifiers.Alt)) != 0;

    private static bool IsFunctionKey(AvaloniaKey key)
        => key is >= AvaloniaKey.F1 and <= AvaloniaKey.F24;

    private static bool IsTextNavigationKey(AvaloniaKey key)
        => key is AvaloniaKey.Back or AvaloniaKey.Delete or AvaloniaKey.Enter or AvaloniaKey.Space
            or AvaloniaKey.Left or AvaloniaKey.Right or AvaloniaKey.Up or AvaloniaKey.Down
            or AvaloniaKey.Home or AvaloniaKey.End or AvaloniaKey.PageUp or AvaloniaKey.PageDown;

    private void TrackAction(Task task)
    {
        _lastActionTask = task;
        GC.KeepAlive(task);
    }

    private void TriggerLoadInitial() => TrackAction(LoadInitialAsync());

    private async Task LoadInitialAsync()
    {
        try
        {
            if (_workspace != null)
            {
                await _workspace.InitializeAsync().ConfigureAwait(false);
                if (_workspace.Repositories.Count == 0 && !string.IsNullOrWhiteSpace(_currentPath))
                    await _workspace.RefreshAsync(_currentPath).ConfigureAwait(false);
                SyncReposFromWorkspace();
            }

            if (_repos.Count == 0 && _statusService != null && !string.IsNullOrWhiteSpace(_currentPath))
            {
                var st = await _statusService.GetRepoStatusAsync(_currentPath).ConfigureAwait(false);
                if (st != null)
                {
                    var changes = st.FileStatuses
                        .Select(kv => MapStatusFallback(kv.Key, kv.Value.ToString()))
                        .ToList();
                    _repos =
                    [
                        new GitRepositorySummary(
                            st.RepoRoot,
                            GitRepositorySummary.RepositoryName(st.RepoRoot),
                            "", 0, 0, changes, true, false, false, null, DateTimeOffset.Now, false)
                    ];
                }
            }

            EnsureSelectedRepo();
            if (_selectedRoot != null && _workspace != null && _activeTab == "history")
                await LoadHistoryAsync(_selectedRoot, append: false).ConfigureAwait(false);
            PostInvalidate();
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
    }

    private void SyncReposFromWorkspace()
    {
        if (_workspace == null) return;
        _repos = _workspace.Repositories.ToList();
        EnsureSelectedRepo();
    }

    private List<GitRepositorySummary> FilteredRepos()
    {
        var q = _repoSearch.Trim();
        return _repos.Where(r =>
        {
            if (_repoFilter == "dirty" && r.ChangeCount == 0 && !r.HasConflicts) return false;
            if (_repoFilter == "sync" && !r.HasAhead && !r.HasBehind) return false;
            if (q.Length > 0 &&
                !r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !r.BranchText.Contains(q, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }).ToList();
    }

    private void EnsureSelectedRepo()
    {
        if (_repos.Count == 0) { SetSelectedRoot(null); return; }
        var currentRoot = Volatile.Read(ref _selectedRoot);
        if (currentRoot == null || !_repos.Any(r => string.Equals(r.Root, currentRoot, StringComparison.Ordinal)))
        {
            var match = _repos.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(_currentPath) &&
                _currentPath.StartsWith(r.Root, StringComparison.OrdinalIgnoreCase));
            SetSelectedRoot((match ?? _repos[0]).Root);
        }
    }

    private GitRepositorySummary? SelectedRepo
    {
        get
        {
            var currentRoot = Volatile.Read(ref _selectedRoot);
            return currentRoot == null ? null : _repos.FirstOrDefault(r => string.Equals(r.Root, currentRoot, StringComparison.Ordinal));
        }
    }

    private bool CanPull(GitRepositorySummary? repo)
        => repo is { IsUnavailable: false, HasRemote: true, HasConflicts: false } && Volatile.Read(ref _workspace) != null && !IsBusy;

    private bool CanPush(GitRepositorySummary? repo)
        => repo is { IsUnavailable: false, HasRemote: true, HasConflicts: false, Ahead: > 0 } && Volatile.Read(ref _workspace) != null && !IsBusy;

    private bool CanCommit(GitRepositorySummary? repo)
        => repo is { IsUnavailable: false, HasConflicts: false } && repo.ChangeCount > 0 && Volatile.Read(ref _workspace) != null && !IsBusy;

    private GitChangeEntry? GetSelectedChangeEntry()
    {
        var repo = SelectedRepo;
        if (repo == null || string.IsNullOrEmpty(_selectedChangePath))
            return null;

        var state = repo.Changes.FirstOrDefault(c => string.Equals(c.Path, _selectedChangePath, StringComparison.Ordinal));
        if (state == null)
            return null;

        if (_selectedChangeStaged && state.HasStaged)
            return new GitChangeEntry(repo.Root, state, Staged: true);
        if (!_selectedChangeStaged && (state.HasUnstaged || state.IsUntracked || state.IsConflicted))
            return new GitChangeEntry(repo.Root, state, Staged: false);
        if (state.HasStaged)
            return new GitChangeEntry(repo.Root, state, Staged: true);
        if (state.HasUnstaged || state.IsUntracked || state.IsConflicted)
            return new GitChangeEntry(repo.Root, state, Staged: false);
        return null;
    }

    private void SwitchToChangesTab()
    {
        SetActiveTab("changes");
        InvalidateIfMounted();
    }

    private void SwitchToHistoryTab()
    {
        SetActiveTab("history");
        var repo = SelectedRepo;
        if (repo != null && _commits.Count == 0)
            TrackAction(LoadHistoryAsync(repo.Root, append: false));
        InvalidateIfMounted();
    }

    private void InvalidateIfMounted()
    {
        if (IsMounted) Invalidate();
    }

    private void PostInvalidate()
    {
        if (!IsMounted) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (IsMounted) Invalidate();
        });
    }

    private void ShowToast(string message, string variant, int durationMs = 3000)
    {
        LastToastMessageForTest = message;
        if (!IsMounted) return;
        ToastManager.Show(message, variant, durationMs);
    }

    private void SetStatus(string message, bool isError = false)
    {
        _statusMessage = message;
        _statusIsError = isError;
        PostInvalidate();
    }

    private void OpenContextMenu(IReadOnlyList<ContextMenuEntry> items, float x, float y)
    {
        if (items.Count == 0) return;
        _contextMenuItems = items;
        _contextMenuX = x;
        _contextMenuY = y;
        InvalidateIfMounted();
    }

    private void DismissContextMenu()
    {
        if (_contextMenuItems == null) return;
        _contextMenuItems = null;
        InvalidateIfMounted();
    }

    private void SelectRepo(string root)
    {
        if (string.Equals(Volatile.Read(ref _selectedRoot), root, StringComparison.Ordinal)) return;
        SetSelectedRoot(root);
        _selectedChangePath = null;
        _selectedCommitId = null;
        _selectedCommit = null;
        _selectedCommitFilePath = null;
        _fileHistoryPath = null;
        _commitFiles = [];
        _commits = [];
        _contextMenuItems = null;
        ClearDiff();
        InvalidateIfMounted();

        if (string.Equals(Volatile.Read(ref _activeTab), "history", StringComparison.Ordinal))
            TrackAction(LoadHistoryAsync(root, append: false));
    }

    private void ClearDiff()
    {
        _hasDiff = false;
        _diffTitle = "";
        _diffPath = "";
        _diffOriginal = "";
        _diffModified = "";
        _diffLanguage = "plaintext";
        _diffAdded = 0;
        _diffRemoved = 0;
        _hasCommitBanner = false;
    }

    private async Task RefreshAllReposAsync()
    {
        var workspace = Volatile.Read(ref _workspace);
        if (workspace == null || !TryBeginBusy(out var busyOpId)) return;
        SetStatus("正在刷新全部仓库…");
        try
        {
            await workspace.RefreshAllAsync(force: true).ConfigureAwait(false);
            SyncReposFromWorkspace();
            SetStatus("已刷新");
        }
        catch (Exception ex) { SetStatus($"刷新失败：{ex.Message}", isError: true); }
        finally { EndBusy(busyOpId); PostInvalidate(); }
    }

    private async Task PullAllAsync()
    {
        var workspace = Volatile.Read(ref _workspace);
        if (IsBusy || workspace == null) return;
        var targets = _repos.Where(r => r.HasBehind && !r.IsUnavailable && r.HasRemote && !r.HasConflicts).ToList();
        if (targets.Count == 0)
        {
            ShowToast("所有仓库均已同步最新提交", "info", 1500);
            return;
        }
        if (!TryBeginBusy(out var busyOpId)) return;
        SetStatus($"正在拉取 {targets.Count} 个仓库…");
        try
        {
            foreach (var r in targets)
                await workspace.PullAsync(r.Root).ConfigureAwait(false);
            SyncReposFromWorkspace();
            ShowToast($"已拉取 {targets.Count} 个仓库", "success", 1600);
            _statusMessage = null;
            _statusIsError = false;
        }
        catch (Exception ex)
        {
            SetStatus($"拉取失败：{ex.Message}", isError: true);
            ShowToast($"拉取失败：{ex.Message}", "error");
        }
        finally { EndBusy(busyOpId); PostInvalidate(); }
    }

    private async Task RefreshActiveAsync()
    {
        if (!TryBeginBusy(out var busyOpId)) return;
        try
        {
            var workspace = Volatile.Read(ref _workspace);
            var selectedRoot = Volatile.Read(ref _selectedRoot);
            if (workspace != null)
            {
                if (selectedRoot != null)
                    await workspace.RefreshAsync(selectedRoot).ConfigureAwait(false);
                else
                    await workspace.RefreshAllAsync(force: true).ConfigureAwait(false);
                SyncReposFromWorkspace();
            }
            selectedRoot = Volatile.Read(ref _selectedRoot);
            if (string.Equals(Volatile.Read(ref _activeTab), "history", StringComparison.Ordinal) && selectedRoot != null)
                await LoadHistoryAsync(selectedRoot, append: false).ConfigureAwait(false);
            _statusMessage = null;
            _statusIsError = false;
        }
        catch (Exception ex) { SetStatus(ex.Message, isError: true); }
        finally { EndBusy(busyOpId); PostInvalidate(); }
    }

    private async Task PullAsync()
    {
        var repo = SelectedRepo;
        if (!CanPull(repo) || !TryBeginBusy(out var busyOpId)) return;
        InvalidateIfMounted();
        try
        {
            await Volatile.Read(ref _workspace)!.PullAsync(repo!.Root).ConfigureAwait(false);
            SyncReposFromWorkspace();
            ShowToast($"已拉取 {repo.Name}", "success", 1500);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
            ShowToast($"Pull 失败：{ex.Message}", "error");
        }
        finally { EndBusy(busyOpId); PostInvalidate(); }
    }

    private async Task PushAsync()
    {
        var repo = SelectedRepo;
        if (!CanPush(repo) || !TryBeginBusy(out var busyOpId)) return;
        InvalidateIfMounted();
        try
        {
            await Volatile.Read(ref _workspace)!.PushAsync(repo!.Root).ConfigureAwait(false);
            SyncReposFromWorkspace();
            ShowToast($"已推送 {repo.Name}", "success", 1500);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
            ShowToast($"Push 失败：{ex.Message}", "error");
        }
        finally { EndBusy(busyOpId); PostInvalidate(); }
    }

    private Task ApplyMutationAsync(IReadOnlyList<string> relPaths, GitMutation mutation)
    {
        if (mutation == GitMutation.Discard)
            return ConfirmAndDiscardPathsAsync(relPaths);
        return ApplyNonDiscardMutationAsync(relPaths, mutation);
    }

    private async Task ApplyNonDiscardMutationAsync(IReadOnlyList<string> relPaths, GitMutation mutation)
    {
        if (mutation == GitMutation.Discard)
            throw new InvalidOperationException("Discard must go through confirmation.");

        var workspace = Volatile.Read(ref _workspace);
        var repo = SelectedRepo;
        if (repo == null || workspace == null || relPaths.Count == 0 || repo.IsUnavailable) return;

        var safePaths = relPaths.Where(path =>
        {
            var state = repo.Changes.FirstOrDefault(c => string.Equals(c.Path, path, StringComparison.Ordinal));
            return state != null && !state.IsConflicted;
        }).ToArray();
        if (safePaths.Length == 0) return;

        if (!TryBeginBusy(out var busyOpId)) return;
        try
        {
            await workspace.ApplyAsync(repo.Root, safePaths, mutation).ConfigureAwait(false);
            SyncReposFromWorkspace();
            if (_selectedChangePath != null && safePaths.Contains(_selectedChangePath, StringComparer.Ordinal))
            {
                await LoadChangeDiffAsync(repo.Root, _selectedChangePath, mutation == GitMutation.Stage, _selectedChangeStatus).ConfigureAwait(false);
            }
        }
        catch (Exception ex) { ShowToast($"操作失败：{ex.Message}", "error"); }
        finally { EndBusy(busyOpId); PostInvalidate(); }
    }

    private Task ConfirmAndDiscardEntryAsync(GitChangeEntry entry)
    {
        if (entry == null || !GitDiscardConfirmation.IsDiscardableEntry(entry))
            return Task.CompletedTask;
        if (!string.Equals(entry.Root, Volatile.Read(ref _selectedRoot), StringComparison.Ordinal))
            return Task.CompletedTask;
        return ConfirmAndDiscardPathsAsync([entry.Path]);
    }

    private async Task ConfirmAndDiscardPathsAsync(IReadOnlyList<string> relPaths)
    {
        if (relPaths == null || relPaths.Count == 0 || !IsViewActiveForDiscard())
            return;

        var workspace = Volatile.Read(ref _workspace);
        var repo = SelectedRepo;
        if (repo == null || workspace == null || repo.IsUnavailable)
            return;

        var prompt = GitDiscardConfirmation.CreatePrompt(repo, relPaths);
        if (prompt == null)
            return;

        if (!TryBeginBusy(out var busyOpId))
            return;

        var token = CaptureDiscardToken(prompt.Root);
        if (!IsDiscardTokenValid(token))
        {
            EndBusy(busyOpId);
            return;
        }

        CancellationTokenSource? opCts = null;
        try
        {
            opCts = CreateDiscardOperationCts(token);
            if (opCts == null)
                return;

            Volatile.Write(ref _discardConfirmationPending, true);
            InvalidateIfMounted();

            var ct = opCts.Token;
            var confirmed = await GitDiscardConfirmation.ConfirmAsync(
                prompt,
                canConfirm: () => IsDiscardTokenValid(token),
                cancellationToken: ct).ConfigureAwait(false);

            if (!confirmed || ct.IsCancellationRequested || !IsDiscardTokenValid(token))
                return;

            GitRepositorySummary? freshRepo;
            try
            {
                freshRepo = await workspace.RefreshAsync(prompt.Root, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || !IsDiscardTokenValid(token))
            {
                return;
            }
            catch (Exception ex)
            {
                if (IsDiscardTokenValid(token))
                    ShowToast($"操作失败：{ex.Message}", "error");
                return;
            }

            if (ct.IsCancellationRequested || !IsDiscardTokenValid(token))
                return;

            var revalidated = GitDiscardConfirmation.RevalidateAfterConfirm(
                prompt.Root,
                Volatile.Read(ref _selectedRoot),
                freshRepo,
                prompt.Paths,
                isOwnerActive: IsDiscardTokenValid(token));

            if (!revalidated.CanProceed)
            {
                if (IsViewMounted)
                    SyncReposFromWorkspace();
                return;
            }

            if (ct.IsCancellationRequested || !IsDiscardTokenValid(token))
                return;

            try
            {
                await workspace.ApplyAsync(revalidated.Root, revalidated.Paths, GitMutation.Discard).ConfigureAwait(false);
                if (IsViewMounted)
                {
                    SyncReposFromWorkspace();
                    if (IsDiscardTokenValid(token))
                        await RefreshSelectionAfterDiscardAsync(revalidated.Root, revalidated.Paths).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (IsViewMounted)
                    ShowToast($"操作失败：{ex.Message}", "error");
            }
        }
        finally
        {
            ClearDiscardOperationCts(opCts);
            opCts?.Dispose();
            Volatile.Write(ref _discardConfirmationPending, false);
            EndBusy(busyOpId);
            PostInvalidate();
        }
    }

    private async Task RefreshSelectionAfterDiscardAsync(string root, string[] discardedPaths)
    {
        if (_selectedChangePath == null || !discardedPaths.Contains(_selectedChangePath, StringComparer.Ordinal))
            return;

        var repo = SelectedRepo;
        if (repo != null && string.Equals(repo.Root, root, StringComparison.Ordinal))
        {
            var remaining = repo.Changes.FirstOrDefault(c => string.Equals(c.Path, _selectedChangePath, StringComparison.Ordinal));
            if (remaining != null)
            {
                var nextStaged = remaining.HasStaged;
                var entry = new GitChangeEntry(repo.Root, remaining, nextStaged);
                await LoadChangeDiffAsync(repo.Root, entry.Path, nextStaged, entry.StatusText).ConfigureAwait(false);
                return;
            }
        }

        _selectedChangePath = null;
        ClearDiff();
    }

    private async Task CommitAsync(bool pushAfter)
    {
        var repo = SelectedRepo;
        var msg = _commitMessage.Trim();
        if (!CanCommit(repo)) return;
        if (string.IsNullOrEmpty(msg)) { ShowToast("请先输入提交说明", "warning"); return; }

        var stageAll = repo!.StagedCount == 0;
        if (stageAll && repo.ChangeCount == 0) return;

        if (!TryBeginBusy(out var busyOpId)) return;
        InvalidateIfMounted();
        try
        {
            var workspace = Volatile.Read(ref _workspace)!;
            await workspace.CommitAsync(repo.Root, msg, stageAll).ConfigureAwait(false);
            _commitMessage = "";
            ClearDiff();
            _selectedChangePath = null;
            if (pushAfter && repo.HasRemote)
                await workspace.PushAsync(repo.Root).ConfigureAwait(false);
            SyncReposFromWorkspace();
            ShowToast(pushAfter && repo.HasRemote ? "已提交并推送" : "提交成功", "success", 1500);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
            ShowToast($"提交失败：{ex.Message}", "error");
        }
        finally { EndBusy(busyOpId); PostInvalidate(); }
    }

    private async Task LoadChangeDiffAsync(string root, string relPath, bool staged, string statusText)
    {
        var reqVersion = Interlocked.Increment(ref _diffRequestVersion);
        _selectedChangePath = relPath;
        _selectedChangeStaged = staged;
        _selectedChangeStatus = statusText;
        _selectedCommitFilePath = null;
        _hasCommitBanner = false;
        _diffTitle = relPath;
        _diffPath = relPath;
        _diffLanguage = DetectLanguageId(relPath);
        PostInvalidate();

        try
        {
            var diff = _workspace != null
                ? await _workspace.GetDiffAsync(root, relPath, staged).ConfigureAwait(false)
                : _statusService != null
                    ? await _statusService.GetDiffAsync(Path.Combine(root, relPath), staged).ConfigureAwait(false)
                    : "";
            if (reqVersion != Volatile.Read(ref _diffRequestVersion)) return;
            ApplyUnifiedDiff(diff, relPath);
            PostInvalidate();
        }
        catch (Exception ex)
        {
            if (reqVersion != Volatile.Read(ref _diffRequestVersion)) return;
            _diffOriginal = "";
            _diffModified = $"无法加载差异：{ex.Message}";
            _diffAdded = 0;
            _diffRemoved = 0;
            _hasDiff = true;
            PostInvalidate();
        }
    }

    private async Task LoadHistoryAsync(string root, bool append)
    {
        if (_workspace == null) return;
        var scopePath = _fileHistoryPath;
        try
        {
            var skip = append ? _commits.Count : 0;
            var page = await _workspace.GetHistoryAsync(root, scopePath, skip).ConfigureAwait(false);
            if (!string.Equals(_selectedRoot, root, StringComparison.Ordinal)
                || !string.Equals(_fileHistoryPath, scopePath, StringComparison.Ordinal))
            {
                return;
            }
            if (append) _commits.AddRange(page.Commits);
            else _commits = page.Commits.ToList();
            _historyHasMore = page.HasMore;
            PostInvalidate();
        }
        catch (Exception ex) { SetStatus(ex.Message, isError: true); }
    }

    private async Task SelectCommitAsync(string root, GitCommit commit)
    {
        if (_workspace == null) return;
        _selectedCommitId = commit.Id;
        _selectedCommit = commit;
        _selectedCommitFilePath = null;
        _commitFiles = [];
        _hasCommitBanner = true;
        _diffTitle = $"{commit.ShortId} · {commit.Subject}";
        _diffPath = "";
        _diffLanguage = "plaintext";
        InvalidateIfMounted();

        try
        {
            var filesTask = _workspace.GetCommitFilesAsync(root, commit.Id);
            var diffTask = _workspace.GetCommitDiffAsync(root, commit.Id, null);
            await Task.WhenAll(filesTask, diffTask).ConfigureAwait(false);
            if (_selectedCommitId != commit.Id) return;
            _commitFiles = (await filesTask.ConfigureAwait(false)).ToList();
            ApplyUnifiedDiff(await diffTask.ConfigureAwait(false), commit.ShortId);
            PostInvalidate();
        }
        catch (Exception ex) { SetStatus(ex.Message, isError: true); }
    }

    private async Task LoadCommitFileDiffAsync(string root, string commitId, string relPath)
    {
        if (_workspace == null) return;
        var reqVersion = Interlocked.Increment(ref _diffRequestVersion);
        _selectedCommitFilePath = relPath;
        _hasCommitBanner = _selectedCommit != null;
        _diffTitle = $"{commitId[..Math.Min(8, commitId.Length)]} · {relPath}";
        _diffPath = relPath;
        _diffLanguage = DetectLanguageId(relPath);
        InvalidateIfMounted();

        try
        {
            var diff = await _workspace.GetCommitDiffAsync(root, commitId, relPath).ConfigureAwait(false);
            if (reqVersion != Volatile.Read(ref _diffRequestVersion)) return;
            ApplyUnifiedDiff(diff, relPath);
            PostInvalidate();
        }
        catch (Exception ex) { SetStatus(ex.Message, isError: true); }
    }

    private string? ResolveActiveRelativePath()
    {
        if (_activeTab == "history")
            return !string.IsNullOrEmpty(_selectedCommitFilePath)
                ? _selectedCommitFilePath
                : (!string.IsNullOrEmpty(_diffPath) ? _diffPath : null);
        return !string.IsNullOrEmpty(_selectedChangePath)
            ? _selectedChangePath
            : (!string.IsNullOrEmpty(_diffPath) ? _diffPath : null);
    }

    internal async Task ShowFileHistoryAsync(string? path)
    {
        var repo = SelectedRepo;
        if (repo == null || _workspace == null) return;
        var target = !string.IsNullOrEmpty(path) ? path : ResolveActiveRelativePath();
        if (string.IsNullOrEmpty(target)) return;

        _fileHistoryPath = target;
        SetActiveTab("history");
        _commits = [];
        _selectedCommitId = null;
        _selectedCommit = null;
        _selectedCommitFilePath = null;
        _commitFiles = [];
        _hasCommitBanner = false;
        InvalidateIfMounted();

        await LoadHistoryAsync(repo.Root, append: false).ConfigureAwait(false);
    }

    internal async Task ClearFileHistoryAsync()
    {
        var repo = SelectedRepo;
        if (repo == null || _workspace == null) return;
        _fileHistoryPath = null;
        _commits = [];
        _selectedCommitId = null;
        _selectedCommit = null;
        _selectedCommitFilePath = null;
        _commitFiles = [];
        _hasCommitBanner = false;
        InvalidateIfMounted();

        await LoadHistoryAsync(repo.Root, append: false).ConfigureAwait(false);
    }

    internal async Task RevealFileAsync(string? relativePath = null)
    {
        var repo = SelectedRepo;
        if (repo == null) return;
        var relative = !string.IsNullOrEmpty(relativePath) ? relativePath : ResolveActiveRelativePath();
        if (string.IsNullOrEmpty(relative)) return;

        var fullPath = Path.GetFullPath(Path.Combine(repo.Root, relative));
        var targetDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(targetDir) && Directory.Exists(targetDir))
            await OpenFolderAsync(targetDir).ConfigureAwait(false);
        else if (Directory.Exists(repo.Root))
            await OpenFolderAsync(repo.Root).ConfigureAwait(false);
    }

    internal async Task CopyRelativePathAsync(string? path = null)
    {
        var target = !string.IsNullOrEmpty(path) ? path : ResolveActiveRelativePath();
        if (string.IsNullOrEmpty(target)) return;
        var clipboard = _clipboard ?? _services.GetService<IClipboardService>();
        if (clipboard == null) return;
        try
        {
            await clipboard.CopyTextAsync(target).ConfigureAwait(false);
            ShowToast(LocalizationText.Get("gitw.path-copied"), "success", 1600);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, "error");
        }
    }

    internal async Task CopyCommitHashAsync(GitCommit? commit = null)
    {
        var target = commit ?? _selectedCommit;
        if (target == null || string.IsNullOrEmpty(target.Id)) return;
        var clipboard = _clipboard ?? _services.GetService<IClipboardService>();
        if (clipboard == null) return;
        try
        {
            await clipboard.CopyTextAsync(target.Id).ConfigureAwait(false);
            ShowToast(LocalizationText.Get("gitw.hash-copied", target.ShortId), "success", 1600);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, "error");
        }
    }

    internal async Task TogglePinRepositoryAsync(GitRepositorySummary repo)
    {
        if (repo == null || _workspace == null) return;
        try
        {
            await _workspace.SetPinnedAsync(repo.Root, !repo.IsPinned).ConfigureAwait(false);
            SyncReposFromWorkspace();
            PostInvalidate();
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
            ShowToast(ex.Message, "error");
        }
    }

    internal async Task RemoveRepositoryAsync(GitRepositorySummary repo)
    {
        if (repo == null || _workspace == null) return;
        try
        {
            var wasSelected = string.Equals(_selectedRoot, repo.Root, StringComparison.Ordinal);
            await _workspace.RemoveRepositoryAsync(repo.Root).ConfigureAwait(false);
            SyncReposFromWorkspace();
            if (wasSelected)
            {
                _selectedChangePath = null;
                _selectedCommitId = null;
                _selectedCommit = null;
                _selectedCommitFilePath = null;
                _fileHistoryPath = null;
                _commitFiles = [];
                _commits = [];
                ClearDiff();
                EnsureSelectedRepo();
            }
            PostInvalidate();
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
            ShowToast(ex.Message, "error");
        }
    }

    internal async Task RelocateRepositoryAsync(GitRepositorySummary repo)
    {
        if (repo == null || _workspace == null) return;
        var picked = await PickSingleFolderAsync(LocalizationText.Get("gitw.relocate"), repo.Root).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(picked)) return;
        try
        {
            RememberDirectoryAccess(picked);
            var wasSelected = string.Equals(_selectedRoot, repo.Root, StringComparison.Ordinal);
            await _workspace.RelocateRepositoryAsync(repo.Root, picked).ConfigureAwait(false);
            SyncReposFromWorkspace();
            if (wasSelected)
            {
                var resolved = GitWorkspaceService.ResolveRepositoryRoot(picked) ?? picked;
                var relocated = _repos.FirstOrDefault(r => string.Equals(r.Root, resolved, StringComparison.Ordinal))
                    ?? _repos.FirstOrDefault(r => string.Equals(r.Root, picked, StringComparison.Ordinal));
                if (relocated != null)
                    SetSelectedRoot(relocated.Root);
            }
            ShowToast(LocalizationText.Get("gitw.repository-relocated"), "success", 1800);
            PostInvalidate();
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
            ShowToast(ex.Message, "error");
        }
    }

    internal async Task AuthorizeRepositoryAsync(GitRepositorySummary repo)
    {
        if (repo == null || _workspace == null) return;
        var picked = await PickSingleFolderAsync(LocalizationText.Get("gitw.authorize"), repo.Root).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(picked)) return;
        try
        {
            RememberDirectoryAccess(picked);
            await _workspace.RefreshAsync(repo.Root).ConfigureAwait(false);
            SyncReposFromWorkspace();
            PostInvalidate();
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
            ShowToast(ex.Message, "error");
        }
    }

    private void RememberDirectoryAccess(string path)
    {
        if (RememberDirectoryAccessOverrideForTest != null)
        {
            RememberDirectoryAccessOverrideForTest(path);
            return;
        }
        DirectoryAccess.Current.RememberSelection(path);
    }

    private async Task<string?> PickSingleFolderAsync(string title, string? suggestedPath)
    {
        if (FolderPickerOverrideForTest != null)
            return await FolderPickerOverrideForTest(title, suggestedPath).ConfigureAwait(false);

        async Task<string?> PickCoreAsync()
        {
            var sp = AwHostBridge.StorageProvider;
            if (sp == null)
                return null;

            var adapter = new AwStorageProviderAdapter(sp);
            IStorageFolder? start = null;
            if (!string.IsNullOrWhiteSpace(suggestedPath)
                && Path.IsPathFullyQualified(suggestedPath)
                && Directory.Exists(suggestedPath))
            {
                start = await adapter.TryGetFolderFromPathAsync(new Uri(suggestedPath));
            }

            var folders = await adapter.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                SuggestedStartLocation = start
            });

            return folders
                .Select(f => f.TryGetLocalPath())
                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
        }

        if (Dispatcher.UIThread.CheckAccess())
            return await PickCoreAsync().ConfigureAwait(false);

        return await Dispatcher.UIThread.InvokeAsync(PickCoreAsync).ConfigureAwait(false);
    }

    private async Task OpenFolderAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (OpenDirectory != null)
        {
            await OpenDirectory(path).ConfigureAwait(false);
            return;
        }
        if (MacExplorer.Views.MainWindow.OnOpenNewTab is { } openNewTab)
        {
            openNewTab(path);
            return;
        }
        if (_launcher != null)
            await _launcher.RevealInFinderAsync(path).ConfigureAwait(false);
    }

    private async Task OpenTerminalAsync(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || _launcher == null) return;
        try
        {
            await _launcher.OpenInTerminalAsync(root).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, "error");
        }
    }

    internal IReadOnlyList<ContextMenuEntry> BuildRepositoryContextMenuItems(GitRepositorySummary repo)
    {
        var items = new List<ContextMenuEntry>
        {
            new(LocalizationText.Get("gitw.pull"), AppIcons.Down, () => TrackAction(PullAsync()), IsDisabled: !CanPull(repo)),
            new(LocalizationText.Get("gitw.push"), AppIcons.Up, () => TrackAction(PushAsync()), IsDisabled: !CanPush(repo)),
            new(LocalizationText.Get("gitw.refresh"), AppIcons.Refresh, () => TrackAction(RefreshActiveAsync())),
            ContextMenuEntry.Separator()
        };

        if (repo.IsMissing)
            items.Add(new(LocalizationText.Get("gitw.relocate"), null, () => TrackAction(RelocateRepositoryAsync(repo))));

        if (repo.IsLocked)
            items.Add(new(LocalizationText.Get("gitw.authorize"), null, () => TrackAction(AuthorizeRepositoryAsync(repo))));

        items.Add(new(LocalizationText.Get("gitw.open-folder"), AppIcons.Folder, () => TrackAction(OpenFolderAsync(repo.Root))));
        items.Add(new(LocalizationText.Get("gitw.terminal"), AppIcons.Terminal, () => TrackAction(OpenTerminalAsync(repo.Root))));
        items.Add(ContextMenuEntry.Separator());
        items.Add(new(
            LocalizationText.Get(repo.IsPinned ? "gitw.unpin" : "gitw.pin"),
            AppIcons.Pin,
            () => TrackAction(TogglePinRepositoryAsync(repo))));
        items.Add(new(
            LocalizationText.Get("gitw.remove"),
            null,
            () => TrackAction(RemoveRepositoryAsync(repo))));

        return items;
    }

    internal IReadOnlyList<ContextMenuEntry> BuildChangeContextMenuItems(GitRepositorySummary repo, GitChangeEntry entry)
    {
        var items = new List<ContextMenuEntry>();
        if (entry.Staged)
        {
            items.Add(new(
                LocalizationText.Get("gitw.unstage-file"),
                AppIcons.Subtract,
                () => TrackAction(ApplyMutationAsync([entry.Path], GitMutation.Unstage)),
                IsDisabled: entry.IsConflicted || _workspace == null || repo.IsUnavailable));
        }
        else
        {
            items.Add(new(
                LocalizationText.Get("gitw.stage-file"),
                AppIcons.Plus,
                () => TrackAction(ApplyMutationAsync([entry.Path], GitMutation.Stage)),
                IsDisabled: !entry.CanStage || _workspace == null || repo.IsUnavailable));

            if (GitDiscardConfirmation.IsDiscardableEntry(entry) && _workspace != null && !repo.IsUnavailable)
            {
                items.Add(new(
                    LocalizationText.Get("gitw.discard-file"),
                    AppIcons.ArrowUndo,
                    () => TrackAction(ConfirmAndDiscardEntryAsync(entry)),
                    IsDanger: true));
            }
        }

        items.Add(ContextMenuEntry.Separator());
        items.Add(new(
            LocalizationText.Get("gitw.file-history"),
            AppIcons.History,
            () => TrackAction(ShowFileHistoryAsync(entry.Path))));
        items.Add(new(
            LocalizationText.Get("gitw.show-in-files"),
            AppIcons.Location,
            () => TrackAction(RevealFileAsync(entry.Path))));
        items.Add(new(
            LocalizationText.Get("gitw.copy-rel-path"),
            AppIcons.Copy,
            () => TrackAction(CopyRelativePathAsync(entry.Path))));

        return items;
    }

    internal IReadOnlyList<ContextMenuEntry> BuildCommitContextMenuItems(GitCommit commit)
    {
        return
        [
            new(LocalizationText.Get("gitw.copy-hash"), AppIcons.Copy, () => TrackAction(CopyCommitHashAsync(commit)))
        ];
    }

    internal IReadOnlyList<ContextMenuEntry> BuildCommitFileContextMenuItems(string relativePath)
    {
        return
        [
            new(LocalizationText.Get("gitw.file-history"), AppIcons.History, () => TrackAction(ShowFileHistoryAsync(relativePath))),
            new(LocalizationText.Get("gitw.show-in-files"), AppIcons.Location, () => TrackAction(RevealFileAsync(relativePath))),
            new(LocalizationText.Get("gitw.copy-rel-path"), AppIcons.Copy, () => TrackAction(CopyRelativePathAsync(relativePath)))
        ];
    }

    private void ApplyUnifiedDiff(string diff, string label)
    {
        var (orig, mod, added, removed) = SplitUnifiedDiff(diff);
        _diffOriginal = orig;
        _diffModified = mod;
        _diffAdded = added;
        _diffRemoved = removed;
        _hasDiff = true;
        if (string.IsNullOrEmpty(_diffTitle)) _diffTitle = label;
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var repo = SelectedRepo;

        // Pure 3-pane layout matching Views/GitWorkspaceView.axaml (NO duplicate outer header!)
        var root = new Div
        {
            Style = "flex:1;display:flex;flex-direction:row;min-height:0;overflow:hidden;background:var(--workspace-content-bg);"
        };

        root.Children.Add(BuildRepoPane(dark));
        root.Children.Add(new Div { Style = "width:1px;flex-shrink:0;background:var(--workspace-divider);" });
        root.Children.Add(BuildMiddlePane(repo, dark));
        root.Children.Add(new Div { Style = "width:1px;flex-shrink:0;background:var(--workspace-divider);" });
        root.Children.Add(BuildDiffPane(repo, dark));

        if (_contextMenuItems is { Count: > 0 } menuItems)
        {
            root.Children.Add(new AwContextMenuView
            {
                Items = menuItems,
                X = _contextMenuX,
                Y = _contextMenuY,
                OnDismiss = DismissContextMenu
            });
        }
        return root;
    }

    private Node BuildRepoPane(bool dark)
    {
        var muted = dark ? "#9AA3B2" : "#59606B";
        var filtered = FilteredRepos();

        var pane = new Div { Class = "git-pane", Style = "width:244px;min-width:190px;flex-shrink:0;" };

        // Header: count + Refresh/PullAll/Add + search + 全部/有变更/待同步
        var hdr = new Div { Class = "git-pane-header" };

        var titleRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;" };
        titleRow.Children.Add(new Span($"{_repos.Count} 个仓库")
        {
            Style = "font-size:13px;font-weight:600;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });
        var btns = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:2px;" };
        btns.Children.Add(GlobalControls.Button(null, () => { var t = RefreshAllReposAsync(); GC.KeepAlive(t); },
            "ghost", iconPath: AppIcons.Refresh, iconSize: 12, title: "刷新全部", isIconOnly: true));
        btns.Children.Add(GlobalControls.Button(null, () => { var t = PullAllAsync(); GC.KeepAlive(t); },
            "ghost", iconPath: AppIcons.Down, iconSize: 12, title: "拉取全部", isIconOnly: true));
        btns.Children.Add(GlobalControls.Button(null, OpenAddRepositoryDialog,
            "ghost", iconPath: AppIcons.Plus, iconSize: 12, title: "添加仓库", isIconOnly: true));
        titleRow.Children.Add(btns);
        hdr.Children.Add(titleRow);

        var search = new Div { Class = "git-search-box" };
        search.Children.Add(FluentIcon.Create(AppIcons.Search, 12, muted));
        search.Children.Add(new global::AwAUI.UI.Input
        {
            Class = "search-input",
            Placeholder = "筛选仓库…",
            Value = _repoSearch,
            Style = "font-size:12px;",
            OnInput = e => { _repoSearch = e.Value ?? ""; Invalidate(); }
        });
        hdr.Children.Add(search);

        var filters = new Div { Class = "git-filter-track" };
        foreach (var (key, label) in new[] { ("all", "全部"), ("dirty", "有变更"), ("sync", "待同步") })
        {
            var k = key;
            filters.Children.Add(new Div
            {
                Class = _repoFilter == k ? "git-filter-btn active" : "git-filter-btn",
                OnClick = _ => { _repoFilter = k; Invalidate(); },
                Children = { new Span(label) }
            });
        }
        hdr.Children.Add(filters);
        pane.Children.Add(hdr);

        // Scrollable repo list
        var list = new Div { Style = "flex:1;overflow-y:auto;padding:6px;" };
        if (filtered.Count == 0)
        {
            var empty = new Div
            {
                Style = "padding:24px 12px;display:flex;flex-direction:column;align-items:center;gap:8px;text-align:center;"
            };
            empty.Children.Add(new Span(_repos.Count == 0 ? "暂无已管理的 Git 仓库" : "没有匹配的仓库")
            {
                Style = "font-size:12px;color:var(--text-muted);"
            });
            if (_repos.Count > 0)
            {
                empty.Children.Add(GlobalControls.Button("清除筛选", () =>
                {
                    _repoSearch = "";
                    _repoFilter = "all";
                    Invalidate();
                }, "ghost", compact: true));
            }
            list.Children.Add(empty);
        }
        else
        {
            foreach (var r in filtered)
            {
                var isSel = string.Equals(r.Root, _selectedRoot, StringComparison.Ordinal);
                var repoItem = r;
                var rootPath = r.Root;
                var row = new Div
                {
                    Class = isSel ? "git-repo-row selected" : "git-repo-row",
                    OnClick = _ => SelectRepo(rootPath),
                    OnPointerDown = e =>
                    {
                        if (e.Button != global::AwAUI.Platform.PointerButtons.Right) return;
                        e.StopPropagation();
                        SelectRepo(rootPath);
                        OpenContextMenu(BuildRepositoryContextMenuItems(repoItem), e.Position.X, e.Position.Y);
                    }
                };
                row.Attributes["title"] = r.Root;

                var line1 = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;" };
                if (r.IsPinned)
                    line1.Children.Add(FluentIcon.Create(AppIcons.Pin, 10, dark ? "#8AB4FF" : "#2463D4"));
                line1.Children.Add(new Span(r.Name)
                {
                    Style = "flex:1;font-size:13px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                if (r.IsUnavailable)
                    line1.Children.Add(FluentIcon.Create(AppIcons.Warning, 12, dark ? "#FF8D94" : "#BF3B43"));
                else if (r.HasBadge)
                    line1.Children.Add(new Span(r.BadgeText) { Class = r.HasConflicts ? "git-count-badge conflict" : "git-count-badge" });
                else
                    line1.Children.Add(new Div { Style = "width:7px;height:7px;border-radius:999px;background:var(--success);opacity:0.8;margin-right:3px;" });
                row.Children.Add(line1);

                var line2 = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:5px;" };
                line2.Children.Add(FluentIcon.Create(AppIcons.GitBranch, 10, muted));
                line2.Children.Add(new Span(r.BranchText)
                {
                    Style = "flex:1;font-family:var(--font-mono);font-size:11px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                if (r.HasAhead)
                    line2.Children.Add(new Span(r.AheadText) { Style = "font-family:var(--font-mono);font-size:11px;font-weight:600;color:var(--accent);" });
                if (r.HasBehind)
                    line2.Children.Add(new Span(r.BehindText) { Style = "font-family:var(--font-mono);font-size:11px;font-weight:600;color:var(--warning);" });
                row.Children.Add(line2);

                list.Children.Add(row);
            }
        }
        pane.Children.Add(AppScrollArea.Wrap(list, key: "git-repos-scroll"));
        return pane;
    }

    private Node BuildMiddlePane(GitRepositorySummary? repo, bool dark)
    {
        var muted = dark ? "#9AA3B2" : "#59606B";
        var pane = new Div { Class = "git-pane", Style = "width:316px;min-width:250px;flex-shrink:0;" };

        // Selected repo action header
        var hdr = new Div { Class = "git-pane-header", Style = "padding:12px 10px;" };
        var topRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;" };
        topRow.Children.Add(new Span(repo?.Name ?? "未选择仓库")
        {
            Style = "font-size:16px;font-weight:600;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;min-width:0;flex:1;"
        });
        if (repo != null)
        {
            var chip = new Div { Class = "git-branch-chip" };
            chip.Children.Add(FluentIcon.Create(AppIcons.GitBranch, 10, muted));
            chip.Children.Add(new Span(repo.BranchText) { Style = "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
            topRow.Children.Add(chip);
        }
        hdr.Children.Add(topRow);

        var actRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;" };
        var pullBtn = GlobalControls.Button(repo?.HasBehind == true ? $"Pull {repo.BehindText}" : "Pull",
            () => TrackAction(PullAsync()), "secondary", compact: true, iconPath: AppIcons.Down, iconSize: 10);
        var pushBtn = GlobalControls.Button(repo?.HasAhead == true ? $"Push {repo.AheadText}" : "Push",
            () => TrackAction(PushAsync()), "secondary", compact: true, iconPath: AppIcons.Up, iconSize: 10);
        if (!CanPull(repo))
            pullBtn.Style = "opacity:0.45;pointer-events:none;";
        if (!CanPush(repo))
            pushBtn.Style = "opacity:0.45;pointer-events:none;";
        actRow.Children.Add(pullBtn);
        actRow.Children.Add(pushBtn);
        actRow.Children.Add(new Div { Style = "flex:1;" });
        actRow.Children.Add(GlobalControls.Button(null, () => OpenCommitHistoryDialog(repo),
            "ghost", iconPath: AppIcons.History, iconSize: 12, title: "提交历史", isIconOnly: true));
        actRow.Children.Add(GlobalControls.Button(null, () => { var t = RefreshActiveAsync(); GC.KeepAlive(t); },
            "ghost", iconPath: AppIcons.Refresh, iconSize: 12, title: "刷新", isIconOnly: true));
        actRow.Children.Add(GlobalControls.Button(null, () =>
        {
            if (repo != null)
                TrackAction(OpenFolderAsync(repo.Root));
        }, "ghost", iconPath: AppIcons.Folder, iconSize: 12, title: LocalizationText.Get("gitw.open-folder"), isIconOnly: true));
        actRow.Children.Add(GlobalControls.Button(null, () =>
        {
            if (repo != null)
                TrackAction(OpenTerminalAsync(repo.Root));
        }, "ghost", iconPath: AppIcons.Terminal, iconSize: 12, title: LocalizationText.Get("gitw.terminal"), isIconOnly: true));
        hdr.Children.Add(actRow);
        pane.Children.Add(hdr);

        if (repo is { IsLocked: true })
        {
            var lockBanner = new Div { Class = "git-banner warning", Style = "margin:8px 10px 0 10px;" };
            lockBanner.Children.Add(new Span(LocalizationText.Get("gitw.need-access")) { Style = "font-weight:600;" });
            lockBanner.Children.Add(new Span(LocalizationText.Get("gitw.need-access-desc")) { Style = "color:var(--text-secondary);line-height:1.4;" });
            var lockBtns = new Div { Style = "display:flex;flex-direction:row;gap:6px;margin-top:2px;" };
            lockBtns.Children.Add(GlobalControls.Button(LocalizationText.Get("gitw.authorize"), () => TrackAction(AuthorizeRepositoryAsync(repo)), "secondary", compact: true));
            lockBanner.Children.Add(lockBtns);
            pane.Children.Add(lockBanner);
        }
        else if (repo is { IsMissing: true })
        {
            var missBanner = new Div { Class = "git-banner danger", Style = "margin:8px 10px 0 10px;" };
            missBanner.Children.Add(new Span(LocalizationText.Get("gitw.path-missing")) { Style = "font-weight:600;" });
            missBanner.Children.Add(new Span(repo.Root) { Style = "color:var(--text-secondary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
            var missBtns = new Div { Style = "display:flex;flex-direction:row;gap:6px;margin-top:2px;" };
            missBtns.Children.Add(GlobalControls.Button(LocalizationText.Get("gitw.relocate"), () => TrackAction(RelocateRepositoryAsync(repo)), "secondary", compact: true));
            missBtns.Children.Add(GlobalControls.Button(LocalizationText.Get("gitw.remove"), () => TrackAction(RemoveRepositoryAsync(repo)), "secondary", compact: true));
            missBanner.Children.Add(missBtns);
            pane.Children.Add(missBanner);
        }

        if (!string.IsNullOrWhiteSpace(_statusMessage) && _statusIsError)
        {
            var errBanner = new Div { Class = "git-banner danger", Style = "margin:8px 10px 0 10px;" };
            errBanner.Children.Add(new Span(_statusMessage) { Style = "word-break:break-word;" });
            pane.Children.Add(errBanner);
        }

        // Changes / History segmented control
        var tabWrap = new Div { Style = "margin:8px 10px 6px 10px;flex-shrink:0;" };
        var seg = new Div { Class = "git-filter-track" };
        seg.Children.Add(new Div
        {
            Class = _activeTab == "changes" ? "git-filter-btn active" : "git-filter-btn",
            Style = "height:24px;font-size:12px;",
            OnClick = _ => SwitchToChangesTab(),
            Children = { new Span($"变更 ({repo?.ChangeCount ?? 0})") }
        });
        seg.Children.Add(new Div
        {
            Class = _activeTab == "history" ? "git-filter-btn active" : "git-filter-btn",
            Style = "height:24px;font-size:12px;",
            OnClick = _ => SwitchToHistoryTab(),
            Children = { new Span("历史") }
        });
        tabWrap.Children.Add(seg);
        pane.Children.Add(tabWrap);

        if (_activeTab == "history")
        {
            pane.Children.Add(BuildHistoryList(repo));
            return pane;
        }

        // Changes list
        var scroll = new Div { Style = "flex:1;overflow-y:auto;padding:0 6px 8px 6px;display:flex;flex-direction:column;gap:4px;" };
        if (repo == null)
        {
            scroll.Children.Add(new Span("请在左侧选择一个 Git 仓库") { Style = "font-size:12px;color:var(--text-muted);padding:16px 8px;" });
        }
        else
        {
            var staged = repo.Changes.Where(c => c.HasStaged).Select(c => new GitChangeEntry(repo.Root, c, Staged: true)).ToList();
            var unstaged = repo.Changes.Where(c => c.HasUnstaged).Select(c => new GitChangeEntry(repo.Root, c, Staged: false)).ToList();

            if (staged.Count == 0 && unstaged.Count == 0)
            {
                var clean = new Div
                {
                    Style = "flex:1;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:6px;padding:24px;"
                };
                clean.Children.Add(FluentIcon.Create(AppIcons.CheckmarkCircle, 24, dark ? "#7AC99A" : "#23784D"));
                clean.Children.Add(new Span("工作区干净") { Style = "font-size:13px;font-weight:600;color:var(--text-primary);" });
                clean.Children.Add(new Span("当前没有未提交的变更") { Style = "font-size:12px;color:var(--text-muted);" });
                if (repo.HasAhead)
                {
                    clean.Children.Add(GlobalControls.Button($"立即推送 {repo.AheadText}", () =>
                    {
                        var t = PushAsync();
                        GC.KeepAlive(t);
                    }, "primary", compact: true));
                }
                scroll.Children.Add(clean);
            }
            else
            {
                scroll.Children.Add(BuildChangeSection(repo, "已暂存更改", staged, true, _stagedExpanded, () => { _stagedExpanded = !_stagedExpanded; Invalidate(); }, dark));
                scroll.Children.Add(BuildChangeSection(repo, "未暂存更改", unstaged, false, _unstagedExpanded, () => { _unstagedExpanded = !_unstagedExpanded; Invalidate(); }, dark));
            }
        }
        pane.Children.Add(AppScrollArea.Wrap(scroll, key: "git-changes-scroll"));

        // Docked commit box
        var commitBox = new Div { Class = "git-commit-box" };
        var inputWrap = new Div { Ref = _commitInputWrapRef, Class = "git-commit-input-wrap" };
        inputWrap.Attributes["data-git-commit-input"] = "true";
        inputWrap.Children.Add(new global::AwAUI.UI.Input
        {
            Class = "search-input",
            Placeholder = "输入提交说明…",
            Value = _commitMessage,
            Style = "font-size:12px;align-self:flex-start;width:100%;",
            OnInput = e => _commitMessage = e.Value ?? "",
            OnKeyDown = OnCommitInputKeyDown
        });
        commitBox.Children.Add(inputWrap);

        var cBtns = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;" };
        var canCommit = CanCommit(repo);
        var commitBtn = GlobalControls.Button(repo?.StagedCount > 0 ? $"提交 ({repo.StagedCount})" : "提交",
            () => TrackAction(CommitAsync(false)), "primary", compact: true);
        commitBtn.Style = $"flex:1;{(!canCommit ? "opacity:0.45;pointer-events:none;" : "")}";
        var commitPushBtn = GlobalControls.Button("提交并推送",
            () => TrackAction(CommitAsync(true)), "secondary", compact: true);
        if (!canCommit || repo?.HasRemote != true)
            commitPushBtn.Style = "opacity:0.45;pointer-events:none;";
        cBtns.Children.Add(commitBtn);
        cBtns.Children.Add(commitPushBtn);
        commitBox.Children.Add(cBtns);
        pane.Children.Add(commitBox);

        return pane;
    }

    private Node BuildChangeSection(
        GitRepositorySummary repo,
        string title,
        List<GitChangeEntry> entries,
        bool isStaged,
        bool expanded,
        Action onToggle,
        bool dark)
    {
        var muted = dark ? "#9AA3B2" : "#59606B";
        var section = new Div { Style = "display:flex;flex-direction:column;margin-top:2px;" };

        var header = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:4px 4px;"
        };
        var toggle = new Div
        {
            Style = "display:inline-flex;flex-direction:row;align-items:center;gap:4px;cursor:pointer;",
            OnClick = _ => onToggle()
        };
        toggle.Children.Add(FluentIcon.Create(
            expanded ? AppIcons.ChevronDown : AppIcons.ChevronRight,
            FluentIcon.TreeChevronSize,
            FluentIcon.ResolveTreeChevronHex(dark)));
        toggle.Children.Add(new Span($"{title} ({entries.Count})")
        {
            Style = "font-size:11px;font-weight:600;color:var(--text-muted);"
        });
        header.Children.Add(toggle);

        var actionablePaths = entries.Where(e => !e.IsConflicted).Select(e => e.Path).ToArray();
        if (actionablePaths.Length > 0 && _workspace != null && !repo.IsUnavailable)
        {
            header.Children.Add(GlobalControls.Button(
                null,
                () => TrackAction(ApplyMutationAsync(actionablePaths, isStaged ? GitMutation.Unstage : GitMutation.Stage)),
                "ghost",
                iconPath: isStaged ? AppIcons.Subtract : AppIcons.Plus,
                iconSize: 12,
                title: isStaged ? "全部取消暂存" : "全部暂存",
                isIconOnly: true));
        }
        section.Children.Add(header);

        if (!expanded) return section;

        if (entries.Count == 0)
        {
            section.Children.Add(new Span(isStaged ? "暂无已暂存更改" : "暂无未暂存更改")
            {
                Style = "font-size:11px;color:var(--text-disabled);padding:2px 8px 8px 14px;"
            });
            return section;
        }

        foreach (var entry in entries)
        {
            var isSel = string.Equals(_selectedChangePath, entry.Path, StringComparison.Ordinal) && _selectedChangeStaged == isStaged;
            var statusCls = StatusBadgeClass(entry.StatusText);
            var capturedEntry = entry;
            var entryPath = entry.Path;
            var entryStatus = entry.StatusText;

            var row = new Div
            {
                Class = isSel ? "git-file-row selected" : "git-file-row",
                OnClick = _ =>
                {
                    var t = LoadChangeDiffAsync(repo.Root, entryPath, isStaged, entryStatus);
                    GC.KeepAlive(t);
                },
                OnPointerDown = e =>
                {
                    if (e.Button != global::AwAUI.Platform.PointerButtons.Right) return;
                    e.StopPropagation();
                    if (!string.Equals(_selectedChangePath, entryPath, StringComparison.Ordinal) || _selectedChangeStaged != isStaged)
                    {
                        var t = LoadChangeDiffAsync(repo.Root, entryPath, isStaged, entryStatus);
                        GC.KeepAlive(t);
                    }
                    OpenContextMenu(BuildChangeContextMenuItems(repo, capturedEntry), e.Position.X, e.Position.Y);
                }
            };
            row.Attributes["title"] = entry.Path;

            row.Children.Add(new Span(entry.StatusText) { Class = $"git-status-badge {statusCls}" });

            var nameWrap = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:row;align-items:baseline;gap:6px;overflow:hidden;" };
            nameWrap.Children.Add(new Span(entry.Name)
            {
                Style = "font-size:13px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;flex-shrink:0;max-width:70%;"
            });
            if (!string.IsNullOrWhiteSpace(entry.Directory))
            {
                nameWrap.Children.Add(new Span(entry.Directory)
                {
                    Style = "font-size:11px;color:var(--text-subtle);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;flex:1;"
                });
            }
            row.Children.Add(nameWrap);

            if (_workspace != null && !entry.IsConflicted && !repo.IsUnavailable)
            {
                var acts = new Div { Class = "git-row-actions" };
                if (GitDiscardConfirmation.IsDiscardableEntry(capturedEntry))
                {
                    var dBtn = new Div
                    {
                        Class = "git-row-action-btn",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            TrackAction(ConfirmAndDiscardEntryAsync(capturedEntry));
                        }
                    };
                    dBtn.Attributes["title"] = LocalizationText.Get("gitw.discard-file");
                    dBtn.Children.Add(FluentIcon.Create(AppIcons.ArrowUndo, 12, muted));
                    acts.Children.Add(dBtn);
                }
                var sBtn = new Div
                {
                    Class = "git-row-action-btn",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        TrackAction(ApplyMutationAsync([entryPath], isStaged ? GitMutation.Unstage : GitMutation.Stage));
                    }
                };
                sBtn.Attributes["title"] = LocalizationText.Get(isStaged ? "gitw.unstage-file" : "gitw.stage-file");
                sBtn.Children.Add(FluentIcon.Create(isStaged ? AppIcons.Subtract : AppIcons.Plus, 12, muted));
                acts.Children.Add(sBtn);
                row.Children.Add(acts);
            }

            section.Children.Add(row);
        }

        return section;
    }

    private Node BuildHistoryList(GitRepositorySummary? repo)
    {
        var wrap = new Div { Style = "flex:1;overflow-y:auto;padding:0 6px 8px 6px;display:flex;flex-direction:column;gap:2px;" };
        if (repo == null || _workspace == null)
        {
            wrap.Children.Add(new Span("当前模式暂不支持提交历史查询") { Style = "font-size:12px;color:var(--text-muted);padding:12px 8px;" });
            return wrap;
        }

        var scopeRow = new Div { Style = "padding:2px 4px 6px 4px;display:flex;flex-direction:row;align-items:center;" };
        if (!string.IsNullOrEmpty(_fileHistoryPath))
        {
            var chip = new Div { Class = "git-scope-chip" };
            chip.Children.Add(FluentIcon.Create(AppIcons.File, 10, ThemeStylesheet.IsDark ? "#8AB4FF" : "#2463D4"));
            chip.Children.Add(new Span(LocalizationText.Get("gitw.history-file-scope", Path.GetFileName(_fileHistoryPath)))
            {
                Style = "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;max-width:210px;"
            });
            chip.Children.Add(GlobalControls.Button(
                null,
                () => TrackAction(ClearFileHistoryAsync()),
                "ghost",
                iconPath: AppIcons.Close,
                iconSize: 10,
                title: LocalizationText.Get("gitw.clear-file-history"),
                isIconOnly: true));
            scopeRow.Children.Add(chip);
        }
        else
        {
            scopeRow.Children.Add(new Span(LocalizationText.Get("gitw.history-repo-scope"))
            {
                Style = "font-size:11px;color:var(--text-muted);"
            });
        }
        wrap.Children.Add(scopeRow);

        if (_commits.Count == 0)
        {
            wrap.Children.Add(new Span(!string.IsNullOrEmpty(_fileHistoryPath)
                ? LocalizationText.Get("gitw.history-file-empty")
                : "暂无提交记录")
            {
                Style = "font-size:12px;color:var(--text-muted);padding:12px 8px;"
            });
            return wrap;
        }

        foreach (var commit in _commits)
        {
            var sel = _selectedCommitId == commit.Id;
            var c = commit;
            var card = new Div
            {
                Class = sel ? "git-commit-row selected" : "git-commit-row",
                OnClick = _ =>
                {
                    var t = SelectCommitAsync(repo.Root, c);
                    GC.KeepAlive(t);
                },
                OnPointerDown = e =>
                {
                    if (e.Button != global::AwAUI.Platform.PointerButtons.Right) return;
                    e.StopPropagation();
                    if (_selectedCommitId != c.Id)
                    {
                        var t = SelectCommitAsync(repo.Root, c);
                        GC.KeepAlive(t);
                    }
                    OpenContextMenu(BuildCommitContextMenuItems(c), e.Position.X, e.Position.Y);
                }
            };
            card.Attributes["title"] = commit.Subject;
            card.Children.Add(new Span(commit.Subject)
            {
                Style = "font-size:13px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            var meta = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;" };
            meta.Children.Add(new Span($"{commit.Author} · {commit.Date.ToLocalTime():MM-dd HH:mm}")
            {
                Style = "font-size:11px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            meta.Children.Add(new Span(commit.ShortId)
            {
                Style = "font-family:var(--font-mono);font-size:11px;color:var(--text-subtle);flex-shrink:0;"
            });
            card.Children.Add(meta);
            wrap.Children.Add(card);

            if (sel && _commitFiles.Count > 0)
            {
                var filesBox = new Div { Style = "margin:2px 0 6px 10px;padding-left:8px;border-left:1px solid var(--workspace-divider);display:flex;flex-direction:column;gap:1px;" };
                foreach (var cf in _commitFiles.Take(40))
                {
                    var fPath = cf.Path;
                    var fSel = _selectedCommitFilePath == fPath;
                    var fRow = new Div
                    {
                        Class = fSel ? "git-file-row selected" : "git-file-row",
                        Style = "min-height:26px;",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            var t = LoadCommitFileDiffAsync(repo.Root, c.Id, fPath);
                            GC.KeepAlive(t);
                        },
                        OnPointerDown = e =>
                        {
                            if (e.Button != global::AwAUI.Platform.PointerButtons.Right) return;
                            e.StopPropagation();
                            if (_selectedCommitFilePath != fPath)
                            {
                                var t = LoadCommitFileDiffAsync(repo.Root, c.Id, fPath);
                                GC.KeepAlive(t);
                            }
                            OpenContextMenu(BuildCommitFileContextMenuItems(fPath), e.Position.X, e.Position.Y);
                        }
                    };
                    fRow.Children.Add(new Span(cf.StatusText) { Class = $"git-status-badge {StatusBadgeClass(cf.StatusText)}" });
                    fRow.Children.Add(new Span(cf.Name) { Style = "font-size:12px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
                    filesBox.Children.Add(fRow);
                }
                wrap.Children.Add(filesBox);
            }
        }

        if (_historyHasMore)
        {
            wrap.Children.Add(GlobalControls.Button("加载更多", () =>
            {
                var t = LoadHistoryAsync(repo.Root, append: true);
                GC.KeepAlive(t);
            }, "secondary", compact: true));
        }

        return AppScrollArea.Wrap(wrap, key: "git-history-scroll");
    }

    private Node BuildDiffPane(GitRepositorySummary? repo, bool dark)
    {
        var accent = dark ? "#8AB4FF" : "#2463D4";
        var right = new Div { Style = "flex:1;display:flex;flex-direction:column;min-width:0;min-height:0;overflow:hidden;background:var(--workspace-content-bg);" };

        var diffHdr = new Div { Class = "git-diff-header" };
        if (_hasDiff)
        {
            diffHdr.Children.Add(new Span(_selectedChangeStatus) { Class = $"git-status-badge {StatusBadgeClass(_selectedChangeStatus)}" });
            diffHdr.Children.Add(new Span(_diffTitle)
            {
                Style = "flex:1;min-width:0;font-family:var(--font-mono);font-size:12px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            if (_diffAdded > 0 || _diffRemoved > 0)
            {
                diffHdr.Children.Add(new Span($"+{_diffAdded}") { Style = "font-family:var(--font-mono);font-size:11px;font-weight:600;color:var(--success);" });
                diffHdr.Children.Add(new Span($"-{_diffRemoved}") { Style = "font-family:var(--font-mono);font-size:11px;font-weight:600;color:var(--danger);" });
            }

            var modeTrack = new Div { Class = "git-filter-track", Style = "width:104px;flex-shrink:0;" };
            modeTrack.Children.Add(new Div
            {
                Class = _sideBySide ? "git-filter-btn active" : "git-filter-btn",
                OnClick = _ => { _sideBySide = true; Invalidate(); },
                Children = { new Span("并排") }
            });
            modeTrack.Children.Add(new Div
            {
                Class = !_sideBySide ? "git-filter-btn active" : "git-filter-btn",
                OnClick = _ => { _sideBySide = false; Invalidate(); },
                Children = { new Span("行内") }
            });
            diffHdr.Children.Add(modeTrack);

            if (repo != null && _workspace != null && _activeTab == "changes" && GetSelectedChangeEntry() is { IsConflicted: false } selectedEntry)
            {
                var p = selectedEntry.Path;
                var staged = selectedEntry.Staged;
                diffHdr.Children.Add(GlobalControls.Button(staged ? "取消暂存" : "暂存",
                    () => TrackAction(ApplyMutationAsync([p], staged ? GitMutation.Unstage : GitMutation.Stage)),
                    "secondary", compact: true));
            }

            if (repo != null && !string.IsNullOrEmpty(ResolveActiveRelativePath()))
            {
                diffHdr.Children.Add(GlobalControls.Button(
                    null,
                    () => TrackAction(RevealFileAsync(null)),
                    "ghost",
                    iconPath: AppIcons.Location,
                    iconSize: 13,
                    title: LocalizationText.Get("gitw.show-in-files"),
                    isIconOnly: true));
                diffHdr.Children.Add(GlobalControls.Button(
                    null,
                    () => TrackAction(CopyRelativePathAsync(null)),
                    "ghost",
                    iconPath: AppIcons.Copy,
                    iconSize: 13,
                    title: LocalizationText.Get("gitw.copy-rel-path"),
                    isIconOnly: true));
                diffHdr.Children.Add(GlobalControls.Button(
                    LocalizationText.Get("gitw.file-history"),
                    () => TrackAction(ShowFileHistoryAsync(null)),
                    "ghost",
                    compact: true,
                    iconPath: AppIcons.History,
                    iconSize: 12,
                    title: LocalizationText.Get("gitw.file-history-hint")));
            }
        }
        else
        {
            diffHdr.Children.Add(new Span("差异预览")
            {
                Style = "font-size:12px;font-weight:500;color:var(--text-muted);"
            });
        }
        right.Children.Add(diffHdr);

        if (_hasCommitBanner && _selectedCommit is { } activeCommit)
        {
            var banner = new Div { Class = "git-commit-banner" };
            var info = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;min-width:0;flex:1;" };
            info.Children.Add(new Span(activeCommit.Subject)
            {
                Style = "font-size:12.5px;font-weight:600;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;max-width:440px;"
            });
            info.Children.Add(new Span($"{activeCommit.Author} · {activeCommit.Date.ToLocalTime():MM-dd HH:mm}")
            {
                Style = "font-size:11px;color:var(--text-muted);white-space:nowrap;flex-shrink:0;"
            });
            banner.Children.Add(info);

            var copyHashBtn = GlobalControls.Button(
                activeCommit.ShortId,
                () => TrackAction(CopyCommitHashAsync(activeCommit)),
                "ghost",
                compact: true,
                iconPath: AppIcons.Copy,
                iconSize: 12,
                title: LocalizationText.Get("gitw.copy-hash"));
            banner.Children.Add(copyHashBtn);
            right.Children.Add(banner);
        }

        if (!_hasDiff)
        {
            var empty = new Div
            {
                Style = "flex:1;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;padding:24px;"
            };
            var iconBox = new Div
            {
                Style = "width:48px;height:48px;border-radius:10px;background:var(--surface-muted);display:flex;align-items:center;justify-content:center;"
            };
            iconBox.Children.Add(FluentIcon.Create(AppIcons.FileCode, 22, accent));
            empty.Children.Add(iconBox);
            empty.Children.Add(new Span("未选择差异") { Style = "font-size:13px;font-weight:600;color:var(--text-primary);" });
            empty.Children.Add(new Span("在左侧选择变更文件或提交以查看实时差异") { Style = "font-size:12px;color:var(--text-muted);" });
            right.Children.Add(empty);
            return right;
        }

        right.Children.Add(new global::AwA.Arc.DiffEditor
        {
            OriginalText = _diffOriginal,
            ModifiedText = _diffModified,
            LanguageId = _diffLanguage,
            RenderSideBySide = _sideBySide,
            IsReadOnly = true,
            FontSize = 12,
            InlineStyle = "flex:1;width:100%;height:100%;min-height:0;"
        });
        return right;
    }

    private void OpenAddRepositoryDialog()
    {
        if (OnAddRepositoryRequest != null)
        {
            OnAddRepositoryRequest();
            return;
        }
        AwModalHost.Show(
            "添加 Git 仓库",
            close => new AddGitRepositoryModalContent(
                _currentPath,
                async repoPath =>
                {
                    if (_workspace != null)
                    {
                        await _workspace.AddRepositoriesAsync([repoPath]).ConfigureAwait(false);
                        await _workspace.RefreshAsync(repoPath).ConfigureAwait(false);
                    }
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_workspace != null)
                            SyncReposFromWorkspace();
                        else if (!_repos.Any(r => string.Equals(r.Root, repoPath, StringComparison.OrdinalIgnoreCase)))
                            _repos.Add(new GitRepositorySummary(
                                repoPath,
                                GitRepositorySummary.RepositoryName(repoPath),
                                "", 0, 0, [], true, false, false, null, DateTimeOffset.Now, false));
                        SetSelectedRoot(repoPath);
                        ClearDiff();
                        ToastManager.Show($"已添加仓库「{GitRepositorySummary.RepositoryName(repoPath)}」", "success", 1600);
                        if (IsMounted) Invalidate();
                        close();
                    });
                },
                close),
            width: 480,
            maxHeight: 260);
    }

    private void OpenCommitHistoryDialog(GitRepositorySummary? repo)
    {
        if (repo == null)
        {
            ToastManager.Show("请先选择一个 Git 仓库", "info", 1500);
            return;
        }
        if (_workspace == null)
        {
            AwCoreDialogs.ShowGitHistory($"{repo.Name} · 提交历史", []);
            return;
        }
        var task = LoadAndShowHistoryDialogAsync(repo);
        GC.KeepAlive(task);
    }

    private async Task LoadAndShowHistoryDialogAsync(GitRepositorySummary repo)
    {
        try
        {
            var page = await _workspace!.GetHistoryAsync(repo.Root, null, 0).ConfigureAwait(false);
            var items = page.Commits
                .Select(c => (c.Id, c.Subject, c.Author, c.Date.ToLocalTime().ToString("yyyy-MM-dd HH:mm")))
                .ToList();
            Dispatcher.UIThread.Post(() =>
                AwCoreDialogs.ShowGitHistory($"{repo.Name} · 提交历史", items));
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
                ToastManager.Show($"加载提交历史失败：{ex.Message}", "error"));
        }
    }

    private sealed class AddGitRepositoryModalContent : global::AwAUI.UI.Component
    {
        private readonly Func<string, Task> _onConfirm;
        private readonly Action _onCancel;
        private string _path;
        private string? _error;
        private bool _submitting;

        public AddGitRepositoryModalContent(string initialPath, Func<string, Task> onConfirm, Action onCancel)
        {
            _path = string.IsNullOrWhiteSpace(initialPath) ? "" : initialPath;
            _onConfirm = onConfirm;
            _onCancel = onCancel;
        }

        private void Submit()
        {
            if (_submitting) return;
            var raw = _path.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                _error = "请输入本地 Git 仓库目录路径。";
                Invalidate();
                return;
            }
            string full;
            try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw)); }
            catch
            {
                _error = "路径格式无效。";
                Invalidate();
                return;
            }
            if (!Directory.Exists(full))
            {
                _error = "未找到该目录，请检查路径是否存在。";
                Invalidate();
                return;
            }
            var dotGit = Path.Combine(full, ".git");
            if (!Directory.Exists(dotGit) && !File.Exists(dotGit))
            {
                _error = "该目录不是 Git 仓库（缺少 .git 目录或文件）。";
                Invalidate();
                return;
            }
            _error = null;
            _submitting = true;
            Invalidate();
            var task = RunSubmitAsync(full);
            GC.KeepAlive(task);
        }

        private async Task RunSubmitAsync(string fullPath)
        {
            try
            {
                await _onConfirm(fullPath).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _submitting = false;
                    _error = $"添加失败：{ex.Message}";
                    if (IsMounted) Invalidate();
                });
            }
        }

        protected override Node Build()
        {
            var root = new Div { Style = "display:flex;flex-direction:column;gap:12px;padding:16px;" };
            var group = new Div { Class = "settings-group" };
            var row = new Div { Class = "settings-row", Style = "padding:8px 12px;gap:10px;min-height:42px;" };
            row.Children.Add(new Span("仓库路径") { Style = "width:68px;flex-shrink:0;font-size:12.5px;color:var(--text-primary);" });
            row.Children.Add(new global::AwAUI.UI.Input
            {
                Class = "settings-inline-input",
                Style = "flex:1;font-family:var(--font-mono);font-size:12px;",
                Placeholder = "/path/to/repository",
                Value = _path,
                OnInput = e => { _path = e.Value ?? ""; if (_error != null) { _error = null; Invalidate(); } },
                OnSubmit = _ => Submit()
            });
            group.Children.Add(row);
            root.Children.Add(group);

            if (!string.IsNullOrEmpty(_error))
            {
                root.Children.Add(new Span(_error)
                {
                    Style = "font-size:11.5px;color:var(--danger);padding:0 4px;"
                });
            }

            var actions = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;padding-top:2px;" };
            actions.Children.Add(GlobalControls.Button("取消", _onCancel, "secondary", compact: true));
            actions.Children.Add(GlobalControls.Button(_submitting ? "正在添加…" : "添加", Submit, "primary", compact: true));
            root.Children.Add(actions);
            return root;
        }
    }

    private static string StatusBadgeClass(string status) => status switch
    {
        "A" => "added",
        "D" => "deleted",
        "R" => "renamed",
        "U" or "?" => "untracked",
        "!" or "C" => "conflict",
        _ => ""
    };

    private static GitPathState MapStatusFallback(string path, string status)
    {
        var s = status.ToLowerInvariant();
        if (s.Contains("untrack")) return new GitPathState(path, '?', '?');
        if (s.Contains("staged") || s.Contains("added")) return new GitPathState(path, 'A', ' ');
        if (s.Contains("delet")) return new GitPathState(path, ' ', 'D');
        return new GitPathState(path, ' ', 'M');
    }

    private static (string Original, string Modified, int Added, int Removed) SplitUnifiedDiff(string diff)
    {
        if (string.IsNullOrWhiteSpace(diff))
            return ("", "", 0, 0);

        var orig = new StringBuilder();
        var mod = new StringBuilder();
        var added = 0;
        var removed = 0;
        var sawHunk = false;

        foreach (var rawLine in diff.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (rawLine.StartsWith("@@", StringComparison.Ordinal)) { sawHunk = true; continue; }
            if (!sawHunk) continue;
            if (rawLine.StartsWith("\\ No newline", StringComparison.Ordinal)) continue;
            if (rawLine.StartsWith("diff --git ", StringComparison.Ordinal) ||
                rawLine.StartsWith("index ", StringComparison.Ordinal) ||
                rawLine.StartsWith("--- ", StringComparison.Ordinal) ||
                rawLine.StartsWith("+++ ", StringComparison.Ordinal))
                continue;

            if (rawLine.StartsWith('+')) { mod.AppendLine(rawLine[1..]); added++; }
            else if (rawLine.StartsWith('-')) { orig.AppendLine(rawLine[1..]); removed++; }
            else if (rawLine.StartsWith(' '))
            {
                var content = rawLine[1..];
                orig.AppendLine(content);
                mod.AppendLine(content);
            }
            else if (rawLine.Length > 0)
            {
                orig.AppendLine(rawLine);
                mod.AppendLine(rawLine);
            }
        }

        if (!sawHunk) return ("", diff, 0, 0);
        return (orig.ToString().TrimEnd('\n'), mod.ToString().TrimEnd('\n'), added, removed);
    }

    private static string DetectLanguageId(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".cs" => "csharp",
        ".ts" or ".tsx" => "typescript",
        ".js" or ".jsx" or ".mjs" => "javascript",
        ".json" => "json",
        ".xml" or ".axaml" or ".csproj" or ".props" or ".targets" => "xml",
        ".md" or ".markdown" => "markdown",
        ".py" => "python",
        ".sh" or ".zsh" or ".bash" => "shell",
        ".css" => "css",
        ".html" or ".htm" => "html",
        ".yml" or ".yaml" => "yaml",
        ".sql" => "sql",
        ".go" => "go",
        ".rs" => "rust",
        ".swift" => "swift",
        _ => "plaintext"
    };
}
