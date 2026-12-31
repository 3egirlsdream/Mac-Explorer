using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwA.Arc;
using AwA.Arc.Qr;
using AwA.Arc.QrCode;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.Models;
using MacExplorer.Platforms.MacOS;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace MacExplorer.AwAUI.Views.Dialogs;

/// <summary>
/// Real AwAUI implementations of all core macOS dialogs following the compact macOS settings design:
/// borderless grouped fields, 1px hairline dividers, right-aligned primary actions, Enter/Escape shortcuts.
/// </summary>
public static class AwCoreDialogs
{
    private static readonly SemaphoreSlim ConflictDialogGate = new(1, 1);

    public static Task<bool> ConfirmAsync(
        string title,
        string message,
        string confirmLabel,
        string? cancelLabel = "取消",
        bool isDanger = false,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult(false);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = new object();
        long id = 0;
        var completed = false;
        var pendingClose = false;

        void Complete(bool result, bool closeModal)
        {
            long idToClose = 0;
            lock (sync)
            {
                if (completed) return;
                completed = true;
                if (closeModal)
                {
                    if (id != 0)
                        idToClose = id;
                    else
                        pendingClose = true;
                }
            }

            tcs.TrySetResult(result);
            if (idToClose != 0)
                AwModalHost.Close(idToClose);
        }

        var registration = ct.Register(() => Complete(false, closeModal: true));
        _ = tcs.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);

        var shownId = AwModalHost.Show(
            title,
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:12px;" };
                root.Children.Add(new Span(message) { Style = "font-size:13px;color:var(--text-secondary);line-height:1.5;white-space:pre-wrap;" });
                var footer = FooterBar();
                if (!string.IsNullOrEmpty(cancelLabel))
                    footer.Children.Add(GlobalControls.Button(cancelLabel, () => Complete(false, closeModal: true), "secondary", compact: true));
                var confirmBtn = GlobalControls.Button(confirmLabel, () => Complete(true, closeModal: true), isDanger ? "secondary" : "primary", compact: true);
                if (isDanger)
                    AppendStyle(confirmBtn, "background:var(--danger);color:var(--btn-danger-fg);box-shadow:none;");
                confirmBtn.Attributes["data-autofocus"] = "true";
                confirmBtn.Attributes["data-default"] = "true";
                footer.Children.Add(confirmBtn);
                root.Children.Add(footer);
                return root;
            },
            width: 400,
            onDismiss: () => Complete(false, closeModal: false),
            onEnterConfirm: () => Complete(true, closeModal: true));

        bool closeImmediately;
        lock (sync)
        {
            id = shownId;
            closeImmediately = pendingClose;
        }

        if (closeImmediately)
            AwModalHost.Close(shownId);

        return tcs.Task;
    }

    public static async Task<FileConflictDecision> ResolveConflictAsync(FileConflict conflict, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        try
        {
            await ConflictDialogGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new OperationCanceledException(ct);
        }

        try
        {
            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);

            var tcs = new TaskCompletionSource<FileConflictDecision?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sync = new object();
            long modalId = 0;
            var completed = false;
            var applyAll = false;

            void Complete(FileConflictDecision? decision, bool closeModal)
            {
                long idToClose = 0;
                lock (sync)
                {
                    if (completed) return;
                    completed = true;
                    if (closeModal) idToClose = modalId;
                }

                tcs.TrySetResult(decision);
                if (idToClose != 0)
                    AwModalHost.Close(idToClose);
            }

            using var reg = ct.Register(() => Complete(null, closeModal: true));

            bool cancelledBeforeShow;
            lock (sync)
            {
                cancelledBeforeShow = completed || ct.IsCancellationRequested;
                if (cancelledBeforeShow) completed = true;
            }

            if (cancelledBeforeShow)
            {
                tcs.TrySetResult(null);
                throw new OperationCanceledException(ct);
            }

            var content = new ConflictContent(
                conflict,
                initialApplyAll: Volatile.Read(ref applyAll),
                onApplyAllChanged: v => Volatile.Write(ref applyAll, v),
                onChoose: action => Complete(new FileConflictDecision(action, Volatile.Read(ref applyAll)), closeModal: true),
                onCancel: () => Complete(null, closeModal: true));

            var shownId = AwModalHost.Show(
                LocalizationText.Get("conflict.title"),
                _ => content,
                width: ConflictContent.DefaultWidth,
                maxHeight: ConflictContent.MaxDialogHeight,
                onDismiss: () => Complete(null, closeModal: false),
                onEnterConfirm: () =>
                {
                    if (content.IsReplaceMenuOpen) return;
                    Complete(new FileConflictDecision(FileConflictAction.KeepBoth, Volatile.Read(ref applyAll)), closeModal: true);
                },
                scrollBody: false,
                onEscape: content.TryHandleEscape);
            content.BindModalScope(AwModalHost.GetScope(shownId));

            bool needImmediateClose;
            lock (sync)
            {
                modalId = shownId;
                needImmediateClose = completed;
            }

            if (needImmediateClose)
                AwModalHost.Close(shownId);

            var decision = await tcs.Task.ConfigureAwait(false);
            return decision ?? throw new OperationCanceledException(ct);
        }
        finally
        {
            ConflictDialogGate.Release();
        }
    }

    public static Task<string?> PromptPasswordAsync(string title, string prompt)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var draft = "";
        long id = 0;

        void Finish(string? value)
        {
            if (tcs.TrySetResult(value))
                AwModalHost.Close(id);
        }

        id = AwModalHost.Show(
            string.IsNullOrWhiteSpace(title) ? "输入密码" : title,
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:10px;" };
                if (!string.IsNullOrWhiteSpace(prompt))
                    root.Children.Add(new Span(prompt) { Style = "font-size:12.5px;color:var(--text-secondary);line-height:1.4;" });

                var group = new Div { Class = "settings-group" };
                var row = new Div { Class = "settings-row", Style = "min-height:38px;padding:5px 14px;" };
                row.Children.Add(new global::AwAUI.UI.Input
                {
                    InputType = "password",
                    Placeholder = "密码",
                    IsSensitive = true,
                    Style = "flex:1;height:28px;padding:0 4px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:13px;caret-color:var(--input-caret);",
                    OnInput = e => draft = e.Value ?? "",
                    OnSubmit = e => Finish(string.IsNullOrEmpty(e.Value) ? draft : e.Value)
                });
                group.Children.Add(row);
                root.Children.Add(group);

                var footer = FooterBar();
                footer.Children.Add(GlobalControls.Button("取消", () => Finish(null), "secondary", compact: true));
                footer.Children.Add(GlobalControls.Button("确定", () => Finish(draft), "primary", compact: true));
                root.Children.Add(footer);
                return root;
            },
            width: 380,
            onDismiss: () => tcs.TrySetResult(null),
            onEnterConfirm: () => Finish(draft));
        return tcs.Task;
    }

    public static Task<(string Domain, string Username, string Password)?> PromptSmbCredentialsAsync(string targetPath, string? hint = null)
    {
        var tcs = new TaskCompletionSource<(string Domain, string Username, string Password)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var domain = "";
        var username = "";
        var password = "";
        long id = 0;

        void Finish((string Domain, string Username, string Password)? value)
        {
            if (tcs.TrySetResult(value))
                AwModalHost.Close(id);
        }

        id = AwModalHost.Show(
            "连接 SMB 共享",
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:10px;" };
                root.Children.Add(new Span(string.IsNullOrWhiteSpace(hint) ? targetPath : $"{targetPath}\n{hint}")
                {
                    Style = "font-size:12px;color:var(--text-muted);line-height:1.4;word-break:break-all;"
                });

                var group = new Div { Class = "settings-group" };
                group.Children.Add(InlineInputRow("域 (可选)", "WORKGROUP", v => domain = v));
                group.Children.Add(InlineInputRow("用户名", "username", v => username = v));
                group.Children.Add(InlineInputRow("密码", "password", v => password = v, isPassword: true));
                root.Children.Add(group);

                var footer = FooterBar();
                footer.Children.Add(GlobalControls.Button("取消", () => Finish(null), "secondary", compact: true));
                footer.Children.Add(GlobalControls.Button("连接", () => Finish((domain.Trim(), username.Trim(), password)), "primary", compact: true));
                root.Children.Add(footer);
                return root;
            },
            width: 420,
            onDismiss: () => tcs.TrySetResult(null),
            onEnterConfirm: () => Finish((domain.Trim(), username.Trim(), password)));
        return tcs.Task;
    }

    public static Task<bool> ConfirmSftpHostKeyAsync(SftpHostKey key, CancellationToken ct)
        => ConfirmSftpHostKeyAsync($"{key.Host}:{key.Port}", key.Algorithm, key.Fingerprint, ct);

    public static Task<bool> ConfirmSftpHostKeyAsync(string host, string keyType, string fingerprint, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromResult(false);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id = 0;
        void Finish(bool trusted)
        {
            if (tcs.TrySetResult(trusted))
                AwModalHost.Close(id);
        }

        var reg = ct.Register(() =>
        {
            if (tcs.TrySetResult(false))
                AwModalHost.Close(id);
        });
        _ = tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);

        id = AwModalHost.Show(
            LocalizationText.Get("信任 SFTP 服务器"),
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:12px;" };
                root.Children.Add(BuildGroupedInfo(
                    ("主机", host),
                    ("密钥类型", keyType)));
                var fpBox = new Div
                {
                    Class = "settings-group",
                    Style = "padding:10px 12px;font-family:var(--font-mono);font-size:12px;color:var(--text-primary);word-break:break-all;user-select:text;",
                    Children = { new Span(fingerprint) }
                };
                fpBox.Attributes["aria-label"] = LocalizationText.Get("服务器 SHA256 指纹");
                root.Children.Add(fpBox);
                root.Children.Add(new Span(LocalizationText.Get("首次连接，请通过独立渠道向服务器管理员核对 SHA256 指纹。确认后将保存此主机与端口的身份；后续密钥变化会拒绝连接。"))
                {
                    Style = "font-size:12px;color:var(--text-secondary);line-height:1.45;"
                });
                var footer = FooterBar();
                footer.Children.Add(GlobalControls.Button(LocalizationText.Get("取消"), () => Finish(false), "secondary", compact: true));
                var trustBtn = GlobalControls.Button(LocalizationText.Get("信任并连接"), () => Finish(true), "primary", compact: true);
                trustBtn.Attributes["data-autofocus"] = "true";
                trustBtn.Attributes["data-default"] = "true";
                footer.Children.Add(trustBtn);
                root.Children.Add(footer);
                return root;
            },
            width: 460,
            onDismiss: () => tcs.TrySetResult(false),
            onEnterConfirm: () => Finish(true));
        return tcs.Task;
    }

    public static Task<(string Passphrase, bool Remember)?> PromptSftpPrivateKeyPassphraseAsync(RemoteServerInfo server, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromResult<(string Passphrase, bool Remember)?>(null);
        var tcs = new TaskCompletionSource<(string Passphrase, bool Remember)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id = 0;

        void Finish((string Passphrase, bool Remember)? result)
        {
            if (tcs.TrySetResult(result))
                AwModalHost.Close(id);
        }

        var reg = ct.Register(() =>
        {
            if (tcs.TrySetResult(null))
                AwModalHost.Close(id);
        });
        _ = tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);

        var fileName = Path.GetFileName(server.PrivateKeyPath);
        var content = new SftpPassphraseModalContent(
            onSubmit: (pass, remember) => Finish((pass, remember)),
            onCancel: () => Finish(null));
        id = AwModalHost.Show(
            LocalizationText.Get("私钥口令 · ") + fileName,
            _ => content,
            width: 420,
            onDismiss: () => tcs.TrySetResult(null),
            onEnterConfirm: content.Submit);
        content.BindModalScope(AwModalHost.GetScope(id));
        return tcs.Task;
    }

    /// <summary>
    /// Compact macOS settings modal for adding/configuring SFTP, SMB, or WebDAV remote connections.
    /// </summary>
    public static void ShowRemoteConnectionDialog(IRemoteConnectionService? service, Action? onSaved = null)
        => ShowRemoteConnectionDialog(service, initialServer: null, coordinator: null, onConnected: null, onSaved: onSaved);

    /// <summary>
    /// Full 1:1 port of <c>Views/Dialogs/RemoteConnectionDialog.axaml.cs</c>:
    /// supports creating or editing SFTP/SMB/WebDAV connections, per-protocol drafts, validation via
    /// <see cref="SmbAddress"/> / <see cref="WebDavAddress"/>, saving, live connecting via
    /// <see cref="IServerConnectionCoordinator"/>, host key revocation, credential retry, and macOS system mount fallback.
    /// </summary>
    public static long ShowRemoteConnectionDialog(
        IRemoteConnectionService? service,
        RemoteServerInfo? initialServer,
        IServerConnectionCoordinator? coordinator = null,
        Action<RemoteServerInfo, string?>? onConnected = null,
        Action? onSaved = null)
    {
        var resolvedCoordinator = coordinator ?? App.Services?.GetService<IServerConnectionCoordinator>();
        var title = initialServer != null && !initialServer.Id.StartsWith("discovered:", StringComparison.Ordinal)
            ? LocalizationText.Get("network.edit")
            : LocalizationText.Get("network.connect");
        long id = 0;
        var content = new RemoteConnectionModalContent(
            service,
            resolvedCoordinator,
            initialServer,
            onSaved: _ =>
            {
                onSaved?.Invoke();
                AwModalHost.Close(id);
            },
            onConnected: (server, navPath) =>
            {
                onSaved?.Invoke();
                AwModalHost.Close(id);
                onConnected?.Invoke(server, navPath);
            },
            onCancel: () => AwModalHost.Close(id));
        id = AwModalHost.Show(
            string.IsNullOrWhiteSpace(title) ? "连接服务器" : title,
            _ => content,
            width: 480,
            maxHeight: 660,
            onEnterConfirm: content.TrySubmitFromKeyboard);
        content.BindModalScope(AwModalHost.GetScope(id));
        return id;
    }

    internal static Node BuildRemoteConnectionContentForTest(
        IRemoteConnectionService? service,
        IServerConnectionCoordinator? coordinator = null,
        RemoteServerInfo? initialServer = null,
        Action<RemoteServerInfo>? onSaved = null,
        Action<RemoteServerInfo, string?>? onConnected = null,
        Action? onCancel = null)
        => new RemoteConnectionModalContent(
            service,
            coordinator,
            initialServer,
            onSaved ?? (_ => { }),
            onConnected ?? ((_, _) => { }),
            onCancel ?? (() => { }));

    /// <summary>
    /// Compact macOS settings modal for editing home script commands with icon picker (None/Play/Stop)
    /// and monospace CodeEditor command box.
    /// </summary>
    public static void ShowHomeScriptCommandsDialog(
        IReadOnlyList<(string Name, string Command, string Icon)> current,
        Action<List<(string Name, string Command, string Icon)>> onSave)
    {
        long id = 0;
        var content = new HomeScriptCommandsModalContent(current, saved =>
        {
            onSave(saved);
            AwModalHost.Close(id);
        }, () => AwModalHost.Close(id));
        id = AwModalHost.Show(
            "编辑脚本命令",
            _ => content,
            width: 560,
            maxHeight: 680);
        content.BindModalScope(AwModalHost.GetScope(id));
    }

    public static void ShowGitDiff(string? diff, bool staged, string? subtitle = null)
    {
        AwModalHost.Show(
            staged ? "暂存区差异" : "工作区差异",
            _ => BuildDiffViewer(string.IsNullOrEmpty(diff) ? "(无差异)" : diff),
            width: 820,
            maxHeight: 640,
            subtitle: subtitle);
    }

    public static void ShowGitHistory(string title, IReadOnlyList<(string Hash, string Message, string Author, string Date)> commits)
    {
        AwModalHost.Show(
            string.IsNullOrWhiteSpace(title) ? "提交历史" : title,
            _ =>
            {
                var list = new Div { Style = "display:flex;flex-direction:column;padding:12px 16px;gap:6px;" };
                if (commits.Count == 0)
                {
                    list.Children.Add(new Span("暂无提交记录") { Style = "font-size:13px;color:var(--text-muted);padding:16px;text-align:center;" });
                    return list;
                }
                foreach (var c in commits)
                {
                    var row = new Div { Class = "home-card-surface", Style = "display:flex;flex-direction:row;align-items:center;gap:10px;padding:8px 12px;" };
                    row.Children.Add(new Span(c.Hash.Length > 7 ? c.Hash[..7] : c.Hash) { Style = "font-family:var(--font-mono);font-size:11.5px;color:var(--accent);flex-shrink:0;" });
                    row.Children.Add(new Span(c.Message) { Style = "flex:1;font-size:12.5px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
                    row.Children.Add(new Span(c.Author) { Style = "font-size:11px;color:var(--text-muted);flex-shrink:0;" });
                    row.Children.Add(new Span(c.Date) { Style = "font-size:11px;color:var(--text-muted);flex-shrink:0;" });
                    list.Children.Add(row);
                }
                return list;
            },
            width: 680,
            maxHeight: 600);
    }

    public static void ShowContentMatch(string filePath, string? query = null)
    {
        var name = Path.GetFileName(filePath);
        AwModalHost.Show(
            name,
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;flex:1;min-height:420px;padding:12px 16px;gap:8px;" };
                if (!string.IsNullOrEmpty(query))
                {
                    root.Children.Add(new Span($"匹配关键词：{query}") { Style = "font-size:12px;color:var(--accent);font-weight:500;" });
                }
                try
                {
                    var ext = Path.GetExtension(filePath).ToLowerInvariant();
                    if (ext == ".pdf" || ext is ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx")
                    {
                        root.Children.Add(new Div
                        {
                            Style = "flex:1;min-height:420px;border-radius:8px;overflow:hidden;display:flex;flex-direction:column;",
                            Children = { new AwDocumentPreviewHost(filePath, isPdf: ext == ".pdf") }
                        });
                    }
                    else
                    {
                        var text = File.Exists(filePath) ? File.ReadAllText(filePath) : "(文件不可读)";
                        if (text.Length > 60_000) text = text[..60_000] + "\n…(已截断)";
                        root.Children.Add(new Div
                        {
                            Style = "flex:1;overflow:auto;padding:10px 12px;border-radius:8px;background:var(--dialog-group-bg);font-family:var(--font-mono);font-size:12px;line-height:1.5;white-space:pre-wrap;color:var(--text-primary);",
                            Children = { new Span(text) }
                        });
                    }
                }
                catch (Exception ex)
                {
                    root.Children.Add(new Span(ex.Message) { Style = "color:var(--danger);font-size:12.5px;" });
                }
                return root;
            },
            width: 820,
            maxHeight: 680,
            subtitle: Path.GetDirectoryName(filePath));
    }

    public static void ShowLocalSendDialog(ILocalSendService? service, IReadOnlyList<string>? files)
        => AwLocalSendAddressDialog.ShowSend(service, files);

    /// <summary>
    /// Displays real local IPv4 address, listening port, and scannable AwA.Arc.QrCode for LocalSend receiving.
    /// </summary>
    public static void ShowLocalSendReceiveDialog(int port = 53317)
    {
        var ip = GetLocalIpv4Address();
        var endpoint = $"{ip}:{port}";
        AwModalHost.Show(
            "LocalSend 接收",
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:10px;align-items:center;" };

                var qrWrap = new Div
                {
                    Style = "padding:12px;border-radius:12px;background:#FFFFFF;box-shadow:var(--shadow-settings);display:flex;flex-direction:column;align-items:center;gap:6px;"
                };
                qrWrap.Children.Add(new QrCode
                {
                    Value = $"localsend://{endpoint}",
                    Size = 148f,
                    QuietZoneModules = 2,
                    ErrorCorrectionLevel = QrErrorCorrectionLevel.Medium
                });
                qrWrap.Children.Add(new Span("同一局域网设备扫码或手动输入地址发送") { Style = "font-size:10.5px;color:#6B7280;" });
                root.Children.Add(qrWrap);

                var info = new Div { Style = "width:100%;" };
                info.Children.Add(BuildGroupedInfo(
                    ("本机 IP", ip),
                    ("监听端口", port.ToString()),
                    ("完整地址", endpoint)));
                root.Children.Add(info);

                var actions = new Div { Style = "width:100%;display:flex;justify-content:flex-end;gap:8px;padding-top:2px;" };
                actions.Children.Add(GlobalControls.Button("复制地址", () =>
                {
                    var clip = App.Services?.GetService<IClipboardService>();
                    if (clip != null) { var task = clip.CopyTextAsync(endpoint); GC.KeepAlive(task); }
                    ToastManager.Show($"已复制 {endpoint}", "success");
                }, "secondary", compact: true, iconPath: AppIcons.Copy, iconSize: 13));
                root.Children.Add(actions);

                return root;
            },
            width: 390,
            subtitle: "关闭即停止监听");
    }

    public static void ShowBatchRenameDialog(IBatchRenameService? service, IReadOnlyList<FileSystemEntry> entries, Action? onCompleted = null)
        => AwBatchRenameDialog.Show(service, entries, onCompleted);

    public static void ShowConversionOptionsDialog(IReadOnlyList<string> files, Action? onCompleted = null)
    {
        long id = 0;
        var content = new ConversionOptionsModalContent(files, () => AwModalHost.Close(id), onCompleted);
        id = AwModalHost.Show(
            "格式转换",
            _ => content,
            width: 460,
            subtitle: $"{files.Count} 个项目",
            onEnterConfirm: content.TryStartFromKeyboard);
        content.BindModalScope(AwModalHost.GetScope(id));
    }

    public static void ShowCompressDialog(IArchiveService? archiveService, IReadOnlyList<string> paths, Action? onCompleted = null)
        => AwCompressDialog.ShowLegacy(archiveService, paths, onCompleted);

    public static Node BuildDiffViewer(string diff)
    {
        var box = new Div { Style = "flex:1;overflow:auto;padding:10px 14px;background:var(--dialog-group-bg);font-family:var(--font-mono);font-size:12px;line-height:1.5;display:flex;flex-direction:column;" };
        foreach (var line in diff.Split('\n'))
        {
            string bg = "transparent";
            string fg = "var(--text-primary)";
            if (line.StartsWith("+", StringComparison.Ordinal) && !line.StartsWith("+++", StringComparison.Ordinal))
            {
                bg = ThemeStylesheet.IsDark ? "rgba(52,211,153,0.14)" : "rgba(32,168,68,0.11)";
                fg = ThemeStylesheet.IsDark ? "#6EE7B7" : "#15803D";
            }
            else if (line.StartsWith("-", StringComparison.Ordinal) && !line.StartsWith("---", StringComparison.Ordinal))
            {
                bg = ThemeStylesheet.IsDark ? "rgba(248,113,113,0.14)" : "rgba(229,38,54,0.10)";
                fg = ThemeStylesheet.IsDark ? "#FCA5A5" : "#B91C1C";
            }
            else if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                bg = ThemeStylesheet.IsDark ? "rgba(96,165,250,0.14)" : "rgba(36,99,212,0.08)";
                fg = "var(--accent)";
            }
            else if (line.StartsWith("diff ", StringComparison.Ordinal) || line.StartsWith("index ", StringComparison.Ordinal))
            {
                fg = "var(--text-muted)";
            }
            box.Children.Add(new Span(line.Length == 0 ? " " : line)
            {
                Style = $"padding:0 6px;background:{bg};color:{fg};white-space:pre;"
            });
        }
        return box;
    }

    private static Div InlineInputRow(string label, string placeholder, Action<string> onInput, bool isPassword = false, string value = "", Ref<Element>? inputRef = null)
    {
        var row = new Div { Class = "settings-row", Style = "min-height:38px;padding:5px 14px;" };
        row.Children.Add(new Span(label) { Style = "width:104px;flex-shrink:0;font-size:12.5px;color:var(--text-primary);" });
        row.Children.Add(new global::AwAUI.UI.Input
        {
            Ref = inputRef,
            InputType = isPassword ? "password" : "text",
            Value = value,
            Placeholder = placeholder,
            IsSensitive = isPassword,
            Style = "flex:1;height:28px;padding:0 4px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12.5px;text-align:right;caret-color:var(--input-caret);",
            OnInput = e => onInput(e.Value ?? "")
        });
        return row;
    }

    private static Div BuildGroupedInfo(params (string Label, string Value)[] rows)
    {
        var group = new Div { Class = "settings-group" };
        for (var i = 0; i < rows.Length; i++)
        {
            var (label, value) = rows[i];
            var border = i < rows.Length - 1 ? "border-bottom:1px solid var(--dialog-divider);" : "";
            var row = new Div
            {
                Style = $"display:flex;flex-direction:row;align-items:center;justify-content:space-between;min-height:34px;padding:7px 14px;gap:12px;{border}"
            };
            row.Children.Add(new Span(label) { Style = "font-size:12px;color:var(--text-muted);white-space:nowrap;flex-shrink:0;" });
            row.Children.Add(new Span(value) { Style = "font-size:12px;color:var(--text-primary);text-align:right;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
            group.Children.Add(row);
        }
        return group;
    }

    private static Div ToggleOptionRow(string label, bool isOn, Action<bool> onChanged)
    {
        var toggle = GlobalControls.CompactToggleSwitch(isOn, onChanged);
        toggle.TabIndex = 0;
        toggle.Attributes["role"] = "switch";
        toggle.Attributes["aria-checked"] = isOn ? "true" : "false";
        toggle.Attributes["aria-label"] = label;
        toggle.OnClick = e =>
        {
            e?.StopPropagation();
            onChanged(!isOn);
        };
        toggle.OnKeyDown = ke =>
        {
            if (ke != null && ke.Modifiers == global::AwAUI.Platform.KeyModifiers.None && FileDragService.IsSpaceKey(ke))
            {
                ke.PreventDefault();
                ke.StopPropagation();
                onChanged(!isOn);
            }
        };
        var row = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;cursor:pointer;padding:2px 0;",
            OnClick = e =>
            {
                e?.StopPropagation();
                onChanged(!isOn);
            }
        };
        row.Children.Add(toggle);
        row.Children.Add(new Span(label) { Style = "font-size:12.5px;color:var(--text-secondary);" });
        return row;
    }

    private static void AppendStyle(Div el, string extra)
    {
        if (string.IsNullOrEmpty(extra)) return;
        var current = el.Style.Text;
        el.Style = string.IsNullOrEmpty(current)
            ? extra
            : $"{current.TrimEnd(';')};{extra}";
    }

    private static Div FooterBar() => new()
    {
        Style = "display:flex;flex-direction:row;justify-content:flex-end;align-items:center;gap:8px;padding-top:4px;"
    };

    private static string GetLocalIpv4Address()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(ua.Address))
                        return ua.Address.ToString();
                }
            }
        }
        catch { }
        return "127.0.0.1";
    }

    // ── Stateful Modal Contents ──

    private sealed class SftpPassphraseModalContent : global::AwAUI.UI.Component
    {
        private readonly Action<string, bool> _onSubmit;
        private readonly Action _onCancel;
        private readonly Ref<Element> _passphraseInputRef = new();
        private ModalKeyboardScope? _keyboardScope;
        private string _passphrase = "";
        private bool _remember;

        public SftpPassphraseModalContent(Action<string, bool> onSubmit, Action onCancel)
        {
            _onSubmit = onSubmit;
            _onCancel = onCancel;
        }

        internal void BindModalScope(ModalKeyboardScope? scope) => _keyboardScope = scope;

        internal void Submit() => _onSubmit(_passphrase, _remember);

        protected override Node Build()
        {
            var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:10px;" };
            var group = new Div { Class = "settings-group" };
            var passRow = new Div { Class = "settings-row", Style = "min-height:38px;padding:5px 14px;border-bottom:1px solid var(--dialog-divider);" };
            passRow.Children.Add(new global::AwAUI.UI.Input
            {
                Ref = _passphraseInputRef,
                InputType = "password",
                Value = _passphrase,
                Placeholder = LocalizationText.Get("私钥解密口令"),
                IsSensitive = true,
                Style = "flex:1;height:28px;padding:0 4px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:13px;caret-color:var(--input-caret);",
                OnInput = e => _passphrase = e.Value ?? "",
                OnSubmit = e => _onSubmit(string.IsNullOrEmpty(e.Value) ? _passphrase : e.Value, _remember)
            });
            group.Children.Add(passRow);

            var remRow = new Div { Class = "settings-row", Style = "min-height:36px;padding:5px 14px;" };
            remRow.Children.Add(ToggleOptionRow(LocalizationText.Get("将私钥口令保存到本机数据库"), _remember, v =>
            {
                _remember = v;
                Invalidate();
            }));
            group.Children.Add(remRow);
            root.Children.Add(group);

            var footer = FooterBar();
            footer.Children.Add(GlobalControls.Button(LocalizationText.Get("取消"), _onCancel, "secondary", compact: true));
            footer.Children.Add(GlobalControls.Button(LocalizationText.Get("连接"), Submit, "primary", compact: true));
            root.Children.Add(footer);
            AwModalHost.RegisterComponentContent(this, root, _keyboardScope, _passphraseInputRef);
            return root;
        }
    }

    internal sealed class RemoteConnectionModalContent : global::AwAUI.UI.Component
    {
        private sealed record ServerDraft(
            string Name,
            string Host,
            string Port,
            string Username,
            string Password,
            string KeyPath,
            string Passphrase,
            bool RememberPassphrase,
            string DefaultPath,
            bool UseKey,
            RemoteServiceType Type,
            string Share,
            string Domain);

        private readonly IRemoteConnectionService? _service;
        private readonly IServerConnectionCoordinator? _coordinator;
        private readonly RemoteServerInfo? _editingServer;
        private readonly Action<RemoteServerInfo> _onSaved;
        private readonly Action<RemoteServerInfo, string?> _onConnected;
        private readonly Action _onCancel;
        private readonly Dictionary<RemoteServiceType, ServerDraft> _protocolDrafts = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Ref<Element> _hostInputRef = new();
        private ModalKeyboardScope? _keyboardScope;

        private RemoteServiceType _protocol = RemoteServiceType.Sftp;
        private RemoteAuthMethod _authMethod = RemoteAuthMethod.Password;
        private string _name = "";
        private string _host = "";
        private string _port = "22";
        private string _username = "";
        private string _password = "";
        private string _privateKeyPath = "";
        private string _privateKeyPassphrase = "";
        private bool _rememberKeyPassphrase;
        private string _shareName = "";
        private string _domain = "";
        private string _defaultPath = "/";
        private string? _status;
        private string? _error;
        private bool _connecting;
        private bool _showSystemConnectFallback;

        public RemoteConnectionModalContent(
            IRemoteConnectionService? service,
            IServerConnectionCoordinator? coordinator,
            RemoteServerInfo? initialServer,
            Action<RemoteServerInfo> onSaved,
            Action<RemoteServerInfo, string?> onConnected,
            Action onCancel)
        {
            _service = service;
            _coordinator = coordinator;
            _editingServer = initialServer;
            _onSaved = onSaved;
            _onConnected = onConnected;
            _onCancel = onCancel;
            if (initialServer != null)
                LoadDraft(DraftForServer(initialServer));
        }

        internal void BindModalScope(ModalKeyboardScope? scope) => _keyboardScope = scope;

        internal void TrySubmitFromKeyboard() => StartConnect();

        protected override void OnUnmount()
        {
            try { _cts.Cancel(); } catch { }
            _cts.Dispose();
            base.OnUnmount();
        }

        private ServerDraft CaptureDraft() => new(
            _name, _host, _port, _username, _password, _privateKeyPath,
            _privateKeyPassphrase, _rememberKeyPassphrase, _defaultPath,
            _authMethod == RemoteAuthMethod.PrivateKey, _protocol, _shareName, _domain);

        private static ServerDraft DraftForServer(RemoteServerInfo server) => new(
            server.Name,
            server.ServiceType == RemoteServiceType.WebDav ? server.WebDavUrl : server.Host,
            server.Port > 0 ? server.Port.ToString() : (server.ServiceType == RemoteServiceType.Smb ? "445" : "22"),
            server.Username,
            server.Password,
            server.PrivateKeyPath,
            server.PrivateKeyPassphrase,
            server.RememberPrivateKeyPassphrase,
            string.IsNullOrWhiteSpace(server.DefaultPath) ? "/" : server.DefaultPath,
            server.AuthMethod == RemoteAuthMethod.PrivateKey,
            server.ServiceType,
            server.ShareName,
            server.Domain);

        private void LoadDraft(ServerDraft draft)
        {
            _protocol = draft.Type;
            _name = draft.Name;
            _host = draft.Host;
            _port = draft.Port;
            _username = draft.Username;
            _password = draft.Password;
            _privateKeyPath = draft.KeyPath;
            _privateKeyPassphrase = draft.Passphrase;
            _rememberKeyPassphrase = draft.RememberPassphrase;
            _defaultPath = draft.DefaultPath;
            _authMethod = draft.Type == RemoteServiceType.Sftp && draft.UseKey
                ? RemoteAuthMethod.PrivateKey
                : RemoteAuthMethod.Password;
            _shareName = draft.Share;
            _domain = draft.Domain;
            _error = null;
            _status = null;
            _showSystemConnectFallback = false;
        }

        private void SwitchProtocol(RemoteServiceType type)
        {
            if (_connecting || type == _protocol) return;
            var current = CaptureDraft();
            _protocolDrafts[_protocol] = current;
            LoadDraft(_protocolDrafts.GetValueOrDefault(type) ?? current with
            {
                Type = type,
                Host = "",
                Port = type == RemoteServiceType.Smb ? "445" : "22",
                UseKey = false
            });
            Invalidate();
        }

        internal RemoteServerInfo? BuildServerInfo()
        {
            var host = _host.Trim();
            if (string.IsNullOrEmpty(host))
            {
                _error = LocalizationText.Get("network.host-required");
                Invalidate();
                return null;
            }

            var port = 0;
            if (_protocol != RemoteServiceType.WebDav)
            {
                var portText = string.IsNullOrWhiteSpace(_port) ? (_protocol == RemoteServiceType.Smb ? "445" : "22") : _port.Trim();
                if (!int.TryParse(portText, out port) || port < 1 || port > 65535)
                {
                    _error = LocalizationText.Get("network.port-error");
                    Invalidate();
                    return null;
                }
            }

            var server = new RemoteServerInfo
            {
                Id = _editingServer != null && !_editingServer.Id.StartsWith("discovered:", StringComparison.Ordinal)
                    ? _editingServer.Id
                    : Guid.NewGuid().ToString("N"),
                LastConnectedAt = _editingServer?.LastConnectedAt,
                ServiceType = _protocol,
                Name = _name.Trim(),
                Host = host,
                Port = port,
                Username = string.IsNullOrWhiteSpace(_username) ? (_protocol == RemoteServiceType.Sftp ? "root" : "") : _username.Trim(),
                DefaultPath = string.IsNullOrWhiteSpace(_defaultPath) ? "/" : _defaultPath.Trim(),
                AuthMethod = _protocol == RemoteServiceType.Sftp && _authMethod == RemoteAuthMethod.PrivateKey
                    ? RemoteAuthMethod.PrivateKey
                    : RemoteAuthMethod.Password
            };
            server.Password = server.AuthMethod == RemoteAuthMethod.Password ? _password : "";
            server.PrivateKeyPath = _privateKeyPath.Trim();
            server.PrivateKeyPassphrase = server.AuthMethod == RemoteAuthMethod.PrivateKey ? _privateKeyPassphrase : "";
            server.RememberPrivateKeyPassphrase = server.AuthMethod == RemoteAuthMethod.PrivateKey && _rememberKeyPassphrase;

            if (_protocol == RemoteServiceType.Smb)
            {
                try
                {
                    var address = SmbAddress.Parse(server.Host, server.Port, _shareName, server.DefaultPath);
                    server.Host = address.Host;
                    server.Port = address.Port;
                    server.ShareName = address.Share;
                    server.DefaultPath = address.Path;
                    server.Domain = _domain.Trim();
                    server.PrivateKeyPath = "";
                    server.PrivateKeyPassphrase = "";
                    server.RememberPrivateKeyPassphrase = false;
                }
                catch (ArgumentException ex)
                {
                    _error = ex.Message;
                    Invalidate();
                    return null;
                }
            }
            else if (_protocol == RemoteServiceType.WebDav)
            {
                try
                {
                    var address = WebDavAddress.Parse(host);
                    server.WebDavUrl = address.Uri.AbsoluteUri;
                    server.Host = address.Uri.IdnHost;
                    server.Port = address.Uri.Port;
                    server.DefaultPath = "/";
                    server.PrivateKeyPath = "";
                }
                catch (ArgumentException ex)
                {
                    _error = ex.Message;
                    Invalidate();
                    return null;
                }
            }

            _error = null;
            return server;
        }

        private void SaveOnly()
        {
            if (_connecting) return;
            if (!FeatureAccess.TryUse(PremiumFeature.Network)) return;
            var server = BuildServerInfo();
            if (server == null) return;
            if (_service == null)
            {
                _error = "远程连接服务不可用";
                Invalidate();
                return;
            }
            try
            {
                _service.SaveServer(server);
                ToastManager.Show($"已保存 {server.DisplayName}", "success");
                _onSaved(server);
            }
            catch (Exception ex)
            {
                _error = LocalizationText.Get("network.save-error", ex.Message);
                Invalidate();
            }
        }

        private void StartConnect()
        {
            if (_connecting) return;
            if (!FeatureAccess.TryUse(PremiumFeature.Network)) return;
            var server = BuildServerInfo();
            if (server == null) return;
            if (_service == null)
            {
                _error = "远程连接服务不可用";
                Invalidate();
                return;
            }

            _connecting = true;
            _error = null;
            _status = LocalizationText.Get("remote.connecting");
            Invalidate();
            _ = ConnectAsync(server);
        }

        private async Task ConnectAsync(RemoteServerInfo server)
        {
            using var operation = FeatureAccess.BeginOperation(PremiumFeature.Network);
            try
            {
                string? navPath = null;
#if WINDOWS
                if (OperatingSystem.IsWindows() && server.ServiceType == RemoteServiceType.Smb && string.IsNullOrWhiteSpace(server.ShareName))
                {
                    server.LastConnectedAt = DateTimeOffset.UtcNow;
                    _service!.SaveServer(server);
                    navPath = SmbAddress.NormalizeUncHostPath(server.Host);
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        _connecting = false;
                        _onConnected(server, navPath);
                    });
                    return;
                }
#endif
                if (_coordinator != null)
                    navPath = await _coordinator.ConnectAsync(server, _cts.Token).ConfigureAwait(false);
                else
                {
                    await _service!.ConnectAsync(server, _cts.Token).ConfigureAwait(false);
                    navPath = VirtualPath.BuildRemotePath(server.Id, server.DefaultPath);
                }
                _cts.Token.ThrowIfCancellationRequested();
                server.LastConnectedAt = DateTimeOffset.UtcNow;
                _service!.SaveServer(server);
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _connecting = false;
                    _onConnected(server, navPath);
                });
            }
            catch (OperationCanceledException)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _connecting = false;
                    _status = LocalizationText.Get("network.cancelled");
                    if (IsMounted) Invalidate();
                });
            }
            catch (Exception ex)
            {
                if (server.ServiceType == RemoteServiceType.Sftp)
                    _service?.Disconnect(server.Id);
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _connecting = false;
                    _status = null;
                    _error = LocalizationText.Get("network.connect-error", ex.Message);
                    _showSystemConnectFallback = OperatingSystem.IsMacOS() && server.ServiceType != RemoteServiceType.Sftp;
                    if (IsMounted) Invalidate();
                });
            }
        }

        private void TriggerSystemConnect()
        {
            if (!OperatingSystem.IsMacOS() || _connecting) return;
            var server = BuildServerInfo();
            if (server == null || server.ServiceType == RemoteServiceType.Sftp) return;
            try
            {
                var uri = NetworkMountAddress.MountUri(server).AbsoluteUri;
                if (!MacNetworkNative.Open(uri))
                {
                    _error = LocalizationText.Get("network.system-error");
                    Invalidate();
                    return;
                }
                _status = LocalizationText.Get("network.select-mount");
                Invalidate();
            }
            catch (Exception ex)
            {
                _error = LocalizationText.Get("network.connect-error", ex.Message);
                Invalidate();
            }
        }

        private async Task ForgetHostKeyAsync()
        {
            if (_service == null || _connecting) return;
            var server = BuildServerInfo();
            if (server == null) return;
            try
            {
                var key = _service.GetTrustedHostKey(server.Host, server.Port);
                if (key == null)
                {
                    _status = LocalizationText.Get("network.no-trust");
                    Invalidate();
                    return;
                }
                var confirmed = await ConfirmAsync(
                    LocalizationText.Get("撤销主机信任"),
                    LocalizationText.Get("{0}:{1}\n{2}\n撤销后会断开此主机的连接，下一次连接需要重新核对身份。请先通过独立渠道核实密钥变更。", key.Host, key.Port, key.Fingerprint),
                    LocalizationText.Get("撤销信任")).ConfigureAwait(false);
                if (!confirmed) return;
                _service.ForgetHostKey(server.Host, server.Port);
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _status = LocalizationText.Get("network.trust-revoked");
                    if (IsMounted) Invalidate();
                });
            }
            catch (Exception ex)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _error = ex.Message;
                    if (IsMounted) Invalidate();
                });
            }
        }

        private void RetryCredentials()
        {
            if (_service == null || _connecting) return;
            var selectedId = _editingServer?.Id;
            _service.RetryCredentialMigration();
            if (_service.CredentialLoadError is { } err)
                _error = err;
            else
            {
                _error = null;
                _status = LocalizationText.Get("network.credentials-reloaded");
            }
            if (selectedId != null && _service.GetSavedServers().FirstOrDefault(s => s.Id == selectedId) is { } reloaded)
            {
                _password = reloaded.Password;
                _privateKeyPassphrase = reloaded.PrivateKeyPassphrase;
                _rememberKeyPassphrase = reloaded.RememberPrivateKeyPassphrase;
            }
            Invalidate();
        }

        protected override Node Build()
        {
            var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:10px;" };

            // Protocol segmented switcher
            var protoBar = GlobalControls.SegmentedBar(
                [
                    (RemoteServiceType.Sftp, "SFTP", null, null),
                    (RemoteServiceType.Smb, "SMB", null, null),
                    (RemoteServiceType.WebDav, "WebDAV", null, null)
                ],
                _protocol,
                SwitchProtocol,
                containerClass: "segmented-control");
            protoBar.Style = "width:100%;display:flex;flex-direction:row;";
            foreach (var child in protoBar.Children)
            {
                if (child is Div seg) AppendStyle(seg, "flex:1;");
            }
            root.Children.Add(protoBar);

            var group = new Div { Class = "settings-group" };
            group.Children.Add(InlineInputRow("显示名称", "例如：公司 NAS", v => _name = v, value: _name));

            if (_protocol == RemoteServiceType.WebDav)
            {
                group.Children.Add(InlineInputRow(LocalizationText.Get("network.webdav-address"), "https://example.com/dav/", v => _host = v, value: _host, inputRef: _hostInputRef));
            }
            else
            {
                group.Children.Add(InlineInputRow("主机", "192.168.1.10 或域名", v => _host = v, value: _host, inputRef: _hostInputRef));
                group.Children.Add(InlineInputRow("端口", _protocol == RemoteServiceType.Smb ? "445" : "22", v => _port = v, value: _port));
            }

            if (_protocol == RemoteServiceType.Smb)
            {
                group.Children.Add(InlineInputRow("共享名", "Public", v => _shareName = v, value: _shareName));
                group.Children.Add(InlineInputRow("域 (可选)", "WORKGROUP", v => _domain = v, value: _domain));
            }

            group.Children.Add(InlineInputRow("用户名", _protocol == RemoteServiceType.Sftp ? "root" : "username", v => _username = v, value: _username));

            if (_protocol == RemoteServiceType.Sftp)
            {
                var authRow = new Div { Class = "settings-row", Style = "min-height:38px;padding:5px 14px;" };
                authRow.Children.Add(new Span("认证方式") { Style = "width:104px;flex-shrink:0;font-size:12.5px;color:var(--text-primary);" });
                authRow.Children.Add(GlobalControls.SegmentedBar(
                    [
                        (RemoteAuthMethod.Password, "密码", null, null),
                        (RemoteAuthMethod.PrivateKey, "私钥", null, null)
                    ],
                    _authMethod,
                    m => { if (!_connecting) { _authMethod = m; Invalidate(); } },
                    containerClass: "segmented-control"));
                group.Children.Add(authRow);

                if (_authMethod == RemoteAuthMethod.PrivateKey)
                {
                    group.Children.Add(InlineInputRow("私钥路径", "~/.ssh/id_ed25519", v =>
                    {
                        if (!string.Equals(_privateKeyPath, v, StringComparison.Ordinal))
                        {
                            _privateKeyPath = v;
                            _privateKeyPassphrase = "";
                            _rememberKeyPassphrase = false;
                        }
                    }, value: _privateKeyPath));
                    group.Children.Add(InlineInputRow("私钥口令", "留空连接时询问", v => _privateKeyPassphrase = v, isPassword: true, value: _privateKeyPassphrase));
                    var remRow = new Div { Class = "settings-row", Style = "min-height:36px;padding:4px 14px;" };
                    remRow.Children.Add(ToggleOptionRow(LocalizationText.Get("将私钥口令保存到本机数据库"), _rememberKeyPassphrase, v =>
                    {
                        _rememberKeyPassphrase = v;
                        Invalidate();
                    }));
                    group.Children.Add(remRow);
                }
                else
                {
                    group.Children.Add(InlineInputRow("密码", "留空每次询问", v => _password = v, isPassword: true, value: _password));
                }
            }
            else
            {
                group.Children.Add(InlineInputRow("密码", "留空每次询问", v => _password = v, isPassword: true, value: _password));
            }

            if (_protocol != RemoteServiceType.WebDav)
                group.Children.Add(InlineInputRow("默认路径", "/", v => _defaultPath = v, value: _defaultPath));
            root.Children.Add(group);

            if (!string.IsNullOrWhiteSpace(_status))
                root.Children.Add(new Span(_status) { Style = "font-size:12px;color:var(--text-secondary);padding:0 4px;" });
            if (!string.IsNullOrWhiteSpace(_error))
                root.Children.Add(new Span(_error) { Style = "font-size:12px;color:var(--danger);padding:0 4px;line-height:1.4;" });
            if (_service?.CredentialLoadError is { Length: > 0 } credErr && string.IsNullOrWhiteSpace(_error))
                root.Children.Add(new Span(credErr) { Style = "font-size:12px;color:var(--danger);padding:0 4px;line-height:1.4;" });

            // Auxiliary actions row (Forget Host Key for SFTP / Retry Credentials / System Connect fallback)
            var auxRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;padding-top:2px;" };
            var auxLeft = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;" };
            if (_protocol == RemoteServiceType.Sftp)
            {
                auxLeft.Children.Add(GlobalControls.Button("撤销主机信任", () => _ = ForgetHostKeyAsync(), "ghost", compact: true, enabled: !_connecting));
            }
            if (_service?.CredentialLoadError != null)
            {
                auxLeft.Children.Add(GlobalControls.Button("重试加载凭据", RetryCredentials, "ghost", compact: true, enabled: !_connecting));
            }
            if (_showSystemConnectFallback && OperatingSystem.IsMacOS() && _protocol != RemoteServiceType.Sftp)
            {
                auxLeft.Children.Add(GlobalControls.Button("系统连接…", TriggerSystemConnect, "ghost", compact: true, enabled: !_connecting));
            }
            auxRow.Children.Add(auxLeft);

            var rightBtns = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;" };
            rightBtns.Children.Add(GlobalControls.Button("取消", _onCancel, "secondary", compact: true));
            rightBtns.Children.Add(GlobalControls.Button("保存", SaveOnly, "secondary", compact: true, enabled: !_connecting));
            rightBtns.Children.Add(GlobalControls.Button(
                _connecting ? LocalizationText.Get("remote.connecting") : LocalizationText.Get("ui.499"),
                StartConnect,
                "primary",
                compact: true,
                enabled: !_connecting));
            auxRow.Children.Add(rightBtns);
            root.Children.Add(auxRow);

            AwModalHost.RegisterComponentContent(this, root, _keyboardScope, _hostInputRef);
            return root;
        }
    }

    private sealed class HomeScriptCommandsModalContent : global::AwAUI.UI.Component
    {
        private readonly List<(string Name, string Command, string Icon)> _items;
        private readonly Action<List<(string Name, string Command, string Icon)>> _onSave;
        private readonly Action _onCancel;
        private ModalKeyboardScope? _keyboardScope;

        public HomeScriptCommandsModalContent(
            IReadOnlyList<(string Name, string Command, string Icon)> current,
            Action<List<(string Name, string Command, string Icon)>> onSave,
            Action onCancel)
        {
            _items = (current ?? []).Select(c => (c.Name, c.Command, NormalizeIcon(c.Icon))).ToList();
            _onSave = onSave;
            _onCancel = onCancel;
        }

        internal void BindModalScope(ModalKeyboardScope? scope) => _keyboardScope = scope;

        private static string NormalizeIcon(string? icon) => (icon ?? "").Trim().ToLowerInvariant() switch
        {
            "play" or "start" => "play",
            "stop" or "interrupt" => "stop",
            _ => "none"
        };

        protected override Node Build()
        {
            var dark = ThemeStylesheet.IsDark;
            var root = new Div { Style = "display:flex;flex-direction:column;flex:1;min-height:0;" };

            // Generous 16px outer padding on scroll container keeps settings-group shadows 100% unclipped
            var list = new Div { Style = "flex:1;min-height:0;max-height:480px;overflow-y:auto;display:flex;flex-direction:column;gap:10px;padding:16px;" };
            if (_items.Count == 0)
            {
                list.Children.Add(new Div
                {
                    Class = "settings-group",
                    Style = "padding:24px;text-align:center;",
                    Children = { new Span("尚未添加脚本命令，点击左下角「添加命令」。") { Style = "font-size:12.5px;color:var(--text-muted);" } }
                });
            }
            else
            {
                for (var i = 0; i < _items.Count; i++)
                {
                    var idx = i;
                    var item = _items[idx];
                    var card = new Div { Class = "settings-group" };

                    // Row 1: Icon picker + Name + Delete
                    var topRow = new Div { Class = "settings-row", Style = "min-height:38px;gap:8px;padding:5px 10px;border-bottom:1px solid var(--dialog-divider);" };
                    var iconBar = new Div { Class = "segmented-control", Style = "flex-shrink:0;padding:2px;border-radius:7px;" };
                    foreach (var (key, tip, svg, color) in new (string, string, string, string)[]
                    {
                        ("none", "不配置图标", AppIcons.Subtract, dark ? "#9CA3AF" : "#6B7280"),
                        ("play", "启动图标", AppIcons.Play, dark ? "#34D399" : "#20A844"),
                        ("stop", "中断图标", AppIcons.Stop, dark ? "#F87171" : "#E52636")
                    })
                    {
                        var active = item.Icon == key;
                        var seg = new Div
                        {
                            Class = active ? "segment-btn active" : "segment-btn",
                            Style = "min-width:26px;height:24px;padding:0 6px;",
                            OnClick = _ =>
                            {
                                if (idx < 0 || idx >= _items.Count) return;
                                var cur = _items[idx];
                                _items[idx] = (cur.Name, cur.Command, key);
                                Invalidate();
                            }
                        };
                        seg.Attributes["title"] = tip;
                        seg.Children.Add(FluentIcon.Create(svg, 11, color));
                        iconBar.Children.Add(seg);
                    }
                    topRow.Children.Add(iconBar);

                    topRow.Children.Add(new global::AwAUI.UI.Input
                    {
                        Value = item.Name,
                        Placeholder = "命令名称",
                        Style = "flex:1;height:28px;padding:0 6px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12.5px;caret-color:var(--input-caret);",
                        OnInput = e =>
                        {
                            if (idx < 0 || idx >= _items.Count) return;
                            var cur = _items[idx];
                            _items[idx] = (e.Value ?? "", cur.Command, cur.Icon);
                        }
                    });

                    topRow.Children.Add(GlobalControls.Button(null, () =>
                    {
                        if (idx < 0 || idx >= _items.Count) return;
                        _items.RemoveAt(idx);
                        Invalidate();
                    }, "ghost", iconPath: AppIcons.Subtract, iconSize: 13, title: "删除命令", isIconOnly: true));
                    card.Children.Add(topRow);

                    // Row 2: Monospace CodeEditor command box
                    var editorWrap = new Div
                    {
                        Style = "min-height:68px;max-height:140px;display:flex;flex-direction:column;padding:6px 10px 8px 10px;"
                    };
                    editorWrap.Children.Add(new CodeEditor
                    {
                        Text = item.Command,
                        LanguageId = "shell",
                        ShowLineNumbers = false,
                        ShowMinimap = false,
                        WordWrap = true,
                        Borderless = true,
                        FontSize = 12,
                        UseVsCodeDarkModernPalette = dark,
                        InlineStyle = "width:100%;min-height:58px;max-height:126px;",
                        OnTextChanged = next =>
                        {
                            if (idx < 0 || idx >= _items.Count) return;
                            var cur = _items[idx];
                            _items[idx] = (cur.Name, next ?? "", cur.Icon);
                        }
                    });
                    card.Children.Add(editorWrap);
                    list.Children.Add(card);
                }
            }
            root.Children.Add(list);

            // Footer: always visible, Add on bottom-left, Cancel / Save on bottom-right
            var footer = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:10px 16px 14px 16px;border-top:1px solid var(--dialog-divider);flex-shrink:0;" };
            footer.Children.Add(GlobalControls.Button("添加命令", () =>
            {
                _items.Add(("", "", "play"));
                Invalidate();
            }, "secondary", compact: true, iconPath: AppIcons.Plus, iconSize: 13));

            var right = new Div { Style = "display:flex;flex-direction:row;gap:8px;" };
            right.Children.Add(GlobalControls.Button("取消", _onCancel, "secondary", compact: true));
            right.Children.Add(GlobalControls.Button("保存", () =>
            {
                var cleaned = _items
                    .Where(x => !string.IsNullOrWhiteSpace(x.Name) || !string.IsNullOrWhiteSpace(x.Command))
                    .Select(x => (x.Name.Trim(), x.Command, x.Icon == "none" ? "" : x.Icon))
                    .ToList();
                _onSave(cleaned);
            }, "primary", compact: true));
            footer.Children.Add(right);
            root.Children.Add(footer);
            AwModalHost.RegisterComponentContent(this, root, _keyboardScope);
            return root;
        }
    }

    private sealed class ConversionOptionsModalContent : global::AwAUI.UI.Component
    {
        private readonly IReadOnlyList<string> _files;
        private readonly Action _onClose;
        private readonly Action? _onCompleted;
        private ModalKeyboardScope? _keyboardScope;
        private string _format = "PNG";
        private int _quality = 90;
        private bool _keepOriginal = true;
        private string _outputDir = "";
        private bool _busy;
        private string? _error;

        public ConversionOptionsModalContent(IReadOnlyList<string> files, Action onClose, Action? onCompleted)
        {
            _files = files ?? [];
            _onClose = onClose;
            _onCompleted = onCompleted;
        }

        internal void BindModalScope(ModalKeyboardScope? scope) => _keyboardScope = scope;

        internal void TryStartFromKeyboard() => StartConversion();

        private void StartConversion()
        {
            if (_busy || _files.Count == 0) return;

            var (encodedFormat, ext) = _format switch
            {
                "JPEG" => (SKEncodedImageFormat.Jpeg, ".jpg"),
                "WEBP" => (SKEncodedImageFormat.Webp, ".webp"),
                "BMP" => (SKEncodedImageFormat.Bmp, ".bmp"),
                _ => (SKEncodedImageFormat.Png, ".png")
            };

            var customDir = _outputDir.Trim();
            if (!string.IsNullOrEmpty(customDir) && !Directory.Exists(customDir))
            {
                try
                {
                    Directory.CreateDirectory(customDir);
                }
                catch (Exception ex)
                {
                    _error = $"无法创建输出目录：{ex.Message}";
                    Invalidate();
                    return;
                }
            }

            _busy = true;
            _error = null;
            Invalidate();

            var filesSnapshot = _files.ToArray();
            var quality = Math.Clamp(_quality, 1, 100);
            var keepOriginal = _keepOriginal;

            Task.Run(() =>
            {
                var converted = 0;
                var failed = 0;
                string? lastError = null;

                foreach (var sourcePath in filesSnapshot)
                {
                    try
                    {
                        if (!File.Exists(sourcePath))
                        {
                            failed++;
                            lastError = $"文件不存在：{Path.GetFileName(sourcePath)}";
                            continue;
                        }

                        using var bitmap = SKBitmap.Decode(sourcePath);
                        if (bitmap == null)
                        {
                            failed++;
                            lastError = $"无法解码图像：{Path.GetFileName(sourcePath)}";
                            continue;
                        }

                        using var image = SKImage.FromBitmap(bitmap);
                        if (image == null)
                        {
                            failed++;
                            lastError = $"无法创建图像数据：{Path.GetFileName(sourcePath)}";
                            continue;
                        }

                        using var encoded = image.Encode(encodedFormat, quality);
                        if (encoded == null)
                        {
                            failed++;
                            lastError = $"编码失败（{_format}）：{Path.GetFileName(sourcePath)}";
                            continue;
                        }

                        var targetDir = !string.IsNullOrEmpty(customDir)
                            ? customDir
                            : (Path.GetDirectoryName(sourcePath) ?? RuntimePaths.HomeDirectory);
                        var stem = Path.GetFileNameWithoutExtension(sourcePath);
                        var outPath = GetNonCollidingPath(targetDir, stem, ext);

                        using (var outStream = File.Create(outPath))
                        {
                            encoded.SaveTo(outStream);
                        }

                        if (!keepOriginal && !string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(outPath), StringComparison.Ordinal))
                        {
                            try { File.Delete(sourcePath); }
                            catch { }
                        }

                        converted++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        lastError = ex.Message;
                    }
                }

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _busy = false;
                    if (converted > 0 && failed == 0)
                    {
                        ToastManager.Show($"已成功转换 {converted} 个文件为 {_format}", "success");
                        _onCompleted?.Invoke();
                        _onClose();
                    }
                    else if (converted > 0 && failed > 0)
                    {
                        ToastManager.Show($"已转换 {converted} 个，失败 {failed} 个：{lastError}", "warning");
                        _onCompleted?.Invoke();
                        _onClose();
                    }
                    else
                    {
                        var msg = string.IsNullOrWhiteSpace(lastError) ? "未转换任何文件" : lastError;
                        ToastManager.Show($"转换失败：{msg}", "error");
                        _error = msg;
                        if (IsMounted) Invalidate();
                    }
                });
            });
        }

        private static string GetNonCollidingPath(string directory, string stem, string extension)
        {
            var candidate = Path.Combine(directory, stem + extension);
            if (!File.Exists(candidate))
                return candidate;

            for (var i = 2; i < 10_000; i++)
            {
                candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
                if (!File.Exists(candidate))
                    return candidate;
            }
            return Path.Combine(directory, $"{stem} ({Guid.NewGuid().ToString("N")[..6]}){extension}");
        }

        protected override Node Build()
        {
            var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:10px;" };
            var group = new Div { Class = "settings-group" };

            var fmtRow = new Div { Class = "settings-row", Style = "min-height:40px;padding:6px 14px;border-bottom:1px solid var(--dialog-divider);" };
            fmtRow.Children.Add(new Span("目标格式") { Style = "font-size:12.5px;color:var(--text-primary);flex-shrink:0;" });
            fmtRow.Children.Add(GlobalControls.SegmentedBar(
                [
                    ("PNG", "PNG", null, null),
                    ("JPEG", "JPEG", null, null),
                    ("WEBP", "WebP", null, null),
                    ("BMP", "BMP", null, null)
                ],
                _format,
                f => { _format = f; _error = null; Invalidate(); },
                containerClass: "segmented-control"));
            group.Children.Add(fmtRow);

            var qRow = new Div { Class = "settings-row", Style = "min-height:40px;padding:6px 14px;border-bottom:1px solid var(--dialog-divider);" };
            qRow.Children.Add(new Span("输出质量") { Style = "font-size:12.5px;color:var(--text-primary);flex-shrink:0;" });
            qRow.Children.Add(GlobalControls.SegmentedBar(
                [
                    (75, "标准", null, null),
                    (90, "高清", null, null),
                    (100, "无损", null, null)
                ],
                _quality,
                q => { _quality = q; Invalidate(); },
                containerClass: "segmented-control"));
            group.Children.Add(qRow);

            var outDirRow = InlineInputRow("输出目录", "留空保存到原目录", v => _outputDir = v, value: _outputDir);
            AppendStyle(outDirRow, "border-bottom:1px solid var(--dialog-divider);");
            group.Children.Add(outDirRow);

            group.Children.Add(GlobalControls.SettingsRow(
                "保留原文件",
                GlobalControls.CompactToggleSwitch(_keepOriginal, v => { _keepOriginal = v; Invalidate(); }),
                "转换后生成不重名的新文件"));
            root.Children.Add(group);

            if (!string.IsNullOrEmpty(_error))
            {
                root.Children.Add(new Span(_error)
                {
                    Style = "font-size:12px;color:var(--danger);padding:0 4px;word-break:break-word;"
                });
            }

            var footer = FooterBar();
            footer.Children.Add(GlobalControls.Button("取消", _onClose, "secondary", compact: true, enabled: !_busy));
            footer.Children.Add(GlobalControls.Button(_busy ? "转换中…" : "开始转换", StartConversion, "primary", compact: true, iconPath: AppIcons.Convert, iconSize: 13, enabled: !_busy));
            root.Children.Add(footer);
            AwModalHost.RegisterComponentContent(this, root, _keyboardScope);
            return root;
        }
    }
}

/// <summary>
/// Real interactive IFileConflictResolver wired into DI in App.axaml.cs.
/// </summary>
public sealed class AwFileConflictResolver : IFileConflictResolver
{
    public Task<FileConflictDecision> ResolveAsync(FileConflict conflict, CancellationToken cancellationToken = default)
        => AwCoreDialogs.ResolveConflictAsync(conflict, cancellationToken);
}

/// <summary>
/// Real AwAUI confirmation dialog window helper.
/// </summary>
public sealed class AwConfirmDialog
{
    public static global::AwAUI.UI.Window Create(string title, string message, string confirmLabel, Action onConfirm, Action? onCancel = null)
    {
        global::AwAUI.UI.Window? win = null;
        var root = new Div { Style = "display:flex;flex-direction:column;padding:34px 18px 18px 18px;gap:14px;background:var(--dialog-content-bg);height:100%;" };
        root.Children.Add(new Span(message) { Style = "font-size:13px;color:var(--text-secondary);line-height:1.45;" });
        root.Children.Add(new Div { Style = "flex:1;" });
        var footer = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;" };
        footer.Children.Add(GlobalControls.Button("取消", () => { onCancel?.Invoke(); win?.Close(); }, "secondary", compact: true));
        footer.Children.Add(GlobalControls.Button(confirmLabel, () => { onConfirm(); win?.Close(); }, "primary", compact: true));
        root.Children.Add(footer);
        win = new global::AwAUI.UI.Window(new global::AwAUI.Platform.WindowOptions
        {
            Title = title,
            Size = new global::AwAUI.Size(380, 156),
            Resizable = false,
            Decorations = global::AwAUI.Platform.WindowDecorations.ExtendClientArea,
            StartupLocation = global::AwAUI.Platform.WindowStartupLocation.CenterOwner
        }) { Content = root };
        return win;
    }
}
