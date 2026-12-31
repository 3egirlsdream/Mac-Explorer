using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views.Dialogs;

/// <summary>
/// 1:1 AwAUI port of <c>Views/Dialogs/LocalSendAddressDialog.axaml(.cs)</c> and
/// <c>ViewModels/FileListViewModel.cs:3104</c>:
/// independent IP address and port (default 53317) inputs, client-side validation,
/// real <see cref="ILocalSendService.ConnectByAddressAsync"/> handshake,
/// real <see cref="ILocalSendService.SendAsync"/> transfer, duplicate-connect lock while connecting,
/// retry after failure/timeout, and cancellation/close guards against late sends.
/// </summary>
public static class AwLocalSendAddressDialog
{
    public const int DefaultPort = 53317;

    /// <summary>
    /// Opens the compact IP/port dialog and, upon a verified peer handshake,
    /// invokes <see cref="ILocalSendService.SendAsync"/> with <paramref name="files"/>.
    /// </summary>
    public static long ShowSend(ILocalSendService? service, IReadOnlyList<string>? files)
    {
        var resolvedService = service ?? App.Services?.GetService<ILocalSendService>();
        var paths = NormalizePaths(files);
        return ShowCore(
            resolvedService,
            onPeerConnected: peer =>
            {
                if (resolvedService != null && paths.Length > 0)
                    _ = ObserveSendAsync(resolvedService.SendAsync(peer, paths));
            },
            onDismissed: null);
    }

    /// <summary>
    /// Async 1:1 equivalent of <c>new LocalSendAddressDialog(localSend).ShowDialog&lt;LocalSendDevice?&gt;(owner)</c>.
    /// Resolves to the connected <see cref="LocalSendDevice"/> or <see langword="null"/> if cancelled/closed.
    /// </summary>
    public static Task<LocalSendDevice?> ShowDialogAsync(
        ILocalSendService service,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult<LocalSendDevice?>(null);

        var tcs = new TaskCompletionSource<LocalSendDevice?>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = ShowCore(
            service,
            onPeerConnected: peer => tcs.TrySetResult(peer),
            onDismissed: () => tcs.TrySetResult(null),
            out var content);

        if (cancellationToken.CanBeCanceled)
        {
            var reg = cancellationToken.Register(() =>
            {
                content.CancelAndClose();
                tcs.TrySetResult(null);
            });
            _ = tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);
        }

        return tcs.Task;
    }

    internal static (long ModalId, LocalSendAddressContent Content) ShowSendForTest(
        ILocalSendService? service,
        IReadOnlyList<string>? files,
        Action<Action>? postToUi = null)
    {
        var paths = NormalizePaths(files);
        var id = ShowCore(
            service,
            onPeerConnected: peer =>
            {
                if (service != null && paths.Length > 0)
                    _ = ObserveSendAsync(service.SendAsync(peer, paths));
            },
            onDismissed: null,
            out var content,
            postToUi: postToUi);
        return (id, content);
    }

    private static long ShowCore(
        ILocalSendService? service,
        Action<LocalSendDevice> onPeerConnected,
        Action? onDismissed)
        => ShowCore(service, onPeerConnected, onDismissed, out _);

    private static long ShowCore(
        ILocalSendService? service,
        Action<LocalSendDevice> onPeerConnected,
        Action? onDismissed,
        out LocalSendAddressContent content,
        Action<Action>? postToUi = null)
    {
        long id = 0;
        LocalSendAddressContent? created = null;
        created = new LocalSendAddressContent(
            service,
            onPeerConnected: peer =>
            {
                var closeId = Volatile.Read(ref id);
                if (closeId != 0)
                    AwModalHost.Close(closeId);
                onPeerConnected(peer);
            },
            onRequestClose: () =>
            {
                var closeId = Volatile.Read(ref id);
                if (closeId != 0)
                    AwModalHost.Close(closeId);
                onDismissed?.Invoke();
            },
            onDismissed: () => onDismissed?.Invoke(),
            postToUi: postToUi);

        var shownId = AwModalHost.Show(
            LocalizationText.Get("ui.494"),
            _ => created,
            width: 380,
            maxHeight: 300,
            onDismiss: created.HandleDismissed,
            onEnterConfirm: created.TryConnectFromKeyboard);

        Volatile.Write(ref id, shownId);
        created.BindModal(shownId, AwModalHost.GetScope(shownId));
        content = created;
        return shownId;
    }

    private static string[] NormalizePaths(IReadOnlyList<string>? files)
    {
        if (files == null || files.Count == 0)
            return [];
        return files.Where(static p => !string.IsNullOrWhiteSpace(p)).ToArray();
    }

    private static async Task ObserveSendAsync(Task? sendTask)
    {
        if (sendTask == null) return;
        try
        {
            await sendTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ToastManager.Show(LocalizationText.Get("连接失败：") + ex.Message, "error");
        }
    }

    internal sealed class LocalSendAddressContent : global::AwAUI.UI.Component
    {
        private readonly ILocalSendService? _service;
        private readonly Action<LocalSendDevice> _onPeerConnected;
        private readonly Action _onRequestClose;
        private readonly Action _onDismissed;
        private readonly Action<Action>? _postToUi;
        private readonly object _sync = new();
        private readonly CancellationTokenSource _closedCts = new();
        private readonly Ref<Element> _addressInputRef = new();
        private long _modalId;
        private ModalKeyboardScope? _keyboardScope;

        private string _address = string.Empty;
        private string _port = DefaultPort.ToString(CultureInfo.InvariantCulture);
        private string _status = string.Empty;
        private bool _isError;
        private bool _connecting;
        private bool _closed;
        private bool _completed;
        private bool _ctsDisposed;
        private Task? _inFlightConnectTask;

        public LocalSendAddressContent(
            ILocalSendService? service,
            Action<LocalSendDevice> onPeerConnected,
            Action onRequestClose,
            Action onDismissed,
            Action<Action>? postToUi = null)
        {
            _service = service;
            _onPeerConnected = onPeerConnected;
            _onRequestClose = onRequestClose;
            _onDismissed = onDismissed;
            _postToUi = postToUi;
        }

        internal string Address { get { lock (_sync) return _address; } }
        internal string PortText { get { lock (_sync) return _port; } }
        internal string StatusText { get { lock (_sync) return _status; } }
        internal bool IsConnecting { get { lock (_sync) return _connecting; } }
        internal bool IsClosed { get { lock (_sync) return _closed; } }
        internal Task? InFlightConnectTask { get { lock (_sync) return _inFlightConnectTask; } }

        internal void BindModal(long modalId, ModalKeyboardScope? scope)
        {
            Volatile.Write(ref _modalId, modalId);
            _keyboardScope = scope;
        }

        private bool IsModalStillActive()
        {
            var modalId = Volatile.Read(ref _modalId);
            if (modalId == 0)
                return true;
            var liveScope = AwModalHost.GetScope(modalId);
            if (liveScope == null)
                return false;
            return _keyboardScope == null || ReferenceEquals(liveScope, _keyboardScope);
        }

        internal Node BuildForTest() => Build();

        internal void TryConnectFromKeyboard() => _ = TryConnectAsync();

        internal void CancelAndClose()
        {
            var shouldClose = false;
            lock (_sync)
            {
                if (_completed) return;
                if (!_closed)
                {
                    _closed = true;
                    shouldClose = true;
                    CancelCtsSafeLocked();
                    TryDisposeCtsLocked();
                }
            }

            if (shouldClose)
                _onRequestClose();
        }

        internal void HandleDismissed()
        {
            var notifyDismiss = false;
            lock (_sync)
            {
                if (_completed || _closed) return;
                _closed = true;
                notifyDismiss = true;
                CancelCtsSafeLocked();
                TryDisposeCtsLocked();
            }

            if (notifyDismiss)
                _onDismissed();
        }

        protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
            => ReferenceEquals(this, other);

        protected override bool PropsEqual(global::AwAUI.UI.Component other)
            => ReferenceEquals(this, other);

        protected override void OnUnmount()
        {
            HandleDismissed();
            base.OnUnmount();
        }

        internal Task TryConnectAsync()
        {
            var trimmedAddress = string.Empty;
            var port = 0;
            CancellationToken token = default;
            var modalActive = IsModalStillActive();
            var notifyDismissed = false;
            var shouldRefresh = false;
            var startConnect = false;

            lock (_sync)
            {
                if (_connecting || _closed || _completed)
                    return Task.CompletedTask;

                if (!modalActive)
                {
                    _closed = true;
                    notifyDismissed = true;
                    CancelCtsSafeLocked();
                    TryDisposeCtsLocked();
                }
                else
                {
                    trimmedAddress = (_address ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(trimmedAddress))
                    {
                        _status = LocalizationText.Get("localsend.invalid_ip");
                        _isError = true;
                        shouldRefresh = true;
                    }
                    else if (!int.TryParse((_port ?? string.Empty).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port)
                        || port is < 1 or > 65535)
                    {
                        _status = LocalizationText.Get("端口须为 1–65535。");
                        _isError = true;
                        shouldRefresh = true;
                    }
                    else if (_service == null)
                    {
                        _status = LocalizationText.Get("LocalSend 已关闭。");
                        _isError = true;
                        shouldRefresh = true;
                    }
                    else
                    {
                        _connecting = true;
                        _isError = false;
                        _status = LocalizationText.Get("正在连接…");
                        token = _closedCts.Token;
                        shouldRefresh = true;
                        startConnect = true;
                    }
                }
            }

            if (notifyDismissed)
            {
                _onDismissed();
                return Task.CompletedTask;
            }

            if (shouldRefresh)
                RequestRefresh();

            if (!startConnect)
                return Task.CompletedTask;

            var task = ConnectCoreAsync(trimmedAddress, port, token);
            lock (_sync)
                _inFlightConnectTask = task;
            return task;
        }

        private async Task ConnectCoreAsync(string address, int port, CancellationToken token)
        {
            LocalSendDevice? peer = null;
            Exception? error = null;
            var canceled = false;
            try
            {
                peer = await _service!.ConnectByAddressAsync(address, port, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            catch (Exception ex)
            {
                error = ex;
            }

            // Defer ALL terminal state transitions (_connecting/_completed/_closed), modal close,
            // and SendAsync into a single UI-thread callback so user Cancel/Escape/AwModalHost.Close
            // arriving before the UI queue drains still cancels cleanly and prevents sending.
            RunOnUi(() => FinishConnectOnUi(peer, canceled, error, token));
        }

        private void FinishConnectOnUi(
            LocalSendDevice? peer,
            bool canceled,
            Exception? error,
            CancellationToken token)
        {
            var modalActive = IsModalStillActive();
            LocalSendDevice? commitPeer = null;
            var shouldRefresh = false;
            var notifyDismissed = false;

            lock (_sync)
            {
                _connecting = false;

                if (_closed || _completed || token.IsCancellationRequested || !modalActive)
                {
                    if (!modalActive && !_closed && !_completed)
                    {
                        _closed = true;
                        notifyDismissed = true;
                        CancelCtsSafeLocked();
                    }
                    TryDisposeCtsLocked();
                }
                else if (canceled)
                {
                    _status = _service!.Enabled
                        ? LocalizationText.Get("连接超时。")
                        : LocalizationText.Get("LocalSend 已关闭。");
                    _isError = true;
                    shouldRefresh = true;
                }
                else if (error != null)
                {
                    _status = LocalizationText.Get("连接失败：") + error.Message;
                    _isError = true;
                    shouldRefresh = true;
                }
                else if (peer == null)
                {
                    _status = LocalizationText.Get("连接失败：") + LocalizationText.Get("localsend.invalid_peer");
                    _isError = true;
                    shouldRefresh = true;
                }
                else
                {
                    _completed = true;
                    _closed = true;
                    commitPeer = peer;
                    TryDisposeCtsLocked();
                }
            }

            if (commitPeer != null)
            {
                _onPeerConnected(commitPeer);
            }
            else if (notifyDismissed)
            {
                _onDismissed();
            }
            else if (shouldRefresh && IsMounted)
            {
                Invalidate();
            }
        }

        private void CancelCtsSafeLocked()
        {
            if (_ctsDisposed) return;
            try { _closedCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void TryDisposeCtsLocked()
        {
            if (_ctsDisposed || !_closed || _connecting)
                return;
            _ctsDisposed = true;
            _closedCts.Dispose();
        }

        private void RequestRefresh()
        {
            if (!IsMounted) return;
            RunOnUi(() =>
            {
                if (IsMounted) Invalidate();
            });
        }

        private void RunOnUi(Action action)
        {
            if (_postToUi != null)
            {
                _postToUi(action);
                return;
            }
            if (Dispatcher.UIThread.CheckAccess())
                action();
            else
                Dispatcher.UIThread.Post(action);
        }

        protected override Node Build()
        {
            bool connecting;
            string address;
            string port;
            string status;
            bool isError;
            lock (_sync)
            {
                connecting = _connecting;
                address = _address;
                port = _port;
                status = _status;
                isError = _isError;
            }

            var root = new Div
            {
                Style = "display:flex;flex-direction:column;padding:12px 16px 16px 16px;gap:10px;"
            };
            root.Attributes["data-role"] = "localsend-address-dialog";

            var inputDisabledCss = connecting ? "pointer-events:none;opacity:0.6;" : "";
            var inputBaseStyle =
                $"flex:1;height:28px;padding:0 4px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12.5px;text-align:right;caret-color:var(--input-caret);{inputDisabledCss}";

            var group = new Div { Class = "settings-group" };

            // Row 1: IP Address
            var addressRow = new Div
            {
                Class = "settings-row",
                Style = "min-height:38px;padding:5px 14px;gap:12px;border-bottom:1px solid var(--dialog-divider);"
            };
            addressRow.Children.Add(new Span(LocalizationText.Get("ui.495"))
            {
                Style = "width:64px;flex-shrink:0;font-size:12.5px;color:var(--text-primary);"
            });
            var addressInput = new global::AwAUI.UI.Input
            {
                Ref = _addressInputRef,
                InputType = "text",
                Value = address,
                Placeholder = "192.168.1.10",
                Style = inputBaseStyle,
                OnInput = e =>
                {
                    lock (_sync)
                    {
                        if (_connecting) return;
                        _address = e.Value ?? string.Empty;
                    }
                },
                OnSubmit = e =>
                {
                    lock (_sync)
                    {
                        if (_connecting) return;
                        if (e.Value != null) _address = e.Value;
                    }
                    _ = TryConnectAsync();
                }
            };
            addressInput.Attributes["aria-label"] = LocalizationText.Get("ui.496");
            addressInput.Attributes["data-role"] = "localsend-address-input";
            if (connecting)
            {
                addressInput.Attributes["disabled"] = "true";
                addressInput.Attributes["aria-disabled"] = "true";
            }
            addressRow.Children.Add(addressInput);
            group.Children.Add(addressRow);

            // Row 2: Port (default 53317)
            var portRow = new Div
            {
                Class = "settings-row",
                Style = "min-height:38px;padding:5px 14px;gap:12px;"
            };
            portRow.Children.Add(new Span(LocalizationText.Get("ui.497"))
            {
                Style = "width:64px;flex-shrink:0;font-size:12.5px;color:var(--text-primary);"
            });
            var portInput = new global::AwAUI.UI.Input
            {
                InputType = "text",
                Value = port,
                Placeholder = DefaultPort.ToString(CultureInfo.InvariantCulture),
                Style = inputBaseStyle,
                OnInput = e =>
                {
                    lock (_sync)
                    {
                        if (_connecting) return;
                        _port = e.Value ?? string.Empty;
                    }
                },
                OnSubmit = e =>
                {
                    lock (_sync)
                    {
                        if (_connecting) return;
                        if (e.Value != null) _port = e.Value;
                    }
                    _ = TryConnectAsync();
                }
            };
            portInput.Attributes["aria-label"] = LocalizationText.Get("ui.498");
            portInput.Attributes["data-role"] = "localsend-port-input";
            if (connecting)
            {
                portInput.Attributes["disabled"] = "true";
                portInput.Attributes["aria-disabled"] = "true";
            }
            portRow.Children.Add(portInput);
            group.Children.Add(portRow);

            root.Children.Add(group);

            if (!string.IsNullOrEmpty(status))
            {
                var statusScroller = new Div
                {
                    Style = "max-height:90px;overflow-y:auto;padding:0 2px;"
                };
                var statusSpan = new Span(status)
                {
                    Style = $"font-size:12px;color:{(isError ? "var(--danger)" : "var(--text-secondary)")};line-height:1.4;white-space:pre-wrap;word-break:break-word;"
                };
                statusSpan.Attributes["data-role"] = "localsend-status";
                statusScroller.Children.Add(statusSpan);
                root.Children.Add(statusScroller);
            }

            var footer = new Div
            {
                Style = "display:flex;flex-direction:row;justify-content:flex-end;align-items:center;gap:8px;padding-top:4px;"
            };
            var cancelBtn = GlobalControls.Button(
                LocalizationText.Get("ui.094"),
                CancelAndClose,
                "secondary",
                compact: true);
            cancelBtn.Attributes["data-action"] = "cancel";
            footer.Children.Add(cancelBtn);

            var connectBtn = GlobalControls.Button(
                LocalizationText.Get("localsend.connect_and_send"),
                () => _ = TryConnectAsync(),
                "primary",
                compact: true,
                enabled: !connecting);
            connectBtn.Attributes["data-action"] = "connect";
            if (connecting)
                connectBtn.Attributes["aria-disabled"] = "true";
            footer.Children.Add(connectBtn);

            root.Children.Add(footer);
            AwModalHost.RegisterComponentContent(this, root, _keyboardScope, _addressInputRef);
            return root;
        }
    }
}
