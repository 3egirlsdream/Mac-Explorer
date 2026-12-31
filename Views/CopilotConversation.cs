using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Copilot;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Agents.AI;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

public enum CopilotTranscriptItemKind
{
    User,
    UserAttachments,
    Assistant,
    Thinking,
    Tools,
    Error,
    Decision
}

public sealed record CopilotToolCallSnapshot(
    string CallId,
    string Name,
    string Detail,
    string Result,
    bool Finished,
    bool Failed,
    bool NeedsApproval);

public sealed class CopilotTranscriptItem
{
    public required CopilotTranscriptItemKind Kind { get; init; }
    public string Text { get; set; } = string.Empty;
    public IReadOnlyList<CopilotAttachment> Attachments { get; init; } = [];
    public IReadOnlyList<CopilotToolCallSnapshot> ToolCalls { get; set; } = [];
    public bool StepFinished { get; set; }
    public bool Approved { get; init; }
    public bool IsExpanded { get; set; }
    public bool AutoCollapsed { get; set; }
}

public readonly record struct CopilotStatusSnapshot(
    bool Configured,
    bool Enabled,
    bool HasApiKey,
    string Model,
    string Endpoint,
    string Summary);

/// <summary>
/// Manages lazy CopilotEngine lifecycle, streaming trace projection, tool approval,
/// cancellation, attachments, session history, privacy consent, and disposal for AwAUI.
/// Mirrors Views/MainWindow.Copilot.cs without duplicating engine or store logic.
/// </summary>
public sealed class CopilotConversation : IDisposable
{
    internal const string DefaultWelcomeMessage = "你好。可以问我当前文件夹，或让我协助整理文件。修改文件前会显示计划供你确认。";
    internal const string DefaultAttachmentOnlyPrompt = "请查看这些附件。";

    private readonly IServiceProvider? _services;
    private readonly Func<FileListViewModel?> _activePaneProvider;
    private readonly Func<HttpMessageHandler>? _modelTransportFactory;
    private readonly Func<CopilotSettings, Task<bool>>? _ensurePrivacyConsentAsync;
    private readonly Func<bool> _checkFeatureAccess;
    private readonly Action<Action> _dispatchToUi;
    private readonly object _stateGate = new();

    private CopilotEngine? _engine;
    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private bool _closed;
    private bool _sessionLoaded;
    private bool _allowStop;
    private string? _lastBlockedReason;
    private readonly List<CopilotTranscriptItem> _items = [];
    private readonly List<CopilotAttachment> _attachments = [];
    private List<CopilotSessionSummary> _sessions = [];

    public event Action? StateChanged;

    public CopilotConversation(
        IServiceProvider? services,
        Func<FileListViewModel?> activePaneProvider,
        Func<CopilotSettings, Task<bool>>? ensurePrivacyConsentAsync = null,
        Action<Action>? dispatchToUi = null,
        Func<bool>? checkFeatureAccess = null,
        Func<HttpMessageHandler>? modelTransportFactory = null)
    {
        _services = services;
        _activePaneProvider = activePaneProvider;
        _ensurePrivacyConsentAsync = ensurePrivacyConsentAsync;
        _dispatchToUi = dispatchToUi ?? (action => action());
        _checkFeatureAccess = checkFeatureAccess ?? (() => FeatureAccess.TryUse(PremiumFeature.Copilot));
        _modelTransportFactory = modelTransportFactory;
    }

    public bool IsBusy { get; private set; }
    public bool IsPreparingSend { get; private set; }
    public bool IsClosed => _closed;
    public bool HasEngine => _engine != null;
    public bool AllowStop => _allowStop;
    public bool CanStop => IsBusy && _allowStop;
    public string StopTooltip => _allowStop
        ? LocalizationText.Get("停止生成")
        : LocalizationText.Get("已确认的文件操作将完成并返回实际结果");

    public bool NeedsApproval { get; private set; }
    public string ApprovalText { get; private set; } = string.Empty;
    public bool CanApprove { get; private set; }
    public bool IsHighRiskApproval { get; private set; }
    public string ApproveButtonLabel { get; private set; } = LocalizationText.Get("确认执行");
    public string? LastBlockedReason => _lastBlockedReason;

    public bool CanEditInput => !NeedsApproval;
    public string? ActiveSessionId => _engine?.SessionId;

    public IReadOnlyList<CopilotTranscriptItem> Items
    {
        get { lock (_stateGate) return [.. _items]; }
    }

    public IReadOnlyList<CopilotAttachment> PendingAttachments
    {
        get { lock (_stateGate) return [.. _attachments]; }
    }

    public IReadOnlyList<CopilotSessionSummary> Sessions
    {
        get { lock (_stateGate) return [.. _sessions]; }
    }

    internal CopilotEngine? EngineForTesting => _engine;
    internal Task? RunTaskForTesting => _runTask;

    private CopilotSettings? ResolveSettings()
    {
        if (_services == null) return null;
        if (_services.GetService<CopilotSettings>() is { } direct)
            return direct;
        var settingsSvc = _services.GetService<ISettingsService>();
        return settingsSvc != null ? new CopilotSettings(settingsSvc) : null;
    }

    private CopilotStore? ResolveStore() => _services?.GetService<CopilotStore>();

    private CopilotCredentialStore? ResolveCredentials() => _services?.GetService<CopilotCredentialStore>();

    private CopilotEngine EnsureEngine()
    {
        if (_closed)
            throw new ObjectDisposedException(nameof(CopilotConversation));
        if (_engine != null)
            return _engine;

        if (_services == null)
            throw new InvalidOperationException("Copilot 服务尚未初始化。");

        var settings = ResolveSettings() ?? throw new InvalidOperationException("Copilot 设置服务不可用。");
        if (!settings.Enabled)
            throw new InvalidOperationException("Copilot 未启用。");

        var capabilities = _services.GetRequiredService<IAppCapabilityRegistry>();
        var credentials = ResolveCredentials() ?? throw new InvalidOperationException("Copilot 凭据存储不可用。");
        var store = ResolveStore() ?? throw new InvalidOperationException("Copilot 会话存储不可用。");
        var skillCatalog = _services.GetRequiredService<CopilotSkillCatalog>();

        _engine = new CopilotEngine(
            capabilities,
            settings,
            credentials,
            store,
            skillCatalog,
            _activePaneProvider,
            _modelTransportFactory);
        return _engine;
    }

    /// <summary>
    /// Reads current Copilot configuration status.
    /// Never reads credentials when Copilot is disabled.
    /// </summary>
    public CopilotStatusSnapshot ReadStatus()
    {
        var settings = ResolveSettings();
        if (settings == null)
            return new(false, false, false, "未连接设置", string.Empty, "未配置模型");

        var model = string.IsNullOrWhiteSpace(settings.Model) ? string.Empty : settings.Model.Trim();
        var endpoint = string.IsNullOrWhiteSpace(settings.Endpoint) ? string.Empty : settings.Endpoint.Trim();

        // Strict privacy/startup boundary: never touch credential store while Copilot is disabled.
        if (!settings.Enabled)
            return new(false, false, false, model, endpoint, "Copilot 未启用");

        var endpointValid = IsEndpointValid(endpoint);
        var hasModel = !string.IsNullOrWhiteSpace(model);

        string? apiKey = null;
        try
        {
            apiKey = ResolveCredentials()?.Read();
        }
        catch
        {
            apiKey = null;
        }
        var hasKey = !string.IsNullOrWhiteSpace(apiKey);
        var configured = endpointValid && hasModel && hasKey;

        var summary = !hasKey
            ? "缺少 API Key"
            : !endpointValid
                ? "API 地址无效"
                : !hasModel
                    ? "未选择模型"
                    : model;

        return new(configured, true, hasKey, hasModel ? model : "未选择模型", endpoint, summary);
    }

    public static bool IsEndpointValid(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return false;
        return Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps
                || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));
    }

    /// <summary>
    /// Lazily loads the active session transcript when Copilot is enabled.
    /// Does not initialize engine or read credentials when Copilot is disabled.
    /// </summary>
    public void EnsureSessionLoaded()
    {
        if (_closed || _sessionLoaded) return;

        var settings = ResolveSettings();
        if (settings == null || !settings.Enabled)
        {
            lock (_stateGate)
            {
                if (_items.Count == 0)
                    AddWelcomeLineLocked();
            }
            NotifyChanged();
            return;
        }

        _sessionLoaded = true;
        try
        {
            var engine = EnsureEngine();
            lock (_stateGate)
            {
                PopulateTranscriptFromHistoryLocked(engine.History);
            }
            SynchronizeApproval();
            RefreshHistoryCore(notify: false);
        }
        catch (Exception ex)
        {
            lock (_stateGate)
            {
                _items.Clear();
                AddErrorLineLocked(ex.Message);
            }
        }
        NotifyChanged();
    }

    public void RefreshHistory()
    {
        RefreshHistoryCore(notify: true);
    }

    private void RefreshHistoryCore(bool notify)
    {
        var store = ResolveStore();
        if (store == null) return;
        IReadOnlyList<CopilotSessionSummary> sessions;
        try
        {
            sessions = store.ListSessions();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Copilot history refresh failed: {ex}");
            return;
        }
        lock (_stateGate)
        {
            _sessions = [.. sessions];
        }
        if (notify)
            NotifyChanged();
    }

    public bool SwitchSession(string sessionId)
    {
        if (_closed || IsBusy || IsPreparingSend) return false;
        var settings = ResolveSettings();
        if (settings == null || !settings.Enabled) return false;

        CopilotEngine engine;
        try { engine = EnsureEngine(); }
        catch (Exception ex)
        {
            AddErrorLine(ex.Message);
            NotifyChanged();
            return false;
        }

        if (string.Equals(sessionId, engine.SessionId, StringComparison.Ordinal))
            return false;

        try
        {
            engine.SwitchSession(sessionId);
        }
        catch (InvalidOperationException ex)
        {
            AddErrorLine(ex.Message);
            NotifyChanged();
            return false;
        }
        catch (ArgumentException ex)
        {
            AddErrorLine(ex.Message);
            NotifyChanged();
            return false;
        }

        _sessionLoaded = true;
        _lastBlockedReason = null;
        ClearApprovalUi();
        lock (_stateGate)
        {
            _items.Clear();
            _attachments.Clear();
            PopulateTranscriptFromHistoryLocked(engine.History);
        }
        RefreshHistoryCore(notify: false);
        NotifyChanged();
        return true;
    }

    public bool NewSession()
    {
        if (_closed || IsBusy || IsPreparingSend) return false;
        var settings = ResolveSettings();
        if (settings == null || !settings.Enabled) return false;

        try
        {
            var engine = EnsureEngine();
            engine.NewSession();
        }
        catch (Exception ex)
        {
            AddErrorLine(ex.Message);
            NotifyChanged();
            return false;
        }

        _sessionLoaded = true;
        _lastBlockedReason = null;
        ClearApprovalUi();
        lock (_stateGate)
        {
            _items.Clear();
            _attachments.Clear();
            _items.Add(new CopilotTranscriptItem
            {
                Kind = CopilotTranscriptItemKind.Assistant,
                Text = "新对话已开始。"
            });
        }
        RefreshHistoryCore(notify: false);
        NotifyChanged();
        return true;
    }

    public bool DeleteSession(string sessionId)
    {
        if (_closed || IsBusy || IsPreparingSend) return false;
        var settings = ResolveSettings();
        if (settings == null || !settings.Enabled) return false;

        CopilotEngine engine;
        try { engine = EnsureEngine(); }
        catch (Exception ex)
        {
            AddErrorLine(ex.Message);
            NotifyChanged();
            return false;
        }

        if (string.Equals(sessionId, engine.SessionId, StringComparison.Ordinal))
        {
            try
            {
                engine.DeleteCurrentSession();
            }
            catch (Exception ex)
            {
                AddErrorLine(ex.Message);
                NotifyChanged();
                return false;
            }
            _sessionLoaded = true;
            _lastBlockedReason = null;
            ClearApprovalUi();
            lock (_stateGate)
            {
                _items.Clear();
                _attachments.Clear();
                PopulateTranscriptFromHistoryLocked(engine.History);
            }
            RefreshHistoryCore(notify: false);
            NotifyChanged();
            return true;
        }

        var store = ResolveStore();
        if (store == null) return false;
        try
        {
            store.DeleteSession(sessionId);
        }
        catch (InvalidOperationException ex)
        {
            AddErrorLine(ex.Message);
            NotifyChanged();
            return false;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            AddErrorLine(ex.Message);
            NotifyChanged();
            return false;
        }

        RefreshHistoryCore(notify: true);
        return true;
    }

    public int AddAttachments(IEnumerable<string> paths)
    {
        if (_closed || IsBusy || NeedsApproval) return 0;
        var incoming = CopilotAttachments.FromPaths(paths);
        var added = 0;
        lock (_stateGate)
        {
            foreach (var attachment in incoming)
            {
                if (_attachments.Any(item => string.Equals(item.Path, attachment.Path, StringComparison.Ordinal)))
                    continue;
                _attachments.Add(attachment);
                added++;
            }
        }
        if (added > 0)
            NotifyChanged();
        return added;
    }

    public bool RemoveAttachment(string path)
    {
        if (_closed || IsBusy || NeedsApproval) return false;
        bool removed;
        lock (_stateGate)
        {
            removed = _attachments.RemoveAll(item => string.Equals(item.Path, path, StringComparison.Ordinal)) > 0;
        }
        if (removed)
            NotifyChanged();
        return removed;
    }

    public void ClearAttachments()
    {
        bool hadItems;
        lock (_stateGate)
        {
            hadItems = _attachments.Count > 0;
            _attachments.Clear();
        }
        if (hadItems)
            NotifyChanged();
    }

    public void ToggleItemExpanded(CopilotTranscriptItem item)
    {
        lock (_stateGate)
        {
            item.IsExpanded = !item.IsExpanded;
        }
        NotifyChanged();
    }

    /// <summary>
    /// Validates permissions, configuration, and privacy consent, then sends the message through CopilotEngine.
    /// Never fakes a reply or records a sent message when disabled, unconfigured, or consent is declined.
    /// </summary>
    public async Task<bool> SendAsync(string? rawMessage, Action? onDraftAccepted = null)
    {
        _lastBlockedReason = null;
        if (_closed) return false;
        if (IsBusy || IsPreparingSend || NeedsApproval) return false;

        var trimmed = rawMessage?.Trim() ?? string.Empty;
        int attachmentCount;
        lock (_stateGate) attachmentCount = _attachments.Count;
        if (string.IsNullOrEmpty(trimmed) && attachmentCount == 0)
            return false;

        // Strict enabled check FIRST: never read credentials or prompt upgrade while disabled
        var settings = ResolveSettings();
        if (settings == null || !settings.Enabled)
        {
            _lastBlockedReason = "Copilot 未启用。";
            NotifyChanged();
            return false;
        }

        // Feature access gate (mirrors MainWindow.Copilot.cs)
        if (!_checkFeatureAccess())
        {
            _lastBlockedReason = "未授权使用 Copilot 功能。";
            NotifyChanged();
            return false;
        }

        // Configuration guard BEFORE touching transcript or store
        var status = ReadStatus();
        if (!status.Configured)
        {
            _lastBlockedReason = status.Summary;
            NotifyChanged();
            return false;
        }

        var message = string.IsNullOrEmpty(trimmed) ? DefaultAttachmentOnlyPrompt : trimmed;
        IsPreparingSend = true;
        NotifyChanged();

        CopilotEngine engine;
        try
        {
            engine = EnsureEngine();
            if (!_sessionLoaded)
            {
                _sessionLoaded = true;
                lock (_stateGate)
                {
                    PopulateTranscriptFromHistoryLocked(engine.History);
                }
            }

            if (!engine.ConsentSettings.HasMetadataConsent())
            {
                var allowed = _ensurePrivacyConsentAsync != null
                    && await _ensurePrivacyConsentAsync(engine.ConsentSettings);
                if (!allowed || !engine.ConsentSettings.HasMetadataConsent() || _closed)
                {
                    _lastBlockedReason = "已取消发送，未授予 AI 数据分享许可。";
                    return false;
                }
            }

            if (engine.PrepareForSend() is { } notice)
            {
                lock (_stateGate)
                {
                    _items.Clear();
                    _items.Add(new CopilotTranscriptItem
                    {
                        Kind = CopilotTranscriptItemKind.Assistant,
                        Text = notice
                    });
                }
                RefreshHistoryCore(notify: false);
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
                AddErrorLine(ex.Message);
            return false;
        }
        finally
        {
            IsPreparingSend = false;
            NotifyChanged();
        }

        CopilotAttachment[] attachments;
        lock (_stateGate)
        {
            attachments = [.. _attachments];
            _items.Add(new CopilotTranscriptItem
            {
                Kind = CopilotTranscriptItemKind.User,
                Text = message
            });
            if (attachments.Length > 0)
            {
                _items.Add(new CopilotTranscriptItem
                {
                    Kind = CopilotTranscriptItemKind.UserAttachments,
                    Attachments = attachments
                });
            }
            _attachments.Clear();
        }
        onDraftAccepted?.Invoke();
        RefreshHistoryCore(notify: false);
        NotifyChanged();

        var run = RunEngineAsync(engine, (onUpdate, token) => engine.SendAsync(message, attachments, onUpdate, token), allowStop: true);
        _runTask = run;
        await run;
        return true;
    }

    public async Task<bool> ApprovePlanAsync()
    {
        if (_closed || IsBusy || IsPreparingSend || _engine == null || !_engine.NeedsApproval)
            return false;

        var engine = _engine;
        try
        {
            engine.ValidatePendingApprovalRecipient();
        }
        catch (Exception ex)
        {
            if (!engine.NeedsApproval)
            {
                ClearApprovalUi();
                lock (_stateGate) _items.Clear();
            }
            AddErrorLine(ex.Message);
            RefreshHistoryCore(notify: false);
            NotifyChanged();
            return false;
        }

        RecordDecision(engine, approved: true);
        ClearApprovalUi();
        NotifyChanged();

        var run = RunEngineAsync(engine, (onUpdate, token) => engine.RespondToApprovalAsync(true, onUpdate, token), allowStop: false);
        _runTask = run;
        await run;
        return true;
    }

    public async Task<bool> RejectPlanAsync()
    {
        if (_closed || IsBusy || IsPreparingSend || _engine == null || !_engine.NeedsApproval)
            return false;

        var engine = _engine;
        RecordDecision(engine, approved: false);
        ClearApprovalUi();
        NotifyChanged();

        var run = RunEngineAsync(engine, (onUpdate, token) => engine.RespondToApprovalAsync(false, onUpdate, token), allowStop: false);
        _runTask = run;
        await run;
        return true;
    }

    public void Stop()
    {
        if (IsBusy && _allowStop)
            _runCts?.Cancel();
    }

    public void OnSettingChanged(string key)
    {
        if (string.Equals(key, CopilotSettings.EnabledKey, StringComparison.Ordinal))
        {
            var settings = ResolveSettings();
            if (settings != null && !settings.Enabled)
            {
                if (IsBusy && _allowStop)
                    _runCts?.Cancel();
            }
            else if (settings != null && settings.Enabled && !_sessionLoaded && !_closed)
            {
                EnsureSessionLoaded();
                return;
            }
            NotifyChanged();
            return;
        }

        if (key is CopilotSettings.EndpointKey or CopilotSettings.ModelKey or CopilotSettings.MetadataConsentKey)
            NotifyChanged();
    }

    public async Task CloseAsync()
    {
        _closed = true;
        if (_runTask != null && !_runTask.IsCompleted)
        {
            if (_allowStop)
                _runCts?.Cancel();
            try { await _runTask; }
            catch { }
        }
        DisposeEngine();
    }

    public void Dispose()
    {
        if (_closed && _engine == null) return;
        _closed = true;
        if (_runTask != null && !_runTask.IsCompleted)
        {
            if (_allowStop)
                _runCts?.Cancel();
            _ = _runTask.ContinueWith(_ => DisposeEngine(), TaskScheduler.Default);
            return;
        }
        DisposeEngine();
    }

    private void DisposeEngine()
    {
        var engine = Interlocked.Exchange(ref _engine, null);
        engine?.Dispose();
    }

    private async Task RunEngineAsync(
        CopilotEngine engine,
        Func<Action<AgentResponseUpdate>, CancellationToken, Task<CopilotReply>> action,
        bool allowStop)
    {
        var completedBeforeRequest = engine.CompletedOperationCount;
        using var runCts = new CancellationTokenSource();
        _runCts = runCts;
        IsBusy = true;
        _allowStop = allowStop;
        NotifyChanged();

        var trace = new CopilotRunTrace();
        var traceGate = new object();
        var rendered = new Dictionary<CopilotTraceStep, CopilotTranscriptItem>();
        var streamDirty = true;
        var streamFlushQueued = 0;

        void RenderStream()
        {
            if (_closed) return;
            var changed = false;
            lock (traceGate)
            {
                if (!streamDirty) return;
                streamDirty = false;
                lock (_stateGate)
                {
                    foreach (var step in trace.Steps)
                    {
                        if (!rendered.TryGetValue(step, out var item))
                        {
                            item = CreateStepItem(step);
                            rendered.Add(step, item);
                            _items.Add(item);
                            changed = true;
                        }
                        else
                        {
                            changed |= UpdateStepItem(item, step);
                        }
                    }
                }
            }
            if (changed)
                NotifyChanged();
        }

        void ScheduleRender()
        {
            if (_closed) return;
            if (Interlocked.Exchange(ref streamFlushQueued, 1) != 0) return;
            _dispatchToUi(() =>
            {
                Interlocked.Exchange(ref streamFlushQueued, 0);
                RenderStream();
            });
        }

        RenderStream();

        try
        {
            await action(update =>
            {
                lock (traceGate)
                {
                    trace.Apply(update);
                    streamDirty = true;
                }
                ScheduleRender();
            }, runCts.Token);

            lock (traceGate)
            {
                trace.Finish();
                streamDirty = true;
            }
            RenderStream();
        }
        catch (OperationCanceledException) when (runCts.IsCancellationRequested)
        {
            lock (traceGate)
            {
                trace.Finish(failed: true);
                streamDirty = true;
            }
            RenderStream();

            try
            {
                engine.AbandonInterruptedRun();
                if (!_closed)
                {
                    lock (_stateGate)
                    {
                        _items.Add(new CopilotTranscriptItem
                        {
                            Kind = CopilotTranscriptItemKind.Assistant,
                            Text = "已停止生成。已开启新对话；旧记录仍保留。"
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_closed)
                    AddErrorLine($"已停止生成，但无法开启新对话：{ex.Message}");
            }
        }
        catch (Exception ex)
        {
            lock (traceGate)
            {
                trace.Finish(failed: true);
                streamDirty = true;
            }
            RenderStream();

            var completedMessage = engine.LastCompletedOperationMessage;
            var error = engine.CompletedOperationCount > completedBeforeRequest
                ? $"{completedMessage}\n上述工具已成功返回，但后续处理失败：{ex.Message}"
                : ex.Message;

            if (!_closed)
                AddErrorLine(error);
            TryRecordTurn(engine, "error", error);
        }
        finally
        {
            IsBusy = false;
            _allowStop = false;
            _runCts = null;
            if (!_closed)
            {
                SynchronizeApproval();
                RefreshHistoryCore(notify: false);
                NotifyChanged();
            }
        }
    }

    private void SynchronizeApproval()
    {
        if (_engine == null || !_engine.NeedsApproval)
        {
            ClearApprovalUi();
            return;
        }

        NeedsApproval = true;
        var plan = _engine.PendingApprovalPlan;
        var destination = plan?.Capability.Impact == CapabilityImpact.DiscloseContent
            ? $"\n发送至：{_engine.PendingRecipient}"
            : string.Empty;
        ApprovalText = plan == null
            ? LocalizationText.Get("Copilot 请求执行未识别的操作。请拒绝并重新预览。")
            : LocalizationText.Get("{0}\n影响：{1}{2}\n{3}",
                plan.Summary,
                string.Join("、", plan.AffectedPaths),
                destination,
                plan.Capability.Confirmation);
        CanApprove = plan != null;
        IsHighRiskApproval = plan?.Capability.Impact is CapabilityImpact.Destructive
            or CapabilityImpact.RunScript or CapabilityImpact.InstallSoftware;
        ApproveButtonLabel = plan?.Capability.Impact switch
        {
            CapabilityImpact.DiscloseContent => LocalizationText.Get("允许发送"),
            CapabilityImpact.Destructive => LocalizationText.Get("确认删除"),
            CapabilityImpact.RunScript => LocalizationText.Get("确认运行脚本"),
            CapabilityImpact.InstallSoftware => LocalizationText.Get("确认安装"),
            _ => LocalizationText.Get("确认执行")
        };
    }

    private void ClearApprovalUi()
    {
        NeedsApproval = false;
        ApprovalText = string.Empty;
        CanApprove = false;
        IsHighRiskApproval = false;
        ApproveButtonLabel = LocalizationText.Get("确认执行");
    }

    private void RecordDecision(CopilotEngine engine, bool approved)
    {
        var description = ApprovalText;
        lock (_stateGate)
        {
            _items.Add(new CopilotTranscriptItem
            {
                Kind = CopilotTranscriptItemKind.Decision,
                Text = description,
                Approved = approved
            });
        }
        TryRecordTurn(engine, approved ? "approval-approved" : "approval-rejected", description);
    }

    private void TryRecordTurn(CopilotEngine engine, string role, string text)
    {
        var store = ResolveStore();
        if (store == null) return;
        try
        {
            store.AddTurn(engine.SessionId, role, text);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Copilot transcript persistence failed: {ex}");
        }
    }

    private void PopulateTranscriptFromHistoryLocked(IReadOnlyList<CopilotTurn> history)
    {
        _items.Clear();
        var legacyTools = new List<CopilotToolCall>();

        void FlushLegacyTools()
        {
            if (legacyTools.Count == 0) return;
            var step = new CopilotTraceStep
            {
                Kind = "tools",
                Calls = [.. legacyTools],
                Finished = true
            };
            _items.Add(CreateStepItem(step));
            legacyTools.Clear();
        }

        foreach (var turn in history)
        {
            if (turn.Role == "tool")
            {
                legacyTools.Add(new CopilotToolCall
                {
                    Name = "执行记录",
                    Detail = turn.Text,
                    Finished = true
                });
                continue;
            }
            FlushLegacyTools();
            switch (turn.Role)
            {
                case "user":
                    _items.Add(new CopilotTranscriptItem
                    {
                        Kind = CopilotTranscriptItemKind.User,
                        Text = turn.Text
                    });
                    break;
                case "user-attachments":
                    var parsed = CopilotAttachments.Parse(turn.Text);
                    if (parsed.Length > 0)
                    {
                        _items.Add(new CopilotTranscriptItem
                        {
                            Kind = CopilotTranscriptItemKind.UserAttachments,
                            Attachments = parsed
                        });
                    }
                    break;
                case "thinking":
                    _items.Add(CreateStepItem(new CopilotTraceStep
                    {
                        Kind = "thinking",
                        Text = turn.Text,
                        Finished = true
                    }));
                    break;
                case "assistant-step":
                    _items.Add(new CopilotTranscriptItem
                    {
                        Kind = CopilotTranscriptItemKind.Assistant,
                        Text = turn.Text
                    });
                    break;
                case "tool-batch":
                    if (JsonSerializer.Deserialize(turn.Text, CopilotJsonContext.Default.CopilotTraceStep) is { } batch)
                        _items.Add(CreateStepItem(batch));
                    break;
                case "error":
                    AddErrorLineLocked(turn.Text);
                    break;
                case "approval-approved":
                    _items.Add(new CopilotTranscriptItem
                    {
                        Kind = CopilotTranscriptItemKind.Decision,
                        Text = turn.Text,
                        Approved = true
                    });
                    break;
                case "approval-rejected":
                    _items.Add(new CopilotTranscriptItem
                    {
                        Kind = CopilotTranscriptItemKind.Decision,
                        Text = turn.Text,
                        Approved = false
                    });
                    break;
                default:
                    _items.Add(new CopilotTranscriptItem
                    {
                        Kind = CopilotTranscriptItemKind.Assistant,
                        Text = turn.Text
                    });
                    break;
            }
        }
        FlushLegacyTools();

        if (_items.Count == 0)
            AddWelcomeLineLocked();
    }

    private void AddWelcomeLineLocked()
    {
        _items.Add(new CopilotTranscriptItem
        {
            Kind = CopilotTranscriptItemKind.Assistant,
            Text = DefaultWelcomeMessage
        });
    }

    private void AddErrorLine(string text)
    {
        lock (_stateGate) AddErrorLineLocked(text);
    }

    private void AddErrorLineLocked(string text)
    {
        _items.Add(new CopilotTranscriptItem
        {
            Kind = CopilotTranscriptItemKind.Error,
            Text = text
        });
    }

    private static CopilotToolCallSnapshot[] SnapshotCalls(List<CopilotToolCall> calls)
    {
        if (calls.Count == 0) return [];
        var arr = new CopilotToolCallSnapshot[calls.Count];
        for (var i = 0; i < calls.Count; i++)
        {
            var c = calls[i];
            arr[i] = new CopilotToolCallSnapshot(c.CallId, c.Name, c.Detail, c.Result, c.Finished, c.Failed, c.NeedsApproval);
        }
        return arr;
    }

    private static bool IsToolsStepFinished(CopilotTraceStep step)
        => step.Finished || (step.Calls.Count > 0 && step.Calls.All(call => call.Finished));

    private static CopilotTranscriptItem CreateStepItem(CopilotTraceStep step)
    {
        if (step.Kind == "thinking")
        {
            return new CopilotTranscriptItem
            {
                Kind = CopilotTranscriptItemKind.Thinking,
                Text = step.Text,
                StepFinished = step.Finished,
                IsExpanded = !step.Finished,
                AutoCollapsed = step.Finished
            };
        }
        if (step.Kind == "assistant")
        {
            return new CopilotTranscriptItem
            {
                Kind = CopilotTranscriptItemKind.Assistant,
                Text = step.Text,
                StepFinished = step.Finished
            };
        }
        var toolsFinished = IsToolsStepFinished(step);
        return new CopilotTranscriptItem
        {
            Kind = CopilotTranscriptItemKind.Tools,
            ToolCalls = SnapshotCalls(step.Calls),
            StepFinished = toolsFinished,
            IsExpanded = !toolsFinished,
            AutoCollapsed = toolsFinished
        };
    }

    private static bool UpdateStepItem(CopilotTranscriptItem item, CopilotTraceStep step)
    {
        if (item.Kind == CopilotTranscriptItemKind.Assistant)
        {
            var changed = !string.Equals(item.Text, step.Text, StringComparison.Ordinal)
                || item.StepFinished != step.Finished;
            item.Text = step.Text;
            item.StepFinished = step.Finished;
            return changed;
        }
        if (item.Kind == CopilotTranscriptItemKind.Thinking)
        {
            var changed = !string.Equals(item.Text, step.Text, StringComparison.Ordinal)
                || item.StepFinished != step.Finished;
            item.Text = step.Text;
            item.StepFinished = step.Finished;
            if (step.Finished && !item.AutoCollapsed)
            {
                item.AutoCollapsed = true;
                item.IsExpanded = false;
                changed = true;
            }
            return changed;
        }
        if (item.Kind == CopilotTranscriptItemKind.Tools)
        {
            var finished = IsToolsStepFinished(step);
            item.ToolCalls = SnapshotCalls(step.Calls);
            item.StepFinished = finished;
            if (finished && !item.AutoCollapsed)
            {
                item.AutoCollapsed = true;
                item.IsExpanded = false;
            }
            return true;
        }
        return false;
    }

    private void NotifyChanged()
    {
        if (_closed) return;
        _dispatchToUi(() =>
        {
            if (!_closed)
                StateChanged?.Invoke();
        });
    }

    // ── Shared display formatters matching Views/CopilotThinkingCard.cs & CopilotToolGroupCard.cs ──

    public static string FormatThinkingTitle(CopilotTranscriptItem item)
        => item.StepFinished
            ? item.Text == "处理未完成"
                ? LocalizationText.Get("思考过程 · 已中断")
                : LocalizationText.Get("思考过程 · 已完成")
            : LocalizationText.Get("思考过程 · 进行中");

    public static string FormatThinkingDetail(CopilotTranscriptItem item)
        => item.Text is "思考完成" or "处理未完成"
            ? LocalizationText.Get("本次未返回思考内容")
            : string.IsNullOrWhiteSpace(item.Text)
                ? LocalizationText.Get("正在思考…")
                : item.Text;

    public static string FormatToolGroupTitle(CopilotTranscriptItem item)
    {
        var calls = item.ToolCalls;
        var finished = item.StepFinished || (calls.Count > 0 && calls.All(call => call.Finished));
        var failures = calls.Count(call => call.Failed);
        var pending = calls.Count(call => call.NeedsApproval && !call.Finished);
        return LocalizationText.Get("工具调用 · {0} 项 · ", calls.Count)
            + (failures > 0
                ? LocalizationText.Get("{0} 项失败", failures)
                : pending > 0
                    ? LocalizationText.Get("待确认")
                    : finished
                        ? LocalizationText.Get("已完成")
                        : LocalizationText.Get("执行中"));
    }

    public static (string Name, string Detail) FormatToolLabel(CopilotToolCallSnapshot call)
    {
        if (call.Name == "执行记录")
        {
            var separator = call.Detail.IndexOf('：');
            if (separator > 0)
                return (call.Detail[..separator], call.Detail[(separator + 1)..].Trim());
            return (call.Name, call.Detail);
        }
        var name = call.Name switch
        {
            "SearchCapabilities" => "搜索可用能力",
            "DescribeCapability" => "查看能力说明",
            "ReadArtifact" => "读取会话产物",
            "SaveClassificationProposal" => "保存分类方案",
            "CallReadOnly" => "调用只读能力",
            "PreviewOperation" => "预览操作",
            "ExecuteApprovedPlan" => "执行已批准操作",
            _ => call.Name
        };
        return (name, call.Detail);
    }

    public static string FormatToolResult(CopilotToolCallSnapshot call)
        => call.NeedsApproval && !call.Finished
            ? "等待确认"
            : !call.Finished
                ? "正在调用…"
                : call.Result;
}
