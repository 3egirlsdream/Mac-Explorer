using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Services.Preview;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Markdown;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Preview;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Full-window Spacebar Quick Preview overlay with 1:1 parity to Avalonia SuperPreviewView:
/// - 3-column PreviewHeader with Back/Title/Breadcrumb, centered liquid-glass PreviewActionBar, and Close
/// - Floating translucent preview-step-* chevrons for non-native previews; bar step buttons for native previews
/// - Native macOS PDFKit (PDFView), Quick Look (QLPreviewView for Office/iWork/RTF/3D + panel trigger), AVKit (AVPlayerView)
/// - Full image decoding via AwPreviewImageLoader (RAW/LibRaw, SVG/Svg.Skia, HEIC/PSD/ICNS/TIFF, .emmx/.kra/.ora, EXIF rasters)
///   with 90° CW/CCW rotation, fit/zoom, transparency checkerboard, dimensions meta, and Copy Image
/// - Text/Code preview with encoding detection (UTF-8/UTF-16 BOM), line numbers, truncation notice, and Copy Text
/// - Diff/Patch viewer via AwCoreDialogs.BuildDiffViewer, Markdown via AwA.Arc.Markdown, MindMap via MindMapReader
/// - Hierarchical expandable Directory &amp; Archive tree preview (all IArchiveService formats + .zip fallback + encrypted archives)
/// - Live WASM preview plugin pipeline (PreviewPluginProviderRegistry + AwPluginSurfaceView + PluginPagedPreviewView + AwPreviewDiskCache)
/// - Finder Tag popover inside header action bar + Find Preview Plugin CTA for unsupported extensions
/// </summary>
public sealed class SuperPreviewView : global::AwAUI.UI.Component
{
    private const float DefaultSplitWidth = 240f;
    private const float MinSplitWidth = 160f;
    private const float MaxSplitWidth = 420f;
    private const int MaxSplitItems = 400;
    private const int MaxTextPreviewChars = 48_000;
    private const int MaxDiffPreviewChars = 120_000;
    private const int MaxMarkdownPreviewChars = 250_000;

    /// <summary>
    /// Optional hook for preview plugins (`contributions.previews`) to supply static paged PNG previews.
    /// </summary>
    public static Func<FileSystemEntry, (string? Title, IReadOnlyList<(int Page, byte[]? PngBytes, string? Error)> Pages)?>? PluginPreviewProvider { get; set; }

    public bool CanStepPrev { get; set; } = true;
    public bool CanStepNext { get; set; } = true;
    public string? StandaloneCounterText { get; set; }

    internal static IReadOnlyList<FileSystemEntry> GetStandalonePreviewOrder(
        IReadOnlyList<FileSystemEntry> entries, IArchiveService? archiveService)
        => entries.Where(file => !file.IsFolder
            && (file.IsDirectory || file.IsVirtual || !(archiveService?.IsArchiveFile(file.Name)
                 ?? ArchiveFormats.IsArchive(file.Name)))
            && !ArchivePathHelper.IsArchivePath(file.FullPath)).ToArray();

    private PreviewNode? AdjacentTreeFile(int direction)
    {
        if (_selectedNode == null) return null;
        var index = _visibleNodes.IndexOf(_selectedNode);
        if (index < 0) return null;
        for (var i = index + direction; i >= 0 && i < _visibleNodes.Count; i += direction)
            if (!_visibleNodes[i].Entry.IsFolder) return _visibleNodes[i];
        return null;
    }

    private bool CanPreviewStep(int direction)
        => _selectedNode != null ? AdjacentTreeFile(direction) != null
            : _onStep != null && (direction < 0 ? CanStepPrev : CanStepNext);

    private void PreviewStep(int direction)
    {
        if (_selectedNode != null)
        {
            if (AdjacentTreeFile(direction) is { } next) SelectTreeNode(next);
        }
        else if (CanPreviewStep(direction))
            _onStep?.Invoke(direction);
    }
    public Action<string, bool>? OnOpenEntry { get; set; }
    public Action<FileSystemEntry>? OnDeleteEntry { get; set; }
    public Action<FileSystemEntry, Action>? ExtractToNamedFolder { get; set; }
    public Func<Task<string?>>? PasswordPrompt { get; set; }
    public bool IsOccluded { get; set; }
    public FileSystemEntry CurrentEntry => _entry;
    private bool IsNativePreviewOccluded => (_isCompactPreview ? IsOccluded : _showTagPopup) || AwModalHost.HasOpenModal;

    internal void MountForTests() => OnMount();
    internal void UnmountForTests() => OnUnmount();
    internal Node BuildForTests() => Build();
    internal string? SelectedExtractedPathForTests => _selectedExtractedPath;
    internal int TrackedTemporaryFileCountForTests => _temporaryFiles.Count;
    internal bool SelectVisibleEntryForTests(string fullPath)
    {
        var node = _visibleNodes.FirstOrDefault(n =>
            string.Equals(n.Entry.FullPath, fullPath, StringComparison.Ordinal));
        if (node == null) return false;
        SelectTreeNode(node);
        return true;
    }
    internal bool VisibleEntryExistsForTests(string fullPath)
        => _visibleNodes.Any(n => string.Equals(n.Entry.FullPath, fullPath, StringComparison.Ordinal));
    internal bool ToggleVisibleEntryForTests(string fullPath)
    {
        var node = _visibleNodes.FirstOrDefault(n =>
            string.Equals(n.Entry.FullPath, fullPath, StringComparison.Ordinal));
        if (node == null) return false;
        ToggleNodeExpansion(node);
        return true;
    }
    internal bool SelectVisibleEntryNamedForTests(string name)
    {
        var node = _visibleNodes.FirstOrDefault(n =>
            string.Equals(n.Entry.Name, name, StringComparison.Ordinal));
        if (node == null) return false;
        SelectTreeNode(node);
        return true;
    }

    private readonly FileSystemEntry _entry;
    private Action _onClose;
    private readonly Action<int>? _onStep;
    private Action<string>? _onFindPreviewPlugin;
    private readonly bool _isCompactPreview;
    private readonly IFileService? _fileService;
    private readonly IArchiveService? _archiveService;
    private readonly IThumbnailService? _thumbnailService;
    private readonly IFileTagService? _tagService;
    private readonly ISettingsService? _settingsService;
    private readonly FileDragService.DoubleClickTracker _splitDoubleClick = new();
    private readonly PreviewSessionCoordinator _previewCoordinator = new();
    private readonly Dictionary<string, string> _archivePasswords = new(StringComparer.Ordinal);
    private readonly List<OwnedTemporaryFile> _temporaryFiles = [];
    private readonly object _temporaryFilesGate = new();
    private CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _nodeExtractionCts;
    private bool _cleanupClosed;

    // View & interaction state
    private int _rotationDegrees;
    private bool _zoomed;
    private bool? _checkerboardOverride;
    private int _hoveredStep; // -1 prev, 0 none, 1 next
    private bool _mounted;

    // Async preview state for active item (either _entry or _selectedNode)
    private int _previewVersion;
    private string? _activePreviewKey;
    private CancellationTokenSource? _previewCts;
    private global::Avalonia.Media.Imaging.Bitmap? _loadedBitmap;
    private bool _imageLoadAttempted;
    private bool _videoReady;
    private bool _videoFailed;
    private bool _inlineQuickLookForAudio;
    private bool _documentFailed;
    private int _documentLoadResult = -1;
    private string? _loadedPreviewText;
    private bool _forceTextForMindMap;
    private AwDocumentPreviewHost? _activeDocHost;

    // Live WASM plugin preview state
    private bool _pluginProbeDone;
    private PluginPagedPreviewView? _livePluginPagedView;
    private AwPluginSurfaceView? _livePluginSurfaceView;
    private PluginSession? _liveSurfaceSession;
    private readonly Ref<Element> _pluginHostRef = new();
    private Action<bool>? _themeChangedHandler;

    // Tags popover state
    private bool _showTagPopup;
    private List<FileTag> _activeTags = [];
    private List<FileTag> _allTags = [];
    private CancellationTokenSource? _tagCts;

    // Hierarchical tree preview state (directories & archives)
    private sealed class PreviewNode(FileSystemEntry entry, PreviewNode? parent, bool isArchive, long compressedSize = 0, bool isZipFallback = false)
    {
        public FileSystemEntry Entry { get; } = entry;
        public PreviewNode? Parent { get; } = parent;
        public bool IsArchive { get; } = isArchive;
        public long CompressedSize { get; } = compressedSize;
        public bool IsZipFallback { get; } = isZipFallback;
        public bool? HasChildren { get; set; }
        public bool ProbeQueued { get; set; }
        public bool CanExpand
        {
            get
            {
                if (IsArchive) return true;
                if (!Entry.IsDirectory || Entry.IsSymbolicLink || Entry.IsVirtual || Entry.IsApplication || Entry.IconKey == "app-bundle")
                    return false;
                if (Children != null) return Children.Count > 0;
                if (HasChildren.HasValue) return HasChildren.Value;
                return ArchivePathHelper.IsArchivePath(Entry.FullPath)
                       || Entry.FullPath.StartsWith("/Volumes/", StringComparison.Ordinal);
            }
        }
        public List<PreviewNode>? Children { get; set; }
        public bool IsLoading { get; set; }
        public bool IsExpanded { get; set; }
        public string? Error { get; set; }
        public OwnedTemporaryFile? TemporaryArchive { get; set; }
        public OwnedTemporaryFile? ExtractedTempFile { get; set; }
        public CancellationTokenSource? Load;

        public string DisplayPath => ArchivePathHelper.IsArchivePath(Entry.FullPath)
            ? $"{ArchivePathHelper.Parse(Entry.FullPath).archivePath}!/{ArchivePathHelper.Parse(Entry.FullPath).internalPath.TrimEnd('/')}"
            : Entry.FullPath;

        public string RevealPath => ArchivePathHelper.IsArchivePath(Entry.FullPath)
            ? Parent?.RevealPath ?? ArchivePathHelper.Parse(Entry.FullPath).archivePath
            : Entry.FullPath;
    }

    private readonly record struct OwnedTemporaryFile(
        string Path,
        IArchiveService? Owner,
        string? SelfOwnedRoot);

    private float _splitWidth = DefaultSplitWidth;
    private bool _resizingSplit;
    private long? _resizePointerId;
    private float _resizeStartX;
    private float _resizeStartWidth;
    private PreviewNode? _rootNode;
    private PreviewNode? _selectedNode;
    private readonly List<PreviewNode> _visibleNodes = [];
    private string? _selectedExtractedPath;

    public SuperPreviewView(
        FileSystemEntry entry,
        Action onClose,
        Action<int>? onStep = null,
        Action<string>? onFindPreviewPlugin = null,
        bool isCompactPreview = false)
    {
        _entry = entry;
        _onClose = onClose;
        _onStep = onStep;
        _onFindPreviewPlugin = onFindPreviewPlugin;
        _isCompactPreview = isCompactPreview;
        _fileService = App.Services?.GetService<IFileService>();
        _archiveService = App.Services?.GetService<IArchiveService>();
        _thumbnailService = App.Services?.GetService<IThumbnailService>();
        _tagService = App.Services?.GetService<IFileTagService>();
        _settingsService = App.Services?.GetService<ISettingsService>();
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is SuperPreviewView next
           && _isCompactPreview
           && next._isCompactPreview
           && string.Equals(_entry.FullPath, next._entry.FullPath, StringComparison.Ordinal);

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
        => other is SuperPreviewView next
           && _isCompactPreview == next._isCompactPreview
           && string.Equals(_entry.FullPath, next._entry.FullPath, StringComparison.Ordinal)
           && IsOccluded == next.IsOccluded;

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not SuperPreviewView next) return;
        _onClose = next._onClose;
        _onFindPreviewPlugin = next._onFindPreviewPlugin;
        var occlusionChanged = IsOccluded != next.IsOccluded;
        IsOccluded = next.IsOccluded;
        if (occlusionChanged && IsMounted)
            Invalidate();
    }

    protected override void OnMount()
    {
        base.OnMount();
        if (_cleanupClosed)
        {
            _cleanupClosed = false;
            _lifetimeCts = new CancellationTokenSource();
        }
        _mounted = true;
        _themeChangedHandler = _isDark =>
        {
            if (!_mounted) return;
            if (_livePluginSurfaceView != null && !ActiveEntry.IsDirectory)
            {
                CancelPreviewAsync();
                _pluginProbeDone = false;
                var cts = new CancellationTokenSource();
                _previewCts = cts;
                var target = ActiveEntry;
                var localPath = GetLocalPath(target.FullPath);
                if (!string.IsNullOrEmpty(localPath))
                    _ = TryOpenPluginPreviewAsync(target, localPath, _previewVersion, cts.Token);
            }
            Invalidate();
        };
        ThemeStylesheet.Changed += _themeChangedHandler;
#if WINDOWS
        AwModalHost.Changed += OnShellPreviewModalChanged;
#endif
        _previewCoordinator.SetHostActive(true);

        var target = ActiveEntry;
        if (!_isCompactPreview && IsBrowseRoot(_entry) && _rootNode != null)
        {
            if (_rootNode.Children == null && !_rootNode.IsLoading)
                _ = ExpandNodeAsync(_rootNode);
            else if (_selectedNode is { Entry.IsDirectory: false, IsArchive: false } initialLeaf)
            {
                if (ArchivePathHelper.IsArchivePath(initialLeaf.Entry.FullPath))
                    _ = ExtractAndPreviewNodeAsync(initialLeaf);
                else
                    KickoffAsyncPreviewLoad(initialLeaf.Entry, GetLocalPath(initialLeaf.Entry.FullPath));
            }
        }
        else if (!target.IsDirectory)
        {
            KickoffAsyncPreviewLoad(target, GetLocalPath(target.FullPath));
        }

        if (_isCompactPreview)
            return;

        _ = LoadTagsAsync(_entry);

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            foreach (var el in GetRootElements())
            {
                if (!HasFocusedTextInput(el) && !el.IsFocused)
                {
                    el.Focus();
                    break;
                }
            }
        }, DispatcherPriority.Loaded);
    }

    protected override void OnUnmount()
    {
        _mounted = false;
        _lifetimeCts.Cancel();
        _cleanupClosed = true;
        CancelNodeExtraction();
#if WINDOWS
        AwModalHost.Changed -= OnShellPreviewModalChanged;
#endif
        if (_themeChangedHandler != null)
        {
            ThemeStylesheet.Changed -= _themeChangedHandler;
            _themeChangedHandler = null;
        }
        CancelPreviewAsync();
        CancelTagsAsync();
        DisposeLivePluginViews();
        DisposeLoadedBitmap();
        _activeDocHost = null;
        _archivePasswords.Clear();
        base.OnUnmount();
        _previewCoordinator.NotifyPreviewClosed();
        CleanupTemporaryFiles();
    }

    private FileSystemEntry ActiveEntry => _selectedNode?.Entry ?? _entry;

    private bool IsBrowseRoot(FileSystemEntry entry)
    {
        if (entry.IsDirectory && !entry.IsVirtual && Directory.Exists(entry.FullPath))
            return true;
        if (!entry.IsDirectory && !entry.IsVirtual && IsArchiveFile(entry.FullPath) && File.Exists(entry.FullPath))
            return true;
        return ArchivePathHelper.IsArchivePath(entry.FullPath);
    }

    private bool IsArchiveFile(string path)
        => (_archiveService?.IsArchiveFile(path) == true)
           || string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase);

    private static bool HasFocusedTextInput(Element el)
    {
        if (el is InputElement ie && ie.IsFocused) return true;
        foreach (var child in el.Children)
            if (HasFocusedTextInput(child)) return true;
        return false;
    }

    private void EndSplitResize(PointerEvent e)
    {
        if (_resizePointerId.HasValue)
        {
            e.CurrentTarget?.ReleasePointerCapture(_resizePointerId.Value);
            _resizePointerId = null;
        }
        if (_resizingSplit)
        {
            _resizingSplit = false;
            Invalidate();
        }
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var browse = !_isCompactPreview && IsBrowseRoot(_entry);
        if (browse && _rootNode == null)
            InitializeRootTree();

        var activeEntry = ActiveEntry;
        var activePath = _selectedExtractedPath ?? activeEntry.FullPath;
        var ext = PreviewFileClassifier.GetExtension(activeEntry);
        var isImage = !activeEntry.IsDirectory && !IsArchiveFile(activeEntry.Name) && IsImageFormat(activeEntry, ext);
        var isPdf = !activeEntry.IsDirectory && PreviewFileClassifier.IsPdf(ext) && File.Exists(activePath) && (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        var isOfficeOrQl = !activeEntry.IsDirectory && !_documentFailed
                           && IsOfficeOrQuickLookFormat(ext) && File.Exists(activePath) && OperatingSystem.IsMacOS();
#if WINDOWS
        isOfficeOrQl = CanUseWindowsShell(activeEntry, activePath, ext);
#endif
        var isVideo = !activeEntry.IsDirectory && PreviewFileClassifier.IsVideo(activeEntry) && File.Exists(activePath);
        var isAudio = !activeEntry.IsDirectory && PreviewFileClassifier.IsAudio(activeEntry) && File.Exists(activePath);

        if (_isCompactPreview)
        {
            return new Div
            {
                Style = "flex:1;min-width:0;min-height:0;width:100%;height:100%;display:flex;flex-direction:column;overflow:hidden;",
                Children = { BuildSingleEntryPreview(dark, activeEntry, activePath, ext, isImage, isPdf, isOfficeOrQl, isVideo, isAudio, hasStepChevrons: false) }
            };
        }

        var isNativePreview = (isPdf && !_documentFailed) || isOfficeOrQl || (isVideo && _videoReady) || (isAudio && _inlineQuickLookForAudio);
        var hasStepChevrons = !isNativePreview && (CanPreviewStep(-1) || CanPreviewStep(1));

        var overlay = new Div
        {
            TabIndex = 0,
            Class = "modal-overlay",
            Style = "outline:none;",
            OnClick = _ =>
            {
                if (_showTagPopup)
                {
                    _showTagPopup = false;
                    Invalidate();
                    return;
                }
                _onClose();
            },
            OnKeyDown = HandleOverlayKeyDown
        };

        var card = new Div
        {
            Class = "dialog-card",
            Style = "position:relative;width:84%;max-width:96%;height:88%;max-height:92%;min-width:0;min-height:0;display:flex;flex-direction:column;overflow:hidden;",
            OnClick = e =>
            {
                e.StopPropagation();
                if (_showTagPopup)
                {
                    _showTagPopup = false;
                    Invalidate();
                }
            },
            OnPointerMove = e =>
            {
                if (!_resizingSplit) return;
                var delta = e.Position.X - _resizeStartX;
                _splitWidth = Math.Clamp(_resizeStartWidth + delta, MinSplitWidth, MaxSplitWidth);
                Invalidate();
            },
            OnPointerUp = EndSplitResize,
            OnPointerCancel = EndSplitResize
        };

        // 3-column PreviewHeader (1fr / auto / 1fr)
        var hdr = new Div
        {
            Style = "position:relative;height:48px;min-height:48px;display:flex;flex-direction:row;align-items:center;gap:10px;padding:0 12px 0 16px;border-bottom:1px solid var(--dialog-divider);flex-shrink:0;z-index:20;"
        };

        // Left wing: Back button (when nested) + Title + Breadcrumb/Subtitle
        var leftWing = new Div
        {
            Style = "flex:1;min-width:0;display:flex;flex-direction:row;align-items:center;gap:6px;overflow:hidden;"
        };
        if (_selectedNode?.Parent != null)
        {
            leftWing.Children.Add(GlobalControls.Button(null, () =>
            {
                if (_selectedNode?.Parent is { } parent)
                    SelectTreeNode(parent);
            }, "ghost", compact: true, iconPath: AppIcons.Back, iconSize: 13, title: "返回上一级 (Backspace)", isIconOnly: true));
        }

        var titleCol = new Div { Style = "display:flex;flex-direction:column;min-width:0;overflow:hidden;" };
        var titleRow = new Div { Style = "display:flex;flex-direction:row;align-items:baseline;gap:8px;min-width:0;overflow:hidden;" };
        titleRow.Children.Add(new Span(activeEntry.Name)
        {
            Style = "font-size:13.5px;font-weight:600;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;min-width:0;"
        });
        titleRow.Children.Add(new Span(activeEntry.IsDirectory ? activeEntry.KindText : $"{activeEntry.KindText} · {activeEntry.FormattedSize}")
        {
            Style = "font-size:11.5px;color:var(--text-muted);flex-shrink:0;white-space:nowrap;"
        });
        titleCol.Children.Add(titleRow);
        if (_selectedNode?.Parent != null)
        {
            titleCol.Children.Add(new Span(_selectedNode.Parent.DisplayPath)
            {
                Style = "font-size:10.5px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
        }
        leftWing.Children.Add(titleCol);
        hdr.Children.Add(leftWing);

        // Center wing: glass liquid-pill PreviewActionBar
        var actionBarWrap = new Div { Style = "position:relative;flex-shrink:0;overflow:visible;" };
        actionBarWrap.Children.Add(BuildPreviewActionBar(activeEntry, ext, isImage, isPdf, isVideo, isAudio, isNativePreview));
        if (_showTagPopup)
            actionBarWrap.Children.Add(BuildTagPopup(dark));
        hdr.Children.Add(actionBarWrap);

        // Right wing: Close button
        var rightWing = new Div
        {
            Style = "flex:1;min-width:0;display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:4px;"
        };
        rightWing.Children.Add(GlobalControls.Button(null, _onClose, "ghost", iconPath: AppIcons.Close, iconSize: 12, title: "关闭 (Esc)", isIconOnly: true));
        hdr.Children.Add(rightWing);
        card.Children.Add(hdr);

        // Main preview body
        var bodyHost = new Div
        {
            Style = "position:relative;flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;"
        };

        if (browse)
        {
            bodyHost.Children.Add(BuildSplitTreePreview(dark, activeEntry, activePath, ext, isImage, isPdf, isOfficeOrQl, isVideo, isAudio, hasStepChevrons));
        }
        else
        {
            bodyHost.Children.Add(BuildSingleEntryPreview(dark, activeEntry, activePath, ext, isImage, isPdf, isOfficeOrQl, isVideo, isAudio, hasStepChevrons));
        }

        // Hovering translucent preview-step-* chevrons on non-native standalone previews
        if (hasStepChevrons && !browse)
        {
            if (CanPreviewStep(-1))
                bodyHost.Children.Add(BuildFloatingStepChevron(isPrev: true, dark));
            if (CanPreviewStep(1))
                bodyHost.Children.Add(BuildFloatingStepChevron(isPrev: false, dark));
        }

        card.Children.Add(bodyHost);
        overlay.Children.Add(card);
        return overlay;
    }

    private void HandleOverlayKeyDown(KeyEvent ke)
    {
        if (ShortcutDispatcher.IsTextInputElement(ke.Target))
            return;

        var activeEntry = ActiveEntry;
        var ext = PreviewFileClassifier.GetExtension(activeEntry);
        var isImage = !activeEntry.IsDirectory && IsImageFormat(activeEntry, ext);

        if (ke.Key == "Escape")
        {
            ke.PreventDefault();
            ke.StopPropagation();
            if (_showTagPopup)
            {
                _showTagPopup = false;
                Invalidate();
                return;
            }
            if (_zoomed)
            {
                _zoomed = false;
                Invalidate();
                return;
            }
            _onClose();
            return;
        }

        if (FileDragService.IsSpaceKey(ke))
        {
            ke.PreventDefault();
            ke.StopPropagation();
            _onClose();
            return;
        }

        if (ke.Key == "Backspace" && _selectedNode?.Parent is { } parent)
        {
            ke.PreventDefault();
            ke.StopPropagation();
            SelectTreeNode(parent);
            return;
        }

        if (_selectedNode != null && ke.Key is "ArrowUp" or "ArrowDown")
        {
            var idx = _visibleNodes.IndexOf(_selectedNode);
            var nextIdx = idx + (ke.Key == "ArrowDown" ? 1 : -1);
            if (nextIdx >= 0 && nextIdx < _visibleNodes.Count)
            {
                ke.PreventDefault();
                ke.StopPropagation();
                SelectTreeNode(_visibleNodes[nextIdx]);
            }
            return;
        }

        if (ke.Key == "ArrowLeft" && CanPreviewStep(-1))
        {
            ke.PreventDefault();
            ke.StopPropagation();
            PreviewStep(-1);
            return;
        }
        if (ke.Key == "ArrowRight" && CanPreviewStep(1))
        {
            ke.PreventDefault();
            ke.StopPropagation();
            PreviewStep(1);
            return;
        }

        if (isImage && !ke.HasPrimaryModifier)
        {
            if (string.Equals(ke.Key, "r", StringComparison.OrdinalIgnoreCase))
            {
                ke.PreventDefault();
                ke.StopPropagation();
                var delta = ke.Modifiers.HasFlag(global::AwAUI.Platform.KeyModifiers.Shift) ? -90 : 90;
                _rotationDegrees = (_rotationDegrees + delta + 360) % 360;
                Invalidate();
                return;
            }
            if (string.Equals(ke.Key, "z", StringComparison.OrdinalIgnoreCase))
            {
                ke.PreventDefault();
                ke.StopPropagation();
                _zoomed = !_zoomed;
                Invalidate();
                return;
            }
            if (string.Equals(ke.Key, "c", StringComparison.OrdinalIgnoreCase))
            {
                ke.PreventDefault();
                ke.StopPropagation();
                _checkerboardOverride = !EffectiveCheckerboard(ext);
                Invalidate();
                return;
            }
        }

        if (string.Equals(ke.Key, "t", StringComparison.OrdinalIgnoreCase)
            && !ke.HasPrimaryModifier
            && _tagService != null
            && !_entry.IsVirtual
            && _selectedNode == null)
        {
            ke.PreventDefault();
            ke.StopPropagation();
            ToggleTagPopup();
        }
    }

#if WINDOWS
    private void OnShellPreviewModalChanged() { if (_mounted) Invalidate(); }

    private string? _shellProbePath;
    private bool _hasShellHandler;

    private bool CanUseWindowsShell(FileSystemEntry entry, string path, string ext)
    {
        if (_documentFailed || entry.IsDirectory || PreviewFileClassifier.IsPdf(ext)
            || PreviewFileClassifier.IsVideo(entry) || IsTextOrMarkdown(entry, ext)
            || PreviewFileClassifier.IsDiff(entry) || MindMapReader.Supports(ext))
            return false;

        // Query the association once per selection, even when the toolbar rerenders.
        if (!string.Equals(_shellProbePath, path, StringComparison.Ordinal))
        {
            _shellProbePath = path;
            _hasShellHandler = File.Exists(path) && AwWindowsShellPreview.CanPreview(path, ext);
        }
        return _hasShellHandler;
    }

    private void HandleShellKey(Avalonia.Input.Key key)
    {
        if (!_mounted) return;
        switch (key)
        {
            case Avalonia.Input.Key.Space: _onClose(); break;
            case Avalonia.Input.Key.Escape: HandleNativeKeyCode(53); break;
            case Avalonia.Input.Key.Back: HandleNativeKeyCode(51); break;
            case Avalonia.Input.Key.Tab: GetRootElements().FirstOrDefault()?.Focus(); break;
        }
    }
#endif

    private void HandleNativeKeyCode(ushort keyCode)
    {
        switch (keyCode)
        {
            case 49: // Space
                _onClose();
                break;
            case 53: // Escape
                if (_showTagPopup)
                {
                    _showTagPopup = false;
                    Invalidate();
                }
                else
                {
                    _onClose();
                }
                break;
            case 51: // Backspace
                if (_selectedNode?.Parent is { } parent)
                    SelectTreeNode(parent);
                break;
            case 123: // Left arrow
                if (CanPreviewStep(-1))
                    PreviewStep(-1);
                break;
            case 124: // Right arrow
                if (CanPreviewStep(1))
                    PreviewStep(1);
                break;
            case 36:
            case 76: // Return / Enter
                OpenExternally();
                break;
        }
    }

    private PreviewActionBar BuildPreviewActionBar(
        FileSystemEntry activeEntry,
        string ext,
        bool isImage,
        bool isPdf,
        bool isVideo,
        bool isAudio,
        bool isNativePreview)
    {
        var isArchive = _selectedNode?.IsArchive == true || (!activeEntry.IsDirectory && IsArchiveFile(activeEntry.Name));
        var localPath = GetLocalPath(activeEntry.FullPath);
        var revealPath = GetLocalPath(_selectedNode?.RevealPath ?? activeEntry.FullPath);
        var clipboardAvailable = App.Services?.GetService<IClipboardService>() != null;
        var launcherAvailable = App.Services?.GetService<IApplicationLauncherService>() != null;
        var isTextLike = !activeEntry.IsDirectory && !isArchive && !isPdf
                         && !IsOfficeOrQuickLookFormat(ext)
                         && !PreviewFileClassifier.IsDiff(activeEntry)
                         && (!MindMapReader.Supports(ext) || _forceTextForMindMap)
                         && (IsTextOrMarkdown(activeEntry, ext));

        string? metaText = null;
        if (isImage && _loadedBitmap != null)
        {
            var parts = new List<string>(3) { $"{_loadedBitmap.PixelSize.Width} × {_loadedBitmap.PixelSize.Height}" };
            if (!string.IsNullOrWhiteSpace(activeEntry.FormattedSize)) parts.Add(activeEntry.FormattedSize);
            if (_rotationDegrees != 0) parts.Add($"{_rotationDegrees}°");
            metaText = string.Join(" · ", parts);
        }

        var state = new PreviewActionBarState
        {
            CounterText = _selectedNode == null ? StandaloneCounterText : null,
            MetaText = metaText,
            CompactIdentity = true,
            Tags = _selectedNode == null ? _activeTags : null,
            ShowStepButtons = isNativePreview && (CanPreviewStep(-1) || CanPreviewStep(1)),
            CanStepPrevious = CanPreviewStep(-1),
            CanStepNext = CanPreviewStep(1),
            ShowBranch = _selectedNode?.CanExpand == true,
            IsBranchExpanded = _selectedNode?.IsExpanded == true,
            ShowZoom = isImage,
            IsZoomed = _zoomed,
            IsZoomEnabled = true,
            ShowRotate = isImage,
            ShowCheckerboard = isImage && PreviewFileClassifier.IsTransparentImage(ext),
            IsCheckerboardChecked = EffectiveCheckerboard(ext),
            ShowCopyImage = isImage && clipboardAvailable && (_loadedBitmap != null || File.Exists(_selectedExtractedPath ?? activeEntry.FullPath)),
            ShowCopyText = isTextLike && clipboardAvailable,
            IsCopyTextEnabled = _loadedPreviewText != null,
            ShowFirstPage = isPdf && !_documentFailed,
            IsFirstPageEnabled = _documentLoadResult == 1 && _activeDocHost != null,
            ShowExtract = isArchive && localPath != null && ExtractToNamedFolder != null,
            ShowTag = _tagService != null && !_entry.IsVirtual && GetLocalPath(_entry.FullPath) != null && _selectedNode == null,
            IsTagPopupOpen = _showTagPopup,
            ShowOpen = launcherAvailable || localPath != null,
            OpenUsesPlayIcon = isVideo || isAudio,
            ShowQuickLook = OperatingSystem.IsMacOS() && localPath != null && !activeEntry.IsVirtual,
            ShowReveal = launcherAvailable || revealPath != null,
            ShowCopyPath = clipboardAvailable && (localPath != null || ArchivePathHelper.IsArchivePath(activeEntry.FullPath)),
            ShowDelete = OnDeleteEntry != null && !activeEntry.IsVirtual && activeEntry.IsWritable && _selectedNode == null
        };

        return new PreviewActionBar
        {
            State = state,
            PreviousClicked = () => PreviewStep(-1),
            NextClicked = () => PreviewStep(1),
            BranchClicked = () =>
            {
                if (_selectedNode is { CanExpand: true } node)
                    ToggleNodeExpansion(node);
            },
            ZoomClicked = () => { _zoomed = !_zoomed; Invalidate(); },
            RotateClicked = delta => { _rotationDegrees = (_rotationDegrees + delta + 360) % 360; Invalidate(); },
            CheckerboardToggled = enabled => { _checkerboardOverride = enabled; Invalidate(); },
            CopyImageClicked = () => _ = CopyCurrentImageAsync(),
            CopyTextClicked = () => _ = CopyCurrentTextAsync(),
            FirstPageClicked = () => _activeDocHost?.NavigateTo(1, ""),
            ExtractClicked = () =>
            {
                var node = _selectedNode;
                var version = _previewVersion;
                ExtractToNamedFolder?.Invoke(activeEntry, () =>
                {
                    if (_mounted && version == _previewVersion
                        && ReferenceEquals(node, _selectedNode) && ReferenceEquals(activeEntry, ActiveEntry))
                        _onClose();
                });
            },
            TagClicked = ToggleTagPopup,
            OpenClicked = OpenExternally,
            QuickLookClicked = () =>
            {
                var p = GetLocalPath(_selectedNode?.RevealPath ?? activeEntry.FullPath);
                if (p != null) _ = AwQuickLookPreviewHost.OpenSystemQuickLookAsync(p);
            },
            RevealClicked = RevealInFinder,
            CopyPathClicked = () => _ = CopyPathAsync(),
            DeleteClicked = () =>
            {
                _onClose();
                OnDeleteEntry?.Invoke(activeEntry);
            }
        };
    }

    private Div BuildTagPopup(bool dark)
    {
        var list = _allTags.Count > 0
            ? _allTags
            : FileTagCatalog.FinderColors.ToList();

        var popup = new Div
        {
            Style = "position:relative;z-index:1;width:100%;max-height:260px;overflow-y:auto;padding:6px;border-radius:10px;background:transparent;display:flex;flex-direction:column;gap:2px;box-sizing:border-box;",
            OnClick = e => e.StopPropagation()
        };

        foreach (var tag in list.Take(20))
        {
            var captured = tag;
            var active = _activeTags.Any(t => string.Equals(t.Name, tag.Name, StringComparison.OrdinalIgnoreCase));
            var hex = string.IsNullOrWhiteSpace(tag.ColorHex)
                ? (tag.ColorId != 0 ? FileTagCatalog.ColorHex(tag.ColorId) : FileTagCatalog.CustomTagColor)
                : tag.ColorHex;
            popup.Children.Add(new Div
            {
                Class = active ? "sidebar-item active" : "sidebar-item",
                Style = "height:26px;min-height:26px;padding:0 8px;border-radius:6px;display:flex;flex-direction:row;align-items:center;gap:8px;cursor:pointer;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    _ = ToggleTagAsync(captured, !active);
                },
                Children =
                {
                    new Div { Style = $"width:9px;height:9px;border-radius:999px;background:{hex};flex-shrink:0;" },
                    new Span(tag.DisplayName) { Style = "flex:1;font-size:12px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" },
                    new Span(active ? "✓" : "") { Style = $"font-size:11px;color:{(dark ? "#93C5FD" : "#2463D4")};font-weight:600;" }
                }
            });
        }
        return AwBackdropGlassSurface.CreatePopupHost(
            popup,
            "position:absolute;top:40px;right:0;min-width:190px;max-width:240px;z-index:50;",
            cornerRadius: 10f);
    }

    private void ToggleTagPopup()
    {
        _showTagPopup = !_showTagPopup;
        if (_showTagPopup && _allTags.Count == 0 && _tagService != null)
            _ = LoadTagsAsync(_entry);
        Invalidate();
    }

    private async Task LoadTagsAsync(FileSystemEntry entry)
    {
        if (_tagService == null || entry.IsVirtual) return;
        CancelTagsAsync();
        var cts = _tagCts = new CancellationTokenSource();
        try
        {
            var all = await _tagService.GetSidebarTagsAsync(cts.Token).ConfigureAwait(false);
            var fileTags = await _tagService.GetFileTagsAsync(entry.FullPath, cts.Token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (!_mounted || cts.IsCancellationRequested) return;
                _allTags = all.ToList();
                _activeTags = fileTags.ToList();
                Invalidate();
            });
        }
        catch { }
    }

    private async Task ToggleTagAsync(FileTag tag, bool applied)
    {
        if (_tagService == null) return;
        try
        {
            await _tagService.SetTagAsync([_entry.FullPath], tag, applied).ConfigureAwait(false);
            var updated = await _tagService.GetFileTagsAsync(_entry.FullPath).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (!_mounted) return;
                _activeTags = updated.ToList();
                Invalidate();
            });
        }
        catch (Exception ex)
        {
            ToastManager.Show($"标签更新失败：{ex.Message}", "error");
        }
    }

    private Node BuildFloatingStepChevron(bool isPrev, bool dark)
    {
        var dir = isPrev ? -1 : 1;
        var hovered = _hoveredStep == dir;
        var side = isPrev ? "left:14px;" : "right:14px;";
        var cls = isPrev ? "preview-step-prev" : "preview-step-next";
        var opacity = hovered ? "0.98" : "0.42";
        var host = new Div
        {
            Class = cls,
            Style = $"position:absolute;{side}top:50%;margin-top:-20px;width:36px;height:40px;overflow:visible;opacity:{opacity};cursor:pointer;transition:opacity 140ms ease;z-index:15;",
            OnPointerEnter = _ => { _hoveredStep = dir; Invalidate(); },
            OnPointerLeave = _ => { if (_hoveredStep == dir) { _hoveredStep = 0; Invalidate(); } },
            OnClick = e =>
            {
                e.StopPropagation();
                PreviewStep(dir);
            }
        };
        host.Attributes["title"] = isPrev ? "上一个 (←)" : "下一个 (→)";
        var btn = new Div
        {
            Style = "position:relative;z-index:1;width:100%;height:100%;border-radius:10px;background:transparent;backdrop-filter:none;border:none;box-shadow:none;display:flex;align-items:center;justify-content:center;"
        };
        var chevron = FluentIcon.Create(AppIcons.ChevronRight, 18, dark ? "#F3F4F6" : "#1F2937");
        btn.Children.Add(isPrev
            ? new Div { Style = "display:flex;align-items:center;justify-content:center;transform:scaleX(-1);", Children = { chevron } }
            : chevron);
        host.Children.Add(new AwBackdropGlassSurface
        {
            CornerRadius = 10f,
            IsPopupGlass = true,
            ForceLiveBlur = true,
            BlurRadius = dark ? 24f : 18f,
            OuterShadow = ShadowPreset.PopupGlass,
            RimThickness = 0.5f,
            InlineStyle = "width:100%;height:100%;",
            Child = btn
        });
        return host;
    }

    private Node BuildSingleEntryPreview(
        bool dark,
        FileSystemEntry entry,
        string path,
        string ext,
        bool isImage,
        bool isPdf,
        bool isOfficeOrQl,
        bool isVideo,
        bool isAudio,
        bool hasStepChevrons)
    {
        var padX = _isCompactPreview ? 12 : (hasStepChevrons ? 60 : 18);
        var padY = _isCompactPreview ? 10 : 18;
        var bottomRadius = _isCompactPreview ? 10 : 12;
        var nativeOccluded = IsNativePreviewOccluded;

        // 1. Live plugin interactive A2UI v2 surface or paged PNG preview
        if (_livePluginSurfaceView != null)
        {
            return new Div
            {
                Ref = _pluginHostRef,
                Style = hasStepChevrons
                    ? "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;padding:0 54px;"
                    : "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;",
                Children = { _livePluginSurfaceView }
            };
        }
        if (_livePluginPagedView != null)
        {
            return new Div
            {
                Ref = _pluginHostRef,
                Style = hasStepChevrons
                    ? "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;padding:0 54px;"
                    : "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;",
                Children = { _livePluginPagedView }
            };
        }

        // 2. PDFKit on macOS and continuous Windows.Data.Pdf pages on Windows
        if (isPdf && !_documentFailed)
        {
            var host = new AwDocumentPreviewHost(path, isPdf: true, HandleNativeKeyCode)
            {
                SquareCorners = true,
                RoundBottomLeft = true,
                RoundBottomRight = true,
                BottomCornerRadius = bottomRadius,
                IsOccluded = nativeOccluded,
                Key = path,
                OnBindingChanged = (mountedHost, attached) =>
                {
                    if (attached) _activeDocHost = mountedHost;
                    else if (ReferenceEquals(_activeDocHost, mountedHost)) _activeDocHost = null;
                },
                OnLoadResult = result =>
                {
                    if (_documentLoadResult == result) return;
                    _documentLoadResult = result;
                    if (result == 0) _documentFailed = true;
                    // Refresh the toolbar after loading, keeping the live host for navigation.
                    Dispatcher.UIThread.Post(() => { if (_mounted) Invalidate(); });
                }
            };
            return new Div
            {
                Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;",
                Children = { host }
            };
        }

        // 3. MindMap (.xmind, .opml, .mmap, .pos, XML .mm)
        if (!entry.IsDirectory && MindMapReader.Supports(ext) && !_forceTextForMindMap && File.Exists(path))
        {
            if (ext == ".mm" && !MindMapPreviewView.LooksLikeXmlMindMap(path))
            {
                _forceTextForMindMap = true;
            }
            else
            {
                return new Div
                {
                    Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;",
                    Children =
                    {
                        new MindMapPreviewView(path, onNotMindMap: () =>
                        {
                            _forceTextForMindMap = true;
                            if (_mounted) Invalidate();
                        })
                    }
                };
            }
        }

        // 4. Markdown
        if (!entry.IsDirectory && ext is ".md" or ".markdown" or ".mdx" && File.Exists(path))
            return BuildMarkdownBody(path, dark, hasStepChevrons);

        // 5. Diff / Patch
        if (!entry.IsDirectory && PreviewFileClassifier.IsDiff(entry) && File.Exists(path))
            return BuildDiffBody(path, hasStepChevrons);

        // 6. Text / Code (covering all TextFileTypes extensions + README/Makefile/Dockerfile/etc.)
        if (!entry.IsDirectory && IsTextFormat(entry, ext) && File.Exists(path))
            return BuildTextBody(path, hasStepChevrons);

#if WINDOWS
        if (isOfficeOrQl)
        {
            void OnFailure() => Dispatcher.UIThread.Post(() =>
            {
                if (!_mounted || _documentFailed || !ReferenceEquals(ActiveEntry, entry)
                    || !string.Equals(_shellProbePath, path, StringComparison.Ordinal)) return;
                _documentFailed = true;
                _activePreviewKey = null;
                KickoffAsyncPreviewLoad(entry, path);
                Invalidate();
            });

            return new AwWindowsShellPreview(path, ext, OnFailure, HandleShellKey) { Key = path, IsOccluded = nativeOccluded };
        }
#else
        // 7. Native macOS Quick Look for Office / iWork / RTF / 3D models
        if (isOfficeOrQl)
        {
            var ql = new AwQuickLookPreviewHost(path, HandleNativeKeyCode, result =>
            {
                _documentLoadResult = result;
                if (result == 0)
                {
                    _documentFailed = true;
                    Dispatcher.UIThread.Post(() => { if (_mounted) Invalidate(); });
                }
            })
            {
                SquareCorners = true,
                RoundBottomLeft = true,
                RoundBottomRight = true,
                BottomCornerRadius = bottomRadius,
                IsOccluded = nativeOccluded
            };
            return new Div
            {
                Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;",
                Children = { ql }
            };
        }

#endif
        // 8. Video (AVPlayerView mounted live on macOS; rich media card shown until ready or on failure/headless tests)
        if (isVideo)
        {
            var container = new Div
            {
                Style = "position:relative;flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;"
            };
            if (!_videoReady)
            {
                container.Children.Add(new Div
                {
                    Style = $"flex:1;min-height:0;display:flex;align-items:center;justify-content:center;padding:{padY}px {padX}px;",
                    Children = { BuildMediaCard(entry, ext, dark, _videoFailed ? "无法直接播放此视频，请使用默认播放器打开" : null, showInlinePlay: false) }
                });
            }
            if (_mounted && OperatingSystem.IsMacOS() && !_videoFailed)
            {
                container.Children.Add(new AwVideoPreviewHost(path, HandleNativeKeyCode, loaded =>
                {
                    if (!_mounted) return;
                    if (loaded)
                    {
                        _videoReady = true;
                        _videoFailed = false;
                    }
                    else
                    {
                        _videoReady = false;
                        _videoFailed = true;
                    }
                    Invalidate();
                })
                {
                    SquareCorners = false,
                    CornerRadius = bottomRadius,
                    Active = !nativeOccluded
                });
            }
            return container;
        }

        // 9. Audio (rich card + optional inline Quick Look player)
        if (isAudio)
        {
            if (_inlineQuickLookForAudio && OperatingSystem.IsMacOS())
            {
                return new Div
                {
                    Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;",
                    Children = { new AwQuickLookPreviewHost(path, HandleNativeKeyCode) { BottomCornerRadius = bottomRadius, IsOccluded = nativeOccluded } }
                };
            }
            return new Div
            {
                Style = $"flex:1;min-height:0;display:flex;align-items:center;justify-content:center;padding:{padY}px {padX}px;",
                Children = { BuildMediaCard(entry, ext, dark, null, showInlinePlay: OperatingSystem.IsMacOS()) }
            };
        }

        // 10. Images (RAW, SVG, HEIC, PSD, TIFF, ICNS, .emmx/.kra/.ora, PNG/JPEG/WebP/GIF/BMP)
        if (isImage && File.Exists(path))
        {
            var imgNode = BuildImageNode(path, ext, dark);
            if (imgNode != null)
            {
                return new Div
                {
                    Style = $"flex:1;min-height:0;display:flex;align-items:center;justify-content:center;padding:{padY}px {padX}px;overflow:auto;",
                    Children = { imgNode }
                };
            }
        }

        // 11. Static plugin preview hook (e.g. custom callers / tests)
        if (!entry.IsDirectory && PluginPreviewProvider != null)
        {
            try
            {
                var pluginResult = PluginPreviewProvider(entry);
                if (pluginResult is { Pages.Count: > 0 } res)
                {
                    return new Div
                    {
                        Style = hasStepChevrons
                            ? "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;padding:0 54px;"
                            : "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;",
                        Children =
                        {
                            new PluginPagedPreviewView
                            {
                                Title = res.Title ?? entry.Name,
                                Pages = res.Pages
                            }
                        }
                    };
                }
            }
            catch (Exception ex)
            {
                return new Div
                {
                    Style = $"flex:1;min-height:0;display:flex;align-items:center;justify-content:center;padding:{padY}px {padX}px;",
                    Children = { BuildFallbackView(entry, $"插件预览不可用：{ex.Message}") }
                };
            }
        }

        // 12. Fallback / unsupported (shows "查找预览插件" CTA on Website channel)
        var fallbackNote = isPdf && _documentLoadResult == 2
            ? "此 PDF 已加密，请解锁后预览"
            : isImage && _imageLoadAttempted
                ? LocalizationText.Get(ext == ".emmx" ? "preview.mind-map.unavailable" : "preview.unavailable")
                : null;
        return new Div
        {
            Style = $"flex:1;min-height:0;display:flex;align-items:center;justify-content:center;padding:{padY}px {padX}px;",
            Children = { BuildFallbackView(entry, fallbackNote) }
        };
    }

    // ── Directory & Archive Hierarchical Tree Preview ──

    private void InitializeRootTree()
    {
        var isArchive = !_entry.IsDirectory && IsArchiveFile(_entry.FullPath);
        _rootNode = new PreviewNode(_entry, null, isArchive, isZipFallback: isArchive && _archiveService == null);
        _rootNode.IsExpanded = true;

        // Populate initial children synchronously for local directories and unencrypted .zip files
        // so both first paint and headless unit tests see immediate items.
        if (_archiveService == null && !_entry.IsDirectory && string.Equals(Path.GetExtension(_entry.FullPath), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            _rootNode.Children = ReadZipEntriesSync(_entry.FullPath, _rootNode);
        }
        else if (_entry.IsDirectory && Directory.Exists(_entry.FullPath))
        {
            _rootNode.Children = ReadDirectoryEntriesSync(_entry.FullPath, _rootNode);
        }

        RebuildVisibleNodes();
        if (_rootNode.Children is { Count: > 0 })
            _selectedNode = _rootNode.Children[0];
        else
            _selectedNode = _rootNode;
    }

    private void RebuildVisibleNodes()
    {
        _visibleNodes.Clear();
        if (_rootNode == null) return;
        Visit(_rootNode);

        void Visit(PreviewNode node)
        {
            _visibleNodes.Add(node);
            if (node.IsExpanded && node.Children != null)
                foreach (var child in node.Children)
                    Visit(child);
        }
    }

    private int NodeDepth(PreviewNode node)
    {
        var d = 0;
        for (var p = node.Parent; p != null; p = p.Parent) d++;
        return d;
    }

    private Div BuildSplitTreePreview(
        bool dark,
        FileSystemEntry activeEntry,
        string activePath,
        string ext,
        bool isImage,
        bool isPdf,
        bool isOfficeOrQl,
        bool isVideo,
        bool isAudio,
        bool hasStepChevrons)
    {
        var isArchiveRoot = !_entry.IsDirectory && IsArchiveFile(_entry.FullPath);
        var split = new Div
        {
            Style = "flex:1;min-height:0;display:flex;flex-direction:row;overflow:hidden;"
        };

        var leftPane = new Div
        {
            Style = $"position:relative;width:{_splitWidth:0}px;min-width:{MinSplitWidth:0}px;max-width:{MaxSplitWidth:0}px;flex-shrink:0;display:flex;flex-direction:column;border-right:1px solid var(--workspace-divider);min-height:0;"
        };

        var countHdr = new Div
        {
            Style = "height:30px;min-height:30px;padding:0 12px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;border-bottom:1px solid var(--dialog-divider);font-size:11px;color:var(--text-muted);"
        };
        countHdr.Children.Add(new Span(isArchiveRoot ? "压缩包内容" : "目录内容"));
        countHdr.Children.Add(new Span(_rootNode?.IsLoading == true ? "加载中…" : $"{_visibleNodes.Count} 项"));
        leftPane.Children.Add(countHdr);

        var list = new Div
        {
            Style = "flex:1;min-height:0;overflow-y:auto;padding:6px;display:flex;flex-direction:column;gap:1px;"
        };

        if (_rootNode?.IsLoading == true && _visibleNodes.Count == 0)
        {
            list.Children.Add(new Span(LocalizationText.Get("preview.tree.loading"))
            {
                Style = "padding:16px 8px;font-size:12px;color:var(--text-muted);text-align:center;"
            });
        }
        else if (_rootNode?.Error != null && _visibleNodes.Count == 0)
        {
            list.Children.Add(new Span(_rootNode.Error)
            {
                Style = "padding:16px 8px;font-size:12px;color:var(--danger);text-align:center;"
            });
        }
        else if (_visibleNodes.Count == 0)
        {
            list.Children.Add(new Span(isArchiveRoot ? "压缩包为空或无法读取" : "目录为空")
            {
                Style = "padding:16px 8px;font-size:12px;color:var(--text-muted);text-align:center;"
            });
        }
        else
        {
            foreach (var node in _visibleNodes)
            {
                var captured = node;
                var depth = NodeDepth(node);
                var active = ReferenceEquals(node, _selectedNode);
                var row = new Div
                {
                    Class = active ? "sidebar-item active" : "sidebar-item",
                    Style = $"height:27px;min-height:27px;padding:0 8px 0 {6 + depth * 14}px;gap:5px;flex-shrink:0;display:flex;flex-direction:row;align-items:center;",
                    OnClick = e =>
                    {
                        if (_splitDoubleClick.RegisterClick(captured.Entry.FullPath, e.Position, e.ClickCount))
                        {
                            if (captured.CanExpand) ToggleNodeExpansion(captured);
                            else OpenSplitNodeExternally(captured);
                            return;
                        }
                        SelectTreeNode(captured);
                    }
                };
                row.Attributes["title"] = captured.DisplayPath;

                if (captured.Entry.IsDirectory
                    && !captured.IsArchive
                    && !captured.Entry.IsSymbolicLink
                    && !captured.Entry.IsVirtual
                    && !captured.Entry.IsApplication
                    && captured.Entry.IconKey != "app-bundle"
                    && !ArchivePathHelper.IsArchivePath(captured.Entry.FullPath)
                    && captured.Children == null
                    && !captured.HasChildren.HasValue
                    && !captured.ProbeQueued
                    && !captured.Entry.FullPath.StartsWith("/Volumes/", StringComparison.Ordinal))
                {
                    captured.ProbeQueued = true;
                    var hideDotFiles = _settingsService?.Get("HideDotFiles", true) ?? true;
                    var hideDotFolders = _settingsService?.Get("HideDotFolders", true) ?? true;
                    var hideSystemFiles = _settingsService?.Get("HideSystemFiles", true) ?? true;
                    _ = Task.Run(() =>
                    {
                        var hasAny = FastFileListView.HasAnyVisibleChild(captured.Entry.FullPath, hideDotFiles, hideDotFolders, hideSystemFiles);
                        Dispatcher.UIThread.Post(() =>
                        {
                            captured.HasChildren = hasAny;
                            if (!hasAny) captured.IsExpanded = false;
                            if (_mounted) Invalidate();
                        });
                    });
                }

                if (captured.CanExpand)
                {
                    row.Children.Add(new Div
                    {
                        Style = "width:14px;height:14px;display:flex;align-items:center;justify-content:center;flex-shrink:0;cursor:pointer;",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            ToggleNodeExpansion(captured);
                        },
                        Children =
                        {
                            FluentIcon.Create(
                                captured.IsExpanded ? AppIcons.ChevronDown : AppIcons.ChevronRight,
                                FluentIcon.TreeChevronSize,
                                FluentIcon.ResolveTreeChevronHex(dark))
                        }
                    });
                }
                else
                {
                    row.Children.Add(new Div { Style = "width:14px;flex-shrink:0;" });
                }

                var nodeExt = PreviewFileClassifier.GetExtension(captured.Entry);
                var iconPath = captured.Entry.IsDirectory
                    ? AppIcons.Folder
                    : captured.IsArchive ? AppIcons.FileArchive
                    : IsImageFormat(captured.Entry, nodeExt) ? AppIcons.FileImage
                    : PreviewFileClassifier.IsAudio(captured.Entry) ? AppIcons.FileAudio
                    : PreviewFileClassifier.IsVideo(captured.Entry) ? AppIcons.FileVideo
                    : nodeExt is ".md" or ".markdown" or ".mdx" ? AppIcons.FileMarkdown
                    : nodeExt == ".pdf" ? AppIcons.FilePdf
                    : AppIcons.FileText;
                row.Children.Add(FluentIcon.Create(iconPath, 14, captured.Entry.IsDirectory ? (dark ? "#60A5FA" : "#2463D4") : "var(--text-muted)"));
                row.Children.Add(new Span(captured.Entry.Name)
                {
                    Style = "flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-size:12px;"
                });
                list.Children.Add(row);
            }
        }
        leftPane.Children.Add(AppScrollArea.Wrap(list, key: "super-preview-tree-scroll"));

        // 6px resize handle
        leftPane.Children.Add(new Div
        {
            Style = "position:absolute;top:0;right:-3px;bottom:0;width:6px;cursor:col-resize;z-index:10;",
            OnPointerDown = e =>
            {
                if (e.Button != global::AwAUI.Platform.PointerButtons.Left) return;
                e.StopPropagation();
                _resizingSplit = true;
                _resizePointerId = e.PointerId;
                _resizeStartX = e.Position.X;
                _resizeStartWidth = _splitWidth;
                e.CurrentTarget?.SetPointerCapture(e.PointerId);
            },
            OnPointerMove = e =>
            {
                if (!_resizingSplit) return;
                e.StopPropagation();
                var delta = e.Position.X - _resizeStartX;
                _splitWidth = Math.Clamp(_resizeStartWidth + delta, MinSplitWidth, MaxSplitWidth);
                Invalidate();
            },
            OnPointerUp = e => { e.StopPropagation(); EndSplitResize(e); },
            OnPointerCancel = e => { e.StopPropagation(); EndSplitResize(e); }
        });
        split.Children.Add(leftPane);

        // Right live preview pane
        var rightPane = new Div
        {
            Style = "position:relative;flex:1;min-width:0;min-height:0;display:flex;flex-direction:column;overflow:hidden;"
        };
        if (_selectedNode == null)
        {
            rightPane.Children.Add(new Div
            {
                Style = "flex:1;display:flex;align-items:center;justify-content:center;color:var(--text-muted);font-size:12.5px;",
                Children = { new Span("选择左侧项目以预览") }
            });
        }
        else if (_selectedNode.Entry.IsDirectory || _selectedNode.IsArchive)
        {
            rightPane.Children.Add(BuildNodeSummary(_selectedNode));
        }
        else if (_selectedNode.IsZipFallback && ArchivePathHelper.IsArchivePath(_selectedNode.Entry.FullPath) && _selectedExtractedPath == null)
        {
            var (_, entryKey) = ArchivePathHelper.Parse(_selectedNode.Entry.FullPath);
            if (_selectedNode.Entry.Size <= 512 * 1024 && (PreviewFileClassifier.IsDiff(_selectedNode.Entry) || IsTextOrMarkdown(_selectedNode.Entry, ext)))
            {
                var read = ReadZipEntryText(_entry.FullPath, entryKey,
                    PreviewFileClassifier.IsDiff(_selectedNode.Entry) ? MaxDiffPreviewChars
                    : ext is ".md" or ".markdown" or ".mdx" ? MaxMarkdownPreviewChars
                    : MaxTextPreviewChars);
                if (read is { } zipText)
                {
                    _loadedPreviewText = zipText.Text;
                    if (PreviewFileClassifier.IsDiff(_selectedNode.Entry))
                        rightPane.Children.Add(new Div { Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;", Children = { AwCoreDialogs.BuildDiffViewer(zipText.Text) } });
                    else if (ext is ".md" or ".markdown" or ".mdx")
                        rightPane.Children.Add(BuildMarkdownTextNode(zipText.Text, Path.GetDirectoryName(_entry.FullPath), dark, hasStepChevrons: false));
                    else
                        rightPane.Children.Add(BuildTextContent(zipText.Text, zipText.Truncated, hasStepChevrons: false));
                }
                else
                {
                    rightPane.Children.Add(BuildNodeSummary(_selectedNode));
                }
            }
            else
            {
                rightPane.Children.Add(BuildNodeSummary(_selectedNode));
            }
        }
        else
        {
            rightPane.Children.Add(BuildSingleEntryPreview(dark, activeEntry, activePath, ext, isImage, isPdf, isOfficeOrQl, isVideo, isAudio, hasStepChevrons));
        }

        if (hasStepChevrons)
        {
            if (CanPreviewStep(-1)) rightPane.Children.Add(BuildFloatingStepChevron(isPrev: true, dark));
            if (CanPreviewStep(1)) rightPane.Children.Add(BuildFloatingStepChevron(isPrev: false, dark));
        }
        split.Children.Add(rightPane);
        return split;
    }

    private Node BuildNodeSummary(PreviewNode node)
    {
        var bmp = node.Entry.IsDirectory
            ? SvgIconCache.GetFolderIcon(144)
            : SvgIconCache.GetFileIcon(node.Entry.IconKey, PreviewFileClassifier.GetExtension(node.Entry), 144);
        var col = new Div
        {
            Style = "flex:1;min-height:0;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;padding:20px;"
        };
        if (bmp.NativeBitmap is { } awBmp)
            col.Children.Add(new Image { Source = ImageSource.FromBitmap(awBmp), Width = 96, Height = 96, Style = "width:96px;height:96px;" });
        col.Children.Add(new Span(node.Entry.Name) { Style = "font-size:13.5px;font-weight:600;color:var(--text-primary);max-width:90%;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
        var kind = node.IsArchive ? "压缩包" : node.Entry.IsDirectory ? "文件夹" : node.Entry.KindText;
        var extra = node.Entry.IsDirectory || node.IsArchive
            ? (node.Children != null ? $"{node.Children.Count} 项" : node.IsLoading ? "加载中…" : null)
            : (node.CompressedSize > 0 ? $"压缩后 {FormatBytes(node.CompressedSize)}" : null);
        var meta = node.Entry.IsDirectory ? kind : $"{kind} · {FormatBytes(node.Entry.Size)}";
        if (!string.IsNullOrEmpty(extra)) meta += $" · {extra}";
        col.Children.Add(new Span(meta) { Style = "font-size:11.5px;color:var(--text-muted);" });
        if (!string.IsNullOrEmpty(node.Error))
            col.Children.Add(new Span(node.Error) { Style = "font-size:11.5px;color:var(--danger);" });
        return col;
    }

    private void SelectTreeNode(PreviewNode node)
    {
        if (ReferenceEquals(node, _selectedNode)) return;
        var previous = _selectedNode;
        CancelPreviewAsync();
        CancelNodeExtraction();
        DisposeLivePluginViews();
        DisposeLoadedBitmap();
        _activeDocHost = null;
        _selectedNode = node;
        _selectedExtractedPath = node.ExtractedTempFile?.Path;
        if (previous != null && !ReferenceEquals(previous, node))
            ReleaseNodeExtractedTemp(previous);
        _rotationDegrees = 0;
        _zoomed = false;
        _checkerboardOverride = null;
        _videoReady = false;
        _videoFailed = false;
        _inlineQuickLookForAudio = false;
#if WINDOWS
        _shellProbePath = null;
#endif
        _documentFailed = false;
        _documentLoadResult = -1;
        _loadedPreviewText = null;
        _forceTextForMindMap = false;
        _imageLoadAttempted = false;
        _pluginProbeDone = false;

        if (!node.Entry.IsDirectory && !node.IsArchive && _mounted)
        {
            if (ArchivePathHelper.IsArchivePath(node.Entry.FullPath) && _selectedExtractedPath == null)
                _ = ExtractAndPreviewNodeAsync(node);
            else
                KickoffAsyncPreviewLoad(node.Entry, _selectedExtractedPath ?? GetLocalPath(node.Entry.FullPath));
        }

        Invalidate();
    }

    private void ToggleNodeExpansion(PreviewNode node)
    {
        if (!node.CanExpand) return;
        if (node.IsExpanded)
        {
            node.IsExpanded = false;
            CancelNodeLoad(node);
            RebuildVisibleNodes();
            Invalidate();
            return;
        }
        node.IsExpanded = true;
        if (node.Children == null)
        {
            if (node.Entry.IsDirectory && !ArchivePathHelper.IsArchivePath(node.Entry.FullPath))
            {
                node.Children = ReadDirectoryEntriesSync(node.Entry.FullPath, node);
                node.HasChildren = node.Children.Count > 0;
                if (node.Children.Count == 0) node.IsExpanded = false;
            }
            else if (!node.IsArchive && !ArchivePathHelper.IsArchivePath(node.Entry.FullPath))
            {
                node.Children = [];
                node.HasChildren = false;
                node.IsExpanded = false;
            }
            else if (_archiveService == null && string.Equals(Path.GetExtension(node.Entry.FullPath), ".zip", StringComparison.OrdinalIgnoreCase) && !ArchivePathHelper.IsArchivePath(node.Entry.FullPath))
            {
                node.Children = ReadZipEntriesSync(node.Entry.FullPath, node);
                node.HasChildren = node.Children.Count > 0;
                if (node.Children.Count == 0) node.IsExpanded = false;
            }
            else
                _ = ExpandNodeAsync(node);
        }
        RebuildVisibleNodes();
        Invalidate();
    }

    private async Task ExpandNodeAsync(PreviewNode node)
    {
        if (node.IsLoading) return;
        node.IsLoading = true;
        node.Error = null;
        var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        node.Load = load;
        var token = load.Token;
        if (_mounted) Invalidate();

        try
        {
            var isMember = ArchivePathHelper.IsArchivePath(node.Entry.FullPath);
            IReadOnlyList<FileSystemEntry>? entries;
            if (node.IsArchive || isMember)
            {
                if (_archiveService != null)
                {
                    var (archivePath, internalPath) = ArchivePathHelper.Parse(node.Entry.FullPath);
                    if (node.IsArchive && isMember)
                    {
                        var extracted = await ExtractArchiveEntryAsync(archivePath, internalPath, token).ConfigureAwait(false);
                        if (extracted is not { } owned)
                        {
                            if (!token.IsCancellationRequested && !_cleanupClosed)
                            {
                                Dispatcher.UIThread.Post(() =>
                                {
                                    if (!_mounted || token.IsCancellationRequested) return;
                                    node.Error = LocalizationText.Get("preview.tree.retry");
                                    node.IsLoading = false;
                                    node.IsExpanded = false;
                                    RebuildVisibleNodes();
                                    Invalidate();
                                });
                            }
                            return;
                        }
                        if (!TrackTemporaryFile(owned))
                            return;
                        if (token.IsCancellationRequested || _cleanupClosed)
                        {
                            ReleaseTrackedTemporary(owned);
                            return;
                        }
                        if (node.TemporaryArchive is { } previous)
                            ReleaseTrackedTemporary(previous);
                        node.TemporaryArchive = owned;
                        archivePath = owned.Path;
                        internalPath = string.Empty;
                    }
                    entries = await ReadArchiveAsync(
                        archivePath,
                        password => _archiveService.GetArchiveContentsAsync(archivePath, internalPath.Trim('/'), password),
                        token,
                        browse: true).ConfigureAwait(false);
                }
                else if (string.Equals(Path.GetExtension(node.Entry.FullPath), ".zip", StringComparison.OrdinalIgnoreCase))
                {
                    var children = ReadZipEntriesSync(node.Entry.FullPath, node);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_mounted || token.IsCancellationRequested || _cleanupClosed) return;
                        node.Children = children;
                        node.HasChildren = children.Count > 0;
                        if (children.Count == 0) node.IsExpanded = false;
                        node.IsLoading = false;
                        RebuildVisibleNodes();
                        if (_mounted) Invalidate();
                    });
                    return;
                }
                else
                {
                    entries = null;
                }
            }
            else if (_fileService != null)
            {
                entries = await _fileService.GetDirectoryContentsAsync(node.Entry.FullPath).ConfigureAwait(false);
            }
            else
            {
                entries = [];
            }

            if (token.IsCancellationRequested || _cleanupClosed)
                return;

            if (entries == null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_mounted || token.IsCancellationRequested) return;
                    if (node.TemporaryArchive is { } temp)
                    {
                        node.TemporaryArchive = null;
                        ReleaseTrackedTemporary(temp);
                    }
                    node.Error = LocalizationText.Get("preview.tree.retry");
                    node.IsLoading = false;
                    node.IsExpanded = false;
                    RebuildVisibleNodes();
                    Invalidate();
                });
                return;
            }

            var nodes = entries
                .Where(ShouldShowEntry)
                .OrderByDescending(e => e.IsDirectory)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxSplitItems)
                .Select(e => new PreviewNode(e, node, !e.IsDirectory && IsArchiveFile(e.Name)))
                .ToList();

            Dispatcher.UIThread.Post(() =>
            {
                if (!_mounted || token.IsCancellationRequested || _cleanupClosed) return;
                node.Children = nodes;
                node.HasChildren = nodes.Count > 0;
                if (nodes.Count == 0) node.IsExpanded = false;
                node.IsLoading = false;
                RebuildVisibleNodes();
                if (_mounted && ReferenceEquals(node, _rootNode) && ReferenceEquals(_selectedNode, node)
                    && nodes.FirstOrDefault() is { } first)
                    SelectTreeNode(first);
                else if (_mounted) Invalidate();
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_mounted || token.IsCancellationRequested) return;
                    node.Error = LocalizationText.Get("preview.tree.read-error", ex.Message);
                    node.IsLoading = false;
                    if (_mounted) Invalidate();
                });
            }
        }
        finally
        {
            if (ReferenceEquals(node.Load, load))
                node.Load = null;
            Dispatcher.UIThread.Post(() =>
            {
                if (node.IsLoading && (ReferenceEquals(node.Load, null) || ReferenceEquals(node.Load, load)))
                {
                    node.IsLoading = false;
                    if (_mounted && !_cleanupClosed) Invalidate();
                }
            });
            load.Dispose();
        }
    }

    private async Task ExtractAndPreviewNodeAsync(PreviewNode node)
    {
        var version = _previewVersion;
        CancelNodeExtraction();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _nodeExtractionCts = cts;
        var token = cts.Token;
        try
        {
            var (archivePath, entryKey) = ArchivePathHelper.Parse(node.Entry.FullPath);
            OwnedTemporaryFile? extracted = null;
            if (_archiveService != null)
            {
                extracted = await ExtractArchiveEntryAsync(archivePath, entryKey, token).ConfigureAwait(false);
            }
            else if (string.Equals(Path.GetExtension(archivePath), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                extracted = ExtractZipEntryToTemp(archivePath, entryKey);
            }

            if (extracted is not { } owned) return;
            if (token.IsCancellationRequested || _cleanupClosed || !_mounted
                || version != _previewVersion || !ReferenceEquals(_selectedNode, node))
            {
                ReleaseOwnedTemporary(owned);
                return;
            }
            if (!TrackTemporaryFile(owned))
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (!_mounted || token.IsCancellationRequested || _cleanupClosed
                    || !ReferenceEquals(_selectedNode, node) || version != _previewVersion)
                {
                    ReleaseTrackedTemporary(owned);
                    return;
                }
                if (node.ExtractedTempFile is { } previous && previous != owned)
                    ReleaseTrackedTemporary(previous);
                node.ExtractedTempFile = owned;
                _selectedExtractedPath = owned.Path;
                KickoffAsyncPreviewLoad(node.Entry, owned.Path);
                Invalidate();
            });
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            if (ReferenceEquals(_nodeExtractionCts, cts))
                _nodeExtractionCts = null;
            cts.Dispose();
        }
    }

    private async Task<OwnedTemporaryFile?> ExtractArchiveEntryAsync(string archivePath, string entryKey, CancellationToken token)
    {
        var service = _archiveService;
        if (service == null) return null;
        var extracted = await ReadArchiveAsync(
            archivePath,
            password => service is ArchiveService svc
                ? svc.ExtractEntryToTempAsync(archivePath, entryKey, password, token)
                : service.ExtractEntryToTempAsync(archivePath, entryKey, password),
            token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(extracted))
            return null;
        var owned = new OwnedTemporaryFile(extracted, service, null);
        if (token.IsCancellationRequested)
        {
            ReleaseOwnedTemporary(owned);
            return null;
        }
        return owned;
    }

    private async Task<T?> ReadArchiveAsync<T>(string path, Func<string?, Task<T>> read, CancellationToken token, bool browse = false) where T : class
    {
        if (_archiveService == null) return null;
        try
        {
            return await ArchivePasswordAccess.ReadAsync(
                _archiveService,
                path,
                read,
                PasswordPrompt,
                token,
                browse,
                _archivePasswords.GetValueOrDefault(path),
                password => _archivePasswords[path] = password,
                checkEncryption: browse && PasswordPrompt != null).ConfigureAwait(false);
        }
        catch { return null; }
    }

    private List<PreviewNode> ReadDirectoryEntriesSync(string path, PreviewNode parent)
    {
        var list = new List<PreviewNode>();
        var hideDotFiles = _settingsService?.Get("HideDotFiles", true) ?? true;
        var hideDotFolders = _settingsService?.Get("HideDotFolders", true) ?? true;
        var hideSystemFiles = _settingsService?.Get("HideSystemFiles", true) ?? true;
        try
        {
            var sorted = Directory.EnumerateFileSystemEntries(path)
                .Select(p => (Path: p, Name: Path.GetFileName(p), IsDir: Directory.Exists(p)))
                .Where(x => FastFileListView.ShouldIncludeTreeEntry(x.Name, x.IsDir, hideDotFiles, hideDotFolders, hideSystemFiles))
                .OrderByDescending(x => x.IsDir)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxSplitItems);
            foreach (var x in sorted)
            {
                long size = 0;
                if (!x.IsDir) { try { size = new FileInfo(x.Path).Length; } catch { } }
                var isApp = x.IsDir && x.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
                var entry = new FileSystemEntry
                {
                    FullPath = x.Path,
                    Name = x.Name,
                    Extension = x.IsDir ? "" : Path.GetExtension(x.Name),
                    IsDirectory = x.IsDir,
                    Size = size,
                    IconKey = isApp ? "app-bundle" : x.IsDir ? "folder" : FileIconResolver.ResolveIconKey(Path.GetExtension(x.Name), x.Name)
                };
                list.Add(new PreviewNode(entry, parent, !x.IsDir && IsArchiveFile(x.Name)));
            }
        }
        catch { }
        return list;
    }

    private List<PreviewNode> ReadZipEntriesSync(string zipPath, PreviewNode parent)
    {
        var list = new List<PreviewNode>();
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var raw = archive.Entries
                .Select(e =>
                {
                    var isDir = string.IsNullOrEmpty(e.Name) && e.FullName.EndsWith('/');
                    var cleanName = isDir ? Path.GetFileName(e.FullName.TrimEnd('/')) : e.Name;
                    return (Entry: e, IsDir: isDir, CleanName: cleanName);
                })
                .Where(x => !string.IsNullOrEmpty(x.CleanName)
                            && !x.CleanName.StartsWith("__MACOSX", StringComparison.Ordinal)
                            && !x.Entry.FullName.StartsWith("__MACOSX/", StringComparison.Ordinal))
                .OrderByDescending(x => x.IsDir)
                .ThenBy(x => x.CleanName, StringComparer.OrdinalIgnoreCase)
                .Take(MaxSplitItems);
            foreach (var x in raw)
            {
                var entry = new FileSystemEntry
                {
                    FullPath = ArchivePathHelper.Build(zipPath, x.Entry.FullName),
                    Name = x.CleanName,
                    Extension = x.IsDir ? "" : Path.GetExtension(x.CleanName),
                    IsDirectory = x.IsDir,
                    Size = x.Entry.Length
                };
                list.Add(new PreviewNode(entry, parent, isArchive: false, compressedSize: x.Entry.CompressedLength, isZipFallback: true));
            }
        }
        catch { }
        return list;
    }

    private static OwnedTemporaryFile? ExtractZipEntryToTemp(string zipPath, string entryKey)
    {
        string? root = null;
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entry = archive.GetEntry(entryKey);
            if (entry == null || string.IsNullOrEmpty(entry.Name)) return null;
            root = ArchiveTemporaryPath.CreateRoot(Path.GetTempPath());
            Directory.CreateDirectory(root);
            var dst = Path.Combine(root, Path.GetFileName(entry.Name));
            entry.ExtractToFile(dst, overwrite: true);
            return new OwnedTemporaryFile(dst, null, root);
        }
        catch
        {
            if (root != null) TryDeleteSelfOwnedTemporaryRoot(root);
            return null;
        }
    }

    private void OpenSplitNodeExternally(PreviewNode node)
    {
        if (OnOpenEntry != null)
        {
            OnOpenEntry(node.Entry.FullPath, node.Entry.IsDirectory || node.IsArchive);
            _onClose();
            return;
        }
        var p = GetLocalPath(node.Entry.FullPath);
        if (p != null && App.Services?.GetService<IApplicationLauncherService>() is { } launcher)
            _ = launcher.OpenFileAsync(p);
    }

    private bool ShouldShowEntry(FileSystemEntry entry)
    {
        if (_settingsService?.Get("HideSystemFiles", true) == true
            && (entry.Name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase)
                || entry.Name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (_settingsService?.Get("HideDotFiles", true) == true
            && !entry.IsDirectory && entry.Name.StartsWith('.'))
            return false;
        if (_settingsService?.Get("HideDotFolders", true) == true
            && entry.IsDirectory && entry.Name.StartsWith('.'))
            return false;
        return true;
    }

    // ── Async Preview Loading (Images + Live WASM Preview Plugins) ──

    private void KickoffAsyncPreviewLoad(FileSystemEntry entry, string? localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)) return;
        var key = $"{entry.FullPath}|{localPath}";
        if (string.Equals(_activePreviewKey, key, StringComparison.Ordinal)) return;

        CancelPreviewAsync();
        _activePreviewKey = key;
        var version = _previewVersion;
        var cts = _previewCts = new CancellationTokenSource();
        var token = cts.Token;
        var ext = PreviewFileClassifier.GetExtension(entry);

#if WINDOWS
        if (CanUseWindowsShell(entry, localPath, ext)) return;
#endif
        if (IsImageFormat(entry, ext))
        {
            _ = LoadImageAsync(localPath, ext, version, token);
        }
        else if (HasMatchingPluginPreviewProvider(entry))
        {
            _ = TryOpenPluginPreviewAsync(entry, localPath, version, token);
        }
        else if (!IsOfficeOrQuickLookFormat(ext)
                 && !PreviewFileClassifier.IsPdf(ext)
                 && !PreviewFileClassifier.IsVideo(entry)
                 && !PreviewFileClassifier.IsAudio(entry)
                 && !PreviewFileClassifier.IsDiff(entry)
                 && !IsTextOrMarkdown(entry, ext)
                 && (!MindMapReader.Supports(ext) || _forceTextForMindMap))
        {
            _ = TryOpenPluginPreviewAsync(entry, localPath, version, token);
        }
    }

    private static bool HasMatchingPluginPreviewProvider(FileSystemEntry entry)
    {
        var registry = App.Services?.GetService<PreviewPluginProviderRegistry>();
        return registry != null && registry.Match(entry).Count > 0;
    }

    private async Task LoadImageAsync(string path, string ext, int version, CancellationToken token)
    {
        try
        {
            var bmp = await AwPreviewImageLoader.LoadPreviewImageAsync(path, ext, _isCompactPreview ? 720 : 1800, _thumbnailService, token)
                .ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (!_mounted || token.IsCancellationRequested || version != _previewVersion)
                {
                    bmp?.Dispose();
                    return;
                }
                _imageLoadAttempted = true;
                SetLoadedBitmap(bmp);
                Invalidate();
            });
        }
        catch (OperationCanceledException) { }
        catch
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_mounted || token.IsCancellationRequested || version != _previewVersion) return;
                _imageLoadAttempted = true;
                Invalidate();
            });
        }
    }

    private async Task TryOpenPluginPreviewAsync(FileSystemEntry entry, string previewPath, int version, CancellationToken token)
    {
        if (_pluginProbeDone) return;
        _pluginProbeDone = true;

        var registry = App.Services?.GetService<PreviewPluginProviderRegistry>();
        var pluginManager = App.Services?.GetService<PluginManager>();
        if (registry == null || pluginManager == null) return;

        var providers = registry.Match(entry);
        if (providers.Count == 0) return;

        FileInfo fileInfo;
        try { fileInfo = new FileInfo(previewPath); }
        catch { return; }
        if (!fileInfo.Exists) return;

        var scaling = App.DesktopLifetime.MainWindow?.RenderScaling ?? 2.0;
        var hostRect = _pluginHostRef.Current?.GetBoundingClientRect() ?? default;
        var fallbackW = _isCompactPreview ? 480.0 : 960.0;
        var fallbackH = _isCompactPreview ? 360.0 : 720.0;
        var vpW = (int)Math.Ceiling(Math.Max(hostRect.Width > 1f ? hostRect.Width : fallbackW, 200.0) * scaling);
        var vpH = (int)Math.Ceiling(Math.Max(hostRect.Height > 1f ? hostRect.Height : fallbackH, 160.0) * scaling);
        var culture = LocalizationService.Current?.Culture.Name ?? "zh-CN";
        var isDark = ThemeStylesheet.IsDark;

        foreach (var provider in providers)
        {
            if (token.IsCancellationRequested || version != _previewVersion || !_mounted)
                return;
            if (PreviewSessionCoordinator.IsFileTooLargeForPreview(entry, previewPath, provider.MaxFileBytes))
                return;

            // 1. Prefer interactive A2UI v2 surface (rendered via AwPluginSurfaceView)
            if (provider.SupportsSurface)
            {
                PluginSession? session = null;
                try
                {
                    var files = new[] { new PluginFile(previewPath) };
                    session = await pluginManager.OpenSurfaceSessionAsync(provider.PluginId, files, token).ConfigureAwait(false);
                    var sessionId = Guid.NewGuid().ToString("N");
                    var inv = new PluginInvocation(sessionId, provider.ProviderId, files, session.WorkDirectory)
                    {
                        Culture = culture
                    };
                    var surfaceMode = _isCompactPreview && provider.SupportsCompactSurface ? "compact" : "full";
                    var payload = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    {
                        ["mode"] = JsonSerializer.SerializeToElement(surfaceMode, PluginJsonContext.Default.String),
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
                        if (!_mounted || token.IsCancellationRequested || version != _previewVersion)
                        {
                            _ = capturedSession.DisposeAsync();
                            return;
                        }
                        DisposeLivePluginViews();
                        _liveSurfaceSession = capturedSession;
                        // SuperPreviewView explicitly owns and disposes _liveSurfaceSession once.
                        _livePluginSurfaceView = new AwPluginSurfaceView(capturedSession, inv, schema, ownsSession: false, showHeader: false, token);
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

            // 2. Stateless WASM paged PNG renderer
            var docKey = AwPreviewDiskCache.ComputeDocumentKey(
                provider.PluginId,
                provider.PluginVersion,
                previewPath,
                fileInfo.Length,
                fileInfo.LastWriteTimeUtc.Ticks);
            var pagedSessionId = Guid.NewGuid().ToString("N");
            var diskCache = AwPreviewDiskCache.Default;

            PluginPreviewOpenResult? openResult = null;
            if (!diskCache.TryGetMetadata(
                    provider.PluginId,
                    docKey,
                    previewPath,
                    PluginJsonContext.Default.PluginPreviewOpenResult,
                    out openResult))
            {
                try
                {
                    openResult = await pluginManager.PreviewPool.RunAsync(provider.PluginId, async (backend, _) =>
                    {
                        var file = backend.StageInput(pagedSessionId, previewPath, provider.MaxFileBytes);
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
                            previewPath,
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
                if (!_mounted || token.IsCancellationRequested || version != _previewVersion) return;
                DisposeLivePluginViews();
                _livePluginPagedView = new PluginPagedPreviewView(
                    provider,
                    pluginManager.PreviewPool,
                    diskCache,
                    entry,
                    previewPath,
                    fileInfo.Length,
                    fileInfo.LastWriteTimeUtc.Ticks,
                    pagedSessionId,
                    capturedResult,
                    _previewCoordinator,
                    compact: _isCompactPreview);
                Invalidate();
            });
            return;
        }
    }

    // ── Format View Builders ──

    private Node? BuildImageNode(string fullPath, string ext, bool dark)
    {
        ImageSource? src = null;
        if (_loadedBitmap?.NativeBitmap is { } awBmp)
            src = ImageSource.FromBitmap(awBmp);
        else if (AwPreviewImageLoader.IsDirectRasterExtension(ext))
            src = ImageSource.FromFile(fullPath);
        else if (_imageLoadAttempted)
            return null;
        else
            return new Div
            {
                Style = "display:flex;align-items:center;justify-content:center;color:var(--text-muted);font-size:13px;",
                Children = { new Span(LocalizationText.Get("preview.loading")) }
            };

        var rotateCss = _rotationDegrees != 0
            ? $"transform:rotate({_rotationDegrees}deg);transition:transform 160ms ease;"
            : "transition:transform 160ms ease;";
        var checkerboard = EffectiveCheckerboard(ext);

        if (!checkerboard)
        {
            return new Image
            {
                Source = src,
                Style = _zoomed
                    ? $"max-width:none;max-height:none;width:160%;border-radius:8px;box-shadow:var(--shadow-card);cursor:zoom-out;{rotateCss}"
                    : $"max-width:100%;max-height:100%;object-fit:contain;border-radius:8px;box-shadow:var(--shadow-card);cursor:zoom-in;{rotateCss}",
                OnClick = e => { e.StopPropagation(); if (e.ClickCount >= 2) { _zoomed = !_zoomed; Invalidate(); } }
            };
        }

        return new Div
        {
            Style = $"max-width:100%;max-height:100%;display:flex;align-items:center;justify-content:center;padding:12px;border-radius:10px;box-shadow:var(--shadow-card);{BuildCheckerboardCss(dark)}{rotateCss}",
            OnClick = e => { e.StopPropagation(); if (e.ClickCount >= 2) { _zoomed = !_zoomed; Invalidate(); } },
            Children =
            {
                new Image
                {
                    Source = src,
                    Style = _zoomed
                        ? "max-width:none;max-height:none;width:160%;border-radius:4px;cursor:zoom-out;"
                        : "max-width:100%;max-height:100%;object-fit:contain;border-radius:4px;cursor:zoom-in;"
                }
            }
        };
    }

    private Node BuildMediaCard(FileSystemEntry entry, string ext, bool dark, string? note, bool showInlinePlay)
    {
        var isAudio = PreviewFileClassifier.IsAudio(entry);
        var cardBg = dark ? "rgba(255,255,255,0.06)" : "var(--dialog-group-bg)";
        var iconBg = isAudio
            ? (dark ? "rgba(129,140,248,0.18)" : "rgba(99,102,241,0.12)")
            : (dark ? "rgba(96,165,250,0.18)" : "rgba(36,99,212,0.10)");
        var iconFg = isAudio ? (dark ? "#A5B4FC" : "#4F46E5") : (dark ? "#93C5FD" : "#2463D4");
        var badge = ext.TrimStart('.').ToUpperInvariant();

        var card = new Div
        {
            Style = _isCompactPreview
                ? $"width:320px;max-width:94%;padding:20px 18px;border-radius:12px;background:{cardBg};box-shadow:var(--shadow-card);display:flex;flex-direction:column;align-items:center;gap:10px;"
                : $"width:380px;max-width:90%;padding:28px 26px;border-radius:16px;background:{cardBg};box-shadow:var(--shadow-card);display:flex;flex-direction:column;align-items:center;gap:14px;"
        };
        card.Children.Add(new Div
        {
            Style = $"width:76px;height:76px;border-radius:20px;background:{iconBg};display:flex;align-items:center;justify-content:center;",
            Children = { FluentIcon.Create(isAudio ? AppIcons.FileAudio : AppIcons.FileVideo, 36, iconFg) }
        });
        card.Children.Add(new Span(entry.Name)
        {
            Style = "font-size:15px;font-weight:600;color:var(--text-primary);text-align:center;max-width:100%;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });
        card.Children.Add(new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-wrap:wrap;justify-content:center;",
            Children =
            {
                new Span(string.IsNullOrEmpty(badge) ? "MEDIA" : badge)
                {
                    Style = "padding:2px 8px;border-radius:999px;background:var(--interaction-selected);color:var(--accent);font-size:10.5px;font-weight:600;"
                },
                new Span(isAudio ? "音频文件" : "视频文件") { Style = "font-size:12px;color:var(--text-muted);" },
                new Span("·") { Style = "font-size:12px;color:var(--text-muted);opacity:0.5;" },
                new Span(FormatBytes(entry.Size)) { Style = "font-size:12px;color:var(--text-muted);" }
            }
        });
        if (!string.IsNullOrWhiteSpace(entry.ModifiedText))
        {
            card.Children.Add(new Span($"修改时间：{entry.ModifiedText}")
            {
                Style = "font-size:11.5px;color:var(--text-muted);"
            });
        }
        if (!string.IsNullOrWhiteSpace(note))
        {
            card.Children.Add(new Span(note)
            {
                Style = "font-size:11.5px;color:var(--text-muted);text-align:center;"
            });
        }
        var btnRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;" };
        if (showInlinePlay)
        {
            btnRow.Children.Add(GlobalControls.Button("在此播放", () =>
            {
                _inlineQuickLookForAudio = true;
                Invalidate();
            }, "secondary", compact: true, iconPath: AppIcons.Play, iconSize: 13));
        }
        btnRow.Children.Add(GlobalControls.Button("播放 / 打开", OpenExternally, "primary", compact: true, iconPath: AppIcons.Play, iconSize: 13, title: "使用默认播放器打开"));
        card.Children.Add(btnRow);
        return card;
    }

    private Div BuildDiffBody(string path, bool hasStepChevrons)
    {
        string text;
        var truncated = false;
        try
        {
            (text, truncated) = ReadBoundedText(path, MaxDiffPreviewChars);
            _loadedPreviewText = text;
        }
        catch (Exception ex) { text = ex.Message; }

        var wrap = new Div
        {
            Style = hasStepChevrons
                ? "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;padding:0 54px;"
                : "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;"
        };
        wrap.Children.Add(AwCoreDialogs.BuildDiffViewer(text));
        if (truncated)
        {
            wrap.Children.Add(new Span($"差异内容较长，仅预览前 {MaxDiffPreviewChars:N0} 个字符")
            {
                Style = "padding:6px 12px;font-size:11px;color:var(--text-muted);text-align:center;border-top:1px solid var(--dialog-divider);"
            });
        }
        return wrap;
    }

    private Div BuildMarkdownBody(string path, bool dark, bool hasStepChevrons)
    {
        string md;
        try
        {
            (md, _) = ReadBoundedText(path, MaxMarkdownPreviewChars);
            _loadedPreviewText = md;
        }
        catch (Exception ex) { md = ex.Message; }
        return BuildMarkdownTextNode(md, Path.GetDirectoryName(path), dark, hasStepChevrons, _isCompactPreview);
    }

    private static Div BuildMarkdownTextNode(string md, string? imageBaseDir, bool dark, bool hasStepChevrons, bool compact = false)
    {
        var padX = compact ? 14 : (hasStepChevrons ? 60 : 32);
        var padY = compact ? 10 : 20;
        return new Div
        {
            Style = $"flex:1;min-height:0;display:flex;flex-direction:column;padding:{padY}px {padX}px;overflow:auto;align-items:stretch;justify-content:flex-start;",
            Children =
            {
                new global::AwA.Arc.Markdown
                {
                    Text = md,
                    FontSize = compact ? 12.5 : 14,
                    StyleOverride = StreamMark.AwAUI.Rendering.MarkdownStyle.Default(dark),
                    UseMonarchHighlighting = true,
                    ImageBaseUri = imageBaseDir,
                    InlineStyle = "width:100%;"
                }
            }
        };
    }

    private Div BuildTextBody(string path, bool hasStepChevrons)
    {
        string text;
        var truncated = false;
        try
        {
            (text, truncated) = ReadBoundedText(path, MaxTextPreviewChars);
            _loadedPreviewText = text;
        }
        catch (Exception ex) { text = ex.Message; }

        return BuildTextContent(text, truncated, hasStepChevrons, _isCompactPreview);
    }

    private static Div BuildTextContent(string text, bool truncated, bool hasStepChevrons, bool compact = false)
    {
        var shown = text.Length > MaxTextPreviewChars ? text[..MaxTextPreviewChars] + "\n…" : text;
        var padX = compact ? 10 : (hasStepChevrons ? 58 : 20);
        var padY = compact ? 10 : 16;
        var body = new Div
        {
            Style = $"flex:1;min-height:0;overflow:auto;padding:{padY}px {padX}px;display:flex;flex-direction:column;gap:8px;align-items:stretch;justify-content:flex-start;"
        };

        // Line-numbered monospace card keeping the full text inside a Span for crisp selection and tests.
        var linesCount = 1;
        for (var i = 0; i < shown.Length; i++)
            if (shown[i] == '\n') linesCount++;
        var lineNumbers = new StringBuilder(linesCount * 4);
        for (var i = 1; i <= Math.Min(linesCount, 5000); i++)
        {
            if (i > 1) lineNumbers.Append('\n');
            lineNumbers.Append(i);
        }

        var codeCard = new Div
        {
            Style = "width:100%;display:flex;flex-direction:row;align-items:flex-start;padding:14px 16px;border-radius:8px;background:var(--dialog-group-bg);gap:14px;"
        };
        codeCard.Children.Add(new Span(lineNumbers.ToString())
        {
            Style = "flex-shrink:0;min-width:28px;text-align:right;font-family:var(--font-mono);font-size:12px;line-height:1.55;color:var(--text-muted);opacity:0.6;white-space:pre;user-select:none;"
        });
        codeCard.Children.Add(new Span(shown)
        {
            Style = "flex:1;min-width:0;font-family:var(--font-mono);font-size:12px;line-height:1.55;color:var(--text-primary);white-space:pre-wrap;"
        });
        body.Children.Add(codeCard);

        if (truncated || text.Length > MaxTextPreviewChars)
        {
            body.Children.Add(new Span($"内容较长，仅预览前 {MaxTextPreviewChars:N0} 个字符")
            {
                Style = "font-size:11px;color:var(--text-muted);text-align:center;"
            });
        }
        return body;
    }

    private Div BuildFallbackView(FileSystemEntry entry, string? note)
    {
        var bmp = entry.IsDirectory
            ? SvgIconCache.GetFolderIcon(192)
            : SvgIconCache.GetFileIcon(entry.IconKey, entry.Extension, 192);
        var col = new Div { Style = "display:flex;flex-direction:column;align-items:center;gap:10px;" };
        var iconSize = _isCompactPreview ? 76 : 140;
        if (bmp.NativeBitmap is { } awBmp)
        {
            col.Children.Add(new Image
            {
                Source = ImageSource.FromBitmap(awBmp),
                Width = iconSize,
                Height = iconSize,
                Style = $"width:{iconSize}px;height:{iconSize}px;"
            });
        }
        col.Children.Add(new Span(entry.Name) { Style = "font-size:14px;font-weight:600;color:var(--text-primary);" });
        col.Children.Add(new Span($"{entry.KindText} · {entry.FormattedSize}") { Style = "font-size:12px;color:var(--text-muted);" });
        if (!string.IsNullOrWhiteSpace(note))
            col.Children.Add(new Span(note) { Style = "font-size:11.5px;color:var(--text-muted);text-align:center;max-width:420px;" });
        if (!entry.IsDirectory && !DistributionChannel.IsAppStore && _onFindPreviewPlugin != null)
        {
            var keyword = PreviewExtensionHelper.ToSearchKeyword(entry.FullPath);
            if (!string.IsNullOrEmpty(keyword))
            {
                col.Children.Add(GlobalControls.Button(
                    LocalizationText.Get("preview.plugin.find"),
                    () =>
                    {
                        _onClose();
                        _onFindPreviewPlugin(keyword);
                    },
                    "secondary",
                    compact: true));
            }
        }
        return col;
    }

    // ── Actions ──

    private async Task CopyCurrentImageAsync()
    {
        var clipboard = App.Services?.GetService<IClipboardService>();
        if (clipboard == null) return;
        try
        {
            byte[] bytes;
            if (_loadedBitmap != null)
            {
                using var ms = new MemoryStream();
                _loadedBitmap.Save(ms);
                bytes = ms.ToArray();
            }
            else
            {
                var p = _selectedExtractedPath ?? ActiveEntry.FullPath;
                if (!File.Exists(p)) return;
                bytes = await File.ReadAllBytesAsync(p).ConfigureAwait(false);
            }
            if (_rotationDegrees != 0)
                bytes = AwPreviewImageLoader.RotatePngBytes(bytes, _rotationDegrees);
            await clipboard.CopyImageAsync(bytes).ConfigureAwait(false);
            ToastManager.Show(LocalizationText.Get("file_gallery.copied_image"), "success");
        }
        catch (Exception ex)
        {
            ToastManager.Show(ex.Message, "error");
        }
    }

    private async Task CopyCurrentTextAsync()
    {
        if (_loadedPreviewText == null) return;
        var clipboard = App.Services?.GetService<IClipboardService>();
        if (clipboard == null) return;
        await clipboard.CopyTextAsync(_loadedPreviewText).ConfigureAwait(false);
        ToastManager.Show("已复制文本内容", "success");
    }

    private void OpenExternally()
    {
        var p = GetLocalPath(ActiveEntry.FullPath) ?? _selectedExtractedPath;
        if (p != null && App.Services?.GetService<IApplicationLauncherService>() is { } launcher)
            _ = launcher.OpenFileAsync(p);
    }

    private void RevealInFinder()
    {
        var p = GetLocalPath(_selectedNode?.RevealPath ?? ActiveEntry.FullPath);
        if (p != null && App.Services?.GetService<IApplicationLauncherService>() is { } launcher)
            _ = launcher.RevealInFinderAsync(p);
    }

    private async Task CopyPathAsync()
    {
        var text = _selectedNode?.DisplayPath ?? ActiveEntry.FullPath;
        if (App.Services?.GetService<IClipboardService>() is not { } clipboard) return;
        try
        {
            await clipboard.CopyTextAsync(text).ConfigureAwait(false);
            ToastManager.Show("已复制文件路径", "success");
        }
        catch (Exception ex)
        {
            ToastManager.Show($"复制失败：{ex.Message}", "error");
        }
    }

    // ── Helpers & Cleanup ──

    private bool EffectiveCheckerboard(string ext)
        => _checkerboardOverride ?? PreviewFileClassifier.IsTransparentImage(ext);

    private static bool IsImageFormat(FileSystemEntry entry, string ext)
        => AwPreviewImageLoader.IsAnyImageExtension(ext) || PreviewFileClassifier.IsImage(entry);

    private static bool IsOfficeOrQuickLookFormat(string ext)
        => (!PreviewFileClassifier.IsPdf(ext) && PreviewFileClassifier.IsDocument(ext))
           || AwQuickLookPreviewHost.IsExtraQuickLookExtension(ext);

    private static bool IsTextFormat(FileSystemEntry entry, string ext)
        => PreviewFileClassifier.IsText(entry)
           || ext is ".axaml" or ".xaml" or ".csproj" or ".sln" or ".props" or ".targets" or ".plist";

    private static bool IsTextOrMarkdown(FileSystemEntry entry, string ext)
        => ext is ".md" or ".markdown" or ".mdx" || IsTextFormat(entry, ext);

    private static string? GetLocalPath(string? path)
        => path != null && Path.IsPathFullyQualified(path) && !ArchivePathHelper.IsArchivePath(path) ? path : null;

    private static (string Text, bool Truncated) ReadBoundedText(string path, int maxChars)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buf = new char[maxChars + 1];
        var total = 0;
        while (total < buf.Length)
        {
            var read = reader.Read(buf, total, buf.Length - total);
            if (read == 0) break;
            total += read;
        }
        var truncated = total > maxChars;
        var text = new string(buf, 0, Math.Min(total, maxChars));
        return (truncated ? text + "\n…" : text, truncated);
    }

    private static (string Text, bool Truncated)? ReadZipEntryText(string zipPath, string entryFullName, int maxChars)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var e = archive.GetEntry(entryFullName);
            if (e == null) return null;
            using var stream = e.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buf = new char[maxChars + 1];
            var total = 0;
            while (total < buf.Length)
            {
                var read = reader.Read(buf, total, buf.Length - total);
                if (read == 0) break;
                total += read;
            }
            var truncated = total > maxChars;
            var text = new string(buf, 0, Math.Min(total, maxChars));
            return (truncated ? text + "\n…" : text, truncated);
        }
        catch { return null; }
    }

    private static string BuildCheckerboardCss(bool dark)
    {
        var baseColor = dark ? "#1E2128" : "#FFFFFF";
        var tileColor = dark ? "#2A2F38" : "#E6E8EC";
        return $"background-color:{baseColor};background-image:linear-gradient(45deg,{tileColor} 25%,transparent 25%),linear-gradient(-45deg,{tileColor} 25%,transparent 25%),linear-gradient(45deg,transparent 75%,{tileColor} 75%),linear-gradient(-45deg,transparent 75%,{tileColor} 75%);background-size:16px 16px;background-position:0 0,0 8px,8px -8px,-8px 0;";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.#} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
    }

    private void SetLoadedBitmap(global::Avalonia.Media.Imaging.Bitmap? next)
    {
        var prev = _loadedBitmap;
        _loadedBitmap = next;
        var delta = (next != null ? (long)next.PixelSize.Width * next.PixelSize.Height * 4L : 0L)
                    - (prev != null ? (long)prev.PixelSize.Width * prev.PixelSize.Height * 4L : 0L);
        if (delta != 0) _previewCoordinator.TrackBitmapBytes(delta);
        prev?.Dispose();
    }

    private void DisposeLoadedBitmap() => SetLoadedBitmap(null);

    private void DisposeLivePluginViews()
    {
        if (_livePluginPagedView != null)
        {
            var v = _livePluginPagedView;
            _livePluginPagedView = null;
            v.Dispose();
        }
        _livePluginSurfaceView = null;
        if (_liveSurfaceSession != null)
        {
            var s = _liveSurfaceSession;
            _liveSurfaceSession = null;
            _ = s.DisposeAsync();
        }
    }

    private bool TrackTemporaryFile(OwnedTemporaryFile file)
    {
        lock (_temporaryFilesGate)
        {
            if (!_cleanupClosed)
            {
                _temporaryFiles.Add(file);
                return true;
            }
        }
        ReleaseOwnedTemporary(file);
        return false;
    }

    private void ReleaseTrackedTemporary(OwnedTemporaryFile file)
    {
        bool tracked;
        lock (_temporaryFilesGate)
            tracked = _temporaryFiles.Remove(file);
        if (!tracked || ReleaseOwnedTemporary(file))
            return;
        lock (_temporaryFilesGate)
        {
            if (!_cleanupClosed)
                _temporaryFiles.Add(file);
        }
    }

    private void CleanupTemporaryFiles()
    {
        OwnedTemporaryFile[] files;
        lock (_temporaryFilesGate)
        {
            files = _temporaryFiles.ToArray();
            _temporaryFiles.Clear();
        }
        foreach (var file in files)
            ReleaseOwnedTemporary(file);
    }

    private void ReleaseNodeExtractedTemp(PreviewNode node)
    {
        if (node.ExtractedTempFile is not { } temp) return;
        node.ExtractedTempFile = null;
        ReleaseTrackedTemporary(temp);
    }

    private static bool ReleaseOwnedTemporary(OwnedTemporaryFile file)
    {
        if (file.Owner != null)
            return file.Owner.TryReleaseTemporaryPreviewFile(file.Path);
        if (string.IsNullOrWhiteSpace(file.SelfOwnedRoot)
            || !ArchiveTemporaryPath.Contains(file.SelfOwnedRoot, file.Path))
            return false;
        return TryDeleteSelfOwnedTemporaryRoot(file.SelfOwnedRoot);
    }

    private static bool TryDeleteSelfOwnedTemporaryRoot(string root)
    {
        if (!ArchiveTemporaryPath.IsOwnedGuidRoot(root, Path.GetTempPath()))
            return false;
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private void CancelNodeExtraction()
    {
        var cts = Interlocked.Exchange(ref _nodeExtractionCts, null);
        if (cts == null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private static void CancelNodeLoad(PreviewNode node)
    {
        var cts = Interlocked.Exchange(ref node.Load, null);
        if (cts == null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void CancelPreviewAsync()
    {
        _previewVersion++;
        _activePreviewKey = null;
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
    }

    private void CancelTagsAsync()
    {
        _tagCts?.Cancel();
        _tagCts?.Dispose();
        _tagCts = null;
    }
}
