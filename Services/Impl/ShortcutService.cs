using MacExplorer.Serialization;
using System.Text.Json;
using Avalonia.Input;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Services.Impl;

internal sealed class ShortcutService : IShortcutService, IDisposable
{
    internal const string LegacyBindingsKey = "shortcut_bindings_v1";
    internal const string BindingsKey = "shortcut_bindings_v2";
    internal const string HintsKey = "shortcut_hints_enabled";
    private readonly ISettingsService? _settings;
    private Dictionary<string, ShortcutBinding[]> _overrides = new(StringComparer.Ordinal);
    private Action<Key, KeyModifiers>? _capture;
    private static readonly ShortcutService Defaults = new(null);
    internal static IShortcutService Resolve() => App.Services?.GetService<IShortcutService>() ?? Defaults;
    public event Action? Changed;
    public event Action? RecordingChanged;
    public IReadOnlyList<ShortcutDefinition> Definitions { get; } = BuildDefinitions();
    public bool IsRecording => _capture != null;
    public bool HintsEnabled
    {
        get => _settings?.Get(HintsKey, true) ?? true;
        set => _settings?.Set(HintsKey, value);
    }

    public ShortcutService(ISettingsService? settings)
    {
        _settings = settings;
        Load();
        if (settings != null) settings.SettingChanged += OnSettingChanged;
    }

    public IReadOnlyList<ShortcutBinding> GetBindings(string id) => _overrides.TryGetValue(id, out var bindings)
        ? bindings : Definitions.First(d => d.Id == id).Defaults;
    public string GetDisplay(string id)
    {
        var bindings = GetBindings(id);
        return bindings.Count == 0 ? string.Empty : bindings[0].Display;
    }
    public bool Matches(string id, KeyEventArgs e) => !IsRecording && GetBindings(id).Any(b => b.Matches(e));

    public bool TrySet(string id, ShortcutBinding binding, out string? error)
        => TrySet(id, binding, out error, out _);

    public bool TrySet(string id, ShortcutBinding binding, out string? error, out ShortcutDefinition? conflict)
    {
        var definition = Definitions.First(d => d.Id == id);
        error = Validate(definition, binding);
        conflict = null;
        if (error != null) return false;
        conflict = FindConflict(definition, [binding]);
        if (conflict != null)
        {
            error = conflict.IsEditable
                ? LocalizationText.Get("已被“{0}”占用", conflict.DisplayName)
                : LocalizationText.Get("已被系统保留快捷键“{0}”占用", conflict.DisplayName);
            return false;
        }
        _overrides[id] = [binding];
        Save();
        return true;
    }

    public bool TrySetReplacingConflict(string id, ShortcutBinding binding, out string? error)
    {
        var definition = Definitions.First(d => d.Id == id);
        error = Validate(definition, binding);
        if (error != null) return false;
        var conflicts = FindConflicts(definition, [binding]);
        var locked = conflicts.FirstOrDefault(c => !c.IsEditable);
        if (locked != null)
        {
            error = LocalizationText.Get("已被系统保留快捷键“{0}”占用", locked.DisplayName);
            return false;
        }
        foreach (var other in conflicts)
        {
            var remaining = GetBindings(other.Id).Where(b => b != binding).ToArray();
            _overrides[other.Id] = remaining;
        }
        _overrides[id] = [binding];
        Save();
        return true;
    }

    public bool TryClear(string id, out string? error)
    {
        var definition = Definitions.First(d => d.Id == id);
        if (!definition.IsEditable)
        {
            error = LocalizationText.Get("此快捷键为系统保留，不可修改");
            return false;
        }
        _overrides[id] = [];
        error = null;
        Save();
        return true;
    }

    public bool TryReset(string id, out string? error)
    {
        var definition = Definitions.First(d => d.Id == id);
        if (!definition.IsEditable) { error = LocalizationText.Get("此快捷键为系统保留，不可修改"); return false; }
        var conflict = FindConflict(definition, definition.Defaults);
        error = conflict == null ? null : LocalizationText.Get("默认组合已被“{0}”占用", conflict.DisplayName);
        if (conflict != null) return false;
        _overrides.Remove(id);
        Save();
        return true;
    }

    public void ResetAll() { _overrides.Clear(); Save(); }

    private ShortcutDefinition? FindConflict(ShortcutDefinition definition, IReadOnlyList<ShortcutBinding> bindings)
        => FindConflicts(definition, bindings).FirstOrDefault();

    private List<ShortcutDefinition> FindConflicts(ShortcutDefinition definition, IReadOnlyList<ShortcutBinding> bindings)
    {
        if (bindings.Count == 0) return [];
        return Definitions.Where(other => other.Id != definition.Id && (other.Scope & definition.Scope) != 0
            && GetBindings(other.Id).Any(bindings.Contains)).ToList();
    }

    private static string? Validate(ShortcutDefinition definition, ShortcutBinding binding)
    {
        if (!definition.IsEditable) return LocalizationText.Get("此快捷键为系统保留，不可修改");
        if (!Enum.IsDefined(binding.Key) || binding.Key == Key.None || IsModifier(binding.Key)) return LocalizationText.Get("请按下一个主键");
        if (binding.Key == Key.Escape) return LocalizationText.Get("Esc 用于取消录制");
        if ((binding.Modifiers & ~(KeyModifiers.Meta | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift)) != 0)
            return LocalizationText.Get("不支持此组合");
        if (IsSystemReserved(binding))
            return OperatingSystem.IsMacOS()
                ? LocalizationText.Get("此组合由 macOS 使用")
                : LocalizationText.Get("此组合由 Windows 使用");
        return null;
    }

    internal static bool IsModifier(Key key) => key is Key.LWin or Key.RWin or Key.LeftCtrl or Key.RightCtrl
        or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift;
    internal static bool IsTextEditingGesture(KeyEventArgs e) =>
        e.Key is Key.C or Key.X or Key.V or Key.A or Key.Z
        && (e.KeyModifiers is KeyModifiers.Meta or KeyModifiers.Control
            || e.Key == Key.Z && e.KeyModifiers is (KeyModifiers.Meta | KeyModifiers.Shift) or (KeyModifiers.Control | KeyModifiers.Shift));
    private static bool IsSystemReserved(ShortcutBinding b)
    {
        if (!OperatingSystem.IsMacOS())
        {
            if (b.Modifiers.HasFlag(KeyModifiers.Meta))
                return true;
            return b.Key switch
            {
                Key.Delete => b.Modifiers == (KeyModifiers.Control | KeyModifiers.Alt),
                Key.F4 => b.Modifiers == KeyModifiers.Alt,
                Key.Tab => b.Modifiers is KeyModifiers.Alt or (KeyModifiers.Alt | KeyModifiers.Shift),
                Key.Escape => b.Modifiers is KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift),
                _ => false
            };
        }

        return b.Key switch
        {
            Key.Tab => b.Modifiers is KeyModifiers.Meta or (KeyModifiers.Meta | KeyModifiers.Shift),
            Key.Space => b.Modifiers is KeyModifiers.Meta or (KeyModifiers.Meta | KeyModifiers.Control) or (KeyModifiers.Meta | KeyModifiers.Alt),
            Key.Q => b.Modifiers is (KeyModifiers.Meta | KeyModifiers.Control) or (KeyModifiers.Meta | KeyModifiers.Shift)
                or (KeyModifiers.Meta | KeyModifiers.Shift | KeyModifiers.Alt),
            Key.D => b.Modifiers == (KeyModifiers.Meta | KeyModifiers.Alt),
            Key.Escape => b.Modifiers == (KeyModifiers.Meta | KeyModifiers.Alt),
            Key.D3 or Key.D4 or Key.D5 or Key.D6 => b.Modifiers == (KeyModifiers.Meta | KeyModifiers.Shift)
                || b.Modifiers == (KeyModifiers.Meta | KeyModifiers.Shift | KeyModifiers.Control),
            Key.OemTilde => b.Modifiers is KeyModifiers.Meta or (KeyModifiers.Meta | KeyModifiers.Shift),
            _ => false
        };
    }

    private void Save()
    {
        if (_settings != null)
            _settings.Set(BindingsKey, JsonSerializer.Serialize(_overrides, AppJsonContext.Default.DictionaryStringShortcutBindingArray));
        else Changed?.Invoke();
    }
    private void OnSettingChanged(string key)
    {
        if (key is BindingsKey or LegacyBindingsKey) Load();
        if (key is BindingsKey or LegacyBindingsKey or HintsKey) Changed?.Invoke();
    }
    private void Load()
    {
        _overrides = new(StringComparer.Ordinal);
        var jsonV2 = _settings?.Get(BindingsKey);
        if (!string.IsNullOrWhiteSpace(jsonV2))
        {
            try
            {
                var saved = JsonSerializer.Deserialize(jsonV2, AppJsonContext.Default.DictionaryStringShortcutBindingArray);
                if (saved != null)
                {
                    foreach (var (id, bindings) in saved)
                    {
                        if (Definitions.FirstOrDefault(d => d.Id == id) is not { IsEditable: true } definition) continue;
                        if (bindings == null) continue;
                        if (bindings.Length == 0)
                        {
                            _overrides[id] = [];
                            continue;
                        }
                        var valid = bindings.Where(b => b != null && Validate(definition, b) == null).Distinct().ToArray();
                        if (valid.Length > 0) _overrides[id] = valid;
                    }
                }
            }
            catch (JsonException ex) { System.Diagnostics.Trace.TraceWarning($"Shortcut settings v2: {ex.Message}"); }
        }
        else
        {
            var legacyJson = _settings?.Get(LegacyBindingsKey);
            if (!string.IsNullOrWhiteSpace(legacyJson))
            {
                try
                {
                    var saved = JsonSerializer.Deserialize(legacyJson, AppJsonContext.Default.DictionaryStringShortcutBinding);
                    if (saved != null)
                    {
                        foreach (var (id, binding) in saved)
                            if (binding != null && Definitions.FirstOrDefault(d => d.Id == id) is { IsEditable: true } definition
                                && Validate(definition, binding) == null)
                                _overrides[id] = [binding];
                    }
                }
                catch (JsonException ex) { System.Diagnostics.Trace.TraceWarning($"Shortcut settings v1: {ex.Message}"); }
            }
        }

        // Validate the final set together, so a valid reassignment of a freed default survives restart.
        bool removed;
        do
        {
            removed = false;
            foreach (var id in _overrides.Keys.ToArray())
            {
                var bindings = _overrides[id];
                if (bindings.Length == 0) continue;
                var definition = Definitions.First(d => d.Id == id);
                if (FindConflict(definition, bindings) == null) continue;
                _overrides.Remove(id);
                removed = true;
            }
        } while (removed);
    }

    public IDisposable BeginRecording(Action<Key, KeyModifiers> capture)
    {
        _capture = capture;
        RecordingChanged?.Invoke();
        return new RecordingSession(this, capture);
    }
    public bool Capture(Key key, KeyModifiers modifiers)
    {
        if (_capture == null) return false;
        _capture(key, modifiers);
        return true;
    }
    private sealed class RecordingSession(ShortcutService owner, Action<Key, KeyModifiers> capture) : IDisposable
    {
        public void Dispose()
        {
            if (owner._capture != capture) return;
            owner._capture = null;
            owner.RecordingChanged?.Invoke();
        }
    }
    public void Dispose()
    {
        if (_settings != null) _settings.SettingChanged -= OnSettingChanged;
        _capture = null;
    }

    private static IReadOnlyList<ShortcutDefinition> BuildDefinitions()
    {
        var isMac = OperatingSystem.IsMacOS();
        var cmd = Platforms.Abstractions.PlatformShortcuts.PrimaryModifier;
        const KeyModifiers shift = KeyModifiers.Shift;
        const ShortcutScope browser = ShortcutScope.Browser, files = ShortcutScope.Browser | ShortcutScope.Delivery;
        var definitions = new List<ShortcutDefinition>();
        void Add(string id, string name, string group, ShortcutScope scope, Key key, KeyModifiers? mods = null,
            params ShortcutBinding[] aliases) => definitions.Add(new(id, name, group, scope,
                new[] { new ShortcutBinding(key, mods ?? cmd) }.Concat(aliases).ToArray()));
        void Fixed(string id, string name, string group, ShortcutScope scope, string context, params ShortcutBinding[] keys)
            => definitions.Add(new(id, name, group, scope, keys, false, context));

        Add(ShortcutIds.PageSearch, "页面搜索", "搜索与页签", browser, Key.F);
        Add(ShortcutIds.GlobalSearch, "全局搜索", "搜索与页签", browser, Key.K, cmd, new ShortcutBinding(Key.F, cmd | shift));
        Add(ShortcutIds.GitWorkspace, "Git 工作台", "搜索与页签", browser, Key.G, cmd | shift);
        Add(ShortcutIds.NewTab, "新建页签", "搜索与页签", browser, Key.T);
        Add(ShortcutIds.CloseTab, "关闭页签", "搜索与页签", browser, Key.W);
        Add(ShortcutIds.NextTab, "下一个页签", "搜索与页签", browser, Key.Tab, KeyModifiers.Control);
        Add(ShortcutIds.PreviousTab, "上一个页签", "搜索与页签", browser, Key.Tab, KeyModifiers.Control | shift);

        Add(ShortcutIds.PathInput, "编辑路径", "导航", browser, Key.L);
        Add(ShortcutIds.Home, "回到工作台", "导航", files, Key.H, cmd | shift,
            isMac ? [new ShortcutBinding(Key.H, KeyModifiers.Control | shift)] : []);
        Add(ShortcutIds.Up, "上级目录", "导航", files, Key.Up, isMac ? cmd : KeyModifiers.Alt,
            isMac ? [new ShortcutBinding(Key.Up, KeyModifiers.Control)] : []);
        Add(ShortcutIds.UpKey, "上级目录（备用键）", "导航", browser, Key.Back, KeyModifiers.None);
        Add(ShortcutIds.Back, "后退", "导航", files, isMac ? Key.OemOpenBrackets : Key.Left, isMac ? cmd : KeyModifiers.Alt,
            isMac
                ? [new ShortcutBinding(Key.OemOpenBrackets, KeyModifiers.Control)]
                : [new ShortcutBinding(Key.OemOpenBrackets, cmd)]);
        Add(ShortcutIds.Forward, "前进", "导航", files, isMac ? Key.OemCloseBrackets : Key.Right, isMac ? cmd : KeyModifiers.Alt,
            isMac
                ? [new ShortcutBinding(Key.OemCloseBrackets, KeyModifiers.Control), new ShortcutBinding(Key.Right, cmd)]
                : [new ShortcutBinding(Key.OemCloseBrackets, cmd)]);
        Add(ShortcutIds.Refresh, "刷新", "导航", files, Key.R, cmd,
            isMac
                ? [new ShortcutBinding(Key.R, KeyModifiers.Control)]
                : [new ShortcutBinding(Key.F5, KeyModifiers.None)]);

        foreach (var (id, name, key, mods) in new[]
        {
            (ShortcutIds.Copy, "复制文件", Key.C, cmd), (ShortcutIds.Cut, "剪切文件", Key.X, cmd),
            (ShortcutIds.Paste, "粘贴文件", Key.V, cmd), (ShortcutIds.SelectAll, "全选文件", Key.A, cmd),
            (ShortcutIds.Open, "打开文件", Key.O, cmd), (ShortcutIds.Info, "查看文件信息", Key.I, cmd),
            (ShortcutIds.NewFile, "新建文本文件", Key.N, cmd), (ShortcutIds.NewFolder, "新建文件夹", Key.N, cmd | shift),
            (ShortcutIds.BatchRename, "批量重命名", Key.R, cmd | shift), (ShortcutIds.CopyPath, "复制路径", Key.C, cmd | shift),
            (ShortcutIds.Trash, isMac ? "移到废纸篓" : "移到回收站", Key.Back, cmd),
            (ShortcutIds.PreviewPane, "切换预览面板", Key.P, cmd | shift)
        })
        {
            var aliases = new List<ShortcutBinding>();
            if (isMac)
                aliases.Add(new ShortcutBinding(key, (mods & ~cmd) | KeyModifiers.Control));
            else if (id == ShortcutIds.Open)
                aliases.Add(new ShortcutBinding(Key.Enter, KeyModifiers.None));
            Add(id, name, "文件操作", files, key, mods, aliases.ToArray());
        }
        Add(ShortcutIds.Undo, "撤销文件操作", "文件操作", browser, Key.Z);
        Add(ShortcutIds.Rename, "重命名／批量重命名", "文件操作", browser, isMac ? Key.Enter : Key.F2, KeyModifiers.None);
        Add(ShortcutIds.Preview, "预览文件", "文件操作", files, Key.Space, KeyModifiers.None);
        Add(ShortcutIds.Delete, isMac ? "移到废纸篓（删除键）" : "移到回收站（删除键）", "文件操作", browser, Key.Delete, KeyModifiers.None);

        Add(ShortcutIds.FullScreen, "切换全屏", "窗口", ShortcutScope.All,
            isMac ? Key.F : Key.F11,
            isMac ? cmd | KeyModifiers.Control : KeyModifiers.None);
        if (isMac)
        {
            Fixed("native.hide", "隐藏应用", "窗口", ShortcutScope.All, "系统保留", new ShortcutBinding(Key.H, cmd));
            Fixed("native.hide-others", "隐藏其他应用", "窗口", ShortcutScope.All, "系统保留", new ShortcutBinding(Key.Q, cmd | KeyModifiers.Alt));
            Fixed("native.quit", "退出应用", "窗口", ShortcutScope.All, "系统保留", new ShortcutBinding(Key.Q, cmd));
        }
        else
        {
            Fixed("native.quit", "退出应用", "窗口", ShortcutScope.All, "系统保留", new ShortcutBinding(Key.F4, KeyModifiers.Alt));
        }

        Add(ShortcutIds.GitChanges, "切换到变更", "Git 工作台", ShortcutScope.Git, Key.D1, cmd);
        Add(ShortcutIds.GitHistory, "切换到历史", "Git 工作台", ShortcutScope.Git, Key.D2, cmd);
        Add(ShortcutIds.GitPull, "拉取当前仓库", "Git 工作台", ShortcutScope.Git, Key.P, cmd | shift);
        Add(ShortcutIds.GitPush, "推送当前仓库", "Git 工作台", ShortcutScope.Git, Key.U, cmd | shift);
        Add(ShortcutIds.GitRefresh, "刷新仓库状态", "Git 工作台", ShortcutScope.Git, Key.R, cmd);
        Add(ShortcutIds.GitReload, "重新加载仓库列表", "Git 工作台", ShortcutScope.Git, Key.R, cmd | shift);
        Add(ShortcutIds.GitStage, "暂存／取消暂存", "Git 工作台", ShortcutScope.Git, Key.Space, KeyModifiers.None);
        Add(ShortcutIds.GitCommit, "提交", "Git 工作台", ShortcutScope.Git, Key.Enter, cmd);

        foreach (var (id, name, key, mods) in new[]
        {
            (ShortcutIds.EditorSave, "保存", Key.S, cmd), (ShortcutIds.EditorSaveAs, "另存为", Key.S, cmd | shift),
            (ShortcutIds.EditorClose, "关闭文档", Key.W, cmd), (ShortcutIds.EditorFind, "查找", Key.F, cmd),
            (ShortcutIds.EditorFindNext, "下一个匹配", Key.G, cmd), (ShortcutIds.EditorFindPrevious, "上一个匹配", Key.G, cmd | shift),
            (ShortcutIds.EditorBold, "粗体", Key.B, cmd), (ShortcutIds.EditorItalic, "斜体", Key.I, cmd), (ShortcutIds.EditorLink, "插入链接", Key.K, cmd)
        })
        {
            Add(id, name, "文本编辑", ShortcutScope.Editor, key, mods);
        }
        foreach (var (id, name, key, mods) in new[]
        {
            ("copy", "复制文字", Key.C, cmd), ("cut", "剪切文字", Key.X, cmd), ("paste", "粘贴文字", Key.V, cmd),
            ("all", "全选文字", Key.A, cmd), ("undo", "撤销编辑", Key.Z, cmd), ("redo", "重做编辑", Key.Z, cmd | shift)
        })
        {
            Fixed("editor." + id, name, "文本编辑", ShortcutScope.Editor | ShortcutScope.Text, "输入框标准键", new ShortcutBinding(key, mods));
        }

        Fixed("fixed.selection", "移动选择／焦点", "系统与基础操作", ShortcutScope.All, "系统保留",
            new ShortcutBinding(Key.Up, 0), new ShortcutBinding(Key.Down, 0), new ShortcutBinding(Key.Left, 0), new ShortcutBinding(Key.Right, 0));
        Fixed("fixed.escape", "关闭弹层／取消", "系统与基础操作", ShortcutScope.All, "系统保留", new ShortcutBinding(Key.Escape, 0));
        return definitions.AsReadOnly();
    }
}
