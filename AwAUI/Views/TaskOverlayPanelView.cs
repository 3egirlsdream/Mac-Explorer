using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Floating bottom-right background task overlay bound to IBackgroundTaskManager.PanelTasks,
/// matching Views/MainWindow.axaml.cs and Controls/FileTaskPanelPresenter.cs 1:1:
/// excludes standalone file operations (Request.Operation != null), renders the full scrollable list,
/// supports Cancel All / Clear Completed, Pause / Resume, Failed &amp; NeedsAttention Retry,
/// HistoryId-targeted async Undo, and Extract output Locate.
/// </summary>
public sealed class TaskOverlayPanelView : global::AwAUI.UI.Component
{
    public Func<global::AwAUI.Point, bool>? OnTrySwitchTrigger { get; set; }
    public Action<global::AwAUI.Point>? OnRightClickOutside { get; set; }

    private readonly IBackgroundTaskManager _tasks;
    private readonly Action _onClose;
    private readonly IFileOperationHistoryService? _history;
    private readonly Func<string, Task>? _onLocatePath;
    private readonly Func<string, bool> _pathExists;
    private readonly Action<string>? _onError;
    private readonly Action<bool> _themeChanged;
    private readonly HashSet<Guid> _undoingHistoryIds = [];
    private Action? _changedHandler;
    private Action? _historyChangedHandler;

    internal Task? LastAsyncActionTask { get; private set; }

    public TaskOverlayPanelView(
        IBackgroundTaskManager tasks,
        Action onClose,
        IFileOperationHistoryService? history = null,
        Func<string, Task>? onLocatePath = null,
        Func<string, bool>? pathExists = null,
        Action<string>? onError = null)
    {
        _tasks = tasks;
        _onClose = onClose;
        _history = history;
        _onLocatePath = onLocatePath;
        _pathExists = pathExists ?? DefaultPathExists;
        _onError = onError;
        _themeChanged = _ => PostInvalidateIfMounted();
    }

    protected override void OnMount()
    {
        base.OnMount();
        ThemeStylesheet.Changed += _themeChanged;
        _changedHandler = PostInvalidateIfMounted;
        _tasks.TasksChanged += _changedHandler;
        if (_history != null)
        {
            _historyChangedHandler = PostInvalidateIfMounted;
            _history.HistoryChanged += _historyChangedHandler;
        }
    }

    protected override void OnUnmount()
    {
        ThemeStylesheet.Changed -= _themeChanged;
        if (_changedHandler != null)
            _tasks.TasksChanged -= _changedHandler;
        _changedHandler = null;
        if (_history != null && _historyChangedHandler != null)
            _history.HistoryChanged -= _historyChangedHandler;
        _historyChangedHandler = null;
        base.OnUnmount();
    }

    internal static bool IsCancellableActive(BackgroundTaskInfo task)
        => task.IsActive && task.CanCancel && task.State != BackgroundTaskState.Cancelling;

    internal static bool CanRetryTask(BackgroundTaskInfo task)
        => task.CanRetry && task.State is BackgroundTaskState.Failed or BackgroundTaskState.NeedsAttention;

    internal static string? GetLocateTargetPath(BackgroundTaskInfo task)
        => task.Items.LastOrDefault(static item => item.State == FileTaskItemState.Completed && item.Destination != null)?.Destination;

    internal bool IsUndoable(BackgroundTaskInfo task)
        => task.HistoryId is { } id
           && _history?.Records.Any(r => r.Id == id && r.HasUndoableItems) == true;

    internal void CancelAllPanelTasks()
    {
        foreach (var task in _tasks.PanelTasks.Where(IsCancellableActive))
            _tasks.CancelTask(task.Id);
        InvalidateIfMounted();
    }

    internal void ClearCompletedPanelTasks()
    {
        foreach (var task in _tasks.PanelTasks.Where(static t => t.IsTerminal))
            _tasks.RemoveTask(task.Id);
        InvalidateIfMounted();
    }

    internal async Task UndoHistoryAsync(Guid historyId)
    {
        if (_history == null || !_undoingHistoryIds.Add(historyId))
            return;
        InvalidateIfMounted();
        try
        {
            var result = await _history.UndoAsync(historyId);
            if (!result.Success || result.Warnings.Count > 0)
            {
                var baseMessage = string.IsNullOrWhiteSpace(result.Message)
                    ? string.Empty
                    : LocalizationText.Get(result.Message);
                var warningText = result.Warnings.Count > 0
                    ? string.Join("\n", result.Warnings)
                    : string.Empty;
                var combined = string.IsNullOrEmpty(baseMessage) || string.IsNullOrEmpty(warningText)
                    ? baseMessage + warningText
                    : $"{baseMessage}\n{warningText}";
                if (!string.IsNullOrWhiteSpace(combined))
                    ReportError(combined);
            }
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(ex.Message))
                ReportError(ex.Message);
        }
        finally
        {
            _undoingHistoryIds.Remove(historyId);
            PostInvalidateIfMounted();
        }
    }

    internal async Task LocateOutputAsync(string outputPath)
    {
        if (_onLocatePath == null || string.IsNullOrWhiteSpace(outputPath))
            return;
        if (!_pathExists(outputPath))
        {
            ReportError(LocalizationText.Get("项目或所在目录已不存在"));
            return;
        }
        try
        {
            _onClose();
            await _onLocatePath(outputPath);
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(ex.Message))
                ReportError(ex.Message);
        }
    }

    internal Node BuildRootForTests() => Build();

    internal Div BuildPanelContentForTests(bool dark = false)
        => BuildPanelContent(_tasks.PanelTasks, dark);

    internal Div BuildTaskListForTests(bool dark = false)
        => BuildTaskList(_tasks.PanelTasks, dark);

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var panelTasks = _tasks.PanelTasks;

        var backdrop = new Div
        {
            TabIndex = 0,
            Style = "position:fixed;inset:0;z-index:519;background:transparent;outline:none;",
            OnClick = e =>
            {
                if (e.Button == global::AwAUI.Platform.PointerButtons.Right) return;
                if (OnTrySwitchTrigger?.Invoke(e.Position) == true)
                    return;
                _onClose();
            },
            OnPointerDown = e =>
            {
                if (e.Button != global::AwAUI.Platform.PointerButtons.Right) return;
                e.StopPropagation();
                if (OnRightClickOutside != null)
                    OnRightClickOutside(e.Position);
                else
                    _onClose();
            },
            OnKeyDown = ke =>
            {
                if (ke.Key == "Escape")
                {
                    ke.StopPropagation();
                    _onClose();
                }
            }
        };

        // Omit opacity/transform entrance animation so DrawBackdrop samples the live main target on frame 1.
        var host = new Div
        {
            Style = "position:fixed;right:14px;bottom:36px;width:380px;max-width:calc(100vw - 32px);max-height:360px;overflow:visible;z-index:520;display:flex;flex-direction:column;",
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation()
        };

        var panel = BuildPanelContent(panelTasks, dark);

        host.Children.Add(new AwBackdropGlassSurface
        {
            CornerRadius = 12f,
            IsPopupGlass = true,
            ForceLiveBlur = true,
            BlurRadius = dark ? 24f : 18f,
            OuterShadow = ShadowPreset.PopupGlass,
            RimThickness = 0.5f,
            InlineStyle = "width:100%;max-height:360px;",
            Child = panel
        });
        backdrop.Children.Add(host);
        return backdrop;
    }

    private Div BuildPanelContent(IReadOnlyList<BackgroundTaskInfo> panelTasks, bool dark)
    {
        var runningCount = panelTasks.Count(static t => t.State is BackgroundTaskState.Running or BackgroundTaskState.Pausing);
        var hasCancellable = panelTasks.Any(IsCancellableActive);
        var hasTerminal = panelTasks.Any(static t => t.IsTerminal);

        var panel = new Div
        {
            Style = "position:relative;z-index:1;width:100%;max-height:360px;border-radius:12px;background:transparent;backdrop-filter:none;border:none;box-shadow:none;display:flex;flex-direction:column;overflow:hidden;"
        };

        // Header (light popover dismisses on outside click / trigger toggle / Esc; no redundant close button)
        var hdr = new Div
        {
            Style = "height:38px;min-height:38px;display:flex;flex-direction:row;align-items:center;gap:6px;padding:0 12px;border-bottom:1px solid var(--workspace-divider);"
        };
        hdr.Children.Add(new Span(LocalizationText.Get("tasks.transfers"))
        {
            Style = "font-size:13px;font-weight:600;color:var(--text-primary);flex-shrink:0;white-space:nowrap;"
        });

        var countText = runningCount > 0
            ? LocalizationText.Get("{0} 项进行中", runningCount)
            : panelTasks.Count > 0
                ? $"{panelTasks.Count} 项记录"
                : string.Empty;
        var countSpan = new Span(countText)
        {
            Style = "flex:1;min-width:0;font-size:11px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        };
        countSpan.Attributes["data-running-count"] = runningCount.ToString();
        hdr.Children.Add(countSpan);

        var headerActions = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;"
        };
        if (hasCancellable)
        {
            var cancelAllBtn = GlobalControls.Button(
                LocalizationText.Get("取消全部"),
                CancelAllPanelTasks,
                "ghost",
                compact: true);
            cancelAllBtn.Attributes["data-action"] = "cancel-all";
            headerActions.Children.Add(cancelAllBtn);
        }
        if (hasTerminal)
        {
            var clearBtn = GlobalControls.Button(
                LocalizationText.Get("清除已完成"),
                ClearCompletedPanelTasks,
                "ghost",
                compact: true);
            clearBtn.Attributes["data-action"] = "clear-completed";
            headerActions.Children.Add(clearBtn);
        }
        if (headerActions.Children.Count > 0)
            hdr.Children.Add(headerActions);

        panel.Children.Add(hdr);

        var list = BuildTaskList(panelTasks, dark);
        panel.Children.Add(AppScrollArea.Wrap(
            list,
            hostStyle: "position:relative;flex:1;max-height:300px;min-height:0;display:flex;flex-direction:column;overflow:hidden;",
            key: "task-overlay-scroll"));

        return panel;
    }

    private Div BuildTaskList(IReadOnlyList<BackgroundTaskInfo> panelTasks, bool dark)
    {
        var list = new Div
        {
            Style = "flex:1;max-height:300px;overflow-y:auto;padding:8px;display:flex;flex-direction:column;gap:6px;"
        };
        list.Attributes["data-task-list-count"] = panelTasks.Count.ToString();

        if (panelTasks.Count == 0)
        {
            list.Children.Add(new Span(LocalizationText.Get("没有任务"))
            {
                Style = "font-size:12px;color:var(--text-muted);padding:18px 8px;text-align:center;"
            });
        }
        else
        {
            foreach (var task in panelTasks)
                list.Children.Add(BuildTaskCard(task, dark));
        }

        return list;
    }

    private Div BuildTaskCard(BackgroundTaskInfo t, bool dark)
    {
        var reducedMotion = MotionHelpers.PrefersReducedMotion;
        var title = DisplayTitle(t);
        var pct = DisplayProgress(t);
        var showProgress = ShowProgress(t, pct);
        var isErrorState = t.State is BackgroundTaskState.Failed or BackgroundTaskState.NeedsAttention;

        var card = new Div
        {
            Key = $"task:{t.Id}",
            Style = "padding:9px 10px;border-radius:9px;background:var(--surface-elevated);box-shadow:var(--shadow-sm);display:flex;flex-direction:column;gap:5px;flex-shrink:0;"
        };
        card.Attributes["data-task-id"] = t.Id;
        card.Attributes["data-task-state"] = t.State.ToString();
        card.Attributes["title"] = isErrorState ? StateText(t) : t.CurrentFile;

        var top = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;" };
        var titleSpan = new Span(title)
        {
            Style = "flex:1;font-size:12px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        };
        titleSpan.Attributes["title"] = title;
        top.Children.Add(titleSpan);

        var actions = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;" };

        Div? primary = null;
        if (t.IsQueuedFileTask && t.State == BackgroundTaskState.Running)
        {
            primary = GlobalControls.Button(
                null,
                () => { _tasks.PauseTask(t.Id); InvalidateIfMounted(); },
                "ghost",
                iconPath: AppIcons.Pause,
                iconSize: 11,
                title: LocalizationText.Get("暂停"),
                isIconOnly: true);
            primary.Attributes["data-action"] = "pause";
        }
        else if (t.State is BackgroundTaskState.Paused or BackgroundTaskState.Pausing)
        {
            primary = GlobalControls.Button(
                null,
                () => { _tasks.ResumeTask(t.Id); InvalidateIfMounted(); },
                "ghost",
                iconPath: AppIcons.Play,
                iconSize: 11,
                title: LocalizationText.Get("继续"),
                isIconOnly: true);
            primary.Attributes["data-action"] = "resume";
        }
        else if (CanRetryTask(t))
        {
            primary = GlobalControls.Button(
                null,
                () => { _tasks.RetryTask(t.Id); InvalidateIfMounted(); },
                "ghost",
                iconPath: AppIcons.Refresh,
                iconSize: 11,
                title: LocalizationText.Get("重试"),
                isIconOnly: true);
            primary.Attributes["data-action"] = "retry";
        }
        else if ((t.IsTerminal || t.State == BackgroundTaskState.NeedsAttention) && IsUndoable(t))
        {
            var historyId = t.HistoryId!.Value;
            var isUndoing = _undoingHistoryIds.Contains(historyId);
            primary = GlobalControls.Button(
                null,
                () => { LastAsyncActionTask = UndoHistoryAsync(historyId); },
                "ghost",
                iconPath: AppIcons.ArrowUndo,
                iconSize: 11.5f,
                title: LocalizationText.Get("撤销"),
                isIconOnly: true,
                enabled: !isUndoing);
            primary.Attributes["data-action"] = "undo";
            primary.Attributes["data-history-id"] = historyId.ToString();
        }
        else if (_onLocatePath != null
                 && t.Kind == BackgroundTaskKind.Extract
                 && t.State == BackgroundTaskState.Completed
                 && GetLocateTargetPath(t) is { } outputPath)
        {
            primary = GlobalControls.Button(
                null,
                () => { LastAsyncActionTask = LocateOutputAsync(outputPath); },
                "ghost",
                iconPath: AppIcons.Location,
                iconSize: 11.5f,
                title: LocalizationText.Get("archive.locate_file"),
                isIconOnly: true);
            primary.Attributes["data-action"] = "locate";
            primary.Attributes["data-locate-path"] = outputPath;
        }

        if (primary != null)
            actions.Children.Add(primary);

        if (IsCancellableActive(t))
        {
            var cancelBtn = GlobalControls.Button(
                null,
                () => { _tasks.CancelTask(t.Id); InvalidateIfMounted(); },
                "ghost",
                iconPath: AppIcons.Close,
                iconSize: 10,
                title: LocalizationText.Get("取消任务"),
                isIconOnly: true);
            cancelBtn.Attributes["data-action"] = "cancel";
            actions.Children.Add(cancelBtn);
        }
        else if (t.IsTerminal)
        {
            var removeBtn = GlobalControls.Button(
                null,
                () => { _tasks.RemoveTask(t.Id); InvalidateIfMounted(); },
                "ghost",
                iconPath: AppIcons.Close,
                iconSize: 10,
                title: LocalizationText.Get("移除任务"),
                isIconOnly: true);
            removeBtn.Attributes["data-action"] = "remove";
            actions.Children.Add(removeBtn);
        }

        top.Children.Add(actions);
        card.Children.Add(top);

        // Progress bar
        if (showProgress || t.State == BackgroundTaskState.Completed)
        {
            var barColor = t.State switch
            {
                BackgroundTaskState.Completed => "var(--success)",
                BackgroundTaskState.Failed or BackgroundTaskState.NeedsAttention => "var(--danger)",
                BackgroundTaskState.Cancelled => "var(--text-muted)",
                BackgroundTaskState.Paused or BackgroundTaskState.Pausing => "var(--warning)",
                _ => "var(--slider-fill)"
            };
            var track = new Div { Style = "position:relative;height:4px;border-radius:999px;background:var(--slider-rail);overflow:hidden;" };
            if (t.IsIndeterminate && t.State == BackgroundTaskState.Running)
            {
                if (reducedMotion)
                {
                    track.Children.Add(new Div
                    {
                        Style = $"height:100%;width:45%;background:{barColor};border-radius:999px;"
                    });
                }
                else
                {
                    track.Children.Add(new Div
                    {
                        Class = "aw-progress-indeterminate",
                        Style = $"background:{barColor};"
                    });
                }
            }
            else
            {
                track.Children.Add(new Div
                {
                    Style = $"height:100%;width:{pct:0.#}%;background:{barColor};border-radius:999px;transition:{(reducedMotion ? "none" : "width 140ms ease")};"
                });
            }
            card.Children.Add(track);
        }

        // Status & speed line
        var meta = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;font-size:10.5px;color:var(--text-muted);" };
        var leftText = BuildLeftStatusText(t);
        var leftSpan = new Span(leftText)
        {
            Style = $"flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:{(isErrorState ? "var(--danger)" : "var(--text-muted)")};"
        };
        if (t.State == BackgroundTaskState.Running && t.Remaining is { } remaining)
            leftSpan.Attributes["title"] = LocalizationText.Get("剩余 {0} 秒", Math.Ceiling(remaining.TotalSeconds));
        else if (!string.IsNullOrEmpty(t.CurrentFile))
            leftSpan.Attributes["title"] = t.CurrentFile;
        meta.Children.Add(leftSpan);

        var rightText = BuildRightMetrics(t, pct, showProgress);
        if (!string.IsNullOrEmpty(rightText))
            meta.Children.Add(new Span(rightText) { Style = "flex-shrink:0;font-variant-numeric:tabular-nums;" });
        card.Children.Add(meta);

        return card;
    }

    private void InvalidateIfMounted()
    {
        if (IsMounted) Invalidate();
    }

    private void PostInvalidateIfMounted()
    {
        if (!IsMounted) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (IsMounted) Invalidate();
        });
    }

    private void ReportError(string message)
    {
        if (_onError != null)
        {
            _onError(message);
            return;
        }
        try
        {
            ToastManager.Show(message, "error");
        }
        catch
        {
            // Ignore in headless contexts without an active dispatcher.
        }
    }

    private static bool DefaultPathExists(string path)
        => File.Exists(path) || Directory.Exists(path);

    private static BackgroundTaskKind DisplayKind(BackgroundTaskInfo task)
    {
        if (task.Kind != BackgroundTaskKind.Copy || task.Request is not { } request) return task.Kind;
        if (request.Destination is { } destination && VirtualPath.IsRemotePath(destination)) return BackgroundTaskKind.RemoteUpload;
        return request.Sources.Any(VirtualPath.IsRemotePath) ? BackgroundTaskKind.RemoteDownload : task.Kind;
    }

    internal static string DisplayTitle(BackgroundTaskInfo task)
    {
        if (task.Request is not { } request)
            return string.IsNullOrWhiteSpace(task.Label) ? "后台操作" : LocalizationText.Get(task.Label);

        var name = request.DisplayName ?? (request.Sources.Count == 1
            ? Path.GetFileName(Path.TrimEndingDirectorySeparator(request.Sources[0]))
            : request.Sources.Count > 1
                ? LocalizationText.Get("{0} 项", request.Sources.Count)
                : task.Items.LastOrDefault(static i => i.Destination != null)?.Destination is { } destination
                    ? Path.GetFileName(destination)
                    : string.Empty);
        if (string.IsNullOrEmpty(name))
            return string.IsNullOrWhiteSpace(task.Label) ? "后台操作" : LocalizationText.Get(task.Label);

        var operation = DisplayKind(task) switch
        {
            BackgroundTaskKind.Copy => "复制",
            BackgroundTaskKind.Move => "移动",
            BackgroundTaskKind.Delete => "删除",
            BackgroundTaskKind.Compress => "压缩",
            BackgroundTaskKind.Extract => "解压",
            BackgroundTaskKind.RemoteDownload => "tasks.action.download",
            BackgroundTaskKind.CloudDownload => "tasks.action.icloud_download",
            BackgroundTaskKind.RemoteUpload => "上传",
            BackgroundTaskKind.Rename or BackgroundTaskKind.BatchRename => "重命名",
            BackgroundTaskKind.Create => "新建",
            _ => string.Empty
        };
        return operation.Length == 0
            ? (string.IsNullOrWhiteSpace(task.Label) ? name : LocalizationText.Get(task.Label))
            : LocalizationText.Get(operation) + " " + name;
    }

    internal static double DisplayProgress(BackgroundTaskInfo task)
    {
        if (task.State == BackgroundTaskState.Completed)
            return 100d;
        if (task.TotalBytes > 0 && task.Request?.Sources.Count == 1)
            return Math.Clamp(task.BytesTransferred * 100d / task.TotalBytes, 0d, 100d);
        return double.IsFinite(task.Progress) ? Math.Clamp(task.Progress, 0d, 100d) : 0d;
    }

    private static bool ShowProgress(BackgroundTaskInfo task, double progress)
        => task.State is BackgroundTaskState.Running or BackgroundTaskState.Pausing or BackgroundTaskState.Paused
           || (task.State is BackgroundTaskState.Failed or BackgroundTaskState.NeedsAttention && progress > 0);

    internal static string StateText(BackgroundTaskInfo task)
    {
        if (DisplayKind(task) is BackgroundTaskKind.RemoteDownload or BackgroundTaskKind.RemoteUpload
            && task.State == BackgroundTaskState.NeedsAttention
            && new[] { "connection", "disconnect", "socket", "连接", "断开" }.Any(word =>
                (task.ErrorDetail ?? task.ErrorMessage ?? string.Empty).Contains(word, StringComparison.OrdinalIgnoreCase)))
            return LocalizationText.Get("连接已断开");

        return LocalizationText.Get(task.State switch
        {
            BackgroundTaskState.Running => "进行中",
            BackgroundTaskState.Waiting => "等待开始",
            BackgroundTaskState.Pausing => "正在暂停",
            BackgroundTaskState.Paused => "已暂停",
            BackgroundTaskState.Cancelling => "正在取消",
            BackgroundTaskState.Cancelled => "已取消",
            BackgroundTaskState.NeedsAttention => "需要处理",
            BackgroundTaskState.Failed => "失败",
            _ => "已完成"
        });
    }

    private static string BuildLeftStatusText(BackgroundTaskInfo t)
    {
        if (t.State is BackgroundTaskState.Failed or BackgroundTaskState.NeedsAttention)
        {
            var state = StateText(t);
            return string.IsNullOrWhiteSpace(t.ErrorMessage) ? state : $"{state}：{t.ErrorMessage}";
        }
        if (t.State == BackgroundTaskState.Running)
            return string.IsNullOrWhiteSpace(t.CurrentFile) ? StateText(t) : t.CurrentFile;
        return StateText(t);
    }

    private static string BuildRightMetrics(BackgroundTaskInfo t, double pct, bool showProgress)
    {
        if (t.State == BackgroundTaskState.Completed) return "100%";
        if (t.State is BackgroundTaskState.Cancelled or BackgroundTaskState.Failed or BackgroundTaskState.NeedsAttention)
            return string.Empty;
        if (t.State == BackgroundTaskState.Waiting)
            return string.Empty;
        if (t.BytesPerSecond > 0)
        {
            var speed = FormatSpeed(t.BytesPerSecond);
            var eta = t.Remaining is { TotalSeconds: >= 1 } rem
                ? $" · 剩 {(rem.TotalMinutes >= 1 ? $"{(int)rem.TotalMinutes}m{rem.Seconds:D2}s" : $"{rem.Seconds}s")}"
                : string.Empty;
            return t.IsIndeterminate ? $"{speed}{eta}" : $"{speed} · {pct:0}%{eta}";
        }
        return showProgress && !t.IsIndeterminate ? $"{pct:0}%" : string.Empty;
    }

    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1024 * 1024) return $"{bytesPerSec / (1024 * 1024):0.#} MB/s";
        if (bytesPerSec >= 1024) return $"{bytesPerSec / 1024:0} KB/s";
        return $"{bytesPerSec:0} B/s";
    }
}
