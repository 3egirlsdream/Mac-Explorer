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
    public static void Register(Control owner, string name, object? element)
    {
        if (element == null || string.IsNullOrEmpty(name))
            return;

        var current = NameScope.GetNameScope(owner);
        if (current is null or { IsCompleted: true })
        {
            var replacement = new NameScope();
            if (current != null)
            {
                void CopyNames(Control? root)
                {
                    if (root == null) return;
                    foreach (var named in root.GetSelfAndLogicalDescendants().OfType<INamed>())
                    {
                        if (!string.IsNullOrEmpty(named.Name)
                            && ReferenceEquals(current.Find(named.Name), named)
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
            NameScope.SetNameScope(owner, replacement);
            current = replacement;
        }

        if (current.Find(name) == null)
            current.Register(name, element);
    }
}
