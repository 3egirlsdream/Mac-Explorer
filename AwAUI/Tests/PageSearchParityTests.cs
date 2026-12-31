using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class PageSearchParityTests
{
    private sealed class FakePageSearchTarget : MainShellView.IPageSearchTarget
    {
        public string CurrentPath { get; set; } = "/Users/test/Desktop";
        public bool IsSearchMode { get; set; }
        public string SearchQuery { get; set; } = string.Empty;
        public string SearchScopeSummary { get; set; } = "在“Desktop”中搜索";
        public string SearchScopePath { get; set; } = "/Users/test/Desktop";
        public bool IsHomePage { get; set; }
        public bool IsAiTextSearchPage { get; set; }
        public bool IsAiView { get; set; }
        public bool IsCustomWorkspacePage => IsHomePage || IsAiTextSearchPage || CustomPageOverride;
        public bool CustomPageOverride { get; set; }

        public List<string> ExecutedQueries { get; } = [];
        public int ExitSearchCount { get; private set; }
        public Func<string, Task>? OnExecuteSearchAsync { get; set; }
        public Func<Task>? OnExitSearchAsync { get; set; }

        public async Task ExecuteSearchAsync(string query)
        {
            ExecutedQueries.Add(query);
            if (OnExecuteSearchAsync != null)
            {
                await OnExecuteSearchAsync(query).ConfigureAwait(false);
                return;
            }
            IsSearchMode = true;
            SearchQuery = query;
        }

        public async Task ExitSearchAsync()
        {
            ExitSearchCount++;
            if (OnExitSearchAsync != null)
            {
                await OnExitSearchAsync().ConfigureAwait(false);
                return;
            }
            IsSearchMode = false;
            SearchQuery = string.Empty;
        }
    }

    private sealed class TestHarness
    {
        public string ActivePage { get; set; } = "Files";
        public FakePageSearchTarget? ActiveTarget { get; set; }
        public bool IsCompact { get; set; }
        public int InvalidateCount { get; private set; }
        public int HomeFocusCount { get; private set; }
        public int AiFocusCount { get; private set; }
        public List<MainShellView.IPageSearchTarget> InputFocusRequests { get; } = [];
        public int CancelFocusCount { get; private set; }
        public List<MainShellView.IPageSearchTarget> RestoreFileListFocusCalls { get; } = [];
        public List<Task> TrackedTasks { get; } = [];
        public MainShellView.PageSearchController Controller { get; }

        public TestHarness(FakePageSearchTarget? initialTarget = null)
        {
            ActiveTarget = initialTarget ?? new FakePageSearchTarget();
            Controller = new MainShellView.PageSearchController(
                getActivePage: () => ActivePage,
                getActiveTarget: () => ActiveTarget,
                isNavCompact: () => IsCompact,
                invalidate: () => InvalidateCount++,
                runTask: t => { if (t != null) TrackedTasks.Add(t); },
                focusHomeOmnibox: () => HomeFocusCount++,
                focusAiSearchBox: () => AiFocusCount++,
                requestFocusInput: target => InputFocusRequests.Add(target),
                cancelPendingInputFocus: () => CancelFocusCount++,
                restoreFileListFocus: target => RestoreFileListFocusCalls.Add(target));
        }

        public async Task DrainTasksAsync()
        {
            while (TrackedTasks.Count > 0)
            {
                var batch = TrackedTasks.ToArray();
                TrackedTasks.Clear();
                await Task.WhenAll(batch);
            }
        }
    }

    private static IEnumerable<Node> Walk(Node node)
    {
        yield return node;
        if (node is Div div)
        {
            foreach (var child in div.Children)
            {
                foreach (var nested in Walk(child))
                    yield return nested;
            }
        }
    }

    private static string ExtractSpanText(Span span)
    {
        var type = span.GetType();
        if (type.GetProperty("Text")?.GetValue(span) is string t && !string.IsNullOrEmpty(t)) return t;
        if (type.GetProperty("Content")?.GetValue(span) is string c && !string.IsNullOrEmpty(c)) return c;
        if (type.GetProperty("Value")?.GetValue(span) is string v && !string.IsNullOrEmpty(v)) return v;
        if (type.GetProperty("Children")?.GetValue(span) is System.Collections.IEnumerable children)
        {
            var parts = new List<string>();
            foreach (var child in children)
            {
                if (child == null) continue;
                var ct = child.GetType();
                var text = ct.GetProperty("Text")?.GetValue(child) as string
                    ?? ct.GetProperty("Value")?.GetValue(child) as string
                    ?? ct.GetProperty("Content")?.GetValue(child) as string
                    ?? child.ToString();
                if (!string.IsNullOrEmpty(text)) parts.Add(text);
            }
            if (parts.Count > 0) return string.Concat(parts);
        }
        return span.ToString() ?? string.Empty;
    }

    [Fact]
    public void MainShellView_ExposesRequiredPageSearchApiAndFocusHooks()
    {
        var shellType = typeof(MainShellView);
        Assert.NotNull(shellType.GetMethod(nameof(MainShellView.TogglePageSearch), BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes));
        Assert.NotNull(shellType.GetMethod(nameof(MainShellView.ClearPageSearch), BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes));
        Assert.NotNull(shellType.GetMethod(nameof(MainShellView.IsPageSearchExpanded), BindingFlags.Public | BindingFlags.Instance, [typeof(FileListViewModel)]));
        Assert.NotNull(shellType.GetMethod(nameof(MainShellView.AddPageSearch), BindingFlags.Public | BindingFlags.Instance, [typeof(Div), typeof(FileListViewModel), typeof(bool), typeof(bool)]));
        Assert.NotNull(shellType.GetMethod(nameof(MainShellView.BuildSearchSummary), BindingFlags.Public | BindingFlags.Instance, [typeof(FileListViewModel)]));

        Assert.NotNull(typeof(HomeDashboardView).GetMethod(nameof(HomeDashboardView.FocusOmnibox), BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes));
        Assert.NotNull(typeof(AiSearchView).GetMethod(nameof(AiSearchView.FocusSearchBox), BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes));
        Assert.NotNull(typeof(AiSearchView).GetProperty(nameof(AiSearchView.OnBind), BindingFlags.Public | BindingFlags.Instance));

        // Calling FocusSearchBox on an unmounted AiSearchView must be safe.
        var aiView = new AiSearchView(_ => { });
        aiView.FocusSearchBox();
    }

    [Fact]
    public async Task TypingDoesNotFilterOrSearch_EnterExecutesSearchCommandOnce()
    {
        var target = new FakePageSearchTarget();
        var harness = new TestHarness(target);

        harness.Controller.HandleInput(target, "invoice");
        Assert.Equal("invoice", harness.Controller.GetDraft(target));
        Assert.Empty(target.ExecutedQueries);
        Assert.False(target.IsSearchMode);

        // Enter via KeyDown followed by Input.OnSubmit must only execute once.
        var prevented = false;
        var stopped = false;
        harness.Controller.HandleKeyDown(target, isNavCompact: false, "Enter", PhysicalKey.Enter, KeyModifiers.None, isComposing: false,
            preventDefault: () => prevented = true, stopPropagation: () => stopped = true);
        harness.Controller.HandleSubmit(target);
        await harness.DrainTasksAsync();

        Assert.True(prevented);
        Assert.True(stopped);
        Assert.Single(target.ExecutedQueries);
        Assert.Equal("invoice", target.ExecutedQueries[0]);
        Assert.True(target.IsSearchMode);
        Assert.Equal("invoice", target.SearchQuery);
    }

    [Fact]
    public void EnterDuringImeComposition_DoesNotTriggerSearch_AndSpaceStopsPropagation()
    {
        var target = new FakePageSearchTarget();
        var harness = new TestHarness(target);
        harness.Controller.HandleInput(target, "zhongwen");

        harness.Controller.HandleKeyDown(target, isNavCompact: false, "Enter", PhysicalKey.Enter, KeyModifiers.None, isComposing: true,
            preventDefault: null, stopPropagation: null);
        Assert.Empty(target.ExecutedQueries);

        var spaceStopped = false;
        harness.Controller.HandleKeyDown(target, isNavCompact: false, " ", PhysicalKey.Space, KeyModifiers.None, isComposing: false,
            preventDefault: null, stopPropagation: () => spaceStopped = true);
        Assert.True(spaceStopped);
    }

    [Fact]
    public async Task PerTabDraftsAreIsolated_AndNavigationClearsStaleDraft()
    {
        var tab1 = new FakePageSearchTarget { CurrentPath = "/Users/test/Desktop" };
        var tab2 = new FakePageSearchTarget { CurrentPath = "/Users/test/Documents" };
        var harness = new TestHarness(tab1);

        harness.Controller.HandleInput(tab1, "alpha");
        harness.ActiveTarget = tab2;
        harness.Controller.HandleInput(tab2, "beta");

        // Switching back preserves each tab's draft with zero cross-talk.
        harness.ActiveTarget = tab1;
        Assert.Equal("alpha", harness.Controller.GetDraft(tab1));
        Assert.Equal("beta", harness.Controller.GetDraft(tab2));

        // Submitting search on tab1 does not affect tab2.
        harness.Controller.HandleKeyDown(tab1, false, "Enter", PhysicalKey.Enter, KeyModifiers.None, false, null, null);
        await harness.DrainTasksAsync();
        Assert.True(tab1.IsSearchMode);
        Assert.False(tab2.IsSearchMode);
        Assert.Equal("beta", harness.Controller.GetDraft(tab2));

        // Navigating tab2 to another directory clears tab2's unsubmitted draft, leaving tab1 intact.
        tab2.CurrentPath = "/Users/test/Downloads";
        Assert.Equal(string.Empty, harness.Controller.GetDraft(tab2));
        Assert.Equal("alpha", harness.Controller.GetDraft(tab1));
    }

    [Fact]
    public async Task ClearingInputOrPressingEscape_ExitsSearchAndRestoresFocus()
    {
        var target = new FakePageSearchTarget();
        var harness = new TestHarness(target) { IsCompact = true };

        harness.Controller.TogglePageSearch();
        Assert.True(harness.Controller.IsPageSearchExpanded(target));
        harness.Controller.HandleInput(target, "readme");
        harness.Controller.HandleKeyDown(target, true, "Enter", PhysicalKey.Enter, KeyModifiers.None, false, null, null);
        await harness.DrainTasksAsync();
        Assert.True(target.IsSearchMode);

        // Escape inside input clears draft, collapses compact search, exits search, and restores file list focus.
        harness.Controller.HandleKeyDown(target, true, "Escape", PhysicalKey.Escape, KeyModifiers.None, false, null, null);
        await harness.DrainTasksAsync();

        Assert.Equal(string.Empty, harness.Controller.GetDraft(target));
        Assert.False(harness.Controller.IsPageSearchExpanded(target));
        Assert.False(target.IsSearchMode);
        Assert.Equal(1, target.ExitSearchCount);
        Assert.Single(harness.RestoreFileListFocusCalls);

        // Deleting all text in Input while in SearchMode also exits search (ExplorerWorkspaceView.OnSearchTextChanged parity).
        harness.Controller.HandleInput(target, "notes");
        harness.Controller.HandleKeyDown(target, false, "Enter", PhysicalKey.Enter, KeyModifiers.None, false, null, null);
        await harness.DrainTasksAsync();
        Assert.True(target.IsSearchMode);

        harness.Controller.HandleInput(target, string.Empty);
        await harness.DrainTasksAsync();
        Assert.False(target.IsSearchMode);
        Assert.Equal(2, target.ExitSearchCount);
    }

    [Fact]
    public async Task TogglePageSearch_RoutesHomeAiCustomAndCompactWideFiles()
    {
        var target = new FakePageSearchTarget();
        var harness = new TestHarness(target) { IsCompact = false };

        // Home page -> focuses Home omnibox.
        harness.ActivePage = "Home";
        target.IsHomePage = true;
        harness.Controller.TogglePageSearch();
        Assert.Equal(1, harness.HomeFocusCount);
        Assert.Empty(harness.InputFocusRequests);

        // AI page -> focuses AI search box.
        target.IsHomePage = false;
        harness.ActivePage = "Ai";
        target.IsAiTextSearchPage = true;
        harness.Controller.TogglePageSearch();
        Assert.Equal(1, harness.AiFocusCount);
        Assert.Empty(harness.InputFocusRequests);

        // Other custom pages (Settings/Disks/Network/Git) -> no-op.
        target.IsAiTextSearchPage = false;
        target.CustomPageOverride = true;
        harness.ActivePage = "Settings";
        harness.Controller.TogglePageSearch();
        Assert.Empty(harness.InputFocusRequests);

        // Wide Files -> focuses input without toggling visibility.
        target.CustomPageOverride = false;
        harness.ActivePage = "Files";
        harness.Controller.TogglePageSearch();
        Assert.Single(harness.InputFocusRequests);
        Assert.False(harness.Controller.IsPageSearchExpanded(target));

        // Compact Files -> expands & focuses, second toggle collapses & restores focus.
        harness.IsCompact = true;
        harness.Controller.TogglePageSearch();
        Assert.True(harness.Controller.IsPageSearchExpanded(target));
        Assert.Equal(2, harness.InputFocusRequests.Count);

        harness.Controller.TogglePageSearch();
        Assert.False(harness.Controller.IsPageSearchExpanded(target));
        Assert.Single(harness.RestoreFileListFocusCalls);

        // ClearPageSearch returns false when nothing is active, true when active.
        Assert.False(harness.Controller.ClearPageSearch());
        harness.Controller.HandleInput(target, "doc");
        Assert.True(harness.Controller.ClearPageSearch());
        await harness.DrainTasksAsync();
        Assert.Equal(string.Empty, harness.Controller.GetDraft(target));
    }

    [Fact]
    public async Task AddPageSearch_And_BuildSearchSummary_RenderExpectedControlsAndActions()
    {
        var target = new FakePageSearchTarget
        {
            CurrentPath = "/Users/test/Projects",
            SearchScopeSummary = "在“Projects”中搜索",
            SearchScopePath = "/Users/test/Projects"
        };
        var harness = new TestHarness(target) { IsCompact = true };

        // 1. Compact collapsed -> only toggle button, no Input; clicking expands & requests focus.
        var navCollapsed = new Div();
        harness.Controller.AddPageSearch(navCollapsed, target, isNavCompact: true, dark: false);
        Assert.DoesNotContain(Walk(navCollapsed), n => n is Input);
        var toggleBtn = Assert.Single(navCollapsed.Children.OfType<Div>());
        toggleBtn.OnClick?.Invoke(null!);
        Assert.True(harness.Controller.IsPageSearchExpanded(target));
        Assert.Single(harness.InputFocusRequests);

        // 2. Compact expanded -> stretched Input + clear button.
        var navExpanded = new Div();
        harness.Controller.AddPageSearch(navExpanded, target, isNavCompact: true, dark: false);
        var hostDiv = Assert.Single(navExpanded.Children.OfType<Div>());
        Assert.Contains("flex:1 1 0%", hostDiv.Style.Text);
        var input = Assert.Single(Walk(navExpanded).OfType<Input>());
        Assert.Equal("search-input", input.Class.Text);

        // 3. Wide mode resets IsExpanded and renders fixed 220px search box, hiding clear button when empty.
        harness.IsCompact = false;
        var navWide = new Div();
        harness.Controller.AddPageSearch(navWide, target, isNavCompact: false, dark: true);
        Assert.False(harness.Controller.IsPageSearchExpanded(target));
        var wideHost = Assert.Single(navWide.Children.OfType<Div>());
        Assert.Contains("width:220px", wideHost.Style.Text);
        Assert.DoesNotContain(Walk(navWide), n => n.Key?.ToString()?.StartsWith("page-search-clear:", StringComparison.Ordinal) == true);

        // 4. Summary is hidden when not searching.
        var hiddenSummary = Assert.IsType<Div>(harness.Controller.BuildSearchSummary(target));
        Assert.Contains("display:none", hiddenSummary.Style.Text);

        // 5. After search, summary shows query, scope, tooltip path, and close button that exits search.
        harness.Controller.SubmitQuery(target, "diagram");
        await harness.DrainTasksAsync();
        Assert.True(target.IsSearchMode);

        var summary = Assert.IsType<Div>(harness.Controller.BuildSearchSummary(target));
        Assert.Equal("workspace-search-summary", summary.Class.Text);
        var spans = Walk(summary).OfType<Span>().Select(ExtractSpanText).ToArray();
        Assert.Contains(spans, s => s.Contains("diagram", StringComparison.Ordinal));
        Assert.Contains(spans, s => s.Contains("Projects", StringComparison.Ordinal));
        Assert.Contains(Walk(summary).OfType<Div>(), d => d.Attributes["title"] == "/Users/test/Projects");

        var closeBtn = Assert.Single(Walk(summary).OfType<Div>(), d => d.Key == "page-search-summary-close");
        closeBtn.OnClick?.Invoke(null!);
        await harness.DrainTasksAsync();

        Assert.False(target.IsSearchMode);
        Assert.Equal(string.Empty, harness.Controller.GetDraft(target));
        Assert.Single(harness.RestoreFileListFocusCalls);
    }

    [Fact]
    public async Task AsyncReentrancy_GuardsDuplicateSearch_DuplicateExit_AndInFlightEscape()
    {
        var firstSearchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exitGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = new FakePageSearchTarget();
        target.OnExecuteSearchAsync = async q =>
        {
            await firstSearchGate.Task.ConfigureAwait(false);
            target.IsSearchMode = true;
            target.SearchQuery = q;
        };
        target.OnExitSearchAsync = async () =>
        {
            await exitGate.Task.ConfigureAwait(false);
            target.IsSearchMode = false;
            target.SearchQuery = string.Empty;
        };

        var harness = new TestHarness(target);

        // Duplicate Enter while same search is still in-flight must only run once.
        harness.Controller.HandleInput(target, "slow");
        harness.Controller.HandleKeyDown(target, false, "Enter", PhysicalKey.Enter, KeyModifiers.None, false, null, null);
        harness.Controller.HandleKeyDown(target, false, "Enter", PhysicalKey.Enter, KeyModifiers.None, false, null, null);
        Assert.Single(target.ExecutedQueries);

        // User hits Escape BEFORE the in-flight search finishes.
        harness.Controller.HandleKeyDown(target, false, "Escape", PhysicalKey.Escape, KeyModifiers.None, false, null, null);
        Assert.Equal(string.Empty, harness.Controller.GetDraft(target));

        // Now the stale search completes; stale completion must auto-exit search mode instead of sticking.
        firstSearchGate.SetResult();
        exitGate.SetResult();
        await harness.DrainTasksAsync();

        Assert.False(target.IsSearchMode);
        Assert.Equal(1, target.ExitSearchCount);

        // Duplicate Clear while ExitSearchAsync is in-flight must not invoke ExitSearchAsync twice.
        var exitGate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.OnExecuteSearchAsync = null;
        target.OnExitSearchAsync = async () =>
        {
            await exitGate2.Task.ConfigureAwait(false);
            target.IsSearchMode = false;
            target.SearchQuery = string.Empty;
        };

        harness.Controller.SubmitQuery(target, "second");
        await harness.DrainTasksAsync();
        Assert.True(target.IsSearchMode);

        Assert.True(harness.Controller.ClearPageSearch());
        Assert.True(harness.Controller.ClearPageSearch());
        Assert.Equal(2, target.ExitSearchCount); // incremented once more, not twice!

        exitGate2.SetResult();
        await harness.DrainTasksAsync();
        Assert.False(target.IsSearchMode);
    }
}
