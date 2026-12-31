using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;

namespace MacExplorer.AwAUI.Views;

public sealed partial class MainShellView
{
    public interface IPageSearchTarget
    {
        string CurrentPath { get; }
        bool IsSearchMode { get; }
        string SearchQuery { get; }
        string SearchScopeSummary { get; }
        string SearchScopePath { get; }
        bool IsHomePage { get; }
        bool IsAiTextSearchPage { get; }
        bool IsAiView { get; }
        bool IsCustomWorkspacePage { get; }
        Task ExecuteSearchAsync(string query);
        Task ExitSearchAsync();
    }

    private sealed class FileListPageSearchTarget(FileListViewModel fileList) : IPageSearchTarget
    {
        public FileListViewModel FileList { get; } = fileList;
        public string CurrentPath => fileList.CurrentPath ?? string.Empty;
        public bool IsSearchMode => fileList.IsSearchMode;
        public string SearchQuery => fileList.SearchQuery ?? string.Empty;
        public string SearchScopeSummary => fileList.SearchScopeSummary ?? string.Empty;
        public string SearchScopePath => fileList.SearchScopePath ?? string.Empty;
        public bool IsHomePage => fileList.IsHomePage;
        public bool IsAiTextSearchPage => fileList.IsAiTextSearchPage;
        public bool IsAiView => fileList.IsAiView;
        public bool IsCustomWorkspacePage => fileList.IsCustomWorkspacePage;
        public Task ExecuteSearchAsync(string query) => fileList.SearchCommand.ExecuteAsync(query);
        public Task ExitSearchAsync() => fileList.ExitSearchAsync();
    }

    private readonly ConditionalWeakTable<FileListViewModel, FileListPageSearchTarget> _pageSearchTargets = new();
    private readonly Ref<Element> _pageSearchInputRef = new();
    private PageSearchController? _pageSearchController;
    private AiTextSearchChromeView? _mountedAiTextSearchChrome;
    private int _pageSearchFocusSeq;

    private PageSearchController PageSearch => _pageSearchController ??= new PageSearchController(
        getActivePage: () => ActivePage,
        getActiveTarget: () => ActiveList is { } fl ? GetPageSearchTarget(fl) : null,
        isNavCompact: IsNavCompactLayout,
        invalidate: PostInvalidateIfMounted,
        runTask: RunTask,
        focusHomeOmnibox: FocusHomeOmniboxFromPageSearch,
        focusAiSearchBox: FocusAiSearchBoxFromPageSearch,
        requestFocusInput: RequestFocusPageSearchInput,
        cancelPendingInputFocus: () => _pageSearchFocusSeq++,
        restoreFileListFocus: target =>
        {
            if (target is FileListPageSearchTarget flTarget)
                RestoreFileListFocusFromPageSearch(flTarget.FileList);
        },
        inputRef: _pageSearchInputRef);

    private FileListPageSearchTarget GetPageSearchTarget(FileListViewModel fl)
        => _pageSearchTargets.GetValue(fl, static list => new FileListPageSearchTarget(list));

    public void TogglePageSearch() => PageSearch.TogglePageSearch();

    public bool ClearPageSearch() => PageSearch.ClearPageSearch();

    public bool IsPageSearchExpanded(FileListViewModel fl)
        => fl != null && PageSearch.IsPageSearchExpanded(GetPageSearchTarget(fl));

    public void AddPageSearch(Div nav, FileListViewModel fl, bool isNavCompact, bool dark)
    {
        if (nav == null || fl == null) return;
        PageSearch.AddPageSearch(nav, GetPageSearchTarget(fl), isNavCompact, dark);
    }

    public Node BuildSearchSummary(FileListViewModel fl)
        => fl == null
            ? new Div { Key = "page-search-summary", Style = "display:none;" }
            : PageSearch.BuildSearchSummary(GetPageSearchTarget(fl));

    /// <summary>
    /// Runs a real FileListViewModel search from another shell surface (e.g., AI search handoff)
    /// while keeping per-tab page-search draft &amp; reentrancy state in sync.
    /// </summary>
    public void ExecutePageSearch(FileListViewModel fl, string query)
    {
        if (fl == null) return;
        PageSearch.SubmitQuery(GetPageSearchTarget(fl), query);
    }

    private bool IsNavCompactLayout()
    {
        const float navCompactBreakpoint = 1180f;
        var vpWidth = Root?.ViewportSize.Width ?? 0f;
        if (vpWidth > 0f)
        {
            var effectivePaneWidth = _paneLayout is PaneLayoutMode.SplitHorizontal or PaneLayoutMode.ThreePanes or PaneLayoutMode.Quad
                ? vpWidth * 0.5f
                : vpWidth;
            return effectivePaneWidth < navCompactBreakpoint;
        }
        return _pageSearchController?.LastObservedNavCompact ?? false;
    }

    private void FocusHomeOmniboxFromPageSearch()
    {
        if (_mountedHomeView != null)
        {
            _mountedHomeView.FocusOmnibox();
            return;
        }
        TryFocusFallbackSearchInput();
    }

    private bool FocusOwningAiTextSearchChrome()
    {
        var activeFl = ActiveList;
        var chrome = ActiveTabState.MountedAiTextSearchChrome;
        if (chrome == null && _mountedAiTextSearchChrome != null
            && ReferenceEquals(_mountedAiTextSearchChrome.FileList, activeFl))
        {
            chrome = _mountedAiTextSearchChrome;
        }
        if (chrome != null && ReferenceEquals(chrome.FileList, activeFl))
        {
            chrome.FocusSearchBox();
            return true;
        }
        return false;
    }

    private void FocusAiSearchBoxFromPageSearch()
    {
        _ = FocusOwningAiTextSearchChrome();
    }

    private void TryFocusFallbackSearchInput()
    {
        foreach (var rootEl in GetRootElements())
        {
            if (FindSearchInputElement(rootEl) is { } inputEl)
            {
                if (!inputEl.IsFocused) inputEl.Focus();
                inputEl.SelectAll();
                return;
            }
        }
    }

    private static InputElement? FindSearchInputElement(Element? el)
    {
        if (el == null) return null;
        if (el is InputElement ie) return ie;
        foreach (var child in el.Children)
        {
            if (FindSearchInputElement(child) is { } found)
                return found;
        }
        return null;
    }

    private void RequestFocusPageSearchInput(IPageSearchTarget target)
    {
        var seq = ++_pageSearchFocusSeq;
        if (TryFocusPageSearchInput(target))
            return;
        ScheduleFocusPageSearchInput(target, seq, attempt: 0);
    }

    private bool TryFocusPageSearchInput(IPageSearchTarget target)
    {
        if (target is FileListPageSearchTarget flTarget
            && (!ReferenceEquals(ActiveList, flTarget.FileList) || ActivePage != "Files" || flTarget.IsCustomWorkspacePage))
            return false;
        if (_pageSearchInputRef.Current is not InputElement inputEl)
            return false;
        if (!inputEl.IsFocused)
            inputEl.Focus();
        inputEl.SelectAll();
        var draft = PageSearch.GetDraft(target);
        var hasText = !string.IsNullOrEmpty(draft) || !string.IsNullOrEmpty(inputEl.Value);
        return inputEl.IsFocused && (!hasText || inputEl.SelectionEnd > inputEl.SelectionStart);
    }

    private void ScheduleFocusPageSearchInput(IPageSearchTarget target, int seq, int attempt)
    {
        var priority = attempt == 0 ? DispatcherPriority.Loaded : DispatcherPriority.Background;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || _pageSearchFocusSeq != seq) return;
            if (TryFocusPageSearchInput(target)) return;
            if (attempt < 5) ScheduleFocusPageSearchInput(target, seq, attempt + 1);
        }, priority);
    }

    private void RestoreFileListFocusFromPageSearch(FileListViewModel fl)
    {
        if (fl.ViewMode != ViewMode.Column && fl.ViewMode != ViewMode.Gallery && _mountedFileListView != null)
        {
            _mountedFileListView.FocusSurface();
            if (Root?.FocusManager.FocusedElement != _pageSearchInputRef.Current)
                return;
        }

        foreach (var rootEl in GetRootElements())
        {
            if (FindFocusableCanvas(rootEl) is { } canvas)
            {
                canvas.Focus();
                return;
            }
        }

        foreach (var rootEl in GetRootElements())
        {
            if (rootEl.IsFocusable)
            {
                rootEl.Focus();
                return;
            }
        }
    }

    private static Element? FindFocusableCanvas(Element? el)
    {
        if (el == null) return null;
        if (string.Equals(el.Tag, "canvas", StringComparison.OrdinalIgnoreCase) && el.IsFocusable)
            return el;
        foreach (var child in el.Children)
        {
            if (FindFocusableCanvas(child) is { } found)
                return found;
        }
        return null;
    }

    private void PostInvalidateIfMounted()
    {
        if (!IsMounted) return;
        if (Dispatcher.UIThread.CheckAccess())
            Invalidate();
        else
            Dispatcher.UIThread.Post(() => { if (IsMounted) Invalidate(); });
    }

    private static string LocPageSearch(string key, string fallback)
    {
        var text = LocalizationText.Get(key);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? fallback
            : text;
    }

    private static string LocPageSearchFmt(string key, string fallback, params object[] args)
    {
        var text = LocalizationText.Get(key, args);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? string.Format(fallback, args)
            : text;
    }

    /// <summary>
    /// Per-tab page search state machine &amp; UI builder shared by <see cref="MainShellView"/>
    /// and parity regression tests.
    /// </summary>
    public sealed class PageSearchController
    {
        private sealed class TabSearchState
        {
            public bool Initialized { get; set; }
            public string Draft { get; set; } = string.Empty;
            public bool IsExpanded { get; set; }
            public bool SuppressNextSubmit { get; set; }
            public string LastSyncedPath { get; set; } = string.Empty;
            public bool LastSyncedIsSearchMode { get; set; }
            public string LastSyncedSearchQuery { get; set; } = string.Empty;
            public int OperationGeneration { get; set; }
            public bool IsSearching { get; set; }
            public string? ActiveSearchQuery { get; set; }
            public bool IsRestoringSearch { get; set; }
        }

        private readonly ConditionalWeakTable<IPageSearchTarget, TabSearchState> _states = new();
        private readonly Func<string> _getActivePage;
        private readonly Func<IPageSearchTarget?> _getActiveTarget;
        private readonly Func<bool> _isNavCompact;
        private readonly Action _invalidate;
        private readonly Action<Task?> _runTask;
        private readonly Action _focusHomeOmnibox;
        private readonly Action _focusAiSearchBox;
        private readonly Action<IPageSearchTarget> _requestFocusInput;
        private readonly Action _cancelPendingInputFocus;
        private readonly Action<IPageSearchTarget> _restoreFileListFocus;
        private readonly Ref<Element> _inputRef;

        public bool? LastObservedNavCompact { get; private set; }

        public PageSearchController(
            Func<string> getActivePage,
            Func<IPageSearchTarget?> getActiveTarget,
            Func<bool> isNavCompact,
            Action invalidate,
            Action<Task?> runTask,
            Action focusHomeOmnibox,
            Action focusAiSearchBox,
            Action<IPageSearchTarget> requestFocusInput,
            Action cancelPendingInputFocus,
            Action<IPageSearchTarget> restoreFileListFocus,
            Ref<Element>? inputRef = null)
        {
            _getActivePage = getActivePage;
            _getActiveTarget = getActiveTarget;
            _isNavCompact = isNavCompact;
            _invalidate = invalidate;
            _runTask = runTask;
            _focusHomeOmnibox = focusHomeOmnibox;
            _focusAiSearchBox = focusAiSearchBox;
            _requestFocusInput = requestFocusInput;
            _cancelPendingInputFocus = cancelPendingInputFocus;
            _restoreFileListFocus = restoreFileListFocus;
            _inputRef = inputRef ?? new Ref<Element>();
        }

        private TabSearchState GetState(IPageSearchTarget target)
            => _states.GetValue(target, static _ => new TabSearchState());

        public string GetDraft(IPageSearchTarget target)
        {
            var state = GetState(target);
            SyncState(target, state);
            return state.Draft;
        }

        public bool IsPageSearchExpanded(IPageSearchTarget target)
        {
            if (target.IsCustomWorkspacePage) return false;
            var state = GetState(target);
            SyncState(target, state);
            if (!_isNavCompact())
            {
                state.IsExpanded = false;
                return false;
            }
            return state.IsExpanded;
        }

        public void TogglePageSearch()
        {
            var target = _getActiveTarget();
            var page = _getActivePage();
            if (string.Equals(page, "Home", StringComparison.Ordinal) || target?.IsHomePage == true)
            {
                _focusHomeOmnibox();
                return;
            }
            if (string.Equals(page, "Ai", StringComparison.Ordinal) || target?.IsAiTextSearchPage == true)
            {
                _focusAiSearchBox();
                return;
            }
            if (target == null || !string.Equals(page, "Files", StringComparison.Ordinal) || target.IsCustomWorkspacePage)
                return;

            var state = GetState(target);
            SyncState(target, state);
            if (!_isNavCompact())
            {
                _requestFocusInput(target);
                return;
            }

            state.IsExpanded = !state.IsExpanded;
            if (state.IsExpanded)
            {
                _invalidate();
                _requestFocusInput(target);
            }
            else
            {
                _cancelPendingInputFocus();
                _invalidate();
                _restoreFileListFocus(target);
            }
        }

        public bool ClearPageSearch()
        {
            var target = _getActiveTarget();
            var page = _getActivePage();
            if (target == null || !string.Equals(page, "Files", StringComparison.Ordinal) || target.IsCustomWorkspacePage)
                return false;

            var state = GetState(target);
            SyncState(target, state);
            if (string.IsNullOrEmpty(state.Draft) && !target.IsSearchMode && !state.IsExpanded)
                return false;

            ClearCore(target, state, collapseCompact: true, restoreFocus: true);
            return true;
        }

        public void SubmitQuery(IPageSearchTarget target, string query)
        {
            var state = GetState(target);
            SyncState(target, state);
            state.Draft = query ?? string.Empty;
            SubmitCore(target, state);
        }

        public void HandleInput(IPageSearchTarget target, string nextValue)
        {
            var state = GetState(target);
            SyncState(target, state);

            var hadQuery = !string.IsNullOrWhiteSpace(state.Draft);
            var hasQuery = !string.IsNullOrWhiteSpace(nextValue);
            state.Draft = nextValue;

            if (!hasQuery && target.IsSearchMode
                && !string.Equals(nextValue, target.SearchQuery, StringComparison.Ordinal))
            {
                _runTask(RestoreSearchOriginAsync(target, state));
            }

            if (hadQuery != hasQuery)
                _invalidate();
        }

        public void HandleSubmit(IPageSearchTarget target)
        {
            var state = GetState(target);
            SyncState(target, state);
            if (state.SuppressNextSubmit)
            {
                state.SuppressNextSubmit = false;
                return;
            }
            SubmitCore(target, state);
        }

        public void HandleKeyDown(
            IPageSearchTarget target,
            bool isNavCompact,
            string? key,
            global::AwAUI.Platform.PhysicalKey physicalKey,
            global::AwAUI.Platform.KeyModifiers modifiers,
            bool isComposing,
            Action? preventDefault,
            Action? stopPropagation)
        {
            if (physicalKey == global::AwAUI.Platform.PhysicalKey.Space
                || string.Equals(key, " ", StringComparison.Ordinal)
                || string.Equals(key, "Space", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "Spacebar", StringComparison.OrdinalIgnoreCase))
            {
                stopPropagation?.Invoke();
                return;
            }

            if (isComposing)
                return;

            var primaryMod = OperatingSystem.IsMacOS()
                ? global::AwAUI.Platform.KeyModifiers.Meta
                : global::AwAUI.Platform.KeyModifiers.Control;
            if (modifiers == primaryMod
                && (string.Equals(key, "f", StringComparison.OrdinalIgnoreCase)
                    || physicalKey == global::AwAUI.Platform.PhysicalKey.KeyF))
            {
                preventDefault?.Invoke();
                stopPropagation?.Invoke();
                TogglePageSearch();
                return;
            }

            var state = GetState(target);
            SyncState(target, state);

            var isEnter = string.Equals(key, "Enter", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "Return", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "NumpadEnter", StringComparison.OrdinalIgnoreCase)
                || physicalKey == global::AwAUI.Platform.PhysicalKey.Enter;
            if (isEnter)
            {
                preventDefault?.Invoke();
                stopPropagation?.Invoke();
                state.SuppressNextSubmit = true;
                SubmitCore(target, state);
                return;
            }

            if (string.Equals(key, "Escape", StringComparison.OrdinalIgnoreCase)
                || physicalKey == global::AwAUI.Platform.PhysicalKey.Escape)
            {
                preventDefault?.Invoke();
                stopPropagation?.Invoke();
                ClearCore(target, state, collapseCompact: isNavCompact, restoreFocus: true);
            }
        }

        public void AddPageSearch(Div nav, IPageSearchTarget target, bool isNavCompact, bool dark)
        {
            LastObservedNavCompact = isNavCompact;
            if (target.IsCustomWorkspacePage)
                return;

            var state = GetState(target);
            SyncState(target, state);
            if (!isNavCompact && state.IsExpanded)
                state.IsExpanded = false;

            var searchExpanded = isNavCompact && state.IsExpanded;
            var targetId = RuntimeHelpers.GetHashCode(target);

            if (isNavCompact && !state.IsExpanded)
            {
                var toggleBtn = BuildNavButton(AppIcons.Search, LocPageSearch("ui.546", "搜索"), true, dark, () =>
                {
                    state.IsExpanded = true;
                    _invalidate();
                    _requestFocusInput(target);
                });
                toggleBtn.Key = $"page-search-toggle:{targetId}";
                nav.Children.Add(toggleBtn);
                return;
            }

            var searchStyle = searchExpanded
                ? "flex:1 1 0%;min-width:0;height:32px;display:flex;flex-direction:row;align-items:center;gap:6px;padding:0 10px;border-radius:8px;background:var(--surface-elevated);box-shadow:var(--shadow-control);box-sizing:border-box;"
                : "flex:0 0 220px;width:220px;max-width:220px;height:32px;display:flex;flex-direction:row;align-items:center;gap:6px;padding:0 10px;border-radius:8px;background:var(--surface-elevated);box-shadow:var(--shadow-control);box-sizing:border-box;";
            var search = new Div
            {
                Key = $"page-search-host:{targetId}",
                Style = searchStyle
            };
            search.Children.Add(FluentIcon.Create(AppIcons.Search, 12, dark ? "#9CA3AF" : "#6B7280"));
            search.Children.Add(new Input
            {
                Key = $"page-search-input:{targetId}",
                Ref = _inputRef,
                Class = "search-input",
                Placeholder = LocPageSearch("ui.547", "搜索此位置的文件"),
                Value = state.Draft,
                OnInput = e => HandleInput(target, e.Value ?? string.Empty),
                OnSubmit = _ => HandleSubmit(target),
                OnKeyDown = ke => HandleKeyDown(
                    target,
                    isNavCompact,
                    ke.Key,
                    ke.PhysicalKey,
                    ke.Modifiers,
                    ke.IsComposing,
                    ke.PreventDefault,
                    ke.StopPropagation)
            });

            if (!string.IsNullOrWhiteSpace(state.Draft) || target.IsSearchMode || searchExpanded)
            {
                var clearBtn = GlobalControls.Button(
                    null,
                    () => ClearCore(target, state, collapseCompact: isNavCompact, restoreFocus: true),
                    "ghost",
                    iconPath: AppIcons.Close,
                    iconSize: 10,
                    title: LocPageSearch("ui.548", "清除搜索"),
                    isIconOnly: true);
                clearBtn.Key = $"page-search-clear:{targetId}";
                search.Children.Add(clearBtn);
            }

            nav.Children.Add(search);
        }

        public Node BuildSearchSummary(IPageSearchTarget target)
        {
            var state = GetState(target);
            SyncState(target, state);

            if (!target.IsSearchMode)
                return new Div { Key = "page-search-summary", Style = "display:none;" };

            var bar = new Div
            {
                Key = "page-search-summary",
                Class = "workspace-search-summary",
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;padding:8px 12px;flex-shrink:0;min-width:0;"
            };

            var info = new Div
            {
                Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:3px;"
            };
            info.Children.Add(new Span(LocPageSearchFmt("搜索：{0}", "搜索：{0}", target.SearchQuery))
            {
                Style = "font-size:13px;line-height:18px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });

            var scopeWrap = new Div
            {
                Style = "min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            };
            if (!string.IsNullOrEmpty(target.SearchScopePath))
                scopeWrap.Attributes["title"] = target.SearchScopePath;
            scopeWrap.Children.Add(new Span(target.SearchScopeSummary)
            {
                Style = "font-size:12px;line-height:16px;color:var(--text-secondary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            info.Children.Add(scopeWrap);
            bar.Children.Add(info);

            var closeBtn = GlobalControls.Button(
                LocPageSearch("ui.549", "退出搜索"),
                () => ClearCore(target, state, collapseCompact: true, restoreFocus: true),
                "ghost",
                compact: true);
            closeBtn.Key = "page-search-summary-close";
            closeBtn.Style = string.IsNullOrEmpty(closeBtn.Style.Text)
                ? "flex-shrink:0;"
                : $"{closeBtn.Style.Text.TrimEnd(';')};flex-shrink:0;";
            bar.Children.Add(closeBtn);

            return bar;
        }

        private void SyncState(IPageSearchTarget target, TabSearchState state)
        {
            var currentPath = target.CurrentPath ?? string.Empty;
            var isSearchMode = target.IsSearchMode;
            var vmQuery = target.SearchQuery ?? string.Empty;

            if (!state.Initialized)
            {
                state.Initialized = true;
                state.LastSyncedPath = currentPath;
                state.LastSyncedIsSearchMode = isSearchMode;
                state.LastSyncedSearchQuery = vmQuery;
                if (string.IsNullOrEmpty(state.Draft) && !string.IsNullOrEmpty(vmQuery))
                    state.Draft = vmQuery;
                return;
            }

            var searchModeChanged = state.LastSyncedIsSearchMode != isSearchMode;
            var vmQueryChanged = !string.Equals(state.LastSyncedSearchQuery, vmQuery, StringComparison.Ordinal);
            var pathChanged = !string.IsNullOrEmpty(state.LastSyncedPath)
                && !string.Equals(state.LastSyncedPath, currentPath, StringComparison.Ordinal);

            if (searchModeChanged || vmQueryChanged)
            {
                if (isSearchMode)
                {
                    if (!string.IsNullOrEmpty(vmQuery) && !state.IsRestoringSearch)
                        state.Draft = vmQuery;
                }
                else if (!state.IsSearching)
                {
                    state.Draft = vmQuery;
                    state.IsExpanded = false;
                }
            }
            else if (pathChanged && !isSearchMode && !state.IsSearching)
            {
                state.Draft = string.Empty;
                state.IsExpanded = false;
                state.OperationGeneration++;
            }

            if (target.IsCustomWorkspacePage)
                state.IsExpanded = false;

            state.LastSyncedPath = currentPath;
            state.LastSyncedIsSearchMode = isSearchMode;
            state.LastSyncedSearchQuery = vmQuery;
        }

        private void SubmitCore(IPageSearchTarget target, TabSearchState state)
        {
            var query = state.Draft;
            if (string.IsNullOrWhiteSpace(query))
                return;
            if (state.IsSearching && string.Equals(state.ActiveSearchQuery, query, StringComparison.Ordinal))
                return;

            _runTask(ExecuteSearchAsync(target, state, query));
        }

        private async Task ExecuteSearchAsync(IPageSearchTarget target, TabSearchState state, string query)
        {
            var gen = ++state.OperationGeneration;
            state.IsSearching = true;
            state.ActiveSearchQuery = query;
            try
            {
                await target.ExecuteSearchAsync(query);
            }
            finally
            {
                if (state.OperationGeneration == gen)
                {
                    state.IsSearching = false;
                    state.ActiveSearchQuery = null;
                    state.LastSyncedIsSearchMode = target.IsSearchMode;
                    state.LastSyncedSearchQuery = target.SearchQuery ?? string.Empty;
                    state.LastSyncedPath = target.CurrentPath ?? string.Empty;
                    if (target.IsSearchMode && !string.IsNullOrEmpty(target.SearchQuery))
                        state.Draft = target.SearchQuery;
                    _invalidate();
                }
                else if (string.IsNullOrWhiteSpace(state.Draft) && target.IsSearchMode && !state.IsRestoringSearch)
                {
                    _runTask(RestoreSearchOriginAsync(target, state));
                }
            }
        }

        private void ClearCore(IPageSearchTarget target, TabSearchState state, bool collapseCompact, bool restoreFocus)
        {
            _cancelPendingInputFocus();
            var alreadyRestoringEmpty = state.IsRestoringSearch
                && !state.IsSearching
                && string.IsNullOrEmpty(state.Draft)
                && (!collapseCompact || !state.IsExpanded);
            if (alreadyRestoringEmpty)
            {
                if (restoreFocus)
                    _restoreFileListFocus(target);
                return;
            }

            state.OperationGeneration++;
            state.IsSearching = false;
            state.ActiveSearchQuery = null;
            state.Draft = string.Empty;
            if (collapseCompact)
                state.IsExpanded = false;

            _invalidate();
            if (restoreFocus)
                _restoreFileListFocus(target);

            if (target.IsSearchMode)
                _runTask(RestoreSearchOriginAsync(target, state));
        }

        private async Task RestoreSearchOriginAsync(IPageSearchTarget target, TabSearchState state)
        {
            if (state.IsRestoringSearch || !target.IsSearchMode)
                return;

            var gen = ++state.OperationGeneration;
            state.IsRestoringSearch = true;
            try
            {
                await target.ExitSearchAsync();
            }
            finally
            {
                state.IsRestoringSearch = false;
                if (state.OperationGeneration == gen)
                {
                    state.LastSyncedIsSearchMode = target.IsSearchMode;
                    state.LastSyncedSearchQuery = target.SearchQuery ?? string.Empty;
                    state.LastSyncedPath = target.CurrentPath ?? string.Empty;
                    _invalidate();
                }
            }
        }
    }
}
