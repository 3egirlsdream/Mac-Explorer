using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Controls.PluginUi;
using MacExplorer.AwAUI.Services.Preview;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Preview;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// 1:1 Inspector InfoPanel matching Views/InfoPanelView.axaml, Assets/Styles.axaml,
/// Assets/ButtonStyles.axaml, and Assets/ComponentStyles.axaml:
/// - Default pane width 380px (376px card + 4px right margin, margin 4px 4px 0 0)
/// - Outer-only 8-slice drop shadow via OuterShadowSurface (zero dark bleed under glass)
/// - Dark mode 0.5px solid rgba(255,255,255,0.078) inner rim
/// - Corner radius 10px (expanded 14px)
/// - 40px header with 14px medium title, 12px ExpandPreview/CollapsePreview &amp; Close ghost icons (6px gap)
/// - 160-220px rounded preview surface (expanded fills panel), 96px icon fallback, 7px 3px kind badge,
///   bottom-right CopyImageText action button for images
/// - Exact metadata labels, 72px,* column grid, SHA-256 compute/copy row, EXIF/XMP badge,
///   7 Apple Finder color dots (24px hit / 14px circle), custom tag chips (10px radius, 10,4,4,4 padding),
///   and 3 Quick Actions (CopyPath, Terminal, Compress) with 24px icon column and 16px icons.
/// </summary>
public sealed class InfoPanelView : global::AwAUI.UI.Component
{
    private const string SheetName = "macexplorer.info-panel";
    internal const string TextPreviewMonoFontFamily = "Menlo,Monaco,\"Cascadia Mono\",Consolas,monospace";
    private static bool _stylesRegistered;

    private static readonly (string Name, string ColorHex)[] FinderTagColors =
    [
        ("红色", "#FF3B30"),
        ("橙色", "#FF9500"),
        ("黄色", "#FFCC00"),
        ("绿色", "#34C759"),
        ("蓝色", "#007AFF"),
        ("紫色", "#AF52DE"),
        ("灰色", "#8E8E93")
    ];

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".heic", ".heif", ".webp", ".gif", ".bmp", ".tiff", ".tif", ".raw", ".dng", ".cr2", ".nef", ".arw"
    };

    private static readonly HashSet<string> PreviewableImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".json", ".xml", ".axaml", ".xaml", ".cs", ".ts", ".tsx", ".js", ".jsx",
        ".py", ".sh", ".zsh", ".bash", ".css", ".html", ".htm", ".yml", ".yaml", ".toml", ".ini", ".cfg",
        ".log", ".csv", ".sql", ".go", ".rs", ".swift", ".c", ".cpp", ".h", ".hpp", ".java", ".kt"
    };

    private enum NativePreviewState
    {
        None,
        Probing,
        Active,
        Ready,
        TerminalError,
        Unsupported,
        Failed
    }

    private enum HashDisplayState
    {
        None,
        OnDemand,
        Computing,
        Ready,
        Cancelled,
        Failed
    }

    private readonly record struct SelectionIdentity(
        string FullPath,
        long Size,
        DateTime LastModified,
        bool IsDirectory,
        bool IsVirtual,
        bool IsCloudOnly,
        bool IsCloudDownloading)
    {
        public static SelectionIdentity From(FileSystemEntry entry) => new(
            entry.FullPath,
            entry.Size,
            entry.LastModified,
            entry.IsDirectory,
            entry.IsVirtual,
            entry.IsCloudOnly,
            entry.IsCloudDownloading);
    }

    private FileSystemEntry? _entry;
    private IFileTagService? _tags;
    private IMetadataService? _metadata;
    private Action? _onClose;
    private bool _embedded;
    private Action<string>? _onFindPreviewPlugin;

    private IClipboardService? _clipboard;
    private IApplicationLauncherService? _launcher;
    private IArchiveService? _archive;
    private IImageAnalysisService? _imageAnalysis;

    private bool _previewExpanded;
    private bool _livePreviewEnabled = true;
    private double _observedPanelHeight;
    private long _selectionGeneration;
    private long _hashRequestId;
    private long _ocrRequestId;
    private SelectionIdentity? _loadedIdentity;
    private string? _resolvedImagePreviewPath;
    private bool _previewLoading;
    private FileMetadata? _fileMeta;
    private List<(string Label, string Value, bool IsXmp)> _exifRows = [];
    private List<FileTag> _fileTags = [];
    private string _newTagText = "";
    private string? _textSnippet;
    private HashDisplayState _hashState;
    private string? _sha256;
    private string? _hashPath;
    private string? _hashMessage;
    private string? _hashTooltip;
    private bool _ocrRunning;
    private string? _ocrStatus;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _hashCts;
    private CancellationTokenSource? _ocrCts;
    private CancellationTokenSource? _measureCts;
    private readonly PreviewSessionCoordinator _previewCoordinator = new();
    private readonly Ref<Element> _cardRef = new();
    private readonly Ref<Element> _previewSurfaceRef = new();
    private IInfoPanelNativePreviewHandle? _nativePreviewHandle;
    private Action<PreviewOutcome>? _nativePreviewOutcomeHandler;
    private NativePreviewState _nativePreviewState;
    private long _nativePreviewVersion;
    private CancellationTokenSource? _nativePreviewCts;
    private string? _nativeTerminalErrorMessage;
    private bool _explicitOccluded;
    private bool _lastSyncedNativeOccluded;
    private Action? _modalChangedHandler;
    private PluginPagedPreviewView? _livePluginPagedView;
    private AwPluginSurfaceView? _livePluginSurfaceView;
    private PluginSession? _liveSurfaceSession;
    private int _pluginPreviewVersion;
    private CancellationTokenSource? _pluginPreviewCts;
    private string? _pluginPreviewPath;
    private bool _pluginPreviewExpanded;
    private string? _pluginTooLargeMessage;
    private Action<bool>? _themeChangedHandler;

    // Internal seams for deterministic unit tests (no-op in production).
    private bool _testMounted;
    private Action<Action>? _uiPostOverride;
    private Action? _onTestInvalidated;
    private Func<string, CancellationToken, long, Task<string?>>? _hashCalculatorOverride;
    private Func<string, CancellationToken, Task<bool>>? _imageExistsOverride;
    private Func<string, CancellationToken, Task<string?>>? _textSnippetLoaderOverride;
    private Func<string, Task>? _clipboardWriteOverride;
    private IInfoPanelNativePreviewProvider? _nativePreviewProviderOverride;
    private Action<FileSystemEntry>? _pluginFallbackObserverOverride;
    private int _hashComputeInvocationCount;
    private int _fileProbeInvocationCount;

    private bool IsActiveHost => IsMounted || _testMounted;
    private bool IsNativePreviewOccluded => _explicitOccluded || !_livePreviewEnabled || AwModalHost.HasOpenModal;

    static InfoPanelView()
    {
        EnsureStyles();
    }

    internal static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate(StylesheetCss, SheetName);
    }

    internal const string StylesheetCss = """
.info-panel-card {
  position: relative;
  width: 376px;
  min-width: 376px;
  flex-shrink: 0;
  margin: 4px 4px 0 0;
  border-radius: 10px;
  background: transparent;
  display: flex;
  flex-direction: column;
  overflow: visible;
}
.info-panel-card.expanded {
  border-radius: 14px;
}
.info-panel-clip-inner {
  position: relative;
  z-index: 1;
  border-radius: 10px;
  overflow: hidden;
  display: flex;
  flex-direction: column;
  flex: 1;
  min-height: 0;
  background: var(--workspace-info-bg);
}
.info-panel-card.expanded .info-panel-clip-inner {
  border-radius: 14px;
}
.info-panel-card.embedded {
  width: 100%;
  min-width: 0;
  flex: 1;
  height: 100%;
  margin: 0;
  border-radius: 0;
  background: transparent;
}
.info-panel-card.embedded .info-panel-clip-inner {
  border-radius: 0;
  background: transparent;
}
.info-panel-icon {
  width: 28px;
  height: 28px;
  min-width: 28px;
  min-height: 28px;
  padding: 0;
  border-radius: 8px;
  border: none;
  background: transparent;
  display: flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  flex-shrink: 0;
  transition: background-color 110ms ease;
}
.info-panel-icon:hover {
  background: var(--interaction-hover);
}
.info-preview-surface {
  margin: 10px 14px 0 14px;
  min-height: 160px;
  max-height: 220px;
  border-radius: 10px;
  background: var(--workspace-preview-bg);
  position: relative;
  display: flex;
  align-items: center;
  justify-content: center;
  overflow: hidden;
  flex-shrink: 0;
}
.info-preview-surface.embedded {
  margin: 14px 16px 0 16px;
  max-height: 280px;
}
.info-preview-surface.expanded {
  flex: 1;
  min-height: 160px;
  max-height: none;
  margin: 10px 14px 14px 14px;
}
.info-preview-text-host {
  position: absolute;
  inset: 0;
  padding: 32px 12px 12px 12px;
  overflow: auto;
  box-sizing: border-box;
  user-select: text;
}
.info-preview-text-content {
  font-family: Menlo, Monaco, "Cascadia Mono", Consolas, monospace;
  font-size: 12px;
  line-height: 14px;
  color: var(--text-primary);
  white-space: pre;
  display: block;
  text-align: left;
  user-select: text;
}
.info-preview-action {
  position: absolute;
  right: 8px;
  bottom: 8px;
  height: 26px;
  padding: 0 9px;
  border-radius: 7px;
  border: none;
  background: var(--workspace-preview-action);
  color: #FFFFFF;
  font-size: 12px;
  font-weight: 500;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  transition: opacity 110ms ease;
}
.info-preview-action:hover {
  opacity: 0.9;
}
.info-preview-action.disabled {
  opacity: 0.65;
  cursor: default;
}
.info-section-title {
  font-size: 12px;
  font-weight: 600;
  line-height: 17px;
  color: var(--text-primary);
  margin: 0 0 10px 0;
}
.info-field-row {
  display: grid;
  grid-template-columns: 72px minmax(0, 1fr);
  align-items: center;
  box-sizing: border-box;
  min-height: 28px;
  padding: 5px 0;
  border-bottom: 1px solid var(--workspace-divider);
  font-size: 12px;
  line-height: 17px;
  gap: 0;
}
.info-field-row.first-row {
  margin-top: 1px;
}
.info-field-row.with-trailing {
  grid-template-columns: 72px minmax(0, 1fr) auto;
}
.info-field-row.hash-row {
  padding: 5px 0;
}
.info-field-row.hash-row.hash-ready {
  min-height: 39px;
}
.info-field-label {
  color: var(--text-muted);
  font-size: 12px;
  line-height: 17px;
  padding-right: 8px;
  white-space: nowrap;
}
.info-field-value {
  display: block;
  width: 100%;
  box-sizing: border-box;
  color: var(--text-primary);
  font-size: 12px;
  line-height: 17px;
  text-align: right;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  min-width: 0;
}
.info-field-value.wrap {
  white-space: normal;
  word-break: break-word;
  overflow: visible;
  text-overflow: clip;
}
.info-field-value.info-hash-value {
  padding-right: 4px;
}
.info-field-value.hash-status {
  color: var(--text-muted);
  padding-right: 4px;
}
.info-hash-copy {
  width: 28px;
  height: 28px;
  min-width: 28px;
  min-height: 28px;
  margin-left: 2px;
  border-radius: 8px;
}
.info-hash-btn {
  height: 22px;
  min-height: 22px;
  padding: 0 7px;
  margin-left: 2px;
  border-radius: 6px;
  border: none;
  background: transparent;
  color: var(--text-primary);
  font-size: 11px;
  line-height: 22px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  white-space: nowrap;
  flex-shrink: 0;
  transition: background-color 110ms ease;
}
.info-hash-btn:hover {
  background: var(--interaction-hover);
}
.info-source-badge {
  background: var(--sidebar-badge-bg);
  color: var(--sidebar-badge-fg);
  border-radius: 4px;
  padding: 1px 4px;
  margin-left: 5px;
  font-size: 10px;
  font-weight: 500;
  line-height: 14px;
  white-space: nowrap;
  flex-shrink: 0;
}
.info-exif-no-data {
  font-size: 12px;
  line-height: 17px;
  color: var(--text-muted);
}
.info-system-tag-btn {
  width: 24px;
  height: 24px;
  min-width: 24px;
  min-height: 24px;
  padding: 0;
  border-radius: 999px;
  border: none;
  background: transparent;
  display: flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  transition: background-color 110ms ease;
}
.info-system-tag-btn:hover {
  background: var(--interaction-hover);
}
.info-color-dot {
  width: 14px;
  height: 14px;
  border-radius: 7px;
  display: flex;
  align-items: center;
  justify-content: center;
  transition: transform 110ms ease;
}
.info-system-tag-btn:hover .info-color-dot {
  transform: scale(1.1);
}
.info-tag-chip {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  gap: 2px;
  padding: 4px 4px 4px 10px;
  margin: 0 6px 6px 0;
  border-radius: 10px;
  background: var(--surface-muted);
  color: var(--text-secondary);
  font-size: 12px;
  max-width: 100%;
  transition: background-color 110ms ease;
}
.info-tag-chip:hover {
  background: var(--interaction-hover);
}
.info-tag-remove {
  width: 18px;
  height: 18px;
  border-radius: 6px;
  border: none;
  background: transparent;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  flex-shrink: 0;
  transition: background-color 110ms ease;
}
.info-tag-remove:hover {
  background: var(--interaction-pressed);
}
.info-tag-input-wrap {
  height: 34px;
  min-height: 34px;
  display: flex;
  align-items: center;
  padding: 0 10px;
  margin-top: 2px;
  border-radius: 8px;
  background: var(--addressbar-bg);
}
.info-quick-action {
  width: 100%;
  min-height: 32px;
  display: grid;
  grid-template-columns: 24px minmax(0, 1fr);
  align-items: center;
  padding: 4px 8px;
  border-radius: 8px;
  color: var(--text-primary);
  font-size: 13px;
  cursor: pointer;
  background: transparent;
  transition: background-color 110ms ease;
}
.info-quick-action:hover {
  background: var(--interaction-hover);
}
""";

    public InfoPanelView(
        FileSystemEntry? entry,
        IFileTagService? tags = null,
        IMetadataService? metadata = null,
        Action? onClose = null,
        bool embedded = false,
        Action<string>? onFindPreviewPlugin = null)
    {
        _entry = entry;
        _tags = tags;
        _metadata = metadata;
        _onClose = onClose;
        _embedded = embedded;
        _onFindPreviewPlugin = onFindPreviewPlugin;
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other) => other is InfoPanelView;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not InfoPanelView next) return false;
        var measuredHeight = TryMeasurePanelHeight();
        if (measuredHeight > 1.0 && Math.Abs(measuredHeight - _observedPanelHeight) > 0.5)
            return false;

        return SelectionIdentitiesEqual(_entry, next._entry)
            && _embedded == next._embedded
            && ReferenceEquals(_tags, next._tags)
            && ReferenceEquals(_metadata, next._metadata);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not InfoPanelView next) return;
        var prevEntry = _entry;
        var prevEmbedded = _embedded;
        _entry = next._entry;
        _tags = next._tags;
        _metadata = next._metadata;
        _onClose = next._onClose;
        _embedded = next._embedded;
        _onFindPreviewPlugin = next._onFindPreviewPlugin;

        var measuredHeight = TryMeasurePanelHeight();
        if (measuredHeight > 1.0)
            _observedPanelHeight = measuredHeight;

        if (!SelectionIdentitiesEqual(prevEntry, _entry))
        {
            ResetSelectionStateAndCancelTasks();
            if (IsActiveHost)
            {
                LoadEntryDataIfNeeded();
                PrepareHash(_entry);
                StartNativeOrPluginPreview();
            }
        }
        else if (prevEmbedded != _embedded && IsActiveHost)
        {
            StartNativeOrPluginPreview();
        }

        if (IsMounted)
        {
            SchedulePanelHeightMeasurement();
            RequestRender();
        }
    }

    protected override void OnMount()
    {
        base.OnMount();
        var sp = global::MacExplorer.App.Services;
        _clipboard ??= sp?.GetService<IClipboardService>();
        _launcher ??= sp?.GetService<IApplicationLauncherService>();
        _archive ??= sp?.GetService<IArchiveService>();
        _imageAnalysis ??= sp?.GetService<IImageAnalysisService>();
        _themeChangedHandler = isDark =>
        {
            if (!IsActiveHost) return;
            _nativePreviewHandle?.UpdateAppearance(isDark, 10.0);
            if (_livePluginSurfaceView != null && _entry != null)
            {
                _pluginPreviewPath = null;
                LoadPluginPreviewIfNeeded();
            }
            RequestRender();
        };
        ThemeStylesheet.Changed += _themeChangedHandler;
        _modalChangedHandler = () => PostToUi(SyncNativePreviewOcclusion);
        AwModalHost.Changed += _modalChangedHandler;
        LoadEntryDataIfNeeded();
        PrepareHash(_entry);
        StartNativeOrPluginPreview();
        if (IsMounted)
            SchedulePanelHeightMeasurement();
    }

    protected override void OnUnmount()
    {
        if (_themeChangedHandler != null)
        {
            ThemeStylesheet.Changed -= _themeChangedHandler;
            _themeChangedHandler = null;
        }
        if (_modalChangedHandler != null)
        {
            AwModalHost.Changed -= _modalChangedHandler;
            _modalChangedHandler = null;
        }
        CancelPanelHeightMeasurement();
        ResetSelectionStateAndCancelTasks();
        _previewCoordinator.NotifyPreviewClosed();
        base.OnUnmount();
    }

    internal static (double MinHeight, double MaxHeight) ComputeCollapsedPreviewHeightBounds(double panelHeight, bool embedded)
    {
        var cap = embedded ? 280.0 : 220.0;
        var target = panelHeight > 0.0 ? Math.Clamp(panelHeight * 0.42, 120.0, cap) : cap;
        return (Math.Min(160.0, target), target);
    }

    internal static bool IsCloudPlaceholder(FileSystemEntry entry)
        => entry.IsCloudOnly
           || entry.IsCloudDownloading
           || entry.FullPath.EndsWith(".icloud", StringComparison.OrdinalIgnoreCase);

    internal static bool IsRemotePath(string path)
        => path.Contains("://", StringComparison.Ordinal)
           || path.StartsWith(@"\\", StringComparison.Ordinal);

    internal static bool IsLocalPath(string? path)
        => !string.IsNullOrWhiteSpace(path)
           && !IsRemotePath(path)
           && Path.IsPathFullyQualified(path);

    internal static bool IsLocalMaterializedFile(FileSystemEntry? entry)
        => entry != null
           && !entry.IsDirectory
           && !entry.IsVirtual
           && !IsCloudPlaceholder(entry)
           && IsLocalPath(entry.FullPath);

    internal static bool CanHash(FileSystemEntry? entry)
        => IsLocalMaterializedFile(entry);

    internal void UpdatePanelHeight(double height)
    {
        if (double.IsNaN(height) || double.IsInfinity(height) || height <= 0.0)
            return;
        if (Math.Abs(height - _observedPanelHeight) <= 0.5)
            return;
        _observedPanelHeight = height;
        SyncNativePreviewViewport();
        if (IsActiveHost)
            RequestRender();
    }

    internal void SetLivePreviewEnabled(bool enabled)
    {
        if (_livePreviewEnabled == enabled) return;
        _livePreviewEnabled = enabled;
        if (!IsActiveHost) return;
        if (!enabled)
        {
            CancelNativePreview();
            CancelPluginPreview();
            DisposeLivePluginViews();
            _previewCoordinator.SetHostActive(false);
        }
        else
        {
            StartNativeOrPluginPreview();
        }
        if (_entry != null)
            PrepareHash(_entry);
        RequestRender();
    }

    internal void SetOccluded(bool occluded)
    {
        if (_explicitOccluded == occluded) return;
        _explicitOccluded = occluded;
        SyncNativePreviewOcclusion();
    }

    internal void ConfigureNativePreviewForTesting(
        IInfoPanelNativePreviewProvider? nativePreviewProvider = null,
        Action<FileSystemEntry>? pluginFallbackObserver = null)
    {
        _nativePreviewProviderOverride = nativePreviewProvider;
        _pluginFallbackObserverOverride = pluginFallbackObserver;
    }

    internal IInfoPanelNativePreviewHandle? ActiveNativePreviewHandleForTesting => _nativePreviewHandle;
    internal bool IsNativePreviewProbingForTesting => _nativePreviewState == NativePreviewState.Probing;
    internal bool IsNativePreviewReadyForTesting => _nativePreviewState == NativePreviewState.Ready;
    internal bool IsNativePreviewTerminalErrorForTesting => _nativePreviewState == NativePreviewState.TerminalError;
    internal string? NativeTerminalErrorMessageForTesting => _nativeTerminalErrorMessage;
    internal void TogglePreviewExpandedForTesting() => TogglePreviewExpanded();

    internal void ConfigureForTesting(
        Action<Action>? uiPost = null,
        Func<string, CancellationToken, long, Task<string?>>? hashCalculator = null,
        Func<string, CancellationToken, Task<bool>>? imageExists = null,
        Func<string, CancellationToken, Task<string?>>? textSnippetLoader = null,
        Func<string, Task>? copyText = null,
        Action? onInvalidated = null)
    {
        _uiPostOverride = uiPost;
        _hashCalculatorOverride = hashCalculator;
        _imageExistsOverride = imageExists;
        _textSnippetLoaderOverride = textSnippetLoader;
        _clipboardWriteOverride = copyText;
        _onTestInvalidated = onInvalidated;
    }

    internal void MountForTesting()
    {
        _testMounted = true;
        OnMount();
    }

    internal void UnmountForTesting()
    {
        OnUnmount();
        _testMounted = false;
    }

    internal void AdoptPropsForTesting(InfoPanelView next) => AdoptProps(next);
    internal Node BuildForTesting() => Build();
    internal Div BuildHashRowForTesting() => BuildHashRow("#59606B");
    internal void TriggerHashActionForTesting() => OnHashActionClick();
    internal Task CopyHashForTestingAsync() => CopyCurrentHashAsync();
    internal int HashComputeInvocationCount => Volatile.Read(ref _hashComputeInvocationCount);
    internal int FileProbeInvocationCount => Volatile.Read(ref _fileProbeInvocationCount);
    internal string? CurrentSha256 => _sha256;
    internal string? CurrentHashMessage => _hashMessage;
    internal string? CurrentHashTooltip => _hashTooltip;
    internal bool IsHashComputing => _hashState == HashDisplayState.Computing;
    internal bool IsHashReady => _hashState == HashDisplayState.Ready;
    internal bool IsHashOnDemand => _hashState == HashDisplayState.OnDemand;
    internal bool IsHashCancelled => _hashState == HashDisplayState.Cancelled;
    internal bool IsHashFailed => _hashState == HashDisplayState.Failed;
    internal string? ResolvedImagePreviewPath => _resolvedImagePreviewPath;
    internal bool IsPreviewLoadingForTesting => _previewLoading;
    internal string? CurrentTextSnippetForTesting => _textSnippet;

    private static bool SelectionIdentitiesEqual(FileSystemEntry? a, FileSystemEntry? b)
    {
        if (a == null && b == null) return true;
        if (a == null || b == null) return false;
        return SelectionIdentity.From(a) == SelectionIdentity.From(b);
    }

    private void PostToUi(Action action)
    {
        var overridePost = _uiPostOverride;
        if (overridePost != null)
            overridePost(action);
        else
            Dispatcher.UIThread.Post(action);
    }

    private void RequestRender()
    {
        if (IsMounted) Invalidate();
        _onTestInvalidated?.Invoke();
    }

    private bool IsSelectionCurrent(long generation, SelectionIdentity identity, CancellationToken token)
        => IsActiveHost
           && !token.IsCancellationRequested
           && generation == _selectionGeneration
           && _entry != null
           && SelectionIdentity.From(_entry) == identity;

    private double TryMeasurePanelHeight()
    {
        var rect = _cardRef.Current?.GetBoundingClientRect() ?? default;
        return rect.Height > 1f ? rect.Height : 0.0;
    }

    private void CancelPanelHeightMeasurement()
    {
        var cts = Interlocked.Exchange(ref _measureCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void SchedulePanelHeightMeasurement()
    {
        CancelPanelHeightMeasurement();
        var cts = new CancellationTokenSource();
        _measureCts = cts;
        var token = cts.Token;

        PostToUi(() =>
        {
            if (token.IsCancellationRequested || !IsMounted)
            {
                Interlocked.CompareExchange(ref _measureCts, null, cts);
                cts.Dispose();
                return;
            }
            var h = TryMeasurePanelHeight();
            if (h > 1.0)
            {
                Interlocked.CompareExchange(ref _measureCts, null, cts);
                cts.Dispose();
                UpdatePanelHeight(h);
                return;
            }

            _ = RetryMeasurePanelHeightAsync(cts);
        });
    }

    private async Task RetryMeasurePanelHeightAsync(CancellationTokenSource cts)
    {
        try
        {
            for (var attempt = 0; attempt < 5 && !cts.IsCancellationRequested; attempt++)
            {
                await Task.Delay(16, cts.Token).ConfigureAwait(false);
                var measured = false;
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                PostToUi(() =>
                {
                    if (!cts.IsCancellationRequested && IsMounted)
                    {
                        var h = TryMeasurePanelHeight();
                        if (h > 1.0)
                        {
                            measured = true;
                            UpdatePanelHeight(h);
                        }
                    }
                    done.TrySetResult(measured);
                });
                if (await done.Task.ConfigureAwait(false))
                    return;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            Interlocked.CompareExchange(ref _measureCts, null, cts);
            cts.Dispose();
        }
    }

    private void ResetSelectionStateAndCancelTasks()
    {
        _selectionGeneration++;
        CancelEntryLoad();
        CancelHashLoad();
        CancelOcr();
        CancelNativePreview();
        CancelPluginPreview();
        DisposeLivePluginViews();
        _previewCoordinator.SetHostActive(false);
        _previewCoordinator.DeleteTrackedTemporaryFiles();
        _loadedIdentity = null;
        _resolvedImagePreviewPath = null;
        _previewLoading = false;
        _fileMeta = null;
        _exifRows = [];
        _fileTags = [];
        _textSnippet = null;
    }

    private void CancelEntryLoad()
    {
        var cts = Interlocked.Exchange(ref _loadCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void CancelHashLoad()
    {
        _hashRequestId++;
        var cts = Interlocked.Exchange(ref _hashCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        _hashState = HashDisplayState.None;
        _sha256 = null;
        _hashPath = null;
        _hashMessage = null;
        _hashTooltip = null;
    }

    private static bool IsBuiltInNonNativePreviewCandidate(FileSystemEntry entry, string ext)
        => PreviewableImageExtensions.Contains(ext)
           || TextExtensions.Contains(ext)
           || PreviewFileClassifier.IsMarkdown(entry)
           || PreviewFileClassifier.IsDiff(entry)
           || PreviewFileClassifier.IsText(entry)
           || PreviewFileClassifier.IsMindMap(ext)
           || PreviewFileClassifier.IsEmbeddedMindMapThumb(ext);

    private bool IsNativePreviewRequestCurrent(
        long selectionGeneration,
        SelectionIdentity identity,
        long nativeVersion,
        CancellationToken token)
        => _livePreviewEnabled
           && nativeVersion == _nativePreviewVersion
           && IsSelectionCurrent(selectionGeneration, identity, token);

    private void CancelNativePreview()
    {
        _nativePreviewVersion++;
        _nativePreviewState = NativePreviewState.None;
        _nativeTerminalErrorMessage = null;
        var cts = Interlocked.Exchange(ref _nativePreviewCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        DisposeNativePreviewHandle();
    }

    private void DisposeNativePreviewHandle()
    {
        var handle = _nativePreviewHandle;
        var handler = _nativePreviewOutcomeHandler;
        _nativePreviewHandle = null;
        _nativePreviewOutcomeHandler = null;
        _lastSyncedNativeOccluded = false;
        if (handle == null) return;
        if (handler != null)
            handle.OutcomeChanged -= handler;
        try { handle.Dispose(); }
        catch { }
    }

    private void SyncNativePreviewOcclusion()
    {
        if (!IsActiveHost) return;
        var occluded = IsNativePreviewOccluded;
        var handle = _nativePreviewHandle;
        if (handle == null) return;
        handle.SetOccluded(occluded);
        if (_lastSyncedNativeOccluded != occluded)
        {
            _lastSyncedNativeOccluded = occluded;
            RequestRender();
        }
    }

    private void SyncNativePreviewViewport()
    {
        var handle = _nativePreviewHandle;
        if (handle == null) return;
        var measured = _previewSurfaceRef.Current?.GetBoundingClientRect() ?? default;
        if (measured.Width <= 1f || measured.Height <= 1f) return;
        var scaling = 1.0;
        try { scaling = global::MacExplorer.App.DesktopLifetime.MainWindow?.RenderScaling ?? 1.0; }
        catch { scaling = 1.0; }
        if (!double.IsFinite(scaling) || scaling <= 0) scaling = 1.0;
        handle.UpdateViewport(measured.Width, measured.Height, scaling);
    }

    private void TogglePreviewExpanded()
    {
        _previewExpanded = !_previewExpanded;
        if (_nativePreviewHandle != null)
            SyncNativePreviewViewport();
        else
            LoadPluginPreviewIfNeeded();
        RequestRender();
    }

    private void StartNativeOrPluginPreview()
    {
        if (!_livePreviewEnabled || !IsLocalMaterializedFile(_entry))
        {
            CancelNativePreview();
            CancelPluginPreview();
            DisposeLivePluginViews();
            return;
        }

        var entry = _entry!;
        var ext = PreviewFileClassifier.GetExtension(entry);
        if (IsBuiltInNonNativePreviewCandidate(entry, ext))
        {
            CancelNativePreview();
            CancelPluginPreview();
            DisposeLivePluginViews();
            return;
        }

        var hostKind = _embedded ? PreviewHostKind.ColumnInline : PreviewHostKind.InfoPanel;
        var provider = _nativePreviewProviderOverride ?? InfoPanelNativePreviewProvider.Default;
        if (!provider.HasPotentialCandidate(entry, ext, hostKind))
        {
            CancelNativePreview();
            _nativePreviewState = NativePreviewState.Unsupported;
            LoadPluginPreviewIfNeeded();
            return;
        }

        CancelNativePreview();
        CancelPluginPreview();
        DisposeLivePluginViews();

        var cts = new CancellationTokenSource();
        _nativePreviewCts = cts;
        var token = cts.Token;
        var selectionGeneration = _selectionGeneration;
        var identity = SelectionIdentity.From(entry);
        var nativeVersion = ++_nativePreviewVersion;
        _nativePreviewState = NativePreviewState.Probing;
        _nativeTerminalErrorMessage = null;

        var task = ProbeAndAttachNativePreviewAsync(
            provider,
            entry,
            entry.FullPath,
            ext,
            hostKind,
            selectionGeneration,
            identity,
            nativeVersion,
            cts,
            token);
        GC.KeepAlive(task);
    }

    private async Task ProbeAndAttachNativePreviewAsync(
        IInfoPanelNativePreviewProvider provider,
        FileSystemEntry entry,
        string path,
        string extension,
        PreviewHostKind hostKind,
        long selectionGeneration,
        SelectionIdentity identity,
        long nativeVersion,
        CancellationTokenSource cts,
        CancellationToken token)
    {
        try
        {
            InfoPanelNativePreviewKind kind;
            try
            {
                kind = await provider.ProbeAsync(entry, path, extension, hostKind, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                kind = InfoPanelNativePreviewKind.None;
            }

            if (token.IsCancellationRequested)
                return;

            PostToUi(() =>
            {
                if (!IsNativePreviewRequestCurrent(selectionGeneration, identity, nativeVersion, token))
                    return;

                if (kind == InfoPanelNativePreviewKind.None)
                {
                    _nativePreviewState = NativePreviewState.Unsupported;
                    LoadPluginPreviewIfNeeded();
                    RequestRender();
                    return;
                }

                AttachNativePreviewOnUi(
                    provider,
                    entry,
                    path,
                    extension,
                    hostKind,
                    kind,
                    selectionGeneration,
                    identity,
                    nativeVersion,
                    token);
            });
        }
        finally
        {
            Interlocked.CompareExchange(ref _nativePreviewCts, null, cts);
            cts.Dispose();
        }
    }

    private void AttachNativePreviewOnUi(
        IInfoPanelNativePreviewProvider provider,
        FileSystemEntry entry,
        string path,
        string extension,
        PreviewHostKind hostKind,
        InfoPanelNativePreviewKind kind,
        long selectionGeneration,
        SelectionIdentity identity,
        long nativeVersion,
        CancellationToken token)
    {
        if (!IsNativePreviewRequestCurrent(selectionGeneration, identity, nativeVersion, token))
            return;

        var expanded = !_embedded && _previewExpanded;
        var occluded = IsNativePreviewOccluded;
        var request = new InfoPanelNativePreviewRequest(
            Entry: entry,
            FilePath: path,
            DisplayExtension: extension,
            HostKind: hostKind,
            Kind: kind,
            NavigationKeysEnabled: false,
            IsOccluded: occluded,
            IsExpanded: expanded,
            IsDarkTheme: ThemeStylesheet.IsDark,
            CornerRadius: 10.0,
            MaxPixels: expanded ? 1800 : 900);

        IInfoPanelNativePreviewHandle? handle = null;
        try
        {
            handle = provider.TryCreate(request);
        }
        catch
        {
            try { handle?.Dispose(); } catch { }
            handle = null;
        }

        if (!IsNativePreviewRequestCurrent(selectionGeneration, identity, nativeVersion, token))
        {
            try { handle?.Dispose(); } catch { }
            return;
        }

        if (handle == null)
        {
            _nativePreviewState = NativePreviewState.Failed;
            LoadPluginPreviewIfNeeded();
            RequestRender();
            return;
        }

        if (handle.InitialOutcome is { Kind: PreviewOutcomeKind.BuiltInTerminalError } terminal)
        {
            try { handle.Dispose(); } catch { }
            _nativePreviewState = NativePreviewState.TerminalError;
            _nativeTerminalErrorMessage = ResolveNativeTerminalErrorMessage(terminal);
            RequestRender();
            return;
        }

        if (handle.InitialOutcome is { Kind: PreviewOutcomeKind.Failed or PreviewOutcomeKind.Unsupported })
        {
            try { handle.Dispose(); } catch { }
            _nativePreviewState = NativePreviewState.Failed;
            LoadPluginPreviewIfNeeded();
            RequestRender();
            return;
        }

        DisposeNativePreviewHandle();
        _nativePreviewHandle = handle;
        _nativePreviewState = handle.InitialOutcome is { Kind: PreviewOutcomeKind.Ready }
            ? NativePreviewState.Ready
            : NativePreviewState.Active;
        _lastSyncedNativeOccluded = occluded;
        _previewCoordinator.SetHostActive(true);

        var capturedHandle = handle;
        Action<PreviewOutcome> outcomeHandler = outcome =>
            PostToUi(() => HandleNativePreviewOutcome(capturedHandle, outcome, selectionGeneration, identity, nativeVersion));
        _nativePreviewOutcomeHandler = outcomeHandler;
        handle.OutcomeChanged += outcomeHandler;

        if (occluded)
            handle.SetOccluded(true);

        RequestRender();
    }

    private void HandleNativePreviewOutcome(
        IInfoPanelNativePreviewHandle handle,
        PreviewOutcome outcome,
        long selectionGeneration,
        SelectionIdentity identity,
        long nativeVersion)
    {
        if (!ReferenceEquals(_nativePreviewHandle, handle)
            || !IsNativePreviewRequestCurrent(selectionGeneration, identity, nativeVersion, CancellationToken.None))
        {
            return;
        }

        if (outcome.Kind == PreviewOutcomeKind.Ready)
        {
            _nativePreviewState = NativePreviewState.Ready;
            handle.SetOccluded(IsNativePreviewOccluded);
            SyncNativePreviewViewport();
            RequestRender();
            return;
        }

        if (outcome.Kind == PreviewOutcomeKind.PendingAsync)
            return;

        if (outcome.Kind == PreviewOutcomeKind.BuiltInTerminalError)
        {
            DisposeNativePreviewHandle();
            _nativePreviewState = NativePreviewState.TerminalError;
            _nativeTerminalErrorMessage = ResolveNativeTerminalErrorMessage(outcome);
            RequestRender();
            return;
        }

        if (outcome.Kind is PreviewOutcomeKind.Failed or PreviewOutcomeKind.Unsupported)
        {
            DisposeNativePreviewHandle();
            _nativePreviewState = NativePreviewState.Failed;
            LoadPluginPreviewIfNeeded();
            RequestRender();
        }
    }

    private static string ResolveNativeTerminalErrorMessage(PreviewOutcome outcome)
    {
        if (!string.IsNullOrWhiteSpace(outcome.MessageKey))
        {
            var localized = LocalizationText.Get(outcome.MessageKey);
            if (!string.IsNullOrWhiteSpace(localized) && !string.Equals(localized, outcome.MessageKey, StringComparison.Ordinal))
                return localized;
        }
        return !string.IsNullOrWhiteSpace(outcome.FallbackMessage)
            ? outcome.FallbackMessage
            : LocalizationText.Get("无法读取此文档");
    }

    private void CancelPluginPreview()
    {
        _pluginPreviewVersion++;
        _pluginPreviewPath = null;
        _pluginTooLargeMessage = null;
        var cts = _pluginPreviewCts;
        _pluginPreviewCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
    }

    private void DisposeLivePluginViews()
    {
        if (_livePluginPagedView != null)
        {
            var pv = _livePluginPagedView;
            _livePluginPagedView = null;
            pv.Dispose();
        }
        var sv = _livePluginSurfaceView;
        var session = _liveSurfaceSession;
        _livePluginSurfaceView = null;
        _liveSurfaceSession = null;
        if (sv != null && !sv.IsMounted && session != null)
            _ = session.DisposeAsync();
    }

    private void LoadPluginPreviewIfNeeded()
    {
        if (!_livePreviewEnabled
            || _nativePreviewState is NativePreviewState.Probing
                or NativePreviewState.Active
                or NativePreviewState.Ready
                or NativePreviewState.TerminalError)
        {
            return;
        }

        if (!IsLocalMaterializedFile(_entry))
        {
            CancelPluginPreview();
            DisposeLivePluginViews();
            return;
        }

        var ext = PreviewFileClassifier.GetExtension(_entry!);
        if (PreviewableImageExtensions.Contains(ext) || TextExtensions.Contains(ext))
        {
            CancelPluginPreview();
            DisposeLivePluginViews();
            return;
        }

        var path = _entry!.FullPath;
        var expanded = !_embedded && _previewExpanded;
        if (string.Equals(_pluginPreviewPath, path, StringComparison.Ordinal) && _pluginPreviewExpanded == expanded)
            return;

        CancelPluginPreview();
        DisposeLivePluginViews();
        _pluginPreviewPath = path;
        _pluginPreviewExpanded = expanded;
        var version = _pluginPreviewVersion;
        var cts = new CancellationTokenSource();
        _pluginPreviewCts = cts;
        var token = cts.Token;
        var entry = _entry;
        _pluginFallbackObserverOverride?.Invoke(entry);
        _ = TryOpenPluginPreviewAsync(entry, path, expanded, version, token);
    }

    private async Task TryOpenPluginPreviewAsync(FileSystemEntry entry, string path, bool expanded, int version, CancellationToken token)
    {
        var registry = global::MacExplorer.App.Services?.GetService<PreviewPluginProviderRegistry>();
        var pluginManager = global::MacExplorer.App.Services?.GetService<PluginManager>();
        if (registry == null || pluginManager == null) return;

        var providers = registry.Match(entry);
        if (providers.Count == 0) return;

        FileInfo? fileInfo;
        try
        {
            fileInfo = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var fi = new FileInfo(path);
                return fi.Exists ? fi : null;
            }, token).ConfigureAwait(false);
        }
        catch { return; }
        if (fileInfo == null) return;

        var scaling = global::MacExplorer.App.DesktopLifetime.MainWindow?.RenderScaling ?? 2.0;
        var measured = _previewSurfaceRef.Current?.GetBoundingClientRect() ?? default;
        var vpW = Math.Max(1, (int)Math.Ceiling(Math.Max(measured.Width > 1f ? measured.Width : 280.0, 240.0) * scaling));
        var vpH = Math.Max(1, (int)Math.Ceiling(Math.Max(measured.Height > 1f ? measured.Height : (expanded ? 480.0 : 180.0), 160.0) * scaling));
        var culture = LocalizationService.Current?.Culture.Name ?? "zh-CN";
        var isDark = ThemeStylesheet.IsDark;

        foreach (var provider in providers)
        {
            if (!IsMounted || token.IsCancellationRequested || version != _pluginPreviewVersion)
                return;

            if (PreviewSessionCoordinator.IsFileTooLargeForPreview(entry, path, provider.MaxFileBytes))
            {
                var msg = LocalizationText.Get("preview.plugin.too_large", provider.MaxFileBytes / (1024 * 1024));
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsMounted || token.IsCancellationRequested || version != _pluginPreviewVersion) return;
                    _pluginTooLargeMessage = msg;
                    Invalidate();
                });
                return;
            }

            // 1. Prefer interactive compact/full A2UI v2 surface when declared.
            if (provider.SupportsSurface && (expanded || provider.SupportsCompactSurface))
            {
                var mode = expanded ? "full" : "compact";
                PluginSession? session = null;
                try
                {
                    var files = new[] { new PluginFile(path) };
                    session = await pluginManager.OpenSurfaceSessionAsync(provider.PluginId, files, token).ConfigureAwait(false);
                    var sessionId = Guid.NewGuid().ToString("N");
                    var inv = new PluginInvocation(sessionId, provider.ProviderId, files, session.WorkDirectory)
                    {
                        Culture = culture
                    };
                    var payload = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    {
                        ["mode"] = JsonSerializer.SerializeToElement(mode, PluginJsonContext.Default.String),
                        ["theme"] = JsonSerializer.SerializeToElement(isDark ? "dark" : "light", PluginJsonContext.Default.String),
                        ["viewportWidthPx"] = JsonSerializer.SerializeToElement(vpW, PluginJsonContext.Default.Int32),
                        ["viewportHeightPx"] = JsonSerializer.SerializeToElement(vpH, PluginJsonContext.Default.Int32),
                        ["scaleFactor"] = JsonSerializer.SerializeToElement(scaling, PluginJsonContext.Default.Double),
                    };
                    var schema = await session.OpenSurfaceV2Async(
                        provider.ProviderId,
                        inv,
                        payload,
                        transientAuthorizedRoots: null,
                        PreviewLimits.PluginOpenTimeout,
                        token).ConfigureAwait(false);

                    var capturedSession = session;
                    session = null;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsMounted || token.IsCancellationRequested || version != _pluginPreviewVersion)
                        {
                            _ = capturedSession.DisposeAsync();
                            return;
                        }
                        DisposeLivePluginViews();
                        _liveSurfaceSession = capturedSession;
                        _livePluginSurfaceView = new AwPluginSurfaceView(capturedSession, inv, schema, ownsSession: true, showHeader: false, token);
                        Invalidate();
                    });
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    if (session != null) await session.DisposeAsync().ConfigureAwait(false);
                    return;
                }
                catch
                {
                    if (session != null) await session.DisposeAsync().ConfigureAwait(false);
                    if (!provider.SupportsImage) continue;
                }
            }

            if (!provider.SupportsImage) continue;

            // 2. Fallback to compact/full stateless WASM paged PNG preview.
            var docKey = AwPreviewDiskCache.ComputeDocumentKey(
                provider.PluginId,
                provider.PluginVersion,
                path,
                fileInfo.Length,
                fileInfo.LastWriteTimeUtc.Ticks);
            var pagedSessionId = Guid.NewGuid().ToString("N");
            var diskCache = AwPreviewDiskCache.Default;

            PluginPreviewOpenResult? openResult = null;
            if (!diskCache.TryGetMetadata(
                    provider.PluginId,
                    docKey,
                    path,
                    PluginJsonContext.Default.PluginPreviewOpenResult,
                    out openResult))
            {
                try
                {
                    openResult = await pluginManager.PreviewPool.RunAsync(provider.PluginId, async (backend, _) =>
                    {
                        var file = backend.StageInput(pagedSessionId, path, provider.MaxFileBytes);
                        var req = new PluginPreviewOpenRequest(
                            pagedSessionId, provider.ProviderId, file, vpW, vpH, scaling, culture);
                        return await backend.OpenAsync(req, PreviewLimits.PluginOpenTimeout, CancellationToken.None)
                            .ConfigureAwait(false);
                    }, token).ConfigureAwait(false);
                    if (openResult.PageCount > 0)
                    {
                        diskCache.PutMetadata(
                            provider.PluginId,
                            docKey,
                            path,
                            openResult,
                            PluginJsonContext.Default.PluginPreviewOpenResult);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch { continue; }
            }

            if (openResult == null || openResult.PageCount <= 0) continue;

            var capturedResult = openResult;
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || token.IsCancellationRequested || version != _pluginPreviewVersion) return;
                DisposeLivePluginViews();
                _livePluginPagedView = new PluginPagedPreviewView(
                    provider,
                    pluginManager.PreviewPool,
                    diskCache,
                    entry,
                    path,
                    fileInfo.Length,
                    fileInfo.LastWriteTimeUtc.Ticks,
                    pagedSessionId,
                    capturedResult,
                    _previewCoordinator,
                    compact: !expanded);
                Invalidate();
            });
            return;
        }
    }

    private void CancelOcr()
    {
        _ocrRequestId++;
        var cts = Interlocked.Exchange(ref _ocrCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        _ocrRunning = false;
        _ocrStatus = null;
    }

    private void LoadEntryDataIfNeeded()
    {
        if (_entry == null)
        {
            CancelEntryLoad();
            _loadedIdentity = null;
            _resolvedImagePreviewPath = null;
            _previewLoading = false;
            return;
        }

        var identity = SelectionIdentity.From(_entry);
        if (_loadedIdentity == identity) return;
        _loadedIdentity = identity;

        CancelEntryLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var token = cts.Token;
        var generation = _selectionGeneration;

        var entry = _entry;
        var entryPath = entry.FullPath;
        var ext = PreviewFileClassifier.GetExtension(entry);
        var isLocalFile = IsLocalMaterializedFile(entry);
        var isImagePreviewCandidate = isLocalFile && PreviewableImageExtensions.Contains(ext);
        var isExifCandidate = isLocalFile && ImageExtensions.Contains(ext);
        var isTextCandidate = isLocalFile && TextExtensions.Contains(ext);
        var canReadTags = !entry.IsVirtual && !IsCloudPlaceholder(entry) && IsLocalPath(entryPath);
        var tagsService = canReadTags ? _tags : null;
        var metadataService = isLocalFile ? _metadata : null;
        var imageExistsProbe = _imageExistsOverride;
        var textLoader = _textSnippetLoaderOverride;

        _resolvedImagePreviewPath = null;
        _previewLoading = isImagePreviewCandidate || isTextCandidate;

        if (!isImagePreviewCandidate && !isTextCandidate && tagsService == null && metadataService == null)
        {
            Interlocked.CompareExchange(ref _loadCts, null, cts);
            cts.Dispose();
            return;
        }

        var task = Task.Run(async () =>
        {
            try
            {
                if (isImagePreviewCandidate && !token.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _fileProbeInvocationCount);
                    var exists = false;
                    try
                    {
                        exists = imageExistsProbe != null
                            ? await imageExistsProbe(entryPath, token).ConfigureAwait(false)
                            : CheckLocalImageFileReady(entryPath, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch
                    {
                        exists = false;
                    }

                    if (!token.IsCancellationRequested)
                    {
                        var resolved = exists ? entryPath : null;
                        PostToUi(() =>
                        {
                            if (!IsSelectionCurrent(generation, identity, token)) return;
                            _resolvedImagePreviewPath = resolved;
                            _previewLoading = false;
                            RequestRender();
                        });
                    }
                }
                else if (isTextCandidate && !token.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _fileProbeInvocationCount);
                    string? snippet = null;
                    try
                    {
                        snippet = textLoader != null
                            ? await textLoader(entryPath, token).ConfigureAwait(false)
                            : await ReadTextSnippetAsync(entryPath, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch
                    {
                        snippet = null;
                    }

                    if (!token.IsCancellationRequested)
                    {
                        PostToUi(() =>
                        {
                            if (!IsSelectionCurrent(generation, identity, token)) return;
                            _textSnippet = snippet;
                            _previewLoading = false;
                            RequestRender();
                        });
                    }
                }

                List<FileTag>? loadedTags = null;
                if (tagsService != null && !token.IsCancellationRequested)
                {
                    try
                    {
                        var list = await tagsService.GetFileTagsAsync(entryPath, token).ConfigureAwait(false);
                        loadedTags = list.ToList();
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch { }
                }

                FileMetadata? loadedMeta = null;
                List<(string Label, string Value, bool IsXmp)>? loadedExif = null;
                if (metadataService != null && !token.IsCancellationRequested)
                {
                    try
                    {
                        var meta = await metadataService.GetMetadataAsync(entryPath).ConfigureAwait(false);
                        if (meta != null)
                        {
                            loadedMeta = meta;
                            if (isExifCandidate && meta.ImageInfo is { } info)
                                loadedExif = ExtractExifRows(info);
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch { }
                }

                if ((loadedTags != null || loadedMeta != null) && !token.IsCancellationRequested)
                {
                    PostToUi(() =>
                    {
                        if (!IsSelectionCurrent(generation, identity, token)) return;
                        if (loadedTags != null)
                            _fileTags = loadedTags;
                        if (loadedMeta != null)
                        {
                            _fileMeta = loadedMeta;
                            if (loadedExif != null)
                                _exifRows = loadedExif;
                        }
                        RequestRender();
                    });
                }
            }
            finally
            {
                Interlocked.CompareExchange(ref _loadCts, null, cts);
                cts.Dispose();
            }
        });
        GC.KeepAlive(task);
    }

    private static bool CheckLocalImageFileReady(string entryPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info = new FileInfo(entryPath);
        return info.Exists && info.Length > 0;
    }

    private static async Task<string?> ReadTextSnippetAsync(string entryPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(entryPath)) return null;
        using var sr = new StreamReader(entryPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buf = new char[2048];
        var read = await sr.ReadBlockAsync(buf.AsMemory(), token).ConfigureAwait(false);
        return read > 0 ? new string(buf, 0, read) : null;
    }

    private void PrepareHash(FileSystemEntry? entry)
    {
        CancelHashLoad();
        if (!CanHash(entry)) return;
        if (!_livePreviewEnabled || entry!.Size > FileHashCalculator.AutomaticByteLimit)
        {
            ShowHashAction(
                HashDisplayState.OnDemand,
                LocalizationText.Get("按需计算"),
                LocalizationText.Get("点击计算 SHA-256；大文件和未激活窗格不会自动读取全部内容。"));
            return;
        }
        BeginHashLoad(entry, automatic: true);
    }

    private void ShowHashAction(HashDisplayState state, string text, string tip)
    {
        _hashState = state;
        _sha256 = null;
        _hashPath = null;
        _hashMessage = text;
        _hashTooltip = tip;
    }

    private void OnHashActionClick()
    {
        if (_entry == null || !CanHash(_entry)) return;
        if (_hashCts != null && _hashState == HashDisplayState.Computing)
        {
            CancelHashLoad();
            ShowHashAction(
                HashDisplayState.Cancelled,
                LocalizationText.Get("已取消"),
                LocalizationText.Get("点击重新计算 SHA-256。"));
            RequestRender();
            return;
        }

        BeginHashLoad(_entry, automatic: false);
        RequestRender();
    }

    private void BeginHashLoad(FileSystemEntry entry, bool automatic)
    {
        CancelHashLoad();
        var request = new CancellationTokenSource();
        _hashCts = request;
        var hashId = ++_hashRequestId;
        var token = request.Token;
        _hashState = HashDisplayState.Computing;
        _hashMessage = LocalizationText.Get("计算中…");
        _hashTooltip = null;
        var generation = _selectionGeneration;
        var identity = SelectionIdentity.From(entry);
        var path = entry.FullPath;
        var byteLimit = automatic ? FileHashCalculator.AutomaticByteLimit : long.MaxValue;
        var calculator = _hashCalculatorOverride;

        var task = LoadHashAsync(path, byteLimit, generation, hashId, identity, request, token, calculator);
        GC.KeepAlive(task);
    }

    private bool IsCurrentHashRequest(long generation, long hashId, SelectionIdentity identity, CancellationToken token)
        => hashId == _hashRequestId && IsSelectionCurrent(generation, identity, token);

    private async Task LoadHashAsync(
        string path,
        long byteLimit,
        long generation,
        long hashId,
        SelectionIdentity identity,
        CancellationTokenSource request,
        CancellationToken token,
        Func<string, CancellationToken, long, Task<string?>>? calculator)
    {
        try
        {
            Interlocked.Increment(ref _hashComputeInvocationCount);
            var hash = await Task.Run(() =>
                calculator != null
                    ? calculator(path, token, byteLimit)
                    : FileHashCalculator.ComputeAsync(path, token, byteLimit)).ConfigureAwait(false);

            if (token.IsCancellationRequested) return;
            PostToUi(() =>
            {
                if (!IsCurrentHashRequest(generation, hashId, identity, token)) return;
                if (hash == null)
                {
                    ShowHashAction(
                        HashDisplayState.OnDemand,
                        LocalizationText.Get("按需计算"),
                        LocalizationText.Get("文件超过自动计算范围，点击计算 SHA-256。"));
                    RequestRender();
                    return;
                }

                _hashState = HashDisplayState.Ready;
                _sha256 = hash;
                _hashPath = path;
                _hashMessage = null;
                _hashTooltip = hash;
                RequestRender();
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            var errorMessage = ex.Message;
            PostToUi(() =>
            {
                if (!IsCurrentHashRequest(generation, hashId, identity, token)) return;
                ShowHashAction(
                    HashDisplayState.Failed,
                    LocalizationText.Get("计算失败"),
                    errorMessage);
                RequestRender();
            });
        }
        finally
        {
            Interlocked.CompareExchange(ref _hashCts, null, request);
            request.Dispose();
        }
    }

    private static List<(string Label, string Value, bool IsXmp)> ExtractExifRows(ImageMetadata info)
    {
        var rows = new List<(string, string, bool)>();
        void Add(string label, string? value, string? fieldName)
        {
            if (!string.IsNullOrWhiteSpace(value))
                rows.Add((LocalizationText.Get(label), value, fieldName != null && info.IsXmpOnly(fieldName)));
        }

        if (info.PixelWidth > 0 && info.PixelHeight > 0)
            rows.Add((LocalizationText.Get("尺寸"), $"{info.PixelWidth} × {info.PixelHeight}", false));
        Add("色彩空间", info.ColorSpace, nameof(ImageMetadata.ColorSpace));
        Add("制造商", info.CameraMake, nameof(ImageMetadata.CameraMake));
        Add("相机", info.CameraModel, nameof(ImageMetadata.CameraModel));
        Add("镜头", info.LensModel, nameof(ImageMetadata.LensModel));
        Add("焦距", info.FocalLength, nameof(ImageMetadata.FocalLength));
        Add("光圈", info.Aperture, nameof(ImageMetadata.Aperture));
        Add("曝光", info.ExposureTime, nameof(ImageMetadata.ExposureTime));
        Add("ISO", info.IsoSpeed, nameof(ImageMetadata.IsoSpeed));
        Add("白平衡", info.WhiteBalance, nameof(ImageMetadata.WhiteBalance));
        Add("闪光灯", info.Flash, nameof(ImageMetadata.Flash));
        Add("曝光程序", info.ExposureProgram, nameof(ImageMetadata.ExposureProgram));
        Add("测光模式", info.MeteringMode, nameof(ImageMetadata.MeteringMode));
        if (info.PhotoTakenDate is { } taken)
            rows.Add((LocalizationText.Get("拍摄日期"), taken.ToString("yyyy-MM-dd HH:mm:ss"), info.IsXmpOnly(nameof(ImageMetadata.PhotoTakenDate))));
        if (info.Latitude != 0 || info.Longitude != 0)
        {
            var culture = LocalizationService.Current?.Culture ?? System.Globalization.CultureInfo.CurrentCulture;
            rows.Add((LocalizationText.Get("纬度"), info.Latitude.ToString("F6", culture), info.IsXmpOnly(nameof(ImageMetadata.Latitude))));
            rows.Add((LocalizationText.Get("经度"), info.Longitude.ToString("F6", culture), info.IsXmpOnly(nameof(ImageMetadata.Longitude))));
            Add("海拔", info.Altitude, nameof(ImageMetadata.Altitude));
        }
        return rows;
    }

    private static Div BuildFieldRow(string label, string value, string? tooltip = null, bool isXmp = false, bool wrapValue = false, bool isFirstRow = false)
    {
        var rowClass = isXmp ? "info-field-row with-trailing" : "info-field-row";
        if (isFirstRow)
            rowClass += " first-row";
        var row = new Div { Class = rowClass };
        row.Children.Add(new Span(label) { Class = "info-field-label" });
        var valSpan = new Span(value) { Class = wrapValue ? "info-field-value wrap" : "info-field-value" };
        valSpan.Attributes["title"] = tooltip ?? value;
        row.Children.Add(valSpan);
        if (isXmp)
        {
            var xmpTip = LocalizationText.Get("仅存在于 XMP 元数据，标准 EXIF 中不含此字段");
            var badge = new Span("XMP") { Class = "info-source-badge" };
            badge.Attributes["title"] = xmpTip;
            row.Children.Add(badge);
        }
        return row;
    }

    private static Div BuildHeaderIconButton(string iconData, string iconColor, string title, Action onClick, string? extraClass = null)
    {
        var btn = new Div
        {
            Class = string.IsNullOrWhiteSpace(extraClass) ? "info-panel-icon" : $"info-panel-icon {extraClass}",
            OnClick = _ => onClick()
        };
        btn.Attributes["title"] = title;
        btn.Attributes["aria-label"] = title;
        btn.Children.Add(FluentIcon.Create(iconData, 12, iconColor));
        return btn;
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var themed = ThemeStylesheet.IsThemedBackdrop;
        var mutedIcon = dark ? "#A4AAB5" : "#59606B";
        var secondaryIcon = dark ? "#B8BEC8" : "#4A505A";
        var expanded = !_embedded && _previewExpanded;
        var radius = expanded ? 14f : 10f;

        var liveHeight = TryMeasurePanelHeight();
        if (liveHeight > 1.0)
            _observedPanelHeight = liveHeight;
        var (previewMinHeight, previewMaxHeight) = ComputeCollapsedPreviewHeightBounds(_observedPanelHeight, _embedded);

        var cardClass = _embedded
            ? "info-panel-card embedded"
            : (expanded ? "info-panel-card expanded" : "info-panel-card");
        var card = new Div { Class = cardClass, Ref = _cardRef };

        var innerStyleParts = new List<string>();
        if (!_embedded && dark)
            innerStyleParts.Add("border:0.5px solid rgba(255,255,255,0.078)");
        if (!_embedded && themed)
            innerStyleParts.Add("background:transparent");
        var inner = new Div
        {
            Class = "info-panel-clip-inner",
            Style = innerStyleParts.Count > 0 ? string.Join(";", innerStyleParts) + ";" : ""
        };
        if (!_embedded && themed)
        {
            var glassRadius = _previewExpanded ? 14f : 10f;
            card.Children.Add(new AwBackdropGlassSurface
            {
                CornerRadius = glassRadius,
                BlurRadius = dark ? 24f : 18f,
                PreferClampedWallpaper = true,
                RimThickness = 0.5f,
                DrawRim = true,
                InlineStyle = "position:relative;z-index:1;flex:1;min-height:0;width:100%;",
                Child = inner
            });
        }
        else
        {
            card.Children.Add(inner);
        }
        // Outer-only shadow rendered strictly outside the rounded card bounds (after content at z-index 2)
        if (!_embedded)
            card.Children.Add(OuterShadowSurface.CreateLayer(ShadowPreset.WorkspacePanelCard, radius, isDarkOverride: dark, zIndex: 2));

        // Header (40px, Padding 0 16px, hidden when embedded in Miller Columns)
        if (!_embedded)
        {
            var hdr = new Div
            {
                Style = "height:40px;min-height:40px;padding:0 16px;display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;"
            };
            hdr.Children.Add(new Span(LocalizationText.Get(expanded ? "文件预览" : "信息"))
            {
                Style = "flex:1;font-size:14px;font-weight:500;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            });
            hdr.Children.Add(BuildHeaderIconButton(
                expanded ? AppIcons.CollapsePreview : AppIcons.ExpandPreview,
                mutedIcon,
                LocalizationText.Get(expanded ? "收起预览" : "展开预览"),
                TogglePreviewExpanded));
            if (_onClose != null)
            {
                hdr.Children.Add(BuildHeaderIconButton(
                    AppIcons.Close,
                    mutedIcon,
                    LocalizationText.Get("ui.569"),
                    _onClose));
            }
            inner.Children.Add(hdr);
        }

        // Pinned preview surface
        var previewClass = _embedded
            ? "info-preview-surface embedded"
            : (expanded ? "info-preview-surface expanded" : "info-preview-surface");
        var previewStyle = expanded
            ? ""
            : string.Create(CultureInfo.InvariantCulture, $"min-height:{previewMinHeight:0.##}px;max-height:{previewMaxHeight:0.##}px;");
        var preview = new Div { Class = previewClass, Style = previewStyle, Ref = _previewSurfaceRef };

        if (_entry == null)
        {
            preview.Children.Add(new Span(LocalizationText.Get("ui.572"))
            {
                Style = "font-size:13px;color:var(--text-muted);"
            });
            inner.Children.Add(preview);
            inner.Children.Add(new Div { Style = "flex:1;" });
            return card;
        }

        // Type-aware preview content (never touches disk synchronously on UI thread)
        var ext = PreviewFileClassifier.GetExtension(_entry);
        var isInactivePanePreview = !_livePreviewEnabled && !_entry.IsDirectory;
        var isImagePreview = !isInactivePanePreview
            && !string.IsNullOrEmpty(_resolvedImagePreviewPath)
            && string.Equals(_resolvedImagePreviewPath, _entry.FullPath, StringComparison.Ordinal);
        var isTextPreview = !isInactivePanePreview && !isImagePreview && !string.IsNullOrEmpty(_textSnippet);
        var isNativePreview = !isInactivePanePreview && !isImagePreview && !isTextPreview
            && _nativePreviewHandle != null
            && _nativePreviewState is NativePreviewState.Active or NativePreviewState.Ready;
        var isLivePluginPreview = !isInactivePanePreview && !isImagePreview && !isTextPreview && !isNativePreview
            && (_livePluginSurfaceView != null || _livePluginPagedView != null);
        var isLoadingPreview = !isInactivePanePreview && !isImagePreview && !isTextPreview && !isNativePreview && !isLivePluginPreview
            && (_previewLoading || _nativePreviewState == NativePreviewState.Probing);
        var isTerminalNativeError = !isInactivePanePreview && !isImagePreview && !isTextPreview && !isNativePreview && !isLivePluginPreview && !isLoadingPreview
            && _nativePreviewState == NativePreviewState.TerminalError
            && !string.IsNullOrEmpty(_nativeTerminalErrorMessage);
        var isFallback = !isInactivePanePreview && !isImagePreview && !isTextPreview && !isNativePreview && !isLivePluginPreview && !isLoadingPreview;
        string? previewBadge = null;

        if (isInactivePanePreview)
        {
            preview.Attributes["data-preview-state"] = "inactive-pane";
            preview.Children.Add(new Span(LocalizationText.Get("激活窗格以加载预览"))
            {
                Style = "font-size:13px;color:var(--text-muted);"
            });
        }
        else if (isImagePreview)
        {
            preview.Attributes["data-preview-state"] = "image";
            var imageStyle = expanded
                ? "max-width:100%;max-height:100%;object-fit:contain;"
                : string.Create(CultureInfo.InvariantCulture, $"max-width:100%;max-height:{previewMaxHeight:0.##}px;object-fit:contain;");
            preview.Children.Add(new Image
            {
                Source = ImageSource.FromFile(_resolvedImagePreviewPath!),
                Style = imageStyle
            });
            if (_imageAnalysis != null)
            {
                var targetPath = _resolvedImagePreviewPath!;
                var label = _ocrStatus ?? LocalizationText.Get("ui.574");
                var copyTextBtn = new Div
                {
                    Class = _ocrRunning ? "info-preview-action disabled" : "info-preview-action",
                    OnClick = _ocrRunning
                        ? null
                        : _ =>
                        {
                            var task = CopyImageTextAsync(targetPath);
                            GC.KeepAlive(task);
                        }
                };
                copyTextBtn.Attributes["title"] = LocalizationText.Get("ui.573");
                copyTextBtn.Children.Add(new Span(label));
                preview.Children.Add(copyTextBtn);
            }
        }
        else if (isLoadingPreview)
        {
            preview.Attributes["data-preview-state"] = "loading";
            preview.Children.Add(new Span(LocalizationText.Get("正在生成预览…"))
            {
                Style = "font-size:13px;color:var(--text-muted);"
            });
        }
        else if (isTextPreview)
        {
            preview.Attributes["data-preview-state"] = "text";
            var textSpan = new Span(_textSnippet!)
            {
                Class = "info-preview-text-content",
                Style = $"font-family:{TextPreviewMonoFontFamily};font-size:12px;line-height:14px;color:var(--text-primary);white-space:pre;display:block;text-align:left;user-select:text;"
            };
            textSpan.Attributes["data-preview-text"] = "true";
            preview.Children.Add(new Div
            {
                Class = "info-preview-text-host",
                Style = "position:absolute;inset:0;padding:32px 12px 12px 12px;overflow:auto;box-sizing:border-box;user-select:text;",
                Children = { textSpan }
            });
            var extLabel = ext.TrimStart('.').ToUpperInvariant();
            previewBadge = extLabel.Length > 0 ? extLabel : "TEXT";
        }
        else if (isNativePreview)
        {
            preview.Attributes["data-preview-state"] = "native";
            var nativeWrap = new Div
            {
                Class = "info-native-preview-host",
                Style = "position:absolute;inset:0;display:flex;flex-direction:column;overflow:hidden;",
                Children = { _nativePreviewHandle!.ViewNode }
            };
            nativeWrap.Attributes["data-native-preview-kind"] = _nativePreviewHandle.Kind.ToString();
            nativeWrap.Attributes["data-native-host-kind"] = _nativePreviewHandle.Request.HostKind.ToString();
            nativeWrap.Attributes["data-native-nav-keys"] = _nativePreviewHandle.Request.NavigationKeysEnabled ? "true" : "false";
            nativeWrap.Attributes["data-native-occluded"] = IsNativePreviewOccluded ? "true" : "false";
            preview.Children.Add(nativeWrap);
        }
        else if (_livePluginSurfaceView != null)
        {
            preview.Attributes["data-preview-state"] = "plugin";
            preview.Children.Add(new Div
            {
                Style = "position:absolute;inset:0;display:flex;flex-direction:column;overflow:hidden;",
                Children = { _livePluginSurfaceView }
            });
        }
        else if (_livePluginPagedView != null)
        {
            preview.Attributes["data-preview-state"] = "plugin";
            preview.Children.Add(new Div
            {
                Style = "position:absolute;inset:0;display:flex;flex-direction:column;overflow:hidden;",
                Children = { _livePluginPagedView }
            });
        }
        else
        {
            preview.Attributes["data-preview-state"] = isTerminalNativeError ? "terminal-error" : "fallback";
            var bmp = _entry.IsDirectory
                ? SvgIconCache.GetFolderIcon(96)
                : SvgIconCache.GetFileIcon(_entry.IconKey, ext, 96);
            if (bmp.NativeBitmap is { } awBmp)
            {
                preview.Children.Add(new Image
                {
                    Source = ImageSource.FromBitmap(awBmp),
                    Width = 96,
                    Height = 96,
                    Style = "width:96px;height:96px;object-fit:contain;"
                });
            }
            if (!isTerminalNativeError && !_entry.IsDirectory && !string.IsNullOrWhiteSpace(_entry.KindText))
                previewBadge = string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase) ? "PDF 首页" : _entry.KindText;
        }

        // Top-left kind badge (Padding 7,3, CornerRadius 6, FontSizeMeta 10px)
        if (!string.IsNullOrWhiteSpace(previewBadge))
        {
            var badge = new Span(previewBadge)
            {
                Style = "position:absolute;top:8px;left:8px;padding:3px 7px;border-radius:6px;background:var(--workspace-preview-badge);color:#FFFFFF;font-size:10px;line-height:14px;max-width:80%;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            };
            preview.Children.Add(badge);
        }
        inner.Children.Add(preview);

        // PreviewFeedback row below PreviewImageArea (matches Views/InfoPanelView.axaml Grid.Row="1")
        if (isFallback && isTerminalNativeError)
        {
            var terminalFeedback = new Div
            {
                Class = "info-preview-terminal-feedback",
                Style = "margin:10px 16px 0 16px;flex-shrink:0;",
                Children =
                {
                    new Span(_nativeTerminalErrorMessage!)
                    {
                        Style = "font-size:12px;color:var(--text-secondary);"
                    }
                }
            };
            terminalFeedback.Attributes["data-terminal-message"] = _nativeTerminalErrorMessage!;
            inner.Children.Add(terminalFeedback);
        }
        else if (isFallback && !string.IsNullOrEmpty(_pluginTooLargeMessage))
        {
            inner.Children.Add(new Div
            {
                Style = "margin:10px 16px 0 16px;flex-shrink:0;",
                Children =
                {
                    new Span(_pluginTooLargeMessage)
                    {
                        Style = "font-size:12px;color:var(--text-secondary);"
                    }
                }
            });
        }
        else if (isFallback && !_entry.IsDirectory && !DistributionChannel.IsAppStore && _onFindPreviewPlugin != null)
        {
            var keyword = PreviewExtensionHelper.ToSearchKeyword(_entry.FullPath);
            if (!string.IsNullOrEmpty(keyword))
            {
                var feedback = new Div
                {
                    Class = "info-preview-unsupported-feedback",
                    Style = "margin:10px 16px 0 16px;display:flex;flex-direction:column;gap:8px;flex-shrink:0;"
                };
                feedback.Attributes["data-fallback-reason"] = "unsupported";
                feedback.Children.Add(new Span("暂不支持此格式的预览")
                {
                    Style = "font-size:12px;color:var(--text-secondary);"
                });
                var feedbackBtns = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;" };
                feedbackBtns.Children.Add(GlobalControls.Button(
                    LocalizationText.Get("preview.plugin.find"),
                    () => _onFindPreviewPlugin(keyword),
                    "secondary",
                    compact: true));
                feedback.Children.Add(feedbackBtns);
                inner.Children.Add(feedback);
            }
        }

        // Expanded mode hides MetadataScrollViewer (matches InfoPanelView.axaml.cs SetPreviewExpanded)
        if (expanded)
            return card;

        // Scrollable details (horizontal margin 8px inside scroll matching InfoPanelView.axaml)
        var scroll = new Div
        {
            Style = "flex:1;overflow-y:auto;padding:0 8px;display:flex;flex-direction:column;"
        };

        // Name & Summary
        var fileName = new Span(_entry.DisplayName)
        {
            Style = "margin-top:16px;font-size:14px;font-weight:600;color:var(--text-primary);word-break:break-word;line-height:17px;"
        };
        fileName.Attributes["title"] = _entry.DisplayName;
        scroll.Children.Add(fileName);

        var summary = $"{_entry.KindText} · {_entry.FormattedSize}";
        scroll.Children.Add(new Span(summary)
        {
            Style = "margin-top:2px;font-size:11px;line-height:15px;color:var(--text-secondary);"
        });

        // Basic metadata section (信息)
        scroll.Children.Add(new Span(LocalizationText.Get("ui.571")) { Class = "info-section-title", Style = "margin-top:12px;" });
        var culture = LocalizationService.Current?.Culture ?? System.Globalization.CultureInfo.CurrentCulture;
        var createdText = FormatDate(_fileMeta?.Created ?? (_entry.Created != default ? _entry.Created : null), culture);
        var modifiedText = FormatDate(_fileMeta?.LastModified ?? (_entry.LastModified != default ? _entry.LastModified : null), culture);
        var accessedText = FormatDate(_fileMeta?.LastAccessed, culture);

        scroll.Children.Add(BuildFieldRow(LocalizationText.Get("ui.444"), createdText, isFirstRow: true));
        scroll.Children.Add(BuildFieldRow(LocalizationText.Get("ui.003"), modifiedText));
        scroll.Children.Add(BuildFieldRow(LocalizationText.Get("ui.575"), _entry.FullPath, tooltip: _entry.FullPath));
        scroll.Children.Add(BuildFieldRow(LocalizationText.Get("ui.013"), _entry.FormattedSize));
        scroll.Children.Add(BuildFieldRow(LocalizationText.Get("ui.025"), _entry.KindText));
        scroll.Children.Add(BuildFieldRow(LocalizationText.Get("ui.576"), accessedText));

        // SHA-256 row (72px, *, Auto — matches Views/InfoPanelView.axaml & InfoPanelView.Hash.cs)
        scroll.Children.Add(BuildHashRow(mutedIcon));

        // EXIF / XMP section (图像与媒体元数据)
        scroll.Children.Add(new Span(LocalizationText.Get("ui.580")) { Class = "info-section-title", Style = "margin-top:16px;" });
        if (_exifRows.Count == 0)
        {
            var noDataSpan = new Span(LocalizationText.Get("ui.581"))
            {
                Class = "info-exif-no-data",
                Style = "font-size:12px;line-height:17px;color:var(--text-muted);"
            };
            noDataSpan.Attributes["data-exif-empty"] = "true";
            scroll.Children.Add(noDataSpan);
        }
        else
        {
            foreach (var (label, value, isXmp) in _exifRows)
                scroll.Children.Add(BuildFieldRow(label, value, tooltip: value, isXmp: isXmp, wrapValue: true));
        }

        // Tags section (标签)
        var tagsSection = new Div { Style = "margin-top:16px;display:flex;flex-direction:column;gap:8px;" };
        tagsSection.Children.Add(new Span(LocalizationText.Get("ui.322")) { Class = "info-section-title", Style = "margin:0;" });

        // System color tags (Apple Finder style: 24px hit target / 14px circle / 6px spacing)
        var dotsRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;" };
        foreach (var (tagName, hex) in FinderTagColors)
        {
            var activeTag = _fileTags.Any(t => string.Equals(t.Name, tagName, StringComparison.OrdinalIgnoreCase));
            var tName = tagName;
            var btn = new Div
            {
                Class = "info-system-tag-btn",
                OnClick = _ =>
                {
                    var task = ToggleTagAsync(tName);
                    GC.KeepAlive(task);
                }
            };
            btn.Attributes["title"] = tagName;
            btn.Attributes["aria-label"] = $"切换{tagName}标签";
            var dot = new Div
            {
                Class = "info-color-dot",
                Style = $"background:{hex};"
            };
            if (activeTag)
                dot.Children.Add(FluentIcon.Create(AppIcons.Checkmark, 9, "#FFFFFF"));
            btn.Children.Add(dot);
            dotsRow.Children.Add(btn);
        }
        tagsSection.Children.Add(dotsRow);

        // Custom tags
        var customTags = _fileTags
            .Where(t => !FinderTagColors.Any(c => string.Equals(c.Name, t.Name, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (customTags.Count > 0)
        {
            var wrap = new Div { Style = "display:flex;flex-direction:row;flex-wrap:wrap;" };
            foreach (var tag in customTags)
            {
                var tName = tag.Name;
                var chip = new Div { Class = "info-tag-chip" };
                chip.Attributes["title"] = tName;
                chip.Children.Add(new Span(tName)
                {
                    Style = "max-width:200px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                var rm = new Div
                {
                    Class = "info-tag-remove",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        var task = ToggleTagAsync(tName);
                        GC.KeepAlive(task);
                    }
                };
                rm.Attributes["title"] = $"移除标签“{tName}”";
                rm.Children.Add(FluentIcon.Create(AppIcons.Close, 10, secondaryIcon));
                chip.Children.Add(rm);
                wrap.Children.Add(chip);
            }
            tagsSection.Children.Add(wrap);
        }

        // Add tag input
        var tagInputWrap = new Div { Class = "info-tag-input-wrap" };
        tagInputWrap.Children.Add(new global::AwAUI.UI.Input
        {
            Class = "search-input",
            Placeholder = LocalizationText.Get("ui.582"),
            Value = _newTagText,
            Style = "font-size:13px;",
            OnInput = e => _newTagText = e.Value ?? "",
            OnSubmit = _ =>
            {
                var trimmed = _newTagText.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    _newTagText = "";
                    var task = AddTagAsync(trimmed);
                    GC.KeepAlive(task);
                }
            }
        });
        tagsSection.Children.Add(tagInputWrap);
        scroll.Children.Add(tagsSection);

        // Quick Actions (divider + section)
        scroll.Children.Add(new Div { Style = "height:1px;background:var(--workspace-divider);margin:16px 0 12px 0;" });
        var actionsSection = new Div { Style = "display:flex;flex-direction:column;gap:8px;margin-bottom:14px;" };
        actionsSection.Children.Add(new Span(LocalizationText.Get("ui.583")) { Class = "info-section-title", Style = "margin:0;" });

        var copyAction = new Div
        {
            Class = "info-quick-action",
            OnClick = _ =>
            {
                var task = CopyTextAsync(_entry.FullPath, "已复制路径");
                GC.KeepAlive(task);
            }
        };
        copyAction.Children.Add(FluentIcon.Create(AppIcons.CopyPath, 16, secondaryIcon));
        copyAction.Children.Add(new Span(LocalizationText.Get("ui.355")));
        actionsSection.Children.Add(copyAction);

        var termAction = new Div
        {
            Class = "info-quick-action",
            OnClick = _ =>
            {
                var dir = _entry.IsDirectory ? _entry.FullPath : (Path.GetDirectoryName(_entry.FullPath) ?? "/");
                if (_launcher != null)
                {
                    var task = _launcher.OpenInTerminalAsync(dir);
                    GC.KeepAlive(task);
                }
            }
        };
        termAction.Children.Add(FluentIcon.Create(AppIcons.Terminal, 16, secondaryIcon));
        termAction.Children.Add(new Span(LocalizationText.Get("ui.584")));
        actionsSection.Children.Add(termAction);

        var zipAction = new Div
        {
            Class = "info-quick-action",
            OnClick = _ =>
            {
                var task = CompressEntryAsync(_entry.FullPath, _entry.IsDirectory);
                GC.KeepAlive(task);
            }
        };
        zipAction.Children.Add(FluentIcon.Create(AppIcons.Compress, 16, secondaryIcon));
        zipAction.Children.Add(new Span(LocalizationText.Get("ui.354")));
        actionsSection.Children.Add(zipAction);

        scroll.Children.Add(actionsSection);
        inner.Children.Add(AppScrollArea.Wrap(scroll, key: "info-panel-scroll"));
        return card;
    }

    private Div BuildHashRow(string mutedIcon)
    {
        if (_hashState == HashDisplayState.Ready && !string.IsNullOrEmpty(_sha256))
        {
            var row = new Div { Class = "info-field-row with-trailing hash-row hash-ready" };
            row.Children.Add(new Span("SHA-256") { Class = "info-field-label" });
            var hashVal = new Span(_sha256) { Class = "info-field-value info-hash-value" };
            hashVal.Attributes["title"] = _sha256;
            row.Children.Add(hashVal);
            row.Children.Add(BuildHeaderIconButton(
                AppIcons.Copy,
                mutedIcon,
                LocalizationText.Get("ui.579"),
                () =>
                {
                    var task = CopyCurrentHashAsync();
                    GC.KeepAlive(task);
                },
                extraClass: "info-hash-copy"));
            return row;
        }

        if (_hashState == HashDisplayState.Computing)
        {
            var row = new Div { Class = "info-field-row with-trailing hash-row" };
            row.Children.Add(new Span("SHA-256") { Class = "info-field-label" });
            row.Children.Add(new Span(_hashMessage ?? LocalizationText.Get("计算中…")) { Class = "info-field-value hash-status" });
            var cancelBtn = new Div
            {
                Class = "info-hash-btn",
                OnClick = _ => OnHashActionClick()
            };
            var cancelLabel = LocalizationText.Get("取消");
            cancelBtn.Attributes["title"] = cancelLabel;
            cancelBtn.Attributes["aria-label"] = cancelLabel;
            cancelBtn.Children.Add(new Span(cancelLabel));
            row.Children.Add(cancelBtn);
            return row;
        }

        if (_hashState is HashDisplayState.OnDemand or HashDisplayState.Cancelled or HashDisplayState.Failed)
        {
            var row = new Div { Class = "info-field-row with-trailing hash-row" };
            row.Children.Add(new Span("SHA-256") { Class = "info-field-label" });
            var statusVal = new Span(_hashMessage ?? LocalizationText.Get("按需计算")) { Class = "info-field-value hash-status" };
            if (!string.IsNullOrEmpty(_hashTooltip))
                statusVal.Attributes["title"] = _hashTooltip;
            row.Children.Add(statusVal);
            var computeBtn = new Div
            {
                Class = "info-hash-btn",
                OnClick = _ => OnHashActionClick()
            };
            var computeTip = LocalizationText.Get("ui.578");
            computeBtn.Attributes["title"] = computeTip;
            computeBtn.Attributes["aria-label"] = computeTip;
            computeBtn.Children.Add(new Span(LocalizationText.Get("ui.577")));
            row.Children.Add(computeBtn);
            return row;
        }

        var emptyRow = new Div { Class = "info-field-row" };
        emptyRow.Children.Add(new Span("SHA-256") { Class = "info-field-label" });
        emptyRow.Children.Add(new Span("—") { Class = "info-field-value" });
        return emptyRow;
    }

    private async Task CopyImageTextAsync(string filePath)
    {
        if (_imageAnalysis == null || _ocrRunning || _entry == null || !IsLocalMaterializedFile(_entry)) return;
        CancelOcr();
        var cts = new CancellationTokenSource();
        _ocrCts = cts;
        var ocrId = ++_ocrRequestId;
        var token = cts.Token;
        var generation = _selectionGeneration;
        var identity = SelectionIdentity.From(_entry);
        _ocrRunning = true;
        _ocrStatus = "正在识别…";
        RequestRender();

        try
        {
            string? nextStatus;
            try
            {
                var result = await _imageAnalysis.AnalyzeImageAsync(filePath, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                var text = string.Join(Environment.NewLine,
                    result.RecognizedTexts
                        .Select(item => item.Text.Trim())
                        .Where(item => !string.IsNullOrWhiteSpace(item)));
                if (string.IsNullOrWhiteSpace(text))
                {
                    nextStatus = "未识别到文字";
                }
                else if (_clipboard == null)
                {
                    nextStatus = "无法访问剪贴板";
                }
                else
                {
                    await _clipboard.CopyTextAsync(text).ConfigureAwait(false);
                    nextStatus = $"已复制 {result.RecognizedTexts.Count} 行";
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                nextStatus = "识别失败";
            }

            PostToUi(() =>
            {
                if (ocrId == _ocrRequestId && IsSelectionCurrent(generation, identity, token))
                {
                    _ocrStatus = nextStatus;
                    RequestRender();
                }
            });

            try
            {
                await Task.Delay(1600, token).ConfigureAwait(false);
                PostToUi(() =>
                {
                    if (ocrId == _ocrRequestId && IsSelectionCurrent(generation, identity, token))
                    {
                        _ocrRunning = false;
                        _ocrStatus = null;
                        RequestRender();
                    }
                });
            }
            catch (OperationCanceledException) { }
        }
        finally
        {
            Interlocked.CompareExchange(ref _ocrCts, null, cts);
            cts.Dispose();
        }
    }

    private async Task CopyCurrentHashAsync()
    {
        if (_entry == null || string.IsNullOrEmpty(_sha256) || !string.Equals(_entry.FullPath, _hashPath, StringComparison.Ordinal))
            return;
        var hash = _sha256;
        var writer = _clipboardWriteOverride;
        var clipboard = writer == null ? (_clipboard ?? global::MacExplorer.App.Services?.GetService<IClipboardService>()) : null;
        if (writer == null && clipboard == null) return;
        try
        {
            if (writer != null)
                await writer(hash).ConfigureAwait(false);
            else
                await clipboard!.CopyTextAsync(hash).ConfigureAwait(false);
            ShowToastSafe(LocalizationText.Get("SHA-256 已复制"), "success", 1500);
        }
        catch (Exception ex)
        {
            ShowToastSafe(LocalizationText.Get("复制哈希失败：") + ex.Message, "error");
        }
    }

    private async Task CopyTextAsync(string text, string toastMessage)
    {
        try
        {
            if (_clipboardWriteOverride != null)
                await _clipboardWriteOverride(text).ConfigureAwait(false);
            else
            {
                var clipboard = _clipboard ?? global::MacExplorer.App.Services?.GetService<IClipboardService>();
                if (clipboard != null)
                    await clipboard.CopyTextAsync(text).ConfigureAwait(false);
            }
            ShowToastSafe(toastMessage, "success", 1500);
        }
        catch (Exception ex)
        {
            ShowToastSafe($"复制失败：{ex.Message}", "error");
        }
    }

    private static void ShowToastSafe(string message, string variant, int durationMs = 2500)
    {
        try { ToastManager.Show(message, variant, durationMs); }
        catch { }
    }

    private async Task ToggleTagAsync(string tagName)
    {
        if (_entry == null || _tags == null || _entry.IsVirtual || IsCloudPlaceholder(_entry) || !IsLocalPath(_entry.FullPath))
            return;
        var targetPath = _entry.FullPath;
        var generation = _selectionGeneration;
        var identity = SelectionIdentity.From(_entry);
        try
        {
            var names = _fileTags.Select(t => t.Name).ToList();
            var idx = names.FindIndex(n => string.Equals(n, tagName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) names.RemoveAt(idx);
            else names.Add(tagName);
            await _tags.ReplaceFileTagsAsync(targetPath, names).ConfigureAwait(false);
            var updated = (await _tags.GetFileTagsAsync(targetPath).ConfigureAwait(false)).ToList();
            PostToUi(() =>
            {
                if (!IsSelectionCurrent(generation, identity, CancellationToken.None)) return;
                _fileTags = updated;
                RequestRender();
            });
        }
        catch (Exception ex)
        {
            ShowToastSafe($"更新标签失败：{ex.Message}", "error");
        }
    }

    private async Task AddTagAsync(string tagName)
    {
        if (_entry == null || _tags == null || _entry.IsVirtual || IsCloudPlaceholder(_entry) || !IsLocalPath(_entry.FullPath))
            return;
        var targetPath = _entry.FullPath;
        var generation = _selectionGeneration;
        var identity = SelectionIdentity.From(_entry);
        try
        {
            var names = _fileTags.Select(t => t.Name).ToList();
            if (!names.Any(n => string.Equals(n, tagName, StringComparison.OrdinalIgnoreCase)))
            {
                names.Add(tagName);
                await _tags.ReplaceFileTagsAsync(targetPath, names).ConfigureAwait(false);
            }
            var updated = (await _tags.GetFileTagsAsync(targetPath).ConfigureAwait(false)).ToList();
            PostToUi(() =>
            {
                if (!IsSelectionCurrent(generation, identity, CancellationToken.None)) return;
                _fileTags = updated;
                RequestRender();
            });
        }
        catch (Exception ex)
        {
            ShowToastSafe($"添加标签失败：{ex.Message}", "error");
        }
    }

    private async Task CompressEntryAsync(string path, bool isDirectory)
    {
        if (_archive == null)
        {
            ShowToastSafe("压缩服务不可用", "warning");
            return;
        }
        try
        {
            var outDir = Path.GetDirectoryName(path) ?? "/";
            var baseName = isDirectory ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
            var options = new CompressOptions
            {
                Format = ArchiveFormat.Zip,
                Level = CompressionLevel.Standard,
                ArchiveName = string.IsNullOrWhiteSpace(baseName) ? "Archive" : baseName,
                OutputDirectory = outDir,
                SourcePaths = [path]
            };
            var output = await _archive.CompressAsync(options).ConfigureAwait(false);
            ShowToastSafe($"已创建 {Path.GetFileName(output)}", "success");
        }
        catch (Exception ex)
        {
            ShowToastSafe($"压缩失败：{ex.Message}", "error");
        }
    }

    private static string FormatDate(DateTime? dt, System.Globalization.CultureInfo culture) =>
        dt is { Year: > 1900 } value
            ? (value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value).ToString("g", culture)
            : "—";
}
