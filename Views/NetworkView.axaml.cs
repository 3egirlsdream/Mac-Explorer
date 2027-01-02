using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// 1:1 AwAUI port of <c>Views/NetworkView.axaml</c> and <c>Views/NetworkView.axaml.cs</c>:
/// clean 40px header (网络 + Refresh icon + secondary compact 连接服务器 dialog trigger),
/// rounded borderless workspace-panel-card with frosted 38px 6-column table header
/// (名称 / 地址 / 协议 / 状态 / 上次连接 / 操作), live coordinator-backed connect/mount/edit/disconnect/remove,
/// keyboard navigation (Up/Down/Home/End/Enter/Shift+F10), and muted DiscoveryStatus footer line.
/// </summary>
public sealed class NetworkView : global::AwAUI.UI.Component
{
    private const string SheetName = "macexplorer.network";
    private static bool _stylesRegistered;

    private readonly IServiceProvider _services;
    private readonly Action<string> _navigate;
    private readonly FileListViewModel? _fileList;

    private INetworkLocationService? _locations;
    private IRemoteConnectionService? _remotes;
    private INetworkDiscoveryService? _discovery;
    private IVolumeMonitorService? _volumes;
    private IServerConnectionCoordinator? _coordinator;
    private IDisposable? _discoveryLease;
    private Action? _changedHandler;

    private readonly Ref<Element> _rootRef = new();
    private readonly ScrollController _listScroll = new();
    private Action<ScrollEvent>? _listScrollDismissHandler;
    private readonly Dictionary<string, Ref<Element>> _moreBtnRefs = new(StringComparer.Ordinal);
    private Ref<Element> _selectedRowRef = new();
    private string? _selectedIdentity;
    private string? _moreMenuIdentity;
    private string? _lastDiscoveryError;
    private string? _pendingScrollIdentity;
    private int _scrollReqSeq;
    private int _mountGeneration;
    private int _invalidateCount;
    private long _activeConnectionModalId;
    private Action? _modalChangedHandler;
    private bool _opening;

    static NetworkView()
    {
        EnsureStyles();
    }

    internal static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate("""
.net-card {
  flex: 1;
  min-height: 0;
  margin: 6px 8px 0 8px;
  border-radius: 10px;
  background: var(--workspace-content-bg);
  box-shadow: var(--shadow-workspace-panel);
  display: flex;
  flex-direction: column;
  overflow: hidden;
}
.net-table-header {
  height: 38px;
  min-height: 38px;
  padding: 0 13px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
  background: var(--file-list-header-glass-bg);
  border-bottom: 1px solid var(--workspace-divider);
  font-size: 11px;
  font-weight: 500;
  color: var(--text-muted);
  user-select: none;
  flex-shrink: 0;
}
.net-row {
  height: 34px;
  min-height: 34px;
  padding: 0 13px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
  font-size: 13px;
  color: var(--text-primary);
  border-radius: 6px;
  margin: 1px 4px;
  cursor: pointer;
  transition: background-color 110ms ease;
}
.net-row.alt {
  background: var(--workspace-stripe-bg);
}
.net-row:hover {
  background: var(--interaction-hover);
}
.net-row.selected {
  background: var(--interaction-selected);
}
.net-status-tag {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  color: var(--text-secondary);
}
.net-row-popover-host {
  position: absolute;
  top: 28px;
  right: 0;
  min-width: 148px;
  overflow: visible;
  z-index: 40;
}
.net-row-popover {
  position: relative;
  z-index: 1;
  min-width: 148px;
  padding: 5px;
  border-radius: 10px;
  background: transparent;
  backdrop-filter: none;
  border: none;
  box-shadow: none;
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.net-row-popover-item {
  height: 27px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 7px;
  padding: 0 9px;
  border-radius: 6px;
  font-size: 12px;
  color: var(--text-primary);
  cursor: pointer;
  white-space: nowrap;
}
.net-row-popover-item:hover {
  background: var(--interaction-hover);
}
.net-row-popover-item.disabled {
  opacity: 0.45;
  cursor: default;
  pointer-events: none;
}
""", SheetName);
    }

    public NetworkView(IServiceProvider services, Action<string> navigate)
        : this(services, navigate, null)
    {
    }

    public NetworkView(IServiceProvider services, Action<string> navigate, FileListViewModel? fileList)
    {
        _services = services;
        _navigate = navigate;
        _fileList = fileList;
    }

    internal IReadOnlyList<NetworkLocationRow> LocationsForTest => CollectRows();
    internal string? SelectedIdentityForTest => _selectedIdentity;
    internal string? MoreMenuIdentityForTest => _moreMenuIdentity;
    internal ScrollController ListScrollForTest => _listScroll;
    internal Ref<Element> SelectedRowRefForTest => _selectedRowRef;
    internal string? PendingScrollIdentityForTest => _pendingScrollIdentity;
    internal long ActiveConnectionModalIdForTest => Volatile.Read(ref _activeConnectionModalId);
    internal int InvalidateCountForTest => Volatile.Read(ref _invalidateCount);
    internal Action<ScrollController, Element?, ScrollAlignment, string>? ScrollIntoViewActionForTest { get; set; }

    protected override void OnMount()
    {
        base.OnMount();
        var mountGen = Interlocked.Increment(ref _mountGeneration);
        _locations = _services.GetService<INetworkLocationService>();
        _remotes = _services.GetService<IRemoteConnectionService>();
        _discovery = _services.GetService<INetworkDiscoveryService>();
        _volumes = _services.GetService<IVolumeMonitorService>();
        _coordinator = _services.GetService<IServerConnectionCoordinator>();

        _changedHandler = () => Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrentMountActive(mountGen)) return;
            SurfaceDiscoveryErrorIfNeeded();
            RequestInvalidate();
        });

        _modalChangedHandler = ClearActiveModalIdIfClosed;
        AwModalHost.Changed += _modalChangedHandler;

        if (_locations != null)
        {
            _locations.Changed += _changedHandler;
        }
        else
        {
            if (_remotes != null) _remotes.Changed += _changedHandler;
            if (_discovery != null) _discovery.Changed += _changedHandler;
            if (_volumes != null) _volumes.VolumesChanged += _changedHandler;
            if (_coordinator != null) _coordinator.Changed += _changedHandler;
        }

        if (LocalizationService.Current is { } loc)
            loc.LanguageChanged += _changedHandler;

        if (_discovery != null && FeatureAccess.CanUse(PremiumFeature.Network))
        {
            try { _discoveryLease = _discovery.Acquire(); } catch { }
        }
        _listScrollDismissHandler = _ =>
        {
            if (_moreMenuIdentity == null) return;
            _moreMenuIdentity = null;
            RequestInvalidate();
        };
        _listScroll.Scrolled += _listScrollDismissHandler;
        SurfaceDiscoveryErrorIfNeeded();
    }

    protected override void OnUnmount()
    {
        Interlocked.Increment(ref _mountGeneration);
        CancelPendingScroll();
        if (_listScrollDismissHandler != null)
            _listScroll.Scrolled -= _listScrollDismissHandler;
        _listScrollDismissHandler = null;
        _listScroll.Stop();
        _selectedRowRef = new Ref<Element>();

        if (_modalChangedHandler != null)
        {
            AwModalHost.Changed -= _modalChangedHandler;
            _modalChangedHandler = null;
        }

        var ownModalId = Interlocked.Exchange(ref _activeConnectionModalId, 0);
        if (ownModalId != 0)
            AwModalHost.Close(ownModalId);

        if (_locations != null && _changedHandler != null)
            _locations.Changed -= _changedHandler;
        if (_remotes != null && _changedHandler != null)
            _remotes.Changed -= _changedHandler;
        if (_discovery != null && _changedHandler != null)
            _discovery.Changed -= _changedHandler;
        if (_volumes != null && _changedHandler != null)
            _volumes.VolumesChanged -= _changedHandler;
        if (_coordinator != null && _changedHandler != null)
            _coordinator.Changed -= _changedHandler;
        if (LocalizationService.Current is { } loc && _changedHandler != null)
            loc.LanguageChanged -= _changedHandler;

        _discoveryLease?.Dispose();
        _discoveryLease = null;
        _changedHandler = null;
        base.OnUnmount();
    }

    private void SurfaceDiscoveryErrorIfNeeded()
    {
        var err = _discovery?.Error;
        if (!string.IsNullOrWhiteSpace(err) && !string.Equals(err, _lastDiscoveryError, StringComparison.Ordinal))
            ToastManager.Show(err, "error");
        _lastDiscoveryError = err;
    }

    private IReadOnlyList<NetworkLocationRow> CollectRows()
    {
        var rows = _locations != null
            ? _locations.GetLocations(includeDiscovered: true)
            : NetworkLocationService.Build(
                _remotes?.GetSavedServers() ?? [],
                _volumes?.ExternalVolumes ?? [],
                _discovery?.Servers ?? [],
                _coordinator);
        ReconcileSelection(rows);
        return rows;
    }

    private void ReconcileSelection(IReadOnlyList<NetworkLocationRow> rows)
    {
        if (_selectedIdentity != null && !ContainsIdentity(rows, _selectedIdentity))
        {
            SetSelectedIdentity(null);
            CancelPendingScroll();
        }
        else if (_pendingScrollIdentity != null
            && (!string.Equals(_pendingScrollIdentity, _selectedIdentity, StringComparison.Ordinal)
                || !ContainsIdentity(rows, _pendingScrollIdentity)))
        {
            CancelPendingScroll();
        }

        if (_moreMenuIdentity != null && !ContainsIdentity(rows, _moreMenuIdentity))
            _moreMenuIdentity = null;
    }

    private void SetSelectedIdentity(string? identity)
    {
        if (!string.Equals(_selectedIdentity, identity, StringComparison.Ordinal))
        {
            _selectedIdentity = identity;
            _selectedRowRef = new Ref<Element>();
        }
    }

    private void CancelPendingScroll()
    {
        _pendingScrollIdentity = null;
        Interlocked.Increment(ref _scrollReqSeq);
    }

    private void RequestScrollSelectedIntoView(string targetIdentity)
    {
        _pendingScrollIdentity = targetIdentity;
        Interlocked.Increment(ref _scrollReqSeq);
    }

    private void SchedulePendingScroll(string targetIdentity, Ref<Element> targetRowRef)
    {
        var seq = Interlocked.Increment(ref _scrollReqSeq);
        var mountGen = Volatile.Read(ref _mountGeneration);
        Dispatcher.UIThread.Post(
            () => FlushPendingScroll(seq, mountGen, targetIdentity, targetRowRef, attempt: 0),
            DispatcherPriority.Loaded);
    }

    private void FlushPendingScroll(
        int expectedSeq,
        int expectedMountGen,
        string targetIdentity,
        Ref<Element> expectedRowRef,
        int attempt)
    {
        if (!IsCurrentMountActive(expectedMountGen) || expectedSeq != Volatile.Read(ref _scrollReqSeq))
            return;
        if (!string.Equals(_pendingScrollIdentity, targetIdentity, StringComparison.Ordinal)
            || !string.Equals(_selectedIdentity, targetIdentity, StringComparison.Ordinal)
            || !ReferenceEquals(expectedRowRef, _selectedRowRef))
            return;

        var rows = CollectRows();
        if (!ContainsIdentity(rows, targetIdentity)
            || !string.Equals(_selectedIdentity, targetIdentity, StringComparison.Ordinal)
            || expectedSeq != Volatile.Read(ref _scrollReqSeq))
        {
            CancelPendingScroll();
            return;
        }

        if (expectedRowRef.Current is { } targetEl)
        {
            _pendingScrollIdentity = null;
            if (ScrollIntoViewActionForTest != null)
                ScrollIntoViewActionForTest(_listScroll, targetEl, ScrollAlignment.Nearest, targetIdentity);
            else
                _ = _listScroll.ScrollIntoView(targetEl, ScrollAlignment.Nearest);
            return;
        }

        if (ScrollIntoViewActionForTest != null)
        {
            _pendingScrollIdentity = null;
            ScrollIntoViewActionForTest(_listScroll, null, ScrollAlignment.Nearest, targetIdentity);
            return;
        }

        if (attempt == 0 && _rootRef.Current != null)
        {
            Dispatcher.UIThread.Post(
                () => FlushPendingScroll(expectedSeq, expectedMountGen, targetIdentity, expectedRowRef, attempt: 1),
                DispatcherPriority.Background);
        }
        else
        {
            _pendingScrollIdentity = null;
        }
    }

    private bool IsCurrentMountActive(int expectedMountGen)
        => IsMounted && Volatile.Read(ref _mountGeneration) == expectedMountGen;

    private bool IsActiveForCallback(int expectedMountGen, bool startedMounted)
    {
        if (Volatile.Read(ref _mountGeneration) != expectedMountGen)
            return false;
        return !startedMounted || IsMounted;
    }

    private void RequestInvalidate()
    {
        Interlocked.Increment(ref _invalidateCount);
        Invalidate();
    }

    private void InvalidateIfCurrentMount(int expectedMountGen)
    {
        if (IsCurrentMountActive(expectedMountGen))
            RequestInvalidate();
    }

    private bool HasActiveOwnModal()
    {
        var id = Volatile.Read(ref _activeConnectionModalId);
        if (id == 0) return false;
        if (IsModalOpen(id)) return true;
        Interlocked.CompareExchange(ref _activeConnectionModalId, 0, id);
        return false;
    }

    private void ClearOwnModalId(long modalId)
    {
        if (modalId != 0)
            Interlocked.CompareExchange(ref _activeConnectionModalId, 0, modalId);
    }

    private void ClearActiveModalIdIfClosed()
    {
        var id = Volatile.Read(ref _activeConnectionModalId);
        if (id != 0 && !IsModalOpen(id))
            Interlocked.CompareExchange(ref _activeConnectionModalId, 0, id);
    }

    private static bool IsModalOpen(long id)
    {
        if (id == 0) return false;
        var snapshot = AwModalHost.Snapshot();
        for (var i = 0; i < snapshot.Count; i++)
        {
            if (snapshot[i].Id == id)
                return true;
        }
        return false;
    }

    private static bool ContainsIdentity(IReadOnlyList<NetworkLocationRow> rows, string identity)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (string.Equals(rows[i].Identity, identity, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var mutedIcon = dark ? "#9AA3B2" : "#59606B";
        var rows = CollectRows();

        var root = new Div
        {
            Ref = _rootRef,
            TabIndex = 0,
            Style = "flex:1;position:relative;display:flex;flex-direction:column;min-height:0;overflow:hidden;background:transparent;outline:none;",
            OnClick = _ =>
            {
                if (_moreMenuIdentity != null)
                {
                    _moreMenuIdentity = null;
                    RequestInvalidate();
                }
            },
            OnKeyDown = ke => HandleKeyDown(ke, rows)
        };

        // Clean 40px header matching NetworkView.axaml
        var hdr = new Div
        {
            Style = "height:40px;min-height:40px;padding:0 14px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;flex-shrink:0;"
        };
        hdr.Children.Add(new Span(LocalizationText.Get("network.title"))
        {
            Style = "font-size:13px;font-weight:600;color:var(--text-primary);"
        });

        var hdrRight = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;" };
        hdrRight.Children.Add(GlobalControls.Button(null, () =>
        {
            if (_fileList != null) _ = _fileList.RefreshAsync();
            else _discovery?.Refresh();
            ToastManager.Show("正在刷新网络位置…", "info", 1400);
        }, "ghost", iconPath: AppIcons.Refresh, iconSize: 14, title: "刷新", isIconOnly: true));
        hdrRight.Children.Add(GlobalControls.Button(LocalizationText.Get("network.connect"), () =>
        {
            _ = OpenRowAsync(null, edit: false);
        }, "secondary", compact: true, iconPath: AppIcons.PlugConnected, iconSize: 12, title: LocalizationText.Get("network.connect")));
        hdr.Children.Add(hdrRight);
        root.Children.Add(hdr);

        // Rounded borderless card with frosted 38px 6-column table header (matching Views/NetworkView.axaml.cs)
        var card = new Div { Class = "net-card" };

        var tableHdr = new Div { Class = "net-table-header" };
        tableHdr.Children.Add(new Div { Style = "width:22px;flex-shrink:0;" });
        tableHdr.Children.Add(new Span(LocalizationText.Get("network.column.name")) { Style = "flex:1;min-width:140px;" });
        tableHdr.Children.Add(new Span(LocalizationText.Get("network.column.address")) { Style = "width:170px;flex-shrink:0;" });
        tableHdr.Children.Add(new Span(LocalizationText.Get("network.column.protocol")) { Style = "width:64px;flex-shrink:0;" });
        tableHdr.Children.Add(new Span(LocalizationText.Get("network.column.status")) { Style = "width:108px;flex-shrink:0;" });
        tableHdr.Children.Add(new Span(LocalizationText.Get("network.column.last-connected")) { Style = "width:142px;flex-shrink:0;" });
        tableHdr.Children.Add(new Span(LocalizationText.Get("network.column.actions")) { Style = "width:108px;flex-shrink:0;" });
        card.Children.Add(tableHdr);

        var body = new Div { Style = "flex:1;overflow-y:auto;padding:4px 0;" };
        NetworkLocationRow? pendingMoreRow = null;
        var renderedSelectedRow = false;
        if (rows.Count == 0)
        {
            body.Children.Add(new Div
            {
                Style = "padding:32px 16px;display:flex;align-items:center;justify-content:center;color:var(--text-muted);font-size:12.5px;",
                Children = { new Span(LocalizationText.Get("network.empty")) }
            });
        }
        else
        {
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var id = row.Identity;
                var isSelected = string.Equals(_selectedIdentity, id, StringComparison.Ordinal);
                var attachSelectedRef = isSelected && !renderedSelectedRow;
                if (attachSelectedRef)
                    renderedSelectedRow = true;
                var rowCls = isSelected ? "net-row selected" : (i % 2 == 1 ? "net-row alt" : "net-row");

                var line = new Div
                {
                    Key = string.IsNullOrEmpty(id) ? $"net-row:#{i}" : $"net-row:{id}",
                    Ref = attachSelectedRef ? _selectedRowRef : null,
                    Class = rowCls,
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        SetSelectedIdentity(id);
                        CancelPendingScroll();
                        _moreMenuIdentity = null;
                        _rootRef.Current?.Focus();
                        if (e.ClickCount >= 2)
                            _ = OpenRowAsync(row, edit: false);
                        else
                            RequestInvalidate();
                    },
                    OnPointerDown = e =>
                    {
                        if (e.Button == global::AwAUI.Platform.PointerButtons.Right)
                        {
                            e.StopPropagation();
                            SetSelectedIdentity(id);
                            CancelPendingScroll();
                            _moreMenuIdentity = id;
                            _rootRef.Current?.Focus();
                            RequestInvalidate();
                        }
                    }
                };

                var iconWrap = new Div { Style = "width:22px;flex-shrink:0;display:flex;align-items:center;justify-content:center;" };
                iconWrap.Children.Add(FluentIcon.Create(AppIcons.Desktop, 15, mutedIcon));
                line.Children.Add(iconWrap);

                var nameSpan = new Span(row.Name)
                {
                    Style = "flex:1;min-width:140px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:var(--text-primary);"
                };
                nameSpan.Attributes["title"] = row.Name;
                line.Children.Add(nameSpan);

                var addrSpan = new Span(row.Address)
                {
                    Style = "width:170px;flex-shrink:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-size:12px;color:var(--text-muted);"
                };
                addrSpan.Attributes["title"] = row.Address;
                line.Children.Add(addrSpan);

                line.Children.Add(new Span(row.Protocol)
                {
                    Style = "width:64px;flex-shrink:0;font-size:12px;color:var(--text-muted);"
                });

                var statusCell = new Div { Class = "net-status-tag", Style = "width:108px;flex-shrink:0;" };
                statusCell.Children.Add(new Div
                {
                    Style = $"width:6px;height:6px;border-radius:999px;background:{(row.IsConnected ? "var(--success)" : "var(--text-muted)")};"
                });
                statusCell.Children.Add(new Span(row.Status));
                line.Children.Add(statusCell);

                var lastConnectedSpan = new Span(row.LastConnected)
                {
                    Style = "width:142px;flex-shrink:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-size:12px;color:var(--text-muted);"
                };
                line.Children.Add(lastConnectedSpan);

                // Actions cell
                var actCell = new Div
                {
                    Style = "width:108px;flex-shrink:0;position:relative;display:flex;flex-direction:row;align-items:center;gap:4px;"
                };
                var openBtn = GlobalControls.Button(row.ActionText, () => _ = OpenRowAsync(row, edit: false), "secondary", compact: true);
                openBtn.Style = "height:22px;padding:0 9px;font-size:11.5px;";
                actCell.Children.Add(openBtn);

                if (!_moreBtnRefs.TryGetValue(id, out var moreBtnRef))
                {
                    moreBtnRef = new Ref<Element>();
                    _moreBtnRefs[id] = moreBtnRef;
                }
                var moreBtn = new Div
                {
                    Ref = moreBtnRef,
                    Class = "btn secondary compact icon-btn",
                    Style = "width:24px;height:22px;padding:0;",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        SetSelectedIdentity(id);
                        CancelPendingScroll();
                        _moreMenuIdentity = _moreMenuIdentity == id ? null : id;
                        _rootRef.Current?.Focus();
                        RequestInvalidate();
                    }
                };
                moreBtn.Attributes["title"] = LocalizationText.Get("network.more");
                moreBtn.Children.Add(FluentIcon.Create(AppIcons.MoreHorizontal, 12, mutedIcon));
                actCell.Children.Add(moreBtn);

                if (_moreMenuIdentity == id)
                    pendingMoreRow = row;

                line.Children.Add(actCell);
                body.Children.Add(line);
            }
        }
        card.Children.Add(AppScrollArea.Wrap(body, controller: _listScroll, key: "network-list-scroll"));
        root.Children.Add(card);

        if (pendingMoreRow is { } menuRow)
            AppendRowMoreMenuOverlay(root, menuRow, dark);

        if (IsMounted
            && renderedSelectedRow
            && _pendingScrollIdentity != null
            && string.Equals(_pendingScrollIdentity, _selectedIdentity, StringComparison.Ordinal))
        {
            SchedulePendingScroll(_pendingScrollIdentity, _selectedRowRef);
        }

        // Footer DiscoveryStatus muted line
        var statusText = !string.IsNullOrWhiteSpace(_discovery?.Error)
            ? _discovery.Error!
            : LocalizationText.Get(rows.Count == 0 ? "network.empty" : "network.discovery-hint");
        root.Children.Add(new Span(statusText)
        {
            Style = $"padding:6px 12px;font-size:12px;color:{(!string.IsNullOrWhiteSpace(_discovery?.Error) ? "var(--danger)" : "var(--text-muted)")};flex-shrink:0;"
        });

        return root;
    }

    private void AppendRowMoreMenuOverlay(Div root, NetworkLocationRow row, bool dark)
    {
        var id = row.Identity;
        var anchor = _moreBtnRefs.TryGetValue(id, out var rf)
            ? (rf.Current?.GetBoundingClientRect() ?? default)
            : default;
        var vp = Root?.ViewportSize ?? default;
        var vpW = vp.Width > 1f ? vp.Width : 1280f;
        var vpH = vp.Height > 1f ? vp.Height : 800f;

        string posStyle;
        if (anchor.Width > 0.5f && anchor.Height > 0.5f)
        {
            const float menuW = 156f;
            const float estH = 140f;
            var openBelow = anchor.Bottom + 4f + estH <= vpH - 12f || anchor.Top < estH + 16f;
            var top = openBelow ? anchor.Bottom + 4f : MathF.Max(12f, anchor.Top - estH - 4f);
            var left = Math.Clamp(anchor.Right - menuW, 12f, MathF.Max(12f, vpW - menuW - 12f));
            posStyle = $"position:fixed;top:{top:0.##}px;left:{left:0.##}px;right:auto;min-width:148px;z-index:620;";
        }
        else
        {
            posStyle = "position:fixed;top:120px;right:24px;min-width:148px;z-index:620;";
        }

        var popHostRef = new Ref<Element>();
        var popHost = new Div { Ref = popHostRef, Class = "net-row-popover-host", Style = posStyle, OnClick = e => e.StopPropagation() };
        root.Children.Add(new LightDismissWatcher
        {
            Key = $"net-more-dismiss:{id}",
            SurfaceGetter = () => popHostRef.Current,
            ExcludedElementsGetter = () => _moreBtnRefs.Values.Select(r => r.Current),
            OnDismiss = () =>
            {
                if (_moreMenuIdentity == null) return;
                _moreMenuIdentity = null;
                RequestInvalidate();
            }
        });
        var pop = new Div { Class = "net-row-popover" };
        pop.Children.Add(PopoverItem(row.ActionText, () =>
        {
            _moreMenuIdentity = null;
            _ = OpenRowAsync(row, edit: false);
        }));
        if (row.Server != null && !row.Discovered)
        {
            pop.Children.Add(PopoverItem(LocalizationText.Get("network.edit"), () =>
            {
                _moreMenuIdentity = null;
                _ = OpenRowAsync(row, edit: true);
            }));
        }
        if (row.IsConnected)
        {
            pop.Children.Add(PopoverItem(LocalizationText.Get("network.disconnect"), () =>
            {
                _moreMenuIdentity = null;
                _ = DisconnectRowAsync(row);
            }));
        }
        if (row.Server != null && !row.Discovered && _remotes != null)
        {
            var capturedServer = row.Server;
            pop.Children.Add(PopoverItem(LocalizationText.Get("network.remove-saved"), () =>
            {
                _moreMenuIdentity = null;
                RemoveSavedServer(capturedServer);
            }, enabled: !row.IsConnected));
        }
        popHost.Children.Add(new AwBackdropGlassSurface
        {
            CornerRadius = 10f,
            IsPopupGlass = true,
            ForceLiveBlur = true,
            BlurRadius = dark ? 24f : 18f,
            OuterShadow = ShadowPreset.PopupGlass,
            RimThickness = 0.5f,
            InlineStyle = "width:100%;min-width:148px;",
            Child = pop
        });
        root.Children.Add(popHost);
    }

    private void HandleKeyDown(KeyEvent ke, IReadOnlyList<NetworkLocationRow> rows)
    {
        if (ke.Key == "Escape" && _moreMenuIdentity != null)
        {
            ke.StopPropagation();
            _moreMenuIdentity = null;
            RequestInvalidate();
            return;
        }
        if (rows.Count == 0) return;

        var currentIdx = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            if (string.Equals(rows[i].Identity, _selectedIdentity, StringComparison.Ordinal))
            {
                currentIdx = i;
                break;
            }
        }

        if (ke.Key == "Enter" && currentIdx >= 0)
        {
            ke.StopPropagation();
            _ = OpenRowAsync(rows[currentIdx], edit: false);
            return;
        }

        if (ke.Key is "ArrowUp" or "ArrowDown" or "Home" or "End")
        {
            ke.StopPropagation();
            var nextIdx = ke.Key switch
            {
                "Home" => 0,
                "End" => rows.Count - 1,
                "ArrowUp" => Math.Clamp(currentIdx <= 0 ? 0 : currentIdx - 1, 0, rows.Count - 1),
                _ => Math.Clamp(currentIdx + 1, 0, rows.Count - 1)
            };
            var nextIdentity = rows[nextIdx].Identity;
            SetSelectedIdentity(nextIdentity);
            _moreMenuIdentity = null;
            RequestScrollSelectedIntoView(nextIdentity);
            RequestInvalidate();
            return;
        }

        if (ke.Key == "F10" && ke.Modifiers.HasFlag(global::AwAUI.Platform.KeyModifiers.Shift) && currentIdx >= 0)
        {
            ke.StopPropagation();
            _moreMenuIdentity = rows[currentIdx].Identity;
            RequestInvalidate();
        }
    }

    private static Node PopoverItem(string label, Action onClick, bool enabled = true)
    {
        return new Div
        {
            Class = enabled ? "net-row-popover-item" : "net-row-popover-item disabled",
            OnClick = e =>
            {
                e.StopPropagation();
                if (enabled) onClick();
            },
            Children = { new Span(label) }
        };
    }

    internal async Task OpenRowAsync(NetworkLocationRow? row, bool edit = false)
    {
        if (_opening || HasActiveOwnModal()) return;
        _opening = true;
        var mountGen = Volatile.Read(ref _mountGeneration);
        var startedMounted = IsMounted;
        try
        {
            if (!edit && row?.Server != null && !row.Discovered)
            {
                if (_fileList != null)
                {
                    await _fileList.ConnectToServerAsync(row.Server).ConfigureAwait(false);
                }
                else if (_coordinator != null)
                {
                    var navPath = await _coordinator.ConnectAsync(row.Server).ConfigureAwait(false);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsActiveForCallback(mountGen, startedMounted)) return;
                        _navigate(navPath);
                    });
                }
                else if (_remotes != null)
                {
                    await _remotes.GetOrConnectAsync(row.Server).ConfigureAwait(false);
                    var fallback = VirtualPath.BuildRemotePath(row.Server.Id, row.Server.DefaultPath);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsActiveForCallback(mountGen, startedMounted)) return;
                        _navigate(fallback);
                    });
                }
                Dispatcher.UIThread.Post(() => InvalidateIfCurrentMount(mountGen));
                return;
            }

            if (!edit && row?.Volume != null)
            {
                var target = row.Server != null
                    ? NetworkMountAddress.LocationWithin(row.Server, row.Volume.Path)
                    : row.Volume.Path;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsActiveForCallback(mountGen, startedMounted)) return;
                    _navigate(target);
                });
                return;
            }

            var initial = row?.Server ?? new RemoteServerInfo { ServiceType = RemoteServiceType.Smb, Port = 445 };
            long modalId = 0;
            modalId = AwCoreDialogs.ShowRemoteConnectionDialog(
                _remotes,
                initial,
                _coordinator,
                onConnected: (server, navPath) =>
                {
                    ClearOwnModalId(modalId);
                    if (!IsActiveForCallback(mountGen, startedMounted)) return;
                    if (!string.IsNullOrWhiteSpace(navPath))
                        _navigate(navPath);
                    else if (_fileList != null)
                        _ = _fileList.ConnectToServerAsync(server);
                    InvalidateIfCurrentMount(mountGen);
                },
                onSaved: () =>
                {
                    ClearOwnModalId(modalId);
                    if (!IsActiveForCallback(mountGen, startedMounted)) return;
                    InvalidateIfCurrentMount(mountGen);
                });

            if (modalId != 0)
            {
                if (!IsActiveForCallback(mountGen, startedMounted))
                {
                    AwModalHost.Close(modalId);
                    return;
                }
                if (IsModalOpen(modalId))
                    Volatile.Write(ref _activeConnectionModalId, modalId);
            }
        }
        catch (Exception ex)
        {
            if (IsActiveForCallback(mountGen, startedMounted))
                ToastManager.Show(LocalizationText.Get("network.connect-error", ex.Message), "error");
        }
        finally
        {
            _opening = false;
        }
    }

    internal async Task DisconnectRowAsync(NetworkLocationRow row)
    {
        var mountGen = Volatile.Read(ref _mountGeneration);
        var startedMounted = IsMounted;
        try
        {
            if (row.Server != null)
            {
                if (_fileList != null)
                {
                    await _fileList.DisconnectServerAsync(row.Server).ConfigureAwait(false);
                }
                else if (_coordinator != null)
                {
                    if (row.Server.ServiceType != RemoteServiceType.Sftp)
                    {
                        var confirmed = await AwCoreDialogs.ConfirmAsync(
                            LocalizationText.Get("network.disconnect"),
                            LocalizationText.Get("network.disconnect-confirm"),
                            LocalizationText.Get("network.disconnect")).ConfigureAwait(false);
                        if (!confirmed) return;
                    }
                    if (!await _coordinator.DisconnectAsync(row.Server).ConfigureAwait(false)
                        && IsActiveForCallback(mountGen, startedMounted))
                        ToastManager.Show(LocalizationText.Get("network.eject-error", row.Server.DisplayName), "error");
                }
                else
                {
                    _remotes?.Disconnect(row.Server.Id);
                }
            }
            else if (row.Volume != null)
            {
                if (_fileList != null)
                    await _fileList.EjectVolumeAsync(row.Volume).ConfigureAwait(false);
                else if (_volumes != null)
                    await _volumes.EjectVolumeAsync(row.Volume.Path).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (IsActiveForCallback(mountGen, startedMounted))
                ToastManager.Show(LocalizationText.Get("network.eject-error", ex.Message), "error");
        }
        finally
        {
            Dispatcher.UIThread.Post(() => InvalidateIfCurrentMount(mountGen));
        }
    }

    internal void RemoveSavedServer(RemoteServerInfo server)
    {
        try
        {
            if (_coordinator?.IsConnected(server) == true || _remotes?.IsConnected(server.Id) == true)
                return;
            _remotes?.RemoveServer(server.Id);
            if (IsMounted) RequestInvalidate();
        }
        catch (Exception ex)
        {
            ToastManager.Show(LocalizationText.Get("network.delete-error", ex.Message), "error");
        }
    }
}
