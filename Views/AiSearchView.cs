using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Compact macOS AI Search view supporting all 5 modes:
/// 人物 (faces), 分类 (category), 地点 (location), 时间 (time), and 文字搜索 (OCR text with .tag-chip hot words).
/// </summary>
public sealed class AiSearchView : global::AwAUI.UI.Component
{
    private const string AiSheetName = "macexplorer.ai-search";
    private static bool _stylesRegistered;

    private static readonly (string Key, string Label, string IconPath)[] SearchModes =
    [
        ("faces", "人物", AppIcons.People),
        ("category", "分类", AppIcons.Grid),
        ("location", "地点", AppIcons.Location),
        ("time", "时间", AppIcons.Calendar),
        ("text", "文字搜索", AppIcons.FileText)
    ];

    private sealed record ModeFacetItem(string Key, string Label, int Count, string? TagType = null, int? ClusterId = null);

    private Action<string> _onSearch;
    private IServiceProvider? _services;
    private Action<string>? _onModeChanged;
    private string _requestedMode;
    private string _mode;
    private string _query = "";
    private bool _loaded;
    private bool _unmounted;
    private bool _loadingFacets;
    private bool _searching;
    private bool _hasSearched;
    private string? _searchedQuery;
    private string? _activeFacetKey;
    private string? _activeFacetLabel;
    private string? _statusHint;
    private string? _openStatusMessage;
    private List<ModeFacetItem> _facets = [];
    private List<string> _results = [];
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _facetCts;
    private int _facetLoadSeq;
    private int _searchSeq;
    private readonly Ref<Element> _searchInputRef = new();
    private int _searchFocusSeq;

    public Action<AiSearchView?>? OnBind { get; set; }

    internal Action<Action>? PostToUiForTesting { get; set; }
    internal Task? InFlightFacetTask { get; private set; }
    internal Task? InFlightSearchTask { get; private set; }
    internal string CurrentQuery => _query;
    internal IReadOnlyList<string> CurrentResults => _results;
    internal bool IsSearching => _searching;
    internal bool HasSearched => _hasSearched;
    internal int FacetCount => _facets.Count;
    internal string? OpenStatusMessage => _openStatusMessage;

    internal static PremiumFeature RequiredFeatureForMode(string? mode)
        => NormalizeMode(mode) == "text"
            ? PremiumFeature.ContentSearch
            : PremiumFeature.AiClassification;

    private static PremiumFeature RequiredFeatureForFacet(ModeFacetItem facet, string currentMode)
        => string.Equals(facet.TagType, "text", StringComparison.OrdinalIgnoreCase)
            || NormalizeMode(currentMode) == "text"
            ? PremiumFeature.ContentSearch
            : PremiumFeature.AiClassification;

    private bool CanApplyUiState => PostToUiForTesting != null ? !_unmounted : IsMounted;

    private void PostToUi(Action action)
    {
        if (PostToUiForTesting is { } custom)
        {
            custom(action);
            return;
        }
        Dispatcher.UIThread.Post(action);
    }

    static AiSearchView()
    {
        EnsureStyles();
    }

    internal static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate("""
.ai-search-card {
  border-radius: var(--radius-lg);
  background: var(--dialog-group-bg);
  box-shadow: var(--shadow-settings);
  padding: 12px 14px;
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.ai-mode-track {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  padding: 3px;
  gap: 2px;
  border-radius: var(--radius-lg);
  background: var(--settings-pill-track, var(--view-mode-bg));
  align-self: flex-start;
  flex-wrap: wrap;
}
.ai-mode-btn {
  height: 26px;
  padding: 0 11px;
  border-radius: 7px;
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  color: var(--text-secondary);
  cursor: pointer;
  white-space: nowrap;
  transition: background-color 110ms ease, color 110ms ease;
}
.ai-mode-btn:hover {
  color: var(--text-primary);
}
.ai-mode-btn.active {
  background: var(--settings-pill-active, var(--view-mode-selected));
  color: var(--text-primary);
  box-shadow: var(--shadow-pill-active);
  font-weight: 500;
}
.ai-search-bar {
  width: 100%;
  height: 36px;
  padding: 0 8px 0 12px;
  border-radius: var(--radius-lg);
  background: var(--surface-elevated);
  box-shadow: var(--shadow-control);
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
}
.tag-chip,
.ai-tag-chip {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  justify-content: center;
  gap: 6px;
  height: 26px;
  max-width: 220px;
  padding: 0 9px 0 11px;
  border-radius: var(--radius-full);
  background: var(--surface-elevated);
  box-shadow: var(--shadow-sm);
  color: var(--text-primary);
  font-size: 12px;
  cursor: pointer;
  transition: background-color 110ms ease, color 110ms ease;
}
.tag-chip:hover,
.ai-tag-chip:hover {
  background: var(--interaction-hover);
}
.tag-chip.active,
.ai-tag-chip.active {
  background: var(--interaction-selected);
  color: var(--accent);
}
.tag-chip .tag-label {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-weight: 500;
}
.tag-chip .tag-count {
  font-size: 10.5px;
  color: var(--text-muted);
  flex-shrink: 0;
}
.tag-chip.active .tag-count {
  color: var(--accent);
}
.ai-result-row {
  height: 32px;
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  padding: 0 8px;
  border-radius: var(--radius-md);
  cursor: pointer;
  transition: background-color 110ms ease;
}
.ai-result-row:hover {
  background: var(--interaction-hover);
}
""", AiSheetName);
    }

    public AiSearchView(Action<string> onSearch) : this(onSearch, null, "text", null) { }

    public AiSearchView(Action<string> onSearch, IServiceProvider? services, string initialMode = "text", Action<string>? onModeChanged = null)
    {
        _onSearch = onSearch;
        _services = services;
        _onModeChanged = onModeChanged;
        _requestedMode = NormalizeMode(initialMode);
        _mode = _requestedMode;
    }

    public string ActiveMode => _mode;

    public void FocusSearchBox()
    {
        var seq = ++_searchFocusSeq;
        if (TryFocusSearchInput())
            return;
        ScheduleFocusSearchInput(seq, attempt: 0);
    }

    private bool TryFocusSearchInput()
    {
        if (_searchInputRef.Current is not global::AwAUI.UI.InputElement inputEl)
            return false;
        if (!inputEl.IsFocused)
            inputEl.Focus();
        inputEl.SelectAll();
        var hasQuery = !string.IsNullOrEmpty(_query) || !string.IsNullOrEmpty(inputEl.Value);
        return inputEl.IsFocused && (!hasQuery || inputEl.SelectionEnd > inputEl.SelectionStart);
    }

    private void ScheduleFocusSearchInput(int seq, int attempt)
    {
        var priority = attempt == 0 ? DispatcherPriority.Loaded : DispatcherPriority.Background;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || _searchFocusSeq != seq) return;
            if (TryFocusSearchInput()) return;
            if (attempt < 5) ScheduleFocusSearchInput(seq, attempt + 1);
        }, priority);
    }

    public static string NormalizeMode(string? mode) => (mode ?? "").Trim().ToLowerInvariant() switch
    {
        "face" or "faces" or "people" or "person" or "人物" => "faces",
        "category" or "categories" or "object" or "scene" or "分类" => "category",
        "location" or "locations" or "place" or "places" or "地点" => "location",
        "time" or "date" or "dates" or "timeline" or "时间" or "日期" => "time",
        _ => "text"
    };

    public static string FromAiViewMode(AiViewMode mode) => mode switch
    {
        AiViewMode.People => "faces",
        AiViewMode.Categories => "category",
        AiViewMode.Locations => "location",
        AiViewMode.Dates => "time",
        _ => "text"
    };

    public static AiViewMode ToAiViewMode(string? mode) => NormalizeMode(mode) switch
    {
        "faces" => AiViewMode.People,
        "category" => AiViewMode.Categories,
        "location" => AiViewMode.Locations,
        "time" => AiViewMode.Dates,
        _ => AiViewMode.TextSearch
    };

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is AiSearchView;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
        => other is AiSearchView next
           && string.Equals(_requestedMode, next._requestedMode, StringComparison.Ordinal)
           && ReferenceEquals(_services, next._services);

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not AiSearchView next) return;
        _onSearch = next._onSearch;
        _services = next._services;
        _onModeChanged = next._onModeChanged;
        OnBind = next.OnBind;
        if (IsMounted) OnBind?.Invoke(this);

        if (!string.Equals(_requestedMode, next._requestedMode, StringComparison.Ordinal))
        {
            SwitchMode(next._requestedMode, notifyParent: false, promptUpgrade: false);
        }
    }

    internal void AdoptPropsForTesting(AiSearchView next) => AdoptProps(next);

    protected override void OnMount()
    {
        base.OnMount();
        _unmounted = false;
        OnBind?.Invoke(this);
        EnsureInitialLoad();
    }

    internal void TriggerInitialLoadForTesting()
    {
        _unmounted = false;
        EnsureInitialLoad();
    }

    private void EnsureInitialLoad()
    {
        if (!_loaded && FeatureAccess.CanUse(RequiredFeatureForMode(_mode)))
        {
            _loaded = true;
            StartFacetLoad(_mode, checkFeatureAccess: false);
        }
    }

    protected override void OnUnmount()
    {
        _unmounted = true;
        _searchFocusSeq++;
        OnBind?.Invoke(null);
        Interlocked.Increment(ref _facetLoadSeq);
        Interlocked.Increment(ref _searchSeq);
        CancelWithoutDispose(ref _searchCts);
        CancelWithoutDispose(ref _facetCts);
        base.OnUnmount();
    }

    private static void CancelWithoutDispose(ref CancellationTokenSource? field)
    {
        var previous = Interlocked.Exchange(ref field, null);
        if (previous == null) return;
        try { previous.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void SwitchMode(string mode, bool notifyParent = true, bool promptUpgrade = true)
    {
        var normalized = NormalizeMode(mode);
        if (string.Equals(_mode, normalized, StringComparison.Ordinal))
        {
            _requestedMode = normalized;
            return;
        }
        var requiredFeature = RequiredFeatureForMode(normalized);
        if (promptUpgrade && !FeatureAccess.TryUse(requiredFeature))
            return;

        _requestedMode = normalized;
        Interlocked.Increment(ref _searchSeq);
        CancelWithoutDispose(ref _searchCts);
        Interlocked.Increment(ref _facetLoadSeq);
        CancelWithoutDispose(ref _facetCts);

        _mode = normalized;
        _hasSearched = false;
        _searchedQuery = null;
        _activeFacetKey = null;
        _activeFacetLabel = null;
        _results = [];
        _facets = [];
        _statusHint = null;
        _openStatusMessage = null;
        _searching = false;
        if (IsMounted) Invalidate();
        if (notifyParent) _onModeChanged?.Invoke(normalized);
        if (CanApplyUiState && FeatureAccess.CanUse(requiredFeature))
        {
            _loaded = true;
            StartFacetLoad(normalized, checkFeatureAccess: false);
        }
        else
        {
            _loaded = false;
        }
    }

    private void StartFacetLoad(string mode, bool checkFeatureAccess = true)
    {
        if (checkFeatureAccess && !FeatureAccess.TryUse(RequiredFeatureForMode(mode)))
            return;
        InFlightFacetTask = LoadFacetsForModeAsync(mode);
    }

    private void TriggerSearch(string query, bool isFacetClick)
    {
        if (!FeatureAccess.TryUse(RequiredFeatureForMode(_mode)))
            return;
        InFlightSearchTask = RunSearchAsync(query, isFacetClick, checkFeatureAccess: false);
    }

    private void ClearSearch(bool refreshFacets = true)
    {
        Interlocked.Increment(ref _searchSeq);
        CancelWithoutDispose(ref _searchCts);

        _query = "";
        _searchedQuery = null;
        _hasSearched = false;
        _activeFacetKey = null;
        _activeFacetLabel = null;
        _results = [];
        _openStatusMessage = null;
        _searching = false;
        if (IsMounted) Invalidate();

        if (refreshFacets && CanApplyUiState && FeatureAccess.CanUse(RequiredFeatureForMode(_mode)))
            StartFacetLoad(_mode, checkFeatureAccess: false);
    }

    private void HandleSearchKeyDown(global::AwAUI.UI.KeyEvent ke)
    {
        if (string.Equals(ke.Key, "Escape", StringComparison.OrdinalIgnoreCase))
        {
            ke.StopPropagation();
            ClearSearch(refreshFacets: true);
        }
    }

    private void TriggerFilenameSearch()
    {
        var target = !string.IsNullOrWhiteSpace(_query) ? _query.Trim() : _searchedQuery;
        if (string.IsNullOrWhiteSpace(target))
            return;
        _onSearch(target);
    }

    private async Task LoadFacetsForModeAsync(string mode)
    {
        if (!FeatureAccess.CanUse(RequiredFeatureForMode(mode)))
            return;

        var seq = Interlocked.Increment(ref _facetLoadSeq);
        using var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _facetCts, cts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
        }
        var ct = cts.Token;

        _loadingFacets = true;
        PostToUi(() =>
        {
            if (IsMounted && Volatile.Read(ref _facetLoadSeq) == seq)
                Invalidate();
        });

        var ai = _services?.GetService<IAiTagService>();
        List<ModeFacetItem> items = [];
        string? hint = null;

        try
        {
            (items, hint) = await Task.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();
                var loaded = new List<ModeFacetItem>();
                string? statusHint = null;

                if (ai != null)
                {
                    switch (mode)
                    {
                        case "faces":
                        {
                            var clusters = await ai.GetAllFaceClustersAsync().ConfigureAwait(false);
                            loaded = clusters
                                .Select(c => new ModeFacetItem(
                                    $"face:{c.Id}",
                                    string.IsNullOrWhiteSpace(c.DisplayName) ? $"人物 {c.Id}" : c.DisplayName,
                                    c.FaceCount,
                                    "face",
                                    c.Id))
                                .ToList();
                            if (loaded.Count == 0) statusHint = "暂无已聚类的人物面孔";
                            break;
                        }
                        case "category":
                        {
                            var types = await ai.GetAllTagTypesAsync().ConfigureAwait(false);
                            var catTypes = types
                                .Where(t => !string.Equals(t, "text", StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(t, "text_summary", StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(t, "location", StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(t, "face", StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(t, "date", StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(t, "time", StringComparison.OrdinalIgnoreCase))
                                .ToList();
                            if (catTypes.Count == 0) catTypes = ["object", "scene", "category"];
                            foreach (var t in catTypes.Take(4))
                            {
                                ct.ThrowIfCancellationRequested();
                                var cats = await ai.GetCategoriesByTypeAsync(t).ConfigureAwait(false);
                                foreach (var cat in cats.Take(24))
                                {
                                    loaded.Add(new ModeFacetItem($"{cat.TagType}:{cat.TagValue}", cat.TagValue, cat.FileCount, cat.TagType));
                                }
                            }
                            if (loaded.Count == 0) statusHint = "暂无已索引的分类标签";
                            break;
                        }
                        case "location":
                        {
                            var locs = await ai.GetCategoriesByTypeAsync("location").ConfigureAwait(false);
                            loaded = locs
                                .Take(40)
                                .Select(c => new ModeFacetItem($"location:{c.TagValue}", c.TagValue, c.FileCount, "location"))
                                .ToList();
                            if (loaded.Count == 0) statusHint = "暂无包含地理位置的媒体索引";
                            break;
                        }
                        case "time":
                        {
                            var dateCats = await ai.GetCategoriesByTypeAsync("date").ConfigureAwait(false);
                            if (dateCats.Count == 0)
                                dateCats = await ai.GetCategoriesByTypeAsync("year").ConfigureAwait(false);
                            loaded = dateCats
                                .Take(36)
                                .Select(c => new ModeFacetItem($"{c.TagType}:{c.TagValue}", c.TagValue, c.FileCount, c.TagType))
                                .ToList();
                            if (loaded.Count == 0)
                                statusHint = "暂无已索引的日期标签";
                            break;
                        }
                        default:
                        {
                            var popular = await ai.GetPopularTextTagsAsync().ConfigureAwait(false);
                            if (popular.Count > 0)
                            {
                                loaded = popular
                                    .Select(t => new ModeFacetItem($"text:{t.TagValue}", t.TagValue, t.FileCount, "text"))
                                    .ToList();
                            }
                            else
                            {
                                statusHint = "还没有可搜索的识别内容";
                            }
                            break;
                        }
                    }
                }
                else
                {
                    statusHint = "AI 服务未启用";
                }

                return (loaded, statusHint);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            items = [];
            hint = "索引读取失败";
        }
        finally
        {
            Interlocked.CompareExchange(ref _facetCts, null, cts);
        }

        if (ct.IsCancellationRequested || Volatile.Read(ref _facetLoadSeq) != seq)
            return;

        PostToUi(() =>
        {
            if (!CanApplyUiState || Volatile.Read(ref _facetLoadSeq) != seq || !string.Equals(_mode, mode, StringComparison.Ordinal))
                return;
            _facets = items;
            _statusHint = hint;
            _loadingFacets = false;
            if (IsMounted) Invalidate();
        });
    }

    private void SelectFacet(ModeFacetItem facet)
    {
        if (!FeatureAccess.TryUse(RequiredFeatureForFacet(facet, _mode)))
            return;
        _activeFacetKey = facet.Key;
        _activeFacetLabel = facet.Label;
        _hasSearched = true;
        _openStatusMessage = null;
        if (_mode == "text")
        {
            _query = facet.Label;
            _searchedQuery = facet.Label;
        }
        else
        {
            _searchedQuery = null;
        }
        InFlightSearchTask = LoadFacetResultsAsync(facet, checkFeatureAccess: false);
    }

    private async Task LoadFacetResultsAsync(ModeFacetItem facet, bool checkFeatureAccess = true)
    {
        if (checkFeatureAccess && !FeatureAccess.TryUse(RequiredFeatureForFacet(facet, _mode)))
            return;

        var seq = Interlocked.Increment(ref _searchSeq);
        using var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _searchCts, cts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
        }
        var ct = cts.Token;

        var modeSnapshot = _mode;
        _searching = true;
        if (IsMounted) Invalidate();

        var ai = _services?.GetService<IAiTagService>();
        var found = new List<string>();
        try
        {
            found = await Task.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();
                var list = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (ai != null)
                {
                    if (facet.ClusterId is { } cid)
                    {
                        foreach (var p in await ai.GetFilePathsForClusterAsync(cid).ConfigureAwait(false))
                            if (seen.Add(p)) list.Add(p);
                    }
                    else if (modeSnapshot == "text" || string.Equals(facet.TagType, "text", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var p in await ai.SearchByTagAsync(facet.Label).ConfigureAwait(false))
                            if (seen.Add(p)) list.Add(p);
                    }
                    else if (!string.IsNullOrEmpty(facet.TagType))
                    {
                        foreach (var p in await ai.GetFilePathsForCategoryAsync(facet.TagType, facet.Label).ConfigureAwait(false))
                            if (seen.Add(p)) list.Add(p);
                    }
                }

                return list;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch { }
        finally
        {
            Interlocked.CompareExchange(ref _searchCts, null, cts);
        }

        if (ct.IsCancellationRequested || Volatile.Read(ref _searchSeq) != seq) return;
        PostToUi(() =>
        {
            if (!CanApplyUiState || Volatile.Read(ref _searchSeq) != seq || !string.Equals(_mode, modeSnapshot, StringComparison.Ordinal))
                return;
            _results = found;
            _searching = false;
            if (IsMounted) Invalidate();
        });
    }

    private async Task RunSearchAsync(string query, bool isFacetClick, bool checkFeatureAccess = true)
    {
        if (checkFeatureAccess && !FeatureAccess.TryUse(RequiredFeatureForMode(_mode)))
            return;

        var q = query.Trim();
        if (string.IsNullOrEmpty(q))
        {
            ClearSearch(refreshFacets: false);
            return;
        }

        var seq = Interlocked.Increment(ref _searchSeq);
        using var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _searchCts, cts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
        }
        var ct = cts.Token;

        var modeSnapshot = _mode;
        _searching = true;
        _hasSearched = true;
        _searchedQuery = q;
        _activeFacetKey = null;
        _activeFacetLabel = q;
        _openStatusMessage = null;
        if (IsMounted) Invalidate();

        var ai = _services?.GetService<IAiTagService>();
        var found = new List<string>();
        try
        {
            found = await Task.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();
                var list = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (ai != null)
                {
                    var tagType = modeSnapshot switch
                    {
                        "location" => "location",
                        "faces" => "face",
                        _ => null
                    };
                    var tagged = tagType == null
                        ? await ai.SearchByTagAsync(q).ConfigureAwait(false)
                        : await ai.SearchByTagAsync(q, tagType).ConfigureAwait(false);
                    foreach (var p in tagged)
                    {
                        if (seen.Add(p)) list.Add(p);
                    }
                }

                return list;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch { }
        finally
        {
            Interlocked.CompareExchange(ref _searchCts, null, cts);
        }

        if (ct.IsCancellationRequested || Volatile.Read(ref _searchSeq) != seq) return;
        PostToUi(() =>
        {
            if (!CanApplyUiState || Volatile.Read(ref _searchSeq) != seq || !string.Equals(_mode, modeSnapshot, StringComparison.Ordinal))
                return;
            _results = found;
            _searching = false;
            if (IsMounted) Invalidate();
        });
    }

    private static bool ExistsLocalPath(string? path)
        => !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path));

    private static string FormatMissingPathLabel(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "文件不存在或已移动";
        var trimmed = Path.TrimEndingDirectorySeparator(path.Trim());
        var displayName = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(displayName)) displayName = trimmed;
        return $"文件不存在或已移动：{displayName}";
    }

    private void ReportOpenStatus(string message)
    {
        _openStatusMessage = message;
        if (IsMounted)
        {
            if (PostToUiForTesting == null)
                ToastManager.Show(message, "warning");
            Invalidate();
        }
    }

    private void ClearOpenStatus()
    {
        if (_openStatusMessage == null) return;
        _openStatusMessage = null;
        if (IsMounted) Invalidate();
    }

    private void ObserveLauncherTask(Task task, string fallbackErrorMessage)
    {
        if (task.IsCompletedSuccessfully)
            return;

        if (task.IsFaulted)
        {
            _ = task.Exception;
            ReportOpenStatus(fallbackErrorMessage);
            return;
        }

        _ = task.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                _ = t.Exception;
                PostToUi(() =>
                {
                    if (!CanApplyUiState) return;
                    ReportOpenStatus(fallbackErrorMessage);
                });
            }
        }, TaskScheduler.Default);
    }

    private void OpenMatch(string path)
    {
        if (!ExistsLocalPath(path))
        {
            ReportOpenStatus(FormatMissingPathLabel(path));
            return;
        }

        var launcher = _services?.GetService<IApplicationLauncherService>();
        if (launcher == null)
        {
            ReportOpenStatus("打开服务不可用，暂时无法打开该项目");
            return;
        }

        ClearOpenStatus();
        try
        {
            var task = launcher.OpenFileAsync(path);
            ObserveLauncherTask(task, "无法打开该项目，服务暂时不可用");
        }
        catch
        {
            ReportOpenStatus("无法打开该项目，服务暂时不可用");
        }
    }

    private void RevealMatch(string path)
    {
        if (!ExistsLocalPath(path))
        {
            ReportOpenStatus(FormatMissingPathLabel(path));
            return;
        }

        var launcher = _services?.GetService<IApplicationLauncherService>();
        if (launcher == null)
        {
            ReportOpenStatus("打开服务不可用，暂时无法显示该项目");
            return;
        }

        ClearOpenStatus();
        try
        {
            var task = launcher.RevealInFinderAsync(path);
            ObserveLauncherTask(task, "无法在访达中显示该项目");
        }
        catch
        {
            ReportOpenStatus("无法在访达中显示该项目");
        }
    }

    private IReadOnlyList<string> FilteredResults()
    {
        var q = _query.Trim();
        if (string.IsNullOrEmpty(q) || string.Equals(_activeFacetLabel, q, StringComparison.OrdinalIgnoreCase))
            return _results;
        return _results
            .Where(p => Path.GetFileName(p).Contains(q, StringComparison.OrdinalIgnoreCase)
                || p.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private IReadOnlyList<ModeFacetItem> FilteredFacets()
    {
        var list = _facets;
        var q = _query.Trim();
        if (string.IsNullOrEmpty(q) || _mode == "text") return list;
        return list.Where(f => f.Label.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var muted = dark ? "#9AA3B2" : "#59606B";
        var facets = FilteredFacets();
        var filteredResults = FilteredResults();

        var page = new Div
        {
            Style = "flex:1;display:flex;flex-direction:column;gap:12px;padding:18px 22px;max-width:860px;width:100%;overflow-y:auto;",
            OnKeyDown = HandleSearchKeyDown
        };

        // Compact header + 5-mode segmented bar
        var hdr = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;flex-wrap:wrap;" };
        var titleWrap = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;" };
        titleWrap.Children.Add(FluentIcon.Create(AppIcons.Brain, 18, dark ? "#818CF8" : "#6366F1"));
        titleWrap.Children.Add(new Span("智能搜索") { Style = "font-size:18px;font-weight:500;color:var(--text-primary);" });
        hdr.Children.Add(titleWrap);

        var modeTrack = new Div { Class = "ai-mode-track" };
        foreach (var (key, label, iconPath) in SearchModes)
        {
            var isActive = string.Equals(_mode, key, StringComparison.Ordinal);
            var captured = key;
            var btn = new Div
            {
                Class = isActive ? "ai-mode-btn active" : "ai-mode-btn",
                OnClick = _ => SwitchMode(captured)
            };
            btn.Children.Add(FluentIcon.Create(iconPath, 13, isActive ? (dark ? "#93C5FD" : "#2463D4") : muted));
            btn.Children.Add(new Span(label));
            modeTrack.Children.Add(btn);
        }
        hdr.Children.Add(modeTrack);
        page.Children.Add(hdr);

        // Borderless light-shadow search bar
        var search = new Div { Class = "ai-search-bar" };
        search.Children.Add(FluentIcon.Create(AppIcons.Search, 14, muted));
        search.Children.Add(new global::AwAUI.UI.Input
        {
            Ref = _searchInputRef,
            Class = "search-input",
            Style = "font-size:13px;",
            Placeholder = ModePlaceholder(_mode),
            Value = _query,
            OnInput = e =>
            {
                var wasEmpty = string.IsNullOrEmpty(_query);
                _query = e.Value ?? "";
                var isEmpty = string.IsNullOrEmpty(_query);
                if (IsMounted && (_mode != "text" || _results.Count > 0 || wasEmpty != isEmpty))
                    Invalidate();
            },
            OnSubmit = _ => TriggerSearch(_query, isFacetClick: false),
            OnKeyDown = HandleSearchKeyDown
        });
        if (!string.IsNullOrEmpty(_query) || _hasSearched || _searching || !string.IsNullOrEmpty(_activeFacetKey))
        {
            search.Children.Add(GlobalControls.Button(
                null,
                () => ClearSearch(refreshFacets: true),
                "ghost",
                iconPath: AppIcons.Close,
                iconSize: 11,
                title: "清空",
                isIconOnly: true));
        }
        search.Children.Add(GlobalControls.Button("搜索", () => TriggerSearch(_query, isFacetClick: false), "secondary", compact: true));
        page.Children.Add(search);

        // Mode facet capsules (uses .tag-chip / .tag-label / .tag-count for 文字搜索 and matching capsules for other 4 modes)
        var chipCard = new Div { Class = "ai-search-card" };
        var chipHdr = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;" };
        chipHdr.Children.Add(new Span(ModeSectionTitle(_mode)) { Style = "font-size:11px;font-weight:600;color:var(--text-muted);" });
        if (!string.IsNullOrEmpty(_statusHint))
            chipHdr.Children.Add(new Span(_statusHint) { Style = "font-size:11px;color:var(--text-subtle);" });
        chipCard.Children.Add(chipHdr);

        if (_loadingFacets)
        {
            chipCard.Children.Add(new Span("正在加载索引…") { Style = "font-size:12px;color:var(--text-muted);padding:4px 0;" });
        }
        else if (facets.Count == 0)
        {
            chipCard.Children.Add(new Span(_mode == "text" ? "还没有可搜索的识别内容" : "当前模式暂无匹配项") { Style = "font-size:12px;color:var(--text-muted);padding:4px 0;" });
        }
        else
        {
            var chips = new Div { Style = "display:flex;flex-direction:row;flex-wrap:wrap;gap:6px;" };
            foreach (var facet in facets)
            {
                var captured = facet;
                var active = string.Equals(_activeFacetKey, facet.Key, StringComparison.Ordinal);
                var chip = new Div
                {
                    Class = active ? "tag-chip active" : "tag-chip",
                    OnClick = _ => SelectFacet(captured)
                };
                chip.Attributes["title"] = facet.Count > 0 ? $"{facet.Label} · {facet.Count} 个文件" : facet.Label;
                chip.Children.Add(new Span(facet.Label) { Class = "tag-label" });
                if (facet.Count > 0)
                    chip.Children.Add(new Span(facet.Count.ToString()) { Class = "tag-count" });
                chips.Children.Add(chip);
            }
            chipCard.Children.Add(chips);
        }
        page.Children.Add(chipCard);

        // Results card
        if (_searching || _hasSearched || filteredResults.Count > 0 || !string.IsNullOrWhiteSpace(_activeFacetLabel))
        {
            var resultCard = new Div { Class = "ai-search-card" };
            resultCard.Children.Add(new Span(_searching ? "正在检索…" : $"匹配结果 ({filteredResults.Count})")
            {
                Style = "font-size:11px;font-weight:600;color:var(--text-muted);"
            });

            if (!string.IsNullOrWhiteSpace(_openStatusMessage))
            {
                var statusBanner = new Div
                {
                    Class = "ai-open-status",
                    Style = $"display:flex;flex-direction:row;align-items:center;gap:6px;padding:6px 9px;border-radius:var(--radius-md);background:{(dark ? "rgba(251, 191, 36, 0.12)" : "rgba(206, 121, 0, 0.09)")};color:{(dark ? "#FCD34D" : "#9A5B00")};font-size:12px;"
                };
                statusBanner.Attributes["title"] = _openStatusMessage;
                statusBanner.Children.Add(FluentIcon.Create(AppIcons.Warning, 13, dark ? "#FBBF24" : "#CE7900"));
                statusBanner.Children.Add(new Span(_openStatusMessage)
                {
                    Style = "min-width:0;flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                resultCard.Children.Add(statusBanner);
            }

            if (_searching)
            {
                resultCard.Children.Add(new Span("正在查询 AI 索引…") { Style = "font-size:12px;color:var(--text-muted);padding:6px 0;" });
            }
            else if (filteredResults.Count == 0)
            {
                resultCard.Children.Add(new Span("未找到匹配结果") { Style = "font-size:12px;color:var(--text-primary);padding-top:4px;" });
                resultCard.Children.Add(new Span("试试其他关键词") { Style = "font-size:11.5px;color:var(--text-muted);padding-bottom:2px;" });
                var filenameQuery = !string.IsNullOrWhiteSpace(_query) ? _query.Trim() : _searchedQuery;
                if (!string.IsNullOrWhiteSpace(filenameQuery))
                {
                    var actionRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;padding-top:4px;" };
                    actionRow.Children.Add(GlobalControls.Button(
                        "按文件名搜索",
                        TriggerFilenameSearch,
                        "secondary",
                        compact: true,
                        title: "切换到普通文件名搜索"));
                    resultCard.Children.Add(actionRow);
                }
            }
            else
            {
                var list = new Div { Style = "display:flex;flex-direction:column;gap:2px;" };
                var hasLauncher = _services?.GetService<IApplicationLauncherService>() != null;
                foreach (var path in filteredResults.Take(60))
                {
                    var p = path;
                    var name = Path.GetFileName(p);
                    if (string.IsNullOrEmpty(name)) name = p;
                    var dir = Path.GetDirectoryName(p) ?? "";
                    var row = new Div
                    {
                        Class = "ai-result-row",
                        OnClick = _ => OpenMatch(p)
                    };
                    row.Attributes["title"] = p;
                    var left = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:7px;min-width:0;flex:1;" };
                    left.Children.Add(FluentIcon.Create(Directory.Exists(p) ? AppIcons.Folder : AppIcons.File, 14, muted));
                    left.Children.Add(new Span(name) { Style = "font-size:12.5px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
                    row.Children.Add(left);
                    row.Children.Add(new Span(dir) { Style = "font-size:11px;color:var(--text-muted);max-width:240px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
                    if (hasLauncher)
                    {
                        var revealBtn = GlobalControls.Button(null, () => RevealMatch(p), "ghost", iconPath: AppIcons.Location, iconSize: 12, title: "在访达中显示", isIconOnly: true);
                        revealBtn.OnClick = e =>
                        {
                            e.StopPropagation();
                            RevealMatch(p);
                        };
                        row.Children.Add(revealBtn);
                    }
                    list.Children.Add(row);
                }
                resultCard.Children.Add(list);
            }
            page.Children.Add(resultCard);
        }

        return AppScrollArea.Wrap(
            page,
            hostStyle: "position:relative;flex:1;min-height:0;min-width:0;max-width:860px;width:100%;display:flex;flex-direction:column;overflow:hidden;",
            key: "ai-search-scroll");
    }

    private static string ModeSectionTitle(string mode) => mode switch
    {
        "faces" => "已识别人物",
        "category" => "智能分类",
        "location" => "拍摄与标注地点",
        "time" => "时间范围",
        _ => "热门文字"
    };

    private static string ModePlaceholder(string mode) => mode switch
    {
        "faces" => "筛选人物名称…",
        "category" => "筛选分类或物体标签…",
        "location" => "筛选城市或地点…",
        "time" => "按时间范围筛选文件…",
        _ => "搜索图片文字（OCR）、文档内容或分类…"
    };
}
