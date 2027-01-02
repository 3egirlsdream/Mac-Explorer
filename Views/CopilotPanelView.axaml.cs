using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Copilot;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Floating Copilot panel matching Views/CopilotPanelView.axaml, Views/MainWindow.Copilot.cs,
/// and Assets/CopilotStyles.axaml 1:1:
/// bottom-right 440×570 card (664px when history pane is open), borderless shadow surfaces,
/// real CopilotEngine streaming / tool trace / approval / cancellation / attachments / history /
/// privacy consent / disposal via <see cref="CopilotConversation"/>.
/// </summary>
public sealed class CopilotPanelView : global::AwAUI.UI.Component
{
    private const string CopilotSheetName = "macexplorer.copilot";
    private static bool _stylesRegistered;
    private static Task<bool>? _pendingPrivacyConsent;

    private Action _onClose;
    private readonly IServiceProvider? _services;
    private Action? _onOpenSettings;
    private readonly CopilotConversation _conversation;
    private ISettingsService? _subscribedSettings;

    private string _draft = string.Empty;
    private bool _showHistory;
    private bool _isDragOver;
    private string? _hoveredAttachment;
    private CopilotStatusSnapshot _lastStatus;
    private bool _hasStatusSnapshot;
    private readonly Ref<Element> _inputRef = new();
    private bool _isOpen = true;
    private int _focusSeq;

    public Func<FileListViewModel?>? ActivePane { get; set; }

    internal CopilotConversation Conversation => _conversation;
    public bool IsOpen
    {
        get => _isOpen;
        set => SetOpen(value);
    }

    internal Action? FocusInputOverrideForTests { get; set; }

    static CopilotPanelView()
    {
        EnsureStyles();
    }

    internal static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate("""
.copilot-floating-panel {
  position: absolute;
  right: 12px;
  bottom: 46px;
  height: 570px;
  max-height: calc(100% - 58px);
  border-radius: 10px;
  background: var(--surface-bg);
  box-shadow: var(--shadow-window);
  display: flex;
  flex-direction: row;
  overflow: hidden;
  z-index: 45;
  animation: none;
}
.copilot-history-pane {
  width: 224px;
  min-width: 224px;
  flex-shrink: 0;
  margin: 8px 0 8px 8px;
  padding: 12px 10px;
  border-radius: 10px;
  background: var(--surface-muted);
  box-shadow: var(--shadow-settings);
  display: flex;
  flex-direction: column;
  overflow: hidden;
}
.copilot-history-row {
  height: 30px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 6px;
  padding: 0 8px;
  border-radius: var(--radius-lg);
  color: var(--text-primary);
  font-size: 12px;
  cursor: pointer;
  background: transparent;
  transition: background-color 110ms ease;
}
.copilot-history-row:hover,
.copilot-history-row:focus-within,
.copilot-history-row.active {
  background: var(--interaction-selected);
}
.copilot-thinking-card,
.copilot-tool-card {
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 6px 8px;
  border-radius: var(--radius-lg);
  background: var(--surface-elevated);
  box-shadow: var(--shadow-settings);
}
.copilot-approval-card {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 10px 12px;
  border-radius: var(--radius-lg);
  background: var(--surface-elevated);
  box-shadow: var(--shadow-settings);
}
.copilot-approval-title {
  font-size: 13px;
  font-weight: 600;
  color: var(--accent);
}
.copilot-error-title {
  font-size: 11px;
  font-weight: 600;
  color: var(--danger);
}
.copilot-tool-toggle {
  align-self: flex-start;
  height: 24px;
  padding: 0 6px;
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  gap: 6px;
}
.copilot-tool-title {
  font-size: 12px;
  font-weight: 600;
  color: var(--text-primary);
}
.copilot-tool-action {
  font-size: 11px;
  font-weight: 500;
  color: var(--text-secondary);
}
.copilot-tool-detail {
  font-size: 11px;
  color: var(--text-muted);
  line-height: 1.45;
  white-space: pre-wrap;
  word-break: break-word;
}
.copilot-tool-failed {
  font-size: 11px;
  color: var(--danger);
  line-height: 1.45;
  white-space: pre-wrap;
  word-break: break-word;
}
.copilot-assistant-bubble {
  align-self: flex-start;
  max-width: 94%;
  padding: 8px 11px;
  border-radius: var(--radius-lg);
  background: var(--surface-muted);
  box-shadow: var(--shadow-settings);
  color: var(--text-primary);
  font-size: 13px;
  line-height: 1.45;
}
.copilot-user-bubble {
  align-self: flex-end;
  padding: 8px 11px;
  border-radius: var(--radius-lg);
  background: var(--interaction-selected);
  color: var(--text-primary);
  font-size: 13px;
  line-height: 1.45;
  white-space: pre-wrap;
  word-break: break-word;
}
.copilot-attachment-drop-zone {
  background: transparent;
  border: 1px solid transparent;
  border-radius: var(--radius-lg);
  padding: 3px 4px;
  min-height: 22px;
  margin-top: 2px;
  display: flex;
  flex-direction: column;
  gap: 3px;
  transition: background-color 110ms ease, border-color 110ms ease;
}
.copilot-attachment-drop-zone.drag-over {
  background: var(--interaction-selected);
  border-color: var(--accent);
}
.copilot-attachment-chip {
  position: relative;
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 3px 6px;
  border-radius: var(--radius-sm);
  background: var(--surface-muted);
  box-shadow: var(--shadow-sm);
  font-size: 11px;
  color: var(--text-secondary);
}
.copilot-attachment-remove {
  position: absolute;
  top: -5px;
  right: -5px;
  width: 14px;
  height: 14px;
  border-radius: 999px;
  background: var(--danger);
  color: #FFFFFF;
  font-size: 9px;
  line-height: 14px;
  text-align: center;
  display: flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  opacity: 0;
  transition: opacity 110ms ease;
}
.copilot-attachment-chip:hover .copilot-attachment-remove,
.copilot-attachment-chip:focus-within .copilot-attachment-remove,
.copilot-attachment-remove.visible {
  opacity: 1;
}
.copilot-composer-box {
  margin-top: 4px;
  padding: 10px 8px 8px 10px;
  border-radius: 10px;
  background: var(--surface-elevated);
  box-shadow: var(--shadow-card);
  display: flex;
  flex-direction: column;
  gap: 6px;
}
""", CopilotSheetName);
    }

    public CopilotPanelView(Action onClose) : this(onClose, null, null) { }

    public CopilotPanelView(Action onClose, IServiceProvider? services) : this(onClose, services, null) { }

    public CopilotPanelView(Action onClose, IServiceProvider? services, Action? onOpenSettings)
        : this(onClose, services, onOpenSettings, null, null, null) { }

    internal CopilotPanelView(
        Action onClose,
        IServiceProvider? services,
        Action? onOpenSettings,
        Func<CopilotSettings, Task<bool>>? ensurePrivacyConsentAsync,
        Func<bool>? checkFeatureAccess,
        Func<HttpMessageHandler>? modelTransportFactory)
    {
        _onClose = onClose;
        _services = services;
        _onOpenSettings = onOpenSettings;
        _conversation = new CopilotConversation(
            services,
            () => ActivePane?.Invoke(),
            ensurePrivacyConsentAsync ?? EnsurePrivacyConsentModalAsync,
            DispatchUi,
            checkFeatureAccess,
            modelTransportFactory);
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is CopilotPanelView next && ReferenceEquals(_services, next._services);

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
        => other is CopilotPanelView next
            && ReferenceEquals(_services, next._services)
            && ReferenceEquals(_onClose, next._onClose)
            && ReferenceEquals(_onOpenSettings, next._onOpenSettings)
            && ReferenceEquals(ActivePane, next.ActivePane)
            && IsOpen == next.IsOpen;

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not CopilotPanelView next) return;
        _onClose = next._onClose;
        _onOpenSettings = next._onOpenSettings;
        ActivePane = next.ActivePane;
        _isOpen = next._isOpen;
    }

    protected override void OnMount()
    {
        base.OnMount();
        _conversation.StateChanged += OnConversationStateChanged;
        _subscribedSettings = _services?.GetService<ISettingsService>();
        if (_subscribedSettings != null)
            _subscribedSettings.SettingChanged += OnSettingsChanged;
        _conversation.EnsureSessionLoaded();
        RequestInputFocus();
    }

    protected override void OnUnmount()
    {
        _focusSeq++;
        _conversation.StateChanged -= OnConversationStateChanged;
        if (_subscribedSettings != null)
        {
            _subscribedSettings.SettingChanged -= OnSettingsChanged;
            _subscribedSettings = null;
        }
        _conversation.Dispose();
        base.OnUnmount();
    }

    public Task CloseAsync() => _conversation.CloseAsync();

    public void SetOpen(bool open)
    {
        if (_isOpen == open) return;
        _isOpen = open;
        _focusSeq++;
        if (!open && _inputRef.Current is InputElement inputEl && inputEl.IsFocused)
            inputEl.Blur();
        if (IsMounted) Invalidate();
        if (open) RequestInputFocus();
    }

    internal void StopIfRunning() => _conversation.Stop();

    private void RequestInputFocus()
    {
        if (FocusInputOverrideForTests is { } focus)
        {
            focus();
            return;
        }
        if (!IsMounted || !_isOpen) return;
        ScheduleInputFocus(0);
    }

    private void ScheduleInputFocus(int attempt)
    {
        if (!_isOpen) return;
        var seq = _focusSeq;
        var priority = attempt == 0 ? DispatcherPriority.Loaded : DispatcherPriority.Background;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || !_isOpen || seq != _focusSeq) return;
            if (TryFocusInput()) return;
            if (attempt < 5) ScheduleInputFocus(attempt + 1);
        }, priority);
    }

    private bool TryFocusInput()
    {
        if (!_isOpen) return false;
        if (_inputRef.Current is not InputElement inputEl) return false;
        if (!inputEl.IsFocused) inputEl.Focus();
        return inputEl.IsFocused;
    }

    private void DispatchUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    private void OnConversationStateChanged()
    {
        if (!IsMounted) return;
        Invalidate();
    }

    private void OnSettingsChanged(string key)
    {
        if (key is not (CopilotSettings.EnabledKey or CopilotSettings.EndpointKey
            or CopilotSettings.ModelKey or CopilotSettings.MetadataConsentKey))
            return;

        DispatchUi(() =>
        {
            _hasStatusSnapshot = false;
            _conversation.OnSettingChanged(key);
            if (IsMounted) Invalidate();
        });
    }

    private CopilotStatusSnapshot GetDisplayStatus()
    {
        if (_conversation.IsBusy && _hasStatusSnapshot)
            return _lastStatus;
        _lastStatus = _conversation.ReadStatus();
        _hasStatusSnapshot = true;
        return _lastStatus;
    }

    private void OpenSettings()
    {
        if (_onOpenSettings != null)
        {
            _onOpenSettings();
            return;
        }
        ToastManager.Show("请在设置中配置 Copilot 模型与 API Key", "info");
    }

    private void HandleSendClick()
    {
        var task = SendDraftAsync();
        GC.KeepAlive(task);
    }

    private async Task SendDraftAsync()
    {
        var status = _conversation.ReadStatus();
        _lastStatus = status;
        _hasStatusSnapshot = true;

        var trimmed = _draft.Trim();
        if (string.IsNullOrEmpty(trimmed) && _conversation.PendingAttachments.Count == 0)
            return;

        if (!status.Enabled)
        {
            ToastManager.Show("请先在设置中启用 Copilot", "warning");
            Invalidate();
            return;
        }
        if (!status.Configured)
        {
            ToastManager.Show($"尚未完成模型配置：{status.Summary}", "warning");
            Invalidate();
            return;
        }

        var sent = await _conversation.SendAsync(trimmed, () =>
        {
            _draft = string.Empty;
            if (IsMounted) Invalidate();
        });
        if (!sent && !string.IsNullOrWhiteSpace(_conversation.LastBlockedReason))
        {
            ToastManager.Show(_conversation.LastBlockedReason, "info");
        }
    }

    private void HandleApproveClick()
    {
        var task = _conversation.ApprovePlanAsync();
        GC.KeepAlive(task);
    }

    private void HandleRejectClick()
    {
        var task = _conversation.RejectPlanAsync();
        GC.KeepAlive(task);
    }

    private void HandleNewSessionClick()
    {
        if (_conversation.IsBusy) return;
        if (_conversation.NewSession())
            _draft = string.Empty;
    }

    private void HandleSwitchSessionClick(string sessionId)
    {
        if (_conversation.IsBusy) return;
        if (_conversation.SwitchSession(sessionId))
            _draft = string.Empty;
    }

    private void HandleDeleteSessionClick(string sessionId)
    {
        if (_conversation.IsBusy) return;
        var deletingCurrent = string.Equals(sessionId, _conversation.ActiveSessionId, StringComparison.Ordinal);
        if (_conversation.DeleteSession(sessionId) && deletingCurrent)
            _draft = string.Empty;
    }

    private void HandleAttachmentDragOver(global::AwAUI.UI.DragEvent e)
    {
        var paths = FileDragService.ExtractPaths(e.Data);
        var acceptsFiles = !_conversation.IsBusy
            && !_conversation.NeedsApproval
            && paths.Any(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p));
        e.Effect = acceptsFiles ? DragDropEffects.Copy : DragDropEffects.None;
        e.StopPropagation();
        if (acceptsFiles) e.PreventDefault();
        if (_isDragOver != acceptsFiles)
        {
            _isDragOver = acceptsFiles;
            Invalidate();
        }
    }

    private void HandleAttachmentDrop(global::AwAUI.UI.DragEvent e)
    {
        e.StopPropagation();
        e.PreventDefault();
        if (_isDragOver)
        {
            _isDragOver = false;
            Invalidate();
        }
        if (_conversation.IsBusy || _conversation.NeedsApproval)
        {
            e.Effect = DragDropEffects.None;
            return;
        }
        var paths = FileDragService.ExtractPaths(e.Data);
        var added = _conversation.AddAttachments(paths);
        e.Effect = added > 0 ? DragDropEffects.Copy : DragDropEffects.None;
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var muted = dark ? "#9AA3B2" : "#59606B";
        var secondary = dark ? "#B8BEC8" : "#4A505A";
        var accent = dark ? "#8AB4FF" : "#2463D4";
        var status = GetDisplayStatus();
        var isBusy = _conversation.IsBusy;
        var isPreparing = _conversation.IsPreparingSend;
        var needsApproval = _conversation.NeedsApproval;
        var activeSessionId = _conversation.ActiveSessionId;
        var sessions = _conversation.Sessions;
        var items = _conversation.Items;
        var attachments = _conversation.PendingAttachments;

        var totalWidth = _showHistory ? 664 : 440;
        var container = new Div
        {
            Class = "copilot-floating-panel",
            Style = _isOpen ? $"width:{totalWidth}px;" : $"width:{totalWidth}px;display:none;"
        };

        // Collapsible 224px left history pane
        if (_showHistory)
        {
            var hist = new Div { Class = "copilot-history-pane" };
            var histHdr = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:0 0 10px 6px;flex-shrink:0;"
            };
            histHdr.Children.Add(new Span(LocalizationText.Get("历史会话"))
            {
                Style = "font-size:12px;font-weight:600;color:var(--text-secondary);"
            });
            histHdr.Children.Add(GlobalControls.Button(null, HandleNewSessionClick, "ghost",
                iconPath: AppIcons.Plus, iconSize: 12, title: LocalizationText.Get("新建对话"),
                isIconOnly: true, enabled: !isBusy && status.Enabled));
            hist.Children.Add(histHdr);

            var histList = new Div { Style = "flex:1;overflow-y:auto;display:flex;flex-direction:column;gap:3px;" };
            if (sessions.Count == 0)
            {
                var emptyRow = new Div { Class = "copilot-history-row active" };
                emptyRow.Children.Add(new Span(LocalizationText.Get("当前会话"))
                {
                    Style = "flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                histList.Children.Add(emptyRow);
            }
            else
            {
                foreach (var s in sessions)
                {
                    var sid = s.Id;
                    var isCurrent = string.Equals(activeSessionId, sid, StringComparison.Ordinal);
                    var rowTitle = string.IsNullOrWhiteSpace(s.Title) ? "新对话" : s.Title;
                    var row = new Div
                    {
                        Class = isCurrent ? "copilot-history-row active" : "copilot-history-row",
                        OnClick = _ => HandleSwitchSessionClick(sid)
                    };
                    row.Attributes["title"] = $"{rowTitle}\n{s.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
                    row.Children.Add(new Span(rowTitle)
                    {
                        Style = "flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                    });
                    if (!isBusy && status.Enabled)
                    {
                        var del = new Div
                        {
                            Style = "width:18px;height:18px;border-radius:4px;display:flex;align-items:center;justify-content:center;flex-shrink:0;opacity:0.65;cursor:pointer;",
                            OnClick = e => { e.StopPropagation(); HandleDeleteSessionClick(sid); }
                        };
                        del.Attributes["title"] = LocalizationText.Get("删除会话");
                        del.Children.Add(FluentIcon.Create(AppIcons.Delete, 11, muted));
                        row.Children.Add(del);
                    }
                    histList.Children.Add(row);
                }
            }
            hist.Children.Add(AppScrollArea.Wrap(histList, key: "copilot-history-scroll"));
            container.Children.Add(hist);
        }

        // Main 440px chat column
        var panel = new Div
        {
            Style = "width:440px;flex-shrink:0;height:100%;display:flex;flex-direction:column;padding:12px 14px 14px 14px;overflow:hidden;"
        };

        // Header matching Views/CopilotPanelView.axaml
        var hdr = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;margin:0 0 10px 2px;flex-shrink:0;"
        };
        var brand = new Div { Style = "flex:1;display:flex;flex-direction:row;align-items:center;gap:7px;min-width:0;" };
        brand.Children.Add(FluentIcon.Create(AppIcons.Copilot, 16, accent));
        brand.Children.Add(new Span("Copilot") { Style = "font-size:13.5px;font-weight:600;color:var(--text-primary);" });
        hdr.Children.Add(brand);

        hdr.Children.Add(GlobalControls.Button(null, () =>
        {
            _showHistory = !_showHistory;
            if (_showHistory && status.Enabled)
                _conversation.RefreshHistory();
            Invalidate();
        }, "ghost", iconPath: AppIcons.ListTree, iconSize: 16,
            title: _showHistory ? LocalizationText.Get("收起历史会话") : LocalizationText.Get("历史会话"),
            isIconOnly: true));
        hdr.Children.Add(GlobalControls.Button(LocalizationText.Get("新对话"), HandleNewSessionClick, "ghost",
            compact: true, enabled: !isBusy && status.Enabled));
        hdr.Children.Add(GlobalControls.Button(null, OpenSettings, "ghost",
            iconPath: AppIcons.Settings, iconSize: 14, title: LocalizationText.Get("配置模型"), isIconOnly: true));
        hdr.Children.Add(GlobalControls.Button(null, _onClose, "ghost",
            iconPath: AppIcons.Close, iconSize: 12, title: LocalizationText.Get("关闭"), isIconOnly: true));
        panel.Children.Add(hdr);

        // Configuration status strip (never faked as a chat message)
        if (!status.Configured)
        {
            var strip = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;padding:5px 10px;margin-bottom:8px;border-radius:8px;background:var(--surface-muted);flex-shrink:0;"
            };
            var leftSt = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;" };
            leftSt.Children.Add(new Div { Style = "width:6px;height:6px;border-radius:999px;background:var(--warning);flex-shrink:0;" });
            leftSt.Children.Add(new Span(status.Summary)
            {
                Style = "font-size:11px;color:var(--text-secondary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            strip.Children.Add(leftSt);
            strip.Children.Add(GlobalControls.Button(LocalizationText.Get("配置模型"), OpenSettings, "ghost", compact: true));
            panel.Children.Add(strip);
        }

        // Scrollable transcript matching MainWindow.Copilot.cs chronological stream
        var body = new Div
        {
            Style = "flex:1;overflow-y:auto;padding:4px 4px 10px 4px;display:flex;flex-direction:column;gap:10px;"
        };
        foreach (var item in items)
        {
            body.Children.Add(BuildTranscriptItem(item, dark, muted, secondary));
        }
        panel.Children.Add(AppScrollArea.Wrap(body, key: "copilot-chat-scroll"));

        // Pending Approval Card (matching CopilotApprovalCard in CopilotPanelView.axaml & MainWindow.Copilot.cs)
        if (needsApproval)
        {
            var approvalCard = new Div
            {
                Class = "copilot-approval-card",
                Style = "margin-top:8px;flex-shrink:0;"
            };
            approvalCard.Children.Add(new Span(LocalizationText.Get("需要确认的操作"))
            {
                Style = "font-size:13px;font-weight:600;color:var(--text-primary);"
            });
            var detailScroll = new Div
            {
                Style = "max-height:155px;overflow-y:auto;font-size:12.5px;color:var(--text-secondary);line-height:1.45;white-space:pre-wrap;word-break:break-word;",
                Children = { new Span(_conversation.ApprovalText) }
            };
            approvalCard.Children.Add(detailScroll);

            var actionRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;"
            };
            actionRow.Children.Add(GlobalControls.Button(
                LocalizationText.Get("拒绝"),
                HandleRejectClick,
                "secondary",
                compact: true,
                enabled: !isBusy));

            var approveBtn = GlobalControls.Button(
                _conversation.ApproveButtonLabel,
                HandleApproveClick,
                _conversation.IsHighRiskApproval ? "secondary" : "primary",
                compact: true,
                enabled: !isBusy && _conversation.CanApprove);
            if (_conversation.IsHighRiskApproval)
            {
                var currentStyle = approveBtn.Style.Text;
                const string dangerStyle = "background:var(--danger);color:var(--btn-danger-fg);box-shadow:none;";
                approveBtn.Style = string.IsNullOrEmpty(currentStyle)
                    ? dangerStyle
                    : $"{currentStyle.TrimEnd(';')};{dangerStyle}";
            }
            actionRow.Children.Add(approveBtn);

            approvalCard.Children.Add(actionRow);
            panel.Children.Add(approvalCard);
        }

        // Attachment drop zone
        var dropZone = new Div
        {
            Class = _isDragOver ? "copilot-attachment-drop-zone drag-over" : "copilot-attachment-drop-zone",
            OnDragEnter = HandleAttachmentDragOver,
            OnDragOver = HandleAttachmentDragOver,
            OnDragLeave = _ =>
            {
                if (_isDragOver)
                {
                    _isDragOver = false;
                    Invalidate();
                }
            },
            OnDrop = HandleAttachmentDrop
        };
        dropZone.Attributes["title"] = LocalizationText.Get("拖入文件或文件夹添加到上下文");
        if (attachments.Count == 0)
        {
            var hint = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:5px;" };
            hint.Children.Add(FluentIcon.Create(AppIcons.File, 12, muted));
            hint.Children.Add(new Span(LocalizationText.Get("拖入文件或文件夹作为上下文"))
            {
                Style = "font-size:11px;color:var(--text-muted);"
            });
            dropZone.Children.Add(hint);
        }
        else
        {
            var attRow = new Div
            {
                Style = "display:flex;flex-direction:row;flex-wrap:wrap;gap:6px;padding:4px 0 2px 0;max-height:84px;overflow-y:auto;"
            };
            foreach (var att in attachments)
            {
                var path = att.Path;
                var displayName = string.IsNullOrEmpty(att.Name) ? path : att.Name;
                var isHovered = string.Equals(_hoveredAttachment, path, StringComparison.Ordinal);
                var chip = new Div
                {
                    Class = "copilot-attachment-chip",
                    OnPointerEnter = _ => { _hoveredAttachment = path; Invalidate(); },
                    OnPointerLeave = _ =>
                    {
                        if (string.Equals(_hoveredAttachment, path, StringComparison.Ordinal))
                        {
                            _hoveredAttachment = null;
                            Invalidate();
                        }
                    }
                };
                chip.Attributes["title"] = path;
                chip.Children.Add(FluentIcon.Create(att.IsDirectory ? AppIcons.Folder : AppIcons.File, 11, muted));
                chip.Children.Add(new Span(displayName)
                {
                    Style = "max-width:100px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });

                if (!isBusy && !needsApproval)
                {
                    var removeBtn = new Div
                    {
                        Class = isHovered ? "copilot-attachment-remove visible" : "copilot-attachment-remove",
                        OnClick = e => { e.StopPropagation(); _conversation.RemoveAttachment(path); },
                        Children = { new Span("×") }
                    };
                    removeBtn.Attributes["title"] = LocalizationText.Get("移除附件：{0}", displayName);
                    chip.Children.Add(removeBtn);
                }
                attRow.Children.Add(chip);
            }
            dropZone.Children.Add(attRow);
        }
        panel.Children.Add(dropZone);

        // Borderless composer with stop + circular send button
        var canSend = status.Configured
            && !isBusy
            && !isPreparing
            && !needsApproval
            && (!string.IsNullOrWhiteSpace(_draft) || attachments.Count > 0);
        var inputEnabled = _conversation.CanEditInput;

        var composer = new Div { Class = "copilot-composer-box" };
        if (inputEnabled)
        {
            var input = new global::AwAUI.UI.TextArea
            {
                Ref = _inputRef,
                Key = "copilot-input",
                Class = "copilot-input",
                Placeholder = status.Configured
                    ? LocalizationText.Get("向 Copilot 提问…")
                    : LocalizationText.Get("请先完成 Copilot 模型配置…"),
                Value = _draft,
                Style = "width:100%;min-height:50px;max-height:118px;padding:6px 4px;background:transparent;color:var(--text-primary);font-size:13px;line-height:1.45;white-space:pre-wrap;word-break:break-word;overflow-y:auto;resize:none;border:none;outline:none;box-shadow:none;caret-color:var(--input-caret);align-self:stretch;",
                OnInput = e =>
                {
                    _draft = e.Value ?? string.Empty;
                    Invalidate();
                },
                OnKeyDown = ke =>
                {
                    if (FileDragService.IsSpaceKey(ke))
                    {
                        ke.StopPropagation();
                        return;
                    }
                    if (!string.Equals(ke.Key, "Enter", StringComparison.Ordinal)) return;
                    if (ke.Modifiers == KeyModifiers.None)
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        if (canSend) HandleSendClick();
                        return;
                    }
                    if ((ke.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
                    {
                        if (ke.Target is InputElement inputEl && !inputEl.IsDisabled && !inputEl.ReadOnly)
                            inputEl.ReplaceRange(inputEl.SelectionStart, inputEl.SelectionEnd, "\n");
                        ke.PreventDefault();
                        ke.StopPropagation();
                    }
                },
                OnSubmit = _ =>
                {
                    if (canSend) HandleSendClick();
                }
            };
            composer.Children.Add(input);
        }
        else
        {
            composer.Children.Add(new Div
            {
                Style = "min-height:44px;padding:2px 4px;font-size:13px;color:var(--text-disabled);opacity:0.75;pointer-events:none;display:flex;align-items:flex-start;",
                Children = { new Span(LocalizationText.Get("请先确认或拒绝待执行的操作…")) }
            });
        }

        var sendRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:6px;"
        };
        if (isBusy)
        {
            var stopBtn = GlobalControls.Button(
                null,
                _conversation.Stop,
                "secondary",
                compact: true,
                iconPath: AppIcons.Stop,
                iconSize: 12,
                title: _conversation.StopTooltip,
                isIconOnly: true,
                enabled: _conversation.CanStop);
            sendRow.Children.Add(stopBtn);
        }

        var sendBtn = new Div
        {
            Class = canSend ? "" : "disabled",
            Style = canSend
                ? "width:28px;height:28px;flex-shrink:0;border-radius:999px;background:var(--accent);display:flex;align-items:center;justify-content:center;cursor:pointer;"
                : "width:28px;height:28px;flex-shrink:0;border-radius:999px;background:var(--accent);opacity:0.45;display:flex;align-items:center;justify-content:center;cursor:default;",
            OnClick = canSend ? _ => HandleSendClick() : null
        };
        sendBtn.Attributes["title"] = LocalizationText.Get("发送");
        sendBtn.Children.Add(FluentIcon.Create(AppIcons.Up, 14, "#FFFFFF"));
        sendRow.Children.Add(sendBtn);
        composer.Children.Add(sendRow);
        panel.Children.Add(composer);

        container.Children.Add(panel);
        return container;
    }

    private Node BuildTranscriptItem(CopilotTranscriptItem item, bool dark, string muted, string secondary)
    {
        switch (item.Kind)
        {
            case CopilotTranscriptItemKind.User:
            {
                var uCol = new Div
                {
                    Style = "align-self:flex-end;max-width:85%;display:flex;flex-direction:column;align-items:flex-end;"
                };
                var bubble = new Div { Class = "copilot-user-bubble" };
                bubble.Children.Add(new Span(item.Text));
                uCol.Children.Add(bubble);
                return uCol;
            }

            case CopilotTranscriptItemKind.UserAttachments:
            {
                var chipRow = new Div
                {
                    Style = "align-self:flex-end;max-width:85%;margin-top:-6px;display:flex;flex-direction:row;flex-wrap:wrap;gap:4px;justify-content:flex-end;"
                };
                foreach (var att in item.Attachments)
                {
                    var name = string.IsNullOrEmpty(att.Name) ? att.Path : att.Name;
                    var chip = new Div { Class = "copilot-attachment-chip" };
                    chip.Attributes["title"] = att.Path;
                    chip.Children.Add(FluentIcon.Create(att.IsDirectory ? AppIcons.Folder : AppIcons.File, 10, muted));
                    chip.Children.Add(new Span(name)
                    {
                        Style = "max-width:100px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                    });
                    chipRow.Children.Add(chip);
                }
                return chipRow;
            }

            case CopilotTranscriptItemKind.Thinking:
            {
                var card = new Div { Class = "copilot-thinking-card" };
                var title = CopilotConversation.FormatThinkingTitle(item);
                var toggle = new Div
                {
                    Class = "btn ghost compact copilot-tool-toggle",
                    OnClick = _ => _conversation.ToggleItemExpanded(item)
                };
                toggle.Children.Add(FluentIcon.Create(AppIcons.Brain, 13, secondary));
                toggle.Children.Add(new Span(title) { Class = "copilot-tool-title" });
                toggle.Children.Add(FluentIcon.Create(item.IsExpanded ? AppIcons.ChevronUp : AppIcons.ChevronDown, 11, muted));
                card.Children.Add(toggle);
                if (item.IsExpanded)
                {
                    card.Children.Add(new Div
                    {
                        Class = "copilot-tool-details",
                        Children = { new Span(CopilotConversation.FormatThinkingDetail(item)) { Class = "copilot-tool-detail" } }
                    });
                }
                return card;
            }

            case CopilotTranscriptItemKind.Tools:
            {
                var card = new Div { Class = "copilot-tool-card" };
                var title = CopilotConversation.FormatToolGroupTitle(item);
                var toggle = new Div
                {
                    Class = "btn ghost compact copilot-tool-toggle",
                    OnClick = _ => _conversation.ToggleItemExpanded(item)
                };
                toggle.Children.Add(FluentIcon.Create(AppIcons.Code, 13, secondary));
                toggle.Children.Add(new Span(title) { Class = "copilot-tool-title" });
                toggle.Children.Add(FluentIcon.Create(item.IsExpanded ? AppIcons.ChevronUp : AppIcons.ChevronDown, 11, muted));
                card.Children.Add(toggle);
                if (item.IsExpanded)
                {
                    var traceBox = new Div
                    {
                        Class = "copilot-tool-details",
                        Style = "display:flex;flex-direction:column;gap:4px;"
                    };
                    foreach (var call in item.ToolCalls)
                    {
                        var (name, detail) = CopilotConversation.FormatToolLabel(call);
                        var line = new Div { Style = "display:flex;flex-direction:column;gap:1px;" };
                        var heading = new Div { Style = "display:flex;flex-direction:row;align-items:baseline;gap:5px;flex-wrap:wrap;" };
                        heading.Children.Add(new Span(name) { Class = "copilot-tool-action" });
                        if (!string.IsNullOrWhiteSpace(detail))
                            heading.Children.Add(new Span(detail) { Class = "copilot-tool-detail" });
                        line.Children.Add(heading);
                        var resultText = CopilotConversation.FormatToolResult(call);
                        if (!string.IsNullOrWhiteSpace(resultText))
                        {
                            line.Children.Add(new Span(resultText)
                            {
                                Class = call.Failed ? "copilot-tool-failed" : "copilot-tool-detail"
                            });
                        }
                        traceBox.Children.Add(line);
                    }
                    card.Children.Add(traceBox);
                }
                return card;
            }

            case CopilotTranscriptItemKind.Error:
            {
                var col = new Div { Style = "display:flex;flex-direction:column;gap:4px;align-self:stretch;" };
                col.Children.Add(new Span(LocalizationText.Get("错误")) { Class = "copilot-error-title" });
                var bubble = new Div
                {
                    Class = "copilot-assistant-bubble",
                    Style = "white-space:pre-wrap;word-break:break-word;"
                };
                bubble.Children.Add(new Span(item.Text));
                col.Children.Add(bubble);
                return col;
            }

            case CopilotTranscriptItemKind.Decision:
            {
                var card = new Div { Class = "copilot-approval-card" };
                card.Children.Add(new Span(item.Approved
                    ? LocalizationText.Get("已确认操作")
                    : LocalizationText.Get("已拒绝操作"))
                {
                    Class = "copilot-approval-title"
                });
                card.Children.Add(new Span(item.Text)
                {
                    Style = "font-size:12.5px;color:var(--text-secondary);line-height:1.45;white-space:pre-wrap;word-break:break-word;"
                });
                return card;
            }

            default:
            {
                var bubble = new Div { Class = "copilot-assistant-bubble" };
                bubble.Children.Add(new global::AwA.Arc.Markdown
                {
                    Text = item.Text,
                    FontSize = 12.5,
                    StyleOverride = StreamMark.AwAUI.Rendering.MarkdownStyle.Default(dark),
                    UseMonarchHighlighting = true,
                    InlineStyle = "width:100%;"
                });
                return bubble;
            }
        }
    }

    /// <summary>
    /// 1:1 AwAUI modal port of Views/Dialogs/CopilotPrivacyConsent.cs using AwModalHost.
    /// </summary>
    private static async Task<bool> EnsurePrivacyConsentModalAsync(CopilotSettings settings)
    {
        if (settings.HasMetadataConsent()) return true;
        if (_pendingPrivacyConsent != null)
            return await _pendingPrivacyConsent && settings.HasMetadataConsent();

        _pendingPrivacyConsent = ShowPrivacyConsentModalAsync(settings);
        try { return await _pendingPrivacyConsent; }
        finally { _pendingPrivacyConsent = null; }
    }

    private static Task<bool> ShowPrivacyConsentModalAsync(CopilotSettings settings)
    {
        var endpoint = settings.Endpoint;
        var model = settings.Model;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id = 0;

        void Finish(bool allowed)
        {
            if (allowed)
                settings.AllowMetadataSharing();
            if (tcs.TrySetResult(allowed))
                AwModalHost.Close(id);
        }

        id = AwModalHost.Show(
            LocalizationText.Get("允许向 AI 发送文件信息"),
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:12px;" };
                root.Children.Add(new Span(LocalizationText.Get("接收服务：{0}\n模型：{1}", endpoint, model))
                {
                    Style = "font-size:12.5px;font-weight:500;color:var(--text-primary);line-height:1.5;white-space:pre-wrap;word-break:break-all;"
                });
                root.Children.Add(new Span(LocalizationText.Get("发送对话会把你输入的文字、当前路径、选中文件名称、附件路径及工具返回的搜索结果等信息发送给此服务，用于回答和执行请求。服务方按其政策处理这些数据。文件正文仍需单独确认。此授权在应用内只需一次，更换 AI 配置后也会沿用，可在设置中撤回。"))
                {
                    Style = "font-size:12px;color:var(--text-secondary);line-height:1.5;white-space:pre-wrap;"
                });

                var policyRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-start;" };
                policyRow.Children.Add(GlobalControls.Button(
                    LocalizationText.Get("隐私政策"),
                    ShowEmbeddedPrivacyPolicyModal,
                    "ghost",
                    compact: true));
                root.Children.Add(policyRow);

                var footer = new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;padding-top:4px;"
                };
                footer.Children.Add(GlobalControls.Button(LocalizationText.Get("取消"), () => Finish(false), "secondary", compact: true));
                var allowBtn = GlobalControls.Button(LocalizationText.Get("允许发送"), () => Finish(true), "primary", compact: true);
                allowBtn.Attributes["data-autofocus"] = "true";
                allowBtn.Attributes["data-default"] = "true";
                footer.Children.Add(allowBtn);
                root.Children.Add(footer);
                return root;
            },
            width: 440,
            onDismiss: () => tcs.TrySetResult(false),
            onEnterConfirm: () => Finish(true));

        return tcs.Task;
    }

    private static void ShowEmbeddedPrivacyPolicyModal()
    {
        var text = ReadEmbeddedPrivacyPolicy();
        AwModalHost.Show(
            LocalizationText.Get("隐私政策"),
            _ => new Div
            {
                Style = "padding:16px;font-size:12.5px;color:var(--text-secondary);line-height:1.55;white-space:pre-wrap;word-break:break-word;",
                Children = { new Span(text) }
            },
            width: 560,
            maxHeight: 520);
    }

    private static string ReadEmbeddedPrivacyPolicy()
    {
        try
        {
            using var stream = typeof(CopilotPanelView).Assembly.GetManifestResourceStream("MacExplorer.PrivacyPolicy.txt");
            if (stream == null) return LocalizationText.Get("无法加载隐私政策内容。");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
