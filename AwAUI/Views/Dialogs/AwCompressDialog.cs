using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views.Dialogs;

/// <summary>
/// 1:1 AwAUI port of <c>Views/Dialogs/CompressDialog.axaml(.cs)</c> and
/// <c>ViewModels/ArchiveViewModel.cs:173-249</c>:
/// 420px compact macOS settings modal with archive name, 3-segment format switcher
/// (ZIP / tar.gz / tar.bz2), 3-segment compression level switcher (Fast / Standard / Maximum),
/// ZIP-only password input with visibility toggle (always <c>IsSensitive = true</c>),
/// legacy name/output-inside-source validation, selected full-extension stripping,
/// metadata preservation (<c>OutputDirectory</c> / <c>SourcePaths</c> / <c>Tag</c>),
/// and strictly single-fire, non-reentrant confirm/cancel callbacks.
/// </summary>
public static class AwCompressDialog
{
    public const int DialogWidth = 420;

    /// <summary>
    /// Prepares default <see cref="CompressOptions"/> matching <see cref="ViewModels.ArchiveViewModel.ShowCompressDialog"/>
    /// naming rules (single file without extension, single directory full name, multi-select parent directory name)
    /// and default format from <see cref="ArchivePreferences.ReadFormat"/>.
    /// </summary>
    public static CompressOptions? PrepareOptions(
        IReadOnlyList<string>? paths,
        ISettingsService? settings = null,
        FileTag? currentTag = null)
    {
        if (paths == null || paths.Count == 0)
            return null;

        var sources = new List<string>(paths.Count);
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                return null;
            sources.Add(path);
        }

        if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(sources[0])) is not { } outputDir)
            return null;

        var defaultName = sources.Count == 1
            ? GetDefaultArchiveName(sources[0])
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(outputDir)) is { Length: > 0 } dirName
                ? dirName
                : "archive";

        return new CompressOptions
        {
            Format = ArchivePreferences.ReadFormat(settings),
            Level = CompressionLevel.Standard,
            ArchiveName = defaultName,
            OutputDirectory = outputDir,
            SourcePaths = sources,
            Tag = currentTag
        };
    }

    internal static string GetDefaultArchiveName(string sourcePath, bool? isDirectory = null)
    {
        var path = Path.TrimEndingDirectorySeparator(sourcePath);
        var fullName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fullName))
            return "archive";

        if (isDirectory == true || Directory.Exists(path))
            return fullName;

        var withoutExtension = Path.GetFileNameWithoutExtension(fullName);
        return string.IsNullOrEmpty(withoutExtension) ? fullName : withoutExtension;
    }

    /// <summary>
    /// Opens the reusable compress modal for a prepared <see cref="CompressOptions"/> instance.
    /// Guarantees that at most one terminal callback executes: either <paramref name="onConfirm"/> once
    /// or <paramref name="onCancel"/> once (never both, never re-entrant).
    /// </summary>
    public static long Show(
        CompressOptions options,
        Action<CompressOptions> onConfirm,
        Action? onCancel = null,
        string? confirmLabel = null,
        string? subtitle = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(onConfirm);

        return ShowCore(
            options,
            onConfirm,
            onCancel,
            confirmLabel: string.IsNullOrWhiteSpace(confirmLabel) ? LocalizationText.Get("ui.354") : confirmLabel,
            subtitle: subtitle,
            postToUi: null,
            out _);
    }

    /// <summary>
    /// Async 1:1 equivalent of <c>CompressDialog.ShowDialogAsync</c>.
    /// Resolves to the validated <see cref="CompressOptions"/> or <see langword="null"/> on cancel/dismiss.
    /// </summary>
    public static Task<CompressOptions?> ShowDialogAsync(
        CompressOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult<CompressOptions?>(null);

        var tcs = new TaskCompletionSource<CompressOptions?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = ShowCore(
            options,
            onConfirm: result => tcs.TrySetResult(result),
            onCancel: () => tcs.TrySetResult(null),
            confirmLabel: LocalizationText.Get("ui.354"),
            subtitle: null,
            postToUi: null,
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

    /// <summary>
    /// Legacy compatibility entry backing <see cref="AwCoreDialogs.ShowCompressDialog"/>.
    /// Uses <see cref="ArchivePreferences.ReadFormat"/> for the default format, legacy naming rules,
    /// full modal options, and reports the actual output path returned by <see cref="IArchiveService.CompressAsync"/>.
    /// </summary>
    public static long ShowLegacy(
        IArchiveService? archiveService,
        IReadOnlyList<string> paths,
        Action? onCompleted = null,
        ISettingsService? settings = null)
        => ShowLegacyCore(
            archiveService,
            paths,
            onCompleted,
            settings ?? App.Services?.GetService<ISettingsService>(),
            showToast: null,
            onTaskStarted: null,
            postToUi: null,
            out _);

    internal static (long ModalId, CompressModalContent Content) ShowForTest(
        CompressOptions options,
        Action<CompressOptions> onConfirm,
        Action? onCancel = null,
        string? confirmLabel = null,
        Action<Action>? postToUi = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(onConfirm);

        var id = ShowCore(
            options,
            onConfirm,
            onCancel,
            confirmLabel: string.IsNullOrWhiteSpace(confirmLabel) ? LocalizationText.Get("ui.354") : confirmLabel,
            subtitle: null,
            postToUi: postToUi,
            out var content);
        return (id, content);
    }

    internal static (long ModalId, CompressModalContent? Content) ShowLegacyForTest(
        IArchiveService? archiveService,
        IReadOnlyList<string> paths,
        ISettingsService? settings = null,
        Action? onCompleted = null,
        Action<string, string>? showToast = null,
        Action<Task>? onTaskStarted = null,
        Action<Action>? postToUi = null)
    {
        var id = ShowLegacyCore(
            archiveService,
            paths,
            onCompleted,
            settings,
            showToast,
            onTaskStarted,
            postToUi,
            out var content);
        return (id, content);
    }

    private static long ShowLegacyCore(
        IArchiveService? archiveService,
        IReadOnlyList<string>? paths,
        Action? onCompleted,
        ISettingsService? settings,
        Action<string, string>? showToast,
        Action<Task>? onTaskStarted,
        Action<Action>? postToUi,
        out CompressModalContent? content)
    {
        content = null;
        var prepared = PrepareOptions(paths, settings);
        if (prepared == null)
            return 0;

        var notify = showToast ?? ((message, kind) => ToastManager.Show(message, kind));
        return ShowCore(
            prepared,
            onConfirm: confirmed =>
            {
                if (archiveService == null)
                {
                    notify("压缩服务不可用", "error");
                    return;
                }

                notify("正在后台压缩…", "info");
                var task = RunLegacyCompressAsync(archiveService, confirmed, notify, onCompleted);
                onTaskStarted?.Invoke(task);
            },
            onCancel: null,
            confirmLabel: "开始压缩",
            subtitle: $"{prepared.SourcePaths.Count} 个项目",
            postToUi: postToUi,
            out content);
    }

    private static Task RunLegacyCompressAsync(
        IArchiveService archiveService,
        CompressOptions confirmed,
        Action<string, string> notify,
        Action? onCompleted)
        => Task.Run(async () =>
        {
            try
            {
                var actualOutputPath = await archiveService.CompressAsync(confirmed).ConfigureAwait(false);
                var resolvedPath = string.IsNullOrWhiteSpace(actualOutputPath)
                    ? Path.Combine(confirmed.OutputDirectory, confirmed.OutputFileName)
                    : actualOutputPath;
                notify($"已创建 {Path.GetFileName(resolvedPath)}", "success");
                onCompleted?.Invoke();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                notify($"压缩失败：{ex.Message}", "error");
            }
        });

    private static long ShowCore(
        CompressOptions options,
        Action<CompressOptions> onConfirm,
        Action? onCancel,
        string confirmLabel,
        string? subtitle,
        Action<Action>? postToUi,
        out CompressModalContent content)
    {
        long id = 0;
        var created = new CompressModalContent(
            options,
            confirmLabel,
            onConfirm: result =>
            {
                var closeId = Volatile.Read(ref id);
                if (closeId != 0)
                    AwModalHost.Close(closeId);
                onConfirm(result);
            },
            onCancel: () =>
            {
                var closeId = Volatile.Read(ref id);
                if (closeId != 0)
                    AwModalHost.Close(closeId);
                onCancel?.Invoke();
            },
            onDismissed: () => onCancel?.Invoke(),
            postToUi: postToUi);

        var shownId = AwModalHost.Show(
            LocalizationText.Get("ui.483"),
            _ => created,
            width: DialogWidth,
            maxHeight: 520,
            subtitle: subtitle,
            onDismiss: created.HandleDismissed,
            onEnterConfirm: created.Confirm);

        Volatile.Write(ref id, shownId);
        created.BindModal(shownId, AwModalHost.GetScope(shownId));
        content = created;
        return shownId;
    }

    internal sealed class CompressModalContent : global::AwAUI.UI.Component
    {
        private readonly CompressOptions _options;
        private readonly string _confirmLabel;
        private readonly Action<CompressOptions> _onConfirm;
        private readonly Action _onCancel;
        private readonly Action _onDismissed;
        private readonly Action<Action>? _postToUi;
        private readonly object _sync = new();
        private readonly Ref<Element> _nameInputRef = new();

        private long _modalId;
        private ModalKeyboardScope? _keyboardScope;
        private string _archiveName;
        private ArchiveFormat _format;
        private CompressionLevel _level;
        private string _password;
        private bool _passwordVisible;
        private string? _error;
        private bool _completed;

        public CompressModalContent(
            CompressOptions options,
            string confirmLabel,
            Action<CompressOptions> onConfirm,
            Action onCancel,
            Action onDismissed,
            Action<Action>? postToUi = null)
        {
            _options = options;
            _confirmLabel = confirmLabel;
            _onConfirm = onConfirm;
            _onCancel = onCancel;
            _onDismissed = onDismissed;
            _postToUi = postToUi;
            _archiveName = options.ArchiveName ?? string.Empty;
            _format = Enum.IsDefined(options.Format) ? options.Format : ArchiveFormat.Zip;
            _level = Enum.IsDefined(options.Level) ? options.Level : CompressionLevel.Standard;
            _password = options.Password ?? string.Empty;
        }

        internal string ArchiveName { get { lock (_sync) return _archiveName; } }
        internal ArchiveFormat SelectedFormat { get { lock (_sync) return _format; } }
        internal CompressionLevel SelectedLevel { get { lock (_sync) return _level; } }
        internal bool IsPasswordVisible { get { lock (_sync) return _passwordVisible; } }
        internal string? ErrorMessage { get { lock (_sync) return _error; } }
        internal bool IsCompleted { get { lock (_sync) return _completed; } }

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

        protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
            => ReferenceEquals(this, other);

        protected override bool PropsEqual(global::AwAUI.UI.Component other)
            => ReferenceEquals(this, other);

        protected override void OnUnmount()
        {
            HandleDismissed();
            base.OnUnmount();
        }

        internal void SetArchiveName(string value)
        {
            lock (_sync)
            {
                if (_completed) return;
                _archiveName = value ?? string.Empty;
            }
        }

        internal void SetPassword(string value)
        {
            lock (_sync)
            {
                if (_completed) return;
                _password = value ?? string.Empty;
            }
        }

        internal void SelectFormat(ArchiveFormat format)
        {
            var changed = false;
            lock (_sync)
            {
                if (_completed || !Enum.IsDefined(format) || _format == format)
                    return;
                _format = format;
                changed = true;
            }

            if (changed)
                RequestRefresh();
        }

        internal void SelectLevel(CompressionLevel level)
        {
            var changed = false;
            lock (_sync)
            {
                if (_completed || !Enum.IsDefined(level) || _level == level)
                    return;
                _level = level;
                changed = true;
            }

            if (changed)
                RequestRefresh();
        }

        internal void TogglePasswordVisibility()
        {
            var changed = false;
            lock (_sync)
            {
                if (_completed) return;
                _passwordVisible = !_passwordVisible;
                changed = true;
            }

            if (changed)
                RequestRefresh();
        }

        internal void CancelAndClose()
        {
            var fire = false;
            lock (_sync)
            {
                if (_completed) return;
                _completed = true;
                _password = string.Empty;
                fire = true;
            }

            if (fire)
                _onCancel();
        }

        internal void HandleDismissed()
        {
            var fire = false;
            lock (_sync)
            {
                if (_completed) return;
                _completed = true;
                _password = string.Empty;
                fire = true;
            }

            if (fire)
                _onDismissed();
        }

        internal void Confirm()
        {
            if (!IsModalStillActive())
            {
                HandleDismissed();
                return;
            }

            string rawName;
            ArchiveFormat format;
            CompressionLevel level;
            string password;

            lock (_sync)
            {
                if (_completed) return;
                rawName = _archiveName;
                format = _format;
                level = _level;
                password = _password;
            }

            var name = rawName.Trim();
            if (string.IsNullOrEmpty(name)
                || name is "." or ".."
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                SetValidationError(LocalizationText.Get("archive.invalid_name"));
                return;
            }

            if (!string.IsNullOrWhiteSpace(_options.OutputDirectory)
                && ArchiveService.IsOutputInsideSource(_options.OutputDirectory, _options.SourcePaths))
            {
                SetValidationError(LocalizationText.Get("archive.output_inside_source"));
                return;
            }

            var extension = new CompressOptions { Format = format }.OutputFileName;
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) && name.Length > extension.Length)
                name = name[..^extension.Length];

            var result = new CompressOptions
            {
                ArchiveName = name,
                Format = format,
                Level = level,
                OutputDirectory = _options.OutputDirectory,
                SourcePaths = _options.SourcePaths,
                Tag = _options.Tag,
                Password = format != ArchiveFormat.Zip || string.IsNullOrEmpty(password) ? null : password
            };

            var fire = false;
            lock (_sync)
            {
                if (_completed) return;
                _completed = true;
                _error = null;
                _password = string.Empty;
                fire = true;
            }

            if (fire)
                _onConfirm(result);
        }

        private void SetValidationError(string message)
        {
            var changed = false;
            lock (_sync)
            {
                if (_completed) return;
                _error = message;
                changed = true;
            }

            if (changed)
                RequestRefresh();
        }

        private void RequestRefresh()
        {
            if (!IsMounted) return;
            if (_postToUi != null)
            {
                _postToUi(() =>
                {
                    if (IsMounted) Invalidate();
                });
                return;
            }
            if (Dispatcher.UIThread.CheckAccess())
                Invalidate();
            else
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsMounted) Invalidate();
                });
        }

        protected override Node Build()
        {
            string archiveName;
            ArchiveFormat format;
            CompressionLevel level;
            string password;
            bool passwordVisible;
            string? error;

            lock (_sync)
            {
                archiveName = _archiveName;
                format = _format;
                level = _level;
                password = _password;
                passwordVisible = _passwordVisible;
                error = _error;
            }

            var root = new Div
            {
                Style = "display:flex;flex-direction:column;padding:12px 16px 16px 16px;gap:12px;"
            };
            root.Attributes["data-role"] = "compress-dialog";

            var group = new Div
            {
                Class = "settings-group",
                Style = "position:relative;z-index:1;box-shadow:none;"
            };

            // Row 1: Archive name
            var nameRow = CompactFieldRow(LocalizationText.Get("ui.010"));
            var nameInput = new global::AwAUI.UI.Input
            {
                Ref = _nameInputRef,
                Class = "settings-inline-input",
                InputType = "text",
                Value = archiveName,
                Placeholder = LocalizationText.Get("ui.484"),
                Style = "flex:1;min-width:0;height:28px;padding:0 4px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12.5px;caret-color:var(--input-caret);",
                OnInput = e => SetArchiveName(e.Value ?? string.Empty),
                OnSubmit = e =>
                {
                    if (e.Value != null)
                        SetArchiveName(e.Value);
                    Confirm();
                }
            };
            nameInput.Attributes["aria-label"] = LocalizationText.Get("ui.484");
            nameInput.Attributes["data-role"] = "compress-name-input";
            nameRow.Children.Add(nameInput);
            group.Children.Add(nameRow);

            // Row 2: Format (ZIP / tar.gz / tar.bz2)
            var formatRow = CompactFieldRow(LocalizationText.Get("ui.485"));
            var formatBar = GlobalControls.SegmentedBar(
                [
                    (ArchiveFormat.Zip, "ZIP", null, null),
                    (ArchiveFormat.TarGz, "tar.gz", null, null),
                    (ArchiveFormat.TarBz2, "tar.bz2", null, null)
                ],
                format,
                SelectFormat,
                containerClass: "segmented-control");
            formatBar.Style = "flex:1;min-width:0;display:flex;flex-direction:row;";
            formatBar.Attributes["data-role"] = "compress-format-bar";
            var formatTags = new[] { ArchiveFormat.Zip, ArchiveFormat.TarGz, ArchiveFormat.TarBz2 };
            for (var i = 0; i < formatBar.Children.Count && i < formatTags.Length; i++)
            {
                if (formatBar.Children[i] is Div seg)
                {
                    AppendStyle(seg, "flex:1;min-width:0;padding:0 6px;");
                    seg.Attributes["data-format"] = formatTags[i].ToString();
                    seg.Attributes["aria-pressed"] = format == formatTags[i] ? "true" : "false";
                }
            }
            formatRow.Children.Add(formatBar);
            group.Children.Add(formatRow);

            // Row 3: Compression level (Fast / Standard / Maximum)
            var levelRow = CompactFieldRow(LocalizationText.Get("ui.486"));
            var levelBar = GlobalControls.SegmentedBar(
                [
                    (CompressionLevel.Fast, LocalizationText.Get("ui.658"), null, null),
                    (CompressionLevel.Standard, LocalizationText.Get("ui.659"), null, null),
                    (CompressionLevel.Maximum, LocalizationText.Get("ui.660"), null, null)
                ],
                level,
                SelectLevel,
                containerClass: "segmented-control");
            levelBar.Style = "flex:1;min-width:0;display:flex;flex-direction:row;";
            levelBar.Attributes["data-role"] = "compress-level-bar";
            var levelTags = new[] { CompressionLevel.Fast, CompressionLevel.Standard, CompressionLevel.Maximum };
            for (var i = 0; i < levelBar.Children.Count && i < levelTags.Length; i++)
            {
                if (levelBar.Children[i] is Div seg)
                {
                    AppendStyle(seg, "flex:1;min-width:0;padding:0 6px;");
                    seg.Attributes["data-level"] = levelTags[i].ToString();
                    seg.Attributes["aria-pressed"] = level == levelTags[i] ? "true" : "false";
                }
            }
            levelRow.Children.Add(levelBar);
            group.Children.Add(levelRow);

            // Row 4: ZIP-only password with visibility toggle (always IsSensitive = true)
            if (format == ArchiveFormat.Zip)
            {
                var passwordRow = CompactFieldRow(LocalizationText.Get("ui.488"));
                passwordRow.Attributes["title"] = LocalizationText.Get("ui.487");
                passwordRow.Attributes["data-role"] = "compress-password-section";

                var passwordWrap = new Div
                {
                    Style = "flex:1;min-width:0;display:flex;flex-direction:row;align-items:center;gap:4px;"
                };
                var passwordInput = new global::AwAUI.UI.Input
                {
                    Class = "settings-inline-input",
                    InputType = passwordVisible ? "text" : "password",
                    IsSensitive = true,
                    Value = password,
                    Placeholder = LocalizationText.Get("ui.489"),
                    Style = "flex:1;min-width:0;height:28px;padding:0 4px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12.5px;caret-color:var(--input-caret);",
                    OnInput = e => SetPassword(e.Value ?? string.Empty),
                    OnSubmit = e =>
                    {
                        if (e.Value != null)
                            SetPassword(e.Value);
                        Confirm();
                    }
                };
                passwordInput.Attributes["aria-label"] = LocalizationText.Get("ui.490");
                passwordInput.Attributes["data-role"] = "compress-password-input";
                passwordWrap.Children.Add(passwordInput);

                var toggleLabel = LocalizationText.Get("ui.491");
                var toggleBtn = GlobalControls.Button(
                    label: null,
                    onClick: TogglePasswordVisibility,
                    variant: "ghost",
                    iconPath: passwordVisible ? AppIcons.PasswordHidden : AppIcons.Eye,
                    iconSize: 16,
                    title: toggleLabel,
                    isIconOnly: true);
                toggleBtn.Attributes["aria-label"] = toggleLabel;
                toggleBtn.Attributes["aria-pressed"] = passwordVisible ? "true" : "false";
                toggleBtn.Attributes["data-action"] = "toggle-password-visibility";
                passwordWrap.Children.Add(toggleBtn);

                passwordRow.Children.Add(passwordWrap);
                group.Children.Add(passwordRow);
            }

            root.Children.Add(GlobalControls.OuterShadowCard(ShadowPreset.SettingsSurface, 10f, group));

            // Footer: validation error on left + Cancel / Confirm on right
            var footer = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;padding-top:2px;"
            };
            var errorWrap = new Div { Style = "flex:1;min-width:0;" };
            if (!string.IsNullOrEmpty(error))
            {
                var errSpan = new Span(error)
                {
                    Style = "font-size:12px;color:var(--danger);line-height:1.4;white-space:pre-wrap;word-break:break-word;"
                };
                errSpan.Attributes["role"] = "alert";
                errSpan.Attributes["data-role"] = "compress-error";
                errorWrap.Children.Add(errSpan);
            }
            footer.Children.Add(errorWrap);

            var actions = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;flex-shrink:0;"
            };
            var cancelBtn = GlobalControls.Button(
                LocalizationText.Get("ui.094"),
                CancelAndClose,
                "secondary",
                compact: true);
            AppendStyle(cancelBtn, "min-width:80px;height:28px;min-height:28px;");
            cancelBtn.Attributes["data-action"] = "cancel";
            actions.Children.Add(cancelBtn);

            var confirmBtn = GlobalControls.Button(
                _confirmLabel,
                Confirm,
                "primary",
                compact: true);
            AppendStyle(confirmBtn, "min-width:80px;height:28px;min-height:28px;");
            confirmBtn.Attributes["data-action"] = "confirm";
            confirmBtn.Attributes["data-default"] = "true";
            actions.Children.Add(confirmBtn);

            footer.Children.Add(actions);
            root.Children.Add(footer);

            AwModalHost.RegisterComponentContent(this, root, _keyboardScope, _nameInputRef);
            return root;
        }

        private static Div CompactFieldRow(string label)
        {
            var row = new Div
            {
                Class = "settings-row",
                Style = "min-height:40px;padding:7px 16px;gap:8px;"
            };
            row.Children.Add(new Span(label)
            {
                Style = "width:80px;flex-shrink:0;font-size:12.5px;color:var(--text-primary);white-space:nowrap;"
            });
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
    }
}
