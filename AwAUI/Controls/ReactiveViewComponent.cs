using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using AwAUI.UI;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Base component that subscribes to INotifyPropertyChanged / INotifyCollectionChanged
/// sources, coalesces updates onto the UI thread, and detaches cleanly on unmount.
/// </summary>
public abstract class ReactiveViewComponent : global::AwAUI.UI.Component
{
    private readonly List<INotifyPropertyChanged> _propertySources = [];
    private readonly List<INotifyCollectionChanged> _collectionSources = [];
    private int _dirty;

    protected void Track(INotifyPropertyChanged? source)
    {
        if (source == null || _propertySources.Contains(source)) return;
        _propertySources.Add(source);
        source.PropertyChanged += OnSourcePropertyChanged;
    }

    protected void TrackCollection(INotifyCollectionChanged? source)
    {
        if (source == null || _collectionSources.Contains(source)) return;
        _collectionSources.Add(source);
        source.CollectionChanged += OnSourceCollectionChanged;
    }

    protected void UntrackAll()
    {
        foreach (var s in _propertySources) s.PropertyChanged -= OnSourcePropertyChanged;
        _propertySources.Clear();
        foreach (var s in _collectionSources) s.CollectionChanged -= OnSourceCollectionChanged;
        _collectionSources.Clear();
    }

    protected virtual void OnSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
        => ScheduleInvalidate();

    protected virtual void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => ScheduleInvalidate();

    protected void ScheduleInvalidate()
    {
        if (System.Threading.Interlocked.Exchange(ref _dirty, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            System.Threading.Volatile.Write(ref _dirty, 0);
            if (IsMounted) Invalidate();
        });
    }

    protected override void OnUnmount()
    {
        UntrackAll();
        base.OnUnmount();
    }
}
