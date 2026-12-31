using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Services;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls;

public sealed record HomeFolderOverlayItem(
    string FullPath,
    string Name,
    bool IsDirectory,
    string? KindText = null,
    string? Subtitle = null,
    string? IconPath = null);

/// <summary>
/// Launchpad-style centered glass expand/collapse overlay matching Controls/HomeFolderTransition.cs
/// and Views/HomeFolderContent.axaml: 320ms open / 240ms close cubic-out transform + opacity animation
/// honoring PrefersReducedMotion, scrim click / Escape dismiss, Space quick preview, PageUp/Down/Arrow
/// pagination, editable collection title header, and responsive paginated item grid.
/// </summary>
public sealed class HomeFolderTransitionView : global::AwAUI.UI.Component
{
    private const int PageSize = 24;

    public string Title { get; set; } = "收藏夹";
    public string? AccentColor { get; set; }
    public IReadOnlyList<HomeFolderOverlayItem> Items { get; set; } = [];
    public Action<HomeFolderOverlayItem>? OnOpenItem { get; set; }
    public Action<HomeFolderOverlayItem>? OnPreviewItem { get; set; }
    public Action<HomeFolderOverlayItem>? OnRevealItem { get; set; }
    public Action<HomeFolderOverlayItem>? OnCopyPath { get; set; }
    public Action<string>? OnRenameTitle { get; set; }
    public Func<string, Task<bool>>? OnRenameTitleAsync { get; set; }
    public Action? OnDismiss { get; set; }

    private bool _expanded;
    private bool _closing;
    private bool _editingTitle;
    private string _titleDraft = "";
    private readonly Ref<Element> _titleInputRef = new();
    private bool _titleRenameFocused;
    private bool _titleRenameSelectionApplied;
    private bool _suppressTitleBlurCommit;
    private bool _suppressTitleNextEnter;
    private bool _finishingTitleRename;
    private bool _committingTitleAsync;
    private int _page;
    private string? _hoveredPath;
    private CancellationTokenSource? _animCts;
    private readonly Action<bool> _themeChanged;

    public HomeFolderTransitionView()
    {
        _themeChanged = _ => Invalidate();
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other) => other is HomeFolderTransitionView;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not HomeFolderTransitionView next) return false;
        if (!string.Equals(Title, next.Title, StringComparison.Ordinal)
            || !string.Equals(AccentColor, next.AccentColor, StringComparison.Ordinal)
            || Items.Count != next.Items.Count)
            return false;
        for (var i = 0; i < Items.Count; i++)
        {
            if (!string.Equals(Items[i].FullPath, next.Items[i].FullPath, StringComparison.Ordinal)
                || !string.Equals(Items[i].Name, next.Items[i].Name, StringComparison.Ordinal)
                || !string.Equals(Items[i].KindText, next.Items[i].KindText, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not HomeFolderTransitionView next) return;
        if (!_editingTitle)
            Title = next.Title;
        AccentColor = next.AccentColor;
        Items = next.Items;
        OnOpenItem = next.OnOpenItem;
        OnPreviewItem = next.OnPreviewItem;
        OnRevealItem = next.OnRevealItem;
        OnCopyPath = next.OnCopyPath;
        OnRenameTitle = next.OnRenameTitle;
        OnRenameTitleAsync = next.OnRenameTitleAsync;
        OnDismiss = next.OnDismiss;

        var totalPages = Math.Max(1, (int)Math.Ceiling(Items.Count / (double)PageSize));
        _page = Math.Clamp(_page, 0, totalPages - 1);
        if (IsMounted) Invalidate();
    }

    protected override void OnMount()
    {
        base.OnMount();
        _titleDraft = Title;
        ThemeStylesheet.Changed += _themeChanged;
        if (MotionHelpers.PrefersReducedMotion)
            _expanded = true;
        else
            ScheduleOpenTransition();
        ScheduleOverlayFocus();
    }

    protected override void OnUnmount()
    {
        ThemeStylesheet.Changed -= _themeChanged;
        CancelAnim();
        base.OnUnmount();
    }

    private void ScheduleOverlayFocus()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            foreach (var el in GetRootElements())
            {
                if (!el.IsFocused)
                {
                    el.Focus();
                    break;
                }
            }
        }, DispatcherPriority.Loaded);
    }

    public void BeginClose()
    {
        if (_closing) return;
        _closing = true;
        _expanded = false;
        _suppressTitleBlurCommit = true;
        _editingTitle = false;
        _titleRenameFocused = false;
        _titleRenameSelectionApplied = false;

        CancelAnim();
        if (MotionHelpers.PrefersReducedMotion)
        {
            if (IsMounted) OnDismiss?.Invoke();
            return;
        }

        Invalidate();
        var cts = new CancellationTokenSource();
        _animCts = cts;
        var token = cts.Token;
        var closeTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(MotionHelpers.LaunchpadCloseDurationMs, token).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested && IsMounted)
                        OnDismiss?.Invoke();
                });
            }
            catch (OperationCanceledException) { }
        }, token);
        GC.KeepAlive(closeTask);
    }

    private void ScheduleOpenTransition()
    {
        CancelAnim();
        var cts = new CancellationTokenSource();
        _animCts = cts;
        var token = cts.Token;
        var openTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(16, token).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested && IsMounted && !_closing)
                    {
                        _expanded = true;
                        Invalidate();
                    }
                });
            }
            catch (OperationCanceledException) { }
        }, token);
        GC.KeepAlive(openTask);
    }

    private void CancelAnim()
    {
        var cts = _animCts;
        _animCts = null;
        if (cts == null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var reducedMotion = MotionHelpers.PrefersReducedMotion;
        var durationMs = reducedMotion
            ? 0
            : (_closing ? MotionHelpers.LaunchpadCloseDurationMs : MotionHelpers.LaunchpadOpenDurationMs);
        var easing = MotionHelpers.EaseOutCubicCss;
        var overlayTransition = reducedMotion ? "none" : $"opacity {durationMs}ms {easing}";
        var sheetTransition = reducedMotion ? "none" : $"transform {durationMs}ms {easing}, opacity {durationMs}ms {easing}";

        var totalPages = Math.Max(1, (int)Math.Ceiling(Items.Count / (double)PageSize));
        _page = Math.Clamp(_page, 0, totalPages - 1);
        var pageItems = Items.Skip(_page * PageSize).Take(PageSize).ToArray();

        // Exact scrim colors from ThemeTokens.axaml (HomeLaunchpadScrimBrush)
        var scrimBg = dark
            ? "linear-gradient(135deg, rgba(43,52,73,0.78) 0%, rgba(55,53,61,0.78) 50%, rgba(59,48,73,0.78) 100%)"
            : "linear-gradient(135deg, rgba(229,237,250,0.78) 0%, rgba(246,242,236,0.78) 50%, rgba(232,226,244,0.78) 100%)";

        var scrimOpacity = _expanded ? "1" : "0";
        var sheetTransform = _expanded ? "scale(1) translateY(0px)" : "scale(0.88) translateY(14px)";
        var sheetOpacity = _expanded ? "1" : "0";

        // Keep full opacity & identity transform so backdrop-filter and AwBackdropGlassSurface
        // sample the live main target on frame 1 instead of an isolated empty layer.
        var overlay = new Div
        {
            TabIndex = 0,
            Style = $"position:fixed;inset:0;z-index:160;display:flex;align-items:center;justify-content:center;padding:32px;background:{scrimBg};backdrop-filter:blur(22px);opacity:1;outline:none;",
            OnClick = _ => BeginClose(),
            OnKeyDown = ke =>
            {
                if (ke.Key == "Escape")
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    if (_editingTitle)
                    {
                        CancelTitleRename();
                    }
                    else
                    {
                        BeginClose();
                    }
                    return;
                }

                if (_editingTitle || ShortcutDispatcher.IsTextInputElement(ke.Target))
                    return;

                if (FileDragService.IsSpaceKey(ke))
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    if (OnPreviewItem != null && pageItems.Length > 0)
                    {
                        var target = pageItems.FirstOrDefault(i => string.Equals(i.FullPath, _hoveredPath, StringComparison.Ordinal))
                            ?? pageItems[0];
                        OnPreviewItem(target);
                    }
                    return;
                }

                if (totalPages > 1)
                {
                    if (ke.Key is "PageUp" or "ArrowLeft")
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        if (_page > 0) { _page--; Invalidate(); }
                    }
                    else if (ke.Key is "PageDown" or "ArrowRight")
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        if (_page < totalPages - 1) { _page++; Invalidate(); }
                    }
                }
            }
        };

        var sheetHost = new Div
        {
            Style = "position:relative;width:min(940px, 88vw);height:min(616px, 80vh);overflow:visible;",
            OnClick = e => e.StopPropagation()
        };
        var sheet = new Div
        {
            Style = "position:relative;z-index:1;width:100%;height:100%;border-radius:16px;background:transparent;backdrop-filter:none;border:none;box-shadow:none;display:flex;flex-direction:column;overflow:hidden;box-sizing:border-box;"
        };

        // Header: editable collection title + close button
        var header = new Div
        {
            Style = "height:56px;min-height:56px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:0 22px;border-bottom:1px solid var(--dialog-divider);gap:12px;"
        };

        var titleGroup = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;" };
        if (!string.IsNullOrEmpty(AccentColor))
        {
            titleGroup.Children.Add(new Div
            {
                Style = $"width:10px;height:10px;border-radius:999px;background:{AccentColor};flex-shrink:0;"
            });
        }
        else
        {
            titleGroup.Children.Add(FluentIcon.Create(AppIcons.FolderSolid, 18, dark ? "#38BDF8" : "#29C5F6"));
        }

        var canRenameTitle = OnRenameTitle != null || OnRenameTitleAsync != null;
        if (_editingTitle && canRenameTitle)
        {
            var input = new Input
            {
                Key = "home-folder-title-input",
                Ref = _titleInputRef,
                Class = "settings-inline-input",
                Style = "font-size:17px;font-weight:600;padding:4px 8px;border-radius:6px;background:var(--surface-elevated);max-width:340px;",
                Value = _titleDraft,
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e => e.StopPropagation(),
                OnInput = e => _titleDraft = e.Value ?? "",
                OnSubmit = _ =>
                {
                    if (_suppressTitleNextEnter)
                    {
                        _suppressTitleNextEnter = false;
                        return;
                    }
                    CommitTitleRename();
                },
                OnBlur = _ =>
                {
                    if (_suppressTitleBlurCommit || _finishingTitleRename) return;
                    CommitTitleRename();
                },
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Escape")
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        _suppressTitleBlurCommit = true;
                        CancelTitleRename();
                        Dispatcher.UIThread.Post(() => _suppressTitleBlurCommit = false);
                    }
                    else if (ke.Key == "Enter")
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        _suppressTitleNextEnter = true;
                        CommitTitleRename();
                        Dispatcher.UIThread.Post(() => _suppressTitleNextEnter = false);
                    }
                    else if (FileDragService.IsSpaceKey(ke)
                        || ke.Key is "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown" or "Home" or "End" or "Backspace" or "Delete")
                    {
                        ke.StopPropagation();
                    }
                }
            };
            titleGroup.Children.Add(input);
            titleGroup.Children.Add(new Div
            {
                Style = "display:inline-flex;",
                OnPointerDown = e => { _suppressTitleBlurCommit = true; e.StopPropagation(); },
                Children = { GlobalControls.Button("保存", CommitTitleRename, "primary", compact: true) }
            });
            titleGroup.Children.Add(new Div
            {
                Style = "display:inline-flex;",
                OnPointerDown = e => { _suppressTitleBlurCommit = true; e.StopPropagation(); },
                Children = { GlobalControls.Button("取消", CancelTitleRename, "ghost", compact: true) }
            });

            if (IsMounted && !_titleRenameFocused)
            {
                _titleRenameFocused = true;
                ScheduleTitleRenameFocus();
            }
        }
        else
        {
            var titleNode = new Span(Title)
            {
                Style = "font-size:18px;font-weight:600;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            };
            if (canRenameTitle)
            {
                titleNode.Style += "cursor:text;";
                titleNode.Attributes["title"] = "点击编辑集合名称";
                titleNode.OnClick = _ => BeginTitleRename();
            }
            titleGroup.Children.Add(titleNode);
            titleGroup.Children.Add(new Span($"{Items.Count} 项")
            {
                Style = "font-size:12px;color:var(--text-muted);flex-shrink:0;"
            });
            if (canRenameTitle)
            {
                titleGroup.Children.Add(GlobalControls.Button(null, BeginTitleRename,
                    "ghost", iconPath: AppIcons.Edit, iconSize: 13, title: "重命名集合", isIconOnly: true));
            }
        }
        header.Children.Add(titleGroup);

        header.Children.Add(GlobalControls.Button(null, BeginClose, "ghost",
            iconPath: AppIcons.Close, iconSize: 12, title: "关闭 (Esc)", isIconOnly: true));
        sheet.Children.Add(header);

        // Paginated responsive grid body
        var body = new Div
        {
            Style = "flex:1;min-height:0;overflow-y:auto;padding:22px 26px;display:flex;flex-direction:column;"
        };

        if (pageItems.Length == 0)
        {
            var empty = new Div
            {
                Style = "flex:1;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;color:var(--text-muted);font-size:13px;"
            };
            empty.Children.Add(FluentIcon.Create(AppIcons.Folder, 32, dark ? "#6B7280" : "#9CA3AF"));
            empty.Children.Add(new Span("当前集合暂无项目"));
            body.Children.Add(empty);
        }
        else
        {
            var grid = new Div
            {
                Style = "display:grid;grid-template-columns:repeat(auto-fill, minmax(112px, 1fr));gap:12px;align-content:start;"
            };
            foreach (var item in pageItems)
                grid.Children.Add(BuildGridTile(item, dark));
            body.Children.Add(grid);
        }
        sheet.Children.Add(AppScrollArea.Wrap(body, key: "launchpad-sheet-scroll"));

        // Footer with pagination & hint
        var footer = new Div
        {
            Style = "height:44px;min-height:44px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:0 22px;border-top:1px solid var(--dialog-divider);"
        };
        var hintText = OnPreviewItem != null
            ? "单击打开 · 空格预览 · Esc 或点击背景收起"
            : "单击打开 · 按 Esc 或点击背景收起";
        footer.Children.Add(new Span(hintText)
        {
            Style = "font-size:11.5px;color:var(--text-muted);"
        });

        if (totalPages > 1)
        {
            var pager = new Div { Class = "pagination-bar" };
            var canPrev = _page > 0;
            var prev = new Div
            {
                Class = canPrev ? "pagination-btn" : "pagination-btn disabled",
                TabIndex = canPrev ? 0 : -1,
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (_page > 0) { _page--; Invalidate(); }
                }
            };
            prev.Attributes["title"] = "上一页 (← / PageUp)";
            if (!canPrev) prev.Attributes["aria-disabled"] = "true";
            prev.Children.Add(FluentIcon.Create(AppIcons.Back, 14, "var(--text-secondary)"));
            pager.Children.Add(prev);

            pager.Children.Add(new Span($"{_page + 1} / {totalPages}")
            {
                Style = "font-size:11.5px;color:var(--text-secondary);min-width:44px;text-align:center;font-variant-numeric:tabular-nums;"
            });

            var canNext = _page < totalPages - 1;
            var next = new Div
            {
                Class = canNext ? "pagination-btn" : "pagination-btn disabled",
                TabIndex = canNext ? 0 : -1,
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (_page < totalPages - 1) { _page++; Invalidate(); }
                }
            };
            next.Attributes["title"] = "下一页 (→ / PageDown)";
            if (!canNext) next.Attributes["aria-disabled"] = "true";
            next.Children.Add(FluentIcon.Create(AppIcons.Forward, 14, "var(--text-secondary)"));
            pager.Children.Add(next);
            footer.Children.Add(pager);
        }
        sheet.Children.Add(footer);

        sheetHost.Children.Add(new AwBackdropGlassSurface
        {
            CornerRadius = 16f,
            IsPopupGlass = true,
            ForceLiveBlur = true,
            BlurRadius = dark ? 24f : 18f,
            OuterShadow = ShadowPreset.PopupGlass,
            RimThickness = 0.5f,
            InlineStyle = "width:100%;height:100%;",
            Child = sheet
        });
        overlay.Children.Add(sheetHost);
        return overlay;
    }

    private void BeginTitleRename()
    {
        if (OnRenameTitle == null && OnRenameTitleAsync == null) return;
        _titleDraft = Title;
        _editingTitle = true;
        _titleRenameFocused = false;
        _titleRenameSelectionApplied = false;
        _suppressTitleBlurCommit = false;
        _suppressTitleNextEnter = false;
        _finishingTitleRename = false;
        Invalidate();
    }

    private void ScheduleTitleRenameFocus(int attempt = 0)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || !_editingTitle) return;
            if (_titleInputRef.Current is { } el)
            {
                if (!el.IsFocused)
                    el.Focus();
                if (!_titleRenameSelectionApplied && el is InputElement inputEl)
                {
                    _titleRenameSelectionApplied = true;
                    inputEl.SelectAll();
                }
            }
            else if (attempt < 2)
            {
                ScheduleTitleRenameFocus(attempt + 1);
            }
        }, DispatcherPriority.Loaded);
    }

    private void CancelTitleRename()
    {
        if (_finishingTitleRename) return;
        _finishingTitleRename = true;
        _suppressTitleBlurCommit = true;
        try
        {
            _editingTitle = false;
            _titleDraft = Title;
            _titleRenameFocused = false;
            _titleRenameSelectionApplied = false;
            _suppressTitleNextEnter = false;
            Invalidate();
            ScheduleOverlayFocus();
        }
        finally
        {
            _finishingTitleRename = false;
            Dispatcher.UIThread.Post(() => _suppressTitleBlurCommit = false);
        }
    }

    private void CommitTitleRename()
    {
        if (_finishingTitleRename || _committingTitleAsync || !_editingTitle) return;
        _finishingTitleRename = true;
        _suppressTitleBlurCommit = true;
        var trimmed = _titleDraft.Trim();
        var originalTitle = Title;
        var shouldRename = !string.IsNullOrEmpty(trimmed) && !string.Equals(trimmed, originalTitle, StringComparison.Ordinal);
        try
        {
            _editingTitle = false;
            _titleRenameFocused = false;
            _titleRenameSelectionApplied = false;
            _suppressTitleNextEnter = false;

            if (!shouldRename)
            {
                _titleDraft = originalTitle;
                Invalidate();
                ScheduleOverlayFocus();
                return;
            }

            if (OnRenameTitleAsync != null)
            {
                _committingTitleAsync = true;
                Invalidate();
                var renameAsync = OnRenameTitleAsync;
                var task = CommitTitleRenameAsync(renameAsync, trimmed, originalTitle);
                GC.KeepAlive(task);
                return;
            }

            Title = trimmed;
            _titleDraft = trimmed;
            OnRenameTitle?.Invoke(trimmed);
            Invalidate();
            ScheduleOverlayFocus();
        }
        finally
        {
            _finishingTitleRename = false;
            Dispatcher.UIThread.Post(() => _suppressTitleBlurCommit = false);
        }
    }

    private async Task CommitTitleRenameAsync(Func<string, Task<bool>> renameAsync, string trimmed, string originalTitle)
    {
        var succeeded = false;
        try
        {
            succeeded = await renameAsync(trimmed).ConfigureAwait(false);
        }
        catch
        {
            succeeded = false;
        }
        Dispatcher.UIThread.Post(() =>
        {
            _committingTitleAsync = false;
            if (!IsMounted) return;
            if (succeeded)
            {
                Title = trimmed;
                _titleDraft = trimmed;
            }
            else
            {
                Title = originalTitle;
                _titleDraft = originalTitle;
            }
            Invalidate();
            ScheduleOverlayFocus();
        });
    }

    private static string ResolveDisplayKind(HomeFolderOverlayItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.KindText))
            return item.KindText;
        var ext = item.IsDirectory ? "" : Path.GetExtension(item.FullPath);
        return FileKindNames.Get(new FileSystemEntry
        {
            FullPath = item.FullPath,
            Name = item.Name,
            IsDirectory = item.IsDirectory,
            Extension = ext,
            IconKey = item.IsDirectory ? "folder" : FileIconResolver.ResolveIconKey(ext, item.Name)
        });
    }

    private Node BuildGridTile(HomeFolderOverlayItem item, bool dark)
    {
        var isHovered = string.Equals(_hoveredPath, item.FullPath, StringComparison.Ordinal);
        var hoverBg = dark ? "rgba(255,255,255,0.09)" : "rgba(15,23,42,0.055)";

        var tile = new Div
        {
            Style = $"position:relative;display:flex;flex-direction:column;align-items:center;gap:8px;padding:12px 8px 10px 8px;border-radius:10px;background:{(isHovered ? hoverBg : "transparent")};cursor:pointer;transition:background-color 120ms ease;",
            OnClick = e =>
            {
                e.StopPropagation();
                OnOpenItem?.Invoke(item);
            },
            OnPointerEnter = _ =>
            {
                _hoveredPath = item.FullPath;
                Invalidate();
            },
            OnPointerLeave = _ =>
            {
                if (string.Equals(_hoveredPath, item.FullPath, StringComparison.Ordinal))
                {
                    _hoveredPath = null;
                    Invalidate();
                }
            }
        };
        tile.Attributes["title"] = item.FullPath;

        var iconPath = !string.IsNullOrEmpty(item.IconPath)
            ? item.IconPath
            : ResolveIconPath(item.FullPath, item.IsDirectory);
        var iconColor = item.IsDirectory
            ? (dark ? "#38BDF8" : "#29C5F6")
            : ResolveIconColor(item.FullPath, dark);

        var iconWrap = new Div
        {
            Style = $"width:44px;height:44px;border-radius:10px;background:{(dark ? "rgba(255,255,255,0.06)" : "rgba(255,255,255,0.75)")};box-shadow:var(--shadow-sm);display:flex;align-items:center;justify-content:center;"
        };
        iconWrap.Children.Add(FluentIcon.Create(iconPath, 24, iconColor));
        tile.Children.Add(iconWrap);

        tile.Children.Add(new Span(item.Name)
        {
            Style = "width:100%;font-size:12px;color:var(--text-primary);text-align:center;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });

        var kindLabel = ResolveDisplayKind(item);
        if (!string.IsNullOrEmpty(kindLabel))
        {
            tile.Children.Add(new Span(kindLabel)
            {
                Style = "font-size:10.5px;color:var(--text-muted);text-align:center;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;max-width:100%;"
            });
        }

        // Hover quick actions (reveal / copy path)
        if (isHovered && (OnRevealItem != null || OnCopyPath != null))
        {
            var bar = new Div
            {
                Style = $"position:absolute;top:4px;right:4px;display:flex;flex-direction:row;gap:2px;padding:2px;border-radius:6px;background:{(dark ? "rgba(32,32,36,0.92)" : "rgba(255,255,255,0.92)")};box-shadow:var(--shadow-sm);",
                OnClick = e => e.StopPropagation()
            };
            if (OnRevealItem != null)
            {
                bar.Children.Add(GlobalControls.Button(null, () => OnRevealItem(item), "ghost",
                    iconPath: AppIcons.Location, iconSize: 11, title: "在访达中显示", isIconOnly: true));
            }
            if (OnCopyPath != null)
            {
                bar.Children.Add(GlobalControls.Button(null, () => OnCopyPath(item), "ghost",
                    iconPath: AppIcons.CopyPath, iconSize: 11, title: "复制路径", isIconOnly: true));
            }
            tile.Children.Add(bar);
        }

        return tile;
    }

    internal static string ResolveIconPath(string fullPath, bool isDirectory)
    {
        if (isDirectory) return AppIcons.FolderSolid;
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".heic" or ".heif" or ".svg" or ".ico" or ".avif" => AppIcons.FileImage,
            ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" => AppIcons.FileVideo,
            ".mp3" or ".wav" or ".flac" or ".m4a" or ".aac" => AppIcons.FileAudio,
            ".pdf" => AppIcons.FilePdf,
            ".md" or ".markdown" or ".mdx" => AppIcons.FileMarkdown,
            ".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".py" or ".rs" or ".go" or ".swift" or ".sh" or ".zsh" => AppIcons.FileCode,
            ".zip" or ".tar" or ".gz" or ".7z" or ".rar" => AppIcons.FileArchive,
            ".xlsx" or ".xls" or ".csv" => AppIcons.FileSpreadsheet,
            ".pptx" or ".ppt" or ".key" => AppIcons.FilePresentation,
            ".json" or ".yaml" or ".yml" or ".toml" or ".xml" or ".ini" => AppIcons.FileConfig,
            ".txt" or ".log" or ".rtf" or ".doc" or ".docx" => AppIcons.FileText,
            _ => AppIcons.File
        };
    }

    internal static string ResolveIconColor(string fullPath, bool dark)
    {
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".heic" or ".heif" or ".svg" or ".ico" or ".avif" => dark ? "#C084FC" : "#9333EA",
            ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" => dark ? "#FB7185" : "#E11D48",
            ".mp3" or ".wav" or ".flac" or ".m4a" or ".aac" => dark ? "#38BDF8" : "#0284C7",
            ".pdf" => dark ? "#F87171" : "#DC2626",
            ".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".py" or ".rs" or ".go" or ".swift" or ".sh" or ".zsh" => dark ? "#60A5FA" : "#2563EB",
            ".zip" or ".tar" or ".gz" or ".7z" or ".rar" => dark ? "#FBBF24" : "#D97706",
            ".xlsx" or ".xls" or ".csv" => dark ? "#34D399" : "#16A34A",
            _ => dark ? "#9CA3AF" : "#64748B"
        };
    }
}
