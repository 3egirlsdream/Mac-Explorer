using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Controls.PluginUi;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;
using AwSurfaceRenderer = MacExplorer.AwAUI.Controls.PluginUi.PluginSurfaceRenderer;

namespace MacExplorer.AwAUI.Views.Dialogs;

/// <summary>
/// Standalone AwAUI dialog wrapper for A2UI v1 &amp; v2 Plugin Surfaces (`presentation: "dialog"`),
/// plus AwModalHost async/sync launchers for plugin surfaces, forms, and results.
/// </summary>
public sealed class AwPluginSurfaceDialog
{
    private readonly global::AwAUI.UI.Window _window;
    private readonly AwPluginSurfaceView _surfaceView;
    private PluginResult? _result;

    public AwPluginSurfaceDialog(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceSchema schema,
        bool ownsSession = false,
        CancellationToken ct = default,
        string[]? transientAuthorizedRoots = null)
        : this(session, invocation, SurfaceV1ToV2Adapter.ConvertSchema(schema), ownsSession, ct, transientAuthorizedRoots)
    {
    }

    public AwPluginSurfaceDialog(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceV2Schema schema,
        bool ownsSession = false,
        CancellationToken ct = default,
        string[]? transientAuthorizedRoots = null)
    {
        var minW = Math.Clamp(schema.MinWidth ?? 320, 220, 1600);
        var minH = Math.Clamp(schema.MinHeight ?? 220, 160, 1200);
        var maxW = Math.Clamp(schema.MaxWidth ?? 2400, minW, 3840);
        var maxH = Math.Clamp(schema.MaxHeight ?? 1800, minH, 2160);
        var width = Math.Clamp(schema.Width > 0 ? schema.Width : 960, minW, maxW);
        var height = Math.Clamp(schema.Height > 0 ? schema.Height : 660, minH, maxH);

        var stc = (schema.SizeToContent ?? "none").ToLowerInvariant() switch
        {
            "height" => SizeToContent.Height,
            "widthandheight" => SizeToContent.WidthAndHeight,
            _ => SizeToContent.Manual
        };

        var edgeToEdge = schema.HideHeader || schema.Root?.Type is "pane" or "split_pane";
        var showDivider = schema.ShowTitleBarDivider ?? edgeToEdge;
        var paddingCss = ParsePaddingCss(schema.ContentPadding, edgeToEdge ? "0" : "6px 14px 14px 14px");

        _surfaceView = new AwPluginSurfaceView(
            session,
            invocation,
            schema,
            ownsSession,
            showHeader: false,
            ct,
            transientAuthorizedRoots);

        var title = string.IsNullOrWhiteSpace(schema.Title) ? session.Manifest.Name : schema.Title;
        var host = new SurfaceFrameComponent(
            _surfaceView,
            initialTitle: title,
            initialSubtitle: schema.Subtitle,
            hideHeader: schema.HideHeader,
            showTitleBar: true,
            showDivider: showDivider,
            paddingCss: paddingCss,
            onTitleChanged: t => _window!.Title = t,
            onCompleted: result =>
            {
                _result = result;
                _window!.Close(result);
            });

        _window = new global::AwAUI.UI.Window(new WindowOptions
        {
            Title = title,
            Size = new global::AwAUI.Size(width, height),
            MinWidth = minW,
            MinHeight = minH,
            MaxWidth = maxW,
            MaxHeight = maxH,
            SizeToContent = stc,
            Resizable = schema.Resizable,
            Decorations = WindowDecorations.ExtendClientArea,
            StartupLocation = WindowStartupLocation.CenterOwner
        })
        {
            Content = host
        };

        _window.Closed += _ => _surfaceView.Dispose();
    }

    public void Show(global::AwAUI.UI.Window? owner = null)
    {
        if (owner != null) _window.Show(owner);
        else _window.Show();
    }

    public async Task<PluginResult?> ShowDialogAsync(global::AwAUI.UI.Window? owner = null)
    {
        if (owner == null)
        {
            _window.Show();
            return _result;
        }
        return await _window.ShowDialogAsync<PluginResult?>(owner).ConfigureAwait(false) ?? _result;
    }

    public void Close(object? result = null) => _window.Close(result);

    public static void ShowSurfaceModal(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceSchema schema,
        bool ownsSession = false,
        CancellationToken ct = default,
        string[]? transientAuthorizedRoots = null)
        => ShowSurfaceModal(session, invocation, SurfaceV1ToV2Adapter.ConvertSchema(schema), ownsSession, ct, transientAuthorizedRoots);

    public static void ShowSurfaceModal(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceV2Schema schema,
        bool ownsSession = false,
        CancellationToken ct = default,
        string[]? transientAuthorizedRoots = null)
        => GC.KeepAlive(ShowSurfaceModalAsync(session, invocation, schema, ownsSession, ct, transientAuthorizedRoots));

    public static Task<PluginResult?> ShowSurfaceModalAsync(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceSchema schema,
        bool ownsSession = false,
        CancellationToken ct = default,
        string[]? transientAuthorizedRoots = null,
        Action<Action<PluginResult?>>? onRegisterClose = null)
        => ShowSurfaceModalAsync(
            session,
            invocation,
            SurfaceV1ToV2Adapter.ConvertSchema(schema),
            ownsSession,
            ct,
            transientAuthorizedRoots,
            onRegisterClose);

    public static Task<PluginResult?> ShowSurfaceModalAsync(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceV2Schema schema,
        bool ownsSession = false,
        CancellationToken ct = default,
        string[]? transientAuthorizedRoots = null,
        Action<Action<PluginResult?>>? onRegisterClose = null)
    {
        var minW = Math.Clamp(schema.MinWidth ?? 320, 220, 1600);
        var maxW = Math.Clamp(schema.MaxWidth ?? 1280, minW, 1800);
        var width = Math.Clamp(schema.Width > 0 ? schema.Width : 960, Math.Max(360, minW), maxW);
        var minH = Math.Clamp(schema.MinHeight ?? 220, 160, 1200);
        var maxH = Math.Clamp(schema.MaxHeight ?? 1800, minH, 2160);
        var desiredHeight = Math.Clamp(schema.Height > 0 ? schema.Height : 660, minH, maxH);
        var stc = (schema.SizeToContent ?? "none").Trim().ToLowerInvariant();
        var autoHeight = stc is "height" or "widthandheight";
        var fixedHeight = autoHeight ? (int?)null : Math.Clamp(desiredHeight, 260, 860);
        var maxHeight = schema.MaxHeight.HasValue
            ? Math.Clamp(schema.MaxHeight.Value, 260, 920)
            : Math.Clamp(desiredHeight, 280, 860);

        var edgeToEdge = schema.HideHeader || schema.Root?.Type is "pane" or "split_pane";
        var showDivider = schema.ShowTitleBarDivider ?? edgeToEdge;
        var paddingCss = ParsePaddingCss(schema.ContentPadding, edgeToEdge ? "0" : "6px 14px 14px 14px");
        var title = string.IsNullOrWhiteSpace(schema.Title) ? session.Manifest.Name : schema.Title;

        var surfaceView = new AwPluginSurfaceView(
            session,
            invocation,
            schema,
            ownsSession,
            showHeader: false,
            ct,
            transientAuthorizedRoots);

        return AwModalHost.ShowAsync<PluginResult?>(
            title,
            finish =>
            {
                onRegisterClose?.Invoke(finish);
                return new SurfaceFrameComponent(
                    surfaceView,
                    initialTitle: title,
                    initialSubtitle: schema.Subtitle,
                    hideHeader: schema.HideHeader,
                    showTitleBar: false,
                    showDivider: showDivider,
                    paddingCss: paddingCss,
                    onTitleChanged: null,
                    onCompleted: finish);
            },
            width: width,
            maxHeight: maxHeight,
            subtitle: schema.HideHeader ? null : schema.Subtitle,
            fixedHeight: fixedHeight,
            scrollBody: autoHeight);
    }

    /// <summary>
    /// Adapts a legacy <see cref="PluginFormSchema"/> into an A2UI v2 surface via <see cref="PluginFormSurfaceAdapter"/>
    /// and displays it in a compact modal with validation and Enter/Escape keyboard support.
    /// </summary>
    public static void ShowFormModal(
        PluginFormSchema schema,
        Action<Dictionary<string, JsonElement>>? onSubmit = null,
        Action? onCancel = null,
        Action<Action<Dictionary<string, JsonElement>?>>? onRegisterClose = null)
    {
        var surface = PluginFormSurfaceAdapter.BuildSurface(schema, out var flatFields);
        var hasMultiline = flatFields.Any(f => string.Equals(f.Type, "multiline", StringComparison.OrdinalIgnoreCase));
        var dataModel = new PluginDataModel(surface.DataModel);
        var finished = false;
        Action? triggerSubmit = null;
        Action? closeModal = null;

        void CompleteCancel()
        {
            if (finished) return;
            finished = true;
            onCancel?.Invoke();
            closeModal?.Invoke();
        }

        void CompleteSubmit(Dictionary<string, JsonElement> result)
        {
            if (finished) return;
            finished = true;
            onSubmit?.Invoke(result);
            closeModal?.Invoke();
        }

        void TrySubmit(Action? rebuild)
        {
            var snap = dataModel.Snapshot();
            if (PluginFormSurfaceAdapter.TryCollectAndValidate(flatFields, snap, out var result, out var error))
            {
                dataModel.TrySetString(PluginFormSurfaceAdapter.ErrorKey, "");
                CompleteSubmit(result);
            }
            else
            {
                dataModel.SetString(PluginFormSurfaceAdapter.ErrorKey, error ?? "请检查必填项");
                rebuild?.Invoke();
            }
        }

        Action<Dictionary<string, JsonElement>?> externalClose = result =>
        {
            if (result != null) CompleteSubmit(result);
            else CompleteCancel();
        };
        onRegisterClose?.Invoke(externalClose);

        AwModalHost.Show(
            string.IsNullOrWhiteSpace(surface.Title) ? "插件配置" : surface.Title,
            close =>
            {
                closeModal = close;
                var component = new LocalSurfaceComponent(
                    surface,
                    dataModel,
                    (actionId, _) =>
                    {
                        if (actionId == PluginFormSurfaceAdapter.CancelActionId)
                        {
                            CompleteCancel();
                            return null;
                        }
                        if (actionId == PluginFormSurfaceAdapter.SubmitActionId)
                        {
                            return _ => TrySubmit(null);
                        }
                        return null;
                    },
                    onKeyDown: ke =>
                    {
                        if (ke.Key == "Enter" && ke.Modifiers == KeyModifiers.None && !hasMultiline)
                        {
                            ke.StopPropagation();
                            triggerSubmit?.Invoke();
                        }
                    });
                triggerSubmit = () => TrySubmit(component.RequestRebuild);
                return component;
            },
            width: Math.Clamp(surface.Width, 380, 620),
            maxHeight: Math.Clamp(surface.MaxHeight ?? 680, 320, 760),
            onDismiss: () =>
            {
                if (!finished)
                {
                    finished = true;
                    onCancel?.Invoke();
                }
            },
            onEnterConfirm: hasMultiline ? null : () => triggerSubmit?.Invoke());
    }

    /// <summary>
    /// Adapts a legacy <see cref="PluginFormSchema"/> into an A2UI v2 surface and awaits submit/cancel.
    /// </summary>
    public static Task<Dictionary<string, JsonElement>?> ShowFormModalAsync(
        PluginFormSchema schema,
        Action<Action<Dictionary<string, JsonElement>?>>? onRegisterClose = null)
    {
        var tcs = new TaskCompletionSource<Dictionary<string, JsonElement>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ShowFormModal(
            schema,
            onSubmit: values => tcs.TrySetResult(values),
            onCancel: () => tcs.TrySetResult(null),
            onRegisterClose: onRegisterClose);
        return tcs.Task;
    }

    /// <summary>
    /// 1:1 with Views/Dialogs/PluginFormDialog.ShowPluginSettingsAsync: reads persisted kv/secret values,
    /// displays the form with a "保存" submit button, and writes back changed values on submit.
    /// </summary>
    public static async Task<bool> ShowPluginSettingsAsync(
        PluginStorageService storage,
        string pluginId,
        PluginFormSchema schema)
    {
        var initial = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var fields = schema.Sections is { Length: > 0 }
            ? schema.Sections.SelectMany(s => s.Fields ?? [])
            : (schema.Fields ?? []);
        var fieldList = fields.ToArray();
        foreach (var field in fieldList)
        {
            if (string.IsNullOrEmpty(field.Id)) continue;
            var raw = field.Secret
                ? storage.GetSecret(pluginId, field.Id)
                : storage.GetKv(pluginId, "settings:" + field.Id);
            if (raw != null)
                initial[field.Id] = JsonSerializer.SerializeToElement(raw, PluginJsonContext.Default.String);
        }

        var result = await ShowFormModalAsync(schema with { InitialValues = initial, SubmitLabel = LocalizationText.Get("保存") }).ConfigureAwait(false);
        if (result == null) return false;

        foreach (var field in fieldList)
        {
            if (string.IsNullOrEmpty(field.Id) || !result.TryGetValue(field.Id, out var val)) continue;
            var str = val.ValueKind == JsonValueKind.String ? val.GetString() ?? "" : val.ToString();
            if (field.Secret) storage.SetSecret(pluginId, field.Id, str);
            else storage.SetKv(pluginId, "settings:" + field.Id, str);
        }
        return true;
    }

    /// <summary>
    /// Adapts a legacy read-only <see cref="PluginResultViewSchema"/> into an A2UI v2 surface via
    /// <see cref="PluginResultSurfaceAdapter"/> (no redundant bottom close button).
    /// </summary>
    public static void ShowResultModal(PluginResultViewSchema schema)
        => GC.KeepAlive(ShowResultModalAsync(schema));

    public static Task ShowResultModalAsync(
        PluginResultViewSchema schema,
        Action<Action<object?>>? onRegisterClose = null)
    {
        var surface = PluginResultSurfaceAdapter.BuildSurface(schema);
        return AwModalHost.ShowAsync<object?>(
            string.IsNullOrWhiteSpace(surface.Title) ? "处理结果" : surface.Title,
            finish =>
            {
                onRegisterClose?.Invoke(finish);
                var dataModel = new PluginDataModel(surface.DataModel);
                return new LocalSurfaceComponent(surface, dataModel, (_, payload) =>
                {
                    if (payload != null)
                    {
                        if (payload.TryGetValue("copyText", out var copyEl) && copyEl.ValueKind == JsonValueKind.String)
                        {
                            CopyTextToClipboard(copyEl.GetString() ?? "");
                        }
                        else if (payload.TryGetValue("openUrl", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
                        {
                            var url = urlEl.GetString() ?? "";
                            if (!string.IsNullOrWhiteSpace(url))
                                AwPluginIconHelper.OpenExternalUrl(url);
                        }
                    }
                    return null;
                });
            },
            width: Math.Clamp(surface.Width, 380, 680),
            maxHeight: Math.Clamp(surface.MaxHeight ?? 640, 280, 720));
    }

    public static void ShowMessageModal(string title, string message, IReadOnlyList<(string Key, string Value)>? details = null)
        => GC.KeepAlive(ShowMessageModalAsync(title, message, details));

    public static Task ShowMessageModalAsync(
        string title,
        string message,
        IReadOnlyList<(string Key, string Value)>? details = null,
        Action<Action<object?>>? onRegisterClose = null)
    {
        return AwModalHost.ShowAsync<object?>(
            title,
            finish =>
            {
                onRegisterClose?.Invoke(finish);
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:10px;" };
                if (!string.IsNullOrWhiteSpace(message))
                    root.Children.Add(new Span(message) { Style = "font-size:13px;color:var(--text-secondary);line-height:1.45;white-space:pre-wrap;" });
                if (details is { Count: > 0 })
                {
                    var group = new Div { Class = "settings-group" };
                    for (var i = 0; i < details.Count; i++)
                    {
                        var (k, v) = details[i];
                        var border = i < details.Count - 1 ? "border-bottom:1px solid var(--dialog-divider);" : "";
                        var row = new Div
                        {
                            Style = $"display:flex;flex-direction:row;align-items:center;justify-content:space-between;min-height:34px;padding:7px 14px;gap:12px;{border}"
                        };
                        row.Children.Add(new Span(k) { Style = "font-size:12px;color:var(--text-muted);white-space:nowrap;flex-shrink:0;" });
                        row.Children.Add(new Span(v) { Style = "font-size:12px;color:var(--text-primary);text-align:right;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
                        group.Children.Add(row);
                    }
                    root.Children.Add(group);
                }
                return root;
            },
            width: 460);
    }

    internal static void CopyTextToClipboard(string text)
    {
        var task = App.Services?.GetService<IClipboardService>()?.CopyTextAsync(text);
        if (task != null) GC.KeepAlive(task);
        ToastManager.Show("已复制到剪贴板", "success");
    }

    internal static string ParsePaddingCss(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var nums = parts.Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? Math.Max(0, d) : 0).ToArray();
        // Schema padding follows Avalonia order: uniform | horizontal,vertical | left,top,right,bottom
        return nums.Length switch
        {
            1 => $"{nums[0]:0.#}px",
            2 => $"{nums[1]:0.#}px {nums[0]:0.#}px",
            4 => $"{nums[1]:0.#}px {nums[2]:0.#}px {nums[3]:0.#}px {nums[0]:0.#}px",
            _ => fallback
        };
    }

    private sealed class SurfaceFrameComponent : global::AwAUI.UI.Component
    {
        private readonly AwPluginSurfaceView _view;
        private readonly bool _hideHeader;
        private readonly bool _showTitleBar;
        private readonly bool _showDivider;
        private readonly string _paddingCss;
        private readonly Action<string>? _onTitleChanged;
        private readonly Action<PluginResult?> _onCompleted;

        private string _title;
        private string? _subtitle;
        private bool _wired;

        public SurfaceFrameComponent(
            AwPluginSurfaceView view,
            string initialTitle,
            string? initialSubtitle,
            bool hideHeader,
            bool showTitleBar,
            bool showDivider,
            string paddingCss,
            Action<string>? onTitleChanged,
            Action<PluginResult?> onCompleted)
        {
            _view = view;
            _title = initialTitle;
            _subtitle = initialSubtitle;
            _hideHeader = hideHeader;
            _showTitleBar = showTitleBar;
            _showDivider = showDivider;
            _paddingCss = paddingCss;
            _onTitleChanged = onTitleChanged;
            _onCompleted = onCompleted;
        }

        protected override void OnMount()
        {
            base.OnMount();
            if (!_wired)
            {
                _wired = true;
                _view.Completed += HandleCompleted;
                _view.HeaderChanged += HandleHeaderChanged;
                _view.HeaderActionsChanged += HandleHeaderActionsChanged;
                _view.OpenDirectoryRequested += HandleOpenDirectory;
                _view.NavigateSurfaceRequested += HandleNavigateSurface;
                _view.DirectoryChangedRequested += HandleDirectoryChanged;
            }
        }

        protected override void OnUnmount()
        {
            if (_wired)
            {
                _wired = false;
                _view.Completed -= HandleCompleted;
                _view.HeaderChanged -= HandleHeaderChanged;
                _view.HeaderActionsChanged -= HandleHeaderActionsChanged;
                _view.OpenDirectoryRequested -= HandleOpenDirectory;
                _view.NavigateSurfaceRequested -= HandleNavigateSurface;
                _view.DirectoryChangedRequested -= HandleDirectoryChanged;
            }
            base.OnUnmount();
        }

        private void HandleCompleted(PluginResult? result) => _onCompleted(result);

        private void HandleHeaderChanged(string title, string? subtitle)
        {
            _title = title;
            if (subtitle != null)
                _subtitle = subtitle;
            _onTitleChanged?.Invoke(title);
            if (IsMounted) Invalidate();
        }

        private void HandleHeaderActionsChanged(PluginUiAction[] _)
        {
            if (IsMounted) Invalidate();
        }

        private static void HandleOpenDirectory(string path)
            => MacExplorer.Views.MainWindow.OnOpenNewTab?.Invoke(path);

        private static void HandleNavigateSurface(string pluginId, string surfaceId, Dictionary<string, JsonElement>? launch)
            => MacExplorer.Views.MainWindow.OnOpenPluginSurfaceTab?.Invoke(pluginId, surfaceId, launch);

        private static void HandleDirectoryChanged(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            App.Services?.GetService<IDirectoryChangeNotifier>()?.NotifyChanged([path], null);
        }

        protected override Node Build()
        {
            var root = new Div
            {
                Style = "width:100%;height:100%;min-height:0;background:var(--dialog-content-bg);display:flex;flex-direction:column;overflow:hidden;"
            };

            var actions = _view.CurrentHeaderActions;
            if (_showTitleBar && !_hideHeader)
            {
                var divider = _showDivider ? "border-bottom:1px solid var(--dialog-divider);" : "";
                var header = new Div
                {
                    Style = $"display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;min-height:40px;padding:0 14px;background:transparent;flex-shrink:0;{divider}"
                };
                var left = new Div { Style = "display:flex;flex-direction:row;align-items:baseline;gap:8px;min-width:0;flex:1;" };
                left.Children.Add(new Span(_title)
                {
                    Style = "font-size:13px;font-weight:600;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                });
                if (!string.IsNullOrWhiteSpace(_subtitle))
                {
                    left.Children.Add(new Span("·  " + _subtitle)
                    {
                        Style = "font-size:11.5px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                    });
                }
                header.Children.Add(left);
                if (actions.Length > 0)
                    header.Children.Add(BuildActionStrip(actions));
                root.Children.Add(header);
            }
            else if (!_showTitleBar && actions.Length > 0)
            {
                // Modal titlebar already renders title/subtitle; surface HeaderActions cleanly without duplicating the title.
                var bar = new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;padding:8px 14px;border-bottom:1px solid var(--dialog-divider);flex-shrink:0;"
                };
                bar.Children.Add(BuildActionStrip(actions));
                root.Children.Add(bar);
            }

            var content = new Div
            {
                Style = $"flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;overflow:hidden;padding:{_paddingCss};"
            };
            content.Children.Add(_view);
            root.Children.Add(content);
            return root;
        }

        private Div BuildActionStrip(PluginUiAction[] actions)
        {
            var strip = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;" };
            foreach (var act in actions)
            {
                var captured = act;
                var style = (act.Style ?? "secondary").ToLowerInvariant();
                var variant = style is "primary" or "ghost" ? style : "secondary";
                strip.Children.Add(GlobalControls.Button(
                    act.Label,
                    () => _view.InvokeHeaderAction(captured),
                    variant,
                    compact: true,
                    enabled: act.Enabled));
            }
            return strip;
        }
    }

    private sealed class LocalSurfaceComponent : global::AwAUI.UI.Component, IDisposable
    {
        private readonly PluginSurfaceV2Schema _schema;
        private readonly PluginDataModel _dataModel;
        private readonly Func<string, Dictionary<string, JsonElement>?, Action<PluginDataModel>?>? _onAction;
        private readonly Action<KeyEvent>? _onKeyDown;
        private readonly AwSurfaceRenderer _renderer;
        private bool _disposed;

        public LocalSurfaceComponent(
            PluginSurfaceV2Schema schema,
            PluginDataModel dataModel,
            Func<string, Dictionary<string, JsonElement>?, Action<PluginDataModel>?>? onAction,
            Func<string?, string?>? resolveImagePath = null,
            Action<KeyEvent>? onKeyDown = null)
        {
            _schema = schema;
            _dataModel = dataModel;
            _onAction = onAction;
            _onKeyDown = onKeyDown;

            var bridge = App.Services?.GetService<PluginHostUiBridge>() ?? new PluginHostUiBridge();
            _renderer = new AwSurfaceRenderer(
                _dataModel,
                resolveImagePath ?? (p => p),
                (actionId, _, _, payload) =>
                {
                    var handler = _onAction?.Invoke(actionId, payload);
                    handler?.Invoke(_dataModel);
                    RequestRebuild();
                },
                active: true,
                allowNetworkImages: false,
                pickDirectory: bridge.PickDirectoryAsync,
                pickFiles: bridge.PickFilesAsync,
                saveFile: bridge.SaveFileAsync,
                onDropPaths: null,
                onCopyText: CopyTextToClipboard,
                onOpenUrl: AwPluginIconHelper.OpenExternalUrl,
                requestRebuild: RequestRebuild);
        }

        public void RequestRebuild()
        {
            if (!_disposed && IsMounted)
                Invalidate();
        }

        protected override Node Build()
        {
            var root = new Div
            {
                Style = "display:flex;flex-direction:column;padding:16px;gap:10px;min-height:0;",
                OnKeyDown = _onKeyDown
            };
            if (_schema.Root != null)
                root.Children.Add(_renderer.RenderV2(_schema.Root));
            return root;
        }

        protected override void OnUnmount()
        {
            Dispose();
            base.OnUnmount();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _renderer.Dispose();
        }
    }
}

/// <summary>
/// Full 1:1 AwAUI port of Views/Dialogs/PluginPanelDialog.cs for dual-pane interactive plugin panels.
/// Preserves scroll position across refreshes, enforces auto-load bottom guards, supports nested FormModal,
/// HeaderActions, search bars, session image resolution, network image gating, and Completed/Result return.
/// </summary>
public static class AwPluginPanelDialog
{
    private const long MaxRemoteThumbBytes = 2L * 1024 * 1024;
    private static readonly ConcurrentDictionary<string, byte[]?> RemoteImageCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> RemoteImageLoads = new(StringComparer.Ordinal);

    public static void ShowPanelModal(
        PluginSession session,
        PluginInvocation invocation,
        PluginPanelSchema initial,
        CancellationToken token = default)
        => GC.KeepAlive(ShowPanelModalAsync(session, invocation, initial, token));

    public static Task<PluginResult?> ShowPanelModalAsync(
        PluginSession session,
        PluginInvocation invocation,
        PluginPanelSchema initial,
        CancellationToken token = default,
        Action<Action<PluginResult?>>? onRegisterClose = null)
    {
        var tcs = new TaskCompletionSource<PluginResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        long modalId = 0;
        PanelController? controller = null;

        void Finish(PluginResult? result)
        {
            controller?.MarkClosed();
            if (tcs.TrySetResult(result))
                AwModalHost.Close(modalId);
        }

        controller = new PanelController(session, invocation, initial, token, Finish);
        onRegisterClose?.Invoke(Finish);

        var title = string.IsNullOrWhiteSpace(initial.Title) ? session.Manifest.Name : initial.Title;
        modalId = AwModalHost.Show(
            title,
            _ => new AwPluginPanelContent(controller),
            width: Math.Clamp(initial.Width > 0 ? initial.Width : 900, 520, 1280),
            maxHeight: Math.Clamp(initial.Height > 0 ? initial.Height : 620, 420, 900),
            subtitle: initial.Subtitle,
            onDismiss: () =>
            {
                controller.MarkClosed();
                tcs.TrySetResult(null);
            });

        return tcs.Task;
    }

    private sealed class PanelController
    {
        public readonly PluginSession Session;
        public readonly PluginInvocation Invocation;
        public readonly CancellationTokenSource Lifetime;
        public readonly ScrollController LeftScroll = new();
        public readonly ScrollController RightScroll = new();
        private readonly Action<PluginResult?> _finish;

        public PluginPanelSchema Current;
        public bool Busy;
        public string StatusText;
        public string LeftQuery;
        public string RightQuery;
        private bool _autoLoadBlockedAtBottom;
        private bool _closed;
        private Action? _onChanged;

        public PanelController(
            PluginSession session,
            PluginInvocation invocation,
            PluginPanelSchema initial,
            CancellationToken outerToken,
            Action<PluginResult?> finish)
        {
            Session = session;
            Invocation = invocation;
            Current = initial;
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
            _finish = finish;
            StatusText = initial.StatusText ?? "";
            LeftQuery = initial.LeftPane?.SearchQuery ?? "";
            RightQuery = initial.RightPane?.SearchQuery ?? "";

            LeftScroll.Scrolled += _ => CheckAutoLoad("left", LeftScroll);
            RightScroll.Scrolled += _ => CheckAutoLoad("right", RightScroll);

            if (initial.FormModal != null && !string.IsNullOrWhiteSpace(initial.FormModalSubmitActionId))
                GC.KeepAlive(OpenFormModalAsync(initial.FormModal, initial.FormModalSubmitActionId));
        }

        public void AttachView(Action? onChanged) => _onChanged = onChanged;

        public void MarkClosed()
        {
            if (_closed) return;
            _closed = true;
            try { Lifetime.Cancel(); } catch { }
            Lifetime.Dispose();
        }

        public void HandleSearch(string side)
        {
            var pane = side == "right" ? Current.RightPane : Current.LeftPane;
            if (pane == null || string.IsNullOrWhiteSpace(pane.SearchActionId)) return;
            var query = side == "right" ? RightQuery : LeftQuery;
            GC.KeepAlive(DispatchActionAsync(pane.SearchActionId, null, query, null, preserveScroll: false));
        }

        public void HandleLoadMore(string side, bool isAutoLoad)
        {
            var pane = side == "right" ? Current.RightPane : Current.LeftPane;
            if (pane?.FooterAction is { Enabled: true } fa)
                GC.KeepAlive(DispatchActionAsync(fa.Id, fa.Payload, null, null, preserveScroll: true, isAutoLoad: isAutoLoad));
        }

        public void HandleCardAction(string itemId, bool secondary)
        {
            var card = FindCardById(itemId);
            var act = secondary ? card?.SecondaryAction : card?.PrimaryAction;
            if (act is { Enabled: true })
                GC.KeepAlive(DispatchActionAsync(act.Id, act.Payload, null, null, preserveScroll: true));
        }

        public void HandleHeaderAction(PluginUiAction action)
        {
            if (!action.Enabled) return;
            GC.KeepAlive(DispatchActionAsync(action.Id, action.Payload, null, null, preserveScroll: true));
        }

        private void CheckAutoLoad(string side, ScrollController sc)
        {
            if (Busy || _closed || _autoLoadBlockedAtBottom) return;
            var maxY = sc.MaxOffset.Y;
            if (maxY <= 1 || sc.OffsetY < maxY - 40) return;
            var pane = side == "right" ? Current.RightPane : Current.LeftPane;
            if (pane?.FooterAction is { Enabled: true })
                HandleLoadMore(side, isAutoLoad: true);
        }

        private PluginPanelCard? FindCardById(string? id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            return Current.LeftPane?.Items?.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal))
                ?? Current.RightPane?.Items?.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
        }

        private async Task OpenFormModalAsync(PluginFormSchema formSchema, string submitActionId)
        {
            var values = await AwPluginSurfaceDialog.ShowFormModalAsync(formSchema).ConfigureAwait(false);
            if (values != null && !_closed)
                await DispatchActionAsync(submitActionId, null, null, values, preserveScroll: true).ConfigureAwait(false);
        }

        private async Task DispatchActionAsync(
            string actionId,
            Dictionary<string, JsonElement>? payload,
            string? searchQuery,
            Dictionary<string, JsonElement>? formValues,
            bool preserveScroll,
            bool isAutoLoad = false)
        {
            if (Busy || _closed || Lifetime.IsCancellationRequested) return;
            if (isAutoLoad && _autoLoadBlockedAtBottom) return;

            var prevLeftCount = Current.LeftPane?.Items?.Length ?? 0;
            var prevRightCount = Current.RightPane?.Items?.Length ?? 0;
            var savedLeftY = LeftScroll.OffsetY;
            var savedRightY = RightScroll.OffsetY;

            SetBusy(true, LocalizationText.Get("正在加载…"));
            try
            {
                var req = new PluginPanelActionRequest
                {
                    Invocation = Invocation,
                    ActionId = actionId,
                    Payload = payload,
                    SearchQuery = searchQuery,
                    FormValues = formValues
                };
                var timeout = TimeSpan.FromSeconds(120 + 30 * Math.Max(0, Invocation.Files.Length - 1));
                var next = await Session.InvokeUiActionAsync(req, timeout, Lifetime.Token).ConfigureAwait(false);
                if (_closed) return;

                var newLeftCount = next.LeftPane?.Items?.Length ?? 0;
                var newRightCount = next.RightPane?.Items?.Length ?? 0;
                _autoLoadBlockedAtBottom = isAutoLoad && newLeftCount <= prevLeftCount && newRightCount <= prevRightCount;

                Dispatcher.UIThread.Post(() =>
                {
                    if (_closed) return;
                    ApplySchema(next, preserveScroll, savedLeftY, savedRightY);
                });
            }
            catch (OperationCanceledException)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_closed) return;
                    if (isAutoLoad) _autoLoadBlockedAtBottom = true;
                    SetBusy(false, LocalizationText.Get("已取消"));
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_closed) return;
                    if (isAutoLoad) _autoLoadBlockedAtBottom = true;
                    SetBusy(false, ex.Message);
                });
            }
        }

        private void ApplySchema(PluginPanelSchema next, bool preserveScroll, double savedLeftY, double savedRightY)
        {
            Current = next;
            Busy = false;
            StatusText = next.StatusText ?? "";
            if (next.LeftPane?.SearchQuery != null) LeftQuery = next.LeftPane.SearchQuery;
            if (next.RightPane?.SearchQuery != null) RightQuery = next.RightPane.SearchQuery;
            _onChanged?.Invoke();

            var targetLeft = preserveScroll ? savedLeftY : 0;
            var targetRight = preserveScroll ? savedRightY : 0;
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                RestoreScroll(LeftScroll, targetLeft);
                RestoreScroll(RightScroll, targetRight);
            });

            if (next.Completed && next.Result != null)
            {
                _finish(next.Result);
                return;
            }

            if (next.FormModal != null && !string.IsNullOrWhiteSpace(next.FormModalSubmitActionId))
                GC.KeepAlive(OpenFormModalAsync(next.FormModal, next.FormModalSubmitActionId));
        }

        private static void RestoreScroll(ScrollController sc, double y)
        {
            var clamped = Math.Clamp(y, 0, Math.Max(0, sc.MaxOffset.Y));
            sc.JumpTo(0, clamped);
        }

        private void SetBusy(bool busy, string? status)
        {
            Busy = busy;
            if (status != null) StatusText = status;
            Dispatcher.UIThread.Post(() => { if (!_closed) _onChanged?.Invoke(); });
        }

        public bool IsClosed => _closed;

        public void NotifyRemoteImageLoaded()
        {
            if (!_closed) _onChanged?.Invoke();
        }
    }

    private static async Task LoadRemoteImageAsync(string url, Action onLoaded, Func<bool> isAlive)
    {
        try
        {
            var load = RemoteImageLoads.GetOrAdd(
                url,
                key => new Lazy<Task<byte[]?>>(() => FetchRemoteImageBytesAsync(key), LazyThreadSafetyMode.ExecutionAndPublication));
            byte[]? bytes;
            try { bytes = await load.Value.ConfigureAwait(false); }
            finally
            {
                if (RemoteImageLoads.TryGetValue(url, out var cur) && ReferenceEquals(cur, load))
                    RemoteImageLoads.TryRemove(url, out _);
            }
            if (bytes is not { Length: > 0 } || !isAlive()) return;
            Dispatcher.UIThread.Post(() => { if (isAlive()) onLoaded(); });
        }
        catch { }
    }

    private static async Task<byte[]?> FetchRemoteImageBytesAsync(string url)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await AwPluginIconHelper.SharedMarketHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength is > MaxRemoteThumbBytes) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[8192];
            int n;
            while ((n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n > MaxRemoteThumbBytes) return null;
                ms.Write(buf, 0, n);
            }
            var bytes = ms.Length > 0 ? ms.ToArray() : null;
            RemoteImageCache[url] = bytes;
            return bytes;
        }
        catch
        {
            RemoteImageCache[url] = null;
            return null;
        }
    }

    private sealed class AwPluginPanelContent : global::AwAUI.UI.Component
    {
        private readonly PanelController _ctrl;

        public AwPluginPanelContent(PanelController ctrl) => _ctrl = ctrl;

        protected override void OnMount()
        {
            base.OnMount();
            _ctrl.AttachView(() => { if (IsMounted) Invalidate(); });
        }

        protected override void OnUnmount()
        {
            // Do NOT cancel _ctrl.Lifetime here because a nested FormModal temporarily hides this view inside AwModalOverlay.
            _ctrl.AttachView(null);
            base.OnUnmount();
        }

        protected override Node Build()
        {
            var schema = _ctrl.Current;
            var root = new Div
            {
                Style = "display:flex;flex-direction:column;flex:1;min-height:420px;max-height:76vh;padding:12px 16px 14px 16px;gap:10px;overflow:hidden;"
            };

            if (schema.HeaderActions is { Length: > 0 })
            {
                var headerBar = new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;flex-shrink:0;"
                };
                foreach (var act in schema.HeaderActions)
                {
                    var captured = act;
                    var style = (act.Style ?? "secondary").ToLowerInvariant();
                    headerBar.Children.Add(GlobalControls.Button(
                        act.Label,
                        () => _ctrl.HandleHeaderAction(captured),
                        style is "primary" or "ghost" ? style : "secondary",
                        compact: true,
                        enabled: act.Enabled && !_ctrl.Busy));
                }
                root.Children.Add(headerBar);
            }

            var hasLeft = schema.LeftPane != null;
            var hasRight = schema.RightPane != null;
            if (hasLeft && hasRight)
            {
                var split = new Div
                {
                    Style = "display:grid;grid-template-columns:minmax(260px,1.25fr) minmax(220px,1fr);column-gap:14px;flex:1;min-height:0;overflow:hidden;"
                };
                split.Children.Add(BuildPane("left", schema.LeftPane!, _ctrl.LeftScroll));
                split.Children.Add(BuildPane("right", schema.RightPane!, _ctrl.RightScroll));
                root.Children.Add(split);
            }
            else if (hasLeft)
            {
                root.Children.Add(BuildPane("left", schema.LeftPane!, _ctrl.LeftScroll));
            }
            else if (hasRight)
            {
                root.Children.Add(BuildPane("right", schema.RightPane!, _ctrl.RightScroll));
            }

            var hasFooter = _ctrl.Busy || !string.IsNullOrWhiteSpace(_ctrl.StatusText) || !string.IsNullOrWhiteSpace(schema.FooterHint);
            if (hasFooter)
            {
                var footer = new Div { Style = "display:flex;flex-direction:column;gap:4px;flex-shrink:0;" };
                if (_ctrl.Busy)
                    footer.Children.Add(new AwAnimatedProgressBar { IsIndeterminate = true, Height = 3f });
                if (!string.IsNullOrWhiteSpace(_ctrl.StatusText))
                {
                    footer.Children.Add(new Span(_ctrl.StatusText)
                    {
                        Style = "font-size:12px;color:var(--text-muted);white-space:pre-wrap;line-height:1.35;"
                    });
                }
                if (!string.IsNullOrWhiteSpace(schema.FooterHint))
                {
                    footer.Children.Add(new Span(schema.FooterHint)
                    {
                        Style = "font-size:11px;color:var(--text-muted);opacity:0.75;white-space:pre-wrap;line-height:1.35;"
                    });
                }
                root.Children.Add(footer);
            }

            return root;
        }

        private Div BuildPane(string side, PluginPanelPane pane, ScrollController scroll)
        {
            var col = new Div
            {
                Style = "display:flex;flex-direction:column;gap:8px;flex:1;min-height:0;min-width:0;overflow:hidden;"
            };
            if (!string.IsNullOrWhiteSpace(pane.Title))
            {
                col.Children.Add(new Span(pane.Title)
                {
                    Style = "font-size:12px;font-weight:600;color:var(--text-secondary);margin-left:2px;flex-shrink:0;"
                });
            }

            if (!string.IsNullOrWhiteSpace(pane.SearchActionId))
            {
                var searchRow = new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;"
                };
                var inputBox = new Div
                {
                    Style = "flex:1;min-width:0;height:30px;padding:0 10px;border-radius:8px;background:var(--surface-elevated);box-shadow:var(--control-surface-shadow);display:flex;align-items:center;"
                };
                var query = side == "right" ? _ctrl.RightQuery : _ctrl.LeftQuery;
                inputBox.Children.Add(new global::AwAUI.UI.Input
                {
                    Value = query,
                    Placeholder = pane.SearchPlaceholder ?? LocalizationText.Get("搜索…"),
                    Style = "flex:1;height:26px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12.5px;caret-color:var(--input-caret);",
                    OnInput = e =>
                    {
                        if (side == "right") _ctrl.RightQuery = e.Value ?? "";
                        else _ctrl.LeftQuery = e.Value ?? "";
                    },
                    OnSubmit = e =>
                    {
                        if (side == "right") _ctrl.RightQuery = e.Value ?? "";
                        else _ctrl.LeftQuery = e.Value ?? "";
                        _ctrl.HandleSearch(side);
                    }
                });
                searchRow.Children.Add(inputBox);
                searchRow.Children.Add(GlobalControls.Button(
                    LocalizationText.Get("搜索"),
                    () => _ctrl.HandleSearch(side),
                    "secondary",
                    compact: true,
                    enabled: !_ctrl.Busy));
                col.Children.Add(searchRow);
            }

            var list = new Div
            {
                Style = "flex:1;min-height:0;overflow-y:auto;overflow-x:hidden;display:flex;flex-direction:column;gap:4px;padding:6px;"
            };
            if (pane.Items is not { Length: > 0 })
            {
                if (!string.IsNullOrWhiteSpace(pane.EmptyText))
                {
                    list.Children.Add(new Div
                    {
                        Style = "padding:24px 12px;display:flex;align-items:center;justify-content:center;",
                        Children =
                        {
                            new Span(pane.EmptyText) { Style = "font-size:12px;color:var(--text-muted);text-align:center;" }
                        }
                    });
                }
            }
            else
            {
                foreach (var card in pane.Items)
                    list.Children.Add(BuildCard(card));
            }

            if (pane.FooterAction is { } fa)
            {
                var label = string.IsNullOrWhiteSpace(fa.Label)
                    ? LocalizationText.Get("继续滚动自动加载更多…")
                    : fa.Label;
                list.Children.Add(new Div
                {
                    Style = "display:flex;justify-content:center;padding:4px 0 2px 0;",
                    Children =
                    {
                        GlobalControls.Button(
                            label,
                            () => _ctrl.HandleLoadMore(side, isAutoLoad: false),
                            "ghost",
                            compact: true,
                            enabled: fa.Enabled && !_ctrl.Busy)
                    }
                });
            }

            var cardSurface = new Div
            {
                Class = "settings-group",
                Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;",
                Children = { AppScrollArea.Wrap(list, vertical: true, horizontal: false, controller: scroll, key: $"panel-scroll:{side}") }
            };
            col.Children.Add(cardSurface);
            return col;
        }

        private Div BuildCard(PluginPanelCard card)
        {
            var row = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:10px;padding:9px 10px;border-radius:8px;min-width:0;"
            };

            if (!string.IsNullOrWhiteSpace(card.ImagePath))
            {
                var thumb = BuildCardThumbnail(card.ImagePath);
                if (thumb != null) row.Children.Add(thumb);
            }

            var info = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:2px;" };
            var titleLine = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;" };
            titleLine.Children.Add(new Span(card.Title)
            {
                Style = "font-size:12.5px;font-weight:500;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;flex:1;min-width:0;"
            });
            if (!string.IsNullOrWhiteSpace(card.Badge))
            {
                titleLine.Children.Add(new Div
                {
                    Class = "plugin-tag-pill",
                    Children = { new Span(card.Badge) }
                });
            }
            info.Children.Add(titleLine);

            if (!string.IsNullOrWhiteSpace(card.Subtitle))
            {
                info.Children.Add(new Span(card.Subtitle)
                {
                    Style = "font-size:11.5px;color:var(--text-muted);line-height:1.35;white-space:pre-wrap;overflow:hidden;"
                });
            }
            row.Children.Add(info);

            if (card.SecondaryAction != null || card.PrimaryAction != null)
            {
                var actions = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;" };
                var itemId = card.Id;
                if (card.SecondaryAction is { } sec)
                {
                    actions.Children.Add(GlobalControls.Button(
                        sec.Label,
                        () => _ctrl.HandleCardAction(itemId, secondary: true),
                        "secondary",
                        compact: true,
                        enabled: sec.Enabled && !_ctrl.Busy));
                }
                if (card.PrimaryAction is { } pri)
                {
                    actions.Children.Add(GlobalControls.Button(
                        pri.Label,
                        () => _ctrl.HandleCardAction(itemId, secondary: false),
                        "primary",
                        compact: true,
                        enabled: pri.Enabled && !_ctrl.Busy));
                }
                row.Children.Add(actions);
            }
            return row;
        }

        private Node? BuildCardThumbnail(string rawPath)
        {
            var resolved = _ctrl.Session.ResolveUiImagePath(rawPath) ?? rawPath;
            if (Uri.TryCreate(resolved, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
            {
                if (!_ctrl.Session.AllowsNetworkImages || uri.Scheme != "https") return null;
                var url = uri.AbsoluteUri;
                if (RemoteImageCache.TryGetValue(url, out var cached))
                {
                    if (cached is not { Length: > 0 }) return null;
                    return new Image
                    {
                        Source = ImageSource.FromBytes(cached, url),
                        Width = 44,
                        Height = 44,
                        Style = "width:44px;height:44px;border-radius:8px;object-fit:cover;flex-shrink:0;display:block;"
                    };
                }
                GC.KeepAlive(LoadRemoteImageAsync(url, _ctrl.NotifyRemoteImageLoaded, () => !_ctrl.IsClosed && IsMounted));
                return new Div
                {
                    Style = "width:44px;height:44px;border-radius:8px;background:var(--surface-muted);flex-shrink:0;"
                };
            }

            if (File.Exists(resolved))
            {
                return new Image
                {
                    Source = ImageSource.FromFile(resolved),
                    Width = 44,
                    Height = 44,
                    Style = "width:44px;height:44px;border-radius:8px;object-fit:cover;flex-shrink:0;display:block;"
                };
            }
            return null;
        }
    }
}

/// <summary>
/// Full 1:1 compact macOS modal porting Views/Dialogs/ConversionOptionsDialog.axaml(.cs).
/// </summary>
public static class AwConversionOptionsDialog
{
    public static Task<Dictionary<string, JsonElement>?> ShowAsync(
        ConversionDialogPayload payload,
        Action<Action<Dictionary<string, JsonElement>?>>? onRegisterClose = null)
    {
        var suffix = payload.FileNames.Length switch
        {
            0 => "",
            1 => " · " + payload.FileNames[0],
            _ => " · " + LocalizationText.Get("{0} 个文件", payload.FileNames.Length)
        };
        var title = LocalizationText.Get("文件转换") + suffix;

        return AwModalHost.ShowAsync<Dictionary<string, JsonElement>?>(
            title,
            finish =>
            {
                onRegisterClose?.Invoke(finish);
                return new ConversionOptionsContent(payload, finish);
            },
            width: 460,
            maxHeight: 660);
    }

    private sealed class ConversionOptionsContent : global::AwAUI.UI.Component
    {
        private readonly ConversionDialogPayload _payload;
        private readonly Action<Dictionary<string, JsonElement>?> _finish;
        private readonly List<FileConversionFormat> _formats = [];
        private readonly List<(string Name, string Path)> _orderedFiles = [];
        private readonly double _imageRatio = 1;

        private FileConversionFormat _selectedFormat;
        private bool _formatMenuOpen;
        private int _quality = 90;
        private string _resizeMode = "original";
        private int _scalePercent = 50;
        private int _maxEdge = 1920;
        private int _width = 1920;
        private int _height = 1080;
        private bool _stripMetadata;
        private string _pdfLayout = "fit-image";
        private string _pageRange = "";
        private int _pdfDpi = 144;
        private string _pdfCompressLevel = "balanced";
        private bool _enableOcr = true;
        private bool _exportAllSheets;
        private bool _normalizeLineEndings = true;
        private string _videoPreset = "balanced";
        private string _videoCodec = "h264";
        private int _audioBitrate = 192;
        private int _gifFps = 10;
        private int _gifMaxWidth = 640;
        private int _gifMaxSeconds = 30;
        private bool _outputToSubfolder;
        private bool _subfolderTouched;
        private string? _error;

        public ConversionOptionsContent(ConversionDialogPayload payload, Action<Dictionary<string, JsonElement>?> finish)
        {
            _payload = payload;
            _finish = finish;

            for (var i = 0; i < payload.FilePaths.Length; i++)
            {
                var name = i < payload.FileNames.Length ? payload.FileNames[i] : Path.GetFileName(payload.FilePaths[i]);
                _orderedFiles.Add((name, payload.FilePaths[i]));
            }
            foreach (var raw in payload.AvailableFormats)
                if (Enum.TryParse<FileConversionFormat>(raw, ignoreCase: true, out var format))
                    _formats.Add(format);

            _selectedFormat = Enum.TryParse<FileConversionFormat>(payload.DefaultFormat, true, out var parsed) && _formats.Contains(parsed)
                ? parsed
                : _formats.FirstOrDefault();

            if (payload.ImageWidth is > 0 && payload.ImageHeight is > 0)
            {
                _imageRatio = (double)payload.ImageWidth.Value / payload.ImageHeight.Value;
                var scale = Math.Min(1d, Math.Min(8192d / Math.Max(payload.ImageWidth.Value, payload.ImageHeight.Value),
                    Math.Sqrt(32_000_000d / ((double)payload.ImageWidth.Value * payload.ImageHeight.Value))));
                _width = Math.Max(1, (int)Math.Floor(payload.ImageWidth.Value * scale));
                _height = Math.Max(1, (int)Math.Floor(payload.ImageHeight.Value * scale));
            }
            _outputToSubfolder = payload.DefaultSubfolder;
            if (_selectedFormat is FileConversionFormat.Webp or FileConversionFormat.Heic)
                _quality = 85;
        }

        public void Confirm()
        {
            try
            {
                _error = null;
                _finish(BuildParameters());
            }
            catch (InvalidOperationException ex)
            {
                _error = ex.Message;
                if (IsMounted) Invalidate();
            }
        }

        private void SelectFormat(FileConversionFormat next)
        {
            _formatMenuOpen = false;
            _error = null;
            _selectedFormat = next;
            if (!_subfolderTouched)
            {
                _outputToSubfolder = next is FileConversionFormat.PdfToPng or FileConversionFormat.PdfToJpg
                    || (_payload.Category == "spreadsheet" && _exportAllSheets);
            }
            if (next is FileConversionFormat.Webp or FileConversionFormat.Heic && _quality == 90)
                _quality = 85;
            else if (next == FileConversionFormat.Jpg && _quality == 85)
                _quality = 90;
            Invalidate();
        }

        protected override Node Build()
        {
            var root = new Div
            {
                Style = "display:flex;flex-direction:column;padding:12px 16px 16px 16px;gap:10px;",
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Enter" && ke.Modifiers == KeyModifiers.None)
                    {
                        ke.StopPropagation();
                        Confirm();
                    }
                }
            };

            // Target format dropdown
            var formatGroup = new Div { Class = "settings-group", Style = _formatMenuOpen ? "overflow:visible;position:relative;z-index:520;" : "" };
            formatGroup.Children.Add(CompactRow(LocalizationText.Get("目标格式"), BuildFormatSelect(), divider: false));
            root.Children.Add(formatGroup);

            var isImageRaster = _selectedFormat is FileConversionFormat.Png or FileConversionFormat.Jpg
                or FileConversionFormat.Webp or FileConversionFormat.Heic or FileConversionFormat.Tiff;
            var isIcon = _selectedFormat is FileConversionFormat.Ico or FileConversionFormat.Icns;
            if (isImageRaster || isIcon)
            {
                var rows = new List<Node>();
                var showQuality = _selectedFormat is FileConversionFormat.Jpg or FileConversionFormat.Webp or FileConversionFormat.Heic;
                if (showQuality)
                    rows.Add(CompactRow(LocalizationText.Get("画质"), BuildQualitySlider(), divider: isImageRaster));
                if (isImageRaster)
                {
                    rows.Add(CompactRow(LocalizationText.Get("尺寸"), GlobalControls.SegmentedBar<string>(
                        [
                            ("original", LocalizationText.Get("原尺寸"), null, null),
                            ("scale", LocalizationText.Get("按比例"), null, null),
                            ("max-edge", LocalizationText.Get("限制长边"), null, null),
                            ("exact", LocalizationText.Get("自定义"), null, null)
                        ],
                        _resizeMode,
                        v => { _resizeMode = v; Invalidate(); },
                        "segmented-control"), divider: true));

                    if (_resizeMode == "scale")
                        rows.Add(CompactRow(LocalizationText.Get("缩放比例"), NumberField(_scalePercent, 10, 200, 10, "%", v => _scalePercent = v), divider: true));
                    else if (_resizeMode == "max-edge")
                        rows.Add(CompactRow(LocalizationText.Get("最长边"), NumberField(_maxEdge, 64, 8192, 64, "px", v => _maxEdge = v), divider: true));
                    else if (_resizeMode == "exact")
                        rows.Add(CompactRow(LocalizationText.Get("宽高"), BuildExactSizeEditors(), divider: true));

                    rows.Add(CompactToggleRow(
                        LocalizationText.Get("去除位置与相机信息"),
                        _stripMetadata,
                        v => { _stripMetadata = v; Invalidate(); },
                        divider: false,
                        tooltip: LocalizationText.Get("导出时移除 GPS 定位、相机型号等 EXIF 元数据")));
                }
                if (rows.Count > 0)
                    root.Children.Add(MakeGroup(rows));
            }

            var isPdf = _selectedFormat is FileConversionFormat.ImagesToPdf or FileConversionFormat.PdfMerge
                or FileConversionFormat.PdfCompress or FileConversionFormat.PdfToPng or FileConversionFormat.PdfToJpg
                or FileConversionFormat.PdfToTxt or FileConversionFormat.PdfToMarkdown;
            if (isPdf)
            {
                var rows = new List<Node>();
                if (_selectedFormat == FileConversionFormat.ImagesToPdf)
                {
                    rows.Add(CompactRow(LocalizationText.Get("页面布局"), GlobalControls.SegmentedBar<string>(
                        [
                            ("fit-image", LocalizationText.Get("按图片尺寸"), null, null),
                            ("a4", LocalizationText.Get("A4 居中"), null, null)
                        ],
                        _pdfLayout,
                        v => { _pdfLayout = v; Invalidate(); },
                        "segmented-control"), divider: _payload.CanReorder && _orderedFiles.Count > 1));
                }
                if (_payload.CanReorder && _orderedFiles.Count > 1 && _selectedFormat is FileConversionFormat.ImagesToPdf or FileConversionFormat.PdfMerge)
                    rows.Add(BuildReorderRow());
                if (_selectedFormat is FileConversionFormat.PdfToPng or FileConversionFormat.PdfToJpg)
                {
                    rows.Add(CompactRow(LocalizationText.Get("页码范围"), new global::AwAUI.UI.Input
                    {
                        Value = _pageRange,
                        Placeholder = LocalizationText.Get("全部（例如 1-5, 8）"),
                        Style = "flex:1;height:28px;padding:0 6px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12.5px;caret-color:var(--input-caret);",
                        OnInput = e => _pageRange = e.Value ?? ""
                    }, divider: true));
                    rows.Add(CompactRow(LocalizationText.Get("清晰度"), GlobalControls.SegmentedBar<int>(
                        [
                            (144, LocalizationText.Get("标准"), null, null),
                            (216, LocalizationText.Get("高清"), null, null),
                            (300, LocalizationText.Get("打印"), null, null)
                        ],
                        _pdfDpi,
                        v => { _pdfDpi = v; Invalidate(); },
                        "segmented-control"), divider: false));
                }
                if (_selectedFormat == FileConversionFormat.PdfCompress)
                {
                    rows.Add(CompactRow(LocalizationText.Get("压缩强度"), GlobalControls.SegmentedBar<string>(
                        [
                            ("light", LocalizationText.Get("轻度"), null, null),
                            ("balanced", LocalizationText.Get("均衡"), null, null),
                            ("small", LocalizationText.Get("极小"), null, null)
                        ],
                        _pdfCompressLevel,
                        v => { _pdfCompressLevel = v; Invalidate(); },
                        "segmented-control"), divider: false));
                }
                if (_selectedFormat is FileConversionFormat.PdfToTxt or FileConversionFormat.PdfToMarkdown)
                {
                    rows.Add(CompactToggleRow(
                        LocalizationText.Get("扫描页自动文字识别 (OCR)"),
                        _enableOcr,
                        v => { _enableOcr = v; Invalidate(); },
                        divider: false));
                }
                if (rows.Count > 0)
                    root.Children.Add(MakeGroup(rows));
            }

            var isXlsxExport = _payload.Category == "spreadsheet"
                && _selectedFormat is FileConversionFormat.Csv or FileConversionFormat.Tsv or FileConversionFormat.Json;
            var isUtf8 = _selectedFormat == FileConversionFormat.Utf8;
            if (isXlsxExport)
            {
                root.Children.Add(MakeGroup([CompactToggleRow(
                    LocalizationText.Get("导出全部工作表"),
                    _exportAllSheets,
                    v =>
                    {
                        _exportAllSheets = v;
                        if (!_subfolderTouched) _outputToSubfolder = v;
                        Invalidate();
                    },
                    divider: false)]));
            }
            else if (isUtf8)
            {
                root.Children.Add(MakeGroup([CompactToggleRow(
                    LocalizationText.Get("统一为 LF 换行符"),
                    _normalizeLineEndings,
                    v => { _normalizeLineEndings = v; Invalidate(); },
                    divider: false)]));
            }

            if (_selectedFormat is FileConversionFormat.Mp4 or FileConversionFormat.M4a or FileConversionFormat.Gif)
            {
                var rows = new List<Node>();
                if (_selectedFormat == FileConversionFormat.Mp4)
                {
                    rows.Add(CompactRow(LocalizationText.Get("画质预设"), GlobalControls.SegmentedBar<string>(
                        [
                            ("high", LocalizationText.Get("高画质"), null, null),
                            ("balanced", LocalizationText.Get("均衡 1080p"), null, null),
                            ("small", LocalizationText.Get("紧凑 720p"), null, null)
                        ],
                        _videoPreset,
                        v => { _videoPreset = v; Invalidate(); },
                        "segmented-control"), divider: true));
                    rows.Add(CompactRow(LocalizationText.Get("视频编码"), GlobalControls.SegmentedBar<string>(
                        [("h264", "H.264", null, null), ("hevc", "HEVC", null, null)],
                        _videoCodec,
                        v => { _videoCodec = v; Invalidate(); },
                        "segmented-control"), divider: false));
                }
                else if (_selectedFormat == FileConversionFormat.M4a)
                {
                    rows.Add(CompactRow(LocalizationText.Get("音频码率"), GlobalControls.SegmentedBar<int>(
                        [(128, "128k", null, null), (192, "192k", null, null), (256, "256k", null, null), (320, "320k", null, null)],
                        _audioBitrate,
                        v => { _audioBitrate = v; Invalidate(); },
                        "segmented-control"), divider: false));
                }
                else if (_selectedFormat == FileConversionFormat.Gif)
                {
                    rows.Add(CompactRow(LocalizationText.Get("帧率"), GlobalControls.SegmentedBar<int>(
                        [(8, "8 fps", null, null), (10, "10 fps", null, null), (15, "15 fps", null, null)],
                        _gifFps,
                        v => { _gifFps = v; Invalidate(); },
                        "segmented-control"), divider: true));
                    rows.Add(CompactRow(LocalizationText.Get("最大宽度"), GlobalControls.SegmentedBar<int>(
                        [(480, "480px", null, null), (640, "640px", null, null), (800, "800px", null, null)],
                        _gifMaxWidth,
                        v => { _gifMaxWidth = v; Invalidate(); },
                        "segmented-control"), divider: true));
                    rows.Add(CompactRow(LocalizationText.Get("时长上限"), NumberField(_gifMaxSeconds, 3, 60, 5, LocalizationText.Get("秒"), v => _gifMaxSeconds = v), divider: false));
                }
                root.Children.Add(MakeGroup(rows));
            }

            // Output folder group
            root.Children.Add(MakeGroup([CompactToggleRow(
                LocalizationText.Get("输出到独立子文件夹"),
                _outputToSubfolder,
                v => { _subfolderTouched = true; _outputToSubfolder = v; Invalidate(); },
                divider: false)]));

            if (!string.IsNullOrWhiteSpace(_error))
            {
                root.Children.Add(new Span(_error)
                {
                    Style = "font-size:12px;color:var(--danger);line-height:1.4;white-space:pre-wrap;"
                });
            }

            var footer = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;margin-top:2px;" };
            footer.Children.Add(GlobalControls.Button(LocalizationText.Get("ui.094"), () => _finish(null), "secondary", compact: true));
            footer.Children.Add(GlobalControls.Button(LocalizationText.Get("开始转换"), Confirm, "primary", compact: true));
            root.Children.Add(footer);
            return root;
        }

        private Node BuildFormatSelect()
        {
            var wrapper = new Div { Style = _formatMenuOpen ? "position:relative;flex:1;min-width:0;z-index:520;" : "position:relative;flex:1;min-width:0;" };
            var label = _formats.Count > 0 ? FormatDisplayName(_selectedFormat) : LocalizationText.Get("无可用格式");
            var trigger = new Div
            {
                Class = _formatMenuOpen ? "plugin-select-trigger open" : "plugin-select-trigger",
                Style = "height:28px;width:100%;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;padding:0 8px 0 10px;border-radius:7px;background:transparent;cursor:pointer;box-sizing:border-box;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (_formats.Count == 0) return;
                    _formatMenuOpen = !_formatMenuOpen;
                    Invalidate();
                }
            };
            trigger.Children.Add(new Span(label)
            {
                Style = "font-size:12.5px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;flex:1;min-width:0;"
            });
            trigger.Children.Add(FluentIcon.Create(AppIcons.ChevronDown, 12, ThemeStylesheet.IsDark ? "#9CA3AF" : "#6B7280"));
            wrapper.Children.Add(trigger);

            if (_formatMenuOpen)
            {
                var menu = new Div
                {
                    Style = "position:absolute;left:0;right:0;top:32px;z-index:200;max-height:240px;overflow-y:auto;border-radius:10px;padding:4px;background:var(--surface-elevated);box-shadow:var(--control-surface-shadow);display:flex;flex-direction:column;gap:2px;"
                };
                foreach (var fmt in _formats)
                {
                    var captured = fmt;
                    var selected = fmt == _selectedFormat;
                    menu.Children.Add(new Div
                    {
                        Style = $"padding:6px 10px;border-radius:6px;cursor:pointer;font-size:12.5px;color:var(--text-primary);{(selected ? "background:var(--interaction-selected);font-weight:500;" : "")}",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            SelectFormat(captured);
                        },
                        Children = { new Span(FormatDisplayName(fmt)) }
                    });
                }
                wrapper.Children.Add(menu);
            }
            return wrapper;
        }

        private Node BuildQualitySlider()
        {
            var row = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;" };
            var pct = (_quality - 10) / 90.0 * 100.0;
            void UpdateFromPointer(PointerEvent e)
            {
                if (e.CurrentTarget == null) return;
                var rect = e.CurrentTarget.GetBoundingClientRect();
                if (rect.Width <= 1) return;
                var t = Math.Clamp((e.Position.X - rect.X) / rect.Width, 0, 1);
                var next = Math.Clamp((int)Math.Round(10 + t * 90), 10, 100);
                if (next != _quality)
                {
                    _quality = next;
                    Invalidate();
                }
            }
            var track = new Div
            {
                Style = "position:relative;flex:1;height:18px;display:flex;align-items:center;cursor:pointer;",
                OnPointerDown = e =>
                {
                    e.CurrentTarget?.SetPointerCapture(e.PointerId);
                    UpdateFromPointer(e);
                },
                OnPointerMove = e =>
                {
                    if (e.CurrentTarget?.HasPointerCapture(e.PointerId) == true)
                        UpdateFromPointer(e);
                },
                OnPointerUp = e => e.CurrentTarget?.ReleasePointerCapture(e.PointerId)
            };
            var rail = new Div { Style = "position:relative;width:100%;height:4px;border-radius:999px;background:var(--slider-rail);" };
            rail.Children.Add(new Div { Style = $"height:100%;width:{pct:0.#}%;border-radius:999px;background:var(--slider-fill);" });
            rail.Children.Add(new Div
            {
                Style = $"position:absolute;top:-5px;left:{pct:0.#}%;width:14px;height:14px;margin-left:-7px;border-radius:999px;background:var(--slider-thumb);border:0.5px solid var(--slider-thumb-border);box-shadow:0 1px 2px rgba(0,0,0,0.18);"
            });
            track.Children.Add(rail);
            row.Children.Add(track);
            row.Children.Add(new Span($"{_quality}%")
            {
                Style = "font-size:12px;color:var(--text-muted);width:36px;text-align:right;flex-shrink:0;"
            });
            return row;
        }

        private Node BuildExactSizeEditors()
        {
            var row = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex:1;min-width:0;" };
            row.Children.Add(NumberField(_width, 1, 8192, 1, "", next =>
            {
                _width = next;
                if (_payload.FileNames.Length == 1 && _payload.ImageWidth != null)
                    _height = Math.Clamp((int)Math.Round(next / _imageRatio), 1, 8192);
                Invalidate();
            }));
            row.Children.Add(new Span("×") { Style = "color:var(--text-secondary);font-size:12px;" });
            row.Children.Add(NumberField(_height, 1, 8192, 1, "", next =>
            {
                _height = next;
                if (_payload.FileNames.Length == 1 && _payload.ImageHeight != null)
                    _width = Math.Clamp((int)Math.Round(next * _imageRatio), 1, 8192);
                Invalidate();
            }));
            return row;
        }

        private Node BuildReorderRow()
        {
            var box = new Div { Style = "display:flex;flex-direction:column;gap:6px;padding:8px 14px;" };
            box.Children.Add(new Span(LocalizationText.Get("合并顺序"))
            {
                Style = "font-size:12.5px;color:var(--text-primary);"
            });
            var list = new Div { Style = "display:flex;flex-direction:column;gap:2px;max-height:144px;overflow-y:auto;" };
            for (var i = 0; i < _orderedFiles.Count; i++)
            {
                var idx = i;
                var item = _orderedFiles[i];
                var row = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-height:26px;" };
                row.Children.Add(new Span((i + 1).ToString()) { Style = "width:18px;font-size:11.5px;color:var(--text-muted);" });
                row.Children.Add(new Span(item.Name) { Style = "flex:1;min-width:0;font-size:12px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
                row.Children.Add(GlobalControls.Button(null, () => MoveItem(idx, idx - 1), "ghost", iconPath: AppIcons.Up, iconSize: 12, isIconOnly: true, enabled: idx > 0));
                row.Children.Add(GlobalControls.Button(null, () => MoveItem(idx, idx + 1), "ghost", iconPath: AppIcons.Down, iconSize: 12, isIconOnly: true, enabled: idx < _orderedFiles.Count - 1));
                list.Children.Add(row);
            }
            box.Children.Add(list);
            return box;
        }

        private void MoveItem(int from, int to)
        {
            if (to < 0 || to >= _orderedFiles.Count || from == to) return;
            (_orderedFiles[from], _orderedFiles[to]) = (_orderedFiles[to], _orderedFiles[from]);
            Invalidate();
        }

        private Node NumberField(int value, int min, int max, int step, string unit, Action<int> onChanged)
        {
            var row = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex:1;min-width:0;" };
            row.Children.Add(new global::AwAUI.UI.Input
            {
                Value = value.ToString(CultureInfo.InvariantCulture),
                InputMode = "numeric",
                Style = "flex:1;min-width:48px;height:26px;padding:0 6px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12.5px;caret-color:var(--input-caret);",
                OnInput = e =>
                {
                    if (int.TryParse(e.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                        onChanged(Math.Clamp(parsed, min, max));
                }
            });
            if (!string.IsNullOrEmpty(unit))
                row.Children.Add(new Span(unit) { Style = "font-size:12px;color:var(--text-muted);flex-shrink:0;" });
            row.Children.Add(GlobalControls.Button("−", () => { onChanged(Math.Clamp(value - step, min, max)); Invalidate(); }, "ghost", compact: true));
            row.Children.Add(GlobalControls.Button("+", () => { onChanged(Math.Clamp(value + step, min, max)); Invalidate(); }, "ghost", compact: true));
            return row;
        }

        private static Div MakeGroup(IReadOnlyList<Node> rows)
        {
            var group = new Div { Class = "settings-group" };
            foreach (var r in rows) group.Children.Add(r);
            return group;
        }

        private static Div CompactRow(string label, Node control, bool divider)
        {
            var border = divider ? "border-bottom:1px solid var(--dialog-divider);" : "";
            var row = new Div
            {
                Style = $"display:grid;grid-template-columns:96px minmax(0,1fr);column-gap:8px;align-items:center;min-height:36px;padding:4px 14px;{border}"
            };
            row.Children.Add(new Span(label) { Style = "font-size:12.5px;color:var(--text-primary);" });
            row.Children.Add(control);
            return row;
        }

        private static Div CompactToggleRow(string label, bool isOn, Action<bool> onToggle, bool divider, string? tooltip = null)
        {
            var border = divider ? "border-bottom:1px solid var(--dialog-divider);" : "";
            var row = new Div
            {
                Style = $"display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;min-height:36px;padding:4px 14px;{border}"
            };
            if (!string.IsNullOrEmpty(tooltip)) row.Attributes["title"] = tooltip;
            row.Children.Add(new Span(label) { Style = "font-size:12.5px;color:var(--text-primary);flex:1;min-width:0;" });
            row.Children.Add(GlobalControls.CompactToggleSwitch(isOn, onToggle));
            return row;
        }

        private Dictionary<string, JsonElement> BuildParameters()
        {
            if (_formats.Count == 0)
                throw new InvalidOperationException(LocalizationText.Get("当前文件没有可用的转换格式。"));

            var format = _selectedFormat;
            var parameters = new Dictionary<string, JsonElement>
            {
                ["targetFormat"] = JsonSerializer.SerializeToElement(format.ToString(), PluginJsonContext.Default.String),
                ["outputToSubfolder"] = JsonSerializer.SerializeToElement(_outputToSubfolder, PluginJsonContext.Default.Boolean)
            };

            var isImageRaster = format is FileConversionFormat.Png or FileConversionFormat.Jpg
                or FileConversionFormat.Webp or FileConversionFormat.Heic or FileConversionFormat.Tiff;
            if (format is FileConversionFormat.Jpg or FileConversionFormat.Webp or FileConversionFormat.Heic)
                parameters["quality"] = JsonSerializer.SerializeToElement(_quality, PluginJsonContext.Default.Int32);

            if (isImageRaster)
            {
                parameters["resizeMode"] = JsonSerializer.SerializeToElement(_resizeMode, PluginJsonContext.Default.String);
                if (_resizeMode == "scale")
                {
                    if (_scalePercent is < 10 or > 200)
                        throw new InvalidOperationException(LocalizationText.Get("缩放比例须在 10% 到 200% 之间。"));
                    parameters["scalePercent"] = JsonSerializer.SerializeToElement(_scalePercent, PluginJsonContext.Default.Int32);
                }
                else if (_resizeMode == "max-edge")
                {
                    if (_maxEdge is < 64 or > 8192)
                        throw new InvalidOperationException(LocalizationText.Get("最长边须在 64 到 8192 像素之间。"));
                    parameters["maxEdge"] = JsonSerializer.SerializeToElement(_maxEdge, PluginJsonContext.Default.Int32);
                }
                else if (_resizeMode == "exact")
                {
                    var size = new ConversionImageSize(_width, _height);
                    size.Validate();
                    parameters["width"] = JsonSerializer.SerializeToElement(size.Width, PluginJsonContext.Default.Int32);
                    parameters["height"] = JsonSerializer.SerializeToElement(size.Height, PluginJsonContext.Default.Int32);
                }
                parameters["stripMetadata"] = JsonSerializer.SerializeToElement(_stripMetadata, PluginJsonContext.Default.Boolean);
            }

            if (format == FileConversionFormat.ImagesToPdf)
                parameters["pdfPageLayout"] = JsonSerializer.SerializeToElement(_pdfLayout, PluginJsonContext.Default.String);
            if (_payload.CanReorder && _orderedFiles.Count > 1 && format is FileConversionFormat.ImagesToPdf or FileConversionFormat.PdfMerge)
                parameters["orderedSourcePaths"] = JsonSerializer.SerializeToElement(
                    _orderedFiles.Select(item => item.Path).ToArray(), PluginJsonContext.Default.StringArray);
            if (format is FileConversionFormat.PdfToPng or FileConversionFormat.PdfToJpg)
            {
                var range = _pageRange.Trim();
                if (range.Length > 0 && !Regex.IsMatch(range, @"^\d+(\s*-\s*\d+)?(\s*[,，]\s*\d+(\s*-\s*\d+)?)*$"))
                    throw new InvalidOperationException(LocalizationText.Get("页码范围格式无效，请输入如 1-5, 8 的格式。"));
                parameters["pageRange"] = JsonSerializer.SerializeToElement(range, PluginJsonContext.Default.String);
                parameters["pdfDpi"] = JsonSerializer.SerializeToElement(_pdfDpi, PluginJsonContext.Default.Int32);
            }
            if (format == FileConversionFormat.PdfCompress)
                parameters["pdfCompressionLevel"] = JsonSerializer.SerializeToElement(_pdfCompressLevel, PluginJsonContext.Default.String);
            if (format is FileConversionFormat.PdfToTxt or FileConversionFormat.PdfToMarkdown)
                parameters["enableOcr"] = JsonSerializer.SerializeToElement(_enableOcr, PluginJsonContext.Default.Boolean);
            if (_payload.Category == "spreadsheet" && format is FileConversionFormat.Csv or FileConversionFormat.Tsv or FileConversionFormat.Json)
                parameters["exportAllSheets"] = JsonSerializer.SerializeToElement(_exportAllSheets, PluginJsonContext.Default.Boolean);
            if (format == FileConversionFormat.Utf8)
                parameters["normalizeLineEndings"] = JsonSerializer.SerializeToElement(_normalizeLineEndings, PluginJsonContext.Default.Boolean);
            if (format == FileConversionFormat.Mp4)
            {
                parameters["videoPreset"] = JsonSerializer.SerializeToElement(_videoPreset, PluginJsonContext.Default.String);
                parameters["videoCodec"] = JsonSerializer.SerializeToElement(_videoCodec, PluginJsonContext.Default.String);
            }
            if (format == FileConversionFormat.M4a)
                parameters["audioBitrateKbps"] = JsonSerializer.SerializeToElement(_audioBitrate, PluginJsonContext.Default.Int32);
            if (format == FileConversionFormat.Gif)
            {
                parameters["gifFps"] = JsonSerializer.SerializeToElement(_gifFps, PluginJsonContext.Default.Int32);
                parameters["gifMaxWidth"] = JsonSerializer.SerializeToElement(_gifMaxWidth, PluginJsonContext.Default.Int32);
                parameters["gifMaxSeconds"] = JsonSerializer.SerializeToElement(_gifMaxSeconds, PluginJsonContext.Default.Int32);
            }

            return parameters;
        }
    }

    internal static string FormatDisplayName(FileConversionFormat format) => format switch
    {
        FileConversionFormat.Png => "PNG",
        FileConversionFormat.Jpg => "JPG",
        FileConversionFormat.Webp => "WebP",
        FileConversionFormat.Heic => "HEIC",
        FileConversionFormat.Tiff => "TIFF",
        FileConversionFormat.Ico => LocalizationText.Get("Windows 图标 (.ico)"),
        FileConversionFormat.Icns => LocalizationText.Get("macOS 图标 (.icns)"),
        FileConversionFormat.ImagesToPdf => LocalizationText.Get("合并为 PDF (.pdf)"),
        FileConversionFormat.PdfMerge => LocalizationText.Get("合并为单个 PDF (.pdf)"),
        FileConversionFormat.PdfCompress => LocalizationText.Get("压缩瘦身 PDF (.pdf)"),
        FileConversionFormat.PdfToPng => LocalizationText.Get("逐页导出 PNG"),
        FileConversionFormat.PdfToJpg => LocalizationText.Get("逐页导出 JPG"),
        FileConversionFormat.PdfToTxt => LocalizationText.Get("提取纯文本 (.txt)"),
        FileConversionFormat.PdfToMarkdown => LocalizationText.Get("提取 Markdown (.md)"),
        FileConversionFormat.Pdf => "PDF (.pdf)",
        FileConversionFormat.Docx => "Word (.docx)",
        FileConversionFormat.Html => LocalizationText.Get("独立网页 (.html)"),
        FileConversionFormat.Markdown => "Markdown (.md)",
        FileConversionFormat.Txt => LocalizationText.Get("纯文本 (.txt)"),
        FileConversionFormat.Xlsx => "Excel (.xlsx)",
        FileConversionFormat.Csv => "CSV (.csv)",
        FileConversionFormat.Tsv => "TSV (.tsv)",
        FileConversionFormat.Json => "JSON (.json)",
        FileConversionFormat.Yaml => "YAML (.yaml)",
        FileConversionFormat.Xml => "XML (.xml)",
        FileConversionFormat.Utf8 => LocalizationText.Get("UTF-8 编码文本"),
        FileConversionFormat.Mp4 => "MP4 (.mp4)",
        FileConversionFormat.M4a => LocalizationText.Get("M4A 音频 (.m4a)"),
        FileConversionFormat.Wav => LocalizationText.Get("WAV 无损音频 (.wav)"),
        FileConversionFormat.Gif => LocalizationText.Get("GIF 动图 (.gif)"),
        FileConversionFormat.VideoFramePng => LocalizationText.Get("封面截图 (.png)"),
        _ => format.ToString()
    };
}

/// <summary>
/// Full 1:1 compact macOS modal porting Views/Dialogs/ImageConversionDialog.axaml(.cs).
/// </summary>
public static class AwImageConversionDialog
{
    public static Task<ConversionImageSize?> ShowAsync(
        ConversionImageSize size,
        FileConversionFormat format,
        Action<Action<ConversionImageSize?>>? onRegisterClose = null)
    {
        var title = LocalizationText.Get("ui.414");
        return AwModalHost.ShowAsync<ConversionImageSize?>(
            title,
            finish =>
            {
                onRegisterClose?.Invoke(finish);
                return new ImageConversionContent(size, format, finish);
            },
            width: 420);
    }

    private sealed class ImageConversionContent : global::AwAUI.UI.Component
    {
        private readonly FileConversionFormat _format;
        private readonly double _ratio;
        private readonly Action<ConversionImageSize?> _finish;
        private int _width;
        private int _height;
        private string? _error;

        public ImageConversionContent(
            ConversionImageSize size,
            FileConversionFormat format,
            Action<ConversionImageSize?> finish)
        {
            _format = format;
            _finish = finish;
            _ratio = size.Height > 0 ? (double)size.Width / size.Height : 1d;
            var scale = Math.Min(1d, Math.Min(8192d / Math.Max(1, Math.Max(size.Width, size.Height)),
                Math.Sqrt(32_000_000d / Math.Max(1d, (double)size.Width * size.Height))));
            _width = Math.Max(1, (int)Math.Floor(size.Width * scale));
            _height = Math.Max(1, (int)Math.Floor(size.Height * scale));
        }

        private void Confirm()
        {
            try
            {
                var next = new ConversionImageSize(_width, _height);
                next.Validate();
                var expected = next.Width / _ratio;
                if (Math.Abs(next.Height - expected) > 1)
                    throw new InvalidOperationException(LocalizationText.Get("此尺寸超出限制，请减小尺寸以保持原图比例。"));
                _finish(next);
            }
            catch (InvalidOperationException ex)
            {
                _error = ex.Message;
                if (IsMounted) Invalidate();
            }
        }

        protected override Node Build()
        {
            var heading = LocalizationService.Current?.Get("conversion.to_format", _format.ToString().ToUpperInvariant())
                ?? LocalizationText.Get("转为 ") + _format.ToString().ToUpperInvariant();
            var description = LocalizationText.Get(_format == FileConversionFormat.Jpg
                ? "透明区域使用白色背景，图片质量为 90%。"
                : "保留原图的透明背景。");

            var root = new Div
            {
                Style = "display:flex;flex-direction:column;padding:16px;gap:12px;",
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Enter" && ke.Modifiers == KeyModifiers.None)
                    {
                        ke.StopPropagation();
                        Confirm();
                    }
                }
            };
            root.Children.Add(new Span(heading) { Style = "font-size:15px;font-weight:600;color:var(--text-primary);" });
            root.Children.Add(new Span(description) { Style = "font-size:12.5px;color:var(--text-secondary);line-height:1.45;white-space:pre-wrap;" });

            var grid = new Div
            {
                Style = "display:grid;grid-template-columns:minmax(0,1fr) auto minmax(0,1fr);column-gap:10px;row-gap:6px;align-items:center;"
            };
            grid.Children.Add(new Span(LocalizationText.Get("ui.415")) { Style = "font-size:12px;color:var(--text-secondary);" });
            grid.Children.Add(new Div());
            grid.Children.Add(new Span(LocalizationText.Get("ui.416")) { Style = "font-size:12px;color:var(--text-secondary);" });

            grid.Children.Add(DimensionInput(_width, next =>
            {
                _width = next;
                _height = Math.Clamp((int)Math.Round(next / _ratio), 1, 8192);
                Invalidate();
            }));
            grid.Children.Add(new Span("×") { Style = "font-size:13px;color:var(--text-muted);" });
            grid.Children.Add(DimensionInput(_height, next =>
            {
                _height = next;
                _width = Math.Clamp((int)Math.Round(next * _ratio), 1, 8192);
                Invalidate();
            }));
            root.Children.Add(grid);

            root.Children.Add(new Span(LocalizationText.Get("ui.417"))
            {
                Style = "font-size:11.5px;color:var(--text-secondary);"
            });
            if (!string.IsNullOrWhiteSpace(_error))
            {
                root.Children.Add(new Span(_error)
                {
                    Style = "font-size:12px;color:var(--danger);line-height:1.4;white-space:pre-wrap;"
                });
            }

            var footer = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;" };
            footer.Children.Add(GlobalControls.Button(LocalizationText.Get("ui.094"), () => _finish(null), "secondary", compact: true));
            footer.Children.Add(GlobalControls.Button(LocalizationText.Get("ui.418"), Confirm, "primary", compact: true));
            root.Children.Add(footer);
            return root;
        }

        private static Div DimensionInput(int value, Action<int> onChanged)
        {
            var box = new Div
            {
                Class = "settings-group",
                Style = "display:flex;flex-direction:row;align-items:center;height:32px;padding:0 10px;"
            };
            box.Children.Add(new global::AwAUI.UI.Input
            {
                Value = value.ToString(CultureInfo.InvariantCulture),
                InputMode = "numeric",
                Style = "flex:1;height:26px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:13px;caret-color:var(--input-caret);",
                OnInput = e =>
                {
                    if (int.TryParse(e.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                        onChanged(Math.Clamp(parsed, 1, 8192));
                }
            });
            return box;
        }
    }
}
