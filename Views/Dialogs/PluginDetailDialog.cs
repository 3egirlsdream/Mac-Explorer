using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using MacExplorer.Assets;
using MacExplorer.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;

namespace MacExplorer.Views.Dialogs;

/// <summary>
/// Compact macOS-style plugin detail dialog displaying publisher verification, stats,
/// permissions, commands, version history, and actions (install/update/like/open platform).
/// </summary>
public sealed class PluginDetailDialog : DialogWindow
{
    private readonly PluginMarketItem _item;
    private readonly Func<PluginMarketItem, Task>? _onInstall;
    private readonly Func<PluginMarketItem, Task<PluginMarketLikeResponse?>>? _onToggleLike;
    private readonly Func<string, CancellationToken, Task<PluginMarketDetailsResponse?>>? _loadDetails;
    private readonly Func<string[]?, string> _formatPermissions;
    private readonly Func<string?, string> _resolveIconSvg;
    private readonly CancellationTokenSource _cts = new();

    private bool _liked;
    private long _likeCount;
    private readonly StackPanel _versionsHost = new() { Spacing = 0 };
    private readonly TextBlock _versionsStatus = new() { Classes = { "settings-description" }, Margin = new Thickness(16, 10) };

    public PluginDetailDialog(
        PluginMarketItem item,
        InstalledPlugin? installed,
        Func<PluginMarketItem, Task>? onInstall,
        Func<PluginMarketItem, Task<PluginMarketLikeResponse?>>? onToggleLike,
        Func<string, CancellationToken, Task<PluginMarketDetailsResponse?>>? loadDetails,
        Func<string[]?, string> formatPermissions,
        Func<string?, string> resolveIconSvg,
        bool groupPluginMenus = false)
    {
        _item = item;
        _onInstall = onInstall;
        _onToggleLike = onToggleLike;
        _loadDetails = loadDetails;
        _formatPermissions = formatPermissions;
        _resolveIconSvg = resolveIconSvg;
        _liked = item.Liked;
        _likeCount = item.LikeCount;

        var m = item.Manifest;
        Resources["TitleBarBackgroundBrush"] = Brushes.Transparent;
        Title = m.Name;
        TitleBarContent = new TextBlock { Text = Title, Classes = { "dialog-window-title", "centered" } };
        ToolTip.SetTip(TitleBarContent, Title);
        Width = 560;
        MinWidth = 420;
        MaxHeight = 680;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowTitleBarDivider = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Styles.Add(new DialogSettingsStyles());

        Closed += (_, _) =>
        {
            try { _cts.Cancel(); _cts.Dispose(); } catch { }
        };

        bool sameVersion = installed != null && string.Equals(installed.Manifest.Version, m.Version, StringComparison.Ordinal);
        bool hasUpdate = installed != null && !sameVersion;

        var body = new StackPanel { Spacing = 14, Margin = new Thickness(16, 12, 16, 16) };

        // 1. Header summary card
        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 14 };
        var iconBox = SettingsView.CreatePluginIconBox(m.Icon, 52, 24, item.IconUrl, installed?.IconPath);
        iconBox.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(iconBox, 0);

        var titleStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = m.Name,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        var authorRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (item.IsOfficial)
        {
            authorRow.Children.Add(new PathIcon
            {
                Data = Geometry.Parse(Icons.ShieldCheckmark),
                Width = 13,
                Height = 13,
                Classes = { "plugin-official-icon" },
                VerticalAlignment = VerticalAlignment.Center
            });
            authorRow.Children.Add(new TextBlock
            {
                Text = PluginMarketClient.OfficialCommunityName,
                Classes = { "plugin-official-text" },
                FontSize = 12,
                LineHeight = 16,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        else
        {
            authorRow.Children.Add(new TextBlock
            {
                Text = item.EffectivePublisher,
                Classes = { "settings-description" },
                LineHeight = 16,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (string.Equals(item.ReviewStatus, "pending", StringComparison.OrdinalIgnoreCase))
            {
                authorRow.Children.Add(new TextBlock
                {
                    Text = "· " + LocalizationText.Get("未审核"),
                    Classes = { "plugin-pending-text" },
                    FontSize = 12,
                    LineHeight = 16,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
        }
        titleStack.Children.Add(authorRow);

        var statText = $"{PluginMarketClient.FormatCount(item.InstallCount)} {LocalizationText.Get("在用")}  ·  {PluginMarketClient.CategoryLabel(item.EffectiveCategory)}  ·  v{m.Version}  ·  {Math.Max(1, item.Size / 1024)} KB";
        titleStack.Children.Add(new TextBlock
        {
            Text = statText,
            Classes = { "settings-description" },
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(titleStack, 1);

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var likeIcon = new PathIcon
        {
            Data = Geometry.Parse(_liked ? Icons.HeartFilled : Icons.Heart),
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center
        };
        var likeCountText = new TextBlock { Text = PluginMarketClient.FormatCount(_likeCount), LineHeight = 16, VerticalAlignment = VerticalAlignment.Center };
        var likeBtn = new AppButton
        {
            Classes = { "secondary", "compact" },
            VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { likeIcon, likeCountText }
            }
        };
        ToolTip.SetTip(likeBtn, LocalizationText.Get("点赞好评"));
        if (_liked) likeBtn.Classes.Add("plugin-liked");
        likeBtn.Click += async (_, _) =>
        {
            if (_onToggleLike == null) return;
            likeBtn.IsEnabled = false;
            try
            {
                var updated = await _onToggleLike(_item);
                if (updated != null)
                {
                    _liked = updated.Liked;
                    _likeCount = updated.LikeCount;
                    likeIcon.Data = Geometry.Parse(_liked ? Icons.HeartFilled : Icons.Heart);
                    likeCountText.Text = PluginMarketClient.FormatCount(_likeCount);
                    if (_liked) { if (!likeBtn.Classes.Contains("plugin-liked")) likeBtn.Classes.Add("plugin-liked"); }
                    else likeBtn.Classes.Remove("plugin-liked");
                }
            }
            finally { likeBtn.IsEnabled = true; }
        };
        headerActions.Children.Add(likeBtn);

        if (_onInstall != null)
        {
            var installBtn = new AppButton
            {
                Content = sameVersion ? LocalizationText.Get("已安装")
                    : hasUpdate ? LocalizationText.Get("更新") : LocalizationText.Get("安装"),
                Classes = { sameVersion ? "secondary" : "primary", "compact" },
                IsEnabled = !sameVersion && (installed == null || !installed.IsBuiltIn)
            };
            installBtn.Click += async (_, _) =>
            {
                installBtn.IsEnabled = false;
                try
                {
                    await _onInstall(_item);
                    installBtn.Content = LocalizationText.Get("已安装");
                    installBtn.Classes.Remove("primary");
                    if (!installBtn.Classes.Contains("secondary")) installBtn.Classes.Add("secondary");
                }
                catch { installBtn.IsEnabled = true; }
            };
            headerActions.Children.Add(installBtn);
        }
        Grid.SetColumn(headerActions, 2);

        headerGrid.Children.Add(iconBox);
        headerGrid.Children.Add(titleStack);
        headerGrid.Children.Add(headerActions);

        var headerStack = new StackPanel { Spacing = 10 };
        headerStack.Children.Add(headerGrid);
        var desc = !string.IsNullOrWhiteSpace(m.Description) ? m.Description : item.EffectiveSummary;
        if (!string.IsNullOrWhiteSpace(desc))
        {
            headerStack.Children.Add(new TextBlock
            {
                Text = desc,
                Classes = { "settings-label" },
                TextWrapping = TextWrapping.Wrap
            });
        }
        if (m.Tags is { Length: > 0 })
        {
            var tagsWrap = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var tag in m.Tags)
            {
                tagsWrap.Children.Add(new Border
                {
                    Classes = { "plugin-tag-pill" },
                    Margin = new Thickness(0, 0, 6, 4),
                    Child = new TextBlock { Text = tag, FontSize = 11 }
                });
            }
            headerStack.Children.Add(tagsWrap);
        }

        body.Children.Add(new Border
        {
            Classes = { "settings-group" },
            Padding = new Thickness(16, 14),
            Child = headerStack
        });

        // 2. Metadata & permissions group
        var infoRows = new StackPanel();
        var fields = new List<(string Label, string Value)>
        {
            (LocalizationText.Get("插件 ID"), m.Id),
            (LocalizationText.Get("运行时"), m.ApiVersion >= 3 ? $"WAMR Wasm (wasm32-wasip1 · API v{m.ApiVersion})" : $"{m.Platform} / {m.Architecture}"),
            (LocalizationText.Get("所需权限"), _formatPermissions(m.Permissions)),
            (LocalizationText.Get("plugins.detail.pricing"), m.Paid ? (m.TrialDays > 0 ? LocalizationText.Get("付费 · 试用 {0} 天", m.TrialDays) : LocalizationText.Get("付费")) : LocalizationText.Get("免费")),
            ("SHA-256", item.Sha256)
        };
        var previewExts = (item.PreviewExtensions is { Length: > 0 }
                ? item.PreviewExtensions
                : m.Contributions?.Previews?.SelectMany(p => p.Extensions).Distinct(StringComparer.Ordinal).ToArray())
            ?? [];
        if (previewExts.Length > 0)
            fields.Insert(2, (LocalizationText.Get("plugins.detail.preview_formats"), string.Join("  ", previewExts)));
        for (int i = 0; i < fields.Count; i++)
        {
            var (label, value) = fields[i];
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("96,*"), ColumnSpacing = 12 };
            var l = new TextBlock { Text = label, Classes = { "settings-description" }, LineHeight = 20, VerticalAlignment = VerticalAlignment.Top };
            var v = new SelectableTextBlock
            {
                Text = value,
                LineHeight = 20,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right,
                FontSize = label == "SHA-256" ? 11 : 13
            };
            Grid.SetColumn(l, 0);
            Grid.SetColumn(v, 1);
            row.Children.Add(l);
            row.Children.Add(v);
            var rowBorder = new Border { Classes = { "settings-row" }, Child = row };
            if (i < fields.Count - 1) rowBorder.Classes.Add("settings-divider");
            infoRows.Children.Add(rowBorder);
        }
        body.Children.Add(new Border { Classes = { "settings-group" }, Child = infoRows });

        // 2b. How to use section (auto-derived from manifest rules)
        var usage = PluginUsageGuide.Build(m, groupPluginMenus);
        var usageSection = new StackPanel { Spacing = 6 };
        usageSection.Children.Add(new TextBlock { Text = LocalizationText.Get("plugins.usage.section_title"), Classes = { "settings-section-title" } });
        var usageRows = new StackPanel();
        if (usage.Entries.Count == 0)
        {
            usageRows.Children.Add(new Border
            {
                Classes = { "settings-row" },
                Child = new TextBlock { Text = LocalizationText.Get("plugins.usage.fallback"), Classes = { "settings-description" }, TextWrapping = TextWrapping.Wrap }
            });
        }
        else
        {
            for (var i = 0; i < usage.Entries.Count; i++)
            {
                var entry = usage.Entries[i];
                var stack = new StackPanel { Spacing = 2 };
                stack.Children.Add(new TextBlock { Text = entry.Title, Classes = { "settings-label" }, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap });
                stack.Children.Add(new TextBlock { Text = LocalizationText.Get("plugins.usage.trigger_line", entry.HowToTrigger), Classes = { "settings-description" }, TextWrapping = TextWrapping.Wrap });
                stack.Children.Add(new TextBlock { Text = LocalizationText.Get("plugins.usage.location_line", entry.WhereToFind), Classes = { "settings-description" }, TextWrapping = TextWrapping.Wrap });
                if (!string.IsNullOrWhiteSpace(entry.FullFormats))
                    stack.Children.Add(new TextBlock { Text = LocalizationText.Get("plugins.usage.all_formats_line", entry.FullFormats), Classes = { "settings-description" }, FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
                var rowBorder = new Border { Classes = { "settings-row" }, Child = stack };
                if (i < usage.Entries.Count - 1) rowBorder.Classes.Add("settings-divider");
                usageRows.Children.Add(rowBorder);
            }
        }
        usageSection.Children.Add(new Border { Classes = { "settings-group" }, Child = usageRows });
        body.Children.Add(usageSection);

        // 3. Version history section
        var versionsSection = new StackPanel { Spacing = 6 };
        versionsSection.Children.Add(new TextBlock { Text = LocalizationText.Get("版本记录"), Classes = { "settings-section-title" } });
        _versionsStatus.Text = LocalizationText.Get("正在加载版本历史…");
        _versionsHost.Children.Add(_versionsStatus);
        versionsSection.Children.Add(new Border { Classes = { "settings-group" }, Child = _versionsHost });
        body.Children.Add(versionsSection);

        // 4. External links bar
        var linkRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var openPlatformBtn = new AppButton
        {
            Content = LocalizationText.Get("在 MacExplorer开放平台 查看 ↗"),
            Classes = { "ghost", "compact" }
        };
        var platformUrl = PluginMarketClient.OpenPlatformUrl + "?plugin=" + Uri.EscapeDataString(m.Id);
        openPlatformBtn.Click += (_, _) => OpenUrl(platformUrl);
        linkRow.Children.Add(openPlatformBtn);

        if (Uri.TryCreate(m.Homepage, UriKind.Absolute, out var homeUri) && homeUri.Scheme == "https")
        {
            var hpBtn = new AppButton { Content = LocalizationText.Get("项目主页 ↗"), Classes = { "ghost", "compact" } };
            hpBtn.Click += (_, _) => OpenUrl(homeUri.AbsoluteUri);
            linkRow.Children.Add(hpBtn);
        }
        if (Uri.TryCreate(m.Repository, UriKind.Absolute, out var repoUri) && repoUri.Scheme == "https")
        {
            var repoBtn = new AppButton { Content = LocalizationText.Get("源码仓库 ↗"), Classes = { "ghost", "compact" } };
            repoBtn.Click += (_, _) => OpenUrl(repoUri.AbsoluteUri);
            linkRow.Children.Add(repoBtn);
        }
        body.Children.Add(linkRow);

        Content = new ScrollViewer
        {
            MaxHeight = 608,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = body
        };

        _ = LoadVersionHistoryAsync();
    }

    private async Task LoadVersionHistoryAsync()
    {
        if (_loadDetails == null)
        {
            RenderFallbackSingleVersion();
            return;
        }
        try
        {
            var details = await _loadDetails(_item.Manifest.Id, _cts.Token);
            if (_cts.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_cts.IsCancellationRequested) return;
                if (details?.Versions is { Length: > 0 } versions)
                {
                    _versionsHost.Children.Clear();
                    for (int i = 0; i < versions.Length; i++)
                    {
                        var v = versions[i];
                        var stack = new StackPanel { Spacing = 3 };
                        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                        var title = new TextBlock { Text = $"v{v.Version}", Classes = { "settings-label" }, LineHeight = 20, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                        var meta = new TextBlock
                        {
                            Text = $"{(v.PublishedAt?.ToLocalTime().ToString("yyyy-MM-dd") ?? "")} · {Math.Max(1, v.Size / 1024)} KB",
                            Classes = { "settings-description" },
                            LineHeight = 18,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        Grid.SetColumn(title, 0);
                        Grid.SetColumn(meta, 1);
                        top.Children.Add(title);
                        top.Children.Add(meta);
                        stack.Children.Add(top);
                        if (!string.IsNullOrWhiteSpace(v.Changelog))
                        {
                            stack.Children.Add(new TextBlock
                            {
                                Text = v.Changelog,
                                Classes = { "settings-description" },
                                TextWrapping = TextWrapping.Wrap
                            });
                        }
                        var row = new Border { Classes = { "settings-row" }, Child = stack };
                        if (i < versions.Length - 1) row.Classes.Add("settings-divider");
                        _versionsHost.Children.Add(row);
                    }
                }
                else
                {
                    RenderFallbackSingleVersion();
                }
            });
        }
        catch
        {
            if (!_cts.IsCancellationRequested)
                Dispatcher.UIThread.Post(RenderFallbackSingleVersion);
        }
    }

    private void RenderFallbackSingleVersion()
    {
        _versionsHost.Children.Clear();
        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(new TextBlock
        {
            Text = $"v{_item.Manifest.Version} · {Math.Max(1, _item.Size / 1024)} KB",
            Classes = { "settings-label" },
            FontWeight = FontWeight.SemiBold
        });
        if (!string.IsNullOrWhiteSpace(_item.Manifest.Changelog))
        {
            stack.Children.Add(new TextBlock
            {
                Text = _item.Manifest.Changelog,
                Classes = { "settings-description" },
                TextWrapping = TextWrapping.Wrap
            });
        }
        _versionsHost.Children.Add(new Border { Classes = { "settings-row" }, Child = stack });
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}
