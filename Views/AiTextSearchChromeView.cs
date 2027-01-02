using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Narrow AwAUI text-search chrome matching legacy <c>Views/AiView.axaml</c> / <c>.cs</c>,
/// bound directly to the owning shared <see cref="FileListViewModel"/>.
/// Renders the 32px search bar, 14px refresh button, and (when real search results are not active)
/// the scrollable popular-token chips and localized empty / no-match state.
/// </summary>
public sealed class AiTextSearchChromeView : global::AwAUI.UI.Component
{
    private const string SheetName = "macexplorer.ai-text-search-chrome";
    private static bool _stylesRegistered;

    private FileListViewModel _fileList;
    private Action? _onBeforeInteract;
    private Action? _onStateChanged;

    private FileListViewModel? _subscribedFileList;
    private ObservableCollection<AiCategory>? _subscribedTextTokens;
    private ObservableCollection<FileSystemEntry>? _subscribedEntries;
    private ILocalizationService? _subscribedLanguage;

    private readonly Ref<Element> _searchInputRef = new();
    private string _draft;
    private string _lastSyncedCommittedQuery;
    private bool _suppressNextSubmit;
    private bool _unmounted;
    private int _operationGeneration;
    private int _searchFocusSeq;
    private Task? _inFlightOperation;

    // Snapshot for PropsEqual so shell invalidations with updated VM state always re-render.
    private bool _renderedShowResults;
    private string _renderedCommittedQuery = string.Empty;
    private int _renderedEntriesCount = -1;
    private int _renderedTokensCount = -1;
    private bool _renderedAiEnabled;

    public FileListViewModel FileList => _fileList;
    public Action<AiTextSearchChromeView?>? OnBind { get; set; }

    public bool IsShowingResults => ShouldShowResults(_fileList);
    public bool IsInputFocused => _searchInputRef.Current is InputElement ie && ie.IsFocused;
    public string CurrentDraft => _draft;

    internal Ref<Element> SearchInputRef => _searchInputRef;
    internal Action<Action>? PostToUiForTesting { get; set; }
    internal Task? InFlightOperationForTests => _inFlightOperation;
    internal int OperationGenerationForTests => _operationGeneration;

    static AiTextSearchChromeView()
    {
        EnsureStyles();
    }

    internal const string Stylesheet = """
.ai-text-chrome-root {
  min-width: 0;
  display: flex;
  flex-direction: column;
  background: var(--workspace-content-bg);
}
.ai-text-chrome-search-row {
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
  flex-shrink: 0;
}
.ai-text-chrome-search-box {
  flex: 1;
  min-width: 0;
  min-height: 32px;
  height: 32px;
  padding: 0 10px;
  border-radius: var(--interaction-radius);
  background: var(--addressbar-bg);
  box-shadow: none;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 6px;
  box-sizing: border-box;
}
.btn.icon-btn.ai-text-chrome-clear-btn {
  width: 16px;
  height: 16px;
  min-width: 16px;
  min-height: 16px;
  padding: 0;
  border-radius: var(--interaction-radius);
  flex-shrink: 0;
}
.btn.icon-btn.ai-text-chrome-refresh-btn {
  width: 24px;
  height: 24px;
  min-width: 24px;
  min-height: 24px;
  padding: 0;
  border-radius: var(--interaction-radius);
  flex-shrink: 0;
}
.ai-text-chrome-tokens-body {
  flex: 1;
  min-width: 0;
  min-height: 0;
  overflow-y: auto;
  overflow-x: hidden;
  padding: 12px 16px 16px 16px;
  display: flex;
  flex-direction: column;
  gap: 10px;
  box-sizing: border-box;
}
.ai-text-chrome-tokens-header {
  min-height: 22px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 10px;
  flex-shrink: 0;
}
.ai-text-chrome-tokens-wrap {
  display: flex;
  flex-direction: row;
  flex-wrap: wrap;
  gap: 0;
  align-items: flex-start;
}
.tag-chip.ai-text-chrome-token-chip {
  height: 28px;
  min-height: 28px;
  max-width: 280px;
  margin: 0 6px 6px 0;
  padding: 3px 4px 3px 10px;
  gap: 8px;
  border: none;
  border-radius: var(--radius-full);
  background: var(--surface-muted);
  color: var(--text-primary);
  font-size: var(--font-size-label);
  box-shadow: none;
  box-sizing: border-box;
}
.tag-chip.ai-text-chrome-token-chip:hover {
  background: var(--interaction-hover);
}
.tag-chip.ai-text-chrome-token-chip:active {
  background: var(--interaction-selected);
}
.tag-chip.ai-text-chrome-token-chip:focus-visible {
  outline: none;
  box-shadow: var(--focus-outline-shadow);
}
.tag-chip.ai-text-chrome-token-chip .tag-label {
  min-width: 0;
  color: var(--text-primary);
  font-size: var(--font-size-label);
  text-align: center;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.tag-chip.ai-text-chrome-token-chip .tag-count {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 24px;
  min-height: 20px;
  height: 20px;
  padding: 0 6px;
  border-radius: var(--radius-full);
  background: var(--surface-elevated);
  color: var(--text-secondary);
  font-size: var(--font-size-caption);
  text-align: center;
  flex-shrink: 0;
  box-sizing: border-box;
}
.ai-text-chrome-empty {
  margin-top: 70px;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 8px;
  text-align: center;
}
.ai-text-chrome-empty-title {
  font-size: var(--font-size-body);
  line-height: var(--line-height-body);
  font-weight: 400;
  color: var(--text-secondary);
  text-align: center;
}
.ai-text-chrome-empty-hint {
  font-size: var(--font-size-label);
  line-height: var(--line-height-label);
  font-weight: 400;
  color: var(--text-muted);
  text-align: center;
  white-space: normal;
}
""";

    internal static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate(Stylesheet, SheetName);
    }

    public AiTextSearchChromeView(
        FileListViewModel fileList,
        Action? onBeforeInteract = null,
        Action? onStateChanged = null)
    {
        _fileList = fileList ?? throw new ArgumentNullException(nameof(fileList));
        _onBeforeInteract = onBeforeInteract;
        _onStateChanged = onStateChanged;
        _lastSyncedCommittedQuery = fileList.CurrentTextSearchQuery ?? string.Empty;
        _draft = _lastSyncedCommittedQuery;
    }

    public static bool ShouldShowResults(FileListViewModel? fileList)
        => fileList != null
           && !string.IsNullOrWhiteSpace(fileList.CurrentTextSearchQuery)
           && fileList.Entries.Count > 0;

    public void FocusSearchBox()
    {
        var seq = ++_searchFocusSeq;
        if (TryFocusSearchInput())
            return;
        ScheduleFocusSearchInput(seq, attempt: 0);
    }

    private bool TryFocusSearchInput()
    {
        if (_searchInputRef.Current is not InputElement inputEl)
            return false;
        if (!inputEl.IsFocused)
            inputEl.Focus();
        inputEl.SelectAll();
        var hasQuery = !string.IsNullOrEmpty(_draft) || !string.IsNullOrEmpty(inputEl.Value);
        return inputEl.IsFocused && (!hasQuery || inputEl.SelectionEnd > inputEl.SelectionStart);
    }

    private void ScheduleFocusSearchInput(int seq, int attempt)
    {
        var priority = attempt == 0 ? DispatcherPriority.Loaded : DispatcherPriority.Background;
        Dispatcher.UIThread.Post(() =>
        {
            if (_unmounted || !IsMounted || _searchFocusSeq != seq) return;
            if (TryFocusSearchInput()) return;
            if (attempt < 5) ScheduleFocusSearchInput(seq, attempt + 1);
        }, priority);
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is AiTextSearchChromeView;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not AiTextSearchChromeView next)
            return false;
        if (!ReferenceEquals(_fileList, next._fileList))
            return false;

        var committed = next._fileList.CurrentTextSearchQuery ?? string.Empty;
        var showResults = ShouldShowResults(next._fileList);
        return _renderedShowResults == showResults
            && string.Equals(_renderedCommittedQuery, committed, StringComparison.Ordinal)
            && _renderedEntriesCount == next._fileList.Entries.Count
            && _renderedTokensCount == next._fileList.TextTokens.Count
            && _renderedAiEnabled == next._fileList.IsAiAnalysisEnabled;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not AiTextSearchChromeView next) return;
        _onBeforeInteract = next._onBeforeInteract;
        _onStateChanged = next._onStateChanged;
        OnBind = next.OnBind;

        if (!ReferenceEquals(_fileList, next._fileList))
        {
            _operationGeneration++;
            _searchFocusSeq++;
            _suppressNextSubmit = false;
            _fileList = next._fileList;
            if (IsMounted || _subscribedFileList != null)
                AttachFileList(_fileList);
            _lastSyncedCommittedQuery = _fileList.CurrentTextSearchQuery ?? string.Empty;
            _draft = _lastSyncedCommittedQuery;
        }
        else
        {
            SyncCommittedQueryFromOwner();
        }

        if (IsMounted)
        {
            OnBind?.Invoke(this);
            Invalidate();
        }
    }

    internal Node BuildForTests() => Build();
    internal void AdoptPropsForTesting(AiTextSearchChromeView next) => AdoptProps(next);
    internal void MountForTesting() => OnMount();
    internal void UnmountForTesting() => OnUnmount();

    protected override void OnMount()
    {
        base.OnMount();
        _unmounted = false;
        AttachLanguage();
        AttachFileList(_fileList);
        SyncCommittedQueryFromOwner();
        OnBind?.Invoke(this);
    }

    protected override void OnUnmount()
    {
        _unmounted = true;
        _operationGeneration++;
        _searchFocusSeq++;
        DetachLanguage();
        DetachFileList();
        OnBind?.Invoke(null);
        base.OnUnmount();
    }

    private bool CanApplyUiState => PostToUiForTesting != null ? !_unmounted : IsMounted && !_unmounted;

    private void PostToUi(Action action)
    {
        if (PostToUiForTesting is { } custom)
        {
            custom(action);
            return;
        }
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    private void AttachLanguage()
    {
        var current = LocalizationService.Current;
        if (ReferenceEquals(_subscribedLanguage, current))
            return;
        DetachLanguage();
        _subscribedLanguage = current;
        if (_subscribedLanguage != null)
            _subscribedLanguage.LanguageChanged += OnLanguageChanged;
    }

    private void DetachLanguage()
    {
        if (_subscribedLanguage == null) return;
        _subscribedLanguage.LanguageChanged -= OnLanguageChanged;
        _subscribedLanguage = null;
    }

    private void OnLanguageChanged()
    {
        PostToUi(() =>
        {
            if (!CanApplyUiState) return;
            if (IsMounted) Invalidate();
        });
    }

    private void AttachFileList(FileListViewModel next)
    {
        if (ReferenceEquals(_subscribedFileList, next))
        {
            SyncEntriesCollectionSubscription();
            SyncTextTokensSubscription();
            return;
        }
        DetachFileList();
        _subscribedFileList = next;
        _subscribedFileList.PropertyChanged += OnFileListPropertyChanged;
        SyncTextTokensSubscription();
        SyncEntriesCollectionSubscription();
    }

    private void DetachFileList()
    {
        if (_subscribedTextTokens != null)
        {
            _subscribedTextTokens.CollectionChanged -= OnTextTokensChanged;
            _subscribedTextTokens = null;
        }
        if (_subscribedEntries != null)
        {
            _subscribedEntries.CollectionChanged -= OnEntriesChanged;
            _subscribedEntries = null;
        }
        if (_subscribedFileList != null)
        {
            _subscribedFileList.PropertyChanged -= OnFileListPropertyChanged;
            _subscribedFileList = null;
        }
    }

    private void SyncTextTokensSubscription()
    {
        var tokens = _subscribedFileList?.TextTokens;
        if (ReferenceEquals(_subscribedTextTokens, tokens)) return;
        if (_subscribedTextTokens != null)
            _subscribedTextTokens.CollectionChanged -= OnTextTokensChanged;
        _subscribedTextTokens = tokens;
        if (_subscribedTextTokens != null)
            _subscribedTextTokens.CollectionChanged += OnTextTokensChanged;
    }

    private void SyncEntriesCollectionSubscription()
    {
        var entries = _subscribedFileList?.Entries;
        if (ReferenceEquals(_subscribedEntries, entries)) return;
        if (_subscribedEntries != null)
            _subscribedEntries.CollectionChanged -= OnEntriesChanged;
        _subscribedEntries = entries;
        if (_subscribedEntries != null)
            _subscribedEntries.CollectionChanged += OnEntriesChanged;
    }

    private void OnFileListPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, _fileList)) return;
        if (e.PropertyName is null or "" or nameof(FileListViewModel.Entries))
            SyncEntriesCollectionSubscription();
        if (e.PropertyName is null or "" or nameof(FileListViewModel.TextTokens))
            SyncTextTokensSubscription();

        if (e.PropertyName is null or ""
            or nameof(FileListViewModel.Entries)
            or nameof(FileListViewModel.TextTokens)
            or nameof(FileListViewModel.CurrentTextSearchQuery)
            or nameof(FileListViewModel.IsAiAnalysisEnabled)
            or nameof(FileListViewModel.CurrentPath)
            or nameof(FileListViewModel.IsAiTextSearchPage))
        {
            PostToUi(() =>
            {
                if (!CanApplyUiState || !ReferenceEquals(sender, _fileList)) return;
                SyncCommittedQueryFromOwner();
                if (IsMounted) Invalidate();
                _onStateChanged?.Invoke();
            });
        }
    }

    private void OnTextTokensChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        PostToUi(() =>
        {
            if (!CanApplyUiState) return;
            SyncCommittedQueryFromOwner();
            if (IsMounted) Invalidate();
            _onStateChanged?.Invoke();
        });
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        PostToUi(() =>
        {
            if (!CanApplyUiState) return;
            SyncCommittedQueryFromOwner();
            if (IsMounted) Invalidate();
            _onStateChanged?.Invoke();
        });
    }

    private void SyncCommittedQueryFromOwner()
    {
        var committed = _fileList.CurrentTextSearchQuery ?? string.Empty;
        if (!string.Equals(_lastSyncedCommittedQuery, committed, StringComparison.Ordinal))
        {
            _lastSyncedCommittedQuery = committed;
            _draft = committed;
        }
    }

    internal void HandleInput(string? nextValue)
    {
        _onBeforeInteract?.Invoke();
        var next = nextValue ?? string.Empty;
        var hadText = !string.IsNullOrEmpty(_draft);
        var hasText = !string.IsNullOrEmpty(next);
        _draft = next;
        if (hadText != hasText && IsMounted)
            Invalidate();
    }

    internal void HandleSubmit()
    {
        if (_suppressNextSubmit)
        {
            _suppressNextSubmit = false;
            return;
        }
        var trimmed = _draft.Trim();
        if (!string.IsNullOrEmpty(trimmed))
            StartSearch(trimmed);
    }

    private void HandleKeyDown(KeyEvent ke)
        => HandleKeyDown(ke.Key, ke.PhysicalKey, ke.Modifiers, ke.IsComposing, ke.PreventDefault, ke.StopPropagation);

    internal void HandleKeyDown(
        string? key,
        PhysicalKey physicalKey,
        KeyModifiers modifiers,
        bool isComposing,
        Action? preventDefault,
        Action? stopPropagation)
    {
        if (physicalKey == PhysicalKey.Space
            || string.Equals(key, " ", StringComparison.Ordinal)
            || string.Equals(key, "Space", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "Spacebar", StringComparison.OrdinalIgnoreCase))
        {
            stopPropagation?.Invoke();
            return;
        }

        if (isComposing)
            return;

        var primaryMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (modifiers == primaryMod
            && (string.Equals(key, "f", StringComparison.OrdinalIgnoreCase)
                || physicalKey == PhysicalKey.KeyF
                || string.Equals(key, "l", StringComparison.OrdinalIgnoreCase)
                || physicalKey == PhysicalKey.KeyL))
        {
            preventDefault?.Invoke();
            stopPropagation?.Invoke();
            FocusSearchBox();
            return;
        }

        var isEnter = string.Equals(key, "Enter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "Return", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "NumpadEnter", StringComparison.OrdinalIgnoreCase)
            || physicalKey == PhysicalKey.Enter;
        if (isEnter)
        {
            preventDefault?.Invoke();
            stopPropagation?.Invoke();
            _suppressNextSubmit = true;
            var trimmed = _draft.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                StartSearch(trimmed);
            return;
        }

        if (string.Equals(key, "Escape", StringComparison.OrdinalIgnoreCase)
            || physicalKey == PhysicalKey.Escape)
        {
            preventDefault?.Invoke();
            stopPropagation?.Invoke();
            StartClear();
        }
    }

    private void HandleTokenChipClick(string tokenValue)
    {
        var trimmed = tokenValue.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return;
        _draft = trimmed;
        if (IsMounted) Invalidate();
        StartSearch(trimmed);
    }

    private void StartSearch(string query)
        => _inFlightOperation = ExecuteSearchAsync(query);

    private void StartClear()
        => _inFlightOperation = ExecuteClearAsync();

    private void StartRefresh()
        => _inFlightOperation = ExecuteRefreshAsync();

    private async Task ExecuteSearchAsync(string query)
    {
        var owner = _fileList;
        var gen = ++_operationGeneration;
        _onBeforeInteract?.Invoke();
        try
        {
            await owner.SearchAiTagsAsync(query);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // Errors are surfaced via FileListViewModel.StatusText.
        }

        PostToUi(() =>
        {
            if (_unmounted || !ReferenceEquals(_fileList, owner) || _operationGeneration != gen)
                return;
            _lastSyncedCommittedQuery = owner.CurrentTextSearchQuery ?? string.Empty;
            if (IsMounted) Invalidate();
            _onStateChanged?.Invoke();
        });
    }

    private async Task ExecuteClearAsync()
    {
        var owner = _fileList;
        var gen = ++_operationGeneration;
        _onBeforeInteract?.Invoke();
        _draft = string.Empty;
        _lastSyncedCommittedQuery = string.Empty;
        owner.ClearTextSearchQuery();
        if (IsMounted) Invalidate();
        _onStateChanged?.Invoke();

        try
        {
            await owner.RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // Errors are surfaced via FileListViewModel.StatusText.
        }

        PostToUi(() =>
        {
            if (_unmounted || !ReferenceEquals(_fileList, owner) || _operationGeneration != gen)
                return;
            _lastSyncedCommittedQuery = owner.CurrentTextSearchQuery ?? string.Empty;
            if (IsMounted) Invalidate();
            _onStateChanged?.Invoke();
        });
    }

    private async Task ExecuteRefreshAsync()
    {
        var owner = _fileList;
        var gen = ++_operationGeneration;
        _onBeforeInteract?.Invoke();
        try
        {
            await owner.RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // Errors are surfaced via FileListViewModel.StatusText.
        }

        PostToUi(() =>
        {
            if (_unmounted || !ReferenceEquals(_fileList, owner) || _operationGeneration != gen)
                return;
            var committed = owner.CurrentTextSearchQuery ?? string.Empty;
            if (!string.Equals(_lastSyncedCommittedQuery, committed, StringComparison.Ordinal))
            {
                _lastSyncedCommittedQuery = committed;
                _draft = committed;
            }
            if (IsMounted) Invalidate();
            _onStateChanged?.Invoke();
        });
    }

    private static string Loc(string key, string fallback)
    {
        var text = LocalizationText.Get(key);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? fallback
            : text;
    }

    protected override Node Build()
    {
        SyncCommittedQueryFromOwner();

        var dark = ThemeStylesheet.IsDark;
        var fl = _fileList;
        var committedQuery = fl.CurrentTextSearchQuery ?? string.Empty;
        var hasCommittedQuery = !string.IsNullOrWhiteSpace(committedQuery);
        var showResults = ShouldShowResults(fl);
        var showClear = hasCommittedQuery || !string.IsNullOrEmpty(_draft);

        _renderedShowResults = showResults;
        _renderedCommittedQuery = committedQuery;
        _renderedEntriesCount = fl.Entries.Count;
        _renderedTokensCount = fl.TextTokens.Count;
        _renderedAiEnabled = fl.IsAiAnalysisEnabled;

        var root = new Div
        {
            Class = "ai-text-chrome-root",
            Style = showResults
                ? "flex:0 0 auto;"
                : "flex:1;min-height:0;"
        };
        root.Attributes["data-ai-text-results"] = showResults ? "true" : "false";

        // Top search bar (32px) + 14px refresh button (matches Views/AiView.axaml Grid.Row="0")
        var searchRow = new Div
        {
            Class = "ai-text-chrome-search-row",
            Style = "margin:12px 16px 0 16px;"
        };

        var searchBox = new Div
        {
            Class = "ai-text-chrome-search-box"
        };
        var searchIconColor = dark ? "#B8BEC8" : "#4A505A";
        searchBox.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Search, 16, searchIconColor));

        var searchInput = new Input
        {
            Key = "ai-text-search-input",
            Ref = _searchInputRef,
            Class = "search-input",
            Style = "flex:1;min-width:0;min-height:30px;padding:3px 0;font-size:var(--font-size-label);",
            Placeholder = Loc("ui.424", "搜索图片与 PDF 中的文字..."),
            Value = _draft,
            OnInput = e => HandleInput(e.Value),
            OnSubmit = _ => HandleSubmit(),
            OnKeyDown = HandleKeyDown
        };
        searchInput.Attributes["aria-label"] = Loc("ui.423", "搜索图片与 PDF 中的文字");
        searchBox.Children.Add(searchInput);

        if (showClear)
        {
            var clearTip = Loc("ui.425", "清除文字搜索");
            var clearIconColor = dark ? "#ECEEF2" : "#1D1D1F";
            var clearBtn = GlobalControls.Button(
                null,
                StartClear,
                "ghost",
                title: clearTip,
                isIconOnly: true,
                extraClass: "ai-text-chrome-clear-btn");
            clearBtn.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Close, 16, clearIconColor));
            clearBtn.Key = "ai-text-clear-btn";
            clearBtn.Attributes["aria-label"] = clearTip;
            searchBox.Children.Add(clearBtn);
        }

        searchRow.Children.Add(searchBox);

        var refreshTip = Loc("ui.344", "刷新");
        var refreshIconColor = dark ? "#A4AAB5" : "#59606B";
        var refreshBtn = GlobalControls.Button(
            null,
            StartRefresh,
            "ghost",
            title: refreshTip,
            isIconOnly: true,
            extraClass: "ai-text-chrome-refresh-btn");
        refreshBtn.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Refresh, 14, refreshIconColor));
        refreshBtn.Key = "ai-text-refresh-btn";
        refreshBtn.Attributes["aria-label"] = refreshTip;
        searchRow.Children.Add(refreshBtn);

        root.Children.Add(searchRow);

        if (showResults)
            return root;

        // Scrollable popular tokens + empty / no-match state (matches Views/AiView.axaml ScrollViewer#TokenView)
        var tokenBody = new Div
        {
            Key = "ai-text-token-view",
            Class = "ai-text-chrome-tokens-body"
        };

        var header = new Div
        {
            Class = "ai-text-chrome-tokens-header"
        };
        header.Attributes["title"] = Loc("ui.426", "选择图片与 PDF 中提取的文字进行搜索；标签右侧为包含该文字的文件数。");
        header.Children.Add(new Span(Loc("ui.427", "热门文字"))
        {
            Style = "font-size:var(--font-size-label);font-weight:600;color:var(--text-primary);white-space:nowrap;"
        });
        header.Children.Add(new Span(Loc("ui.428", "数字为文件数"))
        {
            Style = "font-size:var(--font-size-caption);color:var(--text-secondary);white-space:nowrap;"
        });
        tokenBody.Children.Add(header);

        var tokensWrap = new Div
        {
            Key = "ai-text-tokens-panel",
            Class = "ai-text-chrome-tokens-wrap"
        };
        for (var i = 0; i < fl.TextTokens.Count; i++)
        {
            var token = fl.TextTokens[i];
            var tagValue = token.TagValue;
            var description = LocalizationText.Get("{0}，{1} 个文件", tagValue, token.FileCount);
            var chip = new Div
            {
                Key = $"ai-token:{i}:{tagValue}",
                Class = "tag-chip ai-text-chrome-token-chip",
                OnClick = _ => HandleTokenChipClick(tagValue)
            };
            chip.Attributes["title"] = description;
            chip.Attributes["aria-label"] = description;
            chip.Attributes["data-token-value"] = tagValue;
            chip.Children.Add(new Span(tagValue) { Class = "tag-label" });
            chip.Children.Add(new Span(token.FileCount.ToString()) { Class = "tag-count" });
            tokensWrap.Children.Add(chip);
        }
        tokenBody.Children.Add(tokensWrap);

        var isNoMatch = hasCommittedQuery && fl.Entries.Count == 0;
        var showEmptyState = isNoMatch || fl.TextTokens.Count == 0;
        if (showEmptyState)
        {
            var emptyTitle = isNoMatch
                ? LocalizationText.Get("未找到匹配结果")
                : LocalizationText.Get("还没有可搜索的识别内容");
            var emptyHint = isNoMatch
                ? LocalizationText.Get("试试其他关键词")
                : fl.IsAiAnalysisEnabled
                    ? LocalizationText.Get("浏览包含图片与 PDF 的文件夹，完成识别后可在这里搜索文字")
                    : LocalizationText.Get("AI 智能分析已关闭，可在设置中开启后浏览包含图片与 PDF 的文件夹");

            var emptyState = new Div
            {
                Key = "ai-text-empty-state",
                Class = "ai-text-chrome-empty"
            };
            emptyState.Attributes["data-empty-kind"] = isNoMatch ? "no-match" : "no-content";

            var icon = FluentIcon.CreatePathIcon(AppIcons.FileText, 48, dark ? "#ECEEF2" : "#1D1D1F");
            icon.Style = "width:48px;height:48px;opacity:0.3;flex-shrink:0;";
            emptyState.Children.Add(icon);
            emptyState.Children.Add(new Span(emptyTitle)
            {
                Key = "ai-text-empty-title",
                Class = "ai-text-chrome-empty-title"
            });
            emptyState.Children.Add(new Span(emptyHint)
            {
                Key = "ai-text-empty-hint",
                Class = "ai-text-chrome-empty-hint"
            });
            tokenBody.Children.Add(emptyState);
        }

        root.Children.Add(AppScrollArea.Wrap(
            tokenBody,
            hostStyle: "position:relative;flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;overflow:hidden;",
            key: "ai-text-token-scroll"));

        return root;
    }
}
