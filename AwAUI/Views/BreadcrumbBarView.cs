using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// 1:1 AwAUI migration of Views/BreadcrumbBar.axaml + BreadcrumbBar.axaml.cs.
/// Renders clickable path segments, independent chevron sibling directory popovers,
/// overflow menu, and inline path editing with live omnibox suggestions.
/// </summary>
public sealed class BreadcrumbBarView : ReactiveViewComponent
{
    private FileListViewModel? _viewModel;
    private FileListViewModel? _trackedViewModel;
    private readonly Action<bool> _themeChanged;

    private bool _isEditing;
    private string _pathDraft = string.Empty;
    private int _selectedSuggestionIndex = -1;
    private IReadOnlyList<OmniboxSuggestion> _suggestions = [];
    private CancellationTokenSource? _suggestionCts;
    private bool _suppressNextEnter;

    private bool _isOverflowOpen;
    private int _selectedOverflowIndex = -1;
    private string? _openDropdownPath;
    private int _openDropdownSegmentIndex = -1;
    private string _dropdownFilter = string.Empty;
    private bool _dropdownLoading;
    private string? _dropdownError;
    private IReadOnlyList<BreadcrumbSegment> _dropdownDirectories = [];
    private int _selectedDropdownIndex = -1;
    private CancellationTokenSource? _directoryCts;
    private Task? _pendingDirectoryLoadTask;

    private int _hoveredSegmentIndex = -1;
    private int _hoveredChevronIndex = -1;
    private int _dropSegmentIndex = -1;
    private bool _hoveredOverflow;
    private int _hoveredDropdownIndex = -1;
    private int _hoveredSuggestionIndex = -1;
    private Action<bool>? _dragStateChangedHandler;

    private readonly Ref<Element> _barRef = new();
    private readonly Ref<Element> _segmentsHostRef = new();
    private readonly Ref<Element> _overflowBtnRef = new();
    private readonly Dictionary<int, Ref<Element>> _chevronBtnRefs = new();
    private readonly Dictionary<int, Ref<Element>> _segmentItemRefs = new();
    private readonly Dictionary<(string Label, bool IsLast, bool HasDropdown), float> _measuredSegmentWidths = new();
    private float _measuredSegmentsWidth;
    private float _measuredBarWidth;
    private float _lastViewportWidth;
    private int _lastHiddenCount;
    private float? _lastConstrainedLabelMaxWidth;
    private int _layoutMeasurePasses;
    private bool _pendingLayoutMeasure;
    private bool _pendingBarAnchorSnap;
    private global::Avalonia.Threading.DispatcherTimer? _resizeWatchTimer;
    private global::AwAUI.Rect? _barAnchorRect;
    private global::AwAUI.Rect? _overflowAnchorRect;
    private global::AwAUI.Rect? _dropdownAnchorRect;

    public FileListViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value)) return;
            _viewModel = value;
            SyncTracking();
            CloseTransientUi();
            _layoutMeasurePasses = 0;
            SafeScheduleInvalidate();
        }
    }

    public Action<string>? OnNavigate { get; set; }
    public int MaxVisibleSegments { get; set; }
    public float? AvailableWidthOverride { get; set; }
    public IReadOnlyList<BreadcrumbSegment>? SegmentsOverride { get; set; }
    public Func<string, CancellationToken, Task<IReadOnlyList<BreadcrumbSegment>>>? LoadDirectoriesOverride { get; set; }
    public bool ForceEditing { get; set; }
    public string? ForceOpenDropdownPath { get; set; }
    public int PathEditRequestSeq { get; set; }
    public Action<BreadcrumbBarView?>? OnBind { get; set; }
    public Action? OnBeforeOpenPopup { get; set; }
    public Func<global::AwAUI.Point, bool>? OnExternalTriggerClick { get; set; }

    public bool HasOpenPopup => _isEditing || _isOverflowOpen || !string.IsNullOrEmpty(_openDropdownPath);
    public bool IsEditing => _isEditing || ForceEditing;
    public bool IsOverflowOpen => _isOverflowOpen;
    public string? OpenDropdownPath => _openDropdownPath;
    public int HiddenSegmentCount => _lastHiddenCount;
    public float? LastSegmentLabelMaxWidth => _lastConstrainedLabelMaxWidth;
    public Task? PendingDirectoryLoadTask => _pendingDirectoryLoadTask;
    public Node BuildNodeForTesting() => Build();
    private bool _pendingEditFocus;
    private bool _selectAllOnNextFocus;

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other) => other is BreadcrumbBarView;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not BreadcrumbBarView next) return false;
        if (HasLiveWidthChanged())
            return false;
        return ReferenceEquals(_viewModel, next._viewModel)
            && MaxVisibleSegments == next.MaxVisibleSegments
            && Nullable.Equals(AvailableWidthOverride, next.AvailableWidthOverride)
            && ReferenceEquals(SegmentsOverride, next.SegmentsOverride)
            && ForceEditing == next.ForceEditing
            && string.Equals(ForceOpenDropdownPath, next.ForceOpenDropdownPath, StringComparison.Ordinal)
            && PathEditRequestSeq == next.PathEditRequestSeq;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not BreadcrumbBarView next) return;
        var prevSeq = PathEditRequestSeq;
        var prevForceDropdown = ForceOpenDropdownPath;

        OnNavigate = next.OnNavigate;
        MaxVisibleSegments = next.MaxVisibleSegments;
        AvailableWidthOverride = next.AvailableWidthOverride;
        SegmentsOverride = next.SegmentsOverride;
        LoadDirectoriesOverride = next.LoadDirectoriesOverride;
        ForceEditing = next.ForceEditing;
        ForceOpenDropdownPath = next.ForceOpenDropdownPath;
        PathEditRequestSeq = next.PathEditRequestSeq;
        OnBind = next.OnBind;
        OnBeforeOpenPopup = next.OnBeforeOpenPopup;
        OnExternalTriggerClick = next.OnExternalTriggerClick;

        if (!ReferenceEquals(_viewModel, next._viewModel))
        {
            _viewModel = next._viewModel;
            SyncTracking();
            CloseTransientUi();
        }

        if (!string.Equals(prevForceDropdown, ForceOpenDropdownPath, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(ForceOpenDropdownPath))
        {
            StartLoadDirectories(ForceOpenDropdownPath, 0);
        }

        if (next.PathEditRequestSeq != prevSeq && next.PathEditRequestSeq > 0 && !IsNonEditablePage(_viewModel))
        {
            FocusPathInput();
        }
        else if (IsMounted)
        {
            _layoutMeasurePasses = 0;
            SafeScheduleInvalidate();
            ScheduleLayoutMeasure();
        }
    }

    private static bool IsNonEditablePage(FileListViewModel? fl)
        => fl?.IsHomePage == true
           || fl?.IsNetworkPage == true
           || fl?.IsDiskManagementPage == true
           || fl?.IsGitWorkspacePage == true
           || fl?.IsDeliveryStaging == true;

    private void ScheduleEditInputFocus(int attempt = 0)
    {
        _pendingEditFocus = true;
        var priority = attempt == 0
            ? global::Avalonia.Threading.DispatcherPriority.Loaded
            : global::Avalonia.Threading.DispatcherPriority.Background;
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!_pendingEditFocus || !IsMounted || (!_isEditing && !ForceEditing)) return;

            global::AwAUI.UI.InputElement? inputEl = null;
            foreach (var rootEl in GetRootElements())
            {
                if (FindInputElement(rootEl) is { } found)
                {
                    inputEl = found;
                    break;
                }
            }

            if (inputEl != null)
            {
                if (!inputEl.IsFocused)
                    inputEl.Focus();
                var hasDraft = !string.IsNullOrEmpty(_pathDraft);
                if (_selectAllOnNextFocus || (hasDraft && inputEl.SelectionEnd <= inputEl.SelectionStart))
                    inputEl.SelectAll();

                var selectionReady = !hasDraft || inputEl.SelectionEnd > inputEl.SelectionStart;
                if (inputEl.IsFocused && selectionReady)
                {
                    _pendingEditFocus = false;
                    _selectAllOnNextFocus = false;
                    return;
                }
            }

            if (attempt < 5)
            {
                ScheduleEditInputFocus(attempt + 1);
            }
            else
            {
                _pendingEditFocus = false;
                _selectAllOnNextFocus = false;
            }
        }, priority);
    }

    private static global::AwAUI.UI.InputElement? FindInputElement(global::AwAUI.UI.Element el)
    {
        if (el is global::AwAUI.UI.InputElement ie) return ie;
        foreach (var child in el.Children)
        {
            if (FindInputElement(child) is { } found) return found;
        }
        return null;
    }

    public BreadcrumbBarView(FileListViewModel? viewModel = null, Action<string>? onNavigate = null)
    {
        _viewModel = viewModel;
        OnNavigate = onNavigate;
        _themeChanged = _ => ScheduleInvalidate();
    }

    protected override void OnMount()
    {
        base.OnMount();
        OnBind?.Invoke(this);
        ThemeStylesheet.Changed += _themeChanged;
        _dragStateChangedHandler = active =>
        {
            if (!active && _dropSegmentIndex >= 0)
            {
                _dropSegmentIndex = -1;
                SafeScheduleInvalidate();
            }
        };
        FileDragService.DragStateChanged += _dragStateChangedHandler;
        SyncTracking();
        if (!string.IsNullOrEmpty(ForceOpenDropdownPath) && _openDropdownPath == null)
        {
            StartLoadDirectories(ForceOpenDropdownPath, 0);
        }
        ScheduleLayoutMeasure();
        StartResizeWatcher();
    }

    protected override void OnUnmount()
    {
        StopResizeWatcher();
        OnBind?.Invoke(null);
        ThemeStylesheet.Changed -= _themeChanged;
        if (_dragStateChangedHandler != null)
        {
            FileDragService.DragStateChanged -= _dragStateChangedHandler;
            _dragStateChangedHandler = null;
        }
        CancelDirectoryLoad();
        CancelSuggestions();
        base.OnUnmount();
    }

    private void SafeInvalidate()
    {
        if (IsMounted) Invalidate();
    }

    private void SafeScheduleInvalidate()
    {
        if (IsMounted) ScheduleInvalidate();
    }

    private bool HasLiveWidthChanged()
    {
        if (AvailableWidthOverride is > 0f) return false;
        var hostRect = _segmentsHostRef.Current?.GetBoundingClientRect();
        if (hostRect is { Width: > 0f } hr && MathF.Abs(hr.Width - _measuredSegmentsWidth) >= 1f)
            return true;
        var barRect = _barRef.Current?.GetBoundingClientRect();
        if (barRect is { Width: > 0f } br && MathF.Abs(br.Width - _measuredBarWidth) >= 1f)
            return true;
        var vpW = Root?.ViewportSize.Width ?? 0f;
        if (vpW > 0f && _lastViewportWidth > 0f && MathF.Abs(vpW - _lastViewportWidth) >= 1f)
            return true;
        return false;
    }

    private void StartResizeWatcher()
    {
        if (AvailableWidthOverride is > 0f || _resizeWatchTimer != null) return;
        try
        {
            var timer = new global::Avalonia.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(180)
            };
            timer.Tick += (_, _) =>
            {
                if (!IsMounted)
                {
                    StopResizeWatcher();
                    return;
                }
                if (HasLiveWidthChanged())
                {
                    _layoutMeasurePasses = 0;
                    SyncLayoutMeasurements();
                }
            };
            _resizeWatchTimer = timer;
            timer.Start();
        }
        catch
        {
            // Headless unit test without an Avalonia dispatcher loop.
        }
    }

    private void StopResizeWatcher()
    {
        if (_resizeWatchTimer == null) return;
        try
        {
            _resizeWatchTimer.Stop();
        }
        catch
        {
        }
        _resizeWatchTimer = null;
    }

    private void ScheduleLayoutMeasure()
    {
        if (!IsMounted || AvailableWidthOverride is > 0f || _pendingLayoutMeasure) return;
        _pendingLayoutMeasure = true;
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _pendingLayoutMeasure = false;
            if (!IsMounted) return;
            SyncLayoutMeasurements();
        }, global::Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void SyncLayoutMeasurements()
    {
        if (!IsMounted || AvailableWidthOverride is > 0f) return;

        var changed = false;
        var vpW = Root?.ViewportSize.Width ?? 0f;
        if (vpW > 0f && MathF.Abs(vpW - _lastViewportWidth) >= 1f)
        {
            _lastViewportWidth = vpW;
        }

        var hostRect = _segmentsHostRef.Current?.GetBoundingClientRect();
        if (hostRect is { Width: > 0f } hr && MathF.Abs(hr.Width - _measuredSegmentsWidth) >= 1f)
        {
            _measuredSegmentsWidth = hr.Width;
            changed = true;
        }

        var barRect = _barRef.Current?.GetBoundingClientRect();
        if (barRect is { Width: > 0f } br && MathF.Abs(br.Width - _measuredBarWidth) >= 1f)
        {
            _measuredBarWidth = br.Width;
            changed = true;
        }

        var segments = GetEffectiveSegments();
        if (!_isEditing && !ForceEditing && segments.Count > 0)
        {
            for (var i = _lastHiddenCount; i < segments.Count; i++)
            {
                var isLast = i == segments.Count - 1;
                if (isLast && _lastConstrainedLabelMaxWidth.HasValue)
                    continue;
                if (!_segmentItemRefs.TryGetValue(i, out var itemRef))
                    continue;
                var rect = itemRef.Current?.GetBoundingClientRect();
                if (rect is not { Width: > 0f } r)
                    continue;

                var seg = segments[i];
                var key = (BreadcrumbOverflowLayout.ResolveSegmentLabel(seg), isLast, seg.HasDropdown);
                if (!_measuredSegmentWidths.TryGetValue(key, out var prev) || MathF.Abs(prev - r.Width) >= 1f)
                {
                    if (_measuredSegmentWidths.Count >= 256)
                        _measuredSegmentWidths.Clear();
                    _measuredSegmentWidths[key] = r.Width;
                    changed = true;
                }
            }
        }

        if (changed && _layoutMeasurePasses < 3)
        {
            _layoutMeasurePasses++;
            SafeInvalidate();
        }
    }

    private float ResolveSegmentsAvailableWidth()
    {
        if (AvailableWidthOverride is { } forced && forced > 0f)
            return forced;

        var liveHost = _segmentsHostRef.Current?.GetBoundingClientRect();
        if (liveHost is { Width: > 0f } hr)
        {
            _measuredSegmentsWidth = hr.Width;
            return hr.Width;
        }

        if (_measuredSegmentsWidth > 0f)
            return _measuredSegmentsWidth;

        var liveBar = _barRef.Current?.GetBoundingClientRect();
        if (liveBar is { Width: > 0f } br)
        {
            _measuredBarWidth = br.Width;
            return MathF.Max(48f, br.Width - BreadcrumbOverflowLayout.BarHorizontalPadding - BreadcrumbOverflowLayout.TrailingBlankWidth);
        }

        if (_measuredBarWidth > 0f)
            return MathF.Max(48f, _measuredBarWidth - BreadcrumbOverflowLayout.BarHorizontalPadding - BreadcrumbOverflowLayout.TrailingBlankWidth);

        var (vpW, _) = GetViewportSize();
        _lastViewportWidth = vpW;
        return MathF.Max(180f, vpW - 560f);
    }

    private float? TryGetMeasuredSegmentWidth(IReadOnlyList<BreadcrumbSegment> segments, int index)
    {
        if (AvailableWidthOverride is > 0f || index < 0 || index >= segments.Count)
            return null;
        var seg = segments[index];
        var key = (BreadcrumbOverflowLayout.ResolveSegmentLabel(seg), index == segments.Count - 1, seg.HasDropdown);
        return _measuredSegmentWidths.TryGetValue(key, out var width) ? width : null;
    }

    private void SyncTracking()
    {
        if (ReferenceEquals(_trackedViewModel, _viewModel)) return;
        UntrackAll();
        _trackedViewModel = _viewModel;
        if (_trackedViewModel != null)
        {
            Track(_trackedViewModel);
            TrackCollection(_trackedViewModel.Breadcrumbs);
        }
    }

    protected override void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        CloseDirectoryDropdown();
        _isOverflowOpen = false;
        _selectedOverflowIndex = -1;
        _dropSegmentIndex = -1;
        _layoutMeasurePasses = 0;
        SafeScheduleInvalidate();
        ScheduleLayoutMeasure();
    }

    protected override void OnSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FileListViewModel.CurrentPath)
            or nameof(FileListViewModel.Breadcrumbs)
            or nameof(FileListViewModel.IsHomePage)
            or nameof(FileListViewModel.IsNetworkPage)
            or nameof(FileListViewModel.IsDiskManagementPage)
            or nameof(FileListViewModel.IsGitWorkspacePage)
            or nameof(FileListViewModel.IsDeliveryStaging))
        {
            if (e.PropertyName == nameof(FileListViewModel.CurrentPath))
            {
                CloseDirectoryDropdown();
                _isOverflowOpen = false;
                _selectedOverflowIndex = -1;
                _dropSegmentIndex = -1;
                if (!_isEditing)
                {
                    _pathDraft = ResolveCurrentPath();
                }
            }
            _layoutMeasurePasses = 0;
            SafeScheduleInvalidate();
            ScheduleLayoutMeasure();
        }
    }

    private string ResolveCurrentPath()
    {
        if (!string.IsNullOrEmpty(_viewModel?.CurrentPath))
            return _viewModel.CurrentPath;
        if (SegmentsOverride is { Count: > 0 } segs)
            return segs[^1].FullPath;
        return string.Empty;
    }

    public void FocusPathInput()
    {
        if (IsNonEditablePage(_viewModel))
            return;

        CloseDirectoryDropdown();
        _isOverflowOpen = false;
        _selectedOverflowIndex = -1;
        _suppressNextEnter = false;
        _isEditing = true;
        _pathDraft = ResolveCurrentPath();
        _selectedSuggestionIndex = -1;
        _selectAllOnNextFocus = true;
        _pendingEditFocus = true;
        SafeScheduleInvalidate();
        if (IsMounted)
        {
            ScheduleEditInputFocus();
            StartRefreshSuggestions(_pathDraft);
        }
    }

    public void CloseTransientUi()
    {
        CloseDirectoryDropdown();
        _isOverflowOpen = false;
        _selectedOverflowIndex = -1;
        _overflowAnchorRect = null;
        _dropSegmentIndex = -1;
        _pendingEditFocus = false;
        _selectAllOnNextFocus = false;
        _suppressNextEnter = false;
        CancelSuggestions();
        _suggestions = [];
        _selectedSuggestionIndex = -1;
        if (_isEditing)
        {
            _isEditing = false;
            SafeScheduleInvalidate();
        }
    }

    private void CloseDirectoryDropdown()
    {
        CancelDirectoryLoad();
        _openDropdownPath = null;
        _openDropdownSegmentIndex = -1;
        _dropdownAnchorRect = null;
        _dropdownFilter = string.Empty;
        _dropdownDirectories = [];
        _dropdownError = null;
        _dropdownLoading = false;
        _hoveredDropdownIndex = -1;
        _selectedDropdownIndex = -1;
    }

    private (float Width, float Height) GetViewportSize()
    {
        var vp = Root?.ViewportSize ?? default;
        return (vp.Width > 0 ? vp.Width : 1280f, vp.Height > 0 ? vp.Height : 800f);
    }

    private static string ResolvePopupGlassStyle()
        => "position:relative;z-index:1;width:100%;border-radius:12px;background:transparent;border:none;backdrop-filter:none;box-shadow:none;box-sizing:border-box;";

    private static Div WrapPopupWithOuterShadow(Div innerPopup, string posStyle, float width, bool dark, int zIndex = 530)
        => AwBackdropGlassSurface.CreatePopupHost(
            innerPopup,
            $"{posStyle}width:{width:0.#}px;z-index:{zIndex};",
            cornerRadius: 12f,
            isDarkOverride: dark);

    private void ScheduleBarAnchorSnap()
    {
        if (_pendingBarAnchorSnap) return;
        _pendingBarAnchorSnap = true;
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _pendingBarAnchorSnap = false;
            if (IsMounted) Invalidate();
        }, global::Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void CancelDirectoryLoad()
    {
        _directoryCts?.Cancel();
        _directoryCts?.Dispose();
        _directoryCts = null;
    }

    private void CancelSuggestions()
    {
        _suggestionCts?.Cancel();
        _suggestionCts?.Dispose();
        _suggestionCts = null;
    }

    private void TriggerNavigate(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        CloseTransientUi();
        if (OnNavigate != null)
        {
            OnNavigate(path);
            return;
        }
        if (_viewModel != null)
        {
            RunAsync(_viewModel.NavigateToAsync(path));
        }
    }

    private void RunAsync(Task task)
    {
        _ = ObserveTaskAsync(task);
    }

    private static async Task ObserveTaskAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Navigation errors are surfaced by ViewModel.StatusText.
        }
    }

    private void StartLoadDirectories(string path, int segmentIndex, global::AwAUI.Rect? anchor = null)
    {
        OnBeforeOpenPopup?.Invoke();
        CancelDirectoryLoad();
        _openDropdownPath = path;
        _openDropdownSegmentIndex = segmentIndex;
        _dropdownAnchorRect = anchor is { Width: > 0, Height: > 0 } ? anchor : null;
        _isOverflowOpen = false;
        _selectedOverflowIndex = -1;
        _overflowAnchorRect = null;
        _dropdownFilter = string.Empty;
        _dropdownDirectories = [];
        _dropdownError = null;
        _dropdownLoading = true;
        _hoveredDropdownIndex = -1;
        _selectedDropdownIndex = -1;

        var cts = new CancellationTokenSource();
        _directoryCts = cts;
        SafeInvalidate();

        var loadTask = LoadDirectoriesCoreAsync(path, cts.Token);
        _pendingDirectoryLoadTask = loadTask;
        RunAsync(loadTask);
    }

    private async Task LoadDirectoriesCoreAsync(string path, CancellationToken token)
    {
        try
        {
            IReadOnlyList<BreadcrumbSegment> dirs;
            if (LoadDirectoriesOverride != null)
            {
                dirs = await LoadDirectoriesOverride(path, token);
            }
            else if (_viewModel != null)
            {
                dirs = await _viewModel.GetBreadcrumbDirectoriesAsync(path, token);
            }
            else
            {
                dirs = await Task.Run(() => EnumerateLocalDirectoriesFallback(path, token), token);
            }

            if (token.IsCancellationRequested || _openDropdownPath != path) return;
            _dropdownDirectories = dirs;
            _dropdownLoading = false;
            _dropdownError = null;
            _selectedDropdownIndex = -1;
            SafeScheduleInvalidate();
        }
        catch (OperationCanceledException)
        {
        }
        catch (UnauthorizedAccessException)
        {
            if (token.IsCancellationRequested || _openDropdownPath != path) return;
            _dropdownLoading = false;
            _dropdownError = "没有访问权限";
            SafeScheduleInvalidate();
        }
        catch
        {
            if (token.IsCancellationRequested || _openDropdownPath != path) return;
            _dropdownLoading = false;
            _dropdownError = "无法读取此目录";
            SafeScheduleInvalidate();
        }
    }

    private static IReadOnlyList<BreadcrumbSegment> EnumerateLocalDirectoriesFallback(string path, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return [];

        var list = new List<BreadcrumbSegment>();
        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
        };
        foreach (var dir in Directory.EnumerateDirectories(path, "*", opts))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(name) || name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add(new BreadcrumbSegment
            {
                Name = name,
                DisplayName = name,
                FullPath = dir,
                HasDropdown = true
            });
        }
        return list.OrderBy(d => d.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private void StartRefreshSuggestions(string? rawInput)
    {
        CancelSuggestions();
        var query = rawInput ?? string.Empty;
        var cts = new CancellationTokenSource();
        _suggestionCts = cts;
        RunAsync(RefreshSuggestionsCoreAsync(query, cts.Token));
    }

    private async Task RefreshSuggestionsCoreAsync(string query, CancellationToken token)
    {
        try
        {
            await Task.Delay(70, token);
            if (token.IsCancellationRequested || (!_isEditing && !ForceEditing)) return;

            IReadOnlyList<OmniboxSuggestion> results;
            if (_viewModel != null)
            {
                results = await OmniboxService.GetSuggestionsAsync(_viewModel, query, token);
            }
            else
            {
                results = await Task.Run(() => BuildLocalPathSuggestionsFallback(query), token);
            }

            if (token.IsCancellationRequested || (!_isEditing && !ForceEditing)) return;
            _suggestions = results.Take(10).ToArray();
            _selectedSuggestionIndex = -1;
            _hoveredSuggestionIndex = -1;
            ScheduleInvalidate();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!token.IsCancellationRequested)
            {
                _suggestions = [];
                ScheduleInvalidate();
            }
        }
    }

    private static IReadOnlyList<OmniboxSuggestion> BuildLocalPathSuggestionsFallback(string input)
    {
        var trimmed = input.Trim();
        if (string.IsNullOrEmpty(trimmed)) return [];

        if (trimmed.StartsWith("~", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            trimmed = trimmed.Length == 1 ? home : Path.Combine(home, trimmed[2..]);
        }

        var parent = Directory.Exists(trimmed)
            ? trimmed
            : Path.GetDirectoryName(trimmed) ?? "/";
        var prefix = Directory.Exists(trimmed) ? string.Empty : Path.GetFileName(trimmed);

        if (!Directory.Exists(parent)) return [];
        var list = new List<OmniboxSuggestion>();
        try
        {
            var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false };
            foreach (var dir in Directory.EnumerateDirectories(parent, "*", opts))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith(".", StringComparison.Ordinal)) continue;
                if (prefix.Length > 0 && !name.Contains(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new OmniboxSuggestion(
                    OmniboxSuggestionKind.Path,
                    name,
                    dir,
                    dir,
                    AppIcons.Folder,
                    "#0284C7"));
                if (list.Count >= 8) break;
            }
        }
        catch
        {
        }
        return list;
    }

    private void ExecuteSuggestion(OmniboxSuggestion suggestion)
    {
        CloseTransientUi();
        if (_viewModel != null)
        {
            RunAsync(OmniboxService.ExecuteAsync(_viewModel, suggestion));
            return;
        }
        if (!string.IsNullOrWhiteSpace(suggestion.Value))
        {
            TriggerNavigate(suggestion.Value);
        }
    }

    private void SubmitPathInput()
    {
        if (_selectedSuggestionIndex >= 0 && _selectedSuggestionIndex < _suggestions.Count)
        {
            ExecuteSuggestion(_suggestions[_selectedSuggestionIndex]);
            return;
        }

        var raw = _pathDraft.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            CloseTransientUi();
            return;
        }

        var normalized = OmniboxService.NormalizePath(raw);
        CloseTransientUi();

        if (_viewModel != null)
        {
            RunAsync(OmniboxService.ExecuteInputAsync(_viewModel, raw));
            return;
        }

        if (Directory.Exists(normalized))
        {
            TriggerNavigate(normalized);
        }
    }

    private static string ResolveSegmentLabel(BreadcrumbSegment seg)
        => BreadcrumbOverflowLayout.ResolveSegmentLabel(seg);

    private IReadOnlyList<BreadcrumbSegment> GetEffectiveSegments()
    {
        if (SegmentsOverride is { Count: > 0 })
            return SegmentsOverride;

        var fl = _viewModel;
        if (fl != null && fl.Breadcrumbs.Count > 0)
            return fl.Breadcrumbs;

        if (fl != null && !string.IsNullOrWhiteSpace(fl.CurrentPath) && !fl.IsHomePage)
        {
            var list = new List<BreadcrumbSegment>();
            var raw = fl.CurrentPath;
            if (ArchivePathHelper.IsArchivePath(raw))
            {
                var (archivePath, internalPath) = ArchivePathHelper.Parse(raw);
                var archiveDir = Path.GetDirectoryName(archivePath) ?? "/";
                if (archiveDir.StartsWith('/'))
                {
                    list.Add(new BreadcrumbSegment { Name = "/", DisplayName = "Macintosh HD", FullPath = "/", HasDropdown = true });
                    var dirParts = archiveDir.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    var buildDir = "";
                    foreach (var p in dirParts)
                    {
                        buildDir += "/" + p;
                        list.Add(new BreadcrumbSegment { Name = p, DisplayName = p, FullPath = buildDir, HasDropdown = true });
                    }
                }
                var archiveName = Path.GetFileName(archivePath);
                if (string.IsNullOrEmpty(archiveName)) archiveName = archivePath;
                list.Add(new BreadcrumbSegment
                {
                    Name = archiveName,
                    DisplayName = archiveName,
                    FullPath = ArchivePathHelper.Build(archivePath, ""),
                    HasDropdown = true
                });
                if (!string.IsNullOrEmpty(internalPath))
                {
                    var parts = internalPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    var buildInternal = "";
                    foreach (var p in parts)
                    {
                        buildInternal += (buildInternal.Length > 0 ? "/" : "") + p;
                        list.Add(new BreadcrumbSegment
                        {
                            Name = p,
                            DisplayName = p,
                            FullPath = ArchivePathHelper.Build(archivePath, buildInternal + "/"),
                            HasDropdown = true
                        });
                    }
                }
                return list;
            }
            if (raw.StartsWith('/'))
            {
                list.Add(new BreadcrumbSegment { Name = "/", DisplayName = "Macintosh HD", FullPath = "/", HasDropdown = true });
                var parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var build = "";
                foreach (var p in parts)
                {
                    build += "/" + p;
                    list.Add(new BreadcrumbSegment { Name = p, DisplayName = p, FullPath = build, HasDropdown = true });
                }
                return list;
            }
            return [new BreadcrumbSegment { Name = raw, DisplayName = fl.CurrentLocationTitle, FullPath = raw, HasDropdown = false }];
        }

        return [new BreadcrumbSegment { Name = "/", DisplayName = "Macintosh HD", FullPath = "/", HasDropdown = true }];
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var fl = _viewModel;
        var isHome = fl?.IsHomePage == true;
        var isNonEditable = IsNonEditablePage(fl);
        var editing = (_isEditing || ForceEditing) && !isNonEditable;

        var wrapper = new Div
        {
            Style = "flex:1;min-width:0;position:relative;display:flex;flex-direction:column;"
        };

        var barBg = isHome ? "transparent" : "var(--surface-elevated)";
        var barShadow = isHome ? "none" : "var(--shadow-control)";
        var barCursor = isNonEditable ? "default" : "text";

        var barZ = editing ? "position:relative;z-index:531;" : "";
        var barClass = isHome
            ? "breadcrumb-bar home-location"
            : (editing ? "breadcrumb-bar path-editing" : "breadcrumb-bar");
        var bar = new Div
        {
            Ref = _barRef,
            Class = barClass,
            Style = $"flex:1;width:100%;height:30px;min-height:30px;max-height:30px;display:flex;flex-direction:row;align-items:center;gap:0;padding:0 4px;border-radius:8px;border:none;background:{barBg};box-shadow:{barShadow};cursor:{barCursor};box-sizing:border-box;overflow:hidden;{barZ}",
            OnClick = e =>
            {
                if (!isNonEditable && !editing)
                {
                    var rect = _barRef.Current?.GetBoundingClientRect() ?? e?.CurrentTarget?.GetBoundingClientRect();
                    _barAnchorRect = rect is { Width: > 0, Height: > 0 } ? rect : null;
                    FocusPathInput();
                }
            },
            OnPointerEnter = _ =>
            {
                if (HasLiveWidthChanged())
                {
                    _layoutMeasurePasses = 0;
                    SyncLayoutMeasurements();
                }
            }
        };
        bar.Attributes["name"] = "BreadcrumbBar";

        if (isHome)
        {
            bar.Children.Add(new Span("工作台")
            {
                Style = "font-size:12.5px;color:var(--text-secondary);padding:0 8px;white-space:nowrap;"
            });
            wrapper.Children.Add(bar);
            return wrapper;
        }

        if (editing)
        {
            var input = new global::AwAUI.UI.Input
            {
                Key = "breadcrumb-path-input",
                Class = "breadcrumb-input omnibox-input",
                Placeholder = "输入路径或搜索位置…",
                Value = _pathDraft,
                Style = "flex:1;width:100%;height:28px;min-height:28px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:13px;padding:0 6px;caret-color:var(--input-caret);",
                OnClick = e => e?.StopPropagation(),
                OnFocus = _ =>
                {
                    if (!_selectAllOnNextFocus) return;
                    _selectAllOnNextFocus = false;
                    global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsMounted || (!_isEditing && !ForceEditing)) return;
                        foreach (var rootEl in GetRootElements())
                        {
                            if (FindInputElement(rootEl) is { } inputEl)
                            {
                                inputEl.SelectAll();
                                break;
                            }
                        }
                    });
                },
                OnInput = e =>
                {
                    _pathDraft = e?.Value ?? string.Empty;
                    _selectedSuggestionIndex = -1;
                    _hoveredSuggestionIndex = -1;
                    if (IsMounted)
                        StartRefreshSuggestions(_pathDraft);
                },
                OnSubmit = _ =>
                {
                    if (_suppressNextEnter)
                    {
                        _suppressNextEnter = false;
                        return;
                    }
                    SubmitPathInput();
                },
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Escape")
                    {
                        ke.StopPropagation();
                        CloseTransientUi();
                    }
                    else if (ke.Key == "ArrowDown")
                    {
                        ke.StopPropagation();
                        if (_suggestions.Count > 0)
                        {
                            _selectedSuggestionIndex = (_selectedSuggestionIndex + 1) % _suggestions.Count;
                            SafeScheduleInvalidate();
                        }
                    }
                    else if (ke.Key == "ArrowUp")
                    {
                        ke.StopPropagation();
                        if (_suggestions.Count > 0)
                        {
                            _selectedSuggestionIndex = _selectedSuggestionIndex <= 0
                                ? _suggestions.Count - 1
                                : _selectedSuggestionIndex - 1;
                            SafeScheduleInvalidate();
                        }
                    }
                    else if (ke.Key == "Enter")
                    {
                        ke.StopPropagation();
                        _suppressNextEnter = true;
                        SubmitPathInput();
                        if (IsMounted)
                            global::Avalonia.Threading.Dispatcher.UIThread.Post(() => _suppressNextEnter = false);
                        else
                            _suppressNextEnter = false;
                    }
                    else if (FileDragService.IsSpaceKey(ke))
                    {
                        ke.StopPropagation();
                    }
                }
            };
            input.Attributes["name"] = "PathInput";
            bar.Children.Add(input);
            wrapper.Children.Add(bar);

            // Click-outside dismiss layer for editing + suggestions
            wrapper.Children.Add(new Div
            {
                TabIndex = 0,
                Style = "position:fixed;inset:0;z-index:529;background:transparent;outline:none;",
                OnClick = e =>
                {
                    if (e != null && OnExternalTriggerClick?.Invoke(e.Position) == true)
                        return;
                    CloseTransientUi();
                },
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Escape")
                    {
                        ke.StopPropagation();
                        CloseTransientUi();
                    }
                }
            });

            if (_suggestions.Count > 0)
            {
                wrapper.Children.Add(BuildSuggestionsPopup(dark));
            }
            return wrapper;
        }

        // Browse mode: width-driven left overflow matching Views/BreadcrumbOverflowPanel.cs
        var segments = GetEffectiveSegments();
        var availableSegmentsWidth = ResolveSegmentsAvailableWidth();
        var overflowLayout = BreadcrumbOverflowLayout.Compute(
            segments,
            availableSegmentsWidth,
            idx => TryGetMeasuredSegmentWidth(segments, idx));

        var hiddenCount = overflowLayout.HiddenCount;
        var lastLabelMaxWidth = overflowLayout.LastSegmentLabelMaxWidth;
        _lastHiddenCount = hiddenCount;
        _lastConstrainedLabelMaxWidth = lastLabelMaxWidth;

        if (hiddenCount == 0 && _isOverflowOpen)
        {
            _isOverflowOpen = false;
            _selectedOverflowIndex = -1;
            _overflowAnchorRect = null;
        }
        if (_openDropdownSegmentIndex >= 0 && (_openDropdownSegmentIndex < hiddenCount || _openDropdownSegmentIndex >= segments.Count - 1))
        {
            CloseDirectoryDropdown();
        }

        // Prune stale refs for hidden or removed segment indices.
        if (_chevronBtnRefs.Count > 0)
        {
            foreach (var staleKey in _chevronBtnRefs.Keys.Where(k => k < hiddenCount || k >= segments.Count - 1).ToArray())
                _chevronBtnRefs.Remove(staleKey);
        }
        if (_segmentItemRefs.Count > 0)
        {
            foreach (var staleKey in _segmentItemRefs.Keys.Where(k => k < hiddenCount || k >= segments.Count).ToArray())
                _segmentItemRefs.Remove(staleKey);
        }

        var segmentsHost = new Div
        {
            Ref = _segmentsHostRef,
            Class = "breadcrumb-segments",
            Style = "flex:1;min-width:0;height:100%;display:flex;flex-direction:row;align-items:center;gap:0;overflow:hidden;"
        };
        segmentsHost.Attributes["name"] = "BrowseModePanel";

        if (overflowLayout.ShowOverflowButton && hiddenCount > 0)
        {
            var overflowBg = (_isOverflowOpen || _hoveredOverflow) ? "var(--interaction-hover)" : "transparent";
            var overflowBtn = new Div
            {
                Ref = _overflowBtnRef,
                Class = _isOverflowOpen
                    ? "breadcrumb-button breadcrumb-dropdown overflow open"
                    : "breadcrumb-button breadcrumb-dropdown overflow",
                Style = $"height:24px;width:{BreadcrumbOverflowLayout.OverflowButtonWidth:0.#}px;min-width:{BreadcrumbOverflowLayout.OverflowButtonWidth:0.#}px;border-radius:4px;display:inline-flex;align-items:center;justify-content:center;background:{overflowBg};cursor:pointer;flex-shrink:0;margin-right:{BreadcrumbOverflowLayout.OverflowButtonMarginRight:0.#}px;transition:background-color 110ms ease;",
                OnClick = e =>
                {
                    e?.StopPropagation();
                    CloseDirectoryDropdown();
                    if (_isOverflowOpen)
                    {
                        _isOverflowOpen = false;
                        _selectedOverflowIndex = -1;
                        _overflowAnchorRect = null;
                    }
                    else
                    {
                        OnBeforeOpenPopup?.Invoke();
                        var rect = e?.CurrentTarget?.GetBoundingClientRect();
                        _overflowAnchorRect = rect is { Width: > 0, Height: > 0 } ? rect : null;
                        _isOverflowOpen = true;
                        _selectedOverflowIndex = -1;
                    }
                    SafeInvalidate();
                },
                OnPointerEnter = _ => { _hoveredOverflow = true; SafeInvalidate(); },
                OnPointerLeave = _ => { _hoveredOverflow = false; SafeInvalidate(); }
            };
            overflowBtn.Attributes["name"] = "OverflowButton";
            overflowBtn.Attributes["title"] = "显示隐藏的上级目录";
            overflowBtn.Children.Add(FluentIcon.CreatePathIcon(AppIcons.MoreHorizontal, 14, dark ? "#B8BEC8" : "#4A505A"));
            segmentsHost.Children.Add(overflowBtn);
        }

        for (var i = hiddenCount; i < segments.Count; i++)
        {
            var idx = i;
            var seg = segments[i];
            var isLast = i == segments.Count - 1;
            var labelText = ResolveSegmentLabel(seg);

            var labelHovered = _hoveredSegmentIndex == idx;
            var isDropTarget = _dropSegmentIndex == idx;
            var labelBg = isDropTarget
                ? "var(--interaction-selected)"
                : (labelHovered && !isLast ? "var(--interaction-hover)" : "transparent");
            var labelShadow = isDropTarget ? "box-shadow:inset 0 0 0 1.5px var(--accent);" : "";
            var labelColor = isDropTarget || isLast
                ? "var(--text-primary)"
                : (labelHovered ? "var(--text-primary)" : "var(--text-secondary)");
            var labelWeight = isLast ? "500" : "400";
            var segPath = seg.FullPath;

            void HandleSegmentDragOver(global::AwAUI.UI.DragEvent e)
            {
                var paths = FileDragService.ExtractPaths(e.Data);
                var crossVolume = paths.Any(p => !FileDropPolicy.AreSameVolume(p, segPath));
                var effect = FileDropPolicy.GetEffect(paths, segPath, e.AllowedEffects, e.Modifiers, forceCopyCrossVolume: crossVolume);
                e.Effect = effect;
                if (effect != DragDropEffects.None)
                {
                    e.StopPropagation();
                    e.PreventDefault();
                    if (_dropSegmentIndex != idx)
                    {
                        _dropSegmentIndex = idx;
                        SafeInvalidate();
                    }
                }
                else if (_dropSegmentIndex == idx)
                {
                    _dropSegmentIndex = -1;
                    SafeInvalidate();
                }
            }

            if (!_segmentItemRefs.TryGetValue(idx, out var itemRef))
            {
                itemRef = new Ref<Element>();
                _segmentItemRefs[idx] = itemRef;
            }

            var isConstrainedLast = isLast && lastLabelMaxWidth is > 0f;
            var itemStyle = isConstrainedLast
                ? "display:inline-flex;flex-direction:row;align-items:center;min-width:0;flex-shrink:1;"
                : "display:inline-flex;flex-direction:row;align-items:center;flex-shrink:0;";
            var itemContainer = new Div
            {
                Ref = itemRef,
                Class = "breadcrumb-item",
                Style = itemStyle
            };
            itemContainer.Attributes["name"] = $"BreadcrumbItem_{idx}";

            var segMaxWidthCss = isConstrainedLast
                ? $"max-width:{(lastLabelMaxWidth!.Value + BreadcrumbOverflowLayout.LabelHorizontalPadding):0.#}px;min-width:{(BreadcrumbOverflowLayout.MinLastLabelWidth + BreadcrumbOverflowLayout.LabelHorizontalPadding):0.#}px;overflow:hidden;text-overflow:ellipsis;flex-shrink:1;"
                : "flex-shrink:0;";

            var segBtn = new Div
            {
                Class = isLast
                    ? "breadcrumb-button breadcrumb-label breadcrumb-segment current"
                    : "breadcrumb-button breadcrumb-label breadcrumb-segment",
                Style = $"height:24px;display:inline-flex;align-items:center;padding:0 6px;border-radius:4px;background:{labelBg};{labelShadow}color:{labelColor};font-size:12px;font-weight:{labelWeight};white-space:nowrap;cursor:pointer;box-sizing:border-box;{segMaxWidthCss}transition:background-color 110ms ease,color 110ms ease;",
                OnClick = e =>
                {
                    e?.StopPropagation();
                    TriggerNavigate(segPath);
                },
                OnPointerEnter = _ => { _hoveredSegmentIndex = idx; SafeInvalidate(); },
                OnPointerLeave = _ => { if (_hoveredSegmentIndex == idx) { _hoveredSegmentIndex = -1; SafeInvalidate(); } },
                OnDragEnter = HandleSegmentDragOver,
                OnDragOver = HandleSegmentDragOver,
                OnDragLeave = _ =>
                {
                    if (_dropSegmentIndex == idx)
                    {
                        _dropSegmentIndex = -1;
                        SafeInvalidate();
                    }
                },
                OnDrop = e =>
                {
                    var paths = FileDragService.ExtractPaths(e.Data);
                    var crossVolume = paths.Any(p => !FileDropPolicy.AreSameVolume(p, segPath));
                    var effect = FileDropPolicy.GetEffect(paths, segPath, e.AllowedEffects, e.Modifiers, forceCopyCrossVolume: crossVolume);
                    if (_dropSegmentIndex == idx)
                    {
                        _dropSegmentIndex = -1;
                        SafeInvalidate();
                    }
                    if (effect != DragDropEffects.None)
                    {
                        e.StopPropagation();
                        e.PreventDefault();
                        FileDragService.DispatchFileDrop(paths, segPath, forceCopy: effect == DragDropEffects.Copy);
                    }
                }
            };
            segBtn.Attributes["name"] = $"BreadcrumbSegment_{idx}";
            segBtn.Attributes["title"] = seg.ToolTip;
            segBtn.Attributes["data-label"] = labelText;
            segBtn.Attributes["data-path"] = segPath;

            var spanStyle = isConstrainedLast
                ? $"overflow:hidden;text-overflow:ellipsis;white-space:nowrap;max-width:{lastLabelMaxWidth!.Value:0.#}px;"
                : "white-space:nowrap;";
            segBtn.Children.Add(new Span(labelText) { Style = spanStyle });
            itemContainer.Children.Add(segBtn);

            if (!isLast)
            {
                if (seg.HasDropdown)
                {
                    var isOpen = _openDropdownSegmentIndex == idx && _openDropdownPath == seg.FullPath;
                    var chevHovered = _hoveredChevronIndex == idx;
                    var chevBg = (isOpen || chevHovered) ? "var(--interaction-hover)" : "transparent";
                    var chevColor = isOpen
                        ? (dark ? "#ECEEF2" : "#1D1D1F")
                        : chevHovered
                            ? (dark ? "#B8BEC8" : "#4A505A")
                            : (dark ? "#8E98A8" : "#737A86");
                    var transform = isOpen ? "rotate(90deg)" : "rotate(0deg)";

                    if (!_chevronBtnRefs.TryGetValue(idx, out var chevRef))
                    {
                        chevRef = new Ref<Element>();
                        _chevronBtnRefs[idx] = chevRef;
                    }
                    var chevBtn = new Div
                    {
                        Ref = chevRef,
                        Class = isOpen
                            ? "breadcrumb-button breadcrumb-dropdown open"
                            : "breadcrumb-button breadcrumb-dropdown",
                        Style = $"width:{BreadcrumbOverflowLayout.DropdownWidth:0.#}px;min-width:{BreadcrumbOverflowLayout.DropdownWidth:0.#}px;height:24px;border-radius:4px;display:inline-flex;align-items:center;justify-content:center;background:{chevBg};cursor:pointer;flex-shrink:0;transition:background-color 110ms ease;",
                        OnClick = e =>
                        {
                            e?.StopPropagation();
                            if (isOpen)
                            {
                                CloseDirectoryDropdown();
                                SafeInvalidate();
                            }
                            else
                            {
                                StartLoadDirectories(seg.FullPath, idx, e?.CurrentTarget?.GetBoundingClientRect());
                            }
                        },
                        OnPointerEnter = _ => { _hoveredChevronIndex = idx; SafeInvalidate(); },
                        OnPointerLeave = _ => { if (_hoveredChevronIndex == idx) { _hoveredChevronIndex = -1; SafeInvalidate(); } }
                    };
                    chevBtn.Attributes["name"] = $"BreadcrumbDropdown_{idx}";
                    chevBtn.Attributes["title"] = $"显示 {labelText} 的子目录";
                    chevBtn.Attributes["data-path"] = seg.FullPath;
                    var chevIcon = FluentIcon.CreatePathIcon(AppIcons.ChevronRight, 10, chevColor);
                    chevIcon.Style = $"width:10px;height:10px;flex-shrink:0;transform:{transform};transition:transform 140ms ease;";
                    chevBtn.Children.Add(chevIcon);
                    itemContainer.Children.Add(chevBtn);
                }
                else
                {
                    itemContainer.Children.Add(BuildStaticChevron(dark, idx));
                }
            }

            segmentsHost.Children.Add(itemContainer);
        }

        bar.Children.Add(segmentsHost);

        // Right-edge 24px trailing blank click target matching BrowseModePanel ColumnDefinitions="*,24"
        var trailingBlank = new Div
        {
            Class = "breadcrumb-trailing-blank",
            Style = $"width:{BreadcrumbOverflowLayout.TrailingBlankWidth:0.#}px;min-width:{BreadcrumbOverflowLayout.TrailingBlankWidth:0.#}px;flex-shrink:0;height:100%;cursor:{barCursor};"
        };
        trailingBlank.Attributes["name"] = "BreadcrumbTrailingBlank";
        trailingBlank.Attributes["title"] = "点击编辑路径";
        bar.Children.Add(trailingBlank);

        wrapper.Children.Add(bar);

        // Overflow popover
        if (_isOverflowOpen && hiddenCount > 0)
        {
            wrapper.Children.Add(BuildDismissBackdrop());
            wrapper.Children.Add(BuildOverflowPopup(segments.Take(hiddenCount).ToArray(), dark));
        }

        // Directory dropdown popover
        if (!string.IsNullOrEmpty(_openDropdownPath))
        {
            wrapper.Children.Add(BuildDismissBackdrop());
            wrapper.Children.Add(BuildDirectoryDropdownPopup(hiddenCount, dark));
        }

        if (IsMounted && AvailableWidthOverride is null && _measuredSegmentsWidth <= 0f)
            ScheduleLayoutMeasure();

        return wrapper;
    }

    private static Node BuildStaticChevron(bool dark, int idx)
    {
        var holder = new Div
        {
            Class = "breadcrumb-separator",
            Style = $"width:{BreadcrumbOverflowLayout.SeparatorWidth:0.#}px;min-width:{BreadcrumbOverflowLayout.SeparatorWidth:0.#}px;height:24px;display:inline-flex;align-items:center;justify-content:center;flex-shrink:0;"
        };
        holder.Attributes["name"] = $"BreadcrumbSeparator_{idx}";
        holder.Children.Add(FluentIcon.CreatePathIcon(AppIcons.ChevronRight, 10, dark ? "#8E98A8" : "#737A86"));
        return holder;
    }

    public bool TryHandleTriggerClick(global::AwAUI.Point windowPos)
    {
        if (_lastHiddenCount > 0 && GlobalControls.IsPointInElement(_overflowBtnRef.Current, windowPos))
        {
            CloseDirectoryDropdown();
            if (_isOverflowOpen)
            {
                _isOverflowOpen = false;
                _selectedOverflowIndex = -1;
                _overflowAnchorRect = null;
            }
            else
            {
                OnBeforeOpenPopup?.Invoke();
                var rect = _overflowBtnRef.Current?.GetBoundingClientRect();
                _overflowAnchorRect = rect is { Width: > 0, Height: > 0 } ? rect : null;
                _isOverflowOpen = true;
                _selectedOverflowIndex = -1;
            }
            SafeInvalidate();
            return true;
        }
        var segments = GetEffectiveSegments();
        foreach (var kv in _chevronBtnRefs)
        {
            if (kv.Key < _lastHiddenCount || kv.Key >= segments.Count - 1)
                continue;
            if (GlobalControls.IsPointInElement(kv.Value.Current, windowPos))
            {
                var seg = segments[kv.Key];
                if (_openDropdownSegmentIndex == kv.Key && _openDropdownPath == seg.FullPath)
                {
                    CloseDirectoryDropdown();
                    SafeInvalidate();
                }
                else
                {
                    StartLoadDirectories(seg.FullPath, kv.Key, kv.Value.Current?.GetBoundingClientRect());
                }
                return true;
            }
        }
        return false;
    }

    private Div BuildDismissBackdrop() => new()
    {
        TabIndex = 0,
        Style = "position:fixed;inset:0;z-index:529;background:transparent;outline:none;",
        OnClick = e =>
        {
            e?.StopPropagation();
            if (e != null && TryHandleTriggerClick(e.Position))
                return;
            if (e != null && OnExternalTriggerClick?.Invoke(e.Position) == true)
                return;
            CloseDirectoryDropdown();
            _isOverflowOpen = false;
            _selectedOverflowIndex = -1;
            _overflowAnchorRect = null;
            SafeInvalidate();
        },
        OnKeyDown = ke =>
        {
            if (ke.Key == "Escape")
            {
                ke.StopPropagation();
                CloseDirectoryDropdown();
                _isOverflowOpen = false;
                _selectedOverflowIndex = -1;
                _overflowAnchorRect = null;
                SafeInvalidate();
            }
        }
    };

    private Div BuildOverflowPopup(IReadOnlyList<BreadcrumbSegment> hiddenSegments, bool dark)
    {
        var (vpW, _) = GetViewportSize();
        string posStyle;
        if (_overflowAnchorRect is { Width: > 0, Height: > 0 } anchor)
        {
            var left = Math.Clamp(anchor.Left, 12f, Math.Max(12f, vpW - 232f));
            var top = anchor.Bottom + 4f;
            posStyle = $"position:fixed;top:{top:0.#}px;left:{left:0.#}px;";
        }
        else
        {
            posStyle = "position:fixed;top:82px;left:240px;";
        }

        var popup = new Div
        {
            TabIndex = 0,
            Class = "toolbar-popup breadcrumb-overflow-popup",
            Style = $"max-height:328px;padding:6px;{ResolvePopupGlassStyle()}display:flex;flex-direction:column;gap:2px;overflow-x:hidden;overflow-y:auto;outline:none;",
            OnClick = e => e?.StopPropagation(),
            OnKeyDown = ke =>
            {
                if (ke.Key == "Escape")
                {
                    ke.StopPropagation();
                    _isOverflowOpen = false;
                    _selectedOverflowIndex = -1;
                    _overflowAnchorRect = null;
                    SafeInvalidate();
                }
                else if (ke.Key == "ArrowDown" && hiddenSegments.Count > 0)
                {
                    ke.StopPropagation();
                    _selectedOverflowIndex = (_selectedOverflowIndex + 1) % hiddenSegments.Count;
                    SafeInvalidate();
                }
                else if (ke.Key == "ArrowUp" && hiddenSegments.Count > 0)
                {
                    ke.StopPropagation();
                    _selectedOverflowIndex = _selectedOverflowIndex <= 0
                        ? hiddenSegments.Count - 1
                        : _selectedOverflowIndex - 1;
                    SafeInvalidate();
                }
                else if (ke.Key == "Enter" && _selectedOverflowIndex >= 0 && _selectedOverflowIndex < hiddenSegments.Count)
                {
                    ke.StopPropagation();
                    TriggerNavigate(hiddenSegments[_selectedOverflowIndex].FullPath);
                }
            }
        };
        popup.Attributes["name"] = "HiddenBreadcrumbPopup";

        for (var i = 0; i < hiddenSegments.Count; i++)
        {
            var seg = hiddenSegments[i];
            var idx = i;
            var label = ResolveSegmentLabel(seg);
            var bg = _selectedOverflowIndex == idx
                ? "var(--interaction-selected)"
                : (_hoveredDropdownIndex == idx ? "var(--interaction-hover)" : "transparent");
            var item = new Div
            {
                Class = "breadcrumb-overflow-item",
                Style = $"min-height:30px;padding:0 10px;border-radius:8px;display:flex;flex-direction:row;align-items:center;gap:8px;background:{bg};color:var(--text-primary);font-size:12.5px;cursor:pointer;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;flex-shrink:0;",
                OnClick = e =>
                {
                    e?.StopPropagation();
                    TriggerNavigate(seg.FullPath);
                },
                OnPointerEnter = _ => { _hoveredDropdownIndex = idx; SafeInvalidate(); },
                OnPointerLeave = _ => { if (_hoveredDropdownIndex == idx) { _hoveredDropdownIndex = -1; SafeInvalidate(); } }
            };
            item.Attributes["name"] = $"HiddenBreadcrumbItem_{i}";
            item.Attributes["title"] = seg.ToolTip;
            item.Attributes["data-label"] = label;
            item.Attributes["data-path"] = seg.FullPath;
            item.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Folder, 14, dark ? "#B8BEC8" : "#4A505A"));
            item.Children.Add(new Span(label) { Style = "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
            popup.Children.Add(item);
        }

        return WrapPopupWithOuterShadow(popup, posStyle, 220f, dark);
    }

    private Div BuildDirectoryDropdownPopup(int hiddenCount, bool dark)
    {
        var (vpW, _) = GetViewportSize();
        string posStyle;
        if (_dropdownAnchorRect is { Width: > 0, Height: > 0 } anchor)
        {
            var left = Math.Clamp(anchor.Left, 12f, Math.Max(12f, vpW - 232f));
            var top = anchor.Bottom + 4f;
            posStyle = $"position:fixed;top:{top:0.#}px;left:{left:0.#}px;";
        }
        else
        {
            var visibleIndex = Math.Max(0, _openDropdownSegmentIndex - hiddenCount);
            var fallbackLeft = Math.Clamp(260f + visibleIndex * 82f + (hiddenCount > 0 ? 36f : 0f), 12f, Math.Max(12f, vpW - 232f));
            posStyle = $"position:fixed;top:82px;left:{fallbackLeft:0.#}px;";
        }

        var filter = _dropdownFilter.Trim();
        var filtered = filter.Length == 0
            ? _dropdownDirectories
            : _dropdownDirectories.Where(d =>
                d.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || d.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();

        var popup = new Div
        {
            Class = "toolbar-popup breadcrumb-directory-popup",
            Style = $"max-height:328px;padding:6px;{ResolvePopupGlassStyle()}display:flex;flex-direction:column;gap:4px;overflow:hidden;",
            OnClick = e => e?.StopPropagation()
        };
        popup.Attributes["name"] = "DirectoryDropdownPopup";

        // Search box inside dropdown
        var searchWrap = new Div
        {
            Style = "height:28px;min-height:28px;padding:0 8px;border-radius:6px;background:var(--more-tile-bg);display:flex;flex-direction:row;align-items:center;gap:6px;margin:2px 2px 4px 2px;flex-shrink:0;"
        };
        searchWrap.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Search, 12, dark ? "#A4AAB5" : "#59606B"));
        var searchInput = new global::AwAUI.UI.Input
        {
            Class = "search-input omnibox-input",
            Placeholder = "筛选目录…",
            Value = _dropdownFilter,
            Style = "flex:1;min-width:0;height:26px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12px;caret-color:var(--input-caret);",
            OnClick = e => e?.StopPropagation(),
            OnInput = e =>
            {
                _dropdownFilter = e?.Value ?? string.Empty;
                _hoveredDropdownIndex = -1;
                _selectedDropdownIndex = -1;
                SafeInvalidate();
            },
            OnKeyDown = ke =>
            {
                if (ke.Key == "Escape")
                {
                    ke.StopPropagation();
                    CloseDirectoryDropdown();
                    SafeInvalidate();
                }
                else if (ke.Key == "ArrowDown")
                {
                    ke.StopPropagation();
                    if (filtered.Count > 0)
                    {
                        _selectedDropdownIndex = (_selectedDropdownIndex + 1) % filtered.Count;
                        SafeInvalidate();
                    }
                }
                else if (ke.Key == "ArrowUp")
                {
                    ke.StopPropagation();
                    if (filtered.Count > 0)
                    {
                        _selectedDropdownIndex = _selectedDropdownIndex <= 0
                            ? filtered.Count - 1
                            : _selectedDropdownIndex - 1;
                        SafeInvalidate();
                    }
                }
                else if (ke.Key == "Enter")
                {
                    ke.StopPropagation();
                    if (_selectedDropdownIndex >= 0 && _selectedDropdownIndex < filtered.Count)
                        TriggerNavigate(filtered[_selectedDropdownIndex].FullPath);
                }
                else if (FileDragService.IsSpaceKey(ke))
                {
                    ke.StopPropagation();
                }
            }
        };
        searchInput.Attributes["name"] = "DirectoryDropdownSearch";
        searchWrap.Children.Add(searchInput);
        popup.Children.Add(searchWrap);

        if (_dropdownLoading)
        {
            var loadingEl = new Span("正在加载…")
            {
                Style = "padding:8px 10px;font-size:12px;color:var(--text-secondary);"
            };
            loadingEl.Attributes["name"] = "DirectoryDropdownStatus";
            popup.Children.Add(loadingEl);
            return WrapPopupWithOuterShadow(popup, posStyle, 220f, dark);
        }

        if (!string.IsNullOrEmpty(_dropdownError))
        {
            var errEl = new Span(_dropdownError)
            {
                Style = "padding:8px 10px;font-size:12px;color:var(--text-secondary);"
            };
            errEl.Attributes["name"] = "DirectoryDropdownStatus";
            popup.Children.Add(errEl);
            return WrapPopupWithOuterShadow(popup, posStyle, 220f, dark);
        }

        if (filtered.Count == 0)
        {
            var emptyEl = new Span(_dropdownDirectories.Count == 0 ? "没有子目录" : "没有匹配的目录")
            {
                Style = "padding:8px 10px;font-size:12px;color:var(--text-secondary);"
            };
            emptyEl.Attributes["name"] = "DirectoryDropdownStatus";
            popup.Children.Add(emptyEl);
            return WrapPopupWithOuterShadow(popup, posStyle, 220f, dark);
        }

        var scroll = new Div
        {
            Class = "breadcrumb-directory-list",
            Style = "display:flex;flex-direction:column;gap:1px;overflow-x:hidden;overflow-y:auto;max-height:268px;"
        };
        scroll.Attributes["name"] = "DirectoryDropdownList";
        for (var i = 0; i < filtered.Count; i++)
        {
            var dir = filtered[i];
            var idx = i;
            var bg = _selectedDropdownIndex == idx
                ? "var(--interaction-selected)"
                : (_hoveredDropdownIndex == idx ? "var(--interaction-hover)" : "transparent");
            var item = new Div
            {
                Class = "breadcrumb-directory-item",
                Style = $"min-height:29px;padding:0 10px;border-radius:7px;display:flex;flex-direction:row;align-items:center;gap:7px;background:{bg};color:var(--text-primary);font-size:12.5px;cursor:pointer;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;flex-shrink:0;",
                OnClick = e =>
                {
                    e?.StopPropagation();
                    TriggerNavigate(dir.FullPath);
                },
                OnPointerEnter = _ => { _hoveredDropdownIndex = idx; SafeInvalidate(); },
                OnPointerLeave = _ => { if (_hoveredDropdownIndex == idx) { _hoveredDropdownIndex = -1; SafeInvalidate(); } }
            };
            item.Attributes["name"] = $"DirectoryDropdownItem_{i}";
            item.Attributes["title"] = dir.DisplayName;
            item.Attributes["data-label"] = dir.DisplayName;
            item.Attributes["data-path"] = dir.FullPath;
            item.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Folder, 13, dark ? "#A4AAB5" : "#59606B"));
            item.Children.Add(new Span(dir.DisplayName) { Style = "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
            scroll.Children.Add(item);
        }
        popup.Children.Add(scroll);
        return WrapPopupWithOuterShadow(popup, posStyle, 220f, dark);
    }

    private Div BuildSuggestionsPopup(bool dark)
    {
        var (vpW, _) = GetViewportSize();
        var liveBar = _barRef.Current?.GetBoundingClientRect();
        global::AwAUI.Rect? barRect = liveBar is { Width: > 0, Height: > 0 }
            ? liveBar
            : (_barAnchorRect is { Width: > 0, Height: > 0 } cached ? cached : null);

        float popupWidth;
        string posStyle;
        if (barRect is { } anchor)
        {
            popupWidth = Math.Clamp(anchor.Width, 240f, Math.Max(240f, vpW - 24f));
            var left = Math.Clamp(anchor.Left, 12f, Math.Max(12f, vpW - popupWidth - 12f));
            var top = anchor.Bottom + 4f;
            posStyle = $"position:fixed;top:{top:0.#}px;left:{left:0.#}px;";
        }
        else
        {
            ScheduleBarAnchorSnap();
            popupWidth = Math.Clamp(420f, 240f, Math.Max(240f, vpW - 24f));
            posStyle = "position:fixed;top:82px;left:240px;";
        }

        var popup = new Div
        {
            Class = "omnibox-popup",
            Style = $"max-height:340px;padding:6px;{ResolvePopupGlassStyle()}display:flex;flex-direction:column;gap:0px;overflow-x:hidden;overflow-y:auto;",
            OnClick = e => e?.StopPropagation()
        };
        popup.Attributes["name"] = "PathSuggestionsPopup";

        for (var i = 0; i < _suggestions.Count; i++)
        {
            var s = _suggestions[i];
            var idx = i;
            var isSelected = idx == _selectedSuggestionIndex;
            var isHovered = idx == _hoveredSuggestionIndex;
            var bg = isSelected
                ? "var(--interaction-selected)"
                : (isHovered ? "var(--interaction-hover)" : "transparent");

            var row = new Div
            {
                Style = $"min-height:44px;padding:6px 10px;margin:0;border-radius:8px;display:flex;flex-direction:row;align-items:center;background:{bg};cursor:pointer;box-sizing:border-box;",
                OnClick = e =>
                {
                    e?.StopPropagation();
                    ExecuteSuggestion(s);
                },
                OnPointerEnter = _ => { _hoveredSuggestionIndex = idx; SafeInvalidate(); },
                OnPointerLeave = _ => { if (_hoveredSuggestionIndex == idx) { _hoveredSuggestionIndex = -1; SafeInvalidate(); } }
            };

            var iconSlot = new Div
            {
                Style = "width:32px;height:28px;display:flex;align-items:center;justify-content:center;flex-shrink:0;"
            };
            if (s.IconImage is Avalonia.Media.Imaging.Bitmap bmp && bmp.NativeBitmap != null)
            {
                iconSlot.Children.Add(new Image
                {
                    Source = ImageSource.FromBitmap(bmp.NativeBitmap),
                    Width = 28,
                    Height = 28,
                    Style = "width:28px;height:28px;flex-shrink:0;"
                });
            }
            else
            {
                var iconBox = new Div
                {
                    Style = "width:28px;height:28px;border-radius:6px;background:var(--interaction-hover);display:flex;align-items:center;justify-content:center;"
                };
                var pathData = string.IsNullOrEmpty(s.IconData) ? AppIcons.Folder : s.IconData;
                var iconColor = string.IsNullOrEmpty(s.IconColor) ? (dark ? "#B8BEC8" : "#4A505A") : s.IconColor;
                iconBox.Children.Add(FluentIcon.CreatePathIcon(pathData, 16, iconColor));
                iconSlot.Children.Add(iconBox);
            }
            row.Children.Add(iconSlot);

            var textCol = new Div { Style = "flex:1;min-width:0;margin:0 4px 0 8px;display:flex;flex-direction:column;justify-content:center;gap:1px;" };
            textCol.Children.Add(new Span(s.Title)
            {
                Style = "font-size:13px;font-weight:400;line-height:1.3;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            });
            if (!string.IsNullOrWhiteSpace(s.Subtitle))
            {
                textCol.Children.Add(new Span(s.Subtitle)
                {
                    Style = "font-size:11px;font-weight:400;line-height:1.3;color:var(--text-secondary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                });
            }
            row.Children.Add(textCol);

            popup.Children.Add(row);
        }

        return WrapPopupWithOuterShadow(popup, posStyle, popupWidth, dark);
    }
}
