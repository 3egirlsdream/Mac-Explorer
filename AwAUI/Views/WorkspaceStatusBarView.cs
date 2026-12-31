using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia.Threading;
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
/// 28px bottom workspace status bar matching ExplorerWorkspaceView.axaml lines 290-460
/// and light-files.png 1:1. ZERO top border, NO engine watermark.
/// Includes live summary, optional location status with remote connectivity dot,
/// Grid Display Options 272px popup (layout, density, 32..280px zoom slider),
/// and animated TaskButton opening <see cref="TaskOverlayPanelView"/>.
/// </summary>
public sealed class WorkspaceStatusBarView : global::AwAUI.UI.Component
{
    public const int MinZoomSize = 32;
    public const int MaxZoomSize = 280;
    public const int DefaultZoomSize = 56;

    private const string StyleSheetName = "macexplorer.workspace-status-bar";
    private static bool _stylesRegistered;

    public FileListViewModel? FileList { get; set; }
    public IBackgroundTaskManager? TaskManager { get; set; }
    public IReadOnlyList<BackgroundTaskInfo>? ScopedPanelTasks { get; set; }
    public bool IsTaskHost { get; set; } = true;
    public bool IsTaskPanelOpen { get; set; }
    public string? SummaryOverride { get; set; }

    public GridLayoutStyle GridLayoutStyle { get; set; } = GridLayoutStyle.Standard;
    public MacExplorer.Models.GridDensity GridDensity { get; set; } = MacExplorer.Models.GridDensity.Comfortable;
    public int ThumbnailZoomSize { get; set; } = DefaultZoomSize;

    public Action<GridLayoutStyle>? OnGridLayoutChanged { get; set; }
    public Action<MacExplorer.Models.GridDensity>? OnGridDensityChanged { get; set; }
    public Action<int>? OnThumbnailZoomPreview { get; set; }
    public Action<int>? OnThumbnailZoomChanged { get; set; }
    public Action? OnTaskButtonClick { get; set; }
    public Action<WorkspaceStatusBarView?>? OnBind { get; set; }
    public Action? OnBeforeOpenPopup { get; set; }
    public Func<global::AwAUI.Point, bool>? OnExternalTriggerClick { get; set; }

    private bool SupportsDisplayOptions => FileList?.ViewMode == ViewMode.Grid;

    public bool HasOpenPopup => _showDisplayPopup && SupportsDisplayOptions;

    private bool _showDisplayPopup;
    private ViewMode? _renderedViewMode;
    private bool _hasRenderedViewMode;
    private readonly Ref<Element> _optsBtnRef = new();
    private readonly Ref<Element> _taskBtnRef = new();
    private readonly Ref<Element> _sliderTrackRef = new();
    private bool _draggingSlider;
    private long? _sliderPointerId;
    private const float SliderThumbSize = 28f;
    private float _sliderTrackWidth = 212f;
    private Action? _tasksChangedHandler;
    private IBackgroundTaskManager? _subscribedTaskManager;
    private FileListViewModel? _subscribedFileList;
    private PropertyChangedEventHandler? _fileListPropertyChanged;

    static WorkspaceStatusBarView()
    {
        EnsureStyles();
    }

    public WorkspaceStatusBarView()
    {
    }

    public WorkspaceStatusBarView(
        FileListViewModel fileList,
        IBackgroundTaskManager? taskManager = null,
        Action? onTaskButtonClick = null)
    {
        FileList = fileList;
        TaskManager = taskManager;
        OnTaskButtonClick = onTaskButtonClick;
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other) => other is WorkspaceStatusBarView;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not WorkspaceStatusBarView next) return false;
        if (_hasRenderedViewMode && _renderedViewMode != next.FileList?.ViewMode) return false;
        if (_showDisplayPopup && next.FileList?.ViewMode != ViewMode.Grid) return false;
        return ReferenceEquals(FileList, next.FileList)
            && ReferenceEquals(TaskManager, next.TaskManager)
            && ReferenceEquals(ScopedPanelTasks, next.ScopedPanelTasks)
            && IsTaskHost == next.IsTaskHost
            && IsTaskPanelOpen == next.IsTaskPanelOpen
            && string.Equals(SummaryOverride, next.SummaryOverride, StringComparison.Ordinal)
            && GridLayoutStyle == next.GridLayoutStyle
            && GridDensity == next.GridDensity
            && ThumbnailZoomSize == next.ThumbnailZoomSize;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not WorkspaceStatusBarView next) return;
        FileList = next.FileList;
        TaskManager = next.TaskManager;
        ScopedPanelTasks = next.ScopedPanelTasks;
        IsTaskHost = next.IsTaskHost;
        IsTaskPanelOpen = next.IsTaskPanelOpen;
        SummaryOverride = next.SummaryOverride;
        GridLayoutStyle = next.GridLayoutStyle;
        GridDensity = next.GridDensity;
        ThumbnailZoomSize = next.ThumbnailZoomSize;
        OnGridLayoutChanged = next.OnGridLayoutChanged;
        OnGridDensityChanged = next.OnGridDensityChanged;
        OnThumbnailZoomPreview = next.OnThumbnailZoomPreview;
        OnThumbnailZoomChanged = next.OnThumbnailZoomChanged;
        OnTaskButtonClick = next.OnTaskButtonClick;
        OnBind = next.OnBind;
        OnBeforeOpenPopup = next.OnBeforeOpenPopup;
        OnExternalTriggerClick = next.OnExternalTriggerClick;
        SyncTaskSubscription();
        SyncFileListSubscription();
        if (!SupportsDisplayOptions)
            CloseDisplayPopupCore();
        if (_hasRenderedViewMode)
            _renderedViewMode = FileList?.ViewMode;
        if (IsMounted) Invalidate();
    }

    private bool CloseDisplayPopupCore()
    {
        var changed = _showDisplayPopup || _draggingSlider || _sliderPointerId.HasValue;
        _showDisplayPopup = false;
        _draggingSlider = false;
        _sliderPointerId = null;
        return changed;
    }

    public void DismissPopup()
    {
        if (!CloseDisplayPopupCore()) return;
        if (IsMounted) Invalidate();
    }

    public bool TryHandleTriggerClick(global::AwAUI.Point windowPos)
    {
        if (!SupportsDisplayOptions)
        {
            if (CloseDisplayPopupCore() && IsMounted)
                Invalidate();
        }
        else if (GlobalControls.IsPointInElement(_optsBtnRef.Current, windowPos))
        {
            if (_showDisplayPopup)
            {
                CloseDisplayPopupCore();
            }
            else
            {
                OnBeforeOpenPopup?.Invoke();
                _showDisplayPopup = true;
            }
            if (IsMounted) Invalidate();
            return true;
        }
        if (GlobalControls.IsPointInElement(_taskBtnRef.Current, windowPos))
        {
            CloseDisplayPopupCore();
            if (IsMounted) Invalidate();
            OnTaskButtonClick?.Invoke();
            return true;
        }
        return false;
    }

    public bool HitTestTaskButton(global::AwAUI.Point windowPos)
        => GlobalControls.IsPointInElement(_taskBtnRef.Current, windowPos);

    private static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate("""
.ws-status-bar {
  height: 28px;
  min-height: 28px;
  flex-shrink: 0;
  display: flex;
  flex-direction: row;
  align-items: center;
  padding: 0 8px 0 12px;
  border: none;
  border-top: none;
  background: transparent;
  font-size: 11px;
  color: var(--text-muted);
  position: relative;
  user-select: none;
}
.ws-status-text {
  font-size: 11px;
  color: var(--text-muted);
  white-space: nowrap;
}
.ws-status-sep {
  opacity: 0.55;
  margin: 0 6px;
}
.ws-status-detail {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  margin-left: 8px;
  flex: 1;
  min-width: 0;
}
.ws-task-btn {
  height: 22px;
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  gap: 6px;
  padding: 0 8px;
  border-radius: 6px;
  background: transparent;
  color: var(--text-secondary);
  font-size: 11px;
  font-weight: 500;
  cursor: pointer;
  white-space: nowrap;
  transition: background-color 110ms ease, color 110ms ease;
}
.ws-task-btn:hover {
  background: var(--interaction-hover);
  color: var(--text-primary);
}
.ws-task-btn.panel-open {
  background: var(--interaction-selected);
  color: var(--text-primary);
}
.ws-display-popup {
  position: relative;
  z-index: 1;
  width: 100%;
  padding: 12px;
  border-radius: 10px;
  background: transparent;
  border: none;
  box-shadow: none;
  backdrop-filter: none;
  display: flex;
  flex-direction: column;
  gap: 8px;
  box-sizing: border-box;
}
.ws-popup-label {
  font-size: 11px;
  font-weight: 600;
  color: var(--text-muted);
}
.ws-segmented-control {
  display: flex;
  flex-direction: row;
  align-items: center;
  background: var(--surface-muted);
  border: 1px solid rgba(15, 23, 42, 0.08);
  border-radius: 8px;
  padding: 2px;
  gap: 2px;
  box-sizing: border-box;
}
.ws-segmented-control.dark {
  border-color: rgba(255, 255, 255, 0.10);
}
.ws-segment-btn {
  flex: 1;
  min-width: 0;
  height: 26px;
  min-height: 26px;
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  justify-content: center;
  gap: 4px;
  padding: 0 4px;
  border-radius: 7px;
  border: none;
  background: transparent;
  color: var(--text-primary);
  font-size: 12px;
  font-weight: 400;
  white-space: nowrap;
  cursor: pointer;
  box-sizing: border-box;
  transition: background-color 110ms ease;
}
.ws-segment-btn:hover {
  background: var(--interaction-hover);
}
.ws-segment-btn.active {
  background: var(--interaction-selected);
  font-weight: 600;
}
.ws-segment-btn.active:hover {
  background: var(--interaction-selected-hover);
}
.ws-value-pill {
  padding: 2px 8px;
  border-radius: 999px;
  background: var(--interaction-selected);
  color: var(--accent);
  font-size: 11px;
  font-weight: 600;
  line-height: 1.25;
}
.ws-slider-track {
  position: relative;
  flex: 1;
  height: 30px;
  display: flex;
  align-items: center;
  cursor: pointer;
  overflow: visible;
}
.ws-slider-rail {
  width: 100%;
  height: 24px;
  border-radius: 999px;
  background: var(--slider-rail);
  position: relative;
  overflow: hidden;
  pointer-events: none;
}
.ws-slider-fill {
  height: 24px;
  border-radius: 999px;
  background: var(--slider-fill);
  pointer-events: none;
}
.ws-slider-thumb {
  position: absolute;
  top: 1px;
  width: 28px;
  height: 28px;
  border-radius: 999px;
  background: var(--slider-thumb);
  border: 0.75px solid var(--slider-thumb-border);
  box-shadow: var(--shadow-slider-thumb);
  box-sizing: border-box;
  pointer-events: none;
}
.ws-slider-track:hover .ws-slider-thumb {
  border-color: var(--slider-thumb-focus);
}
""", StyleSheetName);
    }

    protected override void OnMount()
    {
        base.OnMount();
        OnBind?.Invoke(this);
        SyncTaskSubscription();
        SyncFileListSubscription();
    }

    protected override void OnUnmount()
    {
        CloseDisplayPopupCore();
        OnBind?.Invoke(null);
        if (_subscribedTaskManager != null && _tasksChangedHandler != null)
            _subscribedTaskManager.TasksChanged -= _tasksChangedHandler;
        _subscribedTaskManager = null;
        _tasksChangedHandler = null;
        if (_subscribedFileList != null && _fileListPropertyChanged != null)
            _subscribedFileList.PropertyChanged -= _fileListPropertyChanged;
        _subscribedFileList = null;
        _fileListPropertyChanged = null;
        base.OnUnmount();
    }

    private void SyncFileListSubscription()
    {
        if (!SupportsDisplayOptions)
            CloseDisplayPopupCore();
        if (ReferenceEquals(_subscribedFileList, FileList)) return;
        if (_subscribedFileList != null && _fileListPropertyChanged != null)
            _subscribedFileList.PropertyChanged -= _fileListPropertyChanged;
        _subscribedFileList = FileList;
        if (_subscribedFileList != null)
        {
            _fileListPropertyChanged ??= (_, e) =>
            {
                if (e.PropertyName is null or ""
                    or nameof(FileListViewModel.StatusSummaryText)
                    or nameof(FileListViewModel.HasLocationStatus)
                    or nameof(FileListViewModel.LocationStatusText)
                    or nameof(FileListViewModel.LocationStatusTooltip)
                    or nameof(FileListViewModel.IsRemoteLocationConnected)
                    or nameof(FileListViewModel.IsRemoteLocationDisconnected)
                    or nameof(FileListViewModel.HasStatusMessage)
                    or nameof(FileListViewModel.StatusText)
                    or nameof(FileListViewModel.ViewMode)
                    or nameof(FileListViewModel.GridLayoutStyle)
                    or nameof(FileListViewModel.GridDensity)
                    or nameof(FileListViewModel.GridThumbnailSize))
                {
                    if ((e.PropertyName is null or "" or nameof(FileListViewModel.ViewMode))
                        && !SupportsDisplayOptions)
                    {
                        CloseDisplayPopupCore();
                    }
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsMounted) Invalidate();
                    });
                }
            };
            _subscribedFileList.PropertyChanged += _fileListPropertyChanged;
        }
    }

    private void SyncTaskSubscription()
    {
        if (ReferenceEquals(_subscribedTaskManager, TaskManager)) return;
        if (_subscribedTaskManager != null && _tasksChangedHandler != null)
            _subscribedTaskManager.TasksChanged -= _tasksChangedHandler;
        _subscribedTaskManager = TaskManager;
        if (_subscribedTaskManager != null)
        {
            _tasksChangedHandler ??= () => Dispatcher.UIThread.Post(() =>
            {
                if (IsMounted) Invalidate();
            });
            _subscribedTaskManager.TasksChanged += _tasksChangedHandler;
        }
    }

    protected override Node Build()
    {
        SyncTaskSubscription();
        SyncFileListSubscription();

        var dark = ThemeStylesheet.IsDark;
        var fl = FileList;

        var bar = new Div { Class = "ws-status-bar" };

        // Left: summary text ("80 项")
        var summary = SummaryOverride ?? fl?.StatusSummaryText ?? "0 项";
        bar.Children.Add(new Span(summary) { Class = "ws-status-text" });

        // Optional location status ("· 可用 58.38 GB" with remote green/grey dot)
        if (fl != null && fl.HasLocationStatus)
        {
            var loc = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;"
            };
            if (!string.IsNullOrEmpty(fl.LocationStatusTooltip))
                loc.Attributes["title"] = fl.LocationStatusTooltip;

            loc.Children.Add(new Span("·") { Class = "ws-status-text ws-status-sep" });

            if (fl.IsRemoteLocationConnected)
            {
                loc.Children.Add(new Div
                {
                    Style = "width:6px;height:6px;border-radius:999px;background:var(--success);flex-shrink:0;"
                });
            }
            else if (fl.IsRemoteLocationDisconnected)
            {
                loc.Children.Add(new Div
                {
                    Style = "width:6px;height:6px;border-radius:999px;background:var(--text-disabled);flex-shrink:0;"
                });
            }

            loc.Children.Add(new Span(fl.LocationStatusText) { Class = "ws-status-text" });
            bar.Children.Add(loc);
        }

        // Optional middle status detail message (truncates cleanly)
        if (fl != null && fl.HasStatusMessage)
        {
            var sanitized = MacExplorer.AwAUI.Services.DirectoryPermissionCoordinator.SanitizeStatusText(fl.StatusText, fl.CurrentPath);
            var detail = new Span(sanitized) { Class = "ws-status-text ws-status-detail" };
            detail.Attributes["title"] = sanitized;
            bar.Children.Add(detail);
        }
        else
        {
            bar.Children.Add(new Div { Style = "flex:1;" });
        }

        // Right actions: Grid display options button + Task button
        var actions = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;margin-left:8px;flex-shrink:0;"
        };

        var showDisplayBtn = SupportsDisplayOptions;
        if (!showDisplayBtn)
            CloseDisplayPopupCore();
        _renderedViewMode = fl?.ViewMode;
        _hasRenderedViewMode = true;

        if (showDisplayBtn)
        {
            var optsBtn = GlobalControls.Button(
                label: null,
                onClick: () =>
                {
                    if (!SupportsDisplayOptions)
                    {
                        CloseDisplayPopupCore();
                        if (IsMounted) Invalidate();
                        return;
                    }
                    if (_showDisplayPopup)
                    {
                        CloseDisplayPopupCore();
                    }
                    else
                    {
                        OnBeforeOpenPopup?.Invoke();
                        _showDisplayPopup = true;
                    }
                    if (IsMounted) Invalidate();
                },
                variant: _showDisplayPopup ? "secondary" : "ghost",
                iconPath: AppIcons.Options,
                iconSize: 12.5f,
                title: "网格显示选项",
                isIconOnly: true);
            optsBtn.Ref = _optsBtnRef;
            optsBtn.Style = "width:22px;height:22px;border-radius:6px;";
            actions.Children.Add(optsBtn);
        }

        var taskBtn = BuildTaskButton(dark);
        if (taskBtn != null)
            actions.Children.Add(taskBtn);

        bar.Children.Add(actions);

        // Floating 272px Display Options popup
        if (_showDisplayPopup && showDisplayBtn)
        {
            bar.Children.Add(new Div
            {
                TabIndex = 0,
                Style = "position:fixed;inset:0;z-index:519;background:transparent;outline:none;",
                OnClick = e =>
                {
                    if (e.Button == global::AwAUI.Platform.PointerButtons.Right) return;
                    e.StopPropagation();
                    if (TryHandleTriggerClick(e.Position))
                        return;
                    if (OnExternalTriggerClick?.Invoke(e.Position) == true)
                        return;
                    CloseDisplayPopupCore();
                    if (IsMounted) Invalidate();
                },
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Escape")
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        CloseDisplayPopupCore();
                        if (IsMounted) Invalidate();
                    }
                }
            });
            bar.Children.Add(BuildDisplayOptionsPopup(true, dark));
        }

        return bar;
    }

    internal IReadOnlyList<BackgroundTaskInfo> ResolvePanelTasks()
    {
        if (!IsTaskHost)
            return Array.Empty<BackgroundTaskInfo>();
        if (ScopedPanelTasks != null)
            return ScopedPanelTasks.Where(static t => t.Request?.Operation == null).ToArray();
        return TaskManager?.PanelTasks ?? Array.Empty<BackgroundTaskInfo>();
    }

    internal TaskProgressSummary ComputeTaskSummaryForTests()
        => TaskProgressSummary.FromTasks(ResolvePanelTasks());

    internal Div? BuildTaskButtonForTests(bool dark = false)
        => BuildTaskButton(dark) as Div;

    private Node? BuildTaskButton(bool dark)
    {
        var panelTasks = ResolvePanelTasks();
        if (panelTasks.Count == 0)
            return null;

        var summary = TaskProgressSummary.FromTasks(panelTasks);
        if (summary.TaskCount == 0)
            return null;

        var description = TaskProgressText.Format(summary);
        var isCompleted = summary.ActiveCount == 0 && summary.Appearance == TaskProgressAppearance.Completed;

        var btn = new Div
        {
            Ref = _taskBtnRef,
            Class = IsTaskPanelOpen ? "ws-task-btn panel-open" : "ws-task-btn",
            OnClick = _ => OnTaskButtonClick?.Invoke()
        };
        btn.Attributes["title"] = description;
        btn.Attributes["aria-label"] = description;
        btn.Attributes["data-task-appearance"] = summary.Appearance.ToString();
        btn.Attributes["data-task-count"] = summary.TaskCount.ToString();
        btn.Attributes["data-active-count"] = summary.ActiveCount.ToString();

        if (isCompleted)
        {
            btn.Children.Add(FluentIcon.Create(
                AppIcons.CheckmarkCircle,
                12.5f,
                dark ? "#7AC99A" : "#23784D"));
            btn.Children.Add(new Span(LocalizationText.Get("tasks.button.completed"))
            {
                Style = "color:var(--text-primary);"
            });
            return btn;
        }

        if (summary.Appearance == TaskProgressAppearance.Failed)
        {
            btn.Children.Add(FluentIcon.Create(
                AppIcons.ErrorCircle,
                12.5f,
                dark ? "#FF8D94" : "#BF3B43"));
            btn.Children.Add(new Span(LocalizationText.Get("失败"))
            {
                Style = "color:var(--danger);"
            });
            return btn;
        }

        if (summary.Appearance == TaskProgressAppearance.Attention)
        {
            btn.Children.Add(FluentIcon.Create(
                AppIcons.Warning,
                12.5f,
                dark ? "#FF8D94" : "#BF3B43"));
            btn.Children.Add(new Span(LocalizationText.Get("需要处理"))
            {
                Style = "color:var(--danger);"
            });
            return btn;
        }

        if (summary.ActiveCount > 0 && summary.Appearance == TaskProgressAppearance.Running)
        {
            btn.Children.Add(new AwAnimatedProgressRing
            {
                Size = 13f,
                StrokeWidth = 1.8f,
                Value = Math.Clamp(summary.Value, 0d, 100d) / 100d,
                IsIndeterminate = summary.IsIndeterminate
            });
            if (!summary.IsIndeterminate)
                btn.Children.Add(new Span($"{summary.Value:0}%"));
            return btn;
        }

        if (summary.ActiveCount > 0)
        {
            btn.Children.Add(FluentIcon.Create(
                summary.PausedCount > 0 ? AppIcons.Pause : AppIcons.Info,
                12.5f,
                dark ? "#A4AAB5" : "#59606B"));
            btn.Children.Add(new Span(summary.PausedCount > 0
                ? LocalizationText.Get("已暂停")
                : LocalizationText.Get("等待开始"))
            {
                Style = "color:var(--text-muted);"
            });
            return btn;
        }

        btn.Children.Add(FluentIcon.Create(
            AppIcons.Info,
            12.5f,
            dark ? "#A4AAB5" : "#59606B"));
        btn.Children.Add(new Span(LocalizationText.Get("已取消"))
        {
            Style = "color:var(--text-muted);"
        });
        return btn;
    }

    private Node BuildDisplayOptionsPopup(bool isGrid, bool dark)
    {
        var popupHost = new Div
        {
            Style = "position:absolute;right:8px;bottom:32px;width:296px;overflow:visible;z-index:520;",
            OnClick = e => e.StopPropagation()
        };

        var popup = new Div
        {
            Class = "ws-display-popup",
            OnClick = e => e.StopPropagation()
        };

        var segClass = dark ? "ws-segmented-control dark" : "ws-segmented-control";
        var iconColor = dark ? "#ECEEF2" : "#1D1D1F";

        // 1. 布局方式 (标准 / 紧凑网格 / 瀑布流)
        var layoutSection = new Div { Style = "display:flex;flex-direction:column;gap:5px;" };
        layoutSection.Children.Add(new Span("布局方式") { Class = "ws-popup-label" });
        var layoutSeg = new Div { Class = segClass };
        foreach (var (styleVal, label, iconPath) in new[]
        {
            (GridLayoutStyle.Standard, "标准", AppIcons.Grid),
            (GridLayoutStyle.CompactGrid, "紧凑网格", AppIcons.Table),
            (GridLayoutStyle.Waterfall, "瀑布流", AppIcons.Workbench)
        })
        {
            var captured = styleVal;
            var active = GridLayoutStyle == captured;
            var btn = new Div
            {
                Class = active ? "ws-segment-btn active" : "ws-segment-btn",
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (GridLayoutStyle == captured) return;
                    GridLayoutStyle = captured;
                    OnGridLayoutChanged?.Invoke(captured);
                    Invalidate();
                }
            };
            btn.Attributes["title"] = label;
            btn.Children.Add(FluentIcon.Create(iconPath, 12f, iconColor));
            btn.Children.Add(new Span(label));
            layoutSeg.Children.Add(btn);
        }
        layoutSection.Children.Add(layoutSeg);
        popup.Children.Add(layoutSection);

        // 2. 紧凑程度 (极紧凑 / 紧凑 / 舒适) — disabled at 0.42 opacity in Standard mode (1:1 ExplorerWorkspaceView)
        if (isGrid)
        {
            var densityEnabled = GridLayoutStyle != GridLayoutStyle.Standard;
            var densitySection = new Div
            {
                Style = densityEnabled
                    ? "display:flex;flex-direction:column;gap:5px;"
                    : "display:flex;flex-direction:column;gap:5px;opacity:0.42;pointer-events:none;"
            };
            if (!densityEnabled)
                densitySection.Attributes["title"] = "仅在紧凑网格与瀑布流下生效";
            densitySection.Children.Add(new Span("紧凑程度") { Class = "ws-popup-label" });
            var densitySeg = new Div { Class = segClass };
            foreach (var (densityVal, label) in new[]
            {
                (MacExplorer.Models.GridDensity.UltraCompact, "极紧凑"),
                (MacExplorer.Models.GridDensity.Compact, "紧凑"),
                (MacExplorer.Models.GridDensity.Comfortable, "舒适")
            })
            {
                var captured = densityVal;
                var active = GridDensity == captured;
                var btn = new Div
                {
                    Class = active ? "ws-segment-btn active" : "ws-segment-btn",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        if (!densityEnabled || GridDensity == captured) return;
                        GridDensity = captured;
                        OnGridDensityChanged?.Invoke(captured);
                        Invalidate();
                    }
                };
                btn.Children.Add(new Span(label));
                densitySeg.Children.Add(btn);
            }
            densitySection.Children.Add(densitySeg);
            popup.Children.Add(densitySection);
        }

        popup.Children.Add(new Div { Style = "height:1px;background:var(--dialog-divider);" });

        // 3. 缩略图大小 (- [24px thick pill slider] +) with blue value pill "{0} pt"
        var zoomSection = new Div { Style = "display:flex;flex-direction:column;gap:5px;" };
        var zoomHeader = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;"
        };
        zoomHeader.Children.Add(new Span("缩略图大小") { Class = "ws-popup-label" });
        var pill = new Div { Class = "ws-value-pill" };
        pill.Children.Add(new Span($"{ThumbnailZoomSize} pt"));
        zoomHeader.Children.Add(pill);
        zoomSection.Children.Add(zoomHeader);

        var clamped = Math.Clamp(ThumbnailZoomSize, MinZoomSize, MaxZoomSize);
        var ratio = (clamped - MinZoomSize) / (float)(MaxZoomSize - MinZoomSize);

        var liveTrackW = _sliderTrackRef.Current?.GetBoundingClientRect().Width ?? 0f;
        if (liveTrackW > 60f) _sliderTrackWidth = liveTrackW;
        var trackW = MathF.Max(SliderThumbSize + 4f, _sliderTrackWidth);
        var thumbLeft = ratio * (trackW - SliderThumbSize);
        var fillW = Math.Clamp(thumbLeft + SliderThumbSize, SliderThumbSize, trackW);

        var sliderRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;"
        };

        var canDecrease = clamped > MinZoomSize;
        var decBtn = GlobalControls.Button(
            null,
            () => { if (canDecrease) SetZoom(ThumbnailZoomSize - 16, commit: true); },
            "ghost",
            iconPath: AppIcons.Subtract,
            iconSize: 12,
            title: "缩小缩略图",
            isIconOnly: true);
        decBtn.Style = canDecrease
            ? "width:24px;height:24px;border-radius:6px;flex-shrink:0;"
            : "width:24px;height:24px;border-radius:6px;flex-shrink:0;opacity:0.38;pointer-events:none;";
        sliderRow.Children.Add(decBtn);

        float SliderRatioFromPointer(PointerEvent e)
        {
            var r = e.CurrentTarget?.GetBoundingClientRect() ?? default;
            var w = r.Width > SliderThumbSize ? r.Width : Math.Max(SliderThumbSize + 1f, _sliderTrackWidth);
            if (r.Width > 60f) _sliderTrackWidth = r.Width;
            var usable = Math.Max(1f, w - SliderThumbSize);
            return (e.Position.X - r.X - SliderThumbSize * 0.5f) / usable;
        }

        var track = new Div
        {
            Ref = _sliderTrackRef,
            Class = "ws-slider-track",
            OnPointerDown = e =>
            {
                if (e.Button != global::AwAUI.Platform.PointerButtons.Left) return;
                _draggingSlider = true;
                _sliderPointerId = e.PointerId;
                e.CurrentTarget?.SetPointerCapture(e.PointerId);
                SetZoomFromRatio(SliderRatioFromPointer(e), commit: false);
            },
            OnPointerMove = e =>
            {
                if (!_draggingSlider) return;
                SetZoomFromRatio(SliderRatioFromPointer(e), commit: false);
            },
            OnPointerUp = e => EndSliderDrag(e),
            OnPointerCancel = e => EndSliderDrag(e)
        };
        var rail = new Div { Class = "ws-slider-rail" };
        rail.Children.Add(new Div { Class = "ws-slider-fill", Style = $"width:{fillW:0.#}px;" });
        track.Children.Add(rail);
        track.Children.Add(new Div { Class = "ws-slider-thumb", Style = $"left:{thumbLeft:0.#}px;" });
        sliderRow.Children.Add(track);

        var canIncrease = clamped < MaxZoomSize;
        var incBtn = GlobalControls.Button(
            null,
            () => { if (canIncrease) SetZoom(ThumbnailZoomSize + 16, commit: true); },
            "ghost",
            iconPath: AppIcons.Plus,
            iconSize: 12,
            title: "放大缩略图",
            isIconOnly: true);
        incBtn.Style = canIncrease
            ? "width:24px;height:24px;border-radius:6px;flex-shrink:0;"
            : "width:24px;height:24px;border-radius:6px;flex-shrink:0;opacity:0.38;pointer-events:none;";
        sliderRow.Children.Add(incBtn);

        zoomSection.Children.Add(sliderRow);
        popup.Children.Add(zoomSection);

        popupHost.Children.Add(new AwBackdropGlassSurface
        {
            CornerRadius = 10f,
            IsPopupGlass = true,
            ForceLiveBlur = true,
            BlurRadius = dark ? 24f : 18f,
            OuterShadow = ShadowPreset.PopupGlass,
            RimThickness = 0.5f,
            InlineStyle = "width:100%;",
            Child = popup
        });
        return popupHost;
    }

    private void EndSliderDrag(PointerEvent e)
    {
        var wasDragging = _draggingSlider;
        _draggingSlider = false;
        if (_sliderPointerId.HasValue)
        {
            e.CurrentTarget?.ReleasePointerCapture(_sliderPointerId.Value);
            _sliderPointerId = null;
        }
        if (wasDragging)
            OnThumbnailZoomChanged?.Invoke(Math.Clamp(ThumbnailZoomSize, MinZoomSize, MaxZoomSize));
    }

    private void SetZoomFromRatio(float ratio, bool commit)
    {
        var clampedRatio = Math.Clamp(ratio, 0f, 1f);
        var next = (int)Math.Round(MinZoomSize + clampedRatio * (MaxZoomSize - MinZoomSize));
        SetZoom(next, commit);
    }

    private void SetZoom(int nextSize, bool commit = true)
    {
        var clamped = Math.Clamp(nextSize, MinZoomSize, MaxZoomSize);
        if (clamped == ThumbnailZoomSize) return;
        ThumbnailZoomSize = clamped;
        if (commit)
            OnThumbnailZoomChanged?.Invoke(clamped);
        else if (OnThumbnailZoomPreview != null)
            OnThumbnailZoomPreview.Invoke(clamped);
        else
            OnThumbnailZoomChanged?.Invoke(clamped);
        Invalidate();
    }
}
