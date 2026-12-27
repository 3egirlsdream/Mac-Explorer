using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.LogicalTree;

namespace MacExplorer.Controls;

/// <summary>Defers building a Popup's visual subtree until it is first opened or explicitly materialized.</summary>
public class LazyPopup : Popup
{
    private INameScope? _contentScope;
    private bool _loading;

    public IControlTemplate? ContentTemplate { get; set; }
    public bool IsContentLoaded => _contentScope != null;
    protected override Type StyleKeyOverride => typeof(Popup);

    public event Action? ContentLoaded;

    public void EnsureContent()
    {
        if (IsContentLoaded || _loading || ContentTemplate == null)
            return;

        _loading = true;
        try
        {
            var built = ContentTemplate.Build(new TemplatedControl())
                ?? throw new InvalidOperationException($"Missing ContentTemplate for LazyPopup '{Name}'.");
            _contentScope = built.NameScope;
            Child = built.Result;
            ContentLoaded?.Invoke();
        }
        finally
        {
            _loading = false;
        }
    }

    public T? FindContentControl<T>(string name) where T : Control => _contentScope?.Find<T>(name);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == IsOpenProperty && change.GetNewValue<bool>())
            EnsureContent();
        base.OnPropertyChanged(change);
    }
}

/// <summary>Replaces a completed XAML NameScope with an open Avalonia NameScope when lazy controls materialize.</summary>
internal static class MutableOverlayNameScope
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, Dictionary<string, WeakReference<object>>> DynamicNames = new();

    public static void Register(Control owner, string name, object? element)
    {
        if (element == null || string.IsNullOrEmpty(name))
            return;

        var current = NameScope.GetNameScope(owner);
        if (current is null or { IsCompleted: true })
        {
            current = RebuildScope(owner, current, excludedName: null);
            NameScope.SetNameScope(owner, current);
        }

        var map = DynamicNames.GetOrCreateValue(owner);
        map[name] = new WeakReference<object>(element);
        var existing = current.Find(name);
        if (existing == null)
        {
            current.Register(name, element);
        }
        else if (!ReferenceEquals(existing, element))
        {
            current = RebuildScope(owner, current, excludedName: name);
            current.Register(name, element);
            NameScope.SetNameScope(owner, current);
        }
    }

    public static void Unregister(Control owner, string name)
    {
        if (string.IsNullOrEmpty(name))
            return;

        if (DynamicNames.TryGetValue(owner, out var map))
            map.Remove(name);

        var current = NameScope.GetNameScope(owner);
        if (current == null || current.Find(name) == null)
            return;

        NameScope.SetNameScope(owner, RebuildScope(owner, current, excludedNames: [name]));
    }

    public static void Unregister(Control owner, params string[] names)
    {
        if (names.Length == 0)
            return;

        HashSet<string>? excluded = null;
        var hasDynamicMap = DynamicNames.TryGetValue(owner, out var map);
        var current = NameScope.GetNameScope(owner);
        var needsRebuild = false;

        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name)) continue;
            if (hasDynamicMap) map!.Remove(name);
            if (current != null && current.Find(name) != null)
            {
                needsRebuild = true;
                (excluded ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
            }
        }

        if (needsRebuild && current != null)
            NameScope.SetNameScope(owner, RebuildScope(owner, current, excluded));
    }

    private static NameScope RebuildScope(Control owner, INameScope? previous, string? excludedName)
        => RebuildScope(owner, previous, string.IsNullOrEmpty(excludedName) ? null : new HashSet<string>(StringComparer.Ordinal) { excludedName });

    private static NameScope RebuildScope(Control owner, INameScope? previous, HashSet<string>? excludedNames)
    {
        var replacement = new NameScope();
        if (previous != null)
        {
            void CopyNames(Control? root)
            {
                if (root == null) return;
                foreach (var named in root.GetSelfAndLogicalDescendants().OfType<INamed>())
                {
                    if (!string.IsNullOrEmpty(named.Name)
                        && (excludedNames == null || !excludedNames.Contains(named.Name))
                        && ReferenceEquals(previous.Find(named.Name), named)
                        && replacement.Find(named.Name) == null)
                    {
                        replacement.Register(named.Name, named);
                    }
                }
            }
            CopyNames(owner);
            if (owner is AppWindow appWindow)
            {
                CopyNames(appWindow.TitleBarContent);
                CopyNames(appWindow.TitleBarBackgroundContent);
                CopyNames(appWindow.BackgroundContent);
            }
        }
        if (DynamicNames.TryGetValue(owner, out var map))
        {
            List<string>? deadKeys = null;
            foreach (var (key, weak) in map)
            {
                if (!weak.TryGetTarget(out var target))
                {
                    (deadKeys ??= []).Add(key);
                    continue;
                }
                if (excludedNames != null && excludedNames.Contains(key))
                    continue;
                if (replacement.Find(key) == null)
                    replacement.Register(key, target);
            }
            if (deadKeys != null)
            {
                foreach (var key in deadKeys)
                    map.Remove(key);
            }
        }
        return replacement;
    }
}
