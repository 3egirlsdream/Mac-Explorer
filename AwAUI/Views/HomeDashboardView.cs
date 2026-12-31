using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.Graphics;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Platforms.MacOS;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// 1:1 port of Views/HomeView.axaml + Views/HomeDashboard.axaml + Assets/HomeStyles.axaml:
/// - Single-row header: 38px search box (live OmniboxSuggestion dropdown, clear btn, ⌘K badge) + 38px Customize popover (4 toggles)
/// - Storage &amp; Devices: balanced grid (1 horizontal, 2→2 cols, 3→3 cols, 4→4 cols, 5→3 cols) with 5px blue/amber (≥85%) bar
/// - Workgroups strip: balanced horizontal preset cards (auto-hidden when empty)
/// - Equal-height 50/50 Bento row: 常用目录 (Git pill snug beside name, Open/Pin/Copy hover swap) + 刚刚处理 (全部/下载/编辑)
/// - 收藏与标签: 列表/网格 mini segmented control, colored tag pills toolbar with hairline divider, list rows &amp; Launchpad grid + HomeFolderTransitionView
/// </summary>
public sealed class HomeDashboardView : ReactiveViewComponent
{
    private const string AllTagKey = "__all__";
    private const int CollectionPageSize = 24;
    private const int MaxSuggestions = 12;

    private readonly FileListViewModel _fileList;
    private readonly IServiceProvider _services;
    private readonly Action<string> _navigate;
    private readonly Action<string> _openPage;
    private readonly Action? _onOpenScriptEditor;

    private readonly HomeWorkspaceService? _workspace;
    private readonly HomeScriptRunner? _scriptRunner;
    private readonly IFileTagService? _tags;
    private readonly ISettingsService? _settings;
    private readonly IDiskInformationService? _diskInfo;
    private readonly IVolumeMonitorService? _volumes;
    private readonly IPinnedFolderService? _pinned;
    private readonly IClipboardService? _clipboard;
    private readonly IApplicationLauncherService? _launcher;
    private readonly IThumbnailService? _thumbnails;

    private readonly Action<bool> _themeChanged;
    private readonly Action _folderStyleChanged;
    private readonly Action _languageChanged;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _suggestionCts;
    private readonly ConcurrentDictionary<string, Avalonia.Media.Imaging.Bitmap?> _thumbCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _thumbInflight = new(StringComparer.Ordinal);
    private readonly Ref<Element> _bodyRef = new();
    private float _measuredBodyWidth = 900f;
    private bool _measureQueued;
    private int _collectionVisibleLimit = CollectionPageSize;

    // Header search & popovers
    private string _query = "";
    private readonly Ref<Element> _searchInputRef = new();
    private int _searchFocusSeq;
    private bool _showSuggestions;
    private List<OmniboxSuggestion> _suggestions = [];
    private int _selectedSuggestionIndex = -1;
    private bool _showCustomizePopover;
    private bool _showWorkgroupsPopover;
    private readonly Ref<Element> _customizeBtnRef = new();
    private readonly Ref<Element> _workgroupsBtnRef = new();

    public bool HasOpenPopup => _showCustomizePopover || _showWorkgroupsPopover || (_showSuggestions && _suggestions.Count > 0);
    public Action<HomeDashboardView?>? OnBind { get; set; }
    public Action? OnBeforeOpenPopup { get; set; }
    public Func<global::AwAUI.Point, bool>? OnExternalTriggerClick { get; set; }

    public void DismissPopovers()
    {
        if (!HasOpenPopup) return;
        _showCustomizePopover = false;
        _showWorkgroupsPopover = false;
        _showSuggestions = false;
        _selectedSuggestionIndex = -1;
        if (IsMounted) Invalidate();
    }

    public void FocusOmnibox()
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

    // Persisted module visibility & view preferences (HomeWorkspaceService)
    private HomeSectionPreferences _prefs = new();

    // Data state
    private IReadOnlyList<DiskInfo> _disks = [];
    private TabGroupPreset[] _presets = [];
    private HashSet<string> _pinnedPaths = new(StringComparer.Ordinal);
    private IReadOnlyList<FrequentFolderDisplay> _frequentFolders = [];
    private HomeInboxFilter _inboxFilter = HomeInboxFilter.All;
    private IReadOnlyList<HomeRecentItem> _recentItems = [];
    private IReadOnlyList<FileTag> _loadedTags = [];
    private Dictionary<string, IReadOnlyList<string>> _tagPaths = new(StringComparer.Ordinal);
    private Dictionary<string, List<FileTag>> _pathTags = new(StringComparer.Ordinal);
    private string[] _allUniqueCollectionPaths = [];
    private string _activeTagKey = AllTagKey;

    // Hover states
    private string? _hoveredCollectionPath;

    // Launchpad overlay state
    private ExpandedCollectionState? _expandedOverlay;

    // Drag-out / drop-target state & double-open guard
    private readonly FileDragService.DoubleClickTracker _openTracker = new();
    private string? _dragPendingPath;
    private global::AwAUI.Point _dragPendingStart;
    private bool _suppressNextClick;
    private bool _collectionsDropActive;

    // Optional callbacks wired by shell/host to avoid cross-component coupling
    internal Action<TabGroupPreset>? OnApplyPreset { get; set; }
    internal Func<string, bool>? CanRestorePresetFolderOverrideForTests { get; set; }
    public Action? OnManageCollections { get; set; }
    public Action<string, bool>? OnOpenEntry { get; set; }
    public Action<string>? OnOpenInNewTab { get; set; }
    public Action<string>? OnPreviewEntry { get; set; }

    internal Node BuildForTests() => Build();
    internal void ReloadPresetsForTests() => LoadPresets();
    internal void SetWorkgroupsPopoverOpenForTests(bool open) => _showWorkgroupsPopover = open;

    private sealed record FrequentFolderDisplay(string FullPath, string Name, string ParentPath, DateTime LastUsedUtc, string? GitBranch);
    private sealed record ExpandedCollectionState(FileTag? Tag, string Title, string? AccentColor, IReadOnlyList<HomeFolderOverlayItem> Items);

    public HomeDashboardView(
        FileListViewModel fileList,
        IServiceProvider services,
        Action<string> navigate,
        Action<string> openPage)
        : this(fileList, services, navigate, openPage, onOpenScriptEditor: null)
    {
    }

    public HomeDashboardView(
        FileListViewModel fileList,
        IServiceProvider services,
        Action<string> navigate,
        Action<string> openPage,
        Action? onOpenScriptEditor = null)
    {
        _fileList = fileList;
        _services = services;
        _navigate = navigate;
        _openPage = openPage;
        _onOpenScriptEditor = onOpenScriptEditor;

        _workspace = services.GetService<HomeWorkspaceService>();
        _scriptRunner = services.GetService<HomeScriptRunner>();
        _tags = services.GetService<IFileTagService>();
        _settings = services.GetService<ISettingsService>();
        _diskInfo = services.GetService<IDiskInformationService>();
        _volumes = services.GetService<IVolumeMonitorService>();
        _pinned = services.GetService<IPinnedFolderService>();
        _clipboard = services.GetService<IClipboardService>();
        _launcher = services.GetService<IApplicationLauncherService>();
        _thumbnails = services.GetService<IThumbnailService>();

        _themeChanged = _ => Invalidate();
        _folderStyleChanged = () => Dispatcher.UIThread.Post(() => { if (IsMounted) Invalidate(); });
        _languageChanged = () => Dispatcher.UIThread.Post(() => { if (IsMounted) Invalidate(); });
        ReadPreferences();
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is HomeDashboardView next && ReferenceEquals(_fileList, next._fileList) && ReferenceEquals(_services, next._services);

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
        => other is HomeDashboardView next && ReferenceEquals(_fileList, next._fileList) && ReferenceEquals(_services, next._services);

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not HomeDashboardView next) return;
        OnBind = next.OnBind;
        OnBeforeOpenPopup = next.OnBeforeOpenPopup;
        OnExternalTriggerClick = next.OnExternalTriggerClick;
        OnApplyPreset = next.OnApplyPreset;
        OnManageCollections = next.OnManageCollections;
        OnOpenEntry = next.OnOpenEntry;
        OnOpenInNewTab = next.OnOpenInNewTab;
        OnPreviewEntry = next.OnPreviewEntry;
        if (IsMounted) OnBind?.Invoke(this);
    }

    protected override void OnMount()
    {
        base.OnMount();
        OnBind?.Invoke(this);
        ThemeStylesheet.Changed += _themeChanged;
        SvgIconCache.FolderStyleChanged += _folderStyleChanged;
        if (LocalizationService.Current != null)
            LocalizationService.Current.LanguageChanged += _languageChanged;
        if (_workspace != null)
        {
            _workspace.HistoryChanged += OnWorkspaceHistoryChanged;
            _workspace.PreferencesChanged += OnWorkspacePreferencesChanged;
        }
        if (_tags != null) _tags.TagsChanged += OnTagsChanged;
        if (_volumes != null) _volumes.VolumesChanged += OnVolumesChanged;
        if (_pinned != null) _pinned.Changed += OnPinnedChanged;
        if (_settings != null) _settings.SettingChanged += OnSettingChanged;

        ReadPreferences();
        ReloadAll();
        QueueMeasureBodyWidth();
    }

    protected override void OnUnmount()
    {
        _searchFocusSeq++;
        OnBind?.Invoke(null);
        ThemeStylesheet.Changed -= _themeChanged;
        SvgIconCache.FolderStyleChanged -= _folderStyleChanged;
        if (LocalizationService.Current != null)
            LocalizationService.Current.LanguageChanged -= _languageChanged;
        if (_workspace != null)
        {
            _workspace.HistoryChanged -= OnWorkspaceHistoryChanged;
            _workspace.PreferencesChanged -= OnWorkspacePreferencesChanged;
        }
        if (_tags != null) _tags.TagsChanged -= OnTagsChanged;
        if (_volumes != null) _volumes.VolumesChanged -= OnVolumesChanged;
        if (_pinned != null) _pinned.Changed -= OnPinnedChanged;
        if (_settings != null) _settings.SettingChanged -= OnSettingChanged;

        CancelCts(ref _loadCts);
        CancelCts(ref _suggestionCts);
        base.OnUnmount();
    }

    private void QueueMeasureBodyWidth()
    {
        if (_measureQueued) return;
        _measureQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _measureQueued = false;
            if (!IsMounted) return;
            var rect = _bodyRef.Current?.GetBoundingClientRect();
            if (rect is { Width: > 60f } r)
            {
                var contentW = MathF.Max(200f, r.Width - 48f);
                if (MathF.Abs(contentW - _measuredBodyWidth) > 8f)
                {
                    _measuredBodyWidth = contentW;
                    Invalidate();
                }
            }
        }, DispatcherPriority.Loaded);
    }

    private static string Loc(string key, string fallback)
    {
        var text = LocalizationText.Get(key);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? fallback
            : text;
    }

    private static string LocFmt(string key, string fallback, params object[] args)
    {
        var text = LocalizationText.Get(key, args);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? string.Format(fallback, args)
            : text;
    }

    private static void CancelCts(ref CancellationTokenSource? cts)
    {
        if (cts == null) return;
        cts.Cancel();
        cts.Dispose();
        cts = null;
    }

    private static void FireAndForget(Task? task, string? context = null)
    {
        if (task == null) return;
        GC.KeepAlive(ObserveAsync(task, context));
    }

    private static async Task ObserveAsync(Task task, string? context)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            var tag = string.IsNullOrWhiteSpace(context) ? "HomeDashboard" : context;
            Console.Error.WriteLine($"[{tag}] {ex.Message}");
        }
    }

    private void OnWorkspaceHistoryChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() => { if (IsMounted) ReloadAll(); });

    private void OnWorkspacePreferencesChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            ReadPreferences();
            Invalidate();
        });

    private void OnTagsChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() => { if (IsMounted) FireAndForget(LoadCollectionsAsync(CancellationToken.None)); });

    private void OnVolumesChanged()
        => Dispatcher.UIThread.Post(() => { if (IsMounted) FireAndForget(LoadDisksAsync(CancellationToken.None)); });

    private void OnPinnedChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() => { if (IsMounted) FireAndForget(LoadFrequentFoldersAsync(CancellationToken.None)); });

    private void OnSettingChanged(string key)
    {
        if (key == TabGroupPresets.SettingKey)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted) return;
                LoadPresets();
                Invalidate();
            });
        }
    }

    private void ReadPreferences()
    {
        if (_workspace != null)
            _prefs = _workspace.GetSectionPreferences().Normalize();
    }

    private void SaveSectionPrefs(HomeSectionPreferences next)
    {
        _prefs = next.Normalize();
        _workspace?.SaveSectionPreferences(_prefs);
        Invalidate();
    }

    private void ReloadAll()
    {
        CancelCts(ref _loadCts);
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        LoadPresets();
        FireAndForget(LoadDisksAsync(ct));
        FireAndForget(LoadFrequentFoldersAsync(ct));
        FireAndForget(LoadRecentFilesAsync(ct));
        FireAndForget(LoadCollectionsAsync(ct));
    }

    private void LoadPresets()
    {
        try
        {
            _presets = _settings != null ? TabGroupPresets.Read(_settings).Take(6).ToArray() : [];
        }
        catch
        {
            _presets = [];
        }
    }

    private async Task LoadDisksAsync(CancellationToken ct)
    {
        if (_diskInfo == null) return;
        try
        {
            var disks = await Task.Run(() => _diskInfo.GetLocalDisksAsync(ct), ct).ConfigureAwait(false);
            var bounded = disks.Where(d => !string.IsNullOrWhiteSpace(d.Path)).Take(6).ToArray();
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _disks = bounded;
                Invalidate();
            });
        }
        catch { }
    }

    private async Task LoadFrequentFoldersAsync(CancellationToken ct)
    {
        var homeDir = ResolveHomeDir();
        try
        {
            var pinnedPaths = new HashSet<string>(StringComparer.Ordinal);
            if (_pinned != null)
            {
                var pins = await _pinned.GetAllAsync().ConfigureAwait(false);
                foreach (var p in pins)
                {
                    if (!string.IsNullOrEmpty(p.FolderPath))
                        pinnedPaths.Add(p.FolderPath);
                }
            }

            IReadOnlyList<FrequentFolderDisplay> rows;
            if (_workspace != null)
            {
                var freq = await _workspace.GetFrequentFoldersAsync(homeDir, pinnedPaths, count: 5, ct).ConfigureAwait(false);
                rows = freq.Select(f =>
                {
                    var name = InterfaceLocationNames.Get(f.Path, homeDir)
                        ?? Path.GetFileName(f.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (string.IsNullOrEmpty(name)) name = f.Path;
                    var parent = HomePathFormatting.FormatParentPath(f.Path, homeDir);
                    var branch = FindGitBranchName(f.Path);
                    return new FrequentFolderDisplay(f.Path, name, parent, f.LastUsedUtc, branch);
                }).ToArray();
            }
            else
            {
                rows = [];
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _pinnedPaths = pinnedPaths;
                _frequentFolders = rows;
                Invalidate();
            });
        }
        catch { }
    }

    private async Task LoadRecentFilesAsync(CancellationToken ct)
    {
        if (_workspace == null) return;
        var homeDir = ResolveHomeDir();
        try
        {
            var items = await _workspace.GetInboxFilesAsync(homeDir, _inboxFilter, count: 5, ct).ConfigureAwait(false);
            var filtered = items
                .Where(item => !HomePathFormatting.IsSystemTemporaryPath(item.Path, homeDir))
                .ToArray();
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _recentItems = filtered;
                Invalidate();
            });
        }
        catch { }
    }

    private async Task LoadCollectionsAsync(CancellationToken ct)
    {
        if (_tags == null) return;
        try
        {
            var cached = await _tags.GetCachedCollectionsSnapshotAsync(ct).ConfigureAwait(false);
            var grouped = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (tagName, filePath) in cached.Memberships)
            {
                if (!grouped.TryGetValue(tagName, out var set))
                    grouped[tagName] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(filePath);
            }

            var tagPaths = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var pathTags = new Dictionary<string, List<FileTag>>(StringComparer.Ordinal);
            foreach (var tag in cached.Tags)
            {
                var paths = grouped.TryGetValue(tag.Name, out var set)
                    ? set.OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase)
                        .ThenBy(p => p, StringComparer.Ordinal)
                        .ToArray()
                    : [];
                tagPaths[TagKey(tag)] = paths;
                foreach (var p in paths)
                {
                    if (!pathTags.TryGetValue(p, out var list))
                        pathTags[p] = list = [];
                    list.Add(tag);
                }
            }

            var allUnique = pathTags.Keys
                .OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(p => p, StringComparer.Ordinal)
                .ToArray();

            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _loadedTags = cached.Tags;
                _tagPaths = tagPaths;
                _pathTags = pathTags;
                _allUniqueCollectionPaths = allUnique;
                if (_activeTagKey != AllTagKey && !_tagPaths.ContainsKey(_activeTagKey))
                    _activeTagKey = AllTagKey;
                Invalidate();
            });
        }
        catch { }
    }

    private async Task RefreshSuggestionsAsync(string query)
    {
        CancelCts(ref _suggestionCts);
        var cts = new CancellationTokenSource();
        _suggestionCts = cts;
        var token = cts.Token;

        try
        {
            var hasExplicitPath = query.StartsWith('/') || query.StartsWith('~');
            if (!hasExplicitPath && !string.IsNullOrWhiteSpace(query))
                await Task.Delay(70, token).ConfigureAwait(false);

            var items = await OmniboxService.GetSuggestionsAsync(_fileList, query, token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || token.IsCancellationRequested || !string.Equals(_query, query, StringComparison.Ordinal))
                    return;
                _suggestions = items.Take(MaxSuggestions).ToList();
                _selectedSuggestionIndex = _suggestions.Count > 0 ? 0 : -1;
                _showSuggestions = _suggestions.Count > 0;
                Invalidate();
            });
        }
        catch (OperationCanceledException) { }
        catch
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || token.IsCancellationRequested) return;
                _suggestions = [];
                _selectedSuggestionIndex = -1;
                _showSuggestions = false;
                Invalidate();
            });
        }
    }

    private void CloseSuggestions()
    {
        CancelCts(ref _suggestionCts);
        if (_showSuggestions || _selectedSuggestionIndex != -1)
        {
            _showSuggestions = false;
            _selectedSuggestionIndex = -1;
            Invalidate();
        }
    }

    private void HandleSearchKeyDown(KeyEvent ke)
    {
        if (FileDragService.IsSpaceKey(ke))
        {
            ke.StopPropagation();
            return;
        }

        if (ke.Key == "Escape")
        {
            ke.PreventDefault();
            ke.StopPropagation();
            if (_showSuggestions)
                CloseSuggestions();
            else if (!string.IsNullOrEmpty(_query))
            {
                _query = "";
                _suggestions = [];
                Invalidate();
            }
            return;
        }

        if (ke.Key == "ArrowDown")
        {
            ke.StopPropagation();
            if (_showSuggestions && _suggestions.Count > 0)
            {
                ke.PreventDefault();
                _selectedSuggestionIndex = (_selectedSuggestionIndex + 1) % _suggestions.Count;
                Invalidate();
            }
            return;
        }

        if (ke.Key == "ArrowUp")
        {
            ke.StopPropagation();
            if (_showSuggestions && _suggestions.Count > 0)
            {
                ke.PreventDefault();
                _selectedSuggestionIndex = (_selectedSuggestionIndex - 1 + _suggestions.Count) % _suggestions.Count;
                Invalidate();
            }
            return;
        }

        if (ke.Key == "Enter")
        {
            ke.PreventDefault();
            ke.StopPropagation();
            SubmitSearch();
        }
    }

    private void SubmitSearch()
    {
        if (_showSuggestions && _suggestions.Count > 0 && _selectedSuggestionIndex >= 0)
        {
            var idx = Math.Clamp(_selectedSuggestionIndex, 0, _suggestions.Count - 1);
            ExecuteSuggestion(_suggestions[idx]);
            return;
        }

        var trimmed = _query.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        CloseSuggestions();
        if (Directory.Exists(trimmed))
        {
            _navigate(trimmed);
            return;
        }
        var normalized = OmniboxService.NormalizePath(trimmed);
        if (Directory.Exists(normalized))
        {
            _navigate(normalized);
            return;
        }
        FireAndForget(OmniboxService.ExecuteInputAsync(_fileList, trimmed));
    }

    private void ExecuteSuggestion(OmniboxSuggestion item)
    {
        CloseSuggestions();
        if (item.ExecuteAction != null || item.Kind == OmniboxSuggestionKind.Command)
        {
            FireAndForget(OmniboxService.ExecuteAsync(_fileList, item));
            return;
        }
        var target = item.Entry?.FullPath ?? item.Value;
        if (!string.IsNullOrEmpty(target) && Directory.Exists(target))
        {
            _navigate(target);
            return;
        }
        FireAndForget(OmniboxService.ExecuteAsync(_fileList, item));
    }

    private string ResolveHomeDir()
        => !string.IsNullOrWhiteSpace(_fileList.HomeDirectory) ? _fileList.HomeDirectory : RuntimePaths.HomeDirectory;

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var root = new Div
        {
            Style = "position:relative;flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;overflow:hidden;background:var(--home-canvas);"
        };

        // Exact HomeView.axaml single-row header (ALWAYS index 0 so opening popovers/suggestions never drops input focus!)
        root.Children.Add(BuildHeader(dark));

        // Exact HomeDashboard.axaml scroll body: Margin="24,8,24,28" Spacing="18"
        var scroll = new Div
        {
            Style = "flex:1;min-height:0;overflow-y:auto;overflow-x:hidden;"
        };
        var body = new Div
        {
            Ref = _bodyRef,
            Style = "display:flex;flex-direction:column;padding:8px 24px 28px 24px;gap:18px;min-width:0;"
        };
        var width = _measuredBodyWidth > 0 ? _measuredBodyWidth : 900f;

        // Module 1: Storage & Mounted Volumes
        var disks = ResolveDiskCards();
        if (_prefs.ShowStorage && disks.Count > 0)
            body.Children.Add(BuildStorageSection(disks, width, dark));

        // Dedicated Horizontal Workgroup Presets Strip (auto-hidden when empty)
        var showPresetsStrip = _prefs.ShowWorkspaces && _presets.Length > 0;
        if (showPresetsStrip)
            body.Children.Add(BuildWorkgroupsStrip(width, dark));

        // Module 2 & 3: Equal-Height 50/50 Bento Row (常用目录 + 刚刚处理)
        if (_prefs.ShowWorkspaces || _prefs.ShowInbox)
        {
            var twoCol = _prefs.ShowWorkspaces && _prefs.ShowInbox && width >= 660f;
            var bento = new Div
            {
                Style = twoCol
                    ? "display:grid;grid-template-columns:repeat(2, minmax(0, 1fr));gap:14px;align-items:stretch;min-width:0;"
                    : "display:grid;grid-template-columns:minmax(0, 1fr);gap:14px;align-items:stretch;min-width:0;"
            };
            if (_prefs.ShowWorkspaces)
                bento.Children.Add(BuildFrequentFoldersSection(showPresetsStrip, dark));
            if (_prefs.ShowInbox)
                bento.Children.Add(BuildInboxSection(dark));
            body.Children.Add(bento);
        }

        // Module 4: Unified Collections & Tags
        if (_prefs.ShowCollections)
            body.Children.Add(BuildCollectionsSection(dark));

        // All-hidden hint
        if (!_prefs.ShowStorage && !_prefs.ShowWorkspaces && !_prefs.ShowInbox && !_prefs.ShowCollections)
        {
            body.Children.Add(new Div
            {
                Style = "padding:22px 16px;text-align:center;color:var(--text-muted);font-size:12px;",
                Children = { new Span(Loc("home.empty.all_hidden", "工作台模块已全部隐藏，点击右上角“自定义”可随时开启。")) }
            });
        }

        scroll.Children.Add(body);
        root.Children.Add(AppScrollArea.Wrap(scroll, key: "home-dashboard-scroll"));

        // Light-dismiss backdrop placed AFTER header & scroll so child indices stay stable mid-typing
        if (_showCustomizePopover || _showWorkgroupsPopover || (_showSuggestions && _suggestions.Count > 0))
        {
            root.Children.Add(new Div
            {
                TabIndex = 0,
                Style = "position:fixed;inset:0;z-index:70;background:transparent;outline:none;",
                OnClick = e =>
                {
                    if (e.Button == global::AwAUI.Platform.PointerButtons.Right) return;
                    if (GlobalControls.IsPointInElement(_customizeBtnRef.Current, e.Position))
                    {
                        _showSuggestions = false;
                        _showWorkgroupsPopover = false;
                        _showCustomizePopover = !_showCustomizePopover;
                        Invalidate();
                        return;
                    }
                    if (GlobalControls.IsPointInElement(_workgroupsBtnRef.Current, e.Position))
                    {
                        _showSuggestions = false;
                        _showCustomizePopover = false;
                        _showWorkgroupsPopover = !_showWorkgroupsPopover;
                        Invalidate();
                        return;
                    }
                    if (OnExternalTriggerClick?.Invoke(e.Position) == true)
                        return;
                    _showCustomizePopover = false;
                    _showWorkgroupsPopover = false;
                    _showSuggestions = false;
                    Invalidate();
                },
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Escape")
                    {
                        ke.StopPropagation();
                        DismissPopovers();
                    }
                }
            });
        }

        // Launchpad-style expanded collection glass overlay
        if (_expandedOverlay != null)
        {
            var activeState = _expandedOverlay;
            root.Children.Add(new HomeFolderTransitionView
            {
                Title = activeState.Title,
                AccentColor = activeState.AccentColor,
                Items = activeState.Items,
                OnOpenItem = item => OpenPath(item.FullPath, item.IsDirectory),
                OnRevealItem = item => RevealPath(item.FullPath),
                OnCopyPath = item => CopyPath(item.FullPath),
                OnRenameTitleAsync = activeState.Tag is { IsCustom: true } customTag && _tags != null
                    ? newName => RenameCollectionTagAsync(customTag, newName)
                    : null,
                OnDismiss = () =>
                {
                    _expandedOverlay = null;
                    Invalidate();
                }
            });
        }

        return root;
    }

    /* ============================================================
       HEADER (Views/HomeView.axaml: Margin="24,18,24,12", gap 10px)
       ============================================================ */
    private Node BuildHeader(bool dark)
    {
        var header = new Div
        {
            Style = "position:relative;z-index:75;display:flex;flex-direction:row;align-items:center;padding:18px 24px 12px 24px;gap:10px;flex-shrink:0;"
        };

        // Search box wrapper (flex:1, holds floating OmniboxSuggestion dropdown)
        var searchWrap = new Div
        {
            Style = "position:relative;flex:1;min-width:0;"
        };

        var searchBox = new Div
        {
            Style = ThemeStylesheet.IsThemedBackdrop
                ? "position:relative;z-index:1;height:38px;border-radius:10px;background:transparent;box-shadow:none;display:flex;flex-direction:row;align-items:center;padding:0;overflow:hidden;"
                : "position:relative;z-index:1;height:38px;border-radius:10px;background:var(--home-card-bg);box-shadow:none;display:flex;flex-direction:row;align-items:center;padding:0;overflow:hidden;"
        };
        var searchIconWrap = new Div
        {
            Style = "display:flex;align-items:center;justify-content:center;margin:0 6px 0 12px;flex-shrink:0;"
        };
        searchIconWrap.Children.Add(FluentIcon.Create(AppIcons.Search, 16, dark ? "#A4AAB5" : "#59606B"));
        searchBox.Children.Add(searchIconWrap);

        searchBox.Children.Add(new global::AwAUI.UI.Input
        {
            Ref = _searchInputRef,
            Class = "search-input",
            Style = "flex:1;min-width:0;height:100%;font-size:13px;border:none;outline:none;background:transparent;color:var(--text-primary);padding:0 4px 0 0;",
            Placeholder = Loc("home.search.placeholder", "搜索文件名、路径、标签，或输入 ~/ 快速跳转…"),
            Value = _query,
            OnInput = e =>
            {
                var next = e.Value ?? "";
                _query = next;
                if (string.IsNullOrWhiteSpace(next))
                {
                    CancelCts(ref _suggestionCts);
                    _suggestions = [];
                    _selectedSuggestionIndex = -1;
                    _showSuggestions = false;
                    Invalidate();
                }
                else
                {
                    FireAndForget(RefreshSuggestionsAsync(next));
                    Invalidate();
                }
            },
            OnSubmit = _ => SubmitSearch(),
            OnKeyDown = HandleSearchKeyDown
        });

        if (!string.IsNullOrEmpty(_query))
        {
            var clearBtn = new Div
            {
                Class = "btn ghost icon-btn",
                Style = "width:16px;height:16px;min-width:16px;min-height:16px;padding:0;margin-right:8px;border-radius:4px;flex-shrink:0;",
                OnClick = _ =>
                {
                    _query = "";
                    _suggestions = [];
                    _selectedSuggestionIndex = -1;
                    _showSuggestions = false;
                    Invalidate();
                }
            };
            clearBtn.Attributes["title"] = Loc("home.search.clear", "清除搜索");
            clearBtn.Children.Add(FluentIcon.Create(AppIcons.Close, 10, dark ? "#A4AAB5" : "#59606B"));
            searchBox.Children.Add(clearBtn);
        }
        else
        {
            var kbdShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";
            searchBox.Children.Add(new Span("⌘K")
            {
                Class = "home-kbd-badge",
                Style = $"margin-right:10px;padding:2px 6px;border-radius:5px;background:var(--home-kbd-bg);{kbdShadow}font-family:var(--font-shortcut);font-size:12px;color:var(--text-muted);flex-shrink:0;"
            });
        }

        searchWrap.Children.Add(WrapHomeSurface(searchBox, radius: 10f));

        // Live OmniboxSuggestion dropdown right under search box
        if (_showSuggestions && _suggestions.Count > 0)
            searchWrap.Children.Add(BuildSuggestionsDropdown(dark));

        header.Children.Add(searchWrap);

        // Customize button + 236px floating CustomizePopup
        var customizeWrap = new Div
        {
            Style = "position:relative;flex-shrink:0;"
        };
        var activeBg = _showCustomizePopover
            ? "var(--interaction-selected)"
            : (ThemeStylesheet.IsThemedBackdrop ? "transparent" : "var(--home-card-bg)");
        var activeFg = _showCustomizePopover ? "var(--accent)" : "var(--text-secondary)";
        var customizeBtn = new Div
        {
            Ref = _customizeBtnRef,
            Style = $"position:relative;z-index:1;height:38px;padding:0 12px;border-radius:10px;background:{activeBg};color:{activeFg};box-shadow:none;display:inline-flex;flex-direction:row;align-items:center;gap:6px;font-size:12px;font-weight:500;cursor:pointer;white-space:nowrap;transition:background-color 120ms ease,color 120ms ease;",
            OnClick = e =>
            {
                e.StopPropagation();
                _showSuggestions = false;
                _showWorkgroupsPopover = false;
                if (!_showCustomizePopover) OnBeforeOpenPopup?.Invoke();
                _showCustomizePopover = !_showCustomizePopover;
                Invalidate();
            }
        };
        customizeBtn.Attributes["title"] = Loc("home.customize.tooltip", "自定义工作台显示模块");
        customizeBtn.Children.Add(FluentIcon.Create(
            AppIcons.Settings,
            14,
            _showCustomizePopover ? (dark ? "#8AB4FF" : "#2463D4") : (dark ? "#B8BEC8" : "#4A505A")));
        customizeBtn.Children.Add(new Span(Loc("home.customize", "自定义")));
        customizeWrap.Children.Add(WrapHomeSurface(customizeBtn, radius: 10f));

        if (_showCustomizePopover)
            customizeWrap.Children.Add(BuildCustomizePopup());

        header.Children.Add(customizeWrap);
        return header;
    }

    private Node BuildSuggestionsDropdown(bool dark)
    {
        var listInner = new Div
        {
            Style = "max-height:340px;overflow-y:auto;padding:6px;display:flex;flex-direction:column;gap:2px;",
            OnClick = e => e.StopPropagation()
        };

        var visibleCount = Math.Min(_suggestions.Count, MaxSuggestions);
        for (var i = 0; i < visibleCount; i++)
        {
            var idx = i;
            var item = _suggestions[i];
            var selected = idx == _selectedSuggestionIndex;
            var (fallbackIcon, fallbackColor, categoryLabel) = GetSuggestionVisual(item.Kind, dark);

            var row = new Div
            {
                Style = $"display:flex;flex-direction:row;align-items:center;gap:8px;padding:6px 8px;border-radius:7px;background:{(selected ? "var(--interaction-selected)" : "transparent")};cursor:pointer;min-width:0;",
                OnPointerEnter = _ =>
                {
                    if (_selectedSuggestionIndex != idx)
                    {
                        _selectedSuggestionIndex = idx;
                        Invalidate();
                    }
                },
                OnClick = _ => ExecuteSuggestion(item)
            };
            row.Attributes["title"] = item.Value;

            var iconBox = new Div
            {
                Style = "width:28px;height:28px;border-radius:6px;background:var(--interaction-hover);display:flex;align-items:center;justify-content:center;flex-shrink:0;"
            };
            iconBox.Children.Add(FluentIcon.Create(
                string.IsNullOrWhiteSpace(item.IconData) ? fallbackIcon : item.IconData,
                16,
                string.IsNullOrWhiteSpace(item.IconColor) ? fallbackColor : item.IconColor));
            row.Children.Add(iconBox);

            var textCol = new Div
            {
                Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;"
            };
            textCol.Children.Add(new Span(item.Title)
            {
                Style = "font-size:13px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            var sub = !string.IsNullOrWhiteSpace(item.DisplayPath) ? item.DisplayPath : item.Subtitle;
            if (!string.IsNullOrWhiteSpace(sub))
            {
                textCol.Children.Add(new Span(sub)
                {
                    Style = "font-size:11px;color:var(--text-secondary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
            }
            row.Children.Add(textCol);

            row.Children.Add(new Span(categoryLabel)
            {
                Style = "padding:1px 6px;border-radius:999px;background:var(--sidebar-badge-bg);color:var(--text-muted);font-size:10px;flex-shrink:0;"
            });
            listInner.Children.Add(row);
        }

        return WrapPopupGlass(listInner, "position:absolute;top:44px;left:0;right:0;z-index:85;", radius: 10f);
    }

    private static (string IconPath, string Color, string Label) GetSuggestionVisual(OmniboxSuggestionKind kind, bool dark) => kind switch
    {
        OmniboxSuggestionKind.Path => (AppIcons.Folder, dark ? "#60A5FA" : "#2463D4", "路径"),
        OmniboxSuggestionKind.RecentDirectory => (AppIcons.History, dark ? "#94A3B8" : "#64748B", "最近"),
        OmniboxSuggestionKind.Command => (AppIcons.Play, dark ? "#818CF8" : "#6366F1", "命令"),
        OmniboxSuggestionKind.Application => (AppIcons.Apps, dark ? "#34D399" : "#15803D", "应用"),
        _ => (AppIcons.File, dark ? "#9CA3AF" : "#6B7280", "文件")
    };

    private Node BuildCustomizePopup()
    {
        var inner = new Div
        {
            Style = "display:flex;flex-direction:column;gap:6px;",
            OnClick = e => e.StopPropagation()
        };

        inner.Children.Add(new Span(Loc("home.customize.title", "工作台显示模块"))
        {
            Style = "font-size:11px;font-weight:600;color:var(--text-subtle);margin:2px 4px 4px 4px;"
        });

        // Exact 4 toggles from Views/HomeView.axaml persisted to HomeWorkspaceService
        inner.Children.Add(BuildCustomizeToggleRow(Loc("home.section.storage", "存储与设备"), _prefs.ShowStorage, v => SaveSectionPrefs(_prefs with { ShowStorage = v })));
        inner.Children.Add(BuildCustomizeToggleRow(Loc("home.section.workspaces", "工作组与常用目录"), _prefs.ShowWorkspaces, v => SaveSectionPrefs(_prefs with { ShowWorkspaces = v })));
        inner.Children.Add(BuildCustomizeToggleRow(Loc("home.section.inbox", "刚刚处理"), _prefs.ShowInbox, v => SaveSectionPrefs(_prefs with { ShowInbox = v })));
        inner.Children.Add(BuildCustomizeToggleRow(Loc("home.section.collections", "收藏与标签"), _prefs.ShowCollections, v => SaveSectionPrefs(_prefs with { ShowCollections = v })));

        return WrapPopupGlass(inner, "position:absolute;top:44px;right:0;width:236px;z-index:82;", radius: 10f, contentStyle: "padding:10px 12px;");
    }

    private static Node BuildCustomizeToggleRow(string label, bool isOn, Action<bool> onToggle)
    {
        var row = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;margin:2px 4px;font-size:12px;color:var(--text-primary);"
        };
        row.Children.Add(new Span(label));
        row.Children.Add(GlobalControls.CompactToggleSwitch(isOn, onToggle));
        return row;
    }

    /* ============================================================
       MODULE 1: Storage & Mounted Volumes
       ============================================================ */
    private Node BuildStorageSection(List<DiskInfo> items, float width, bool dark)
    {
        var section = new Div { Style = "display:flex;flex-direction:column;gap:8px;min-width:0;" };
        var hdr = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;height:24px;min-height:24px;" };
        hdr.Children.Add(new Span(Loc("home.section.storage", "存储与设备")) { Style = "font-size:13px;line-height:18px;font-weight:600;color:var(--text-primary);" });
        hdr.Children.Add(BuildSectionLink(Loc("home.action.disk_management", "磁盘管理"), () => _openPage("Disks")));
        section.Children.Add(hdr);

        if (items.Count == 1 && width >= 540f)
        {
            section.Children.Add(BuildSingleRowDiskCard(items[0], dark));
            return section;
        }

        // Exact Views/HomeDashboard.axaml.cs responsive columns: >=640 -> 3, >=430 -> 2, else 1
        var targetCols = width >= 640f ? 3 : width >= 430f ? 2 : 1;
        var cols = Math.Max(1, Math.Min(targetCols, items.Count));

        var grid = new Div
        {
            Style = $"display:grid;grid-template-columns:repeat({cols}, minmax(0, 1fr));gap:10px;min-width:0;"
        };
        foreach (var d in items)
            grid.Children.Add(BuildDiskCard(d, dark));
        section.Children.Add(grid);
        return section;
    }

    private List<DiskInfo> ResolveDiskCards()
    {
        if (_disks.Count > 0) return [.. _disks];

        var fallback = new List<DiskInfo>();
        foreach (var d in _fileList.VisibleLocalDiskTreeItems)
        {
            try
            {
                var di = new DriveInfo(d.Path);
                if (di.IsReady)
                {
                    fallback.Add(new DiskInfo
                    {
                        Path = d.Path,
                        Name = d.DisplayName,
                        TotalBytes = di.TotalSize,
                        FreeBytes = di.AvailableFreeSpace,
                        AvailableBytes = di.AvailableFreeSpace
                    });
                    continue;
                }
            }
            catch { }
            fallback.Add(new DiskInfo { Path = d.Path, Name = d.DisplayName });
        }

        if (fallback.Count == 0)
        {
            try
            {
                var di = new DriveInfo("/");
                fallback.Add(new DiskInfo
                {
                    Path = "/",
                    Name = "Macintosh HD",
                    TotalBytes = di.IsReady ? di.TotalSize : null,
                    FreeBytes = di.IsReady ? di.AvailableFreeSpace : null,
                    AvailableBytes = di.IsReady ? di.AvailableFreeSpace : null
                });
            }
            catch
            {
                fallback.Add(new DiskInfo { Path = "/", Name = "Macintosh HD" });
            }
        }
        return fallback;
    }

    private Node BuildSingleRowDiskCard(DiskInfo disk, bool dark)
    {
        var free = disk.AvailableBytes ?? disk.FreeBytes;
        var used = disk.TotalBytes.HasValue && disk.FreeBytes.HasValue ? Math.Max(0, disk.TotalBytes.Value - disk.FreeBytes.Value) : (long?)null;
        var pct = disk.UsedPercent;
        var themed = ThemeStylesheet.IsThemedBackdrop;
        var card = new Div
        {
            Class = "home-card-surface home-disk-card",
            Style = themed
                ? "position:relative;z-index:1;flex-direction:row;align-items:center;gap:14px;padding:11px 13px;background:transparent;box-shadow:none;cursor:pointer;min-width:0;"
                : "position:relative;z-index:1;flex-direction:row;align-items:center;gap:14px;padding:11px 13px;box-shadow:none;cursor:pointer;min-width:0;",
            OnClick = _ => _navigate(disk.Path)
        };
        card.Attributes["title"] = disk.Path;

        card.Children.Add(BuildDiskIconBox(disk, dark));

        var titleStack = new Div { Style = "display:flex;flex-direction:column;gap:1px;min-width:110px;flex-shrink:0;" };
        titleStack.Children.Add(new Span(string.IsNullOrWhiteSpace(disk.Name) ? disk.Path : disk.Name)
        {
            Style = "font-size:13px;line-height:17px;font-weight:600;color:var(--text-primary);white-space:nowrap;"
        });
        titleStack.Children.Add(new Span(FormatDiskSubtitle(disk))
        {
            Style = "font-size:11px;line-height:14px;color:var(--text-muted);white-space:nowrap;"
        });
        card.Children.Add(titleStack);

        if (disk.TotalBytes is > 0)
        {
            var meter = new Div { Style = "flex:1;min-width:100px;display:flex;flex-direction:column;gap:5px;" };
            meter.Children.Add(BuildDiskMeter(pct, dark));
            var meta = new Div { Style = "display:flex;flex-direction:row;justify-content:space-between;font-size:11px;line-height:14px;color:var(--text-muted);gap:8px;" };
            meta.Children.Add(new Span(LocFmt("home.disk.free", "剩 {0}", DiskManagementViewModel.FormatBytes(free))) { Style = "line-height:14px;white-space:nowrap;" });
            meta.Children.Add(new Span(used.HasValue
                ? LocFmt("home.disk.used_of", "已用 {0} / {1}", DiskManagementViewModel.FormatBytes(used), DiskManagementViewModel.FormatBytes(disk.TotalBytes))
                : DiskManagementViewModel.FormatBytes(disk.TotalBytes))
            {
                Style = "line-height:14px;white-space:nowrap;"
            });
            meter.Children.Add(meta);
            card.Children.Add(meter);
        }

        if (disk.CanEject && _volumes != null)
            card.Children.Add(BuildDiskEjectButton(disk));

        return WrapHomeSurface(card, radius: 10f);
    }

    private Node BuildDiskCard(DiskInfo disk, bool dark)
    {
        var free = disk.AvailableBytes ?? disk.FreeBytes;
        var used = disk.TotalBytes.HasValue && disk.FreeBytes.HasValue ? Math.Max(0, disk.TotalBytes.Value - disk.FreeBytes.Value) : (long?)null;
        var pct = disk.UsedPercent;
        var themed = ThemeStylesheet.IsThemedBackdrop;
        var card = new Div
        {
            Class = "home-card-surface home-disk-card",
            Style = themed
                ? "position:relative;z-index:1;padding:11px 13px;gap:8px;background:transparent;box-shadow:none;cursor:pointer;min-width:0;"
                : "position:relative;z-index:1;padding:11px 13px;gap:8px;box-shadow:none;cursor:pointer;min-width:0;",
            OnClick = _ => _navigate(disk.Path)
        };
        card.Attributes["title"] = disk.Path;

        var top = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:9px;min-width:0;" };
        top.Children.Add(BuildDiskIconBox(disk, dark));

        var titleCol = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
        titleCol.Children.Add(new Span(string.IsNullOrWhiteSpace(disk.Name) ? disk.Path : disk.Name)
        {
            Style = "font-size:13px;line-height:17px;font-weight:600;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });
        titleCol.Children.Add(new Span(FormatDiskSubtitle(disk))
        {
            Style = "font-size:11px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });
        top.Children.Add(titleCol);

        if (disk.CanEject && _volumes != null)
            top.Children.Add(BuildDiskEjectButton(disk));

        card.Children.Add(top);

        if (disk.TotalBytes is > 0)
        {
            card.Children.Add(BuildDiskMeter(pct, dark));
            var meta = new Div { Style = "display:flex;flex-direction:row;justify-content:space-between;font-size:11px;line-height:14px;color:var(--text-muted);gap:6px;min-width:0;" };
            meta.Children.Add(new Span(LocFmt("home.disk.free", "剩 {0}", DiskManagementViewModel.FormatBytes(free))) { Style = "line-height:14px;white-space:nowrap;flex-shrink:0;" });
            meta.Children.Add(new Span(used.HasValue
                ? LocFmt("home.disk.used_of", "已用 {0} / {1}", DiskManagementViewModel.FormatBytes(used), DiskManagementViewModel.FormatBytes(disk.TotalBytes))
                : DiskManagementViewModel.FormatBytes(disk.TotalBytes))
            {
                Style = "line-height:14px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;min-width:0;"
            });
            card.Children.Add(meta);
        }

        return WrapHomeSurface(card, hostStyle: "min-width:0;", radius: 10f);
    }

    private static Node BuildDiskIconBox(DiskInfo disk, bool dark)
    {
        var shadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";
        var box = new Div
        {
            Style = $"width:30px;height:30px;border-radius:8px;background:var(--home-card-subtle);{shadow}display:flex;align-items:center;justify-content:center;flex-shrink:0;"
        };
        box.Children.Add(FluentIcon.Create(
            IsNetworkDisk(disk) ? AppIcons.Network : AppIcons.ExternalDrive,
            16,
            dark ? "#ECEEF2" : "#1D1D1F"));
        return box;
    }

    private static Node BuildDiskMeter(double usedPercent, bool dark)
    {
        // Exact Views/HomeDashboard.axaml.cs threshold: >= 75% uses WarningBrush
        var warn = usedPercent >= 75;
        var fillColor = warn
            ? (dark ? "var(--warning)" : "#946200")
            : (dark ? "var(--accent)" : "#2463D4");
        var clamped = Math.Clamp(Math.Max(0.5, usedPercent), 0.5, 100);
        var track = new Div
        {
            Class = "home-disk-meter-track",
            Style = "height:5px;border-radius:999px;background:var(--home-meter-track);overflow:hidden;"
        };
        track.Children.Add(new Div
        {
            Style = $"height:5px;width:{clamped:0.#}%;background:{fillColor};border-radius:999px;"
        });
        return track;
    }

    private Node BuildDiskEjectButton(DiskInfo disk)
    {
        var eject = GlobalControls.Button(
            null,
            () => FireAndForget(EjectDiskAsync(disk)),
            "ghost",
            iconPath: AppIcons.Eject,
            iconSize: 12,
            title: LocFmt("home.disk.eject_tooltip", "安全推出 {0}", disk.Name),
            isIconOnly: true);
        eject.Style = "width:24px;height:24px;border-radius:6px;";
        return new Div
        {
            Class = "home-disk-eject",
            Style = "flex-shrink:0;",
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e => e.StopPropagation(),
            Children = { eject }
        };
    }

    /* ============================================================
       WORKGROUPS PRESETS STRIP (auto-hidden when empty)
       ============================================================ */
    private Node BuildWorkgroupsStrip(float width, bool dark)
    {
        var section = new Div { Style = "display:flex;flex-direction:column;gap:8px;min-width:0;" };
        var hdr = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;height:24px;min-height:24px;" };
        hdr.Children.Add(new Span(Loc("home.section.workgroups", "工作组")) { Style = "font-size:13px;line-height:18px;font-weight:600;color:var(--text-primary);" });
        hdr.Children.Add(BuildWorkgroupsLink(Loc("home.action.manage_workgroups", "管理"), dark));
        section.Children.Add(hdr);

        var maxCols = width >= 680f ? 3 : width >= 420f ? 2 : 1;
        var cols = Math.Max(1, Math.Min(maxCols, _presets.Length));
        var strip = new Div
        {
            Style = $"display:grid;grid-template-columns:repeat({cols}, minmax(0, 1fr));gap:10px;min-width:0;"
        };
        var smallShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";
        foreach (var preset in _presets)
        {
            var card = new Div
            {
                Class = "home-card-surface home-preset-card",
                Style = ThemeStylesheet.IsThemedBackdrop
                    ? "position:relative;z-index:1;flex-direction:row;align-items:center;gap:10px;padding:10px 12px;background:transparent;box-shadow:none;cursor:pointer;min-width:0;"
                    : "position:relative;z-index:1;flex-direction:row;align-items:center;gap:10px;padding:10px 12px;box-shadow:none;cursor:pointer;min-width:0;",
                OnClick = _ => ApplyPreset(preset)
            };
            card.Attributes["data-home-preset-id"] = preset.Id.ToString("N");
            card.Attributes["title"] = string.Join("\n", preset.Session.Paths.Where(p => !string.IsNullOrEmpty(p)).Take(6));

            var iconBox = new Div
            {
                Style = $"width:28px;height:28px;border-radius:7px;background:var(--home-card-subtle);{smallShadow}display:flex;align-items:center;justify-content:center;flex-shrink:0;"
            };
            iconBox.Children.Add(FluentIcon.Create(AppIcons.SquareMultiple, 14, dark ? "#ECEEF2" : "#1D1D1F"));
            card.Children.Add(iconBox);

            var col = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
            col.Children.Add(new Span(preset.Name)
            {
                Style = "font-size:12px;line-height:16px;font-weight:600;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            col.Children.Add(new Span(LocFmt("home.preset.tab_count", "一键打开 {0} 个页签", preset.Session.Paths.Length))
            {
                Style = "font-size:11px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            card.Children.Add(col);
            strip.Children.Add(WrapHomeSurface(card, hostStyle: "min-width:0;", radius: 10f));
        }
        section.Children.Add(strip);
        return section;
    }

    private Node BuildWorkgroupsLink(string label, bool dark)
    {
        var wrap = new Div { Style = "position:relative;flex-shrink:0;" };
        var link = (Div)BuildSectionLink(label, () =>
        {
            _showCustomizePopover = false;
            _showSuggestions = false;
            if (!_showWorkgroupsPopover) OnBeforeOpenPopup?.Invoke();
            _showWorkgroupsPopover = !_showWorkgroupsPopover;
            Invalidate();
        }, stopPropagation: true);
        link.Ref = _workgroupsBtnRef;
        wrap.Children.Add(link);

        if (_showWorkgroupsPopover)
        {
            var popover = new Div
            {
                Style = "display:flex;flex-direction:column;gap:2px;",
                OnClick = e => e.StopPropagation()
            };
            if (_presets.Length == 0)
            {
                popover.Children.Add(new Span("暂无已保存的工作组")
                {
                    Style = "padding:8px;font-size:12px;color:var(--text-muted);text-align:center;"
                });
            }
            else
            {
                foreach (var preset in _presets)
                {
                    var row = new Div
                    {
                        Class = "sidebar-item",
                        Style = "height:32px;padding:0 8px;gap:8px;",
                        OnClick = _ =>
                        {
                            _showWorkgroupsPopover = false;
                            Invalidate();
                            ApplyPreset(preset);
                        }
                    };
                    row.Attributes["data-home-popover-preset-id"] = preset.Id.ToString("N");
                    row.Children.Add(FluentIcon.Create(AppIcons.SquareMultiple, 14, dark ? "#93C5FD" : "#2463D4"));
                    row.Children.Add(new Span(preset.Name)
                    {
                        Style = "flex:1;min-width:0;font-size:12px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                    });
                    row.Children.Add(new Span($"{preset.Session.Paths.Length}")
                    {
                        Style = "font-size:10.5px;color:var(--text-muted);flex-shrink:0;"
                    });
                    popover.Children.Add(row);
                }
            }
            popover.Children.Add(new Div { Style = "height:1px;background:var(--sidebar-divider);margin:4px 2px;" });
            var settingsRow = new Div
            {
                Class = "sidebar-item",
                Style = "height:28px;padding:0 8px;gap:8px;font-size:12px;color:var(--text-secondary);",
                OnClick = _ =>
                {
                    _showWorkgroupsPopover = false;
                    _openPage("Settings");
                }
            };
            settingsRow.Children.Add(FluentIcon.Create(AppIcons.Settings, 13, dark ? "#A4AAB5" : "#59606B"));
            settingsRow.Children.Add(new Span("打开设置…"));
            popover.Children.Add(settingsRow);
            wrap.Children.Add(WrapPopupGlass(popover, "position:absolute;top:28px;right:0;width:236px;z-index:82;", radius: 10f, contentStyle: "padding:8px;"));
        }

        return wrap;
    }

    private void ApplyPreset(TabGroupPreset preset)
    {
        if (OnApplyPreset != null)
        {
            OnApplyPreset(preset);
            return;
        }
        FireAndForget(ApplyPresetFallbackAsync(preset), "HomeDashboard.ApplyPreset");
    }

    private async Task ApplyPresetFallbackAsync(TabGroupPreset preset)
    {
        string? firstValidPath;
        try
        {
            var validator = CanRestorePresetFolderOverrideForTests ?? TabGroupCoordinator.CanRestoreFolder;
            firstValidPath = await Task.Run(() =>
                preset.Session.Paths.FirstOrDefault(p => !string.IsNullOrEmpty(p) && validator(p)))
                .ConfigureAwait(false);
        }
        catch
        {
            firstValidPath = null;
        }

        void Finish()
        {
            if (!string.IsNullOrEmpty(firstValidPath))
                _navigate(firstValidPath);
            else
                ToastManager.Show(Loc("tabs.preset.unavailable", $"工作组「{preset.Name}」暂无可访问目录"), "error", 2200);
        }

        if (Dispatcher.UIThread.CheckAccess())
            Finish();
        else
            Dispatcher.UIThread.Post(Finish);
    }

    /* ============================================================
       MODULE 2 & 3: Equal-Height Bento Row (常用目录 + 刚刚处理)
       ============================================================ */
    private Node BuildFrequentFoldersSection(bool hideWorkgroupsLink, bool dark)
    {
        var section = new Div { Style = "display:flex;flex-direction:column;gap:8px;min-width:0;" };
        var hdr = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;height:26px;min-height:26px;" };
        hdr.Children.Add(new Span(Loc("home.section.frequent_folders", "常用目录")) { Style = "font-size:13px;line-height:18px;font-weight:600;color:var(--text-primary);" });
        if (!hideWorkgroupsLink)
            hdr.Children.Add(BuildWorkgroupsLink(Loc("home.action.workgroups", "工作组"), dark));
        section.Children.Add(hdr);

        var card = new Div
        {
            Class = "home-card-surface",
            Style = ThemeStylesheet.IsThemedBackdrop
                ? "position:relative;z-index:1;flex:1;min-height:180px;padding:6px;gap:1px;min-width:0;background:transparent;box-shadow:none;"
                : "position:relative;z-index:1;flex:1;min-height:180px;padding:6px;gap:1px;min-width:0;box-shadow:none;"
        };
        var homeDir = ResolveHomeDir();
        IReadOnlyList<FrequentFolderDisplay> rows;
        if (_frequentFolders.Count > 0)
        {
            rows = _frequentFolders;
        }
        else if (_fileList.PinnedFolders.Count > 0)
        {
            rows = _fileList.PinnedFolders.Take(5).Select(p =>
                new FrequentFolderDisplay(
                    p.FolderPath,
                    InterfaceLocationNames.Get(p.FolderPath, homeDir) ?? p.DisplayName,
                    HomePathFormatting.FormatParentPath(p.FolderPath, homeDir),
                    default,
                    FindGitBranchName(p.FolderPath))).ToArray();
        }
        else
        {
            rows = [];
        }

        if (rows.Count == 0)
        {
            card.Children.Add(BuildEmptyHint(Loc("home.empty.workspaces", "访问常用目录或保存工作组后，会显示在这里。")));
        }
        else
        {
            foreach (var item in rows)
            {
                var row = new Div
                {
                    Class = "home-row-container",
                    Style = "justify-content:space-between;gap:12px;padding:6px 8px;border-radius:7px;cursor:pointer;min-width:0;",
                    OnClick = _ =>
                    {
                        if (ConsumeSuppressedClick()) return;
                        OpenPath(item.FullPath, isDirectory: true);
                    }
                };
                WireDragOut(row, item.FullPath, isDir: true);
                row.Attributes["title"] = item.FullPath;

                var left = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;" };
                left.Children.Add(BuildEntryIcon(item.FullPath, isDir: true, size: 24, dark: dark));

                var labels = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
                var titleRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;" };
                // Use flex-shrink:1 (not flex:1) so Git branch pill sits right beside the name like Avalonia StackPanel
                titleRow.Children.Add(new Span(item.Name)
                {
                    Style = "flex-shrink:1;min-width:0;font-size:13px;line-height:16px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                if (!string.IsNullOrEmpty(item.GitBranch))
                {
                    var gitShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";
                    titleRow.Children.Add(new Span(item.GitBranch)
                    {
                        Class = "home-git-pill",
                        Style = $"display:inline-flex;align-items:center;flex-shrink:0;max-width:96px;padding:1px 5px;border-radius:4px;background:var(--home-card-subtle);{gitShadow}font-family:var(--font-mono);font-size:10px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                    });
                }
                labels.Children.Add(titleRow);
                labels.Children.Add(new Span(item.ParentPath)
                {
                    Style = "min-width:0;font-size:11px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                left.Children.Add(labels);
                row.Children.Add(left);

                // Hover swap matching Avalonia HomeDashboard.axaml.cs: timestamp → Open in New Tab / Locate
                row.Children.Add(BuildRightHoverSlot(
                    item.LastUsedUtc != default ? FormatRelativeTime(item.LastUsedUtc) : "",
                    [
                        (AppIcons.Plus, Loc("home.action.open_in_new_tab", "在新页签中打开"), () => OpenInNewTab(item.FullPath)),
                        (AppIcons.Location, Loc("home.action.locate", "在文件夹中定位"), () => RevealPath(item.FullPath))
                    ]));

                card.Children.Add(row);
            }
        }

        section.Children.Add(WrapHomeSurface(card, hostStyle: "flex:1;min-width:0;", radius: 10f));
        return section;
    }

    private Node BuildInboxSection(bool dark)
    {
        var section = new Div { Style = "display:flex;flex-direction:column;gap:8px;min-width:0;" };
        var hdr = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;height:26px;min-height:26px;" };
        hdr.Children.Add(new Span(Loc("home.section.inbox", "刚刚处理")) { Style = "font-size:13px;line-height:18px;font-weight:600;color:var(--text-primary);" });

        hdr.Children.Add(BuildMiniSegmented(
            [
                (HomeInboxFilter.All, Loc("home.inbox.all", "全部")),
                (HomeInboxFilter.Downloads, Loc("home.inbox.downloads", "下载")),
                (HomeInboxFilter.Edited, Loc("home.inbox.edited", "最近使用"))
            ],
            _inboxFilter,
            next =>
            {
                _inboxFilter = next;
                FireAndForget(LoadRecentFilesAsync(CancellationToken.None));
                Invalidate();
            }));
        section.Children.Add(hdr);

        var card = new Div
        {
            Class = "home-card-surface",
            Style = ThemeStylesheet.IsThemedBackdrop
                ? "position:relative;z-index:1;flex:1;min-height:180px;padding:6px;gap:1px;min-width:0;background:transparent;box-shadow:none;"
                : "position:relative;z-index:1;flex:1;min-height:180px;padding:6px;gap:1px;min-width:0;box-shadow:none;"
        };
        var homeDir = ResolveHomeDir();

        if (_recentItems.Count == 0)
        {
            card.Children.Add(BuildEmptyHint(Loc("home.empty.inbox", "暂时没有近期文件。")));
        }
        else
        {
            foreach (var item in _recentItems)
            {
                var name = Path.GetFileName(item.Path);
                if (string.IsNullOrEmpty(name)) name = item.Path;
                var parent = HomePathFormatting.FormatParentPath(item.Path, homeDir);

                var row = new Div
                {
                    Class = "home-row-container",
                    Style = "justify-content:space-between;gap:12px;padding:6px 8px;border-radius:7px;cursor:pointer;min-width:0;",
                    OnClick = _ =>
                    {
                        if (ConsumeSuppressedClick()) return;
                        OpenPath(item.Path, item.IsDirectory);
                    }
                };
                WireDragOut(row, item.Path, item.IsDirectory);
                row.Attributes["title"] = item.Path;

                var left = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;" };
                left.Children.Add(BuildEntryIcon(item.Path, item.IsDirectory, size: 24, dark: dark));

                var labels = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
                labels.Children.Add(new Span(name)
                {
                    Style = "min-width:0;font-size:13px;line-height:16px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                labels.Children.Add(new Span(parent)
                {
                    Style = "min-width:0;font-size:11px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                left.Children.Add(labels);
                row.Children.Add(left);

                // Hover swap matching Avalonia HomeDashboard.axaml.cs: timestamp → Quick Preview / Locate
                row.Children.Add(BuildRightHoverSlot(
                    item.TimestampUtc != default ? FormatRelativeTime(item.TimestampUtc) : "",
                    [
                        (AppIcons.Eye, Loc("home.action.preview", "快速预览"), () => PreviewPath(item.Path, item.IsDirectory)),
                        (AppIcons.Location, Loc("home.action.locate", "在文件夹中定位"), () => RevealPath(item.Path))
                    ]));

                card.Children.Add(row);
            }
        }

        section.Children.Add(WrapHomeSurface(card, hostStyle: "flex:1;min-width:0;", radius: 10f));
        return section;
    }

    /* ============================================================
       MODULE 4: Unified Collections & Tags
       ============================================================ */
    private Node BuildCollectionsSection(bool dark)
    {
        var isGrid = string.Equals(_prefs.CollectionViewMode, HomeCollectionViewModes.Grid, StringComparison.OrdinalIgnoreCase);

        var section = new Div { Style = "display:flex;flex-direction:column;gap:8px;min-width:0;" };
        var hdr = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;height:26px;min-height:26px;" };
        hdr.Children.Add(new Span(Loc("home.section.collections", "收藏与标签")) { Style = "font-size:13px;line-height:18px;font-weight:600;color:var(--text-primary);" });

        hdr.Children.Add(BuildMiniSegmented(
            [
                (HomeCollectionViewModes.List, Loc("home.collections.view_list", "列表")),
                (HomeCollectionViewModes.Grid, Loc("home.collections.view_grid", "网格"))
            ],
            isGrid ? HomeCollectionViewModes.Grid : HomeCollectionViewModes.List,
            mode => SaveSectionPrefs(_prefs with { CollectionViewMode = mode })));

        section.Children.Add(hdr);

        var activePaths = GetActiveCollectionPaths();
        var activeTag = GetActiveTag();
        var dropStyle = _collectionsDropActive
            ? "box-shadow:0 0 0 1.5px var(--accent);background:var(--accent-medium);"
            : (ThemeStylesheet.IsThemedBackdrop ? "background:transparent;box-shadow:none;" : "box-shadow:none;");
        var card = new Div
        {
            Class = _collectionsDropActive ? "home-card-surface drop-target" : "home-card-surface",
            Style = $"position:relative;z-index:1;padding:0;gap:0;overflow:hidden;min-width:0;{dropStyle}",
            OnDragEnter = HandleCollectionsDragOver,
            OnDragOver = HandleCollectionsDragOver,
            OnDragLeave = _ =>
            {
                if (_collectionsDropActive)
                {
                    _collectionsDropActive = false;
                    Invalidate();
                }
            },
            OnDrop = HandleCollectionsDrop
        };

        // Top toolbar: colored tag pills + "+ 新建标签" + subtle hairline bottom divider
        var toolbar = new Div
        {
            Style = "display:flex;flex-direction:row;flex-wrap:wrap;padding:10px 12px 4px 12px;border-bottom:1px solid var(--home-card-divider);"
        };
        toolbar.Children.Add(BuildTagPill(AllTagKey, Loc("home.collections.all", "全部"), _pathTags.Count, null));
        foreach (var tag in _loadedTags)
        {
            var key = TagKey(tag);
            var count = _tagPaths.TryGetValue(key, out var list) ? list.Count : 0;
            if (count == 0 && !tag.IsCustom) continue;
            toolbar.Children.Add(BuildTagPill(key, tag.DisplayName, count, tag.ColorHex));
        }
        toolbar.Children.Add(BuildAddTagPill());
        card.Children.Add(toolbar);

        var visiblePaths = activePaths.Take(_collectionVisibleLimit).ToArray();
        var remaining = Math.Max(0, activePaths.Length - visiblePaths.Length);

        if (visiblePaths.Length == 0)
        {
            var emptyText = activeTag != null
                ? LocFmt("home.empty.tag_folder", "“{0}”下还没有文件，可将文件直接拖到这里收藏。", activeTag.DisplayName)
                : Loc("home.empty.collections", "还没有收藏项目。新建标签，或将文件拖到上方标签胶囊中即可收藏。");
            card.Children.Add(BuildEmptyHint(emptyText));
        }
        else if (isGrid)
        {
            // Exact Views/HomeDashboard.axaml.cs CreateCollectionGridTile: 206px horizontal tiles in WrapPanel
            var grid = new Div
            {
                Style = "display:flex;flex-direction:row;flex-wrap:wrap;padding:10px 4px 4px 12px;"
            };
            var homeDir = ResolveHomeDir();
            var tileShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-settings);";
            foreach (var p in visiblePaths)
            {
                var isDir = Directory.Exists(p);
                var name = Path.GetFileName(p);
                if (string.IsNullOrEmpty(name)) name = p;
                var parent = HomePathFormatting.FormatParentPath(p, homeDir);
                var tile = new Div
                {
                    Class = "home-grid-tile",
                    Style = $"width:206px;min-height:54px;margin:0 8px 8px 0;padding:8px 10px;border-radius:10px;background:var(--home-card-subtle);{tileShadow}display:flex;flex-direction:row;align-items:center;gap:10px;cursor:pointer;box-sizing:border-box;",
                    OnClick = _ =>
                    {
                        if (ConsumeSuppressedClick()) return;
                        OpenPath(p, isDir);
                    }
                };
                WireDragOut(tile, p, isDir);
                tile.Attributes["title"] = p;
                tile.Children.Add(BuildEntryIcon(p, isDir, size: 26, dark: dark));
                var labels = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
                labels.Children.Add(new Span(name)
                {
                    Style = "min-width:0;font-size:12px;line-height:16px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                labels.Children.Add(new Span(parent)
                {
                    Style = "min-width:0;font-size:11px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                tile.Children.Add(labels);
                grid.Children.Add(tile);
            }
            card.Children.Add(grid);
        }
        else
        {
            var listWrap = new Div { Style = "display:flex;flex-direction:column;gap:1px;padding:6px;min-width:0;" };
            var homeDir = ResolveHomeDir();
            foreach (var p in visiblePaths)
            {
                var isDir = Directory.Exists(p);
                var name = Path.GetFileName(p);
                if (string.IsNullOrEmpty(name)) name = p;
                var parent = HomePathFormatting.FormatParentPath(p, homeDir);

                var row = new Div
                {
                    Class = "home-row-container",
                    Style = "justify-content:space-between;gap:10px;padding:6px 8px;border-radius:7px;cursor:pointer;min-width:0;",
                    OnClick = _ =>
                    {
                        if (ConsumeSuppressedClick()) return;
                        OpenPath(p, isDir);
                    },
                    OnPointerEnter = _ => _hoveredCollectionPath = p,
                    OnPointerLeave = _ => { if (string.Equals(_hoveredCollectionPath, p, StringComparison.Ordinal)) _hoveredCollectionPath = null; }
                };
                WireDragOut(row, p, isDir);
                row.Attributes["title"] = p;

                var left = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;" };
                left.Children.Add(BuildEntryIcon(p, isDir, size: 24, dark: dark));

                var labels = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
                var titleLine = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;" };
                titleLine.Children.Add(new Span(name)
                {
                    Style = "flex-shrink:1;min-width:0;font-size:13px;line-height:16px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                labels.Children.Add(titleLine);
                labels.Children.Add(new Span(parent)
                {
                    Style = "min-width:0;font-size:11px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                left.Children.Add(labels);
                row.Children.Add(left);

                // Inline tag chips when viewing "全部"
                if (_activeTagKey == AllTagKey && _pathTags.TryGetValue(p, out var itemTags) && itemTags.Count > 0)
                {
                    var chipRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;" };
                    var chipShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";
                    foreach (var t in itemTags.Take(2))
                    {
                        var chip = new Div
                        {
                            Style = $"display:inline-flex;flex-direction:row;align-items:center;gap:4px;padding:1px 6px;border-radius:999px;background:var(--home-card-subtle);{chipShadow}"
                        };
                        if (!string.IsNullOrEmpty(t.ColorHex))
                        {
                            chip.Children.Add(new Div
                            {
                                Style = $"width:6px;height:6px;border-radius:999px;background:{t.ColorHex};flex-shrink:0;"
                            });
                        }
                        chip.Children.Add(new Span(t.DisplayName)
                        {
                            Style = "font-size:10px;line-height:14px;color:var(--text-muted);white-space:nowrap;"
                        });
                        chipRow.Children.Add(chip);
                    }
                    row.Children.Add(chipRow);
                }

                // Inline script run pill (or setup pill for unconfigured scripts) matching Avalonia HomeDashboard
                if (!isDir && DistributionChannel.SupportsSystemIntegration && _workspace != null && _scriptRunner != null && Path.IsPathFullyQualified(p))
                {
                    var cmds = _workspace.GetCommands(p);
                    if (cmds.Count > 0)
                    {
                        var primary = cmds[0];
                        var isStop = primary.MenuIcon == HomeScriptMenuIcon.Stop;
                        var runPill = new Div
                        {
                            Class = "home-script-run",
                            Style = "flex-shrink:0;",
                            OnPointerDown = e => e.StopPropagation(),
                            OnClick = e =>
                            {
                                e.StopPropagation();
                                FireAndForget(RunScriptAsync(p, primary));
                            }
                        };
                        runPill.Attributes["title"] = primary.Command;
                        runPill.Children.Add(FluentIcon.Create(
                            isStop ? AppIcons.Stop : AppIcons.Play,
                            10,
                            isStop ? (dark ? "#F87171" : "#E52636") : (dark ? "#6FD196" : "#23784D")));
                        runPill.Children.Add(new Span(primary.Name));
                        row.Children.Add(runPill);
                    }
                    else if (HomeScriptCommand.IsScript(p))
                    {
                        var setupPill = new Div
                        {
                            Class = "home-script-run",
                            Style = "flex-shrink:0;background:var(--home-script-setup-bg);color:var(--home-script-setup-fg);",
                            OnPointerDown = e => e.StopPropagation(),
                            OnClick = e =>
                            {
                                e.StopPropagation();
                                OpenScriptCommandsDialog(p);
                            }
                        };
                        setupPill.Attributes["title"] = Loc("编辑脚本命令…", "编辑脚本命令…");
                        setupPill.Children.Add(new Span(Loc("home.script.configure", "配置命令")));
                        row.Children.Add(setupPill);
                    }
                }

                row.Children.Add(BuildRightHoverSlot(
                    FormatFileMeta(p, isDir),
                    [
                        (AppIcons.Eye, Loc("home.action.preview", "快速预览"), () => PreviewPath(p, isDir)),
                        (AppIcons.Location, Loc("home.action.locate", "在文件夹中定位"), () => RevealPath(p))
                    ]));

                listWrap.Children.Add(row);
            }

            card.Children.Add(listWrap);
        }

        if (remaining > 0)
        {
            var moreWrap = new Div { Style = "display:flex;justify-content:center;padding:2px 0 10px 0;" };
            moreWrap.Children.Add(BuildSectionLink(
                LocFmt("home.collections.show_more", "显示更多（还有 {0} 项）", remaining),
                () =>
                {
                    _collectionVisibleLimit += CollectionPageSize;
                    Invalidate();
                }));
            card.Children.Add(moreWrap);
        }

        section.Children.Add(WrapHomeSurface(card, hostStyle: "min-width:0;", radius: 10f));
        return section;
    }

    private Node BuildAddTagPill()
    {
        var pill = new Div
        {
            Style = "height:26px;padding:0 10px;margin:0 6px 6px 0;border-radius:999px;background:transparent;border:1px solid var(--home-card-border);display:inline-flex;flex-direction:row;align-items:center;cursor:pointer;transition:background-color 110ms ease,border-color 110ms ease,color 110ms ease;",
            OnClick = _ => OpenCreateTagDialog()
        };
        pill.Children.Add(new Span("+ " + Loc("home.tag.new", "新建标签"))
        {
            Style = "font-size:12px;font-weight:500;color:var(--text-muted);white-space:nowrap;"
        });
        return pill;
    }

    private void OpenCreateTagDialog()
    {
        if (_tags == null)
        {
            OnManageCollections?.Invoke();
            return;
        }
        var draft = "";
        long modalId = 0;
        void Submit()
        {
            var trimmed = draft.Trim();
            if (string.IsNullOrEmpty(trimmed)) return;
            AwModalHost.Close(modalId);
            FireAndForget(CreateTagAsync(trimmed), "HomeCreateTag");
        }
        modalId = AwModalHost.Show(
            Loc("home.tag.create_title", "新建标签"),
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:12px;" };
                root.Children.Add(new global::AwAUI.UI.Input
                {
                    Style = "height:32px;padding:0 10px;border-radius:7px;background:var(--dialog-group-bg);box-shadow:var(--shadow-control);border:none;outline:none;font-size:13px;color:var(--text-primary);",
                    Placeholder = Loc("home.tag.create_title", "新建标签"),
                    Value = draft,
                    OnInput = e => draft = e.Value ?? "",
                    OnSubmit = _ => Submit()
                });
                var footer = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;padding-top:4px;" };
                footer.Children.Add(GlobalControls.Button(Loc("取消", "取消"), () => AwModalHost.Close(modalId), "secondary", compact: true));
                footer.Children.Add(GlobalControls.Button(Loc("确定", "确定"), Submit, "primary", compact: true));
                root.Children.Add(footer);
                return root;
            },
            width: 340,
            onEnterConfirm: Submit);
    }

    private async Task CreateTagAsync(string name)
    {
        if (_tags == null) return;
        try
        {
            await _tags.CreateTagAsync(name).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => FireAndForget(LoadCollectionsAsync(CancellationToken.None), "ReloadTags"));
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show(ex.Message, "error"));
        }
    }

    private Node BuildTagPill(string key, string label, int count, string? colorHex)
    {
        var active = string.Equals(_activeTagKey, key, StringComparison.Ordinal);
        var bg = active ? "var(--interaction-selected)" : "var(--home-card-subtle)";
        var fg = active ? "var(--accent)" : "var(--text-secondary)";
        var pillShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";

        var pill = new Div
        {
            Style = $"height:26px;padding:0 10px;margin:0 6px 6px 0;border-radius:999px;background:{bg};{pillShadow}display:inline-flex;flex-direction:row;align-items:center;gap:6px;cursor:pointer;transition:background-color 110ms ease;",
            OnClick = _ =>
            {
                _activeTagKey = key;
                _collectionVisibleLimit = CollectionPageSize;
                Invalidate();
            }
        };
        if (!string.IsNullOrEmpty(colorHex))
        {
            pill.Children.Add(new Div
            {
                Style = $"width:7px;height:7px;border-radius:999px;background:{colorHex};flex-shrink:0;"
            });
        }
        pill.Children.Add(new Span(label)
        {
            Style = $"font-size:12px;font-weight:500;color:{fg};white-space:nowrap;"
        });
        pill.Children.Add(new Span(count.ToString())
        {
            Style = $"font-size:11px;color:{(active ? "var(--accent)" : "var(--text-muted)")};"
        });
        return pill;
    }

    /* ============================================================
       Shared compact HomeDashboard controls
       ============================================================ */
    private Node BuildEntryIcon(string path, bool isDir, int size, bool dark)
    {
        var slotW = size + 2;
        var slot = new Div
        {
            Style = $"width:{slotW}px;height:{size}px;display:flex;align-items:center;justify-content:center;flex-shrink:0;"
        };

        if (isDir)
        {
            try
            {
                var bmp = SvgIconCache.GetFolderIcon(size * 2);
                if (bmp.NativeBitmap is { } awBmp)
                {
                    slot.Children.Add(new Image
                    {
                        Source = ImageSource.FromBitmap(awBmp),
                        Width = size,
                        Height = size,
                        Style = $"width:{size}px;height:{size}px;object-fit:contain;flex-shrink:0;"
                    });
                    return slot;
                }
            }
            catch { }

            slot.Children.Add(FluentIcon.Create(AppIcons.FolderSolid, size, dark ? "#59DBFE" : "#29C5F6"));
            return slot;
        }

        // Photo / previewable file thumbnail (matches Controls/HomeFileImage.cs)
        if (_thumbCache.TryGetValue(path, out var thumbBmp) && thumbBmp?.NativeBitmap is { } awThumb)
        {
            slot.Children.Add(new Image
            {
                Source = ImageSource.FromBitmap(awThumb),
                Width = size,
                Height = size,
                Style = $"width:{size}px;height:{size}px;object-fit:contain;border-radius:3px;box-shadow:var(--shadow-thumbnail);flex-shrink:0;"
            });
            return slot;
        }

        if (_thumbnails != null && CanRequestHomeThumbnail(path) && _thumbInflight.TryAdd(path, 1))
            FireAndForget(LoadHomeThumbnailAsync(path), "HomeThumb");

        // File type badge icon via SvgIconCache + FileIconResolver (matches FileEntryToIconConverter)
        try
        {
            var name = Path.GetFileName(path);
            var ext = Path.GetExtension(name);
            var iconKey = FileIconResolver.ResolveIconKey(ext, name);
            var fileBmp = SvgIconCache.GetFileIcon(iconKey, ext, size * 2);
            if (fileBmp.NativeBitmap is { } awFile)
            {
                slot.Children.Add(new Image
                {
                    Source = ImageSource.FromBitmap(awFile),
                    Width = size,
                    Height = size,
                    Style = $"width:{size}px;height:{size}px;object-fit:contain;flex-shrink:0;"
                });
                return slot;
            }
        }
        catch { }

        slot.Children.Add(FluentIcon.Create(
            HomeFolderTransitionView.ResolveIconPath(path, false),
            size - 2,
            HomeFolderTransitionView.ResolveIconColor(path, dark)));
        return slot;
    }

    private bool CanRequestHomeThumbnail(string path)
    {
        if (_thumbnails == null || string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
            return false;
        var ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return false;
        return MacThumbnailService.SupportsThumbnailExtension(ext) || _thumbnails.IsImageFile(ext);
    }

    private async Task LoadHomeThumbnailAsync(string path)
    {
        if (_thumbnails == null) return;
        try
        {
            var bmp = await _thumbnails.GetThumbnailBitmapAsync(path, 64, CancellationToken.None).ConfigureAwait(false);
            _thumbCache[path] = bmp;
            if (bmp != null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsMounted) Invalidate();
                });
            }
        }
        catch
        {
            _thumbCache[path] = null;
        }
        finally
        {
            _thumbInflight.TryRemove(path, out _);
        }
    }

    private static Node BuildSectionLink(string label, Action onClick, bool stopPropagation = false)
    {
        var link = new Div
        {
            Class = "btn ghost",
            Style = "height:24px;min-height:24px;padding:0 8px;border-radius:7px;font-size:12px;color:var(--text-muted);font-weight:400;",
            OnClick = e =>
            {
                if (stopPropagation) e.StopPropagation();
                onClick();
            }
        };
        link.Children.Add(new Span(label));
        return link;
    }

    private static Node BuildMiniSegmented<T>(IReadOnlyList<(T Value, string Label)> items, T activeValue, Action<T> onSelect)
    {
        var trackShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";
        var track = new Div
        {
            Style = $"background:var(--home-mini-seg-bg);border-radius:7px;padding:2px;{trackShadow}display:inline-flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;"
        };
        foreach (var (value, label) in items)
        {
            var active = EqualityComparer<T>.Default.Equals(value, activeValue);
            var seg = new Div
            {
                Style = $"height:22px;padding:0 8px;border-radius:5px;display:inline-flex;align-items:center;justify-content:center;font-size:11px;font-weight:500;white-space:nowrap;cursor:pointer;background:{(active ? "var(--home-card-subtle)" : "transparent")};color:{(active ? "var(--text-primary)" : "var(--text-secondary)")};transition:background-color 110ms ease,color 110ms ease;",
                OnClick = _ => onSelect(value)
            };
            seg.Children.Add(new Span(label));
            track.Children.Add(seg);
        }
        return track;
    }

    private static Node WrapHomeSurface(Div body, string? hostStyle = null, float radius = 10f)
    {
        if (ThemeStylesheet.IsThemedBackdrop)
        {
            return new Div
            {
                Style = $"position:relative;overflow:visible;border-radius:{radius:0.#}px;display:flex;flex-direction:column;{hostStyle}",
                Children =
                {
                    new AwBackdropGlassSurface
                    {
                        CornerRadius = radius,
                        OuterShadow = ShadowPreset.SettingsSurface,
                        RimThickness = 0.5f,
                        InlineStyle = "flex:1;min-height:0;width:100%;",
                        Child = body
                    }
                }
            };
        }

        return GlobalControls.OuterShadowCard(ShadowPreset.SettingsSurface, radius, body, hostStyle);
    }

    private static Node WrapPopupGlass(Node inner, string hostStyle, float radius = 10f, string? contentStyle = null) => new Div
    {
        Style = $"{hostStyle}overflow:visible;",
        OnClick = e => e.StopPropagation(),
        Children =
        {
            new AwBackdropGlassSurface
            {
                CornerRadius = radius,
                IsPopupGlass = true,
                ForceLiveBlur = true,
                OuterShadow = ShadowPreset.PopupGlass,
                RimThickness = 0.5f,
                ContentStyle = contentStyle,
                Child = inner
            }
        }
    };

    private static Node BuildRightHoverSlot(
        string timestampText,
        IReadOnlyList<(string IconPath, string Tooltip, Action OnClick)> actions)
    {
        var slot = new Div
        {
            Style = "position:relative;min-width:60px;height:26px;display:flex;align-items:center;justify-content:flex-end;flex-shrink:0;"
        };

        slot.Children.Add(new Span(timestampText)
        {
            Class = "home-row-meta",
            Style = "font-size:11px;line-height:14px;color:var(--text-muted);white-space:nowrap;pointer-events:none;"
        });

        var actionBar = new Div
        {
            Class = "home-row-actions",
            Style = "position:absolute;right:0;top:0;bottom:0;display:flex;flex-direction:row;align-items:center;gap:2px;",
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e => e.StopPropagation()
        };
        foreach (var (iconPath, tooltip, handler) in actions)
        {
            actionBar.Children.Add(GlobalControls.Button(null, handler, "ghost", iconPath: iconPath, iconSize: 13, title: tooltip, isIconOnly: true));
        }
        slot.Children.Add(actionBar);
        return slot;
    }

    private static Node BuildEmptyHint(string text) => new Div
    {
        Style = "flex:1;display:flex;align-items:center;justify-content:center;padding:22px 16px;text-align:center;color:var(--text-muted);font-size:12px;",
        Children = { new Span(text) }
    };

    /* ============================================================
       Actions & Helpers
       ============================================================ */
    private string[] GetActiveCollectionPaths()
    {
        if (_activeTagKey == AllTagKey)
            return _allUniqueCollectionPaths;
        return _tagPaths.TryGetValue(_activeTagKey, out var list) ? [.. list] : [];
    }

    private void OpenCollectionOverlay(string[] paths)
    {
        FileTag? activeTag = _activeTagKey == AllTagKey
            ? null
            : _loadedTags.FirstOrDefault(t => string.Equals(TagKey(t), _activeTagKey, StringComparison.Ordinal));
        var title = activeTag?.DisplayName ?? "全部收藏";
        var accent = activeTag?.ColorHex;
        var homeDir = ResolveHomeDir();

        var items = paths.Select(p =>
        {
            var isDir = Directory.Exists(p);
            var name = Path.GetFileName(p);
            if (string.IsNullOrEmpty(name)) name = p;
            return new HomeFolderOverlayItem(
                p,
                name,
                isDir,
                KindText: isDir ? "文件夹" : Path.GetExtension(p).TrimStart('.').ToUpperInvariant(),
                Subtitle: HomePathFormatting.FormatParentPath(p, homeDir));
        }).ToArray();

        _expandedOverlay = new ExpandedCollectionState(activeTag, title, accent, items);
        Invalidate();
    }

    private async Task TogglePinAsync(string path, string displayName, bool currentlyPinned)
    {
        if (_pinned == null)
        {
            ToastManager.Show("固定服务未初始化", "error");
            return;
        }
        try
        {
            if (currentlyPinned)
            {
                await _pinned.UnpinAsync(path).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => ToastManager.Show($"已取消固定「{displayName}」", "info", 1600));
            }
            else
            {
                await _pinned.PinAsync(path, displayName).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => ToastManager.Show($"已固定「{displayName}」到侧栏", "success", 1600));
            }
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show(ex.Message, "error"));
        }
    }

    private async Task<bool> RenameCollectionTagAsync(FileTag tag, string newName)
    {
        if (_tags == null) return false;
        try
        {
            await _tags.RenameTagAsync(tag, newName).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => ToastManager.Show($"已重命名为「{newName}」", "success"));
            return true;
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show($"重命名失败：{ex.Message}", "error"));
            return false;
        }
    }

    private async Task EjectDiskAsync(DiskInfo disk)
    {
        if (_volumes == null) return;
        try
        {
            var result = await _volumes.EjectVolumeWithResultAsync(disk.Path).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (result.Success)
                {
                    ToastManager.Show($"已推出 {disk.Name}", "success");
                    FireAndForget(LoadDisksAsync(CancellationToken.None));
                }
                else
                {
                    ToastManager.Show(result.ErrorMessage ?? $"无法推出 {disk.Name}", "error");
                }
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show(ex.Message, "error"));
        }
    }

    private string? ResolvePreferredScriptPath(string[] activePaths)
    {
        if (!string.IsNullOrEmpty(_hoveredCollectionPath) &&
            !Directory.Exists(_hoveredCollectionPath) &&
            HomeScriptCommand.IsScript(_hoveredCollectionPath))
            return _hoveredCollectionPath;

        return activePaths.FirstOrDefault(p => !Directory.Exists(p) && HomeScriptCommand.IsScript(p))
            ?? _allUniqueCollectionPaths.FirstOrDefault(p => !Directory.Exists(p) && HomeScriptCommand.IsScript(p))
            ?? _recentItems.Select(r => r.Path).FirstOrDefault(p => !Directory.Exists(p) && HomeScriptCommand.IsScript(p));
    }

    private void OpenScriptCommandsDialog(string scriptPath)
    {
        if (_workspace == null)
        {
            _onOpenScriptEditor?.Invoke();
            return;
        }
        var current = _workspace.GetCommands(scriptPath)
            .Select(c => (
                c.Name,
                c.Command,
                c.MenuIcon switch
                {
                    HomeScriptMenuIcon.Start => "play",
                    HomeScriptMenuIcon.Stop => "stop",
                    _ => "none"
                }))
            .ToList();

        if (current.Count == 0 && HomeScriptCommand.IsScript(scriptPath))
        {
            var def = HomeScriptCommand.Create(scriptPath);
            current.Add((def.Name, def.Command, "play"));
        }

        AwCoreDialogs.ShowHomeScriptCommandsDialog(current, saved =>
        {
            var commands = saved
                .Where(s => !string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.Command))
                .Select(s =>
                {
                    var menuIcon = s.Icon.Trim().ToLowerInvariant() switch
                    {
                        "play" or "start" => HomeScriptMenuIcon.Start,
                        "stop" or "interrupt" => HomeScriptMenuIcon.Stop,
                        _ => HomeScriptMenuIcon.None
                    };
                    return new HomeScriptCommand(
                        Guid.NewGuid().ToString("N"),
                        s.Name.Trim(),
                        s.Command,
                        HomeScriptCommand.DefaultShell)
                    {
                        MenuIcon = menuIcon
                    };
                })
                .ToList();
            try
            {
                _workspace.SaveCommands(scriptPath, commands);
                ToastManager.Show($"已保存 {commands.Count} 条脚本命令", "success", 1600);
                Invalidate();
            }
            catch (Exception ex)
            {
                ToastManager.Show($"保存脚本命令失败：{ex.Message}", "error");
            }
        });
    }

    private async Task RunScriptAsync(string scriptPath, HomeScriptCommand command)
    {
        if (_scriptRunner == null)
        {
            ToastManager.Show("脚本运行器未初始化", "error");
            return;
        }
        try
        {
            await _scriptRunner.RunAsync(scriptPath, command).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => ToastManager.Show($"已启动「{command.Name}」", "success"));
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show($"运行失败：{ex.Message}", "error"));
        }
    }

    private void WireDragOut(Div element, string path, bool isDir)
    {
        element.OnPointerDown = e =>
        {
            if (e.Button != global::AwAUI.Platform.PointerButtons.Left) return;
            _dragPendingPath = path;
            _dragPendingStart = e.Position;
            _suppressNextClick = false;
        };
        element.OnPointerMove = e =>
        {
            if (!string.Equals(_dragPendingPath, path, StringComparison.Ordinal)) return;
            if ((e.Buttons & global::AwAUI.Platform.PointerButtons.Left) == 0)
            {
                _dragPendingPath = null;
                return;
            }
            var dx = Math.Abs(e.Position.X - _dragPendingStart.X);
            var dy = Math.Abs(e.Position.Y - _dragPendingStart.Y);
            if (dx < FileDragService.DragStartThresholdPx && dy < FileDragService.DragStartThresholdPx)
                return;
            _dragPendingPath = null;
            if (e.CurrentTarget is { } sourceEl)
            {
                _suppressNextClick = true;
                var copyOnly = e.Modifiers.HasFlag(global::AwAUI.Platform.KeyModifiers.Alt);
                FileDragService.BeginFileDrag(sourceEl, [path], copyOnly: copyOnly, primaryIsDirectory: isDir);
            }
        };
        element.OnPointerUp = _ => _dragPendingPath = null;
        element.OnPointerCancel = _ => _dragPendingPath = null;
    }

    private bool ConsumeSuppressedClick()
    {
        if (!_suppressNextClick) return false;
        _suppressNextClick = false;
        return true;
    }

    private FileTag? GetActiveTag()
        => _activeTagKey == AllTagKey
            ? null
            : _loadedTags.FirstOrDefault(t => string.Equals(TagKey(t), _activeTagKey, StringComparison.Ordinal));

    private void HandleCollectionsDragOver(DragEvent e)
    {
        var activeTag = GetActiveTag();
        var paths = FileDragService.ExtractPaths(e.Data);
        var canDrop = _tags != null && activeTag != null && paths.Count > 0;
        e.Effect = canDrop
            ? global::AwAUI.Platform.DragDropEffects.Copy
            : global::AwAUI.Platform.DragDropEffects.None;
        if (_collectionsDropActive != canDrop)
        {
            _collectionsDropActive = canDrop;
            Invalidate();
        }
    }

    private void HandleCollectionsDrop(DragEvent e)
    {
        var wasActive = _collectionsDropActive;
        _collectionsDropActive = false;
        var activeTag = GetActiveTag();
        var paths = FileDragService.ExtractPaths(e.Data)
            .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
            .ToArray();

        if (_tags != null && activeTag != null && paths.Length > 0)
        {
            e.Effect = global::AwAUI.Platform.DragDropEffects.Copy;
            FireAndForget(ApplyTagDropAsync(paths, activeTag), "HomeCollectionsDrop");
        }
        else if (_activeTagKey == AllTagKey && paths.Length > 0)
        {
            ToastManager.Show("请先选择一个标签分类，再拖入文件添加标签", "warning", 2200);
        }

        if (wasActive) Invalidate();
    }

    private async Task ApplyTagDropAsync(IReadOnlyList<string> paths, FileTag tag)
    {
        if (_tags == null) return;
        try
        {
            await _tags.SetTagAsync(paths, tag, applied: true).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                ToastManager.Show($"已将 {paths.Count} 项添加到「{tag.DisplayName}」", "success", 1800);
                FireAndForget(LoadCollectionsAsync(CancellationToken.None), "ReloadCollections");
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show($"添加标签失败：{ex.Message}", "error"));
        }
    }

    private void OpenPath(string path, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!_openTracker.TryClaimOpen(path)) return;

        var dir = isDirectory || Directory.Exists(path);
        var isArchive = !dir && ArchiveFormats.IsArchive(path);
        if (OnOpenEntry != null)
        {
            OnOpenEntry(isArchive ? ArchivePathHelper.Build(path, string.Empty) : path, dir || isArchive);
            if (!dir && !isArchive)
                FireAndForget(_workspace?.RecordUseAsync(path), "RecordUse");
            return;
        }
        if (dir)
        {
            _navigate(path);
            return;
        }
        if (isArchive)
        {
            _navigate(ArchivePathHelper.Build(path, string.Empty));
            return;
        }
        FireAndForget(_launcher?.OpenFileAsync(path), "OpenFile");
        FireAndForget(_workspace?.RecordUseAsync(path), "RecordUse");
    }

    private void OpenInNewTab(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (OnOpenInNewTab != null)
            OnOpenInNewTab(path);
        else
            _navigate(path);
    }

    private void PreviewPath(string path, bool isDir)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (OnPreviewEntry != null)
            OnPreviewEntry(path);
        else
            OpenPath(path, isDir);
    }

    private void RevealPath(string path)
        => FireAndForget(_launcher?.RevealInFinderAsync(path));

    private void CopyPath(string path)
    {
        if (_clipboard is not { } clipboard) return;
        FireAndForget(CopyPathCoreAsync(clipboard, path), "HomeCopyPath");
    }

    private static async Task CopyPathCoreAsync(IClipboardService clipboard, string path)
    {
        try
        {
            await clipboard.CopyTextAsync(path).ConfigureAwait(false);
            ToastManager.Show("已复制路径", "success", 1800);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"复制失败：{ex.Message}", "error");
        }
    }

    private static string FormatFileMeta(string path, bool isDir)
    {
        try
        {
            if (isDir)
            {
                var di = new DirectoryInfo(path);
                return di.Exists ? FormatRelativeTime(di.LastWriteTimeUtc) : "";
            }
            var fi = new FileInfo(path);
            if (!fi.Exists) return "";
            var parts = new List<string>(2);
            if (fi.Length > 0) parts.Add(DiskManagementViewModel.FormatBytes(fi.Length));
            parts.Add(FormatRelativeTime(fi.LastWriteTimeUtc));
            return string.Join(" · ", parts);
        }
        catch
        {
            return "";
        }
    }

    private static string TagKey(FileTag tag)
        => $"{tag.Kind}:{FileTagCatalog.NormalizeName(tag.Name).ToUpperInvariant()}";

    private static bool IsNetworkDisk(DiskInfo disk)
    {
        var fmt = disk.Format?.ToLowerInvariant() ?? "";
        var conn = disk.Connection?.ToLowerInvariant() ?? "";
        return fmt.Contains("smb") || fmt.Contains("webdav") || fmt.Contains("nfs") || fmt.Contains("afp") || fmt.Contains("cifs")
            || conn.Contains("network") || conn.Contains("smb") || conn.Contains("webdav");
    }

    private static string FormatDiskSubtitle(DiskInfo disk)
    {
        var parts = new List<string>(2);
        if (disk.IsDiskImage) parts.Add(Loc("home.disk.kind_image", "磁盘映像"));
        else if (disk.IsExternal) parts.Add(Loc("home.disk.kind_external", "外接磁盘"));
        else parts.Add(Loc("home.disk.kind_internal", "内置卷"));
        if (!string.IsNullOrWhiteSpace(disk.Format)) parts.Add(disk.Format.ToUpperInvariant());
        return string.Join(" · ", parts);
    }

    private static string FormatRelativeTime(DateTime utc)
    {
        var elapsed = DateTime.UtcNow - utc;
        if (elapsed.TotalMinutes < 1) return Loc("最近添加", "最近添加");
        if (elapsed.TotalHours < 1) return LocFmt("{0} 分钟前", "{0} 分钟前", (int)elapsed.TotalMinutes);
        if (elapsed.TotalDays < 1) return LocFmt("{0} 小时前", "{0} 小时前", (int)elapsed.TotalHours);
        if (elapsed.TotalDays < 7) return LocFmt("{0} 天前", "{0} 天前", (int)elapsed.TotalDays);
        return utc.ToLocalTime().ToString("yyyy-MM-dd");
    }

    private static string? FindGitBranchName(string directoryPath)
    {
        try
        {
            var current = directoryPath;
            for (var depth = 0; depth < 6 && !string.IsNullOrEmpty(current); depth++)
            {
                var dotGit = Path.Combine(current, ".git");
                string? gitDir = null;
                if (Directory.Exists(dotGit))
                    gitDir = dotGit;
                else if (File.Exists(dotGit))
                {
                    var pointer = File.ReadAllText(dotGit).Trim();
                    const string prefix = "gitdir:";
                    if (pointer.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        var raw = pointer[prefix.Length..].Trim();
                        gitDir = Path.IsPathRooted(raw) ? raw : Path.GetFullPath(Path.Combine(current, raw));
                    }
                }
                if (!string.IsNullOrEmpty(gitDir))
                {
                    var headPath = Path.Combine(gitDir, "HEAD");
                    if (!File.Exists(headPath)) return null;
                    var head = File.ReadAllText(headPath).Trim();
                    const string refPrefix = "ref: refs/heads/";
                    if (head.StartsWith(refPrefix, StringComparison.Ordinal))
                        return head[refPrefix.Length..];
                    return head.Length >= 7 ? head[..7] : null;
                }
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal)) break;
                current = parent;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}
