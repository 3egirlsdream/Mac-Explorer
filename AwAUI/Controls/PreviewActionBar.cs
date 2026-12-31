using System;
using System.Collections.Generic;
using System.Linq;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls;

public sealed record PreviewActionBarState
{
    public string? CounterText { get; init; }
    public string? FileName { get; init; }
    public string? MetaText { get; init; }
    public bool CompactIdentity { get; init; }
    public IReadOnlyList<FileTag>? Tags { get; init; }
    public bool ShowStepButtons { get; init; }
    public bool CanStepPrevious { get; init; }
    public bool CanStepNext { get; init; }
    public bool ShowBranch { get; init; }
    public bool IsBranchExpanded { get; init; }
    public bool ShowPlayVideo { get; init; }
    public bool ShowZoom { get; init; }
    public bool IsZoomed { get; init; }
    public bool IsZoomEnabled { get; init; } = true;
    public bool ShowRotate { get; init; }
    public bool ShowCheckerboard { get; init; }
    public bool IsCheckerboardChecked { get; init; }
    public bool ShowCopyImage { get; init; }
    public bool ShowCopyText { get; init; }
    public bool IsCopyTextEnabled { get; init; } = true;
    public bool ShowFirstPage { get; init; }
    public bool IsFirstPageEnabled { get; init; } = true;
    public bool ShowExtract { get; init; }
    public bool ShowTag { get; init; }
    public bool IsTagPopupOpen { get; init; }
    public bool ShowOpen { get; init; }
    public bool OpenUsesPlayIcon { get; init; }
    public bool ShowQuickLook { get; init; }
    public bool ShowInfoToggle { get; init; }
    public bool IsInfoVisible { get; init; }
    public bool ShowReveal { get; init; }
    public bool ShowCopyPath { get; init; }
    public bool ShowDelete { get; init; }
}

/// <summary>
/// Liquid-glass pill PreviewActionBar matching Views/PreviewActionBar.axaml(.cs) &amp; GalleryStyles.axaml:
/// flat ghost buttons inside one AwBackdropGlassSurface pill, no nested borders/pills,
/// responsive context cluster (counter / name / meta / tag dots), 1px cluster divider, and full action set.
/// </summary>
public sealed class PreviewActionBar : global::AwAUI.UI.Component
{
    public PreviewActionBarState State { get; set; } = new();
    public double AvailableWidth { get; set; } = double.PositiveInfinity;

    public Action? PreviousClicked { get; set; }
    public Action? NextClicked { get; set; }
    public Action? BranchClicked { get; set; }
    public Action? PlayVideoClicked { get; set; }
    public Action? ZoomClicked { get; set; }
    public Action<int>? RotateClicked { get; set; }
    public Action<bool>? CheckerboardToggled { get; set; }
    public Action? CopyImageClicked { get; set; }
    public Action? CopyTextClicked { get; set; }
    public Action? FirstPageClicked { get; set; }
    public Action? ExtractClicked { get; set; }
    public Action? TagClicked { get; set; }
    public Action? OpenClicked { get; set; }
    public Action? QuickLookClicked { get; set; }
    public Action? InfoClicked { get; set; }
    public Action? RevealClicked { get; set; }
    public Action? CopyPathClicked { get; set; }
    public Action? DeleteClicked { get; set; }

    public bool HasVisibleContent
    {
        get
        {
            var s = State;
            return !string.IsNullOrWhiteSpace(s.CounterText)
                   || !string.IsNullOrWhiteSpace(s.FileName)
                   || !string.IsNullOrWhiteSpace(s.MetaText)
                   || (s.Tags is { Count: > 0 })
                   || s.ShowStepButtons || s.ShowBranch || s.ShowPlayVideo || s.ShowZoom
                   || s.ShowRotate || s.ShowCheckerboard || s.ShowCopyImage || s.ShowCopyText
                   || s.ShowFirstPage || s.ShowExtract || s.ShowTag || s.ShowOpen
                   || s.ShowQuickLook || s.ShowInfoToggle || s.ShowReveal || s.ShowCopyPath || s.ShowDelete;
        }
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other) => other is PreviewActionBar;
    protected override bool PropsEqual(global::AwAUI.UI.Component other) => false;

    // A mounted toolbar survives asynchronous preview loads and selection changes.
    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        var next = (PreviewActionBar)other;
        State = next.State;
        AvailableWidth = next.AvailableWidth;
        PreviousClicked = next.PreviousClicked;
        NextClicked = next.NextClicked;
        BranchClicked = next.BranchClicked;
        PlayVideoClicked = next.PlayVideoClicked;
        ZoomClicked = next.ZoomClicked;
        RotateClicked = next.RotateClicked;
        CheckerboardToggled = next.CheckerboardToggled;
        CopyImageClicked = next.CopyImageClicked;
        CopyTextClicked = next.CopyTextClicked;
        FirstPageClicked = next.FirstPageClicked;
        ExtractClicked = next.ExtractClicked;
        TagClicked = next.TagClicked;
        OpenClicked = next.OpenClicked;
        QuickLookClicked = next.QuickLookClicked;
        InfoClicked = next.InfoClicked;
        RevealClicked = next.RevealClicked;
        CopyPathClicked = next.CopyPathClicked;
        DeleteClicked = next.DeleteClicked;
    }

    protected override Node Build()
    {
        var s = State;
        var dark = ThemeStylesheet.IsDark;

        var host = new Div
        {
            Style = "position:relative;flex-shrink:0;overflow:visible;"
        };

        var bar = new Div
        {
            Style = "position:relative;z-index:1;display:flex;flex-direction:row;align-items:center;gap:4px;padding:3px 6px;border-radius:999px;background:transparent;backdrop-filter:none;border:none;box-shadow:none;"
        };

        // Context cluster (counter pill + name/meta + Finder tag dots)
        var showName = !s.CompactIdentity && AvailableWidth >= 560 && !string.IsNullOrWhiteSpace(s.FileName);
        var showMeta = (!s.CompactIdentity && AvailableWidth >= 740 && !string.IsNullOrWhiteSpace(s.MetaText))
                       || (s.CompactIdentity && string.IsNullOrWhiteSpace(s.FileName) && AvailableWidth >= 600 && !string.IsNullOrWhiteSpace(s.MetaText));
        var hasCounter = !string.IsNullOrWhiteSpace(s.CounterText);
        var hasTags = s.Tags is { Count: > 0 };
        var hasContext = hasCounter || showName || showMeta || hasTags;

        if (hasContext)
        {
            var ctx = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:6px;padding-left:4px;"
            };
            if (hasCounter)
            {
                ctx.Children.Add(new Div
                {
                    Style = "padding:1px 7px;border-radius:999px;background:var(--gallery-counter-pill);display:flex;align-items:center;",
                    Children =
                    {
                        new Span(s.CounterText!)
                        {
                            Style = "font-size:11px;font-weight:500;color:var(--text-secondary);font-variant-numeric:tabular-nums;white-space:nowrap;"
                        }
                    }
                });
            }
            if (showName)
            {
                var nameSpan = new Span(s.FileName!)
                {
                    Style = "max-width:190px;font-size:12px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                };
                nameSpan.Attributes["title"] = s.FileName!;
                ctx.Children.Add(nameSpan);
            }
            if (showMeta)
            {
                var metaSpan = new Span(s.MetaText!)
                {
                    Style = "max-width:220px;font-size:11px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-variant-numeric:tabular-nums;"
                };
                metaSpan.Attributes["title"] = s.MetaText!;
                ctx.Children.Add(metaSpan);
            }
            if (hasTags)
            {
                var dots = new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:4px;"
                };
                var names = new List<string>(s.Tags!.Count);
                foreach (var tag in s.Tags.Take(5))
                {
                    names.Add(tag.DisplayName);
                    var hex = string.IsNullOrWhiteSpace(tag.ColorHex)
                        ? (tag.ColorId != 0 ? FileTagCatalog.ColorHex(tag.ColorId) : FileTagCatalog.CustomTagColor)
                        : tag.ColorHex;
                    dots.Children.Add(new Div
                    {
                        Style = $"width:7px;height:7px;border-radius:999px;background:{hex};flex-shrink:0;"
                    });
                }
                dots.Attributes["title"] = string.Join(" · ", names);
                ctx.Children.Add(dots);
            }
            bar.Children.Add(ctx);
        }

        var actions = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:2px;"
        };

        var anyAction = false;
        void AddAction(Node node) { actions.Children.Add(node); anyAction = true; }
        void AddSeparatorIfNeeded()
        {
            if (anyAction) actions.Children.Add(BarDivider());
        }

        // Cluster 1: navigation & branch
        if (s.ShowStepButtons)
        {
            AddAction(IconBtn(AppIcons.ChevronRight, "上一个 (←)", flipX: true, active: false, enabled: s.CanStepPrevious, dark, () => PreviousClicked?.Invoke()));
            AddAction(IconBtn(AppIcons.ChevronRight, "下一个 (→)", flipX: false, active: false, enabled: s.CanStepNext, dark, () => NextClicked?.Invoke()));
        }
        if (s.ShowBranch)
        {
            var tip = LocalizationText.Get(s.IsBranchExpanded ? "preview.action.collapse" : "preview.action.expand");
            AddAction(IconBtn(s.IsBranchExpanded ? AppIcons.ChevronUp : AppIcons.ChevronDown, tip, flipX: false, active: false, enabled: true, dark, () => BranchClicked?.Invoke()));
        }
        if (s.ShowPlayVideo)
        {
            AddAction(IconBtn(AppIcons.Play, "播放视频", flipX: false, active: false, enabled: true, dark, () => PlayVideoClicked?.Invoke()));
        }

        // Cluster 2: format-specific tools (image / text / pdf / archive)
        var hasFormatTools = s.ShowRotate || s.ShowZoom || s.ShowCheckerboard || s.ShowCopyImage || s.ShowCopyText || s.ShowFirstPage || s.ShowExtract;
        if (hasFormatTools)
        {
            AddSeparatorIfNeeded();
            if (s.ShowRotate)
            {
                AddAction(IconBtn(AppIcons.RotateClockwise, "向左旋转 90°", flipX: true, active: false, enabled: true, dark, () => RotateClicked?.Invoke(-90)));
                AddAction(IconBtn(AppIcons.RotateClockwise, "向右旋转 90°", flipX: false, active: false, enabled: true, dark, () => RotateClicked?.Invoke(90)));
            }
            if (s.ShowZoom)
            {
                AddAction(TextPill(s.IsZoomed ? "适应" : "放大", s.IsZoomed, s.IsZoomEnabled, "切换适应 / 放大", () => ZoomClicked?.Invoke()));
            }
            if (s.ShowCheckerboard)
            {
                AddAction(IconBtn(AppIcons.Checkerboard, "切换透明背景格", flipX: false, active: s.IsCheckerboardChecked, enabled: true, dark, () => CheckerboardToggled?.Invoke(!s.IsCheckerboardChecked)));
            }
            if (s.ShowCopyImage)
            {
                AddAction(IconBtn(AppIcons.Copy, "复制图片", flipX: false, active: false, enabled: true, dark, () => CopyImageClicked?.Invoke()));
            }
            if (s.ShowCopyText)
            {
                AddAction(IconBtn(AppIcons.Copy, "复制文本", flipX: false, active: false, enabled: s.IsCopyTextEnabled, dark, () => CopyTextClicked?.Invoke()));
            }
            if (s.ShowFirstPage)
            {
                AddAction(IconBtn(AppIcons.FilePdf, "回到第一页", flipX: false, active: false, enabled: s.IsFirstPageEnabled, dark, () => FirstPageClicked?.Invoke()));
            }
            if (s.ShowExtract)
            {
                AddAction(IconBtn(AppIcons.Extract, "解压到同名文件夹", flipX: false, active: false, enabled: true, dark, () => ExtractClicked?.Invoke()));
            }
        }

        // Cluster 3: tags & file actions
        if (s.ShowTag || s.ShowOpen || s.ShowQuickLook || s.ShowInfoToggle || s.ShowReveal || s.ShowCopyPath || s.ShowDelete)
        {
            AddSeparatorIfNeeded();
            if (s.ShowTag)
            {
                AddAction(IconBtn(AppIcons.Tag, "标签 (T)", flipX: false, active: s.IsTagPopupOpen, enabled: true, dark, () => TagClicked?.Invoke()));
            }
            if (s.ShowOpen)
            {
                AddAction(IconBtn(s.OpenUsesPlayIcon ? AppIcons.Play : AppIcons.Open,
                    LocalizationText.Get("file_gallery.action.open_tip"), false, false, true, dark, () => OpenClicked?.Invoke()));
            }
            if (s.ShowQuickLook)
            {
                AddAction(IconBtn(AppIcons.ExpandPreview, "系统快速查看 (Quick Look)", flipX: false, active: false, enabled: true, dark, () => QuickLookClicked?.Invoke()));
            }
            if (s.ShowInfoToggle)
            {
                AddAction(IconBtn(AppIcons.Info, "信息面板", flipX: false, active: s.IsInfoVisible, enabled: true, dark, () => InfoClicked?.Invoke()));
            }
            if (s.ShowReveal)
                AddAction(IconBtn(AppIcons.Location, LocalizationText.Get("preview.action.reveal"),
                    false, false, true, dark, () => RevealClicked?.Invoke()));
            if (s.ShowCopyPath)
                AddAction(IconBtn(AppIcons.CopyPath, LocalizationText.Get("ui.355"),
                    false, false, true, dark, () => CopyPathClicked?.Invoke()));
            if (s.ShowDelete)
            {
                AddAction(IconBtn(AppIcons.Delete, "移到废纸篓", flipX: false, active: false, enabled: true, dark, () => DeleteClicked?.Invoke(), danger: true));
            }
        }

        if (hasContext && anyAction)
            bar.Children.Add(BarDivider());
        if (anyAction)
            bar.Children.Add(actions);

        host.Children.Add(new AwBackdropGlassSurface
        {
            CornerRadius = 15f,
            IsPopupGlass = true,
            ForceLiveBlur = true,
            BlurRadius = dark ? 24f : 18f,
            OuterShadow = ShadowPreset.PopupGlass,
            RimThickness = 0.5f,
            Child = bar
        });
        return host;
    }

    private static Node BarDivider()
        => new Div { Style = "width:1px;height:14px;background:var(--workspace-divider);margin:0 2px;flex-shrink:0;" };

    private static Node IconBtn(
        string iconPath,
        string title,
        bool flipX,
        bool active,
        bool enabled,
        bool dark,
        Action onClick,
        bool danger = false)
    {
        var color = danger
            ? "var(--danger)"
            : active
                ? "var(--accent)"
                : (dark ? "#E5E7EB" : "#374151");
        var bg = active ? "var(--interaction-selected)" : "transparent";
        var opacity = enabled ? "1" : "0.38";
        var cursor = enabled ? "pointer" : "default";
        var icon = FluentIcon.Create(iconPath, 16, color);
        Node inner = flipX
            ? new Div { Style = "display:flex;align-items:center;justify-content:center;transform:scaleX(-1);", Children = { icon } }
            : icon;
        var btn = new Div
        {
            Style = $"width:26px;height:24px;border-radius:999px;background:{bg};opacity:{opacity};display:flex;align-items:center;justify-content:center;cursor:{cursor};flex-shrink:0;",
            OnClick = enabled ? e => { e.StopPropagation(); onClick(); } : null,
            Children = { inner }
        };
        btn.Attributes["title"] = title;
        btn.Attributes["aria-label"] = title;
        return btn;
    }

    private static Node TextPill(string label, bool active, bool enabled, string title, Action onClick)
    {
        var opacity = enabled ? "1" : "0.38";
        var cursor = enabled ? "pointer" : "default";
        var btn = new Div
        {
            Style = active
                ? $"height:24px;padding:0 9px;border-radius:999px;background:var(--interaction-selected);color:var(--accent);font-size:11.5px;font-weight:500;opacity:{opacity};display:flex;align-items:center;cursor:{cursor};white-space:nowrap;flex-shrink:0;"
                : $"height:24px;padding:0 9px;border-radius:999px;background:transparent;color:var(--text-primary);font-size:11.5px;opacity:{opacity};display:flex;align-items:center;cursor:{cursor};white-space:nowrap;flex-shrink:0;",
            OnClick = enabled ? e => { e.StopPropagation(); onClick(); } : null,
            Children = { new Span(label) }
        };
        btn.Attributes["title"] = title;
        btn.Attributes["aria-label"] = title;
        return btn;
    }
}
