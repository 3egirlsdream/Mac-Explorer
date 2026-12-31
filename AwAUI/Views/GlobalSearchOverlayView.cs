using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// 1:1 AwAUI port of Views/GlobalSearchOverlayView.axaml:
/// centered Spotlight palette with solid/glass panel, top floating search card with scope dropdown,
/// adaptive 2-column results + right floating live preview card (images, markdown, code, folder children).
/// </summary>
public sealed class GlobalSearchOverlayView : global::AwAUI.UI.Component
{
    private const int MaxVisibleResults = 32;
    private const int MaxSnippetChars = 4_000;
    private const int MaxFolderChildren = 24;

    private enum SearchScopeOption
    {
        CurrentFolder,
        ThisMac,
        CustomFolders
    }

    private sealed record FolderChildItem(string Name, string FullPath, bool IsDirectory, string Extension, long Size);

    private readonly FileListViewModel _fileList;
    private readonly Action<string> _onNavigate;
    private readonly Action _onClose;
    private readonly Action<FileSystemEntry>? _onOpenFullPreview;
    private string _query = "";
    private SearchScopeOption _scope = SearchScopeOption.ThisMac;
    private bool _scopeMenuOpen;
    private List<string> _customFolders = [];
    private List<OmniboxSuggestion> _results = [];
    private int _selectedIndex;
    private bool _loading;
    private CancellationTokenSource? _queryCts;

    private static readonly BoundedLruDictionary<string, string?> SnippetCache = new(128, StringComparer.Ordinal);
    private static readonly BoundedLruDictionary<string, IReadOnlyList<FolderChildItem>?> DirChildrenCache = new(128, StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> PreviewInflight = new(StringComparer.Ordinal);

    public GlobalSearchOverlayView(
        FileListViewModel fileList,
        Action<string> onNavigate,
        Action onClose,
        string initialQuery = "",
        Action<FileSystemEntry>? onOpenFullPreview = null)
    {
        _fileList = fileList;
        _onNavigate = onNavigate;
        _onClose = onClose;
        _query = initialQuery ?? "";
        _onOpenFullPreview = onOpenFullPreview;
    }

    protected override void OnMount()
    {
        base.OnMount();
        if (!string.IsNullOrWhiteSpace(_query))
            StartQuery(_query);
    }

    protected override void OnUnmount()
    {
        _queryCts?.Cancel();
        _queryCts?.Dispose();
        _queryCts = null;
        base.OnUnmount();
    }

    private string ScopeLabel => _scope switch
    {
        SearchScopeOption.CurrentFolder => "当前文件夹",
        SearchScopeOption.CustomFolders => "自定义位置…",
        _ => OperatingSystem.IsWindows() ? "此电脑" : "这台 Mac"
    };

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var themed = ThemeStylesheet.IsThemedBackdrop;
        var hasQuery = !string.IsNullOrWhiteSpace(_query);
        var visible = hasQuery ? _results.Take(MaxVisibleResults).ToList() : [];
        if (visible.Count > 0)
            _selectedIndex = Math.Clamp(_selectedIndex, 0, visible.Count - 1);
        else
            _selectedIndex = 0;

        var activeSuggestion = visible.Count > 0 ? visible[_selectedIndex] : null;

        // Backdrop overlay: NO fullscreen backdrop-filter blur!
        var backdropBg = dark ? "rgba(0,0,0,0.46)" : "rgba(255,255,255,0.72)";
        var overlay = new Div
        {
            Style = $"position:fixed;inset:0;z-index:240;display:flex;flex-direction:column;align-items:center;justify-content:flex-start;padding-top:48px;background:{backdropBg};",
            OnClick = _ => _onClose(),
            OnKeyDown = HandleKeyDown
        };

        var contentHeightStyle = hasQuery
            ? "height:390px;max-height:calc(84vh - 110px);"
            : "min-height:180px;height:180px;";

        var panelHost = new Div
        {
            Style = "position:relative;width:calc(100% - 24px);max-width:980px;border-radius:14px;overflow:visible;flex-shrink:0;",
            OnClick = e =>
            {
                e.StopPropagation();
                if (_scopeMenuOpen) { _scopeMenuOpen = false; Invalidate(); }
            }
        };

        var panelInner = new Div
        {
            Style = themed
                ? "position:relative;z-index:1;width:100%;border-radius:14px;padding:12px;display:flex;flex-direction:column;box-sizing:border-box;background:transparent;"
                : $"position:relative;z-index:1;width:100%;border-radius:14px;padding:12px;display:flex;flex-direction:column;box-sizing:border-box;background:{(dark ? "#292D34" : "#FFFFFF")};"
        };

        // Top floating search bar card
        var searchCardHost = new Div
        {
            Style = "position:relative;border-radius:10px;overflow:visible;flex-shrink:0;"
        };
        var searchCard = new Div
        {
            Style = "position:relative;z-index:1;display:flex;flex-direction:row;align-items:center;gap:6px;padding:6px 10px;border-radius:10px;background:var(--overlay-panel-surface);box-sizing:border-box;"
        };
        searchCard.Children.Add(FluentIcon.Create(AppIcons.Search, 15, dark ? "#9CA3AF" : "#6B7280"));
        searchCard.Children.Add(new Input
        {
            Class = "search-input",
            Style = "font-size:14px;flex:1;min-width:0;background:transparent;border:none;outline:none;padding:2px 0;",
            Placeholder = "输入文件名、文件夹名或路径中的几个字…",
            Value = _query,
            OnInput = e =>
            {
                _query = e.Value ?? "";
                _selectedIndex = 0;
                if (string.IsNullOrWhiteSpace(_query))
                {
                    _queryCts?.Cancel();
                    _results = [];
                    _loading = false;
                    Invalidate();
                }
                else
                {
                    StartQuery(_query);
                }
            },
            OnSubmit = _ => ExecuteSelectedOrInput(),
            OnKeyDown = HandleKeyDown
        });

        var scopeWrap = new Div { Style = "position:relative;width:128px;flex-shrink:0;" };
        var scopeTrigger = new Div
        {
            Style = "height:28px;width:100%;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;padding:0 8px;border-radius:7px;background:var(--surface-muted);color:var(--text-primary);font-size:12px;cursor:pointer;box-sizing:border-box;",
            OnClick = e =>
            {
                e.StopPropagation();
                _scopeMenuOpen = !_scopeMenuOpen;
                Invalidate();
            }
        };
        scopeTrigger.Children.Add(new Span(ScopeLabel)
        {
            Style = "flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });
        scopeTrigger.Children.Add(FluentIcon.Create(AppIcons.ChevronDown, 11, dark ? "#9CA3AF" : "#6B7280"));
        scopeWrap.Children.Add(scopeTrigger);

        if (_scopeMenuOpen)
        {
            var menuInner = new Div
            {
                Style = "position:relative;z-index:1;width:100%;padding:4px;display:flex;flex-direction:column;gap:1px;box-sizing:border-box;",
                OnClick = e => e.StopPropagation()
            };
            void AddScopeItem(SearchScopeOption opt, string label)
            {
                var active = _scope == opt;
                menuInner.Children.Add(new Div
                {
                    Style = active
                        ? "display:flex;flex-direction:row;align-items:center;gap:6px;padding:6px 8px;border-radius:6px;background:var(--interaction-selected);font-size:12px;color:var(--text-primary);cursor:pointer;"
                        : "display:flex;flex-direction:row;align-items:center;gap:6px;padding:6px 8px;border-radius:6px;background:transparent;font-size:12px;color:var(--text-primary);cursor:pointer;",
                    OnClick = _ =>
                    {
                        _scopeMenuOpen = false;
                        if (_scope != opt)
                        {
                            _scope = opt;
                            if (!string.IsNullOrWhiteSpace(_query)) StartQuery(_query);
                            else Invalidate();
                        }
                        else
                        {
                            Invalidate();
                        }
                    },
                    Children =
                    {
                        active ? FluentIcon.Create(AppIcons.Checkmark, 12, dark ? "#8AB4FF" : "#2463D4") : new Div { Style = "width:12px;flex-shrink:0;" },
                        new Span(label) { Style = "white-space:nowrap;" }
                    }
                });
            }
            AddScopeItem(SearchScopeOption.CurrentFolder, "当前文件夹");
            AddScopeItem(SearchScopeOption.ThisMac, OperatingSystem.IsWindows() ? "此电脑" : "这台 Mac");
            AddScopeItem(SearchScopeOption.CustomFolders, "自定义位置…");
            scopeWrap.Children.Add(AwBackdropGlassSurface.CreatePopupHost(
                menuInner,
                "position:absolute;right:0;top:34px;min-width:136px;z-index:300;",
                cornerRadius: 10f));
        }
        searchCard.Children.Add(scopeWrap);

        if (_scope == SearchScopeOption.CustomFolders)
        {
            searchCard.Children.Add(GlobalControls.Button(
                "＋",
                () =>
                {
                    var cur = _fileList.CurrentPath;
                    if (!string.IsNullOrWhiteSpace(cur) && Directory.Exists(cur) && !_customFolders.Contains(cur, StringComparer.OrdinalIgnoreCase))
                    {
                        _customFolders.Add(cur);
                        ToastManager.Show($"已加入搜索范围：{Path.GetFileName(cur.TrimEnd('/'))}", "success");
                        if (!string.IsNullOrWhiteSpace(_query)) StartQuery(_query);
                        else Invalidate();
                    }
                },
                "ghost",
                compact: true,
                title: "将当前文件夹加入自定义范围"));
        }

        searchCardHost.Children.Add(searchCard);
        searchCardHost.Children.Add(OuterShadowSurface.CreateLayer(ShadowPreset.SettingsSurface, 10f, isDarkOverride: dark, zIndex: 2));
        panelInner.Children.Add(searchCardHost);

        // Adaptive 2-column body (1fr : 1.15fr, gap 10px)
        var grid = new Div
        {
            Style = $"display:grid;grid-template-columns:minmax(0, 1fr) minmax(0, 1.15fr);gap:10px;margin-top:10px;{contentHeightStyle}min-width:0;overflow:visible;"
        };

        // Left results pane
        var leftPane = new Div
        {
            Style = "min-width:0;min-height:0;display:flex;flex-direction:column;overflow-y:auto;padding:2px;"
        };

        if (!hasQuery)
        {
            leftPane.Children.Add(new Div
            {
                Style = "flex:1;display:flex;align-items:center;justify-content:center;padding:0 12px;",
                Children =
                {
                    new Span("输入内容即可搜索已索引的本地文件、常用位置和最近位置")
                    {
                        Style = "font-size:13px;color:var(--text-muted);text-align:center;line-height:1.5;"
                    }
                }
            });
        }
        else if (_loading && visible.Count == 0)
        {
            leftPane.Children.Add(new Div
            {
                Style = "flex:1;display:flex;align-items:center;justify-content:center;",
                Children = { new Span("正在搜索…") { Style = "font-size:12.5px;color:var(--text-muted);" } }
            });
        }
        else if (visible.Count == 0)
        {
            leftPane.Children.Add(new Div
            {
                Style = "flex:1;display:flex;align-items:center;justify-content:center;padding:0 12px;",
                Children =
                {
                    new Span("未找到匹配结果，按回车直接搜索当前文本")
                    {
                        Style = "font-size:12.5px;color:var(--text-muted);text-align:center;"
                    }
                }
            });
        }
        else
        {
            for (var i = 0; i < visible.Count; i++)
            {
                var idx = i;
                var item = visible[i];
                var selected = idx == _selectedIndex;
                var targetPath = item.Entry?.FullPath ?? item.Value;
                var isDir = item.Entry?.IsDirectory == true || (!string.IsNullOrEmpty(targetPath) && Directory.Exists(targetPath));
                var canLocate = item.Kind != OmniboxSuggestionKind.Command
                    && !string.IsNullOrEmpty(targetPath)
                    && (File.Exists(targetPath) || Directory.Exists(targetPath));

                var row = new Div
                {
                    Style = selected
                        ? "display:flex;flex-direction:row;align-items:center;gap:6px;padding:4px 6px;margin:1px 0;border-radius:6px;background:var(--interaction-selected);cursor:pointer;flex-shrink:0;"
                        : "display:flex;flex-direction:row;align-items:center;gap:6px;padding:4px 6px;margin:1px 0;border-radius:6px;background:transparent;cursor:pointer;flex-shrink:0;",
                    OnPointerEnter = _ =>
                    {
                        if (_selectedIndex != idx) { _selectedIndex = idx; Invalidate(); }
                    },
                    OnClick = _ => ExecuteSuggestion(item)
                };
                row.Attributes["title"] = item.Subtitle ?? item.Value;

                // 20px real file/folder icon
                row.Children.Add(BuildSmallEntryIcon(item, isDir, targetPath, 20, dark));

                var textCol = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:0;" };
                textCol.Children.Add(new Span(item.Title)
                {
                    Style = "font-size:13px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });

                var subLine = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;" };
                var sub = !string.IsNullOrWhiteSpace(item.DisplayPath)
                    ? LocalizationText.Get(item.DisplayPath)
                    : LocalizationText.Get(item.Subtitle ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(sub))
                {
                    subLine.Children.Add(new Span(sub)
                    {
                        Style = "flex:1;min-width:0;font-size:11px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                    });
                }
                if (item.HasMatchBadge)
                {
                    subLine.Children.Add(new Span(item.MatchBadgeText)
                    {
                        Style = "padding:0 4px;border-radius:4px;background:var(--interaction-selected);color:var(--accent);font-size:10px;flex-shrink:0;"
                    });
                }
                if (!string.IsNullOrWhiteSpace(sub) || item.HasMatchBadge)
                    textCol.Children.Add(subLine);

                row.Children.Add(textCol);

                if (canLocate && selected)
                {
                    var locPath = targetPath;
                    var locBtn = new Div
                    {
                        Style = "width:22px;height:22px;border-radius:5px;display:flex;align-items:center;justify-content:center;flex-shrink:0;cursor:pointer;",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            LocateItem(locPath);
                        },
                        Children = { FluentIcon.Create(AppIcons.Location, 14, dark ? "#93C5FD" : "#2463D4") }
                    };
                    locBtn.Attributes["title"] = "定位所在文件夹";
                    row.Children.Add(locBtn);
                }

                leftPane.Children.Add(row);
            }
        }
        grid.Children.Add(AppScrollArea.Wrap(leftPane, key: "global-search-results-scroll"));

        // Right floating preview panel card
        var previewHost = new Div
        {
            Style = "position:relative;min-width:0;min-height:0;border-radius:10px;overflow:visible;display:flex;flex-direction:column;"
        };
        var previewCard = new Div
        {
            Style = "position:relative;z-index:1;flex:1;min-width:0;min-height:0;border-radius:10px;background:var(--overlay-panel-surface);overflow:hidden;display:flex;flex-direction:column;"
        };
        PopulateRightPreviewCard(previewCard, activeSuggestion, dark);
        previewHost.Children.Add(previewCard);
        previewHost.Children.Add(OuterShadowSurface.CreateLayer(ShadowPreset.SettingsSurface, 10f, isDarkOverride: dark, zIndex: 2));
        grid.Children.Add(previewHost);

        panelInner.Children.Add(grid);

        // Bottom footer
        var footer = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;margin-top:6px;padding:0 2px;font-size:11px;color:var(--text-muted);flex-shrink:0;"
        };
        footer.Children.Add(new Span(hasQuery && visible.Count > 0 ? $"{_results.Count} 项结果" : $"范围：{ScopeLabel}"));
        footer.Children.Add(new Span("↑↓ 选择 · ↵ 打开"));
        panelInner.Children.Add(footer);

        if (themed)
        {
            panelHost.Children.Add(new AwBackdropGlassSurface
            {
                CornerRadius = 14f,
                BlurRadius = 28f,
                PreferClampedWallpaper = true,
                TintColor = dark ? Color.FromRgba(37, 40, 47, 184) : Color.FromRgba(255, 255, 255, 88),
                RimThickness = 0.5f,
                OuterShadow = ShadowPreset.Window,
                InlineStyle = "width:100%;",
                Child = panelInner
            });
        }
        else
        {
            panelHost.Children.Add(panelInner);
            panelHost.Children.Add(OuterShadowSurface.CreateLayer(ShadowPreset.Window, 14f, isDarkOverride: dark, zIndex: 2));
        }

        overlay.Children.Add(panelHost);
        return overlay;
    }

    private void PopulateRightPreviewCard(Div card, OmniboxSuggestion? item, bool dark)
    {
        if (item == null)
        {
            card.Children.Add(new Div
            {
                Style = "flex:1;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:6px;color:var(--text-muted);",
                Children =
                {
                    FluentIcon.Create(AppIcons.Search, 20, dark ? "#6B7280" : "#9CA3AF"),
                    new Span("选择搜索结果以预览") { Style = "font-size:12px;" }
                }
            });
            return;
        }

        var path = item.Entry?.FullPath ?? item.Value;
        var isDir = item.Entry?.IsDirectory == true || (!string.IsNullOrEmpty(path) && Directory.Exists(path));
        var isFile = !isDir && !string.IsNullOrEmpty(path) && File.Exists(path) && item.Kind != OmniboxSuggestionKind.Command;
        var ext = isFile ? Path.GetExtension(path).ToLowerInvariant() : "";

        // 34px header
        var header = new Div
        {
            Style = "height:34px;min-height:34px;padding:0 6px 0 10px;border-bottom:1px solid var(--dialog-divider);display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;"
        };
        header.Children.Add(BuildSmallEntryIcon(item, isDir, path, 16, dark));
        header.Children.Add(new Span(item.Title)
        {
            Style = "flex:1;min-width:0;font-size:13px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });

        string metaText = "";
        if (isDir)
        {
            var kids = GetOrLoadDirChildren(path);
            metaText = kids != null ? $"文件夹 · {kids.Count} 项" : "文件夹";
        }
        else if (isFile)
        {
            try
            {
                var fi = new FileInfo(path);
                var kind = !string.IsNullOrWhiteSpace(item.Entry?.KindText) ? item.Entry.KindText : ext.TrimStart('.').ToUpperInvariant();
                metaText = string.IsNullOrEmpty(kind) ? FormatBytes(fi.Length) : $"{kind} · {FormatBytes(fi.Length)}";
            }
            catch { }
        }
        if (!string.IsNullOrEmpty(metaText))
        {
            header.Children.Add(new Span(metaText)
            {
                Style = "font-size:11px;color:var(--text-muted);max-width:140px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;flex-shrink:0;"
            });
        }

        if (_onOpenFullPreview != null && (isFile || isDir))
        {
            var entryToOpen = item.Entry ?? new FileSystemEntry
            {
                Name = item.Title,
                FullPath = path,
                IsDirectory = isDir,
                Extension = ext
            };
            header.Children.Add(GlobalControls.Button(
                null,
                () => { _onClose(); _onOpenFullPreview(entryToOpen); },
                "ghost",
                compact: true,
                iconPath: AppIcons.ExpandPreview,
                iconSize: 12,
                title: "打开完整预览",
                isIconOnly: true));
        }
        card.Children.Add(header);

        // Full-height preview body
        var body = new Div
        {
            Style = "flex:1;min-height:0;padding:8px;overflow:auto;display:flex;flex-direction:column;"
        };

        if (isFile && IsImageExtension(ext))
        {
            var stageBg = SupportsTransparency(ext) ? BuildCheckerboardCss(dark) : "background:transparent;";
            body.Children.Add(new Div
            {
                Style = $"flex:1;min-height:0;border-radius:8px;{stageBg}display:flex;align-items:center;justify-content:center;overflow:hidden;",
                Children =
                {
                    new Image
                    {
                        Source = ImageSource.FromFile(path),
                        Style = "max-width:100%;max-height:100%;object-fit:contain;border-radius:6px;"
                    }
                }
            });
        }
        else if (isFile && (ext is ".md" or ".markdown" or ".mdx"))
        {
            var snippet = GetOrLoadSnippet(path);
            if (snippet == null)
            {
                body.Children.Add(new Span("正在读取预览…") { Style = "font-size:12px;color:var(--text-muted);margin:12px;" });
            }
            else
            {
                body.Children.Add(new global::AwA.Arc.Markdown
                {
                    Text = snippet,
                    FontSize = 12.5,
                    StyleOverride = StreamMark.AwAUI.Rendering.MarkdownStyle.Default(dark),
                    UseMonarchHighlighting = true,
                    ImageBaseUri = Path.GetDirectoryName(path),
                    InlineStyle = "width:100%;"
                });
            }
        }
        else if (isFile && IsTextSnippetExtension(ext))
        {
            var snippet = GetOrLoadSnippet(path);
            body.Children.Add(new Span(snippet ?? "正在读取预览…")
            {
                Style = "font-family:var(--font-mono);font-size:11.5px;line-height:1.5;color:var(--text-primary);white-space:pre-wrap;"
            });
        }
        else if (isDir)
        {
            var children = GetOrLoadDirChildren(path);
            if (children == null)
            {
                body.Children.Add(new Span("正在读取目录内容…") { Style = "font-size:12px;color:var(--text-muted);margin:12px auto;" });
            }
            else if (children.Count == 0)
            {
                body.Children.Add(new Span("空文件夹") { Style = "font-size:12px;color:var(--text-muted);margin:auto;" });
            }
            else
            {
                foreach (var child in children)
                {
                    var capturedPath = child.FullPath;
                    var capturedIsDir = child.IsDirectory;
                    var childRow = new Div
                    {
                        Style = "display:flex;flex-direction:row;align-items:center;gap:8px;padding:4px 8px;border-radius:6px;cursor:pointer;flex-shrink:0;",
                        OnClick = _ =>
                        {
                            if (capturedIsDir) { _onClose(); _onNavigate(capturedPath); }
                            else LocateItem(capturedPath);
                        }
                    };
                    var bmp = child.IsDirectory
                        ? SvgIconCache.GetFolderIcon(32)
                        : SvgIconCache.GetFileIcon("", child.Extension, 32);
                    if (bmp.NativeBitmap is { } awBmp)
                    {
                        childRow.Children.Add(new Image
                        {
                            Source = ImageSource.FromBitmap(awBmp),
                            Width = 18,
                            Height = 18,
                            Style = "width:18px;height:18px;flex-shrink:0;"
                        });
                    }
                    childRow.Children.Add(new Span(child.Name)
                    {
                        Style = "flex:1;min-width:0;font-size:12.5px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                    });
                    if (!child.IsDirectory)
                    {
                        childRow.Children.Add(new Span(FormatBytes(child.Size))
                        {
                            Style = "font-size:11px;color:var(--text-muted);flex-shrink:0;"
                        });
                    }
                    body.Children.Add(childRow);
                }
            }
        }
        else
        {
            var center = new Div
            {
                Style = "flex:1;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;"
            };
            var bmp = SvgIconCache.GetFileIcon(item.Entry?.IconKey ?? "", ext, 128);
            if (bmp.NativeBitmap is { } awFile)
                center.Children.Add(new Image { Source = ImageSource.FromBitmap(awFile), Width = 72, Height = 72, Style = "width:72px;height:72px;" });
            center.Children.Add(new Span(item.Title) { Style = "font-size:13px;font-weight:500;color:var(--text-primary);" });
            if (!string.IsNullOrWhiteSpace(item.DisplayPath))
                center.Children.Add(new Span(item.DisplayPath) { Style = "font-size:11px;color:var(--text-muted);font-family:var(--font-mono);" });
            body.Children.Add(center);
        }

        card.Children.Add(AppScrollArea.Wrap(body, key: "global-search-preview-scroll"));
    }

    private static Node BuildSmallEntryIcon(OmniboxSuggestion item, bool isDir, string path, int size, bool dark)
    {
        if (isDir)
        {
            var bmp = SvgIconCache.GetFolderIcon(size * 2);
            if (bmp.NativeBitmap is { } awFolder)
                return new Image { Source = ImageSource.FromBitmap(awFolder), Width = size, Height = size, Style = $"width:{size}px;height:{size}px;flex-shrink:0;" };
        }
        else if (item.Kind != OmniboxSuggestionKind.Command && !string.IsNullOrEmpty(path))
        {
            var ext = Path.GetExtension(path);
            var bmp = SvgIconCache.GetFileIcon(item.Entry?.IconKey ?? "", ext, size * 2);
            if (bmp.NativeBitmap is { } awFile)
                return new Image { Source = ImageSource.FromBitmap(awFile), Width = size, Height = size, Style = $"width:{size}px;height:{size}px;flex-shrink:0;" };
        }
        var fallbackIcon = !string.IsNullOrWhiteSpace(item.IconData) ? item.IconData : (isDir ? AppIcons.Folder : AppIcons.File);
        return FluentIcon.Create(fallbackIcon, size - 4, dark ? "#9CA3AF" : "#6B7280");
    }

    private string? GetOrLoadSnippet(string path)
    {
        if (SnippetCache.TryGetValue(path, out var cached))
            return cached;

        if (PreviewInflight.TryAdd($"snip:{path}", 1))
        {
            _ = Task.Run(() =>
            {
                try
                {
                    using var reader = new StreamReader(path);
                    var buf = new char[MaxSnippetChars];
                    var read = reader.Read(buf, 0, buf.Length);
                    var text = new string(buf, 0, read);
                    if (!reader.EndOfStream) text += "\n…";
                    SnippetCache.Set(path, text);
                }
                catch
                {
                    SnippetCache.Set(path, "无法读取文件内容");
                }
                finally
                {
                    PreviewInflight.TryRemove($"snip:{path}", out _);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsMounted) Invalidate();
                    });
                }
            });
        }
        return null;
    }

    private IReadOnlyList<FolderChildItem>? GetOrLoadDirChildren(string path)
    {
        if (DirChildrenCache.TryGetValue(path, out var cached))
            return cached;

        if (PreviewInflight.TryAdd($"dir:{path}", 1))
        {
            _ = Task.Run(() =>
            {
                try
                {
                    var items = new List<FolderChildItem>();
                    var dirInfo = new DirectoryInfo(path);
                    foreach (var d in dirInfo.EnumerateDirectories().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        if (d.Name.StartsWith('.')) continue;
                        items.Add(new FolderChildItem(d.Name, d.FullName, true, "", 0));
                        if (items.Count >= MaxFolderChildren) break;
                    }
                    if (items.Count < MaxFolderChildren)
                    {
                        foreach (var f in dirInfo.EnumerateFiles().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                        {
                            if (f.Name.StartsWith('.')) continue;
                            items.Add(new FolderChildItem(f.Name, f.FullName, false, f.Extension, f.Length));
                            if (items.Count >= MaxFolderChildren) break;
                        }
                    }
                    DirChildrenCache.Set(path, items);
                }
                catch
                {
                    DirChildrenCache.Set(path, []);
                }
                finally
                {
                    PreviewInflight.TryRemove($"dir:{path}", out _);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsMounted) Invalidate();
                    });
                }
            });
        }
        return null;
    }

    private void LocateItem(string targetPath)
    {
        _onClose();
        var parent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            _onNavigate(parent);
        else if (Directory.Exists(targetPath))
            _onNavigate(targetPath);
    }

    private void HandleKeyDown(KeyEvent ke)
    {
        var count = Math.Min(_results.Count, MaxVisibleResults);
        if (ke.Key == "Escape")
        {
            if (_scopeMenuOpen)
            {
                ke.StopPropagation();
                _scopeMenuOpen = false;
                Invalidate();
            }
            else
            {
                _onClose();
            }
        }
        else if (ke.Key == "ArrowDown" && count > 0)
        {
            _selectedIndex = (_selectedIndex + 1) % count;
            Invalidate();
        }
        else if (ke.Key == "ArrowUp" && count > 0)
        {
            _selectedIndex = (_selectedIndex - 1 + count) % count;
            Invalidate();
        }
        else if (ke.Key == "Enter")
        {
            ExecuteSelectedOrInput();
        }
    }

    private void ExecuteSelectedOrInput()
    {
        if (_results.Count > 0)
        {
            var idx = Math.Clamp(_selectedIndex, 0, Math.Min(_results.Count, MaxVisibleResults) - 1);
            ExecuteSuggestion(_results[idx]);
            return;
        }
        var q = _query.Trim();
        if (string.IsNullOrEmpty(q)) return;
        _onClose();
        if (Directory.Exists(q))
            _onNavigate(q);
        else
            _ = OmniboxService.ExecuteInputAsync(_fileList, q);
    }

    private void ExecuteSuggestion(OmniboxSuggestion item)
    {
        _onClose();
        if (item.ExecuteAction != null || item.Kind == OmniboxSuggestionKind.Command)
        {
            _ = OmniboxService.ExecuteAsync(_fileList, item);
            return;
        }
        var target = item.Entry?.FullPath ?? item.Value;
        if (!string.IsNullOrEmpty(target) && Directory.Exists(target))
        {
            _onNavigate(target);
            return;
        }
        _ = OmniboxService.ExecuteAsync(_fileList, item);
    }

    private void StartQuery(string q) => _ = QueryAsync(q);

    private async Task QueryAsync(string q)
    {
        _queryCts?.Cancel();
        _queryCts?.Dispose();
        var cts = new CancellationTokenSource();
        _queryCts = cts;
        _loading = true;

        try
        {
            var items = await OmniboxService.GetSuggestionsAsync(_fileList, q, cts.Token).ConfigureAwait(false);
            if (cts.IsCancellationRequested) return;

            var filtered = ApplyScopeFilter(items);
            Dispatcher.UIThread.Post(() =>
            {
                if (cts.IsCancellationRequested || !IsMounted) return;
                _results = filtered;
                _selectedIndex = 0;
                _loading = false;
                Invalidate();
            });
        }
        catch (OperationCanceledException) { }
        catch
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (cts.IsCancellationRequested || !IsMounted) return;
                _loading = false;
                Invalidate();
            });
        }
    }

    private List<OmniboxSuggestion> ApplyScopeFilter(IReadOnlyList<OmniboxSuggestion> items)
    {
        if (_scope == SearchScopeOption.ThisMac)
            return items.Where(i => i.Kind != OmniboxSuggestionKind.Command).ToList();

        if (_scope == SearchScopeOption.CurrentFolder)
        {
            var cur = _fileList.CurrentPath?.TrimEnd('/') ?? "";
            if (string.IsNullOrEmpty(cur)) return items.ToList();
            return items.Where(i =>
            {
                var p = i.Entry?.FullPath ?? i.Value ?? "";
                return p.StartsWith(cur + "/", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.TrimEnd('/'), cur, StringComparison.OrdinalIgnoreCase);
            }).ToList();
        }

        if (_customFolders.Count == 0)
            return [];

        return items.Where(i =>
        {
            var p = i.Entry?.FullPath ?? i.Value ?? "";
            return _customFolders.Any(f =>
            {
                var norm = f.TrimEnd('/');
                return p.StartsWith(norm + "/", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.TrimEnd('/'), norm, StringComparison.OrdinalIgnoreCase);
            });
        }).ToList();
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

    private static bool IsImageExtension(string ext) => ext is
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" or ".svg";

    private static bool SupportsTransparency(string ext) => ext is
        ".png" or ".webp" or ".svg";

    private static bool IsTextSnippetExtension(string ext) => ext is
        ".txt" or ".json" or ".cs" or ".rs" or ".py" or ".js" or ".ts" or ".tsx" or ".jsx" or
        ".xml" or ".axaml" or ".xaml" or ".css" or ".scss" or ".html" or ".htm" or ".log" or
        ".yaml" or ".yml" or ".toml" or ".ini" or ".conf" or ".sh" or ".zsh" or ".sql" or ".csv" or
        ".diff" or ".patch";
}
