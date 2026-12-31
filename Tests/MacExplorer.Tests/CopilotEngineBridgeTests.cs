using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Copilot;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using CompatMainWindow = MacExplorer.Views.MainWindow;

namespace MacExplorer.AwAUI.Tests;

[CollectionDefinition("CopilotEngineBridge", DisableParallelization = true)]
public sealed class CopilotEngineBridgeCollection;

[Collection("CopilotEngineBridge")]
public sealed class CopilotEngineBridgeTests
{
    [Fact]
    public async Task DisabledCopilot_IsLazy_DoesNotReadCredentialsOrCreateEngine_AndRefusesSend()
    {
        using var env = new CopilotBridgeTestHarness(enabled: false, apiKey: "sk-secret-key", consentGranted: true);

        var conversation = env.CreateConversation();
        Assert.False(conversation.HasEngine);

        conversation.EnsureSessionLoaded();
        Assert.False(conversation.HasEngine);

        var status = conversation.ReadStatus();
        Assert.False(status.Enabled);
        Assert.False(status.HasApiKey);
        Assert.False(status.Configured);

        var sent = await conversation.SendAsync("帮我列出文件");
        Assert.False(sent);
        Assert.False(conversation.HasEngine);
        Assert.Equal(0, env.Transport.RequestCount);
        Assert.Empty(env.Store.ListSessions());
        Assert.DoesNotContain(conversation.Items, item => item.Text.Contains("已收到指令", StringComparison.Ordinal));
        Assert.DoesNotContain(conversation.Items, item => item.Kind == CopilotTranscriptItemKind.User);

        // Once enabled, status reads the saved credential cleanly.
        env.Settings.Enabled = true;
        var enabledStatus = conversation.ReadStatus();
        Assert.True(enabledStatus.Enabled);
        Assert.True(enabledStatus.HasApiKey);
        Assert.True(enabledStatus.Configured);
    }

    [Fact]
    public async Task UnconfiguredCopilot_RefusesSend_WithoutFakingReplyOrPersistingTurn()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: null, consentGranted: true);
        var conversation = env.CreateConversation();
        conversation.EnsureSessionLoaded();

        var status = conversation.ReadStatus();
        Assert.True(status.Enabled);
        Assert.False(status.HasApiKey);
        Assert.False(status.Configured);

        var draftAccepted = false;
        var sent = await conversation.SendAsync("整理桌面", () => draftAccepted = true);
        Assert.False(sent);
        Assert.False(draftAccepted);
        Assert.Equal(0, env.Transport.RequestCount);
        Assert.DoesNotContain(conversation.Items, item => item.Kind == CopilotTranscriptItemKind.User);
        Assert.DoesNotContain(conversation.Items, item => item.Text.Contains("已收到指令", StringComparison.Ordinal));
        Assert.Empty(env.Store.GetTurns(conversation.ActiveSessionId!));

        // Non-loopback HTTP endpoint must also be rejected before sending.
        env.Credentials.Save("sk-fake-key");
        env.Settings.Endpoint = "http://example.com/v1";
        Assert.False(conversation.ReadStatus().Configured);
        Assert.False(await conversation.SendAsync("整理桌面"));
        Assert.Equal(0, env.Transport.RequestCount);
    }

    [Fact]
    public async Task FeatureAccessDenied_BlocksSendWithoutCallingModelOrPersisting()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        var conversation = env.CreateConversation(checkFeatureAccess: () => false);

        var sent = await conversation.SendAsync("你好");
        Assert.False(sent);
        Assert.False(conversation.HasEngine);
        Assert.Equal(0, env.Transport.RequestCount);
        Assert.Empty(env.Store.ListSessions());
    }

    [Fact]
    public async Task PrivacyConsent_Declined_BlocksSendAndPreservesDraftAndAttachments()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: false);
        var sampleFile = env.CreateTempFile("note.txt", "hello");
        var consentPrompts = 0;

        var conversation = env.CreateConversation(ensurePrivacyConsentAsync: _ =>
        {
            consentPrompts++;
            return Task.FromResult(false);
        });
        conversation.AddAttachments([sampleFile]);

        var draftAccepted = false;
        var sent = await conversation.SendAsync("总结文件", () => draftAccepted = true);

        Assert.False(sent);
        Assert.False(draftAccepted);
        Assert.Equal(1, consentPrompts);
        Assert.Equal(0, env.Transport.RequestCount);
        Assert.Single(conversation.PendingAttachments);
        Assert.DoesNotContain(conversation.Items, item => item.Kind == CopilotTranscriptItemKind.User);
        Assert.Empty(env.Store.GetTurns(conversation.ActiveSessionId!));
    }

    [Fact]
    public async Task SendAsync_StreamsRealAssistantReply_AndPersistsToStore()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: false);
        env.Transport.EnqueueSse(BuildTextSse("chatcmpl-stream-1", "你好，", "这是来自真实 CopilotEngine 的流式回复。"));

        var consentPrompts = 0;
        var stateChanges = 0;
        var conversation = env.CreateConversation(ensurePrivacyConsentAsync: settings =>
        {
            consentPrompts++;
            settings.AllowMetadataSharing();
            return Task.FromResult(true);
        });
        conversation.StateChanged += () => Interlocked.Increment(ref stateChanges);

        var draftAccepted = false;
        var sent = await conversation.SendAsync("帮我看看当前目录", () => draftAccepted = true);

        Assert.True(sent);
        Assert.True(draftAccepted);
        Assert.Equal(1, consentPrompts);
        Assert.Equal(1, env.Transport.RequestCount);
        Assert.True(stateChanges >= 2);
        Assert.False(conversation.IsBusy);

        var items = conversation.Items;
        Assert.Contains(items, i => i.Kind == CopilotTranscriptItemKind.User && i.Text == "帮我看看当前目录");
        Assert.Contains(items, i => i.Kind == CopilotTranscriptItemKind.Assistant && i.Text == "你好，这是来自真实 CopilotEngine 的流式回复。");
        Assert.DoesNotContain(items, i => i.Text.Contains("已收到指令", StringComparison.Ordinal));

        var thinking = items.FirstOrDefault(i => i.Kind == CopilotTranscriptItemKind.Thinking);
        Assert.NotNull(thinking);
        Assert.True(thinking!.StepFinished);
        Assert.False(thinking.IsExpanded);

        var turns = env.Store.GetTurns(conversation.ActiveSessionId!);
        Assert.Contains(turns, t => t.Role == "user" && t.Text == "帮我看看当前目录");
        Assert.Contains(turns, t => t.Role == "assistant-step" && t.Text == "你好，这是来自真实 CopilotEngine 的流式回复。");
    }

    [Fact]
    public async Task ReadOnlyToolCall_InvokesActivePaneAndRegistry_AndProjectsToolCard()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        var activePaneCalls = 0;

        env.Transport.EnqueueSse(BuildToolCallSse(
            "chatcmpl-ro-1",
            "call_ro_1",
            "CallReadOnly",
            """{"id":"file.list","argumentsJson":"{\"path\":\"/tmp\"}"}"""));
        env.Transport.EnqueueSse(BuildTextSse("chatcmpl-ro-2", "已列出目标目录中的文件。"));

        var conversation = env.CreateConversation(activePaneProvider: () =>
        {
            Interlocked.Increment(ref activePaneCalls);
            return null;
        });

        var sent = await conversation.SendAsync("列出文件");

        Assert.True(sent);
        Assert.Equal(2, env.Transport.RequestCount);
        Assert.True(activePaneCalls > 0);
        Assert.Single(env.Capabilities.ReadCalls);
        Assert.Equal("file.list", env.Capabilities.ReadCalls[0].Id);

        var toolCard = conversation.Items.FirstOrDefault(i => i.Kind == CopilotTranscriptItemKind.Tools);
        Assert.NotNull(toolCard);
        Assert.True(toolCard!.StepFinished);
        Assert.False(toolCard.IsExpanded);
        Assert.Single(toolCard.ToolCalls);
        Assert.Equal("CallReadOnly", toolCard.ToolCalls[0].Name);
        Assert.True(toolCard.ToolCalls[0].Finished);
        Assert.False(toolCard.ToolCalls[0].Failed);

        Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.Assistant && i.Text == "已列出目标目录中的文件。");
        Assert.Contains(env.Store.GetTurns(conversation.ActiveSessionId!), t => t.Role == "tool-batch");
    }

    [Fact]
    public async Task ApprovalFlow_Approve_ExecutesPlan_AndPersistsDecision()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        var targetFile = env.CreateTempFile("obsolete.txt", "bye");
        env.Capabilities.NextPlan = new CapabilityPlan(
            "plan-del-1",
            env.Capabilities.Find("file.trash")!,
            JsonSerializer.Serialize(new { path = targetFile }),
            "移到废纸篓：obsolete.txt",
            [targetFile],
            DateTimeOffset.UtcNow);

        env.Transport.EnqueueSse(BuildToolCallSse(
            "chatcmpl-ap-1",
            "call_preview_1",
            "PreviewOperation",
            JsonSerializer.Serialize(new
            {
                id = "file.trash",
                argumentsJson = JsonSerializer.Serialize(new { path = targetFile })
            })));
        env.Transport.EnqueueSse(BuildToolCallSse(
            "chatcmpl-ap-2",
            "call_exec_1",
            "ExecuteApprovedPlan",
            """{"planId":"plan-del-1"}"""));
        env.Transport.EnqueueSse(BuildTextSse("chatcmpl-ap-3", "已将 obsolete.txt 移到废纸篓。"));

        var conversation = env.CreateConversation();
        var sent = await conversation.SendAsync("删除 obsolete.txt");

        Assert.True(sent);
        Assert.True(conversation.NeedsApproval);
        Assert.True(conversation.CanApprove);
        Assert.True(conversation.IsHighRiskApproval);
        Assert.False(conversation.CanEditInput);
        Assert.Contains("移到废纸篓：obsolete.txt", conversation.ApprovalText);
        Assert.Contains(targetFile, conversation.ApprovalText);
        Assert.Empty(env.Capabilities.ExecutedPlanIds);

        // Sending another message is blocked while approval is pending.
        Assert.False(await conversation.SendAsync("顺便做别的事"));

        var approved = await conversation.ApprovePlanAsync();
        Assert.True(approved);
        Assert.False(conversation.NeedsApproval);
        Assert.True(conversation.CanEditInput);
        Assert.Equal(["plan-del-1"], env.Capabilities.ExecutedPlanIds);
        Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.Decision && i.Approved);
        Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.Assistant && i.Text == "已将 obsolete.txt 移到废纸篓。");
        Assert.Contains(env.Store.GetTurns(conversation.ActiveSessionId!), t => t.Role == "approval-approved");
    }

    [Fact]
    public async Task ApprovalFlow_Reject_CancelsPlanWithoutExecution()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        var targetFile = env.CreateTempFile("keep.txt", "keep");
        env.Capabilities.NextPlan = new CapabilityPlan(
            "plan-rej-1",
            env.Capabilities.Find("file.trash")!,
            JsonSerializer.Serialize(new { path = targetFile }),
            "移到废纸篓：keep.txt",
            [targetFile],
            DateTimeOffset.UtcNow);

        env.Transport.EnqueueSse(BuildToolCallSse(
            "chatcmpl-rj-1",
            "call_preview_2",
            "PreviewOperation",
            JsonSerializer.Serialize(new
            {
                id = "file.trash",
                argumentsJson = JsonSerializer.Serialize(new { path = targetFile })
            })));
        env.Transport.EnqueueSse(BuildToolCallSse(
            "chatcmpl-rj-2",
            "call_exec_2",
            "ExecuteApprovedPlan",
            """{"planId":"plan-rej-1"}"""));
        env.Transport.EnqueueSse(BuildTextSse("chatcmpl-rj-3", "已取消删除操作。"));

        var conversation = env.CreateConversation();
        await conversation.SendAsync("删除 keep.txt");
        Assert.True(conversation.NeedsApproval);

        var rejected = await conversation.RejectPlanAsync();
        Assert.True(rejected);
        Assert.False(conversation.NeedsApproval);
        Assert.True(conversation.CanEditInput);
        Assert.Empty(env.Capabilities.ExecutedPlanIds);
        Assert.Contains("plan-rej-1", env.Capabilities.CancelledPlanIds);
        Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.Decision && !i.Approved);
        Assert.Contains(env.Store.GetTurns(conversation.ActiveSessionId!), t => t.Role == "approval-rejected");
    }

    [Fact]
    public async Task ApprovalFlow_RecipientChangedBeforeApprove_InvalidatesPlanAndStartsNewSession()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        var targetFile = env.CreateTempFile("guard.txt", "data");
        env.Capabilities.NextPlan = new CapabilityPlan(
            "plan-guard-1",
            env.Capabilities.Find("file.trash")!,
            JsonSerializer.Serialize(new { path = targetFile }),
            "移到废纸篓：guard.txt",
            [targetFile],
            DateTimeOffset.UtcNow);

        env.Transport.EnqueueSse(BuildToolCallSse(
            "chatcmpl-gd-1",
            "call_preview_3",
            "PreviewOperation",
            JsonSerializer.Serialize(new
            {
                id = "file.trash",
                argumentsJson = JsonSerializer.Serialize(new { path = targetFile })
            })));
        env.Transport.EnqueueSse(BuildToolCallSse(
            "chatcmpl-gd-2",
            "call_exec_3",
            "ExecuteApprovedPlan",
            """{"planId":"plan-guard-1"}"""));

        var conversation = env.CreateConversation();
        await conversation.SendAsync("删除 guard.txt");
        var oldSessionId = conversation.ActiveSessionId!;
        Assert.True(conversation.NeedsApproval);

        // Switch model recipient before clicking Approve.
        env.Settings.Model = "another-model";

        var approved = await conversation.ApprovePlanAsync();
        Assert.False(approved);
        Assert.False(conversation.NeedsApproval);
        Assert.NotEqual(oldSessionId, conversation.ActiveSessionId);
        Assert.Empty(env.Capabilities.ExecutedPlanIds);
        Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.Error && i.Text.Contains("模型接收方已改变", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stop_CancelsInFlightSend_AbandonsRunAndStartsNewSession()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        env.Transport.EnqueueHandler(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var conversation = env.CreateConversation();
        conversation.EnsureSessionLoaded();
        var originalSessionId = conversation.ActiveSessionId!;

        var sendTask = conversation.SendAsync("长任务请求");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(conversation.IsBusy);
        Assert.True(conversation.CanStop);

        conversation.Stop();
        var sent = await sendTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(sent);
        Assert.False(conversation.IsBusy);
        Assert.NotEqual(originalSessionId, conversation.ActiveSessionId);
        Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.Assistant && i.Text.Contains("已停止生成", StringComparison.Ordinal));
        Assert.Contains(env.Store.GetTurns(originalSessionId), t => t.Role == "error" && t.Text.Contains("本次响应已中断", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Attachments_Deduplicated_AndAttachmentOnlySendPersistsAndForwardsPaths()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        var tempFile = env.CreateTempFile("report.md", "# Report");
        env.Transport.EnqueueSse(BuildTextSse("chatcmpl-att-1", "已收到附件路径。"));

        var conversation = env.CreateConversation();
        Assert.Equal(1, conversation.AddAttachments([tempFile, tempFile]));
        Assert.Single(conversation.PendingAttachments);

        Assert.True(conversation.RemoveAttachment(tempFile));
        Assert.Empty(conversation.PendingAttachments);

        Assert.Equal(1, conversation.AddAttachments([tempFile]));
        var sent = await conversation.SendAsync("   ");

        Assert.True(sent);
        Assert.Empty(conversation.PendingAttachments);
        Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.User && i.Text == CopilotConversation.DefaultAttachmentOnlyPrompt);
        Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.UserAttachments && i.Attachments.Any(a => a.Path == tempFile));

        var sentBody = Assert.Single(env.Transport.RequestBodies);
        Assert.Contains("report.md", sentBody, StringComparison.Ordinal);

        var turns = env.Store.GetTurns(conversation.ActiveSessionId!);
        Assert.Contains(turns, t => t.Role == "user-attachments" && t.Text.Contains("report.md", StringComparison.Ordinal));
    }

    [Fact]
    public async Task History_NewSwitchAndDeleteSession_RestoresPersistedTurns()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        env.Transport.EnqueueSse(BuildTextSse("chatcmpl-h-1", "第一轮回复"));
        env.Transport.EnqueueSse(BuildTextSse("chatcmpl-h-2", "第二轮回复"));

        var conversation = env.CreateConversation();
        await conversation.SendAsync("第一个会话");
        var sessionA = conversation.ActiveSessionId!;

        Assert.True(conversation.NewSession());
        var sessionB = conversation.ActiveSessionId!;
        Assert.NotEqual(sessionA, sessionB);

        await conversation.SendAsync("第二个会话");
        Assert.True(conversation.Sessions.Count >= 2);

        Assert.True(conversation.SwitchSession(sessionA));
        Assert.Equal(sessionA, conversation.ActiveSessionId);
        Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.User && i.Text == "第一个会话");
        Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.Assistant && i.Text == "第一轮回复");

        Assert.True(conversation.DeleteSession(sessionB));
        Assert.DoesNotContain(conversation.Sessions, s => s.Id == sessionB);

        Assert.True(conversation.DeleteSession(sessionA));
        Assert.NotEqual(sessionA, conversation.ActiveSessionId);
    }

    [Fact]
    public async Task ErrorAfterCompletedTool_ReportsCompletedOperationAndPersistsErrorTurn()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        var targetFile = env.CreateTempFile("done.txt", "ok");
        env.Capabilities.NextPlan = new CapabilityPlan(
            "plan-err-1",
            env.Capabilities.Find("file.trash")!,
            JsonSerializer.Serialize(new { path = targetFile }),
            "移到废纸篓：done.txt",
            [targetFile],
            DateTimeOffset.UtcNow);
        env.Capabilities.NextApprovedResult = new CapabilityResult(true, "已成功移到废纸篓：done.txt");

        env.Transport.EnqueueSse(BuildToolCallSse(
            "chatcmpl-er-1",
            "call_prev_e1",
            "PreviewOperation",
            JsonSerializer.Serialize(new
            {
                id = "file.trash",
                argumentsJson = JsonSerializer.Serialize(new { path = targetFile })
            })));
        env.Transport.EnqueueSse(BuildToolCallSse(
            "chatcmpl-er-2",
            "call_exec_e1",
            "ExecuteApprovedPlan",
            """{"planId":"plan-err-1"}"""));
        env.Transport.EnqueueHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":{"message":"invalid upstream request"}}""", Encoding.UTF8, "application/json")
        }));

        var conversation = env.CreateConversation();
        await conversation.SendAsync("删除 done.txt");
        Assert.True(conversation.NeedsApproval);

        await conversation.ApprovePlanAsync();

        var errItem = conversation.Items.LastOrDefault(i => i.Kind == CopilotTranscriptItemKind.Error);
        Assert.NotNull(errItem);
        Assert.Contains("已成功移到废纸篓：done.txt", errItem!.Text, StringComparison.Ordinal);
        Assert.Contains("上述工具已成功返回，但后续处理失败", errItem.Text, StringComparison.Ordinal);
        Assert.Contains(env.Store.GetTurns(conversation.ActiveSessionId!), t => t.Role == "error");
    }

    [Fact]
    public async Task PanelView_PreservesConstructors_ExposesActivePane_AndReleasesLeaseOnCloseAsync()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);

        // Verify all legacy constructor signatures + ActivePane property.
        var p1 = new CopilotPanelView(() => { });
        var p2 = new CopilotPanelView(() => { }, env.Services);
        var p3 = new CopilotPanelView(() => { }, env.Services, () => { });
        p3.ActivePane = () => null;
        Assert.NotNull(p1);
        Assert.NotNull(p2);
        Assert.NotNull(p3.ActivePane);
        Assert.False(p3.Conversation.HasEngine);

        // Lazily initialize via panel conversation, verify session lease is held, then released on CloseAsync.
        p3.Conversation.EnsureSessionLoaded();
        var leasedSessionId = p3.Conversation.ActiveSessionId;
        Assert.NotNull(leasedSessionId);
        Assert.False(env.Store.TryAcquireSession(leasedSessionId!, "other-window-owner"));

        await p3.CloseAsync();
        Assert.False(p3.Conversation.HasEngine);
        Assert.True(env.Store.TryAcquireSession(leasedSessionId!, "other-window-owner"));
        env.Store.ReleaseSession(leasedSessionId!, "other-window-owner");
    }

    [Fact]
    public async Task ModelChangedBetweenTurns_StartsNewSessionWithNotice_AndPreservesOldHistory()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        env.Transport.EnqueueSse(BuildTextSse("chatcmpl-b-1", "旧模型回复"));
        env.Transport.EnqueueSse(BuildTextSse("chatcmpl-b-2", "新模型回复"));

        var conversation = env.CreateConversation();
        Assert.True(await conversation.SendAsync("第一句"));
        var oldSessionId = conversation.ActiveSessionId!;

        env.Settings.Model = "fake-model-v2";

        Assert.True(await conversation.SendAsync("第二句"));
        var newSessionId = conversation.ActiveSessionId!;

        Assert.NotEqual(oldSessionId, newSessionId);
        Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.Assistant && i.Text.Contains("接收方配置已变化", StringComparison.Ordinal));
        Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.Assistant && i.Text == "新模型回复");
        Assert.Contains(env.Store.GetTurns(oldSessionId), t => t.Role == "assistant-step" && t.Text == "旧模型回复");
    }

    [Fact]
    public void PanelView_CloseReopen_PreservesDraftAttachmentsAndConversation()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        var tempFile = env.CreateTempFile("draft-note.txt", "keep");
        var panel = env.CreatePanel();
        InvokeLifecycle(panel, "OnMount");
        try
        {
            Assert.True(panel.Conversation.HasEngine);
            var engine = panel.Conversation.EngineForTesting;
            Assert.NotNull(engine);

            var input = Assert.IsType<TextArea>(FindDescendant<TextArea>(BuildNode(panel)));
            input.OnInput!(new InputEvent("input", "第一行\n第二行"));
            Assert.Equal(1, panel.Conversation.AddAttachments([tempFile]));

            panel.SetOpen(false);
            var hiddenTree = Assert.IsType<Div>(BuildNode(panel));
            Assert.Contains("display:none", hiddenTree.Style.Text ?? "");
            Assert.False(panel.IsOpen);
            Assert.False(panel.Conversation.IsClosed);
            Assert.Same(engine, panel.Conversation.EngineForTesting);
            Assert.Contains(panel.Conversation.PendingAttachments, a => a.Path == tempFile);

            panel.SetOpen(true);
            var reopenedTree = Assert.IsType<Div>(BuildNode(panel));
            Assert.DoesNotContain("display:none", reopenedTree.Style.Text ?? "");
            var reopenedInput = Assert.IsType<TextArea>(FindDescendant<TextArea>(reopenedTree));
            Assert.Equal("第一行\n第二行", reopenedInput.Value);
            var texts = new List<string>();
            CollectTexts(reopenedTree, texts);
            Assert.Contains(texts, t => t.Contains("draft-note.txt", StringComparison.Ordinal));
        }
        finally
        {
            InvokeLifecycle(panel, "OnUnmount");
        }
    }

    [Fact]
    public async Task PanelView_CloseReopen_PreservesPendingApprovalCard()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        var targetFile = env.CreateTempFile("keep-me.txt", "data");
        env.Capabilities.NextPlan = new CapabilityPlan(
            "plan-panel-1",
            env.Capabilities.Find("file.trash")!,
            JsonSerializer.Serialize(new { path = targetFile }),
            "移到废纸篓：keep-me.txt",
            [targetFile],
            DateTimeOffset.UtcNow);
        env.Transport.EnqueueSse(BuildToolCallSse(
            "chatcmpl-panel-1",
            "call_panel_1",
            "PreviewOperation",
            JsonSerializer.Serialize(new
            {
                id = "file.trash",
                argumentsJson = JsonSerializer.Serialize(new { path = targetFile })
            })));
        env.Transport.EnqueueSse(BuildToolCallSse(
            "chatcmpl-panel-2",
            "call_panel_2",
            "ExecuteApprovedPlan",
            """{"planId":"plan-panel-1"}"""));

        var panel = env.CreatePanel();
        InvokeLifecycle(panel, "OnMount");
        try
        {
            Assert.True(await panel.Conversation.SendAsync("删除 keep-me.txt").WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(panel.Conversation.NeedsApproval);
            var engine = panel.Conversation.EngineForTesting;
            Assert.NotNull(engine);

            panel.SetOpen(false);
            _ = BuildNode(panel);
            Assert.True(panel.Conversation.NeedsApproval);
            Assert.Same(engine, panel.Conversation.EngineForTesting);
            Assert.False(panel.Conversation.IsClosed);

            panel.SetOpen(true);
            var tree = Assert.IsType<Div>(BuildNode(panel));
            Assert.True(HasClassInTree(tree, "copilot-approval-card"));
            var texts = new List<string>();
            CollectTexts(tree, texts);
            Assert.Contains(texts, t => t.Contains("移到废纸篓：keep-me.txt", StringComparison.Ordinal));
        }
        finally
        {
            InvokeLifecycle(panel, "OnUnmount");
        }
    }

    [Fact]
    public async Task PanelView_CloseReopen_KeepsRunningSessionAlive()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Transport.EnqueueHandler(async (_, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BuildTextSse("chatcmpl-running", "运行完成"), Encoding.UTF8, "text/event-stream")
            };
        });

        var panel = env.CreatePanel();
        InvokeLifecycle(panel, "OnMount");
        try
        {
            var conversation = panel.Conversation;
            var sendTask = conversation.SendAsync("长任务");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(conversation.IsBusy);
            var runTask = conversation.RunTaskForTesting;
            var engine = conversation.EngineForTesting;
            Assert.NotNull(runTask);
            Assert.NotNull(engine);

            panel.SetOpen(false);
            _ = BuildNode(panel);
            panel.SetOpen(true);
            _ = BuildNode(panel);

            Assert.True(conversation.IsBusy);
            Assert.Same(runTask, conversation.RunTaskForTesting);
            Assert.Same(engine, conversation.EngineForTesting);
            Assert.False(conversation.IsClosed);

            release.SetResult();
            Assert.True(await sendTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(conversation.IsBusy);
            Assert.Contains(conversation.Items, i => i.Kind == CopilotTranscriptItemKind.Assistant && i.Text == "运行完成");
        }
        finally
        {
            InvokeLifecycle(panel, "OnUnmount");
        }
    }

    [Fact]
    public void PanelView_OpenRequestsInputFocus_UsesMultilineTextArea_AndShiftEnterNewline()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        var panel = env.CreatePanel();
        var focusRequests = 0;
        panel.FocusInputOverrideForTests = () => focusRequests++;
        panel.SetOpen(false);
        panel.SetOpen(true);
        Assert.Equal(1, focusRequests);

        var tree = Assert.IsType<Div>(BuildNode(panel));
        var input = Assert.IsType<TextArea>(FindDescendant<TextArea>(tree));
        Assert.Contains("min-height:50px", input.Style.Text ?? "");
        Assert.Contains("max-height:118px", input.Style.Text ?? "");
        Assert.NotNull(input.Ref);

        input.OnInput!(new InputEvent("input", "第一行"));
        tree = Assert.IsType<Div>(BuildNode(panel));
        input = Assert.IsType<TextArea>(FindDescendant<TextArea>(tree));
        Assert.Equal("第一行", input.Value);

        var shiftEnter = MakeKeyEvent("Enter", KeyModifiers.Shift);
        input.OnKeyDown!(shiftEnter);
        Assert.False(shiftEnter.DefaultPrevented);
        Assert.False(shiftEnter.IsPropagationStopped);

        input.OnInput!(new InputEvent("input", ""));
        tree = Assert.IsType<Div>(BuildNode(panel));
        input = Assert.IsType<TextArea>(FindDescendant<TextArea>(tree));
        var enter = MakeKeyEvent("Enter");
        input.OnKeyDown!(enter);
        Assert.True(enter.DefaultPrevented);
        Assert.True(enter.IsPropagationStopped);
        Assert.Equal(0, env.Transport.RequestCount);
    }

    [Fact]
    public async Task MainShellView_CopilotOpenRequiresFeatureAccess_AndRoutesUpgrade()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        using var scope = new ShellTestScope();
        scope.TrackAccess(await CreateFreeAccessAsync());
        var (shell, _) = scope.CreateShell(env.Services, "/virtual/copilot-gate");
        await shell.RestoredFolderTabsTask;

        InvokeNonPublicVoid(shell, "ToggleCopilot");
        await WaitUntilAsync(() => shell.IsSubscriptionOpenForTests);

        Assert.False(GetNonPublicField<bool>(shell, "_showCopilot"));
        Assert.Null(GetNonPublicField<CopilotPanelView?>(shell, "_copilotPanelView"));
        Assert.True(shell.IsSubscriptionOpenForTests);
        Assert.Equal(PremiumFeature.Copilot, shell.RequestedSubscriptionFeatureForTests);
        Assert.Equal(1, shell.SubscriptionRequestCountForTests);
    }

    [Fact]
    public async Task MainShellView_CopilotToggle_KeepsPanelInstance_FocusAndDataContext()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        using var scope = new ShellTestScope();
        scope.TrackAccess(new FeatureAccessService(subscription: null, store: null, enabled: false));
        var (shell, vm) = scope.CreateShell(env.Services, "/virtual/copilot-open");
        await shell.RestoredFolderTabsTask;
        var restoreFocusCalls = 0;
        shell.CopilotFocusRestoreOverrideForTests = () => restoreFocusCalls++;

        InvokeNonPublicVoid(shell, "ToggleCopilot");
        Assert.True(GetNonPublicField<bool>(shell, "_showCopilot"));
        var panel = GetNonPublicField<CopilotPanelView?>(shell, "_copilotPanelView");
        Assert.NotNull(panel);
        Assert.True(panel!.IsOpen);
        Assert.False(shell.IsSubscriptionOpenForTests);
        Assert.Equal(0, restoreFocusCalls);

        InvokeNonPublicVoid(shell, "ToggleCopilot");
        Assert.False(GetNonPublicField<bool>(shell, "_showCopilot"));
        Assert.Same(panel, GetNonPublicField<CopilotPanelView?>(shell, "_copilotPanelView"));
        Assert.False(panel.IsOpen);
        Assert.False(panel.Conversation.IsClosed);
        Assert.Equal(1, restoreFocusCalls);

        InvokeNonPublicVoid(shell, "ToggleCopilot");
        Assert.True(GetNonPublicField<bool>(shell, "_showCopilot"));
        Assert.Same(panel, GetNonPublicField<CopilotPanelView?>(shell, "_copilotPanelView"));
        Assert.True(panel.IsOpen);

        var compatWindow = new CompatMainWindow();
        shell.AttachOwnerWindow(compatWindow);
        Assert.Same(vm, compatWindow.DataContext);
    }

    [Fact]
    public async Task MainShellView_CopilotPermissionLoss_HidesPanelWithoutDisposingConversation()
    {
        using var env = new CopilotBridgeTestHarness(enabled: true, apiKey: "sk-fake-key", consentGranted: true);
        using var scope = new ShellTestScope();
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(now);
        var trial = new AppTrialRecord(now, now.AddHours(1), SubscriberSeen: false, Notices: 0, EligibilityConfirmed: true);
        var access = new FeatureAccessService(subscription: null, store: new FakeTrialStore(trial), enabled: true, time: time);
        await access.StartAsync();
        Assert.Equal(FeatureAccessState.AppTrial, access.Snapshot.State);
        scope.TrackAccess(access);
        var (shell, _) = scope.CreateShell(env.Services, "/virtual/copilot-loss");
        await shell.RestoredFolderTabsTask;

        InvokeLifecycle(shell, "OnMount");
        try
        {
            Assert.Same(FeatureAccess.Current, GetNonPublicField<FeatureAccessService?>(shell, "_subscribedFeatureAccess"));
            InvokeNonPublicVoid(shell, "ToggleCopilot");
            var panel = GetNonPublicField<CopilotPanelView?>(shell, "_copilotPanelView");
            Assert.NotNull(panel);
            Assert.True(panel!.IsOpen);

            time.Now = now.AddHours(2);
            access.Refresh();

            Assert.Equal(FeatureAccessState.Free, access.Snapshot.State);
            Assert.False(GetNonPublicField<bool>(shell, "_showCopilot"));
            Assert.False(panel.IsOpen);
            Assert.False(panel.Conversation.IsClosed);
            Assert.Same(panel, GetNonPublicField<CopilotPanelView?>(shell, "_copilotPanelView"));
        }
        finally
        {
            InvokeLifecycle(shell, "OnUnmount");
        }
    }

    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    private static Node BuildNode(Component component)
        => (Node)(ComponentBuildMethod.Invoke(component, null)
            ?? throw new InvalidOperationException($"{component.GetType().Name}.Build() returned null."));

    private static T? FindDescendant<T>(Node? node) where T : Node
    {
        if (node == null) return null;
        if (node is T match) return match;
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                if (FindDescendant<T>(child) is { } found) return found;
        }
        return null;
    }

    private static void CollectTexts(Node? node, List<string> texts)
    {
        if (node is TextNode text && !string.IsNullOrEmpty(text.Text))
            texts.Add(text.Text);
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                CollectTexts(child, texts);
        }
    }

    private static bool HasClassInTree(Node? node, string className)
    {
        if (node is ElementNode el)
        {
            if ((el.Class.Text ?? "")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Contains(className, StringComparer.Ordinal))
                return true;
            foreach (var child in el.Children)
                if (HasClassInTree(child, className)) return true;
        }
        return false;
    }

    private static void InvokeLifecycle(Component component, string methodName)
        => component.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(component, null);

    private static void InvokeNonPublicVoid(object target, string methodName, params object?[] args)
        => target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private static T GetNonPublicField<T>(object target, string fieldName)
        => (T)target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static KeyEvent MakeKeyEvent(string key, KeyModifiers modifiers = KeyModifiers.None)
    {
        var evt = new KeyEvent("keydown");
        SetEventField(evt, "Key", key);
        SetEventField(evt, "Modifiers", modifiers);
        return evt;
    }

    private static void SetEventField<T>(T evt, string name, object? value) where T : notnull
    {
        var type = typeof(T);
        var prop = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop?.CanWrite == true)
        {
            prop.SetValue(evt, value);
            return;
        }
        var backing = type.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (backing != null)
        {
            backing.SetValue(evt, value);
            return;
        }
        throw new InvalidOperationException($"Cannot set {name} on {type.Name}");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
            await Task.Delay(15);
    }

    private static async Task<FeatureAccessService> CreateFreeAccessAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var expired = new AppTrialRecord(
            now.AddDays(-10),
            now.AddDays(-3),
            SubscriberSeen: false,
            Notices: 0,
            EligibilityConfirmed: true);
        var access = new FeatureAccessService(subscription: null, store: new FakeTrialStore(expired), enabled: true);
        await access.StartAsync();
        Assert.Equal(FeatureAccessState.Free, access.Snapshot.State);
        return access;
    }

    // ── Offline test doubles (zero network, zero real user data) ──

    private sealed class FakeTrialStore(AppTrialRecord record) : IAppTrialStore
    {
        private AppTrialRecord _record = record;
        public AppTrialRecord LoadOrCreate(DateTimeOffset firstReadyAt) => _record;
        public void Save(AppTrialRecord record) => _record = record;
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class InMemoryFileService : IFileService
    {
        private readonly Dictionary<string, IReadOnlyList<FileSystemEntry>> _directories = new(StringComparer.Ordinal);
        public string HomeDirectory => "/virtual/home";
        public string RootDirectory => "/virtual";
        public string TrashDirectory { get; init; } = "/virtual/trash";

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult(_directories.TryGetValue(path, out var entries) ? entries : (IReadOnlyList<FileSystemEntry>)[]);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path,
            int batchSize = 256,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(false);
        public Task<string> CreateFolderAsync(string parentPath, string name) => Task.FromResult(CombinePath(parentPath, name));
        public Task<string> CreateFileAsync(string parentPath, string name) => Task.FromResult(CombinePath(parentPath, name));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => Task.FromResult(CombinePath(parentPath, name));
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => Task.CompletedTask;
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => Task.CompletedTask;
        public Task CopyAsync(string sourcePath, string destinationDirectory) => Task.CompletedTask;
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? RootDirectory;
        public string CombinePath(string directory, string name) => $"{directory.TrimEnd('/')}/{name}";
        public IReadOnlyList<string> GetVolumes() => [RootDirectory];
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class ShellTestScope : IDisposable
    {
        private readonly FeatureAccessService? _previousAccess;
        private readonly bool _previousShuttingDown;
        private readonly List<IDisposable> _disposables = [];
        private readonly List<MainShellView> _shells = [];

        public ShellTestScope()
        {
            _previousAccess = FeatureAccess.Current;
            _previousShuttingDown = App.IsShuttingDown;
            App.IsShuttingDown = false;
            App.ResetSessionStateForTests();
        }

        public void TrackAccess(FeatureAccessService access)
        {
            _disposables.Add(access);
            FeatureAccess.Current = access;
        }

        public (MainShellView Shell, MainWindowViewModel Vm) CreateShell(IServiceProvider services, string path)
        {
            var fs = new InMemoryFileService { TrashDirectory = "/virtual/trash" };
            var fl = CreateInMemoryFileList(fs);
            var vm = new MainWindowViewModel(fl);
            var shell = new MainShellView(
                vm,
                services,
                captureDir: null,
                verifyInteractions: false,
                realTestIpcDir: null,
                initialPath: path,
                initialReveal: false,
                allowSessionRestore: false,
                explicitSession: null);
            _shells.Add(shell);
            _disposables.Add(fl);
            return (shell, vm);
        }

        public void Dispose()
        {
            foreach (var shell in _shells)
            {
                try { shell.DisposeSessionForTests(); } catch { }
            }
            _shells.Clear();
            for (var i = _disposables.Count - 1; i >= 0; i--)
            {
                try { _disposables[i].Dispose(); } catch { }
            }
            _disposables.Clear();
            App.ResetSessionStateForTests();
            App.IsShuttingDown = _previousShuttingDown;
            FeatureAccess.Current = _previousAccess;
        }
    }

    private static FileListViewModel CreateInMemoryFileList(InMemoryFileService fileService)
    {
        var nav = new NavigationViewModel(fileService);
        var ops = new FileOpsViewModel(fileService: fileService);
        var search = new SearchViewModel();
        var archive = new ArchiveViewModel();
        var ai = new AiViewModel(isAnalysisSupported: false);
        var pins = new PinnedFoldersViewModel();
        var sortFilter = new SortFilterViewModel();
        return new FileListViewModel(nav, ops, search, archive, ai, pins, sortFilter, fileService);
    }

    private sealed class CopilotBridgeTestHarness : IDisposable
    {
        private readonly string? _prevTestRoot;
        private readonly string? _prevTestKey;
        private readonly string _tempRoot;

        public InMemorySettingsService SettingsService { get; }
        public CopilotSettings Settings { get; }
        public CopilotCredentialStore Credentials { get; }
        public CopilotStore Store { get; }
        public CopilotSkillCatalog SkillCatalog { get; }
        public FakeCapabilityRegistry Capabilities { get; }
        public FakeModelTransportHandler Transport { get; }
        public ServiceProvider Services { get; }

        public CopilotBridgeTestHarness(bool enabled, string? apiKey, bool consentGranted)
        {
            _prevTestRoot = Environment.GetEnvironmentVariable(RuntimePaths.TestRootVariable);
            _prevTestKey = Environment.GetEnvironmentVariable("MACEXPLORER_COPILOT_TEST_KEY");
            _tempRoot = Path.Combine(Path.GetTempPath(), $"fkfinder-copilot-bridge-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempRoot);
            Directory.CreateDirectory(Path.Combine(_tempRoot, ".macexplorer"));

            Environment.SetEnvironmentVariable(RuntimePaths.TestRootVariable, _tempRoot);
            Environment.SetEnvironmentVariable("MACEXPLORER_COPILOT_TEST_KEY", null);

            SettingsService = new InMemorySettingsService();
            Settings = new CopilotSettings(SettingsService)
            {
                Enabled = enabled,
                Endpoint = "https://fake-copilot.test/v1",
                Model = "fake-model"
            };
            if (consentGranted)
                Settings.AllowMetadataSharing();

            Credentials = new CopilotCredentialStore();
            if (!string.IsNullOrEmpty(apiKey))
                Credentials.Save(apiKey);

            Store = new CopilotStore(Path.Combine(_tempRoot, "copilot.db"));
            SkillCatalog = new CopilotSkillCatalog();
            Capabilities = new FakeCapabilityRegistry();
            Transport = new FakeModelTransportHandler();

            var sc = new ServiceCollection();
            sc.AddSingleton<ISettingsService>(SettingsService);
            sc.AddSingleton(Settings);
            sc.AddSingleton(Credentials);
            sc.AddSingleton(Store);
            sc.AddSingleton(SkillCatalog);
            sc.AddSingleton<IAppCapabilityRegistry>(Capabilities);
            Services = sc.BuildServiceProvider();
        }

        public string CreateTempFile(string name, string content)
        {
            var path = Path.Combine(_tempRoot, name);
            File.WriteAllText(path, content);
            return path;
        }

        public CopilotConversation CreateConversation(
            Func<FileListViewModel?>? activePaneProvider = null,
            Func<CopilotSettings, Task<bool>>? ensurePrivacyConsentAsync = null,
            Func<bool>? checkFeatureAccess = null)
            => new(
                Services,
                activePaneProvider ?? (() => null),
                ensurePrivacyConsentAsync ?? (s => Task.FromResult(s.HasMetadataConsent())),
                dispatchToUi: action => action(),
                checkFeatureAccess: checkFeatureAccess ?? (() => true),
                modelTransportFactory: () => new DelegatingTransportAdapter(Transport));

        public CopilotPanelView CreatePanel(Func<bool>? checkFeatureAccess = null)
            => new(
                () => { },
                Services,
                () => { },
                _ => Task.FromResult(true),
                checkFeatureAccess ?? (() => true),
                () => new DelegatingTransportAdapter(Transport));

        public void Dispose()
        {
            Services.Dispose();
            SqliteConnection.ClearAllPools();
            Environment.SetEnvironmentVariable(RuntimePaths.TestRootVariable, _prevTestRoot);
            Environment.SetEnvironmentVariable("MACEXPLORER_COPILOT_TEST_KEY", _prevTestKey);
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, recursive: true);
            }
            catch { }
        }
    }

    private sealed class InMemorySettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;

        public string? Get(string key) => _values.TryGetValue(key, out var val) ? val : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw)) return defaultValue;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var b)) return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(raw, CultureInfo.InvariantCulture, out var i)) return (T)(object)i;
            if (typeof(T) == typeof(string)) return (T)(object)raw;
            return defaultValue;
        }

        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }

        public void Set<T>(string key, T value)
        {
            _values[key] = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            SettingChanged?.Invoke(key);
        }

        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class FakeCapabilityRegistry : IAppCapabilityRegistry
    {
        public List<(string Id, string ArgumentsJson)> ReadCalls { get; } = [];
        public List<string> ExecutedPlanIds { get; } = [];
        public List<string> CancelledPlanIds { get; } = [];
        public CapabilityPlan? NextPlan { get; set; }
        public CapabilityResult NextApprovedResult { get; set; } = new(true, "已执行计划");

        public IReadOnlyList<AppCapability> Catalog { get; } =
        [
            new("file.list", "列出文件", "列出目录文件", "{\"path\":\"\"}", "Fake", CapabilityImpact.Read, "无需确认"),
            new("file.trash", "移到废纸篓", "移到废纸篓", "{\"path\":\"\"}", "Fake", CapabilityImpact.Destructive, "确认后将移到废纸篓")
        ];

        public AppCapability? Find(string id)
            => Catalog.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));

        public Task<CapabilityResult> ExecuteReadAsync(string id, string argumentsJson, FileListViewModel? pane)
        {
            ReadCalls.Add((id, argumentsJson));
            return Task.FromResult(new CapabilityResult(true, "找到 2 项", new[] { "/tmp/a.txt", "/tmp/b.txt" }));
        }

        public Task<CapabilityPlan> PreviewAsync(string id, string argumentsJson, FileListViewModel? pane)
        {
            var cap = Find(id) ?? throw new ArgumentException($"未知能力：{id}", nameof(id));
            var plan = NextPlan ?? new CapabilityPlan(
                Guid.NewGuid().ToString("N"),
                cap,
                argumentsJson,
                $"预览：{cap.Name}",
                ["/tmp/sample.txt"],
                DateTimeOffset.UtcNow);
            return Task.FromResult(plan);
        }

        public Task<CapabilityResult> ExecuteApprovedAsync(string planId, FileListViewModel? pane, IProgress<string>? progress = null)
        {
            ExecutedPlanIds.Add(planId);
            progress?.Report("正在执行…");
            return Task.FromResult(NextApprovedResult);
        }

        public Task<CapabilityResult> ExecuteUiAsync(string id, string argumentsJson, FileListViewModel pane)
            => ExecuteReadAsync(id, argumentsJson, pane);

        public void CancelPlan(string planId) => CancelledPlanIds.Add(planId);
    }

    private sealed class FakeModelTransportHandler
    {
        private readonly ConcurrentQueue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _responses = new();
        private readonly ConcurrentQueue<string> _bodies = new();
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);
        public string[] RequestBodies => _bodies.ToArray();

        public void EnqueueSse(string ssePayload)
        {
            _responses.Enqueue((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream")
            }));
        }

        public void EnqueueHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            => _responses.Enqueue(handler);

        public async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requestCount);
            if (request.Content != null)
            {
                var body = await request.Content.ReadAsStringAsync(ct);
                _bodies.Enqueue(body);
            }
            if (!_responses.TryDequeue(out var handler))
                throw new InvalidOperationException($"Unexpected model HTTP request #{_requestCount}: {request.RequestUri}");
            return await handler(request, ct);
        }
    }

    private sealed class DelegatingTransportAdapter(FakeModelTransportHandler owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => owner.HandleAsync(request, cancellationToken);
    }

    private static string BuildTextSse(string id, params string[] chunks)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < chunks.Length; i++)
        {
            var delta = i == 0
                ? new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = chunks[i] }
                : new Dictionary<string, object?> { ["content"] = chunks[i] };
            var payload = JsonSerializer.Serialize(new
            {
                id,
                @object = "chat.completion.chunk",
                created = 1700000000,
                model = "fake-model",
                choices = new[] { new { index = 0, delta, finish_reason = (string?)null } }
            });
            sb.Append("data: ").Append(payload).Append("\n\n");
        }
        var done = JsonSerializer.Serialize(new
        {
            id,
            @object = "chat.completion.chunk",
            created = 1700000000,
            model = "fake-model",
            choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } }
        });
        sb.Append("data: ").Append(done).Append("\n\n");
        sb.Append("data: [DONE]\n\n");
        return sb.ToString();
    }

    private static string BuildToolCallSse(string id, string callId, string functionName, string argumentsJson)
    {
        var sb = new StringBuilder();
        var chunk1 = JsonSerializer.Serialize(new
        {
            id,
            @object = "chat.completion.chunk",
            created = 1700000000,
            model = "fake-model",
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new
                    {
                        role = "assistant",
                        tool_calls = new[]
                        {
                            new
                            {
                                index = 0,
                                id = callId,
                                type = "function",
                                function = new { name = functionName, arguments = "" }
                            }
                        }
                    },
                    finish_reason = (string?)null
                }
            }
        });
        var chunk2 = JsonSerializer.Serialize(new
        {
            id,
            @object = "chat.completion.chunk",
            created = 1700000000,
            model = "fake-model",
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new
                            {
                                index = 0,
                                function = new { arguments = argumentsJson }
                            }
                        }
                    },
                    finish_reason = (string?)null
                }
            }
        });
        var chunk3 = JsonSerializer.Serialize(new
        {
            id,
            @object = "chat.completion.chunk",
            created = 1700000000,
            model = "fake-model",
            choices = new[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } }
        });
        sb.Append("data: ").Append(chunk1).Append("\n\n");
        sb.Append("data: ").Append(chunk2).Append("\n\n");
        sb.Append("data: ").Append(chunk3).Append("\n\n");
        sb.Append("data: [DONE]\n\n");
        return sb.ToString();
    }
}
