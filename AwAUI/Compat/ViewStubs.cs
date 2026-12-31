using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Preview;

namespace MacExplorer.Views
{
    /// <summary>
    /// Live bridge connecting reused ViewModels/Services to the mounted AwAUI MainShellView.
    /// </summary>
    public sealed class MainWindow : Window
    {
        internal static Action<string?>? OnOpenNewTab;
        internal static Action<string, string, object?>? OnOpenPluginSurfaceTab;
        internal static Action<object>? OnSetPaneLayout;
        internal static Action<string?>? OnOpenSettings;
        internal static Action<string?, string?, string?>? OnOpenSettingsRequest;

        public Task OpenNewTabAsync(string? path = null)
        {
            OnOpenNewTab?.Invoke(path);
            return Task.CompletedTask;
        }

        public Task OpenPluginSurfaceTabAsync(string pluginId, string surfaceId, object? launch = null)
        {
            OnOpenPluginSurfaceTab?.Invoke(pluginId, surfaceId, launch);
            return Task.CompletedTask;
        }

        public Task SetPaneLayoutAsync(object layout)
        {
            OnSetPaneLayout?.Invoke(layout);
            return Task.CompletedTask;
        }

        public void OpenSettings(string? section = null) => OnOpenSettings?.Invoke(section);

        public Task OpenSettingsAsync(
            object? availableVersion = null,
            bool showAbout = false,
            string? targetPageKey = null,
            string? pluginSubTab = null,
            string? marketKeyword = null)
        {
            var page = showAbout ? "about" : targetPageKey;
            if (OnOpenSettingsRequest != null)
                OnOpenSettingsRequest(page, pluginSubTab, marketKeyword);
            else
                OnOpenSettings?.Invoke(page);
            return Task.CompletedTask;
        }
        public IDisposable BlockModalParentInteraction() => new NoopScope();
        private sealed class NoopScope : IDisposable { public void Dispose() { } }
    }

    public sealed class PluginSurfaceView : UserControl
    {
        public PluginSession? Session { get; }
        public PluginInvocation? Invocation { get; }
        public PluginSurfaceV2Schema? Schema { get; }
        public bool OwnsSession { get; }
        public bool ShowEmbeddedHeader { get; }

        public PluginSurfaceView(
            PluginSession session,
            PluginInvocation invocation,
            PluginSurfaceV2Schema? schema,
            bool ownsSession = false,
            bool showEmbeddedHeader = true,
            CancellationToken cancellationToken = default)
        {
            Session = session;
            Invocation = invocation;
            Schema = schema;
            OwnsSession = ownsSession;
            ShowEmbeddedHeader = showEmbeddedHeader;
        }
    }
}

namespace MacExplorer.Views.Dialogs
{
    internal sealed record SmbCredentialsInput(string Domain, string Username, string Password);

    public sealed class ConfirmDialog : Window
    {
        private readonly string _title;
        private readonly string _message;
        private readonly string _confirm;
        private readonly string? _cancel;
        private readonly bool _isDanger;

        public ConfirmDialog(string titleKey, string messageKey, string confirmKey, bool isDanger = false)
            : this(titleKey, messageKey, confirmKey, "取消", isDanger) { }

        public ConfirmDialog(string titleKey, string messageKey, string confirmKey, string? cancelKey, bool isDanger = false)
        {
            _title = titleKey;
            _message = messageKey;
            _confirm = confirmKey;
            _cancel = cancelKey;
            _isDanger = isDanger;
        }

        public Task<bool> ShowConfirmAsync() => AwCoreDialogs.ConfirmAsync(_title, _message, _confirm, _cancel, _isDanger);

        public override async Task<T> ShowDialog<T>(Window owner)
        {
            var confirmed = await ShowConfirmAsync().ConfigureAwait(false);
            if (typeof(T) == typeof(bool))
                return (T)(object)confirmed;
            return default!;
        }
    }

    public sealed class GitDiffDialog : Window
    {
        private readonly string? _diff;
        private readonly bool _staged;

        public GitDiffDialog(string? diff, bool staged)
        {
            _diff = diff;
            _staged = staged;
        }

        public void ShowModal() => AwCoreDialogs.ShowGitDiff(_diff, _staged);
    }

    public sealed class GitHistoryDialog : Window
    {
        public GitHistoryDialog(object? ctx = null, object? extra = null) { }

        public void ShowModal() => AwCoreDialogs.ShowGitHistory("提交历史", []);
    }

    public sealed class ContentMatchDialog : AwModalDialogWindow
    {
        private readonly FileSystemEntry? _entry;
        private readonly string? _path;
        private readonly string _keyword;
        private readonly DocumentMatch? _initialMatch;

        public ContentMatchDialog(FileSystemEntry entry, string? keyword, DocumentMatch? initialMatch = null)
        {
            _entry = entry ?? throw new ArgumentNullException(nameof(entry));
            _path = entry.FullPath;
            _keyword = keyword ?? string.Empty;
            _initialMatch = initialMatch;
        }

        public ContentMatchDialog(object? match = null, object? query = null)
        {
            if (match is FileSystemEntry entry)
            {
                _entry = entry;
                _path = entry.FullPath;
            }
            else
            {
                _path = match?.ToString();
            }
            _keyword = query?.ToString() ?? string.Empty;
        }

        public void ShowModal() => GC.KeepAlive(ShowDialog(null!));

        public override Task ShowDialog(Window owner)
        {
            if (_entry != null)
                return AwContentMatchView.ShowAsync(_entry, _keyword, _initialMatch, CreateCloserRegistrar<object?>());
            if (!string.IsNullOrEmpty(_path))
                AwCoreDialogs.ShowContentMatch(_path, _keyword);
            return Task.CompletedTask;
        }
    }

    public sealed class PasswordDialog : Window
    {
        private readonly string _title;
        private readonly string _prompt;

        public PasswordDialog(string title = "", string prompt = "")
        {
            _title = title;
            _prompt = prompt;
        }

        public Task<string?> ShowDialogAsync(Window? owner) => AwCoreDialogs.PromptPasswordAsync(_title, _prompt);

        public override async Task<T> ShowDialog<T>(Window owner)
        {
            var value = await ShowDialogAsync(owner).ConfigureAwait(false);
            if (typeof(T) == typeof(string))
                return (T)(object)value!;
            return default!;
        }
    }

    public sealed class LocalSendAddressDialog : Window
    {
        private readonly ILocalSendService? _svc;
        private readonly IReadOnlyList<string>? _files;

        public LocalSendAddressDialog(object? svc = null, object? files = null)
        {
            _svc = svc as ILocalSendService;
            _files = files as IReadOnlyList<string>;
        }

        public void ShowModal() => AwCoreDialogs.ShowLocalSendDialog(_svc, _files);

        public override async Task<T> ShowDialog<T>(Window owner)
        {
            if (_svc == null)
                return default!;
            var peer = await AwLocalSendAddressDialog.ShowDialogAsync(_svc).ConfigureAwait(false);
            if (typeof(T) == typeof(LocalSendDevice))
                return (T)(object)peer!;
            return default!;
        }
    }

    public abstract class AwModalDialogWindow : Window
    {
        private readonly object _gate = new();
        private Action<object?>? _closeModal;
        private bool _closedBeforeShow;
        private object? _earlyResult;

        protected Action<Action<T?>> CreateCloserRegistrar<T>() => close =>
        {
            bool shouldClose;
            object? early;
            lock (_gate)
            {
                _closeModal = r => close(r is T typed ? typed : default);
                shouldClose = _closedBeforeShow;
                early = _earlyResult;
            }
            if (shouldClose)
                close(early is T typedEarly ? typedEarly : default);
        };

        public override void Close() => Close(null);

        public override void Close(object? result)
        {
            Action<object?>? closer;
            lock (_gate)
            {
                closer = _closeModal;
                if (closer == null)
                {
                    _closedBeforeShow = true;
                    _earlyResult = result;
                }
            }
            closer?.Invoke(result);
        }
    }

    public sealed class ImageConversionDialog : AwModalDialogWindow
    {
        private readonly ConversionImageSize _size;
        private readonly FileConversionFormat _format;

        public ImageConversionDialog() : this(new ConversionImageSize(1920, 1080), FileConversionFormat.Png) { }

        public ImageConversionDialog(ConversionImageSize size, FileConversionFormat format = default)
        {
            _size = size;
            _format = format;
        }

        public void ShowModal() => GC.KeepAlive(ShowDialog(null!));

        public override Task ShowDialog(Window owner)
            => AwImageConversionDialog.ShowAsync(_size, _format, CreateCloserRegistrar<ConversionImageSize?>());

        public override async Task<T> ShowDialog<T>(Window owner)
        {
            var result = await AwImageConversionDialog.ShowAsync(_size, _format, CreateCloserRegistrar<ConversionImageSize?>()).ConfigureAwait(false);
            if (typeof(T) == typeof(ConversionImageSize))
                return (T)(object)result!;
            return default!;
        }
    }

    public sealed class ConversionOptionsDialog : AwModalDialogWindow
    {
        private readonly ConversionDialogPayload _payload;

        public ConversionOptionsDialog() : this(new ConversionDialogPayload()) { }

        public ConversionOptionsDialog(ConversionDialogPayload payload)
        {
            _payload = payload;
        }

        public ConversionOptionsDialog(object? files = null)
        {
            _payload = files as ConversionDialogPayload ?? new ConversionDialogPayload();
        }

        public void ShowModal() => GC.KeepAlive(ShowDialog(null!));

        public override Task ShowDialog(Window owner)
            => AwConversionOptionsDialog.ShowAsync(_payload, CreateCloserRegistrar<Dictionary<string, JsonElement>?>());

        public override async Task<T> ShowDialog<T>(Window owner)
        {
            var result = await AwConversionOptionsDialog.ShowAsync(_payload, CreateCloserRegistrar<Dictionary<string, JsonElement>?>()).ConfigureAwait(false);
            if (typeof(T) == typeof(Dictionary<string, JsonElement>))
                return (T)(object)result!;
            return default!;
        }
    }

    public sealed class PluginFormDialog : AwModalDialogWindow
    {
        private readonly PluginFormSchema? _schema;

        public PluginFormDialog(PluginFormSchema schema)
        {
            _schema = schema;
        }

        public PluginFormDialog(object? a = null, object? b = null, object? c = null)
        {
            _schema = a as PluginFormSchema;
        }

        public static Task<bool> ShowPluginSettingsAsync(
            Window owner,
            PluginStorageService storage,
            string pluginId,
            PluginFormSchema schema)
            => AwPluginSurfaceDialog.ShowPluginSettingsAsync(storage, pluginId, schema);

        public void ShowModal()
        {
            if (_schema != null)
                AwPluginSurfaceDialog.ShowFormModal(_schema, onRegisterClose: CreateCloserRegistrar<Dictionary<string, JsonElement>?>());
            else
                AwPluginSurfaceDialog.ShowMessageModal("插件表单", "插件表单已就绪。");
        }

        public override Task ShowDialog(Window owner)
        {
            if (_schema == null) return Task.CompletedTask;
            return AwPluginSurfaceDialog.ShowFormModalAsync(_schema, CreateCloserRegistrar<Dictionary<string, JsonElement>?>());
        }

        public override async Task<T> ShowDialog<T>(Window owner)
        {
            if (_schema == null) return default!;
            var result = await AwPluginSurfaceDialog.ShowFormModalAsync(_schema, CreateCloserRegistrar<Dictionary<string, JsonElement>?>()).ConfigureAwait(false);
            if (typeof(T) == typeof(Dictionary<string, JsonElement>))
                return (T)(object)result!;
            return default!;
        }
    }

    public sealed class PluginPanelDialog : AwModalDialogWindow
    {
        private readonly PluginSession? _session;
        private readonly PluginInvocation? _invocation;
        private readonly PluginPanelSchema? _schema;
        private readonly CancellationToken _ct;

        public PluginPanelDialog(
            PluginSession session,
            PluginInvocation invocation,
            PluginPanelSchema initial,
            CancellationToken token = default)
        {
            _session = session;
            _invocation = invocation;
            _schema = initial;
            _ct = token;
        }

        public PluginPanelDialog(object? a = null, object? b = null, object? c = null, CancellationToken ct = default)
        {
            _session = a as PluginSession;
            _invocation = b as PluginInvocation;
            _schema = c as PluginPanelSchema;
            _ct = ct;
        }

        public void ShowModal()
        {
            if (_session != null && _invocation != null && _schema != null)
                AwPluginPanelDialog.ShowPanelModal(_session, _invocation, _schema, _ct);
            else
                AwPluginSurfaceDialog.ShowMessageModal("插件面板", "插件面板已就绪。");
        }

        public override Task ShowDialog(Window owner)
        {
            if (_session == null || _invocation == null || _schema == null)
                return Task.CompletedTask;
            return AwPluginPanelDialog.ShowPanelModalAsync(_session, _invocation, _schema, _ct, CreateCloserRegistrar<PluginResult?>());
        }

        public override async Task<T> ShowDialog<T>(Window owner)
        {
            if (_session == null || _invocation == null || _schema == null)
                return default!;
            var result = await AwPluginPanelDialog.ShowPanelModalAsync(_session, _invocation, _schema, _ct, CreateCloserRegistrar<PluginResult?>()).ConfigureAwait(false);
            if (typeof(T) == typeof(PluginResult))
                return (T)(object)result!;
            return default!;
        }
    }

    public sealed class PluginResultDialog : AwModalDialogWindow
    {
        private readonly PluginResultViewSchema? _schema;
        private readonly string _title;
        private readonly string _msg;

        public PluginResultDialog(PluginResultViewSchema schema)
        {
            _schema = schema;
            _title = schema.Title;
            _msg = schema.Summary ?? "";
        }

        public PluginResultDialog(object? a = null, object? b = null)
        {
            _schema = a as PluginResultViewSchema;
            _title = a?.ToString() ?? "插件结果";
            _msg = b?.ToString() ?? "";
        }

        public void ShowModal()
        {
            if (_schema != null)
                AwPluginSurfaceDialog.ShowResultModal(_schema);
            else
                AwPluginSurfaceDialog.ShowMessageModal(_title, _msg);
        }

        public override Task ShowDialog(Window owner)
        {
            if (_schema != null)
                return AwPluginSurfaceDialog.ShowResultModalAsync(_schema, CreateCloserRegistrar<object?>());
            return AwPluginSurfaceDialog.ShowMessageModalAsync(_title, _msg, onRegisterClose: CreateCloserRegistrar<object?>());
        }

        public override async Task<T> ShowDialog<T>(Window owner)
        {
            await ShowDialog(owner).ConfigureAwait(false);
            return default!;
        }
    }

    public sealed class PluginSurfaceDialog : AwModalDialogWindow
    {
        private readonly PluginSession? _session;
        private readonly PluginInvocation? _invocation;
        private readonly PluginSurfaceV2Schema? _schema;
        private readonly bool _ownsSession;
        private readonly CancellationToken _ct;
        private readonly string[]? _transientAuthorizedRoots;

        public PluginSurfaceDialog(
            PluginSession session,
            PluginInvocation invocation,
            PluginSurfaceSchema initial,
            bool ownsSession = false,
            CancellationToken token = default,
            string[]? transientAuthorizedRoots = null)
            : this(session, invocation, SurfaceV1ToV2Adapter.ConvertSchema(initial), ownsSession, token, transientAuthorizedRoots)
        {
        }

        public PluginSurfaceDialog(
            PluginSession session,
            PluginInvocation invocation,
            PluginSurfaceV2Schema initial,
            bool ownsSession = false,
            CancellationToken token = default,
            string[]? transientAuthorizedRoots = null)
        {
            _session = session;
            _invocation = invocation;
            _schema = initial;
            _ownsSession = ownsSession;
            _ct = token;
            _transientAuthorizedRoots = transientAuthorizedRoots;
        }

        public void ShowModal()
        {
            if (_session != null && _invocation != null && _schema != null)
                AwPluginSurfaceDialog.ShowSurfaceModal(_session, _invocation, _schema, _ownsSession, _ct, _transientAuthorizedRoots);
        }

        public override Task ShowDialog(Window owner)
        {
            if (_session == null || _invocation == null || _schema == null)
                return Task.CompletedTask;
            return AwPluginSurfaceDialog.ShowSurfaceModalAsync(
                _session, _invocation, _schema, _ownsSession, _ct, _transientAuthorizedRoots, CreateCloserRegistrar<PluginResult?>());
        }

        public override async Task<T> ShowDialog<T>(Window owner)
        {
            if (_session == null || _invocation == null || _schema == null)
                return default!;
            var result = await AwPluginSurfaceDialog.ShowSurfaceModalAsync(
                _session, _invocation, _schema, _ownsSession, _ct, _transientAuthorizedRoots, CreateCloserRegistrar<PluginResult?>()).ConfigureAwait(false);
            if (typeof(T) == typeof(PluginResult))
                return (T)(object)result!;
            return default!;
        }
    }

    internal sealed class SmbCredentialDialog : Window
    {
        public static async Task<SmbCredentialsInput?> PromptAsync(Window? owner, string targetPath, SmbShareErrorKind errorKind = default)
        {
            var messageKey = errorKind == SmbShareErrorKind.CredentialConflict
                ? "network.windows-credential-conflict"
                : "network.smb_cred.message";
            var hint = Services.Impl.LocalizationText.Get(messageKey, targetPath);
            var res = await AwCoreDialogs.PromptSmbCredentialsAsync(targetPath, hint).ConfigureAwait(false);
            return res is { } r ? new SmbCredentialsInput(r.Domain, r.Username, r.Password) : null;
        }
    }

    public static class SftpHostKeyConsent
    {
        public static Task<bool> ConfirmAsync(Services.Impl.SftpHostKey key, CancellationToken ct)
            => AwCoreDialogs.ConfirmSftpHostKeyAsync(key, ct);

        public static Task<bool> ConfirmAsync(string host, string keyType, string fingerprint, CancellationToken ct)
            => AwCoreDialogs.ConfirmSftpHostKeyAsync(host, keyType, fingerprint, ct);
    }

    public static class SftpPrivateKeyConsent
    {
        public static Task<(string Passphrase, bool Remember)?> RequestAsync(RemoteServerInfo server, CancellationToken ct)
            => AwCoreDialogs.PromptSftpPrivateKeyPassphraseAsync(server, ct);

        public static Task<string?> RequestAsync(string path, CancellationToken ct)
            => AwCoreDialogs.PromptPasswordAsync("私钥密码", $"请输入私钥文件密码：\n{path}");
    }
}

namespace MacExplorer.Controls
{
    public class AppWindow : Window
    {
        internal Services.WindowRenderDiagnostics? RenderDiagnostics => null;
    }

    public sealed class FrostedFolderControl
    {
        public static byte[] RenderIconPng(
            int pixels,
            IReadOnlyList<FrostedFolderCard>? cards = null,
            CancellationToken token = default,
            FrostedFolderPose pose = default,
            FrostedFolderTheme theme = FrostedFolderTheme.Warm)
            => FrostedFolderRenderer.RenderIconPng(pixels, cards, token, pose, theme);

        public static SkiaSharp.SKImage RenderIconImage(
            int pixels,
            IReadOnlyList<FrostedFolderCard>? cards = null,
            CancellationToken token = default,
            FrostedFolderPose pose = default,
            FrostedFolderTheme theme = FrostedFolderTheme.Warm)
            => FrostedFolderRenderer.RenderIconImage(pixels, cards, token, pose, theme);

        public static SkiaSharp.SKImage? ResolveCardImage(FrostedFolderCard? card)
            => FrostedFolderRenderer.ResolveCardImage(card);

        public static void DrawImageCover(SkiaSharp.SKCanvas canvas, SkiaSharp.SKImage image, SkiaSharp.SKRect dest)
            => FrostedFolderRenderer.DrawImageCover(canvas, image, dest);

        public sealed class HoverMotion : FrostedFolderRenderer.HoverMotion { }
    }

    public sealed class WindowBackgroundTheme
    {
        public bool IsRendering { get; set; }
        public object? Frame { get; set; }
    }

    public sealed class BackgroundThemeSettingsView { }

    public static class AppToast
    {
        public static void Show(Window? owner, string message, string kind = "info") => ToastManager.Show(message, kind);
        public static void ShowInfo(string message) => ToastManager.Show(message, "info");
        public static void ShowSuccess(string message) => ToastManager.Show(message, "success");
        public static void ShowSuccess(Window? owner, string message) => ToastManager.Show(message, "success");
        public static void ShowError(string message) => ToastManager.Show(message, "error");
        public static void ShowError(Window? owner, string message) => ToastManager.Show(message, "error");
        public static void ShowWarning(string message) => ToastManager.Show(message, "warning");
        public static void ShowWarning(Window? owner, string message) => ToastManager.Show(message, "warning");
    }
}

namespace MacExplorer.Controls.PluginUi
{
    public sealed class PluginSurfaceHost { }
}
