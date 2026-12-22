using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views.Dialogs;

namespace MacExplorer.Services.Plugins;

public sealed record PluginCommandExecutionResult(bool Success, string Message,
    IReadOnlyList<string> Outputs, IReadOnlyList<string> Warnings);

public sealed record PluginExecutionHost(
    Window? Owner, FileListViewModel View, Func<bool> IsDisposed,
    Func<string> CurrentPath, Func<Task> Refresh,
    Action<IReadOnlyList<string>> SelectOutputs, Action<string> SetStatus,
    CancellationToken Lifetime,
    Func<PluginSession, PluginInvocation, PluginSurfaceSchema, Task>? OpenSurfaceTab = null,
    Func<PluginSession, PluginInvocation, PluginSurfaceV2Schema, Task>? OpenSurfaceV2Tab = null);

/// <summary>The one authorization, configuration, interactive-panel, execution and output-commit path for plugin commands.</summary>
public sealed class PluginCommandExecutor(
    PluginManager manager, IBackgroundTaskManager? tasks,
    IDirectoryChangeNotifier? changes, HomeWorkspaceService? homeWorkspace = null)
{
    private static TimeSpan ExecuteTimeout(int count) => TimeSpan.FromSeconds(120 + 30 * Math.Max(0, count - 1));

    public async Task<PluginCommandExecutionResult> ExecuteAsync(
        string pluginId, PluginCommand command, PluginFile[] files, PluginExecutionHost host)
    {
        BackgroundTaskInfo? task = null;
        CancellationTokenRegistration taskCancel = default;
        var committedOutputs = new List<string>();
        var outputsNotified = false;
        var homeOutputsRecorded = false;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(host.Lifetime);
        var sessionTransferred = false;
        PluginSession? session = null;
        try
        {
            session = await manager.StartAsync(pluginId, command.Id, files, run.Token);
            var language = (App.Services?.GetService(typeof(ILocalizationService)) as ILocalizationService)?.Culture.Name
                ?? MacExplorer.Services.Impl.LocalizationService.Current?.Culture.Name ?? "zh-CN";
            var request = new PluginInvocation(Guid.NewGuid().ToString("N"), command.Id, files, session.WorkDirectory) { Culture = language };

            // Check access for paid plugins (API v2/v3)
            if (session.Manifest.Paid)
            {
                var trial = manager.Storage.GetTrial(pluginId);
                var access = await session.CheckAccessAsync(new PluginAccessRequest(request, trial), TimeSpan.FromSeconds(20), run.Token);
                if (access.Status == PluginAccessStatus.TrialAvailable && session.Manifest.TrialDays > 0)
                {
                    manager.Storage.StartTrialIfAbsent(pluginId, session.Manifest.TrialDays);
                }
                else if (access.Status is PluginAccessStatus.TrialExpired or PluginAccessStatus.Failed)
                {
                    var msg = string.IsNullOrWhiteSpace(access.Message)
                        ? MacExplorer.Services.Impl.LocalizationText.Get("当前插件授权不可用。")
                        : access.Message;
                    if (!host.IsDisposed()) host.SetStatus(msg);
                    return new(false, msg, [], []);
                }
            }

            var commandTitle = pluginId == PluginManager.BuiltInId
                ? MacExplorer.Services.Impl.LocalizationText.Get(command.Title) : command.Title;
            var title = files.Length == 1
                ? commandTitle + ": " + Path.GetFileName(files[0].Path)
                : MacExplorer.Services.Impl.LocalizationText.Get("{0}：{1} 个文件", commandTitle, files.Length);

            var pump = new PluginProgressPump(
                callback => Dispatcher.UIThread.Post(callback, DispatcherPriority.Background), progress =>
            {
                if (host.IsDisposed()) return;
                if (progress.ShowInTaskPanel && task == null && tasks != null)
                {
                    task = tasks.AddTask(string.IsNullOrWhiteSpace(progress.TaskTitle) ? title : progress.TaskTitle);
                    taskCancel = task.Cts.Token.Register(run.Cancel);
                }
                if (task is { State: BackgroundTaskState.Running })
                    tasks!.UpdateProgress(task.Id, progress.Percent is { } percent && double.IsFinite(percent)
                        ? Math.Clamp(percent, 0, 100) : task.Progress, progress.Message);
                host.SetStatus(progress.Message);
            });
            session.Progress += pump.Report;

            PluginResult result;
            try
            {
                var preparation = await session.PrepareAsync(request, TimeSpan.FromSeconds(30), run.Token);
                PluginResult? panelResult = null;

                if (preparation.SurfaceV2 is { } surfaceV2Schema)
                {
                    if (string.Equals(surfaceV2Schema.Presentation, "tab", StringComparison.OrdinalIgnoreCase) &&
                        (host.OpenSurfaceV2Tab != null || host.OpenSurfaceTab != null))
                    {
                        await manager.PromoteToSurfaceSessionAsync(pluginId, session);
                        pump.Complete();
                        if (host.OpenSurfaceV2Tab != null)
                        {
                            await host.OpenSurfaceV2Tab(session, request, surfaceV2Schema);
                        }
                        else
                        {
                            await host.OpenSurfaceTab!(session, request, new PluginSurfaceSchema
                            {
                                SurfaceId = surfaceV2Schema.SurfaceId,
                                Title = surfaceV2Schema.Title,
                                Subtitle = surfaceV2Schema.Subtitle,
                                Icon = surfaceV2Schema.Icon,
                                Presentation = surfaceV2Schema.Presentation,
                                Width = surfaceV2Schema.Width,
                                Height = surfaceV2Schema.Height,
                                HideHeader = surfaceV2Schema.HideHeader,
                                RefreshIntervalSeconds = surfaceV2Schema.RefreshIntervalSeconds,
                                HeaderActions = surfaceV2Schema.HeaderActions,
                                StatusText = surfaceV2Schema.StatusText,
                                FooterLeftKey = surfaceV2Schema.FooterLeftKey,
                                FooterRightKey = surfaceV2Schema.FooterRightKey,
                                FooterToneKey = surfaceV2Schema.FooterToneKey,
                                DataModel = surfaceV2Schema.DataModel,
                                SendDataKeys = surfaceV2Schema.SendDataKeys
                            });
                        }
                        sessionTransferred = true;
                        return new(true, surfaceV2Schema.Title, [], []);
                    }
                    if (host.Owner == null)
                        throw new InvalidOperationException(MacExplorer.Services.Impl.LocalizationText.Get("此插件需要窗口交互，当前环境不支持。"));
                    var surfaceV2Dialog = new PluginSurfaceDialog(session, request, surfaceV2Schema, ownsSession: false, run.Token);
                    using var modalBlock = host.Owner is Views.MainWindow window ? window.BlockModalParentInteraction() : null;
                    using var cancelDialog = run.Token.Register(() => Dispatcher.UIThread.Post(() => surfaceV2Dialog.Close(null)));
                    panelResult = await surfaceV2Dialog.ShowDialog<PluginResult?>(host.Owner);
                    if (panelResult == null)
                        return new(false, MacExplorer.Services.Impl.LocalizationText.Get("用户取消了插件操作。"), [], []);
                }
                else if (preparation.Surface is { } surfaceSchema)
                {
                    if (string.Equals(surfaceSchema.Presentation, "tab", StringComparison.OrdinalIgnoreCase) &&
                        host.OpenSurfaceTab != null)
                    {
                        // Hand session ownership over to the MainWindow tab; promote so other commands aren't blocked.
                        await manager.PromoteToSurfaceSessionAsync(pluginId, session);
                        pump.Complete();
                        await host.OpenSurfaceTab(session, request, surfaceSchema);
                        sessionTransferred = true;
                        return new(true, surfaceSchema.Title, [], []);
                    }
                    if (host.Owner == null)
                        throw new InvalidOperationException(MacExplorer.Services.Impl.LocalizationText.Get("此插件需要窗口交互，当前环境不支持。"));
                    var surfaceDialog = new PluginSurfaceDialog(session, request, surfaceSchema, ownsSession: false, run.Token);
                    using var modalBlock = host.Owner is Views.MainWindow window ? window.BlockModalParentInteraction() : null;
                    using var cancelDialog = run.Token.Register(() => Dispatcher.UIThread.Post(() => surfaceDialog.Close(null)));
                    panelResult = await surfaceDialog.ShowDialog<PluginResult?>(host.Owner);
                    if (panelResult == null)
                        return new(false, MacExplorer.Services.Impl.LocalizationText.Get("用户取消了插件操作。"), [], []);
                }
                else if (preparation.Panel is { } panelSchema)
                {
                    if (host.Owner == null)
                        throw new InvalidOperationException(MacExplorer.Services.Impl.LocalizationText.Get("此插件需要窗口交互，当前环境不支持。"));
                    var panelDialog = new PluginPanelDialog(session, request, panelSchema, run.Token);
                    using var modalBlock = host.Owner is Views.MainWindow window ? window.BlockModalParentInteraction() : null;
                    using var cancelDialog = run.Token.Register(() => Dispatcher.UIThread.Post(() => panelDialog.Close(null)));
                    panelResult = await panelDialog.ShowDialog<PluginResult?>(host.Owner);
                    if (panelResult == null)
                        return new(false, MacExplorer.Services.Impl.LocalizationText.Get("用户取消了插件操作。"), [], []);
                }
                else if (preparation.Form is { } formSchema)
                {
                    if (host.Owner == null)
                        throw new InvalidOperationException(MacExplorer.Services.Impl.LocalizationText.Get("此插件请求的配置窗口与当前应用不兼容。"));
                    var dialog = new PluginFormDialog(formSchema);
                    using var modalBlock = host.Owner is Views.MainWindow window ? window.BlockModalParentInteraction() : null;
                    using var cancelDialog = run.Token.Register(() => Dispatcher.UIThread.Post(() => dialog.Close(null)));
                    var parameters = await dialog.ShowDialog<Dictionary<string, JsonElement>?>(host.Owner);
                    if (parameters == null) return new(false, MacExplorer.Services.Impl.LocalizationText.Get("用户取消了插件配置。"), [], []);
                    request = request with { Parameters = parameters };
                }
                else if (preparation.Configuration is { } configuration)
                {
                    if (host.Owner == null)
                        throw new InvalidOperationException(MacExplorer.Services.Impl.LocalizationText.Get("此插件请求的配置窗口与当前应用不兼容。"));
                    if (configuration.Kind == "conversion-options" && configuration.Options is { } optionsElement)
                    {
                        var payload = optionsElement.Deserialize(PluginJsonContext.Default.ConversionDialogPayload)
                            ?? throw new InvalidOperationException(MacExplorer.Services.Impl.LocalizationText.Get("此插件请求的配置窗口与当前应用不兼容。"));
                        var dialog = new ConversionOptionsDialog(payload);
                        using var modalBlock = host.Owner is Views.MainWindow window ? window.BlockModalParentInteraction() : null;
                        using var cancelDialog = run.Token.Register(() => Dispatcher.UIThread.Post(() => dialog.Close(null)));
                        var parameters = await dialog.ShowDialog<Dictionary<string, JsonElement>?>(host.Owner);
                        if (parameters == null) return new(false, MacExplorer.Services.Impl.LocalizationText.Get("用户取消了插件配置。"), [], []);
                        request = request with { Parameters = parameters };
                    }
                    else
                    {
                        if (configuration.Kind != "image-size" || configuration.Width <= 0 || configuration.Height <= 0
                            || !Enum.TryParse<FileConversionFormat>(configuration.Format, out var format)
                            || format is not (FileConversionFormat.Png or FileConversionFormat.Jpg))
                            throw new InvalidOperationException(MacExplorer.Services.Impl.LocalizationText.Get("此插件请求的配置窗口与当前应用不兼容。"));
                        var dialog = new ImageConversionDialog(new(configuration.Width, configuration.Height), format);
                        using var modalBlock = host.Owner is Views.MainWindow window ? window.BlockModalParentInteraction() : null;
                        using var cancelDialog = run.Token.Register(() => Dispatcher.UIThread.Post(() => dialog.Close(null)));
                        var size = await dialog.ShowDialog<ConversionImageSize?>(host.Owner);
                        if (size == null) return new(false, MacExplorer.Services.Impl.LocalizationText.Get("用户取消了插件配置。"), [], []);
                        request = request with { Parameters = new()
                        {
                            ["width"] = JsonSerializer.SerializeToElement(size.Width, PluginJsonContext.Default.Int32),
                            ["height"] = JsonSerializer.SerializeToElement(size.Height, PluginJsonContext.Default.Int32)
                        } };
                    }
                }

                if (panelResult != null)
                {
                    result = panelResult;
                }
                else
                {
                    host.SetStatus(files.Length == 1 ? MacExplorer.Services.Impl.LocalizationText.Get("正在处理 {0}…", Path.GetFileName(files[0].Path))
                        : MacExplorer.Services.Impl.LocalizationText.Get("正在处理 {0} 个文件…", files.Length));
                    result = await session.ExecuteAsync(request, ExecuteTimeout(files.Length), run.Token);
                }
                pump.Complete();
            }
            finally
            {
                session.Progress -= pump.Report;
                pump.Dispose();
            }

            string[] outputs = [];
            if (result.Outputs is { Length: > 0 })
            {
                outputs = await PluginOutputCommitter.CommitAsync(result.Outputs, files,
                    session.WorkDirectory, run.Token, committedOutputs.Add);
            }

            if (!string.IsNullOrEmpty(result.ClipboardText) &&
                session.Manifest.Permissions.Contains(PluginPermissions.Clipboard, StringComparer.Ordinal) &&
                host.Owner?.Clipboard != null)
            {
                await host.Owner.Clipboard.SetTextAsync(result.ClipboardText);
            }

            if (task != null) { task.CanCancel = false; tasks!.CompleteTask(task.Id); }

            var touchedDirs = new HashSet<string>(StringComparer.Ordinal);
            if (outputs.Length > 0)
            {
                foreach (var f in files)
                    if (Path.GetDirectoryName(f.Path) is { } d) touchedDirs.Add(d);
            }
            if (result.ModifiedPaths is { Length: > 0 })
            {
                foreach (var p in result.ModifiedPaths)
                    if (Path.GetDirectoryName(p) is { } d) touchedDirs.Add(d);
            }

            if (outputs.Length > 0 || result.ModifiedPaths is { Length: > 0 })
            {
                if (homeWorkspace != null)
                {
                    var changedFiles = outputs.Concat(result.ModifiedPaths ?? []);
                    await homeWorkspace.RecordFilesModifiedAsync(changedFiles);
                    homeOutputsRecorded = true;
                }
            }

            if (touchedDirs.Count > 0)
            {
                var directories = touchedDirs.ToArray();
                var isCurrentDirectory = directories.Contains(host.CurrentPath(), StringComparer.Ordinal);
                changes?.NotifyChanged(directories, isCurrentDirectory ? host.View : null);
                outputsNotified = !isCurrentDirectory;
                if (isCurrentDirectory && !host.IsDisposed())
                {
                    var refreshPath = host.CurrentPath();
                    await host.Refresh();
                    outputsNotified = true;
                    if (outputs.Length > 0 && !host.IsDisposed() && host.CurrentPath() == refreshPath)
                        host.SelectOutputs(outputs);
                }
            }

            string baseMessage;
            if (!string.IsNullOrWhiteSpace(result.Notification))
                baseMessage = result.Notification;
            else if (outputs.Length > 0)
                baseMessage = files.Length == 1
                    ? MacExplorer.Services.Impl.LocalizationText.Get("已生成 {0}", string.Join(", ", outputs.Select(Path.GetFileName)))
                    : MacExplorer.Services.Impl.LocalizationText.Get("已生成 {0} 个文件", outputs.Length);
            else if (result.ModifiedPaths is { Length: > 0 })
                baseMessage = MacExplorer.Services.Impl.LocalizationText.Get("已更新 {0} 个项目", result.ModifiedPaths.Length);
            else
                baseMessage = MacExplorer.Services.Impl.LocalizationText.Get("已完成");

            var warnings = result.Warnings ?? [];
            var message = baseMessage + (warnings.Length == 0 ? "" : "。" + string.Join("；", warnings));
            if (!host.IsDisposed()) host.SetStatus(message);

            if (result.ResultView is { } resultView && host.Owner != null && !host.IsDisposed())
            {
                var resultDialog = new PluginResultDialog(resultView);
                using var modalBlock = host.Owner is Views.MainWindow window ? window.BlockModalParentInteraction() : null;
                await resultDialog.ShowDialog(host.Owner);
            }

            return new(true, message, outputs, warnings);
        }
        catch (OperationCanceledException)
        {
            if (task != null) tasks!.CancelTask(task.Id);
            var message = committedOutputs.Count == 0 ? MacExplorer.Services.Impl.LocalizationText.Get("已取消处理")
                : MacExplorer.Services.Impl.LocalizationText.Get("已取消处理，保留已生成的 {0} 个文件。", committedOutputs.Count);
            if (!host.IsDisposed()) host.SetStatus(message);
            return new(false, message, committedOutputs, []);
        }
        catch (Exception ex)
        {
            if (task is { State: BackgroundTaskState.Running }) tasks!.FailTask(task.Id, ex.Message);
            try { await manager.RecordErrorAsync(pluginId, ex.Message); }
            catch (Exception metadataError) { System.Diagnostics.Debug.WriteLine(metadataError); }
            var message = committedOutputs.Count == 0 ? MacExplorer.Services.Impl.LocalizationText.Get("插件处理失败：{0}", ex.Message)
                : MacExplorer.Services.Impl.LocalizationText.Get("已生成 {0} 个文件，其余处理失败：{1}", committedOutputs.Count, ex.Message);
            if (!host.IsDisposed()) host.SetStatus(message);
            return new(false, message, committedOutputs, []);
        }
        finally
        {
            if (session != null && !sessionTransferred)
                await session.DisposeAsync().ConfigureAwait(false);
            taskCancel.Dispose();
            if (!outputsNotified && committedOutputs.Count > 0)
                changes?.NotifyChanged(committedOutputs.Select(Path.GetDirectoryName)
                    .OfType<string>().Distinct(StringComparer.Ordinal).ToArray(), null);
            if (!homeOutputsRecorded && committedOutputs.Count > 0 && homeWorkspace != null)
                await homeWorkspace.RecordFilesModifiedAsync(committedOutputs);
        }
    }
}
