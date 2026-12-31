using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwA.Arc.Qr;
using AwA.Arc.QrCode;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.AwAUI.Views.Dialogs;

/// <summary>
/// Status item for <see cref="AwRemoteEditDialog"/>.
/// Status values: "syncing" | "synced" | "conflict" | "error".
/// </summary>
public sealed record RemoteEditItem(
    string Id,
    string FileName,
    string RemotePath,
    string LocalPath,
    string Status,
    string? ErrorMessage = null,
    DateTime? LastSynced = null);

/// <summary>
/// Compact 617px floating file operation progress window bound to <see cref="IBackgroundTaskManager"/>.
/// </summary>
public static class AwFileOperationWindow
{
    public static long Show(IBackgroundTaskManager? taskManager)
    {
        return AwModalHost.Show(
            "文件操作",
            _ => new FileOperationContent(taskManager),
            width: 617,
            maxHeight: 620);
    }

    public static Node BuildContentForTest(IBackgroundTaskManager? taskManager)
        => new FileOperationContent(taskManager);

    private sealed class FileOperationContent : global::AwAUI.UI.Component
    {
        private readonly IBackgroundTaskManager? _taskManager;
        private Action? _tasksChangedHandler;
        private int _refreshQueued;

        public FileOperationContent(IBackgroundTaskManager? taskManager)
        {
            _taskManager = taskManager;
        }

        protected override void OnMount()
        {
            base.OnMount();
            if (_taskManager != null)
            {
                _tasksChangedHandler = QueueRefresh;
                _taskManager.TasksChanged += _tasksChangedHandler;
            }
        }

        protected override void OnUnmount()
        {
            if (_taskManager != null && _tasksChangedHandler != null)
                _taskManager.TasksChanged -= _tasksChangedHandler;
            _tasksChangedHandler = null;
            base.OnUnmount();
        }

        private void QueueRefresh()
        {
            if (Interlocked.Exchange(ref _refreshQueued, 1) != 0)
                return;
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                if (IsMounted) Invalidate();
            });
        }

        protected override Node Build()
        {
            var tasks = _taskManager?.Tasks.ToList() ?? [];
            var activeCount = tasks.Count(t => t.IsActive);
            var terminalCount = tasks.Count(t => t.IsTerminal);

            var root = new Div
            {
                Style = "display:flex;flex-direction:column;width:100%;padding:14px 16px 16px 16px;gap:10px;"
            };

            // Summary header row
            var header = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:10px;padding:0 2px;"
            };
            var summaryText = tasks.Count == 0
                ? "当前没有文件操作任务"
                : activeCount > 0
                    ? $"{activeCount} 项进行中 · 共 {tasks.Count} 项"
                    : $"全部已完成 · 共 {tasks.Count} 项";
            header.Children.Add(new Span(summaryText)
            {
                Style = "font-size:12px;color:var(--text-secondary);font-weight:500;"
            });

            if (terminalCount > 0 && _taskManager != null)
            {
                header.Children.Add(GlobalControls.Button("清除已完成", () =>
                {
                    foreach (var t in tasks.Where(x => x.IsTerminal))
                        _taskManager.RemoveTask(t.Id);
                    Invalidate();
                }, "ghost", compact: true));
            }
            root.Children.Add(header);

            if (tasks.Count == 0)
            {
                var empty = new Div
                {
                    Class = "settings-group",
                    Style = "padding:28px 16px;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:6px;"
                };
                empty.Children.Add(FluentIcon.Create(AppIcons.CheckmarkCircle, 24, ThemeStylesheet.IsDark ? "#6B7280" : "#9CA3AF"));
                empty.Children.Add(new Span("暂无进行中或最近的文件操作")
                {
                    Style = "font-size:12.5px;color:var(--text-muted);"
                });
                root.Children.Add(empty);
                return root;
            }

            var list = new Div
            {
                Style = "display:flex;flex-direction:column;gap:10px;max-height:480px;overflow-y:auto;padding:2px;"
            };
            foreach (var task in tasks)
                list.Children.Add(BuildTaskCard(task));

            root.Children.Add(list);
            return root;
        }

        private Node BuildTaskCard(BackgroundTaskInfo task)
        {
            var dark = ThemeStylesheet.IsDark;
            var pct = task.State == BackgroundTaskState.Completed
                ? 100.0
                : Math.Clamp(task.Progress <= 1.0 && task.Progress > 0 ? task.Progress * 100.0 : task.Progress, 0.0, 100.0);
            var progressValue = pct / 100.0;

            var card = new Div
            {
                Class = "settings-group",
                Style = "padding:12px 14px;display:flex;flex-direction:column;gap:8px;"
            };

            // Top row: icon tile + title/current item + percentage
            var top = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:flex-start;gap:12px;"
            };

            var (iconPath, iconColor, tileBg) = task.State switch
            {
                BackgroundTaskState.Completed => (AppIcons.CheckmarkCircle, dark ? "#7AC99A" : "#23784D", dark ? "rgba(122,201,154,0.16)" : "rgba(35,120,77,0.11)"),
                BackgroundTaskState.Failed => (AppIcons.Warning, dark ? "#FF8D94" : "#BF3B43", dark ? "rgba(255,141,148,0.16)" : "rgba(191,59,67,0.11)"),
                BackgroundTaskState.Cancelled => (AppIcons.Close, dark ? "#A4AAB5" : "#59606B", dark ? "rgba(164,170,181,0.14)" : "rgba(89,96,107,0.10)"),
                BackgroundTaskState.Paused => (AppIcons.Pause, dark ? "#EBC16A" : "#946200", dark ? "rgba(235,193,106,0.16)" : "rgba(148,98,0,0.10)"),
                _ => (ResolveKindIcon(task.Kind), dark ? "#8AB4FF" : "#2463D4", "var(--accent-medium)")
            };

            var tile = new Div
            {
                Style = $"width:38px;height:38px;min-width:38px;border-radius:10px;background:{tileBg};display:flex;align-items:center;justify-content:center;"
            };
            tile.Children.Add(FluentIcon.Create(iconPath, 19, iconColor));
            top.Children.Add(tile);

            var info = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:2px;" };
            info.Children.Add(new Span(string.IsNullOrWhiteSpace(task.Label) ? "文件操作" : task.Label)
            {
                Style = "font-size:13px;font-weight:600;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            });
            var currentText = task.State switch
            {
                BackgroundTaskState.Completed => "已完成",
                BackgroundTaskState.Failed => "操作失败",
                BackgroundTaskState.Cancelled => "已取消",
                BackgroundTaskState.Paused => "已暂停",
                BackgroundTaskState.Waiting => "排队等待中…",
                BackgroundTaskState.Pausing => "正在暂停…",
                BackgroundTaskState.Cancelling => "正在取消…",
                _ => string.IsNullOrWhiteSpace(task.CurrentFile) ? "正在准备…" : task.CurrentFile
            };
            info.Children.Add(new Span(currentText)
            {
                Style = "font-size:11.5px;color:var(--text-secondary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            });
            top.Children.Add(info);

            var pctLabel = task.IsIndeterminate && task.IsActive ? "…" : $"{pct:0}%";
            top.Children.Add(new Span(pctLabel)
            {
                Style = "font-size:16px;font-weight:600;color:var(--text-primary);font-variant-numeric:tabular-nums;flex-shrink:0;padding-top:2px;"
            });
            card.Children.Add(top);

            // Animated progress bar
            var fillColor = task.State switch
            {
                BackgroundTaskState.Completed => "var(--success)",
                BackgroundTaskState.Failed => "var(--danger)",
                BackgroundTaskState.Cancelled => "var(--text-muted)",
                BackgroundTaskState.Paused => "var(--warning)",
                _ => null
            };
            card.Children.Add(new AwAnimatedProgressBar
            {
                Value = progressValue,
                IsIndeterminate = task.IsIndeterminate && task.IsActive && task.State != BackgroundTaskState.Paused,
                Height = 6f,
                IsWarning = task.State == BackgroundTaskState.Paused,
                FillColor = fillColor
            });

            // Metrics row: transferred/total · speed · ETA
            var metrics = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:10px;font-size:11.5px;color:var(--text-muted);font-variant-numeric:tabular-nums;"
            };
            var transferText = task.TotalBytes > 0
                ? $"{FileListStatusFormatter.FormatBytes(task.BytesTransferred)} / {FileListStatusFormatter.FormatBytes(task.TotalBytes)}"
                : task.BytesTransferred > 0
                    ? FileListStatusFormatter.FormatBytes(task.BytesTransferred)
                    : task.TotalItems > 0 ? $"共 {task.TotalItems} 项" : "";
            metrics.Children.Add(new Span(transferText) { Style = "white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });

            var speedText = task.State == BackgroundTaskState.Running && task.BytesPerSecond > 0
                ? $"{FileListStatusFormatter.FormatBytes((long)task.BytesPerSecond)}/s"
                : "";
            metrics.Children.Add(new Span(speedText) { Style = "white-space:nowrap;flex-shrink:0;" });

            var etaText = task.State == BackgroundTaskState.Running && task.Remaining is { TotalSeconds: >= 1 } rem
                ? $"剩余 {FormatDuration(rem)}"
                : "";
            metrics.Children.Add(new Span(etaText) { Style = "white-space:nowrap;flex-shrink:0;text-align:right;" });
            card.Children.Add(metrics);

            // Error details when failed
            if (task.State == BackgroundTaskState.Failed && (!string.IsNullOrWhiteSpace(task.ErrorMessage) || !string.IsNullOrWhiteSpace(task.ErrorDetail)))
            {
                var errBox = new Div
                {
                    Style = $"padding:8px 10px;border-radius:7px;background:{(dark ? "rgba(255,141,148,0.10)" : "rgba(191,59,67,0.07)")};display:flex;flex-direction:column;gap:2px;"
                };
                if (!string.IsNullOrWhiteSpace(task.ErrorMessage))
                {
                    errBox.Children.Add(new Span(task.ErrorMessage)
                    {
                        Style = "font-size:12px;color:var(--danger);font-weight:500;user-select:text;word-break:break-word;"
                    });
                }
                if (!string.IsNullOrWhiteSpace(task.ErrorDetail) && task.ErrorDetail != task.ErrorMessage)
                {
                    errBox.Children.Add(new Span(task.ErrorDetail)
                    {
                        Style = "font-size:11px;font-family:var(--font-mono);color:var(--text-secondary);user-select:text;word-break:break-word;"
                    });
                }
                card.Children.Add(errBox);
            }

            // Action row
            var actions = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;padding-top:2px;"
            };
            if (_taskManager != null)
            {
                if (task.State is BackgroundTaskState.Running or BackgroundTaskState.Waiting)
                {
                    actions.Children.Add(GlobalControls.Button("暂停", () =>
                    {
                        _taskManager.PauseTask(task.Id);
                        Invalidate();
                    }, "secondary", compact: true, iconPath: AppIcons.Pause, iconSize: 12));
                }
                else if (task.State == BackgroundTaskState.Paused)
                {
                    actions.Children.Add(GlobalControls.Button("继续", () =>
                    {
                        _taskManager.ResumeTask(task.Id);
                        Invalidate();
                    }, "primary", compact: true, iconPath: AppIcons.Play, iconSize: 12));
                }

                if (task.IsActive && task.CanCancel)
                {
                    actions.Children.Add(GlobalControls.Button("取消", () =>
                    {
                        _taskManager.CancelTask(task.Id);
                        Invalidate();
                    }, "secondary", compact: true));
                }

                if (task.State == BackgroundTaskState.Failed && task.CanRetry)
                {
                    actions.Children.Add(GlobalControls.Button("重试", () =>
                    {
                        _taskManager.RetryTask(task.Id);
                        Invalidate();
                    }, "primary", compact: true, iconPath: AppIcons.Refresh, iconSize: 12));
                }

                if (task.IsTerminal)
                {
                    actions.Children.Add(GlobalControls.Button("移除", () =>
                    {
                        _taskManager.RemoveTask(task.Id);
                        Invalidate();
                    }, "ghost", compact: true));
                }
            }
            if (actions.Children.Count > 0)
                card.Children.Add(actions);

            return card;
        }

        private static string ResolveKindIcon(BackgroundTaskKind kind) => kind switch
        {
            BackgroundTaskKind.Compress => AppIcons.Compress,
            BackgroundTaskKind.Extract => AppIcons.Extract,
            BackgroundTaskKind.Delete => AppIcons.Delete,
            BackgroundTaskKind.RemoteUpload => AppIcons.CloudUpload,
            BackgroundTaskKind.RemoteDownload or BackgroundTaskKind.CloudDownload => AppIcons.CloudArrowDown,
            BackgroundTaskKind.BatchRename or BackgroundTaskKind.Rename => AppIcons.Rename,
            BackgroundTaskKind.Copy => AppIcons.Copy,
            BackgroundTaskKind.Move => AppIcons.Forward,
            BackgroundTaskKind.Create => AppIcons.NewFile,
            _ => AppIcons.TaskListSquareLtr
        };

        private static string FormatDuration(TimeSpan ts)
        {
            if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours} 小时 {ts.Minutes} 分";
            if (ts.TotalMinutes >= 1) return $"{(int)ts.TotalMinutes} 分 {ts.Seconds:D2} 秒";
            return $"{Math.Max(1, ts.Seconds)} 秒";
        }
    }
}

/// <summary>
/// Compact remote file edit sync dialog with status badge, multi-file switcher, grouped info card,
/// clickable local copy path, selectable error text, and Retry/Stop actions.
/// </summary>
public static class AwRemoteEditDialog
{
    public static long Show(
        IRemoteFileEditService edits,
        Func<string, Task>? revealLocalCopy = null)
    {
        return AwModalHost.Show(
            LocalizationText.Get("remote-edit.title"),
            _ => new LiveRemoteEditContent(edits, revealLocalCopy),
            width: 620,
            maxHeight: 720);
    }

    public static Node BuildLiveContentForTest(
        IRemoteFileEditService edits,
        Func<string, Task>? revealLocalCopy = null)
        => new LiveRemoteEditContent(edits, revealLocalCopy);

    public static long Show(
        IReadOnlyList<RemoteEditItem> items,
        Action<RemoteEditItem>? onRetry = null,
        Action<RemoteEditItem>? onStop = null,
        Action<RemoteEditItem>? onRevealLocal = null)
    {
        return AwModalHost.Show(
            "远程编辑同步",
            _ => new RemoteEditContent(items, onRetry, onStop, onRevealLocal),
            width: 560,
            maxHeight: 680);
    }

    public static Node BuildContentForTest(IReadOnlyList<RemoteEditItem> items)
        => new RemoteEditContent(items, null, null, null);

    private sealed class LiveRemoteEditContent : global::AwAUI.UI.Component
    {
        private readonly IRemoteFileEditService _edits;
        private readonly Func<string, Task> _revealLocalCopy;
        private readonly HashSet<string> _busyPaths = new(StringComparer.Ordinal);
        private string? _selectedPath;
        private int _refreshQueued;

        public LiveRemoteEditContent(IRemoteFileEditService edits, Func<string, Task>? revealLocalCopy)
        {
            _edits = edits;
            _revealLocalCopy = revealLocalCopy ?? (path =>
            {
                var launcher = App.Services?.GetService<IApplicationLauncherService>();
                return launcher != null ? launcher.RevealInFinderAsync(path) : Task.CompletedTask;
            });
        }

        protected override void OnMount()
        {
            base.OnMount();
            _edits.Changed += OnSessionsChanged;
        }

        protected override void OnUnmount()
        {
            _edits.Changed -= OnSessionsChanged;
            base.OnUnmount();
        }

        private void OnSessionsChanged()
        {
            if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                if (IsMounted) Invalidate();
            });
        }

        private async Task RunSessionActionAsync(string localPath, Func<Task> action)
        {
            if (!_busyPaths.Add(localPath)) return;
            Invalidate();
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ToastManager.Show(ex.Message, "error");
            }
            finally
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _busyPaths.Remove(localPath);
                    if (IsMounted) Invalidate();
                });
            }
        }

        protected override Node Build()
        {
            var dark = ThemeStylesheet.IsDark;
            var sessions = _edits.Sessions ?? [];
            var selected = sessions.FirstOrDefault(s => string.Equals(s.LocalPath, _selectedPath, StringComparison.Ordinal))
                ?? sessions.FirstOrDefault(s => s.State is RemoteEditState.Conflict or RemoteEditState.Failed)
                ?? sessions.FirstOrDefault();
            _selectedPath = selected?.LocalPath;

            var root = new Div { Style = "display:flex;flex-direction:column;padding:18px 20px 16px 20px;gap:14px;" };

            if (sessions.Count > 1)
            {
                var switcher = new Div
                {
                    Class = "segmented-control",
                    Style = "width:100%;display:flex;flex-direction:row;overflow-x:auto;gap:2px;"
                };
                for (var i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    var active = string.Equals(session.LocalPath, _selectedPath, StringComparison.Ordinal);
                    var dotColor = StateColor(session.State, dark);
                    var fileName = Path.GetFileName(session.LocalPath);
                    var stateLabel = LocalizationText.Get("remote-edit.state." + session.State);
                    var btn = new Div
                    {
                        Class = active ? "segment-btn active" : "segment-btn",
                        Style = "flex:1;min-width:0;max-width:240px;gap:6px;padding:0 10px;",
                        OnClick = _ =>
                        {
                            _selectedPath = session.LocalPath;
                            Invalidate();
                        }
                    };
                    btn.Children.Add(new Div
                    {
                        Style = $"width:6px;height:6px;min-width:6px;border-radius:999px;background:{dotColor};"
                    });
                    btn.Children.Add(new Span(LocalizationText.Get("remote-edit.file", fileName, stateLabel))
                    {
                        Style = "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-size:12px;"
                    });
                    switcher.Children.Add(btn);
                }
                root.Children.Add(switcher);
            }

            var state = selected?.State;
            var severity = state is RemoteEditState.Conflict or RemoteEditState.Failed ? "warning"
                : state == RemoteEditState.Synced ? "success" : "info";
            var icon = state switch
            {
                RemoteEditState.Conflict => AppIcons.DocumentSync,
                RemoteEditState.Failed => AppIcons.CloudDismiss,
                RemoteEditState.Synced => AppIcons.CheckmarkCircle,
                RemoteEditState.Stopped => AppIcons.Pause,
                _ => AppIcons.CloudUpload
            };
            var (statusColor, statusBg) = state switch
            {
                RemoteEditState.Synced => (dark ? "#7AC99A" : "#23784D", dark ? "rgba(122,201,154,0.16)" : "rgba(35,120,77,0.11)"),
                RemoteEditState.Conflict => (dark ? "#EBC16A" : "#946200", dark ? "rgba(235,193,106,0.16)" : "rgba(148,98,0,0.11)"),
                RemoteEditState.Failed => (dark ? "#FF8D94" : "#BF3B43", dark ? "rgba(255,141,148,0.16)" : "rgba(191,59,67,0.11)"),
                RemoteEditState.Stopped => (dark ? "#A4AAB5" : "#59606B", dark ? "rgba(164,170,181,0.14)" : "rgba(89,96,107,0.10)"),
                _ => (dark ? "#65ADFF" : "#007AFF", dark ? "rgba(101,173,255,0.16)" : "rgba(0,122,255,0.10)")
            };
            var headingKey = state switch
            {
                RemoteEditState.Conflict => "remote-edit.heading.conflict",
                RemoteEditState.Failed => "remote-edit.heading.failed",
                null => "remote-edit.empty",
                _ => "remote-edit.state." + state
            };

            var hero = new Div
            {
                Style = "display:flex;flex-direction:column;align-items:center;text-align:center;gap:8px;padding:4px 0 2px 0;"
            };
            var badge = new Div
            {
                Class = $"dialog-status-surface {severity}",
                Style = $"width:54px;height:54px;border-radius:14px;background:{statusBg};display:flex;align-items:center;justify-content:center;"
            };
            badge.Children.Add(FluentIcon.Create(icon, 26, statusColor));
            hero.Children.Add(badge);
            hero.Children.Add(new Span(LocalizationText.Get(headingKey))
            {
                Style = "font-size:15px;font-weight:600;color:var(--text-primary);"
            });
            if (state != null)
            {
                hero.Children.Add(new Span(LocalizationText.Get("remote-edit.description." + state))
                {
                    Style = "font-size:12px;color:var(--text-secondary);line-height:1.45;max-width:440px;"
                });
            }
            root.Children.Add(hero);

            if (selected is { } current)
            {
                var fileName = Path.GetFileName(current.LocalPath);
                var isBusy = _busyPaths.Contains(current.LocalPath);
                var group = new Div { Class = "settings-group" };

                var fileRow = new Div
                {
                    Class = "settings-row",
                    Style = "min-height:42px;padding:8px 14px;border-bottom:1px solid var(--dialog-divider);"
                };
                fileRow.Children.Add(new Span(fileName)
                {
                    Style = "font-size:13px;font-weight:600;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                fileRow.Children.Add(new Span(LocalizationText.Get("remote-edit.remote-location", current.RemotePath))
                {
                    Style = "flex:1;font-size:12px;font-family:var(--font-mono);color:var(--text-secondary);text-align:right;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;user-select:text;"
                });
                group.Children.Add(fileRow);

                if (current.State == RemoteEditState.Failed)
                {
                    var errRow = new Div
                    {
                        Class = "settings-row",
                        Style = "min-height:38px;padding:8px 14px;align-items:flex-start;gap:12px;border-bottom:1px solid var(--dialog-divider);"
                    };
                    errRow.Children.Add(new Span(LocalizationText.Get("remote-edit.failure-reason"))
                    {
                        Style = "width:92px;flex-shrink:0;font-size:12px;color:var(--danger);padding-top:1px;"
                    });
                    var errCol = new Div { Style = "flex:1;display:flex;flex-direction:column;gap:4px;min-width:0;" };
                    errCol.Children.Add(new Span(LocalizationText.Get("remote-edit.error." + current.FailureReason))
                    {
                        Style = "font-size:12.5px;font-weight:600;color:var(--text-primary);line-height:1.4;"
                    });
                    if (!string.IsNullOrWhiteSpace(current.Error))
                    {
                        errCol.Children.Add(new Span(current.Error)
                        {
                            Style = "font-size:11.5px;font-family:var(--font-mono);color:var(--text-secondary);line-height:1.45;word-break:break-word;white-space:pre-wrap;user-select:text;"
                        });
                    }
                    errRow.Children.Add(errCol);
                    group.Children.Add(errRow);
                }

                var localRow = new Div { Class = "settings-row", Style = "min-height:38px;padding:5px 10px 5px 14px;" };
                localRow.Children.Add(new Span(LocalizationText.Get("remote-edit.local-copy"))
                {
                    Style = "width:92px;flex-shrink:0;font-size:12px;color:var(--text-muted);"
                });
                var revealBtn = new Div
                {
                    Class = "btn ghost compact dialog-location",
                    Style = "flex:1;min-width:0;justify-content:flex-end;gap:6px;padding:0 6px;height:28px;",
                    OnClick = e => { _ = RevealSafelyAsync(current.LocalPath); }
                };
                revealBtn.Attributes["title"] = current.LocalPath;
                revealBtn.Children.Add(new Span(current.LocalPath)
                {
                    Style = "font-size:12px;font-family:var(--font-mono);color:var(--text-secondary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;min-width:0;"
                });
                revealBtn.Children.Add(FluentIcon.Create(AppIcons.ChevronRight, 12, dark ? "#A4AAB5" : "#59606B"));
                localRow.Children.Add(revealBtn);
                group.Children.Add(localRow);
                root.Children.Add(group);

                if (current.State == RemoteEditState.Conflict)
                {
                    root.Children.Add(new Span(LocalizationText.Get("remote-edit.replace-note"))
                    {
                        Style = "font-size:12px;color:var(--text-secondary);line-height:1.45;"
                    });
                }

                var actionBtns = new List<Node>();
                if (current.State == RemoteEditState.Conflict)
                {
                    actionBtns.Add(GlobalControls.Button(
                        LocalizationText.Get("remote-edit.overwrite"),
                        () => _ = RunSessionActionAsync(current.LocalPath, async () =>
                        {
                            var confirmed = await AwCoreDialogs.ConfirmAsync(
                                LocalizationText.Get("remote-edit.overwrite"),
                                LocalizationText.Get("remote-edit.confirm-overwrite"),
                                LocalizationText.Get("remote-edit.overwrite")).ConfigureAwait(false);
                            if (confirmed)
                                await _edits.ResolveConflictAsync(current.LocalPath, overwriteRemote: true).ConfigureAwait(false);
                        }),
                        "secondary",
                        compact: true,
                        enabled: !isBusy));
                    actionBtns.Add(GlobalControls.Button(
                        LocalizationText.Get("remote-edit.keep-local"),
                        () => _ = RunSessionActionAsync(current.LocalPath, () =>
                        {
                            _edits.StopWatching(current.LocalPath);
                            return Task.CompletedTask;
                        }),
                        "primary",
                        compact: true,
                        enabled: !isBusy));
                }
                else
                {
                    if (current.State != RemoteEditState.Stopped)
                    {
                        actionBtns.Add(GlobalControls.Button(
                            LocalizationText.Get("remote-edit.stop"),
                            () => _edits.StopWatching(current.LocalPath),
                            "ghost",
                            compact: true,
                            enabled: true));
                    }
                    if (current.State == RemoteEditState.Failed)
                    {
                        actionBtns.Add(GlobalControls.Button(
                            LocalizationText.Get("remote-edit.reconnect"),
                            () => _ = RunSessionActionAsync(current.LocalPath, () => _edits.ReconnectAsync(current.LocalPath)),
                            "secondary",
                            compact: true,
                            enabled: !isBusy));
                    }
                    if (current.State is RemoteEditState.Failed or RemoteEditState.Pending or RemoteEditState.Stopped)
                    {
                        actionBtns.Add(GlobalControls.Button(
                            LocalizationText.Get("remote-edit.retry"),
                            () => _ = RunSessionActionAsync(current.LocalPath, () => _edits.RetryAsync(current.LocalPath)),
                            "primary",
                            compact: true,
                            enabled: !isBusy));
                    }
                }

                if (actionBtns.Count > 0)
                {
                    var footer = new Div
                    {
                        Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;padding-top:8px;border-top:1px solid var(--dialog-divider);flex-wrap:wrap;"
                    };
                    foreach (var btn in actionBtns) footer.Children.Add(btn);
                    root.Children.Add(footer);
                }
            }

            return root;
        }

        private async Task RevealSafelyAsync(string localPath)
        {
            try { await _revealLocalCopy(localPath).ConfigureAwait(false); }
            catch (Exception ex) { ToastManager.Show(ex.Message, "error"); }
        }

        private static string StateColor(RemoteEditState state, bool dark) => state switch
        {
            RemoteEditState.Synced => dark ? "#7AC99A" : "#23784D",
            RemoteEditState.Conflict => dark ? "#EBC16A" : "#946200",
            RemoteEditState.Failed => dark ? "#FF8D94" : "#BF3B43",
            RemoteEditState.Stopped => dark ? "#A4AAB5" : "#59606B",
            _ => dark ? "#65ADFF" : "#007AFF"
        };
    }

    private sealed class RemoteEditContent : global::AwAUI.UI.Component
    {
        private readonly IReadOnlyList<RemoteEditItem> _items;
        private readonly Action<RemoteEditItem>? _onRetry;
        private readonly Action<RemoteEditItem>? _onStop;
        private readonly Action<RemoteEditItem>? _onRevealLocal;
        private int _selectedIndex;

        public RemoteEditContent(
            IReadOnlyList<RemoteEditItem> items,
            Action<RemoteEditItem>? onRetry,
            Action<RemoteEditItem>? onStop,
            Action<RemoteEditItem>? onRevealLocal)
        {
            _items = items ?? [];
            _onRetry = onRetry;
            _onStop = onStop;
            _onRevealLocal = onRevealLocal;
            // Prioritize conflict/error on initial open
            var preferred = -1;
            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i].Status is "conflict" or "error")
                {
                    preferred = i;
                    break;
                }
            }
            _selectedIndex = preferred >= 0 ? preferred : 0;
        }

        protected override Node Build()
        {
            var dark = ThemeStylesheet.IsDark;
            var root = new Div
            {
                Style = "display:flex;flex-direction:column;padding:18px 20px 16px 20px;gap:14px;"
            };

            if (_items.Count == 0)
            {
                root.Children.Add(new Div
                {
                    Class = "settings-group",
                    Style = "padding:24px;text-align:center;",
                    Children = { new Span("当前没有正在同步的远程编辑文件") { Style = "font-size:12.5px;color:var(--text-muted);" } }
                });
                return root;
            }

            if (_selectedIndex < 0 || _selectedIndex >= _items.Count)
                _selectedIndex = 0;
            var current = _items[_selectedIndex];

            // Multi-file switcher when items.Count > 1
            if (_items.Count > 1)
            {
                var switcher = new Div
                {
                    Class = "segmented-control",
                    Style = "width:100%;display:flex;flex-direction:row;overflow-x:auto;gap:2px;"
                };
                for (var i = 0; i < _items.Count; i++)
                {
                    var idx = i;
                    var item = _items[idx];
                    var active = idx == _selectedIndex;
                    var dotColor = StatusColor(item.Status, dark);
                    var btn = new Div
                    {
                        Class = active ? "segment-btn active" : "segment-btn",
                        Style = "flex:1;min-width:0;max-width:220px;gap:6px;padding:0 10px;",
                        OnClick = _ =>
                        {
                            _selectedIndex = idx;
                            Invalidate();
                        }
                    };
                    btn.Children.Add(new Div
                    {
                        Style = $"width:6px;height:6px;min-width:6px;border-radius:999px;background:{dotColor};"
                    });
                    btn.Children.Add(new Span(item.FileName)
                    {
                        Style = "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-size:12px;"
                    });
                    btn.Attributes["title"] = $"{item.FileName} · {StatusLabel(item.Status)}";
                    switcher.Children.Add(btn);
                }
                root.Children.Add(switcher);
            }

            // Centered status hero using dialog-status-* color semantics
            var (statusIcon, statusColor, statusBg, statusHeading, statusDesc) = current.Status switch
            {
                "synced" => (
                    AppIcons.CheckmarkCircle,
                    dark ? "#7AC99A" : "#23784D",
                    dark ? "rgba(122,201,154,0.16)" : "rgba(35,120,77,0.11)",
                    "已同步到远程",
                    "本地更改已成功上传至远程服务器。"),
                "conflict" => (
                    AppIcons.DocumentSync,
                    dark ? "#EBC16A" : "#946200",
                    dark ? "rgba(235,193,106,0.16)" : "rgba(148,98,0,0.11)",
                    "检测到版本冲突",
                    "远程文件在编辑期间被修改，请确认后续处理方式。"),
                "error" => (
                    AppIcons.CloudDismiss,
                    dark ? "#FF8D94" : "#BF3B43",
                    dark ? "rgba(255,141,148,0.16)" : "rgba(191,59,67,0.11)",
                    "同步失败",
                    "未能将本地更改同步至远程服务器，可重试或查看本地副本。"),
                "stopped" => (
                    AppIcons.Pause,
                    dark ? "#A4AAB5" : "#59606B",
                    dark ? "rgba(164,170,181,0.14)" : "rgba(89,96,107,0.10)",
                    "同步已停止",
                    "远程文件的自动同步已暂停，可重试或查看本地副本。"),
                _ => (
                    AppIcons.CloudUpload,
                    dark ? "#65ADFF" : "#007AFF",
                    dark ? "rgba(101,173,255,0.16)" : "rgba(0,122,255,0.10)",
                    "正在同步…",
                    "正在将本地更改上传到远程服务器。")
            };

            var hero = new Div
            {
                Style = "display:flex;flex-direction:column;align-items:center;text-align:center;gap:8px;padding:4px 0 2px 0;"
            };
            var badge = new Div
            {
                Class = $"dialog-status-surface {current.Status}",
                Style = $"width:54px;height:54px;border-radius:14px;background:{statusBg};display:flex;align-items:center;justify-content:center;"
            };
            badge.Children.Add(FluentIcon.Create(statusIcon, 26, statusColor));
            hero.Children.Add(badge);
            hero.Children.Add(new Span(statusHeading)
            {
                Style = "font-size:15px;font-weight:600;color:var(--text-primary);"
            });
            hero.Children.Add(new Span(statusDesc)
            {
                Style = "font-size:12px;color:var(--text-secondary);line-height:1.45;max-width:420px;"
            });
            root.Children.Add(hero);

            // Single grouped info card
            var group = new Div { Class = "settings-group" };

            // File name header row
            var fileRow = new Div
            {
                Class = "settings-row",
                Style = "min-height:42px;padding:8px 14px;border-bottom:1px solid var(--dialog-divider);"
            };
            fileRow.Children.Add(new Span("文件") { Style = "width:88px;flex-shrink:0;font-size:12px;color:var(--text-muted);" });
            fileRow.Children.Add(new Span(current.FileName)
            {
                Style = "flex:1;font-size:12.5px;font-weight:600;color:var(--text-primary);text-align:right;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            group.Children.Add(fileRow);

            // Remote path row
            var hasSynced = current.LastSynced.HasValue;
            var hasError = !string.IsNullOrWhiteSpace(current.ErrorMessage);
            var remoteRow = new Div
            {
                Class = "settings-row",
                Style = "min-height:38px;padding:7px 14px;border-bottom:1px solid var(--dialog-divider);"
            };
            remoteRow.Children.Add(new Span("远程路径") { Style = "width:88px;flex-shrink:0;font-size:12px;color:var(--text-muted);" });
            var remoteVal = new Span(current.RemotePath)
            {
                Style = "flex:1;font-size:12px;font-family:var(--font-mono);color:var(--text-secondary);text-align:right;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;user-select:text;"
            };
            remoteVal.Attributes["title"] = current.RemotePath;
            remoteRow.Children.Add(remoteVal);
            group.Children.Add(remoteRow);

            // Clickable local path button
            var localRow = new Div
            {
                Class = "settings-row",
                Style = $"min-height:38px;padding:5px 10px 5px 14px;{((hasSynced || hasError) ? "border-bottom:1px solid var(--dialog-divider);" : "")}"
            };
            localRow.Children.Add(new Span("本地副本") { Style = "width:88px;flex-shrink:0;font-size:12px;color:var(--text-muted);" });
            var revealBtn = new Div
            {
                Class = "btn ghost compact dialog-location",
                Style = "flex:1;min-width:0;justify-content:flex-end;gap:6px;padding:0 6px;height:28px;",
                OnClick = _ => RevealLocal(current)
            };
            revealBtn.Attributes["title"] = $"在访达中显示：{current.LocalPath}";
            revealBtn.Children.Add(new Span(current.LocalPath)
            {
                Style = "font-size:12px;font-family:var(--font-mono);color:var(--text-secondary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;min-width:0;"
            });
            revealBtn.Children.Add(FluentIcon.Create(AppIcons.ChevronRight, 12, dark ? "#A4AAB5" : "#59606B"));
            localRow.Children.Add(revealBtn);
            group.Children.Add(localRow);

            // Last synced row
            if (current.LastSynced is { } syncedAt)
            {
                var syncRow = new Div
                {
                    Class = "settings-row",
                    Style = $"min-height:36px;padding:7px 14px;{(hasError ? "border-bottom:1px solid var(--dialog-divider);" : "")}"
                };
                syncRow.Children.Add(new Span("上次同步") { Style = "width:88px;flex-shrink:0;font-size:12px;color:var(--text-muted);" });
                syncRow.Children.Add(new Span(syncedAt.ToString("yyyy-MM-dd HH:mm:ss"))
                {
                    Style = "flex:1;font-size:12px;color:var(--text-secondary);text-align:right;font-variant-numeric:tabular-nums;"
                });
                group.Children.Add(syncRow);
            }

            // Selectable error details row
            if (hasError)
            {
                var errRow = new Div
                {
                    Class = "settings-row",
                    Style = "min-height:38px;padding:8px 14px;align-items:flex-start;gap:12px;"
                };
                errRow.Children.Add(new Span("错误详情") { Style = "width:88px;flex-shrink:0;font-size:12px;color:var(--danger);padding-top:1px;" });
                errRow.Children.Add(new Span(current.ErrorMessage!)
                {
                    Style = "flex:1;font-size:11.5px;font-family:var(--font-mono);color:var(--text-secondary);text-align:left;line-height:1.45;word-break:break-word;white-space:pre-wrap;user-select:text;"
                });
                group.Children.Add(errRow);
            }

            root.Children.Add(group);

            // Footer: Stop & Retry (Retry disables only when CURRENT item is syncing)
            var footer = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;padding-top:6px;border-top:1px solid var(--dialog-divider);"
            };
            footer.Children.Add(GlobalControls.Button("停止同步", () =>
            {
                _onStop?.Invoke(current);
                if (_onStop == null)
                    ToastManager.Show($"已停止同步 {current.FileName}", "info");
            }, "secondary", compact: true));

            var isSyncing = string.Equals(current.Status, "syncing", StringComparison.OrdinalIgnoreCase);
            footer.Children.Add(GlobalControls.Button(isSyncing ? "同步中…" : "重试同步", () =>
            {
                if (isSyncing) return;
                _onRetry?.Invoke(current);
                if (_onRetry == null)
                    ToastManager.Show($"正在重试同步 {current.FileName}…", "info");
            }, "primary", compact: true, enabled: !isSyncing));

            root.Children.Add(footer);
            return root;
        }

        private void RevealLocal(RemoteEditItem item)
        {
            if (_onRevealLocal != null)
            {
                _onRevealLocal(item);
                return;
            }
            var launcher = App.Services?.GetService<IApplicationLauncherService>();
            if (launcher != null)
            {
                var task = launcher.RevealInFinderAsync(item.LocalPath);
                GC.KeepAlive(task);
                return;
            }
            ToastManager.Show(item.LocalPath, "info");
        }

        private static string StatusColor(string status, bool dark) => status switch
        {
            "synced" => dark ? "#7AC99A" : "#23784D",
            "conflict" => dark ? "#EBC16A" : "#946200",
            "error" => dark ? "#FF8D94" : "#BF3B43",
            "stopped" => dark ? "#A4AAB5" : "#59606B",
            _ => dark ? "#65ADFF" : "#007AFF"
        };

        private static string StatusLabel(string status) => status switch
        {
            "synced" => "已同步",
            "conflict" => "冲突",
            "error" => "失败",
            "stopped" => "已停止",
            _ => "同步中"
        };
    }
}

/// <summary>
/// Live LocalSend receiving dialog that starts listening via <see cref="ILocalSendService"/>,
/// shows copyable local IP:port and device alias, lists incoming transfers with Accept/Decline,
/// and stops listening cleanly on close/unmount.
/// </summary>
public static class AwLocalSendListeningDialog
{
    public static long Show(ILocalSendService? service = null, int port = 53317, string? deviceAlias = null)
    {
        return AwModalHost.Show(
            "LocalSend 接收",
            _ => new LocalSendListeningContent(service, port, deviceAlias),
            width: 440,
            maxHeight: 660,
            subtitle: "关闭即停止监听");
    }

    private sealed class IncomingTransferEntry
    {
        public required LocalSendIncomingRequest Request { get; init; }
        public required TaskCompletionSource<LocalSendReceiveDecision> Decision { get; init; }
    }

    private sealed class LocalSendListeningContent : global::AwAUI.UI.Component
    {
        private readonly ILocalSendService? _service;
        private readonly int _initialPort;
        private readonly string _alias;
        private readonly List<IncomingTransferEntry> _incoming = [];
        private CancellationTokenSource? _cts;
        private Func<LocalSendIncomingRequest, CancellationToken, Task<LocalSendReceiveDecision>>? _previousConfirmCallback;
        private int _activePort;
        private string _localIp = "127.0.0.1";
        private string _status = "正在启动接收服务…";
        private bool _isListening;
        private string? _error;

        public LocalSendListeningContent(ILocalSendService? service, int port, string? deviceAlias)
        {
            _service = service;
            _initialPort = port > 0 ? port : 53317;
            _activePort = _initialPort;
            _alias = !string.IsNullOrWhiteSpace(deviceAlias)
                ? deviceAlias!
                : !string.IsNullOrWhiteSpace(service?.Alias)
                    ? service!.Alias
                    : Environment.MachineName;
        }

        protected override void OnMount()
        {
            base.OnMount();
            _cts = new CancellationTokenSource();
            StartListeningBackground(_cts.Token);
        }

        protected override void OnUnmount()
        {
            var cts = _cts;
            _cts = null;
            cts?.Cancel();
            cts?.Dispose();

            // Decline any pending incoming transfers
            foreach (var entry in _incoming)
                entry.Decision.TrySetResult(new LocalSendReceiveDecision(false, entry.Request.DefaultDirectory));
            _incoming.Clear();

            if (_service != null)
            {
                _service.ConfirmReceiveAsync = _previousConfirmCallback;
                var stopTask = _service.StopReceivingAsync();
                GC.KeepAlive(stopTask);
            }
            base.OnUnmount();
        }

        private void StartListeningBackground(CancellationToken ct)
        {
            Task.Run(async () =>
            {
                try
                {
                    var ip = ResolveLocalIpv4Address();
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsMounted || ct.IsCancellationRequested) return;
                        _localIp = ip;
                        Invalidate();
                    });

                    if (_service != null)
                    {
                        _previousConfirmCallback = _service.ConfirmReceiveAsync;
                        _service.ConfirmReceiveAsync = (req, reqCt) => EnqueueIncomingAsync(req, reqCt);
                        await _service.StartReceivingAsync(ct).ConfigureAwait(false);
                        if (ct.IsCancellationRequested) return;
                        var boundPort = _service.ListeningPort > 0 ? _service.ListeningPort : _initialPort;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!IsMounted || ct.IsCancellationRequested) return;
                            _activePort = boundPort;
                            _isListening = true;
                            _status = "等待局域网设备发送文件…";
                            _error = null;
                            Invalidate();
                        });
                    }
                    else
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!IsMounted || ct.IsCancellationRequested) return;
                            _activePort = _initialPort;
                            _isListening = true;
                            _status = "等待局域网设备发送文件…（当前未挂载 LocalSend 服务）";
                            Invalidate();
                        });
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsMounted || ct.IsCancellationRequested) return;
                        _isListening = false;
                        _error = _service?.LastError ?? ex.Message;
                        _status = "接收服务启动失败";
                        Invalidate();
                    });
                }
            }, ct);
        }

        private Task<LocalSendReceiveDecision> EnqueueIncomingAsync(LocalSendIncomingRequest request, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<LocalSendReceiveDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entry = new IncomingTransferEntry { Request = request, Decision = tcs };
            var reg = ct.Register(() => tcs.TrySetResult(new LocalSendReceiveDecision(false, request.DefaultDirectory)));
            tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);

            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted)
                {
                    tcs.TrySetResult(new LocalSendReceiveDecision(false, request.DefaultDirectory));
                    return;
                }
                _incoming.Add(entry);
                Invalidate();
            });
            return tcs.Task;
        }

        private void RespondIncoming(IncomingTransferEntry entry, bool accept)
        {
            var ids = accept ? entry.Request.Files.Select(f => f.Id).ToArray() : null;
            var dir = !string.IsNullOrWhiteSpace(_service?.ReceiveDirectory)
                ? _service!.ReceiveDirectory
                : entry.Request.DefaultDirectory;
            entry.Decision.TrySetResult(new LocalSendReceiveDecision(accept, dir, ids));
            _incoming.Remove(entry);
            ToastManager.Show(accept ? $"已接收来自 {entry.Request.Alias} 的传输" : $"已拒绝来自 {entry.Request.Alias} 的传输", accept ? "success" : "info");
            Invalidate();
        }

        protected override Node Build()
        {
            var endpoint = $"{_localIp}:{_activePort}";
            var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:12px;align-items:center;" };

            // QR code card
            var qrCard = new Div
            {
                Style = "padding:12px;border-radius:12px;background:#FFFFFF;box-shadow:var(--shadow-settings);display:flex;flex-direction:column;align-items:center;gap:6px;"
            };
            qrCard.Children.Add(new QrCode
            {
                Value = $"localsend://{endpoint}",
                Size = 136f,
                QuietZoneModules = 2,
                ErrorCorrectionLevel = QrErrorCorrectionLevel.Medium
            });
            qrCard.Children.Add(new Span(_isListening ? "扫码或手动输入地址发送" : _status)
            {
                Style = "font-size:11px;color:#6B7280;"
            });
            root.Children.Add(qrCard);

            // Device info group
            var infoGroup = new Div { Class = "settings-group", Style = "width:100%;" };
            infoGroup.Children.Add(StaticInfoRow("设备名称", _alias, divider: true));
            infoGroup.Children.Add(StaticInfoRow("监听地址", endpoint, divider: true, mono: true));
            infoGroup.Children.Add(StaticInfoRow("状态", _isListening ? "正在监听" : (_error != null ? "启动失败" : "启动中…"), divider: false));
            root.Children.Add(infoGroup);

            if (!string.IsNullOrWhiteSpace(_error))
            {
                root.Children.Add(new Span(_error)
                {
                    Style = "width:100%;font-size:12px;color:var(--danger);word-break:break-word;user-select:text;"
                });
            }

            // Copy address button row
            var copyRow = new Div { Style = "width:100%;display:flex;flex-direction:row;justify-content:flex-end;gap:8px;" };
            copyRow.Children.Add(GlobalControls.Button("复制地址", () =>
            {
                var clip = App.Services?.GetService<IClipboardService>();
                if (clip != null)
                {
                    var task = clip.CopyTextAsync(endpoint);
                    GC.KeepAlive(task);
                }
                ToastManager.Show($"已复制 {endpoint}", "success");
            }, "secondary", compact: true, iconPath: AppIcons.Copy, iconSize: 13));
            root.Children.Add(copyRow);

            // Incoming transfer requests
            if (_incoming.Count > 0)
            {
                var incomingWrap = new Div { Style = "width:100%;display:flex;flex-direction:column;gap:8px;" };
                incomingWrap.Children.Add(new Span($"待确认接收 ({_incoming.Count})")
                {
                    Style = "font-size:12px;font-weight:600;color:var(--text-primary);padding:0 2px;"
                });
                foreach (var entry in _incoming)
                {
                    var captured = entry;
                    var totalSize = captured.Request.Files.Sum(f => Math.Max(0, f.Size));
                    var card = new Div
                    {
                        Class = "settings-group",
                        Style = "padding:10px 12px;display:flex;flex-direction:column;gap:8px;"
                    };
                    var meta = new Div { Style = "display:flex;flex-direction:column;gap:2px;" };
                    meta.Children.Add(new Span($"来自 {captured.Request.Alias}")
                    {
                        Style = "font-size:12.5px;font-weight:600;color:var(--text-primary);"
                    });
                    meta.Children.Add(new Span($"{captured.Request.Files.Count} 个文件 · {FileListStatusFormatter.FormatBytes(totalSize)}")
                    {
                        Style = "font-size:11.5px;color:var(--text-muted);"
                    });
                    card.Children.Add(meta);

                    var btns = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;" };
                    btns.Children.Add(GlobalControls.Button("拒绝", () => RespondIncoming(captured, false), "secondary", compact: true));
                    btns.Children.Add(GlobalControls.Button("接收", () => RespondIncoming(captured, true), "primary", compact: true));
                    card.Children.Add(btns);
                    incomingWrap.Children.Add(card);
                }
                root.Children.Add(incomingWrap);
            }

            return root;
        }

        private static Div StaticInfoRow(string label, string value, bool divider, bool mono = false)
        {
            var row = new Div
            {
                Class = "settings-row",
                Style = $"min-height:36px;padding:6px 14px;{(divider ? "border-bottom:1px solid var(--dialog-divider);" : "")}"
            };
            row.Children.Add(new Span(label) { Style = "font-size:12px;color:var(--text-muted);flex-shrink:0;" });
            row.Children.Add(new Span(value)
            {
                Style = $"font-size:12px;color:var(--text-primary);text-align:right;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;user-select:text;{(mono ? "font-family:var(--font-mono);" : "")}"
            });
            return row;
        }

        private static string ResolveLocalIpv4Address()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                            return ua.Address.ToString();
                    }
                }
            }
            catch { }
            return "127.0.0.1";
        }
    }
}

/// <summary>
/// Compact PIN prompt dialog for LocalSend PIN-protected transfers.
/// </summary>
public static class AwLocalSendPinDialog
{
    public static async Task<string?> PromptPinAsync(string senderName, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return null;
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var draft = "";
        long id = 0;

        static string Limit(string? value)
        {
            if (value == null) return "";
            if (value.Length <= 12) return value;
            return value[..(char.IsHighSurrogate(value[11]) ? 11 : 12)];
        }

        void Submit()
        {
            if (tcs.TrySetResult(draft.Trim()))
                AwModalHost.Close(id);
        }

        void Cancel()
        {
            if (tcs.TrySetResult(null))
                AwModalHost.Close(id);
        }

        id = AwModalHost.Show(
            string.IsNullOrWhiteSpace(senderName) ? LocalizationText.Get("ui.500") : "输入 PIN 码",
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:10px;" };
                if (!string.IsNullOrWhiteSpace(senderName))
                    root.Children.Add(new Span(senderName)
                    {
                        Style = "font-size:12.5px;color:var(--text-secondary);"
                    });

                var group = new Div { Class = "settings-group" };
                var row = new Div { Class = "settings-row", Style = "min-height:38px;padding:5px 14px;" };
                row.Children.Add(new global::AwAUI.UI.Input
                {
                    Value = draft,
                    InputType = "text",
                    Attributes = { ["aria-label"] = LocalizationText.Get("ui.500") },
                    Placeholder = LocalizationText.Get("ui.501"),
                    IsSensitive = true,
                    Style = "flex:1;height:28px;padding:0 4px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:13px;font-family:var(--font-mono);letter-spacing:2px;caret-color:var(--input-caret);",
                    OnInput = e =>
                    {
                        draft = Limit(e.Value);
                        if (e.Target is InputElement input && input.Value.Length > draft.Length)
                            input.ReplaceRange(0, input.Value.Length, draft, false);
                    },
                    OnSubmit = e =>
                    {
                        draft = Limit(e.Value);
                        Submit();
                    }
                });
                group.Children.Add(row);
                root.Children.Add(group);

                var footer = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;padding-top:4px;" };
                footer.Children.Add(GlobalControls.Button(LocalizationText.Get("ui.094"), Cancel, "secondary", compact: true));
                footer.Children.Add(GlobalControls.Button(LocalizationText.Get("ui.502"), Submit, "primary", compact: true));
                root.Children.Add(footer);
                return root;
            },
            width: 360,
            onDismiss: () => tcs.TrySetResult(null),
            onEnterConfirm: Submit);

        using var registration = cancellationToken.Register(Cancel);
        return await tcs.Task.ConfigureAwait(false);
    }
}

/// <summary>
/// Compact dialog to add a Git repository directory with inline `.git` validation.
/// </summary>
public static class AwGitAddRepositoryDialog
{
    public static Task<string?> ShowAsync(Func<string, bool>? validator = null)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id = 0;

        void Finish(string? path)
        {
            if (tcs.TrySetResult(path))
                AwModalHost.Close(id);
        }

        var content = new GitAddRepositoryContent(validator, Finish, () => Finish(null));
        id = AwModalHost.Show(
            "添加 Git 仓库",
            _ => content,
            width: 480,
            onDismiss: () => tcs.TrySetResult(null),
            onEnterConfirm: content.TryConfirm);

        return tcs.Task;
    }

    private sealed class GitAddRepositoryContent : global::AwAUI.UI.Component
    {
        private readonly Func<string, bool>? _validator;
        private readonly Action<string> _onConfirm;
        private readonly Action _onCancel;
        private string _path = "";
        private string? _error;

        public GitAddRepositoryContent(Func<string, bool>? validator, Action<string> onConfirm, Action onCancel)
        {
            _validator = validator;
            _onConfirm = onConfirm;
            _onCancel = onCancel;
        }

        public void TryConfirm()
        {
            var trimmed = (_path ?? "").Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                _error = "请输入 Git 仓库文件夹路径。";
                Invalidate();
                return;
            }

            bool valid;
            try
            {
                valid = _validator != null
                    ? _validator(trimmed)
                    : HasGitMarker(trimmed);
            }
            catch
            {
                valid = false;
            }

            if (!valid)
            {
                _error = "该文件夹不是有效的 Git 仓库（未找到 .git 目录或文件）。";
                Invalidate();
                return;
            }

            _error = null;
            _onConfirm(trimmed);
        }

        private static bool HasGitMarker(string folder)
        {
            if (!Directory.Exists(folder))
                return false;
            var gitPath = Path.Combine(folder, ".git");
            return Directory.Exists(gitPath) || File.Exists(gitPath);
        }

        protected override Node Build()
        {
            var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:10px;" };
            root.Children.Add(new Span("输入包含 .git 的本地仓库根目录路径。")
            {
                Style = "font-size:12.5px;color:var(--text-secondary);"
            });

            var group = new Div { Class = "settings-group" };
            var row = new Div { Class = "settings-row", Style = "min-height:40px;padding:6px 14px;gap:10px;" };
            row.Children.Add(FluentIcon.Create(AppIcons.GitBranch, 15, ThemeStylesheet.IsDark ? "#A4AAB5" : "#59606B"));
            row.Children.Add(new global::AwAUI.UI.Input
            {
                Value = _path,
                Placeholder = "/Users/you/Projects/my-repo",
                Style = "flex:1;height:28px;padding:0 4px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12.5px;font-family:var(--font-mono);caret-color:var(--input-caret);",
                OnInput = e =>
                {
                    _path = e.Value ?? "";
                    if (_error != null)
                    {
                        _error = null;
                        Invalidate();
                    }
                },
                OnSubmit = e =>
                {
                    _path = e.Value ?? _path;
                    TryConfirm();
                }
            });
            group.Children.Add(row);
            root.Children.Add(group);

            if (!string.IsNullOrEmpty(_error))
            {
                root.Children.Add(new Span(_error)
                {
                    Style = "font-size:12px;color:var(--danger);padding:0 4px;line-height:1.4;"
                });
            }

            var footer = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;padding-top:4px;" };
            footer.Children.Add(GlobalControls.Button("取消", _onCancel, "secondary", compact: true));
            footer.Children.Add(GlobalControls.Button("添加仓库", TryConfirm, "primary", compact: true));
            root.Children.Add(footer);
            return root;
        }
    }
}

/// <summary>
/// Compact macOS styled consent, privacy policy, and database optimization dialogs.
/// </summary>
public static class AwConsentDialogs
{
    public static Task<bool> ShowCopilotPrivacyConsentAsync(string providerName, string endpoint)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id = 0;

        void Finish(bool allowed)
        {
            if (tcs.TrySetResult(allowed))
                AwModalHost.Close(id);
        }

        id = AwModalHost.Show(
            "允许向 AI 发送文件信息",
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:12px;" };

                var info = new Div { Class = "settings-group" };
                info.Children.Add(CompactRow("接收服务", string.IsNullOrWhiteSpace(providerName) ? "AI 服务" : providerName, divider: true));
                info.Children.Add(CompactRow("接口地址", string.IsNullOrWhiteSpace(endpoint) ? "—" : endpoint, divider: false, mono: true));
                root.Children.Add(info);

                root.Children.Add(new Span("发送对话会把你输入的文字、当前路径、选中文件名称、附件路径及工具返回的搜索结果等信息发送给此服务，用于回答和执行请求。文件正文仍需单独确认。此授权可在设置中随时撤回。")
                {
                    Style = "font-size:12px;color:var(--text-secondary);line-height:1.5;"
                });

                var footer = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;padding-top:2px;" };
                footer.Children.Add(GlobalControls.Button("隐私政策", () => ShowPrivacyPolicyDialog(), "ghost", compact: true));
                var right = new Div { Style = "display:flex;flex-direction:row;gap:8px;" };
                right.Children.Add(GlobalControls.Button("取消", () => Finish(false), "secondary", compact: true));
                right.Children.Add(GlobalControls.Button("允许发送", () => Finish(true), "primary", compact: true));
                footer.Children.Add(right);
                root.Children.Add(footer);
                return root;
            },
            width: 450,
            onDismiss: () => tcs.TrySetResult(false),
            onEnterConfirm: () => Finish(true));

        return tcs.Task;
    }

    public static Task<bool> ShowSftpPrivateKeyConsentAsync(string host, string keyPath)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id = 0;

        void Finish(bool allowed)
        {
            if (tcs.TrySetResult(allowed))
                AwModalHost.Close(id);
        }

        id = AwModalHost.Show(
            "使用 SSH 私钥连接",
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:12px;" };

                var info = new Div { Class = "settings-group" };
                info.Children.Add(CompactRow("目标主机", string.IsNullOrWhiteSpace(host) ? "—" : host, divider: true, mono: true));
                info.Children.Add(CompactRow("私钥文件", string.IsNullOrWhiteSpace(keyPath) ? "—" : keyPath, divider: false, mono: true));
                root.Children.Add(info);

                root.Children.Add(new Span("应用将读取此私钥文件用于建立 SFTP 加密会话。请确认私钥来源可信，且目标主机为你期望连接的服务器。")
                {
                    Style = "font-size:12px;color:var(--text-secondary);line-height:1.5;"
                });

                var footer = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;padding-top:2px;" };
                footer.Children.Add(GlobalControls.Button("取消", () => Finish(false), "secondary", compact: true));
                footer.Children.Add(GlobalControls.Button("允许并连接", () => Finish(true), "primary", compact: true));
                root.Children.Add(footer);
                return root;
            },
            width: 440,
            onDismiss: () => tcs.TrySetResult(false),
            onEnterConfirm: () => Finish(true));

        return tcs.Task;
    }

    public static long ShowPrivacyPolicyDialog()
    {
        string text;
        try
        {
            using var stream = typeof(AwConsentDialogs).Assembly.GetManifestResourceStream("MacExplorer.PrivacyPolicy.txt");
            if (stream != null)
            {
                using var reader = new StreamReader(stream);
                text = reader.ReadToEnd();
            }
            else
            {
                text = "未找到随包隐私政策文本。";
            }
        }
        catch (Exception ex)
        {
            text = $"读取隐私政策失败：{ex.Message}";
        }

        return AwModalHost.Show(
            "隐私政策",
            _ => new Div
            {
                Style = "padding:16px 20px;overflow-y:auto;max-height:460px;",
                Children =
                {
                    new Span(text)
                    {
                        Style = "font-size:12.5px;color:var(--text-secondary);line-height:1.6;white-space:pre-wrap;user-select:text;"
                    }
                }
            },
            width: 560,
            maxHeight: 560);
    }

    public static long ShowDatabaseOptimizationDialog(IServiceProvider? services = null)
    {
        return AwModalHost.Show(
            "数据库空间优化",
            _ => new DatabaseOptimizationContent(services ?? App.Services),
            width: 440,
            maxHeight: 520);
    }

    private static Div CompactRow(string label, string value, bool divider, bool mono = false)
    {
        var row = new Div
        {
            Class = "settings-row",
            Style = $"min-height:36px;padding:7px 14px;gap:12px;{(divider ? "border-bottom:1px solid var(--dialog-divider);" : "")}"
        };
        row.Children.Add(new Span(label) { Style = "font-size:12px;color:var(--text-muted);white-space:nowrap;flex-shrink:0;" });
        var val = new Span(value)
        {
            Style = $"flex:1;font-size:12px;color:var(--text-primary);text-align:right;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;user-select:text;{(mono ? "font-family:var(--font-mono);" : "")}"
        };
        val.Attributes["title"] = value;
        row.Children.Add(val);
        return row;
    }

    private sealed class DatabaseOptimizationContent : global::AwAUI.UI.Component
    {
        private readonly IServiceProvider? _services;
        private readonly string _dbPath;
        private DatabaseStorageStatus? _status;
        private bool _running;
        private bool _completed;
        private double _progress;
        private bool _indeterminate;
        private string _message = "通过整理碎片并启用增量回收，可减小本地数据库占用空间。";
        private CancellationTokenSource? _cts;

        public DatabaseOptimizationContent(IServiceProvider? services)
        {
            _services = services;
            _dbPath = RuntimePaths.DatabasePath;
        }

        protected override void OnMount()
        {
            base.OnMount();
            RefreshStatusAsync();
        }

        protected override void OnUnmount()
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            base.OnUnmount();
        }

        private void RefreshStatusAsync()
        {
            Task.Run(() =>
            {
                var status = DatabaseSpaceMaintenance.Inspect(_dbPath);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsMounted) return;
                    _status = status;
                    Invalidate();
                });
            });
        }

        private void StartOptimization()
        {
            if (_running) return;
            _running = true;
            _completed = false;
            _indeterminate = true;
            _progress = 0;
            _message = "正在准备优化数据库…";
            var cts = new CancellationTokenSource();
            _cts?.Dispose();
            _cts = cts;
            Invalidate();

            Task.Run(async () =>
            {
                IDisposable? maintenanceLease = null;
                IDisposable? searchLease = null;
                try
                {
                    var maintenance = _services?.GetService<ApplicationStorageMaintenance>();
                    if (maintenance != null)
                        maintenanceLease = await maintenance.AcquireExclusiveMaintenanceAsync(cts.Token).ConfigureAwait(false);
                    var catalog = _services?.GetService<SearchCatalog>();
                    if (catalog != null)
                        searchLease = await catalog.AcquireExclusiveMaintenanceAsync(cts.Token).ConfigureAwait(false);

                    var progress = new Progress<DatabaseOptimizationProgress>(report =>
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!IsMounted || cts.IsCancellationRequested) return;
                            _indeterminate = report.IsIndeterminate;
                            _progress = Math.Clamp(report.Percentage / 100.0, 0.0, 1.0);
                            _message = report.Stage switch
                            {
                                DatabaseOptimizationStage.Preparing => "正在准备优化数据库…",
                                DatabaseOptimizationStage.Compacting => "正在整理并压缩数据库页面…",
                                DatabaseOptimizationStage.Finalizing => "正在完成优化…",
                                _ => _message
                            };
                            Invalidate();
                        });
                    });

                    var result = await DatabaseSpaceMaintenance.ConvertToIncrementalAsync(
                        _dbPath,
                        progress,
                        clearDerivedFilenameCache: false,
                        cancellationToken: cts.Token).ConfigureAwait(false);

                    var updated = DatabaseSpaceMaintenance.Inspect(_dbPath);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsMounted) return;
                        _running = false;
                        _completed = true;
                        _status = updated;
                        _indeterminate = false;
                        _progress = 1.0;
                        _message = result.FreedBytes > 0
                            ? $"优化完成，已释放 {FileListStatusFormatter.FormatBytes(result.FreedBytes)}。"
                            : "优化完成，当前数据库已处于紧凑状态。";
                        Invalidate();
                    });
                }
                catch (OperationCanceledException)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsMounted) return;
                        _running = false;
                        _message = "已取消优化。";
                        Invalidate();
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsMounted) return;
                        _running = false;
                        _message = $"优化失败：{ex.Message}";
                        Invalidate();
                    });
                }
                finally
                {
                    searchLease?.Dispose();
                    maintenanceLease?.Dispose();
                }
            }, cts.Token);
        }

        protected override Node Build()
        {
            var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:12px;" };

            var group = new Div { Class = "settings-group" };
            var sizeStr = _status is { } s ? FileListStatusFormatter.FormatBytes(s.TotalBytes) : "—";
            var freeStr = _status is { } sf
                ? (sf.FreeBytes > 0 ? FileListStatusFormatter.FormatBytes(sf.FreeBytes) : "无需回收")
                : "—";
            var modeStr = _status is { } sm
                ? (sm.IsIncremental ? "增量自动回收" : "标准模式")
                : "—";

            group.Children.Add(CompactRow("当前大小", sizeStr, divider: true));
            group.Children.Add(CompactRow("可回收空间", freeStr, divider: true));
            group.Children.Add(CompactRow("回收模式", modeStr, divider: false));
            root.Children.Add(group);

            root.Children.Add(new Span(_message)
            {
                Style = "font-size:12px;color:var(--text-secondary);line-height:1.45;"
            });

            if (_running)
            {
                root.Children.Add(new AwAnimatedProgressBar
                {
                    Value = _progress,
                    IsIndeterminate = _indeterminate,
                    Height = 5f
                });
            }

            if (!_completed)
            {
                var footer = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;padding-top:2px;" };
                if (_running)
                {
                    footer.Children.Add(GlobalControls.Button("取消优化", () => _cts?.Cancel(), "secondary", compact: true));
                }
                else
                {
                    footer.Children.Add(GlobalControls.Button("开始优化", StartOptimization, "primary", compact: true));
                }
                root.Children.Add(footer);
            }

            return root;
        }
    }
}
