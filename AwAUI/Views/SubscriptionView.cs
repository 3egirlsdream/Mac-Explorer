using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Platform;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Dismissible Pro / Feature Access view reusing compact macOS settings groups,
/// FeatureAccessService state, and optional StoreKit SubscriptionService details.
/// </summary>
public sealed class SubscriptionView : global::AwAUI.UI.Component
{
    private static byte[]? _heroPng;
    private static bool _heroLoaded;

    private readonly FeatureAccessService? _featureAccess;
    private readonly SubscriptionService? _subscription;
    private readonly PremiumFeature _requestedFeature;
    private readonly Action _onClose;
    private readonly Action<Uri> _openUrl;
    private readonly Assembly? _metadataAssembly;
    private readonly Action _changedHandler;
    private string? _linkNotice;

    private static byte[]? GetHeroPng()
    {
        if (_heroLoaded) return _heroPng;
        _heroLoaded = true;
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://MacExplorer/Assets/Subscriptions/workflow-hero.png"));
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            _heroPng = ms.ToArray();
        }
        catch
        {
            _heroPng = null;
        }
        return _heroPng;
    }

    public SubscriptionView(
        FeatureAccessService? featureAccess,
        Action onClose,
        PremiumFeature requestedFeature = PremiumFeature.None,
        SubscriptionService? subscription = null)
        : this(featureAccess, onClose, requestedFeature, subscription, openUrl: null, metadataAssembly: null)
    {
    }

    internal SubscriptionView(
        FeatureAccessService? featureAccess,
        Action onClose,
        PremiumFeature requestedFeature,
        SubscriptionService? subscription,
        Action<Uri>? openUrl,
        Assembly? metadataAssembly = null)
    {
        _featureAccess = featureAccess;
        _subscription = subscription ?? featureAccess?.Subscription;
        _requestedFeature = requestedFeature;
        _onClose = onClose;
        _openUrl = openUrl ?? OpenExternalUrl;
        _metadataAssembly = metadataAssembly;
        _changedHandler = Invalidate;
    }

    protected override void OnMount()
    {
        base.OnMount();
        if (_featureAccess != null) _featureAccess.Changed += _changedHandler;
        if (_subscription != null) _subscription.Changed += _changedHandler;
    }

    protected override void OnUnmount()
    {
        if (_featureAccess != null) _featureAccess.Changed -= _changedHandler;
        if (_subscription != null) _subscription.Changed -= _changedHandler;
        base.OnUnmount();
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var snapshot = _featureAccess?.Snapshot ?? new FeatureAccessSnapshot(
            _subscription is { Enabled: true } ? FeatureAccessState.Free : FeatureAccessState.Website);
        var product = _subscription?.Product;
        var isBusy = _subscription?.IsBusy ?? false;

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;gap:12px;padding:16px;min-width:360px;max-width:520px;"
        };

        // Compact header bar (no redundant bottom Close button)
        var hdr = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;"
        };
        var titleWrap = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;min-width:0;" };
        var iconBox = new Div
        {
            Style = "width:32px;height:32px;border-radius:8px;background:var(--interaction-selected);display:flex;align-items:center;justify-content:center;flex-shrink:0;"
        };
        iconBox.Children.Add(FluentIcon.Create(AppIcons.StarFilled, 16, dark ? "#60A5FA" : "#2463D4"));
        titleWrap.Children.Add(iconBox);

        var titleCol = new Div { Style = "display:flex;flex-direction:column;gap:2px;min-width:0;" };
        titleCol.Children.Add(new Span($"{AppBranding.Name} Pro")
        {
            Style = "font-size:15px;font-weight:600;color:var(--text-primary);"
        });
        titleCol.Children.Add(new Span(StateSubtitle(snapshot))
        {
            Style = "font-size:11.5px;color:var(--text-muted);"
        });
        titleWrap.Children.Add(titleCol);
        hdr.Children.Add(titleWrap);
        hdr.Children.Add(GlobalControls.Button(null, _onClose, "ghost", iconPath: AppIcons.Close, iconSize: 12, title: "关闭 (Esc)", isIconOnly: true));
        root.Children.Add(hdr);

        if (GetHeroPng() is { Length: > 0 } heroBytes)
        {
            var heroCard = new Div
            {
                Class = "settings-group",
                Style = "padding:10px 14px;display:flex;align-items:center;justify-content:center;overflow:hidden;"
            };
            heroCard.Children.Add(new Image
            {
                Source = ImageSource.FromBytes(heroBytes, "asset:subscriptions-workflow-hero"),
                Style = "width:100%;max-height:190px;object-fit:contain;border-radius:8px;display:block;"
            });
            root.Children.Add(heroCard);
        }

        if (_requestedFeature != PremiumFeature.None && _requestedFeature != PremiumFeature.All)
        {
            var notice = new Div
            {
                Style = "padding:8px 12px;border-radius:8px;background:var(--interaction-selected);display:flex;flex-direction:row;align-items:center;gap:8px;"
            };
            notice.Children.Add(FluentIcon.Create(AppIcons.Info, 14, dark ? "#60A5FA" : "#2463D4"));
            notice.Children.Add(new Span($"「{FeatureLabel(_requestedFeature)}」属于高级权益功能。")
            {
                Style = "font-size:12px;color:var(--text-primary);"
            });
            root.Children.Add(notice);
        }

        // Current status group
        var statusGroup = GlobalControls.SettingsGroup(
            GlobalControls.InfoFieldRow("当前权益", StateBadgeText(snapshot.State)),
            GlobalControls.InfoFieldRow("到期时间", snapshot.ExpiresAt is { } exp ? exp.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "—")
        );
        root.Children.Add(statusGroup);

        // Included premium capabilities — compact Free vs Pro comparison group
        var featuresGroup = new Div { Class = "settings-group" };
        var cmpHeader = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:7px 12px;border-bottom:1px solid var(--dialog-divider);"
        };
        cmpHeader.Children.Add(new Span("功能对比") { Style = "font-size:11px;font-weight:600;color:var(--text-muted);flex:1;" });
        var cmpCols = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:14px;flex-shrink:0;" };
        cmpCols.Children.Add(new Span("免费版") { Style = "width:42px;text-align:center;font-size:11px;font-weight:600;color:var(--text-muted);" });
        cmpCols.Children.Add(new Span("Pro") { Style = "width:42px;text-align:center;font-size:11px;font-weight:600;color:var(--accent);" });
        cmpHeader.Children.Add(cmpCols);
        featuresGroup.Children.Add(cmpHeader);

        featuresGroup.Children.Add(FeatureRow(AppIcons.Folder, "基础浏览与标签管理", "列表、树形、画廊、分栏及收藏夹", PremiumFeature.None, freeIncluded: true));
        featuresGroup.Children.Add(FeatureRow(AppIcons.SplitVertical, "分屏工作区", "多窗格并行浏览与独立比例记忆", PremiumFeature.SplitView, freeIncluded: false));
        featuresGroup.Children.Add(FeatureRow(AppIcons.Rename, "批量重命名", "支持查找替换、正则与实时着色差异预览", PremiumFeature.BatchRename, freeIncluded: false));
        featuresGroup.Children.Add(FeatureRow(AppIcons.Search, "全局与正文搜索", "跨目录文件名与文档全文检索", PremiumFeature.GlobalSearch, freeIncluded: false));
        featuresGroup.Children.Add(FeatureRow(AppIcons.Brain, "AI 分类与 Copilot", "本地智能分类与文件助手对话", PremiumFeature.Copilot, freeIncluded: false));
        featuresGroup.Children.Add(FeatureRow(AppIcons.Network, "网络挂载与中转架", "SFTP / SMB / WebDAV 与跨目录文件暂存", PremiumFeature.Network, freeIncluded: false));
        featuresGroup.Children.Add(FeatureRow(AppIcons.Image, "毛玻璃背景主题", "自定义背景与半透 GPU 磨砂材质", PremiumFeature.BackgroundThemes, freeIncluded: false));
        root.Children.Add(featuresGroup);

        // Only Website builds show the unlocked notice; App Store builds render StoreKit
        // actions when enabled or an explicit unavailable state when the service is missing.
        if (snapshot.State == FeatureAccessState.Website)
        {
            root.Children.Add(new Span("当前官网版本已解锁全部高级功能，无需额外订阅。")
            {
                Style = "font-size:12px;color:var(--text-muted);text-align:center;padding:2px 0;"
            });
        }
        else if (_subscription is { Enabled: true })
        {
            var planRows = new Div { Class = "settings-group" };
            var priceText = product == null
                ? LocalizationText.Get(_subscription.ProductError == null ? "subscription.loading_price" : "subscription.no_price")
                : LocalizationText.Get("subscription.yearly_price", product.Price);
            planRows.Children.Add(GlobalControls.InfoFieldRow("订阅方案", priceText));
            root.Children.Add(planRows);

            var termsText = product?.TrialEligible == true
                ? LocalizationText.Get("subscription.trial_terms", product.TrialDays, product.Price)
                : LocalizationText.Get("subscription.renewal_terms");
            root.Children.Add(new Span(termsText)
            {
                Style = "font-size:11.5px;color:var(--text-muted);text-align:center;padding:0 4px;"
            });

            var messageText = !string.IsNullOrWhiteSpace(_subscription.ActionMessage)
                ? _subscription.ActionMessage
                : _subscription.ProductError;
            if (!string.IsNullOrWhiteSpace(messageText))
            {
                root.Children.Add(new Span(messageText)
                {
                    Style = "font-size:12px;color:var(--text-muted);text-align:center;padding:0 4px;"
                });
            }
            if (!string.IsNullOrWhiteSpace(_linkNotice)
                && !string.Equals(_linkNotice, messageText, StringComparison.Ordinal))
            {
                root.Children.Add(new Span(_linkNotice)
                {
                    Style = "font-size:12px;color:var(--text-muted);text-align:center;padding:0 4px;"
                });
            }

            var canSubscribe = product != null && !isBusy;
            var canAct = !isBusy;
            var actions = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;flex-wrap:wrap;gap:8px;padding-top:2px;"
            };
            actions.Children.Add(GlobalControls.Button(
                LocalizationText.Get("ui.594"),
                HandleRestore,
                "ghost",
                compact: true,
                enabled: canAct));
            actions.Children.Add(GlobalControls.Button(
                LocalizationText.Get("ui.595"),
                HandleRetry,
                "ghost",
                compact: true,
                enabled: canAct));
            if (snapshot.State == FeatureAccessState.Subscribed)
            {
                actions.Children.Add(GlobalControls.Button(
                    LocalizationText.Get("ui.241"),
                    HandleManage,
                    "secondary",
                    compact: true,
                    enabled: canAct));
            }
            else
            {
                actions.Children.Add(GlobalControls.Button(
                    LocalizationText.Get("ui.241"),
                    HandleManage,
                    "ghost",
                    compact: true,
                    enabled: canAct));
                actions.Children.Add(GlobalControls.Button(
                    LocalizationText.Get("access.continue"),
                    _onClose,
                    "ghost",
                    compact: true));
                var subscribeLabel = product?.TrialEligible == true
                    ? LocalizationText.Get("subscription.trial_button", product.TrialDays)
                    : LocalizationText.Get("subscription.subscribe");
                actions.Children.Add(GlobalControls.Button(
                    subscribeLabel,
                    HandleSubscribe,
                    "primary",
                    compact: true,
                    enabled: canSubscribe));
            }
            root.Children.Add(actions);
            root.Children.Add(BuildLegalLinksRow());
        }
        else
        {
            root.Children.Add(new Span("商店订阅服务当前不可用，请稍后重试。")
            {
                Style = "font-size:12px;color:var(--text-muted);text-align:center;padding:2px 0;"
            });
            if (!string.IsNullOrWhiteSpace(_linkNotice))
            {
                root.Children.Add(new Span(_linkNotice)
                {
                    Style = "font-size:12px;color:var(--text-muted);text-align:center;padding:0 4px;"
                });
            }
            var actions = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;padding-top:2px;"
            };
            actions.Children.Add(GlobalControls.Button(
                LocalizationText.Get("access.continue"),
                _onClose,
                "secondary",
                compact: true));
            root.Children.Add(actions);
            root.Children.Add(BuildLegalLinksRow());
        }

        return root;
    }

    private void HandleSubscribe()
    {
        if (_subscription is { Enabled: true } sub && sub.Product != null && !sub.IsBusy)
        {
            var task = sub.PurchaseAsync();
            GC.KeepAlive(task);
        }
    }

    private void HandleRestore()
    {
        if (_subscription is { Enabled: true } sub && !sub.IsBusy)
        {
            var task = sub.RestoreAsync();
            GC.KeepAlive(task);
        }
    }

    private void HandleRetry()
    {
        if (_subscription is { Enabled: true } sub && !sub.IsBusy)
        {
            var task = Task.WhenAll(sub.RefreshAsync(), sub.LoadProductAsync());
            GC.KeepAlive(task);
        }
    }

    private void HandleManage()
    {
        if (_subscription is { Enabled: true } sub && !sub.IsBusy)
        {
            var task = sub.ManageAsync();
            GC.KeepAlive(task);
        }
    }

    private Div BuildLegalLinksRow()
    {
        var privacyUri = ResolvePrivacyUri();
        var links = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:center;flex-wrap:wrap;gap:8px;"
        };
        links.Children.Add(GlobalControls.Button(
            LocalizationText.Get("ui.267"),
            HandlePrivacy,
            "ghost",
            compact: true,
            title: privacyUri == null ? LocalizationText.Get("无法打开隐私政策，请稍后重试。") : null,
            enabled: privacyUri != null));
        links.Children.Add(GlobalControls.Button(
            LocalizationText.Get("ui.596"),
            HandleTerms,
            "ghost",
            compact: true));
        return links;
    }

    private Uri? ResolvePrivacyUri()
    {
        try
        {
            return SubscriptionLinks.ResolvePrivacyUri(_metadataAssembly);
        }
        catch
        {
            return null;
        }
    }

    private void HandlePrivacy()
    {
        var uri = ResolvePrivacyUri();
        if (uri == null)
        {
            ReportLinkNotice(LocalizationText.Get("无法打开隐私政策，请稍后重试。"));
            return;
        }

        TryOpenUrl(uri, LocalizationText.Get("无法打开隐私政策，请稍后重试。"));
    }

    private void HandleTerms()
    {
        TryOpenUrl(SubscriptionLinks.TermsUri, $"无法打开链接：{SubscriptionLinks.Terms}");
    }

    private void TryOpenUrl(Uri? uri, string failureMessage)
    {
        if (!SubscriptionLinks.IsHttpsUri(uri))
        {
            ReportLinkNotice(failureMessage);
            return;
        }

        try
        {
            _openUrl(uri!);
            if (_linkNotice != null)
            {
                _linkNotice = null;
                if (IsMounted) Invalidate();
            }
        }
        catch
        {
            ReportLinkNotice(failureMessage);
        }
    }

    private void ReportLinkNotice(string message)
    {
        _linkNotice = message;
        try { ToastManager.Show(message, "warning"); }
        catch { }
        if (IsMounted) Invalidate();
    }

    private static void OpenExternalUrl(Uri uri)
    {
        if (!SubscriptionLinks.IsHttpsUri(uri))
            throw new InvalidOperationException("Only absolute HTTPS URLs are allowed.");

        using var _ = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    private Div FeatureRow(string iconPath, string title, string subtitle, PremiumFeature feature, bool freeIncluded = false)
    {
        var dark = ThemeStylesheet.IsDark;
        var row = new Div { Class = "settings-row", Style = "min-height:36px;padding:6px 12px;" };
        var left = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;min-width:0;flex:1;" };
        left.Children.Add(FluentIcon.Create(iconPath, 14, dark ? "#9CA3AF" : "#64748B"));
        var textCol = new Div { Style = "display:flex;flex-direction:column;gap:1px;min-width:0;" };
        textCol.Children.Add(new Span(title) { Style = "font-size:12.5px;color:var(--text-primary);font-weight:500;" });
        textCol.Children.Add(new Span(subtitle) { Style = "font-size:11px;color:var(--text-muted);" });
        left.Children.Add(textCol);
        row.Children.Add(left);

        var cols = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:14px;flex-shrink:0;" };
        var freeCell = new Div { Style = "width:42px;display:flex;align-items:center;justify-content:center;" };
        freeCell.Children.Add(freeIncluded
            ? FluentIcon.Create(AppIcons.CheckmarkCircle, 14, dark ? "#9CA3AF" : "#64748B")
            : new Span("—") { Style = "font-size:12px;color:var(--text-subtle);" });
        var proCell = new Div { Style = "width:42px;display:flex;align-items:center;justify-content:center;" };
        proCell.Children.Add(FluentIcon.Create(AppIcons.CheckmarkCircle, 14, dark ? "#34D399" : "#20A844"));
        cols.Children.Add(freeCell);
        cols.Children.Add(proCell);
        row.Children.Add(cols);
        return row;
    }

    private static string StateBadgeText(FeatureAccessState state) => state switch
    {
        FeatureAccessState.Website => "官网完整版（已解锁）",
        FeatureAccessState.Subscribed => "Pro 已订阅",
        FeatureAccessState.AppTrial => "应用体验期",
        FeatureAccessState.Free => "免费版",
        FeatureAccessState.StorageError => "权益状态读取异常",
        _ => "正在检查…"
    };

    private static string StateSubtitle(FeatureAccessSnapshot snapshot) => snapshot.State switch
    {
        FeatureAccessState.Website => "所有高级功能当前均可直接使用",
        FeatureAccessState.Subscribed => "感谢支持，全部高级功能已启用",
        FeatureAccessState.AppTrial => snapshot.ExpiresAt is { } exp
            ? $"体验期剩余至 {exp.LocalDateTime:MM-dd HH:mm}"
            : "当前处于应用体验期",
        FeatureAccessState.Free => "订阅 Pro 以解锁全部效率与智能功能",
        FeatureAccessState.StorageError => "无法读取本地试用状态，请稍后重试",
        _ => "正在同步权益状态…"
    };

    private static string FeatureLabel(PremiumFeature feature) => feature switch
    {
        PremiumFeature.SplitView => "分屏工作区",
        PremiumFeature.BatchRename => "批量重命名",
        PremiumFeature.GlobalSearch => "全局搜索",
        PremiumFeature.ContentSearch => "正文搜索",
        PremiumFeature.AiClassification => "AI 分类",
        PremiumFeature.Copilot => "Copilot 助手",
        PremiumFeature.Network => "网络挂载",
        PremiumFeature.FileDelivery => "文件暂存架",
        PremiumFeature.BackgroundThemes => "毛玻璃背景主题",
        _ => "高级功能"
    };
}

internal static class SubscriptionLinks
{
    internal const string PrivacyPolicyMetadataKey = "PrivacyPolicyUrl";
    internal const string Terms = "https://www.apple.com/legal/internet-services/itunes/dev/stdeula/";
    internal static readonly Uri TermsUri = new(Terms, UriKind.Absolute);

    internal static Uri? ResolvePrivacyUri(Assembly? assembly = null)
    {
        var target = assembly ?? typeof(global::MacExplorer.App).Assembly;
        var metadata = target.GetCustomAttributes(typeof(AssemblyMetadataAttribute), inherit: false)
            .OfType<AssemblyMetadataAttribute>();
        return ResolvePrivacyUri(metadata);
    }

    internal static Uri? ResolvePrivacyUri(IEnumerable<AssemblyMetadataAttribute>? metadata)
    {
        if (metadata == null)
            return null;

        foreach (var attr in metadata)
        {
            if (!string.Equals(attr.Key, PrivacyPolicyMetadataKey, StringComparison.Ordinal))
                continue;
            return TryCreateHttpsUri(attr.Value);
        }

        return null;
    }

    internal static Uri? TryCreateHttpsUri(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return null;

        return Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) && IsHttpsUri(uri)
            ? uri
            : null;
    }

    internal static bool IsHttpsUri(Uri? uri)
        => uri != null
           && uri.IsAbsoluteUri
           && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
           && !string.IsNullOrWhiteSpace(uri.Host);
}
