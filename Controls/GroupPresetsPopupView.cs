using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.Services;
using MacExplorer.Styles;
using MacExplorer.ViewModels;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Compact macOS floating popover for managing TabGroup presets, aligned with
/// Views/MainWindow.GroupPresets.cs and backed directly by <see cref="TabGroupPresets"/>.
/// Supports applying presets, inline rename, inline delete confirmation, and saving the
/// current tabs as a new workspace preset.
/// </summary>
internal sealed class GroupPresetsPopupView : global::AwAUI.UI.Component
{
    public const float PopupWidth = 308f;

    public ISettingsService? Settings { get; set; }
    /// <summary>Optional pre-loaded list; when null and <see cref="Settings"/> is set, reads live from <see cref="TabGroupPresets"/>.</summary>
    public IReadOnlyList<TabGroupPreset>? Presets { get; set; }
    /// <summary>Optional current tab paths used when saving directly without a custom <see cref="OnSaveCurrentAsPreset"/> handler.</summary>
    public IReadOnlyList<string?>? CurrentTabPaths { get; set; }
    /// <summary>Suggested default name when opening the inline save input.</summary>
    public string? DefaultNewPresetName { get; set; }
    /// <summary>Whether saving the current tabs is currently allowed.</summary>
    public bool CanSaveCurrent { get; set; } = true;
    /// <summary>Whether a preset open/restore or window close is currently in progress.</summary>
    public bool IsBusy { get; set; }

    public float Top { get; set; } = 42f;
    public float Right { get; set; } = 48f;

    public Action<TabGroupPreset>? OnApplyPreset { get; set; }
    public Action<TabGroupPreset, string>? OnRenamePreset { get; set; }
    public Func<TabGroupPreset, string, bool>? OnRenamePresetChecked { get; set; }
    public Action<TabGroupPreset>? OnDeletePreset { get; set; }
    public Action? OnRequestSaveCurrent { get; set; }
    public Action<string>? OnSaveCurrentAsPreset { get; set; }
    public Func<string, TabGroupPreset?>? OnSavePresetWithState { get; set; }
    public Func<global::AwAUI.Point, bool>? OnTrySwitchTrigger { get; set; }
    public Action? OnDismiss { get; set; }

    private Guid? _hoveredId;
    private Guid? _renamingId;
    private string _renameDraft = "";
    private Guid? _confirmDeleteId;
    private bool _isSavingNew;
    private string _newNameDraft = "";
    private string? _pendingReplaceName;
    private string? _errorMessage;
    private ISettingsService? _subscribedSettings;
    private readonly Action<bool> _themeChanged;

    internal Node BuildForTests() => Build();
    internal string? ErrorMessageForTests => _errorMessage;
    internal string? PendingReplaceNameForTests => _pendingReplaceName;
    internal void SetHoveredPresetForTests(Guid? presetId) => _hoveredId = presetId;
    internal void SetRenameDraftForTests(string draft) => _renameDraft = draft;
    internal void SetNewNameDraftForTests(string draft)
    {
        _newNameDraft = draft;
        _errorMessage = null;
        _pendingReplaceName = null;
    }

    public GroupPresetsPopupView()
    {
        _themeChanged = _ => Invalidate();
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is GroupPresetsPopupView;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
        => false;

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not GroupPresetsPopupView next)
            return;

        Settings = next.Settings;
        Presets = next.Presets;
        CurrentTabPaths = next.CurrentTabPaths;
        DefaultNewPresetName = next.DefaultNewPresetName;
        CanSaveCurrent = next.CanSaveCurrent;
        IsBusy = next.IsBusy;
        Top = next.Top;
        Right = next.Right;
        OnApplyPreset = next.OnApplyPreset;
        OnRenamePreset = next.OnRenamePreset;
        OnRenamePresetChecked = next.OnRenamePresetChecked;
        OnDeletePreset = next.OnDeletePreset;
        OnRequestSaveCurrent = next.OnRequestSaveCurrent;
        OnSaveCurrentAsPreset = next.OnSaveCurrentAsPreset;
        OnSavePresetWithState = next.OnSavePresetWithState;
        OnTrySwitchTrigger = next.OnTrySwitchTrigger;
        OnDismiss = next.OnDismiss;

        if (IsMounted)
            SyncSettingsSubscription();
    }

    protected override void OnMount()
    {
        base.OnMount();
        ThemeStylesheet.Changed += _themeChanged;
        SyncSettingsSubscription();
    }

    protected override void OnUnmount()
    {
        ThemeStylesheet.Changed -= _themeChanged;
        UnsubscribeSettings();
        base.OnUnmount();
    }

    private void SyncSettingsSubscription()
    {
        if (ReferenceEquals(_subscribedSettings, Settings))
            return;
        UnsubscribeSettings();
        if (Settings != null)
        {
            _subscribedSettings = Settings;
            _subscribedSettings.SettingChanged += OnSettingChanged;
        }
    }

    private void UnsubscribeSettings()
    {
        if (_subscribedSettings != null)
        {
            _subscribedSettings.SettingChanged -= OnSettingChanged;
            _subscribedSettings = null;
        }
    }

    private void OnSettingChanged(string key)
    {
        if (!string.Equals(key, TabGroupPresets.SettingKey, StringComparison.Ordinal))
            return;

        if (Dispatcher.UIThread.CheckAccess())
        {
            if (IsMounted) Invalidate();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (IsMounted) Invalidate();
            });
        }
    }

    private IReadOnlyList<TabGroupPreset> LoadPresets()
    {
        if (Presets != null)
            return Presets;
        if (Settings == null)
            return [];
        try
        {
            return TabGroupPresets.Read(Settings);
        }
        catch
        {
            return [];
        }
    }

    private IReadOnlyList<TabGroupPreset> LoadLivePresetsForMutation(IReadOnlyList<TabGroupPreset> fallback)
    {
        if (Settings != null)
        {
            try { return TabGroupPresets.Read(Settings); }
            catch { return []; }
        }
        return fallback;
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var presets = LoadPresets();
        if (_renamingId != null && presets.All(p => p.Id != _renamingId))
            _renamingId = null;
        if (_confirmDeleteId != null && presets.All(p => p.Id != _confirmDeleteId))
            _confirmDeleteId = null;

        var popupHostRef = new Ref<Element>();

        var inner = new Div
        {
            Style = $"width:{PopupWidth:0.#}px;display:flex;flex-direction:column;overflow:hidden;",
            OnClick = e => e.StopPropagation()
        };

        // Header: icon + "工作组预设" (light popover dismisses on outside click / trigger toggle / Esc)
        var hdr = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;padding:10px 14px 8px 14px;border-bottom:1px solid var(--sidebar-divider);"
        };
        var titleRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:7px;min-width:0;" };
        titleRow.Children.Add(FluentIcon.Create(AppIcons.SquareMultiple, 14, dark ? "#A4AAB5" : "#4A505A"));
        titleRow.Children.Add(new Span("工作组预设")
        {
            Style = "font-size:12.5px;font-weight:600;color:var(--text-primary);white-space:nowrap;"
        });
        hdr.Children.Add(titleRow);
        inner.Children.Add(hdr);

        // Saved presets list
        var list = new Div
        {
            Style = "display:flex;flex-direction:column;gap:2px;padding:6px;max-height:280px;overflow-y:auto;"
        };

        if (presets.Count == 0)
        {
            var empty = new Div
            {
                Style = "padding:22px 12px;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:6px;"
            };
            empty.Children.Add(FluentIcon.Create(AppIcons.Folder, 20, dark ? "#686F7C" : "#A0A5AF"));
            empty.Children.Add(new Span("暂无工作组预设")
            {
                Style = "font-size:12px;color:var(--text-muted);"
            });
            list.Children.Add(empty);
        }
        else
        {
            for (var i = 0; i < presets.Count; i++)
            {
                var preset = presets[i];
                var accentHex = ResolvePresetColor(preset, i);
                list.Children.Add(BuildPresetRow(preset, accentHex, presets, dark));
            }
        }
        inner.Children.Add(list);

        if (!string.IsNullOrEmpty(_errorMessage))
        {
            inner.Children.Add(new Div
            {
                Style = "padding:0 12px 6px 12px;font-size:11px;color:var(--danger);",
                Children = { new Span(_errorMessage) }
            });
        }

        // Bottom action area: "保存当前工作组" or inline name composer
        var footer = new Div
        {
            Style = "padding:8px 10px 10px 10px;border-top:1px solid var(--sidebar-divider);display:flex;flex-direction:column;gap:6px;"
        };

        var canSave = CanSaveCurrent && !IsBusy && (OnRequestSaveCurrent != null || OnSavePresetWithState != null || OnSaveCurrentAsPreset != null || (Settings != null && CurrentTabPaths is { Count: > 0 }));
        if (_isSavingNew && !canSave)
        {
            _isSavingNew = false;
            _pendingReplaceName = null;
        }

        if (_isSavingNew)
        {
            var inputRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:6px;"
            };
            inputRow.Children.Add(new Input
            {
                Placeholder = "输入工作组名称",
                Value = _newNameDraft,
                Style = "flex:1;min-width:0;height:28px;padding:0 9px;border-radius:7px;border:none;background:var(--surface-muted);color:var(--text-primary);font-size:12.5px;outline:none;",
                OnInput = e =>
                {
                    _newNameDraft = e.Value ?? "";
                    var changed = _errorMessage != null || _pendingReplaceName != null;
                    _errorMessage = null;
                    _pendingReplaceName = null;
                    if (changed) Invalidate();
                },
                OnSubmit = _ => CommitSaveNew(presets, allowReplace: false)
            });
            footer.Children.Add(inputRow);

            if (!string.IsNullOrEmpty(_pendingReplaceName))
            {
                var replacePrompt = new Div
                {
                    Style = "display:flex;flex-direction:column;gap:6px;padding:6px 8px;border-radius:7px;background:var(--surface-muted);"
                };
                replacePrompt.Attributes["data-replace-confirm"] = "true";
                replacePrompt.Children.Add(new Span($"已存在名为“{_pendingReplaceName}”的工作组预设，是否替换？")
                {
                    Style = "font-size:11.5px;color:var(--text-primary);"
                });
                var replaceBtns = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:6px;" };
                var cancelReplaceBtn = GlobalControls.Button("取消", () =>
                {
                    _pendingReplaceName = null;
                    _errorMessage = null;
                    Invalidate();
                }, "ghost", compact: true);
                cancelReplaceBtn.Attributes["data-action"] = "cancel-replace";
                var confirmReplaceBtn = GlobalControls.Button("替换", () => CommitSaveNew(presets, allowReplace: true), "primary", compact: true);
                confirmReplaceBtn.Attributes["data-action"] = "confirm-replace";
                replaceBtns.Children.Add(cancelReplaceBtn);
                replaceBtns.Children.Add(confirmReplaceBtn);
                replacePrompt.Children.Add(replaceBtns);
                footer.Children.Add(replacePrompt);
            }
            else
            {
                var btnRow = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:6px;" };
                var cancelBtn = GlobalControls.Button("取消", () =>
                {
                    _isSavingNew = false;
                    _pendingReplaceName = null;
                    _errorMessage = null;
                    Invalidate();
                }, "ghost", compact: true);
                cancelBtn.Attributes["data-action"] = "cancel-save";
                var commitBtn = GlobalControls.Button("保存", () => CommitSaveNew(presets, allowReplace: false), "primary", compact: true);
                commitBtn.Attributes["data-action"] = "commit-save";
                btnRow.Children.Add(cancelBtn);
                btnRow.Children.Add(commitBtn);
                footer.Children.Add(btnRow);
            }
        }
        else
        {
            var saveBtn = GlobalControls.Button(
                "保存当前工作组",
                () =>
                {
                    if (!canSave) return;
                    if (OnRequestSaveCurrent != null)
                    {
                        OnRequestSaveCurrent();
                        return;
                    }
                    _isSavingNew = true;
                    _renamingId = null;
                    _confirmDeleteId = null;
                    _pendingReplaceName = null;
                    _errorMessage = null;
                    _newNameDraft = !string.IsNullOrWhiteSpace(DefaultNewPresetName) ? DefaultNewPresetName! : "";
                    Invalidate();
                },
                "secondary",
                compact: true,
                iconPath: AppIcons.Save,
                iconSize: 13);
            saveBtn.Attributes["data-action"] = "save-workgroup-preset";
            if (!canSave)
            {
                saveBtn.OnClick = null;
                saveBtn.Attributes["aria-disabled"] = "true";
                saveBtn.Attributes["disabled"] = "true";
            }
            saveBtn.Style = canSave
                ? "width:100%;height:30px;justify-content:center;border-radius:7px;font-size:12px;"
                : "width:100%;height:30px;justify-content:center;border-radius:7px;font-size:12px;opacity:0.45;pointer-events:none;";
            footer.Children.Add(saveBtn);
        }

        inner.Children.Add(footer);

        // Omit opacity/transform entrance animation so DrawBackdrop samples the live main target on frame 1.
        var popupHost = new Div
        {
            Ref = popupHostRef,
            Style = $"position:fixed;top:{Top:0.#}px;right:{Right:0.#}px;width:{PopupWidth:0.#}px;overflow:visible;z-index:520;",
            OnClick = e => e.StopPropagation(),
            Children =
            {
                new AwBackdropGlassSurface
                {
                    CornerRadius = 12f,
                    IsPopupGlass = true,
                    ForceLiveBlur = true,
                    OuterShadow = ShadowPreset.PopupGlass,
                    RimThickness = 0.5f,
                    Child = inner
                },
                new LightDismissWatcher
                {
                    Key = "group-presets-dismiss",
                    SurfaceGetter = () => popupHostRef.Current,
                    IgnoreRightClick = true,
                    OnOutsidePointerDown = e => OnTrySwitchTrigger?.Invoke(e.Position) == true,
                    OnDismiss = () => OnDismiss?.Invoke(),
                    DismissOnEscape = false,
                    OnKeyDown = ke =>
                    {
                        if (ke.Key != "Escape") return;
                        ke.StopPropagation();
                        if (_renamingId != null || _isSavingNew || _confirmDeleteId != null || _pendingReplaceName != null)
                        {
                            _renamingId = null;
                            _isSavingNew = false;
                            _confirmDeleteId = null;
                            _pendingReplaceName = null;
                            _errorMessage = null;
                            Invalidate();
                        }
                        else
                        {
                            OnDismiss?.Invoke();
                        }
                    }
                }
            }
        };

        return popupHost;
    }

    private Node BuildPresetRow(
        TabGroupPreset preset,
        string accentHex,
        IReadOnlyList<TabGroupPreset> allPresets,
        bool dark)
    {
        var isHovered = _hoveredId == preset.Id;
        var isRenaming = _renamingId == preset.Id;
        var isConfirmingDelete = _confirmDeleteId == preset.Id;
        var tabCount = preset.Session?.Paths?.Length ?? 0;

        if (isRenaming)
        {
            var editRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:5px;padding:4px 6px;border-radius:7px;background:var(--surface-muted);"
            };
            editRow.Children.Add(FluentIcon.Create(AppIcons.Folder, 14, accentHex));
            editRow.Children.Add(new Input
            {
                Value = _renameDraft,
                Placeholder = "工作组名称",
                Style = "flex:1;min-width:0;height:24px;padding:0 6px;border-radius:5px;border:none;background:var(--surface-elevated);color:var(--text-primary);font-size:12.5px;outline:none;",
                OnInput = e =>
                {
                    _renameDraft = e.Value ?? "";
                    if (_errorMessage != null) { _errorMessage = null; Invalidate(); }
                },
                OnSubmit = _ => CommitRename(preset, allPresets)
            });

            var okBtn = GlobalControls.Button(
                null,
                () => CommitRename(preset, allPresets),
                "primary",
                iconPath: AppIcons.Checkmark,
                iconSize: 12,
                title: "保存",
                isIconOnly: true);
            okBtn.Attributes["data-action"] = "commit-rename-preset";
            okBtn.Style = "width:22px;height:22px;min-width:22px;min-height:22px;border-radius:5px;padding:0;";
            editRow.Children.Add(okBtn);

            var cancelBtn = GlobalControls.Button(
                null,
                () =>
                {
                    _renamingId = null;
                    _errorMessage = null;
                    Invalidate();
                },
                "ghost",
                iconPath: AppIcons.Close,
                iconSize: 10,
                title: "取消",
                isIconOnly: true);
            cancelBtn.Attributes["data-action"] = "cancel-rename-preset";
            cancelBtn.Style = "width:22px;height:22px;min-width:22px;min-height:22px;border-radius:5px;padding:0;";
            editRow.Children.Add(cancelBtn);
            return editRow;
        }

        var row = new Div
        {
            Style = isHovered && !IsBusy
                ? "min-height:36px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;padding:5px 8px;border-radius:7px;background:var(--interaction-hover);cursor:pointer;transition:background-color 100ms ease;"
                : (IsBusy
                    ? "min-height:36px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;padding:5px 8px;border-radius:7px;background:transparent;opacity:0.55;pointer-events:none;transition:background-color 100ms ease;"
                    : "min-height:36px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;padding:5px 8px;border-radius:7px;background:transparent;cursor:pointer;transition:background-color 100ms ease;"),
            OnPointerEnter = _ =>
            {
                if (_hoveredId != preset.Id)
                {
                    _hoveredId = preset.Id;
                    Invalidate();
                }
            },
            OnPointerLeave = _ =>
            {
                if (_hoveredId == preset.Id)
                {
                    _hoveredId = null;
                    Invalidate();
                }
            },
            OnClick = IsBusy
                ? null
                : e =>
                {
                    e.StopPropagation();
                    if (isConfirmingDelete || IsBusy) return;
                    OnApplyPreset?.Invoke(preset);
                    OnDismiss?.Invoke();
                }
        };
        row.Attributes["data-preset-id"] = preset.Id.ToString("N");
        row.Attributes["data-preset-name"] = preset.Name;
        if (IsBusy)
            row.Attributes["aria-disabled"] = "true";
        row.Attributes["title"] = $"{preset.Name}（{tabCount} 个页签）";

        var left = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex:1;min-width:0;" };
        left.Children.Add(new Div
        {
            Style = "width:24px;height:24px;border-radius:6px;display:flex;align-items:center;justify-content:center;flex-shrink:0;",
            Children = { FluentIcon.Create(AppIcons.FolderSolid, 15, accentHex) }
        });

        var textCol = new Div { Style = "display:flex;flex-direction:column;gap:1px;flex:1;min-width:0;" };
        textCol.Children.Add(new Span(preset.Name)
        {
            Style = "font-size:13px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });
        textCol.Children.Add(new Span($"{tabCount} 个页签")
        {
            Style = "font-size:11px;color:var(--text-muted);"
        });
        left.Children.Add(textCol);
        row.Children.Add(left);

        if (isConfirmingDelete)
        {
            var confirmRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;",
                OnClick = e => e.StopPropagation()
            };
            var delConfirm = new Div
            {
                Class = "btn compact",
                Style = "height:22px;padding:0 8px;border-radius:5px;background:var(--danger);color:var(--btn-danger-fg);font-size:11px;font-weight:600;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    ExecuteDelete(preset);
                },
                Children = { new Span("删除") }
            };
            delConfirm.Attributes["data-action"] = "confirm-delete-preset";
            var delCancel = GlobalControls.Button("取消", () =>
            {
                _confirmDeleteId = null;
                Invalidate();
            }, "ghost", compact: true);
            delCancel.Attributes["data-action"] = "cancel-delete-preset";
            delCancel.Style = "height:22px;padding:0 6px;border-radius:5px;font-size:11px;";
            confirmRow.Children.Add(delCancel);
            confirmRow.Children.Add(delConfirm);
            row.Children.Add(confirmRow);
        }
        else if (isHovered && !IsBusy)
        {
            var actions = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
                OnClick = e => e.StopPropagation()
            };
            var renameBtn = GlobalControls.Button(
                null,
                () =>
                {
                    _renamingId = preset.Id;
                    _confirmDeleteId = null;
                    _isSavingNew = false;
                    _pendingReplaceName = null;
                    _errorMessage = null;
                    _renameDraft = preset.Name;
                    Invalidate();
                },
                "ghost",
                iconPath: AppIcons.Edit,
                iconSize: 12,
                title: "重命名",
                isIconOnly: true);
            renameBtn.Attributes["data-action"] = "rename-preset";
            renameBtn.Style = "width:24px;height:24px;min-width:24px;min-height:24px;border-radius:5px;padding:0;";
            actions.Children.Add(renameBtn);

            var deleteBtn = new Div
            {
                Class = "btn ghost icon-btn",
                Style = "width:24px;height:24px;min-width:24px;min-height:24px;border-radius:5px;padding:0;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    _confirmDeleteId = preset.Id;
                    _renamingId = null;
                    _errorMessage = null;
                    Invalidate();
                },
                Children = { FluentIcon.Create(AppIcons.Delete, 12, dark ? "#FF8D94" : "#BF3B43") }
            };
            deleteBtn.Attributes["title"] = "删除";
            deleteBtn.Attributes["data-action"] = "delete-preset";
            actions.Children.Add(deleteBtn);
            row.Children.Add(actions);
        }

        return row;
    }

    private void CommitRename(TabGroupPreset preset, IReadOnlyList<TabGroupPreset> allPresets)
    {
        var trimmed = _renameDraft.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            _errorMessage = "名称不能为空";
            Invalidate();
            return;
        }

        var currentPresets = LoadLivePresetsForMutation(allPresets);
        if (currentPresets.Any(p => p.Id != preset.Id && string.Equals(p.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            _errorMessage = "已存在同名工作组预设";
            Invalidate();
            return;
        }

        if (OnRenamePresetChecked != null)
        {
            if (!OnRenamePresetChecked(preset, trimmed))
            {
                _errorMessage = "已存在同名工作组预设";
                Invalidate();
                return;
            }
        }
        else if (OnRenamePreset != null)
        {
            OnRenamePreset(preset, trimmed);
        }
        else if (Settings != null)
        {
            var current = currentPresets.FirstOrDefault(p => p.Id == preset.Id);
            if (current != null)
                TabGroupPresets.Save(Settings, current with { Name = trimmed });
        }

        _renamingId = null;
        _errorMessage = null;
        Invalidate();
    }

    private void ExecuteDelete(TabGroupPreset preset)
    {
        if (OnDeletePreset != null)
            OnDeletePreset(preset);
        else if (Settings != null)
            TabGroupPresets.Delete(Settings, preset.Id);

        _confirmDeleteId = null;
        _errorMessage = null;
        Invalidate();
    }

    private void CommitSaveNew(IReadOnlyList<TabGroupPreset> allPresets, bool allowReplace)
    {
        if (!CanSaveCurrent || IsBusy)
            return;

        var trimmed = _newNameDraft.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            _pendingReplaceName = null;
            _errorMessage = "请输入工作组名称";
            Invalidate();
            return;
        }

        var currentPresets = LoadLivePresetsForMutation(allPresets);
        var existing = currentPresets.FirstOrDefault(p => string.Equals(p.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (existing != null && (!allowReplace || !string.Equals(_pendingReplaceName, trimmed, StringComparison.Ordinal)))
        {
            _pendingReplaceName = trimmed;
            _errorMessage = null;
            Invalidate();
            return;
        }

        if (OnSavePresetWithState != null)
        {
            var saved = OnSavePresetWithState(trimmed);
            if (saved == null)
            {
                _pendingReplaceName = null;
                _errorMessage = "保存失败，请检查页签路径";
                Invalidate();
                return;
            }
            _isSavingNew = false;
            _newNameDraft = "";
            _pendingReplaceName = null;
            _errorMessage = null;
            Invalidate();
            return;
        }

        if (OnSaveCurrentAsPreset != null)
        {
            OnSaveCurrentAsPreset(trimmed);
            _isSavingNew = false;
            _newNameDraft = "";
            _pendingReplaceName = null;
            _errorMessage = null;
            Invalidate();
            return;
        }

        if (Settings == null || CurrentTabPaths == null)
        {
            _pendingReplaceName = null;
            _errorMessage = "当前无法保存页签快照";
            Invalidate();
            return;
        }

        var validPaths = CurrentTabPaths
            .Select(p => string.IsNullOrWhiteSpace(p) ? null : p)
            .ToArray();
        var indices = validPaths
            .Select((p, idx) => (p, idx))
            .Where(x => x.p != null)
            .Select(x => x.idx)
            .ToArray();

        if (indices.Length == 0)
        {
            _pendingReplaceName = null;
            _errorMessage = "当前没有可保存的文件夹页签";
            Invalidate();
            return;
        }

        var groupId = Guid.NewGuid();
        var colorIndex = currentPresets.Count % ChromiumTabStripSurface.GroupPalette.Length;
        var groupSession = new FolderTabGroupSession(
            groupId,
            trimmed,
            colorIndex,
            IsCollapsed: false,
            TabIndices: indices,
            Layout: PaneLayout.Single,
            PaneIndices: [indices[0]],
            SelectedIndex: indices[0],
            ActivePaneSlotIndex: 0);

        var preset = TabGroupPreset.Capture(trimmed, validPaths, groupSession, existing?.Id);
        if (preset == null)
        {
            _pendingReplaceName = null;
            _errorMessage = "保存失败，请检查页签路径";
            Invalidate();
            return;
        }

        TabGroupPresets.Save(Settings, preset);
        ToastManager.Show($"已保存工作组「{trimmed}」", "success");
        _isSavingNew = false;
        _newNameDraft = "";
        _pendingReplaceName = null;
        _errorMessage = null;
        Invalidate();
    }

    private static string ResolvePresetColor(TabGroupPreset preset, int fallbackIndex)
    {
        var palette = ChromiumTabStripSurface.GroupPalette;
        var colorIndex = preset.Session?.Groups is { Length: > 0 } groups
            ? Math.Abs(groups[0].ColorIndex) % palette.Length
            : fallbackIndex % palette.Length;
        return palette[colorIndex];
    }
}
