using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace MacExplorer.AwAUI.Views.Dialogs;

/// <summary>
/// Shared 1:1 helpers for plugin icon resolution/caching, publisher verification badges,
/// and human-readable permission labels across AwSettingsView and AwPluginDetailDialog.
/// </summary>
public static class AwPluginIconHelper
{
    public const int MaxCustomPluginIconBytes = 50 * 1024;
    public const long MaxPluginIconPixels = 4_000_000;

    internal static readonly HttpClient SharedMarketHttp = PluginMarketClient.CreateHttpClient();
    private static readonly ConcurrentDictionary<string, byte[]?> IconBytesCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> RemoteIconLoads = new(StringComparer.Ordinal);

    public static void ClearCache()
    {
        IconBytesCache.Clear();
    }

    public static string ResolvePluginIconSvg(string? icon) => (icon ?? "").Trim().ToLowerInvariant() switch
    {
        "compare" or "split" => AppIcons.SplitVertical,
        "svn" => AppIcons.SvnTrunk,
        "image" => AppIcons.Image,
        "document" => AppIcons.NewFile,
        "pdf" => AppIcons.FilePdf,
        "table" => AppIcons.Table,
        "code" => AppIcons.Code,
        "video" => AppIcons.VideoClip,
        "audio" => AppIcons.Music,
        "compress" => AppIcons.Compress,
        "options" => AppIcons.Options,
        "apps" => AppIcons.Apps,
        _ => AppIcons.Convert
    };

    public static Div CreateIconBox(
        string? iconKey,
        int boxSize,
        int glyphSize,
        string? iconUrl = null,
        string? localIconPath = null,
        Action? onRemoteLoaded = null,
        Func<bool>? isAlive = null)
    {
        var radius = boxSize >= 44 ? 12 : 9;
        var box = new Div
        {
            Class = "plugin-icon-box",
            Style = $"width:{boxSize}px;height:{boxSize}px;border-radius:{radius}px;"
        };

        Div MakeImageBox(byte[] bytes, string cacheKey) => new()
        {
            Class = "plugin-icon-box",
            Style = $"width:{boxSize}px;height:{boxSize}px;border-radius:{radius}px;background:transparent;",
            Children =
            {
                new Image
                {
                    Source = ImageSource.FromBytes(bytes, cacheKey),
                    Width = boxSize,
                    Height = boxSize,
                    Style = $"width:{boxSize}px;height:{boxSize}px;object-fit:cover;display:block;border-radius:{radius}px;"
                }
            }
        };

        // Priority 1: Local icon file
        if (!string.IsNullOrWhiteSpace(localIconPath))
        {
            var local = TryLoadLocalIconBytes(localIconPath, out var localKey);
            if (local is { Length: > 0 })
                return MakeImageBox(local, localKey);
        }

        // Priority 2: Remote HTTPS icon URL
        if (!string.IsNullOrWhiteSpace(iconUrl) &&
            Uri.TryCreate(iconUrl.Trim(), UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps)
        {
            var url = uri.AbsoluteUri;
            if (IconBytesCache.TryGetValue(url, out var cached))
            {
                if (cached is { Length: > 0 })
                    return MakeImageBox(cached, url);
            }
            else if (onRemoteLoaded != null)
            {
                var task = LoadRemoteIconAsync(url, onRemoteLoaded, isAlive);
                GC.KeepAlive(task);
            }
        }

        // Priority 3: Fluent SVG glyph
        var glyphColor = ThemeStylesheet.IsDark ? "#60A5FA" : "#2463D4";
        box.Children.Add(FluentIcon.Create(ResolvePluginIconSvg(iconKey), glyphSize, glyphColor));
        return box;
    }

    public static bool ValidateIconBytes(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 } || bytes.Length >= MaxCustomPluginIconBytes)
            return false;
        try
        {
            using var encoded = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(encoded);
            if (codec == null) return false;
            return codec.Info.Width > 0 && codec.Info.Height > 0
                && (long)codec.Info.Width * codec.Info.Height <= MaxPluginIconPixels;
        }
        catch
        {
            return false;
        }
    }

    public static byte[]? TryLoadLocalIconBytes(string path, out string cacheKey)
    {
        cacheKey = "";
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length >= MaxCustomPluginIconBytes)
                return null;
            cacheKey = $"file:{path}|{info.LastWriteTimeUtc.Ticks}|{info.Length}";
            if (IconBytesCache.TryGetValue(cacheKey, out var cached))
                return cached;
            var bytes = File.ReadAllBytes(path);
            if (!ValidateIconBytes(bytes))
            {
                IconBytesCache[cacheKey] = null;
                return null;
            }
            IconBytesCache[cacheKey] = bytes;
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    private static async Task LoadRemoteIconAsync(string url, Action onRemoteLoaded, Func<bool>? isAlive)
    {
        try
        {
            var load = RemoteIconLoads.GetOrAdd(
                url,
                key => new Lazy<Task<byte[]?>>(() => FetchRemoteIconBytesAsync(key), LazyThreadSafetyMode.ExecutionAndPublication));
            byte[]? bytes;
            try { bytes = await load.Value.ConfigureAwait(false); }
            finally
            {
                if (RemoteIconLoads.TryGetValue(url, out var current) && ReferenceEquals(current, load))
                    RemoteIconLoads.TryRemove(url, out _);
            }
            if (bytes is not { Length: > 0 } || isAlive?.Invoke() == false) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (isAlive?.Invoke() == false) return;
                onRemoteLoaded();
            });
        }
        catch { }
    }

    private static async Task<byte[]?> FetchRemoteIconBytesAsync(string url)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await SharedMarketHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength is >= MaxCustomPluginIconBytes) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[8192];
            int n;
            while ((n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n >= MaxCustomPluginIconBytes) return null;
                ms.Write(buf, 0, n);
            }
            if (ms.Length == 0) return null;
            var bytes = ms.ToArray();
            if (!ValidateIconBytes(bytes))
            {
                IconBytesCache[url] = null;
                return null;
            }
            IconBytesCache[url] = bytes;
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    public static Div BuildPublisherBadge(
        string publisherName,
        bool isOfficial,
        string? reviewStatus,
        bool detailSize = false)
    {
        var row = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:{(detailSize ? 5 : 4)}px;min-width:0;"
        };
        var fontSize = detailSize ? "12px" : "11.5px";
        var iconSize = detailSize ? 13 : 12;

        if (isOfficial)
        {
            var successColor = ThemeStylesheet.IsDark ? "#5AC48A" : "#23784D";
            row.Children.Add(FluentIcon.Create(AppIcons.ShieldCheckmark, iconSize, successColor));
            row.Children.Add(new Span(PluginMarketClient.OfficialCommunityName)
            {
                Class = "plugin-official-text",
                Style = $"font-size:{fontSize};line-height:16px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            });
        }
        else
        {
            row.Children.Add(new Span(publisherName)
            {
                Style = $"font-size:{fontSize};line-height:16px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            });
            if (string.Equals(reviewStatus, "pending", StringComparison.OrdinalIgnoreCase))
            {
                var sep = detailSize ? "· " : "• ";
                row.Children.Add(new Span(sep + LocalizationText.Get("未审核"))
                {
                    Class = "plugin-pending-text",
                    Style = $"font-size:{(detailSize ? "12px" : "11px")};line-height:16px;white-space:nowrap;flex-shrink:0;"
                });
            }
        }
        return row;
    }

    public static string FormatPermissions(string[]? permissions)
    {
        if (permissions is not { Length: > 0 }) return LocalizationText.Get("无特殊权限");
        return string.Join("、", permissions.Select(p => p switch
        {
            PluginPermissions.FilesRead => LocalizationText.Get("读取所选文件"),
            PluginPermissions.FilesWriteOutput => LocalizationText.Get("生成新文件"),
            PluginPermissions.FilesModifyInPlace => LocalizationText.Get("原地修改文件"),
            PluginPermissions.Storage => LocalizationText.Get("插件配置存储"),
            PluginPermissions.Secrets => LocalizationText.Get("加密凭证存储"),
            PluginPermissions.Clipboard => LocalizationText.Get("读写剪贴板"),
            PluginPermissions.Network => LocalizationText.Get("访问网络"),
            PluginPermissions.ToolsHash => LocalizationText.Get("哈希计算"),
            PluginPermissions.ToolsZip => LocalizationText.Get("压缩与解压"),
            PluginPermissions.ToolsImage => LocalizationText.Get("图像处理与 EXIF"),
            PluginPermissions.ToolsPdf => LocalizationText.Get("PDF 工具"),
            PluginPermissions.ToolsDocument => LocalizationText.Get("文档转换"),
            PluginPermissions.ToolsMedia => LocalizationText.Get("音视频转换"),
            PluginPermissions.ToolsCanvas => LocalizationText.Get("2D 画布渲染"),
            PluginPermissions.ProcessExec => LocalizationText.Get("调用本机命令行工具"),
            PluginPermissions.WorkspacePick => LocalizationText.Get("选择并访问授权文件夹"),
            PluginPermissions.HostNavigation => LocalizationText.Get("打开目录与终端"),
            _ => p
        }));
    }

    public static void OpenExternalUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}

/// <summary>
/// 1:1 compact macOS Plugin Detail Dialog matching Views/Dialogs/PluginDetailDialog.cs.
/// Displays publisher verification, stats, install/update/like actions, metadata, SHA-256,
/// manifest-derived usage guide, async version history, and external platform links.
/// </summary>
public static class AwPluginDetailDialog
{
    public static long Show(
        PluginMarketItem item,
        InstalledPlugin? installed,
        Func<PluginMarketItem, Task>? onInstall,
        Func<PluginMarketItem, Task<PluginMarketLikeResponse?>>? onToggleLike,
        Func<string, CancellationToken, Task<PluginMarketDetailsResponse?>>? loadDetails,
        bool groupPluginMenus = false)
    {
        var title = item.Manifest.Name;
        return AwModalHost.Show(
            title,
            _ => new AwPluginDetailContent(item, installed, onInstall, onToggleLike, loadDetails, groupPluginMenus),
            width: 560,
            maxHeight: 680);
    }

    internal sealed class AwPluginDetailContent : global::AwAUI.UI.Component
    {
        private readonly PluginMarketItem _item;
        private readonly InstalledPlugin? _installed;
        private readonly Func<PluginMarketItem, Task>? _onInstall;
        private readonly Func<PluginMarketItem, Task<PluginMarketLikeResponse?>>? _onToggleLike;
        private readonly Func<string, CancellationToken, Task<PluginMarketDetailsResponse?>>? _loadDetails;
        private readonly bool _groupPluginMenus;
        private CancellationTokenSource? _cts;

        private bool _liked;
        private long _likeCount;
        private bool _liking;
        private bool _installing;
        private bool _installedNow;
        private bool _versionsLoaded;
        private PluginMarketVersionInfo[]? _versions;

        public AwPluginDetailContent(
            PluginMarketItem item,
            InstalledPlugin? installed,
            Func<PluginMarketItem, Task>? onInstall,
            Func<PluginMarketItem, Task<PluginMarketLikeResponse?>>? onToggleLike,
            Func<string, CancellationToken, Task<PluginMarketDetailsResponse?>>? loadDetails,
            bool groupPluginMenus)
        {
            _item = item;
            _installed = installed;
            _onInstall = onInstall;
            _onToggleLike = onToggleLike;
            _loadDetails = loadDetails;
            _groupPluginMenus = groupPluginMenus;
            _liked = item.Liked;
            _likeCount = item.LikeCount;
        }

        protected override void OnMount()
        {
            base.OnMount();
            _cts = new CancellationTokenSource();
            var task = LoadVersionHistoryAsync(_cts.Token);
            GC.KeepAlive(task);
        }

        protected override void OnUnmount()
        {
            var cts = Interlocked.Exchange(ref _cts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }
            base.OnUnmount();
        }

        private async Task LoadVersionHistoryAsync(CancellationToken ct)
        {
            if (_loadDetails == null)
            {
                _versionsLoaded = true;
                Dispatcher.UIThread.Post(() => { if (IsMounted) Invalidate(); });
                return;
            }
            try
            {
                var details = await _loadDetails(_item.Manifest.Id, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (ct.IsCancellationRequested || !IsMounted) return;
                    _versions = details?.Versions;
                    _versionsLoaded = true;
                    Invalidate();
                });
            }
            catch
            {
                if (ct.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (ct.IsCancellationRequested || !IsMounted) return;
                    _versionsLoaded = true;
                    Invalidate();
                });
            }
        }

        private void HandleLike()
        {
            if (_onToggleLike == null || _liking) return;
            _liking = true;
            Invalidate();
            var task = Task.Run(async () =>
            {
                try
                {
                    var updated = await _onToggleLike(_item).ConfigureAwait(false);
                    Dispatcher.UIThread.Post(() =>
                    {
                        _liking = false;
                        if (updated != null)
                        {
                            _liked = updated.Liked;
                            _likeCount = updated.LikeCount;
                        }
                        if (IsMounted) Invalidate();
                    });
                }
                catch
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        _liking = false;
                        if (IsMounted) Invalidate();
                    });
                }
            });
            GC.KeepAlive(task);
        }

        private void HandleInstall()
        {
            if (_onInstall == null || _installing) return;
            _installing = true;
            Invalidate();
            var task = Task.Run(async () =>
            {
                try
                {
                    await _onInstall(_item).ConfigureAwait(false);
                    var pm = App.Services?.GetService<PluginManager>();
                    var actuallyInstalled = pm == null || pm.Plugins.Any(p =>
                        string.Equals(p.Manifest.Id, _item.Manifest.Id, StringComparison.Ordinal) &&
                        string.Equals(p.Manifest.Version, _item.Manifest.Version, StringComparison.Ordinal));
                    Dispatcher.UIThread.Post(() =>
                    {
                        _installing = false;
                        if (actuallyInstalled)
                            _installedNow = true;
                        if (IsMounted) Invalidate();
                    });
                }
                catch
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        _installing = false;
                        if (IsMounted) Invalidate();
                    });
                }
            });
            GC.KeepAlive(task);
        }

        protected override Node Build()
        {
            var m = _item.Manifest;
            var dark = ThemeStylesheet.IsDark;
            bool sameVersion = _installedNow || (_installed != null && string.Equals(_installed.Manifest.Version, m.Version, StringComparison.Ordinal));
            bool hasUpdate = !_installedNow && _installed != null && !sameVersion;

            var body = new Div
            {
                Style = "display:flex;flex-direction:column;gap:14px;padding:12px 16px 16px 16px;"
            };

            // 1. Header summary card
            var headerCard = new Div
            {
                Class = "settings-group",
                Style = "padding:14px 16px;display:flex;flex-direction:column;gap:10px;"
            };
            var headerGrid = new Div
            {
                Style = "display:grid;grid-template-columns:auto minmax(0,1fr) auto;column-gap:14px;align-items:center;"
            };

            var iconBox = AwPluginIconHelper.CreateIconBox(
                m.Icon,
                boxSize: 52,
                glyphSize: 24,
                iconUrl: _item.IconUrl,
                localIconPath: _installed?.IconPath,
                onRemoteLoaded: () => { if (IsMounted) Invalidate(); },
                isAlive: () => IsMounted);
            headerGrid.Children.Add(iconBox);

            var titleStack = new Div { Style = "display:flex;flex-direction:column;gap:4px;min-width:0;" };
            titleStack.Children.Add(new Span(m.Name)
            {
                Style = "font-size:17px;line-height:22px;font-weight:600;color:var(--text-primary);word-break:break-word;"
            });
            titleStack.Children.Add(AwPluginIconHelper.BuildPublisherBadge(
                _item.EffectivePublisher, _item.IsOfficial, _item.ReviewStatus, detailSize: true));
            var statText = $"{PluginMarketClient.FormatCount(_item.InstallCount)} {LocalizationText.Get("在用")}  ·  {PluginMarketClient.CategoryLabel(_item.EffectiveCategory)}  ·  v{m.Version}  ·  {Math.Max(1, _item.Size / 1024)} KB";
            titleStack.Children.Add(new Span(statText)
            {
                Style = "font-size:12px;line-height:17px;color:var(--text-muted);"
            });
            headerGrid.Children.Add(titleStack);

            var headerActions = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;" };
            var likeBtn = new Div
            {
                Class = _liked
                    ? (_liking ? "btn secondary compact plugin-liked disabled" : "btn secondary compact plugin-liked")
                    : (_liking ? "btn secondary compact disabled" : "btn secondary compact"),
                OnClick = _liking ? null : _ => HandleLike()
            };
            likeBtn.Attributes["title"] = LocalizationText.Get("点赞好评");
            var heartColor = _liked
                ? (dark ? "#F07D87" : "#BF3B43")
                : (dark ? "#D1D5DB" : "#4B5563");
            likeBtn.Children.Add(FluentIcon.Create(_liked ? AppIcons.HeartFilled : AppIcons.Heart, 14, heartColor));
            likeBtn.Children.Add(new Span(PluginMarketClient.FormatCount(_likeCount))
            {
                Style = "font-size:12px;line-height:16px;"
            });
            headerActions.Children.Add(likeBtn);

            if (_onInstall != null)
            {
                var installLabel = sameVersion ? LocalizationText.Get("已安装")
                    : hasUpdate ? LocalizationText.Get("更新") : LocalizationText.Get("安装");
                var installVariant = sameVersion ? "secondary" : "primary";
                var installEnabled = !_installing && !sameVersion && (_installed == null || !_installed.IsBuiltIn);
                headerActions.Children.Add(GlobalControls.Button(
                    installLabel, HandleInstall, installVariant, compact: true, enabled: installEnabled));
            }
            headerGrid.Children.Add(headerActions);
            headerCard.Children.Add(headerGrid);

            var desc = !string.IsNullOrWhiteSpace(m.Description) ? m.Description : _item.EffectiveSummary;
            if (!string.IsNullOrWhiteSpace(desc))
            {
                headerCard.Children.Add(new Span(desc)
                {
                    Style = "font-size:13px;line-height:19px;color:var(--text-primary);white-space:pre-wrap;"
                });
            }

            if (m.Tags is { Length: > 0 })
            {
                var tagsWrap = new Div { Style = "display:flex;flex-direction:row;flex-wrap:wrap;gap:6px;" };
                foreach (var tag in m.Tags)
                {
                    tagsWrap.Children.Add(new Div
                    {
                        Class = "plugin-tag-pill",
                        Children = { new Span(tag) }
                    });
                }
                headerCard.Children.Add(tagsWrap);
            }
            body.Children.Add(headerCard);

            // 2. Metadata & permissions card
            var fields = new List<(string Label, string Value)>
            {
                (LocalizationText.Get("插件 ID"), m.Id),
                (LocalizationText.Get("运行时"), m.ApiVersion >= 3 ? $"WAMR Wasm (wasm32-wasip1 · API v{m.ApiVersion})" : $"{m.Platform} / {m.Architecture}"),
                (LocalizationText.Get("所需权限"), AwPluginIconHelper.FormatPermissions(m.Permissions)),
                (LocalizationText.Get("plugins.detail.pricing"), m.Paid
                    ? (m.TrialDays > 0 ? LocalizationText.Get("付费 · 试用 {0} 天", m.TrialDays) : LocalizationText.Get("付费"))
                    : LocalizationText.Get("免费")),
                ("SHA-256", _item.Sha256)
            };
            var previewExts = (_item.PreviewExtensions is { Length: > 0 }
                    ? _item.PreviewExtensions
                    : m.Contributions?.Previews?.SelectMany(p => p.Extensions).Distinct(StringComparer.Ordinal).ToArray())
                ?? [];
            if (previewExts.Length > 0)
                fields.Insert(2, (LocalizationText.Get("plugins.detail.preview_formats"), string.Join("  ", previewExts)));

            var infoGroup = new Div { Class = "settings-group" };
            foreach (var (label, value) in fields)
            {
                var isSha = label == "SHA-256";
                var row = new Div
                {
                    Class = "settings-row",
                    Style = "display:grid;grid-template-columns:96px minmax(0,1fr);column-gap:12px;align-items:start;padding:10px 16px;"
                };
                row.Children.Add(new Span(label)
                {
                    Style = "font-size:12px;line-height:20px;color:var(--text-muted);"
                });
                if (isSha && !string.IsNullOrEmpty(value))
                {
                    var rightSha = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:6px;min-width:0;" };
                    rightSha.Children.Add(new Span(value)
                    {
                        Style = "font-size:11px;line-height:18px;font-family:var(--font-mono);color:var(--text-primary);text-align:right;word-break:break-all;user-select:text;"
                    });
                    rightSha.Children.Add(GlobalControls.Button(null, () =>
                    {
                        var task = App.Services?.GetService<IClipboardService>()?.CopyTextAsync(value);
                        if (task != null) GC.KeepAlive(task);
                        ToastManager.Show("已复制 SHA-256", "success");
                    }, "ghost", iconPath: AppIcons.Copy, iconSize: 12, title: "复制 SHA-256", isIconOnly: true));
                    row.Children.Add(rightSha);
                }
                else
                {
                    row.Children.Add(new Span(value)
                    {
                        Style = "font-size:13px;line-height:20px;color:var(--text-primary);text-align:right;word-break:break-word;user-select:text;"
                    });
                }
                infoGroup.Children.Add(row);
            }
            body.Children.Add(infoGroup);

            // 2b. Usage guide section (auto-derived from manifest)
            var usage = PluginUsageGuide.Build(m, _groupPluginMenus);
            var usageSection = new Div { Style = "display:flex;flex-direction:column;gap:6px;" };
            usageSection.Children.Add(new Span(LocalizationText.Get("plugins.usage.section_title"))
            {
                Style = "font-size:12px;font-weight:600;color:var(--text-secondary);margin-left:2px;"
            });
            var usageGroup = new Div { Class = "settings-group" };
            if (usage.Entries.Count == 0)
            {
                usageGroup.Children.Add(new Div
                {
                    Class = "settings-row",
                    Style = "padding:10px 16px;",
                    Children =
                    {
                        new Span(LocalizationText.Get("plugins.usage.fallback"))
                        {
                            Style = "font-size:12px;line-height:18px;color:var(--text-muted);"
                        }
                    }
                });
            }
            else
            {
                foreach (var entry in usage.Entries)
                {
                    var stack = new Div { Style = "display:flex;flex-direction:column;gap:2px;width:100%;" };
                    stack.Children.Add(new Span(entry.Title)
                    {
                        Style = "font-size:13px;line-height:18px;font-weight:500;color:var(--text-primary);"
                    });
                    stack.Children.Add(new Span(LocalizationText.Get("plugins.usage.trigger_line", entry.HowToTrigger))
                    {
                        Style = "font-size:12px;line-height:17px;color:var(--text-muted);"
                    });
                    stack.Children.Add(new Span(LocalizationText.Get("plugins.usage.location_line", entry.WhereToFind))
                    {
                        Style = "font-size:12px;line-height:17px;color:var(--text-muted);"
                    });
                    if (!string.IsNullOrWhiteSpace(entry.FullFormats))
                    {
                        stack.Children.Add(new Span(LocalizationText.Get("plugins.usage.all_formats_line", entry.FullFormats))
                        {
                            Style = "font-size:11.5px;line-height:16px;color:var(--text-muted);"
                        });
                    }
                    usageGroup.Children.Add(new Div { Class = "settings-row", Style = "padding:10px 16px;", Children = { stack } });
                }
            }
            usageSection.Children.Add(usageGroup);
            body.Children.Add(usageSection);

            // 3. Version history section
            var versionsSection = new Div { Style = "display:flex;flex-direction:column;gap:6px;" };
            versionsSection.Children.Add(new Span(LocalizationText.Get("版本记录"))
            {
                Style = "font-size:12px;font-weight:600;color:var(--text-secondary);margin-left:2px;"
            });
            var versionsGroup = new Div { Class = "settings-group" };
            if (!_versionsLoaded)
            {
                versionsGroup.Children.Add(new Div
                {
                    Class = "settings-row",
                    Style = "padding:10px 16px;",
                    Children =
                    {
                        new Span(LocalizationText.Get("正在加载版本历史…"))
                        {
                            Style = "font-size:12px;color:var(--text-muted);"
                        }
                    }
                });
            }
            else if (_versions is { Length: > 0 })
            {
                foreach (var v in _versions)
                {
                    var stack = new Div { Style = "display:flex;flex-direction:column;gap:3px;width:100%;" };
                    var top = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;" };
                    top.Children.Add(new Span($"v{v.Version}")
                    {
                        Style = "font-size:13px;line-height:20px;font-weight:600;color:var(--text-primary);"
                    });
                    var dateText = v.PublishedAt?.ToLocalTime().ToString("yyyy-MM-dd") ?? "";
                    top.Children.Add(new Span($"{dateText} · {Math.Max(1, v.Size / 1024)} KB")
                    {
                        Style = "font-size:12px;line-height:18px;color:var(--text-muted);"
                    });
                    stack.Children.Add(top);
                    if (!string.IsNullOrWhiteSpace(v.Changelog))
                    {
                        stack.Children.Add(new Span(v.Changelog)
                        {
                            Style = "font-size:12px;line-height:18px;color:var(--text-muted);white-space:pre-wrap;"
                        });
                    }
                    versionsGroup.Children.Add(new Div { Class = "settings-row", Style = "padding:10px 16px;", Children = { stack } });
                }
            }
            else
            {
                var stack = new Div { Style = "display:flex;flex-direction:column;gap:3px;width:100%;" };
                stack.Children.Add(new Span($"v{m.Version} · {Math.Max(1, _item.Size / 1024)} KB")
                {
                    Style = "font-size:13px;font-weight:600;color:var(--text-primary);"
                });
                if (!string.IsNullOrWhiteSpace(m.Changelog))
                {
                    stack.Children.Add(new Span(m.Changelog)
                    {
                        Style = "font-size:12px;line-height:18px;color:var(--text-muted);white-space:pre-wrap;"
                    });
                }
                versionsGroup.Children.Add(new Div { Class = "settings-row", Style = "padding:10px 16px;", Children = { stack } });
            }
            versionsSection.Children.Add(versionsGroup);
            body.Children.Add(versionsSection);

            // 4. External links bar
            var linkRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;flex-wrap:wrap;"
            };
            var platformUrl = PluginMarketClient.OpenPlatformUrl + "?plugin=" + Uri.EscapeDataString(m.Id);
            linkRow.Children.Add(GlobalControls.Button(
                LocalizationText.Get("在 MacExplorer开放平台 查看 ↗"),
                () => AwPluginIconHelper.OpenExternalUrl(platformUrl),
                "ghost",
                compact: true));

            if (Uri.TryCreate(m.Homepage, UriKind.Absolute, out var homeUri) && homeUri.Scheme == "https")
            {
                linkRow.Children.Add(GlobalControls.Button(
                    LocalizationText.Get("项目主页 ↗"),
                    () => AwPluginIconHelper.OpenExternalUrl(homeUri.AbsoluteUri),
                    "ghost",
                    compact: true));
            }
            if (Uri.TryCreate(m.Repository, UriKind.Absolute, out var repoUri) && repoUri.Scheme == "https")
            {
                linkRow.Children.Add(GlobalControls.Button(
                    LocalizationText.Get("源码仓库 ↗"),
                    () => AwPluginIconHelper.OpenExternalUrl(repoUri.AbsoluteUri),
                    "ghost",
                    compact: true));
            }
            body.Children.Add(linkRow);
            return body;
        }
    }
}

/// <summary>
/// 1:1 read-only compact macOS-style usage guide dialog matching Views/Dialogs/PluginUsageDialog.cs.
/// </summary>
public static class AwPluginUsageDialog
{
    public static long Show(PluginManifest manifest, bool groupedInExtensions)
    {
        var displayName = manifest.Id == PluginManager.BuiltInId
            ? LocalizationText.Get(manifest.Name)
            : manifest.Name;
        var title = LocalizationText.Get("plugins.usage.dialog_title", displayName);
        return AwModalHost.Show(
            title,
            _ => BuildContent(manifest, groupedInExtensions),
            width: 480,
            maxHeight: 560);
    }

    internal static Div BuildContent(PluginManifest manifest, bool groupedInExtensions)
    {
        var summary = PluginUsageGuide.Build(manifest, groupedInExtensions);
        var body = new Div
        {
            Style = "display:flex;flex-direction:column;gap:12px;padding:12px 16px 16px 16px;"
        };

        var headerGroup = new Div { Class = "settings-group" };
        headerGroup.Children.Add(new Div
        {
            Class = "settings-row",
            Style = "padding:10px 16px;flex-direction:column;align-items:flex-start;gap:3px;",
            Children =
            {
                new Span(LocalizationText.Get("plugins.usage.entry_label"))
                {
                    Style = "font-size:11.5px;color:var(--text-muted);"
                },
                new Span(summary.EntryHint)
                {
                    Style = "font-size:13px;line-height:19px;font-weight:500;color:var(--text-primary);"
                }
            }
        });
        body.Children.Add(headerGroup);

        var section = new Div { Style = "display:flex;flex-direction:column;gap:6px;" };
        section.Children.Add(new Span(LocalizationText.Get("plugins.usage.section_title"))
        {
            Style = "font-size:12px;font-weight:600;color:var(--text-secondary);margin-left:2px;"
        });

        var listGroup = new Div { Class = "settings-group" };
        if (summary.Entries.Count == 0)
        {
            listGroup.Children.Add(new Div
            {
                Class = "settings-row",
                Style = "padding:10px 16px;",
                Children =
                {
                    new Span(LocalizationText.Get("plugins.usage.fallback"))
                    {
                        Style = "font-size:12px;line-height:18px;color:var(--text-muted);"
                    }
                }
            });
        }
        else
        {
            foreach (var entry in summary.Entries)
            {
                var stack = new Div { Style = "display:flex;flex-direction:column;gap:3px;width:100%;" };
                stack.Children.Add(new Span(entry.Title)
                {
                    Style = "font-size:13px;line-height:18px;font-weight:500;color:var(--text-primary);"
                });
                stack.Children.Add(new Span(LocalizationText.Get("plugins.usage.trigger_line", entry.HowToTrigger))
                {
                    Style = "font-size:12px;line-height:17px;color:var(--text-muted);"
                });
                stack.Children.Add(new Span(LocalizationText.Get("plugins.usage.location_line", entry.WhereToFind))
                {
                    Style = "font-size:12px;line-height:17px;color:var(--text-muted);"
                });
                if (!string.IsNullOrWhiteSpace(entry.FullFormats))
                {
                    stack.Children.Add(new Span(LocalizationText.Get("plugins.usage.all_formats_line", entry.FullFormats))
                    {
                        Style = "font-size:11.5px;line-height:16px;color:var(--text-muted);"
                    });
                }
                listGroup.Children.Add(new Div { Class = "settings-row", Style = "padding:10px 16px;", Children = { stack } });
            }
        }
        section.Children.Add(listGroup);
        body.Children.Add(section);
        return body;
    }
}
