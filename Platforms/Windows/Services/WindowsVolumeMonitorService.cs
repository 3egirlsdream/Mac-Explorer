using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Windows volume monitor: exposes additional local disks (e.g. D:, E:) under Locations
/// and external/removable/network drives (including driveless UNC mounts) under Mounts.
/// </summary>
public sealed class WindowsVolumeMonitorService : IVolumeMonitorService
{
    public event Action? VolumesChanged;

    public WindowsVolumeMonitorService()
    {
        WindowsNetworkNative.MountedVolumesChanged += OnMountedVolumesChanged;
    }

    private void OnMountedVolumesChanged()
    {
        WindowsVolumeSnapshotCache.InvalidateNetwork();
        NotifyVolumesChanged();
    }

    public IReadOnlyList<VolumeInfo> LocalVolumes
    {
        get
        {
            if (RuntimePaths.TestRoot != null)
                return [];

            return WindowsVolumeSnapshotCache.GetOrScanLocal().LocalVolumes;
        }
    }

    public IReadOnlyList<VolumeInfo> ExternalVolumes
    {
        get
        {
            if (RuntimePaths.TestRoot != null)
                return [];

            var local = WindowsVolumeSnapshotCache.GetOrScanLocal().LocalExternalVolumes;
            var network = WindowsVolumeSnapshotCache.GetOrScanNetwork().NetworkVolumes;
            return MergeExternalVolumes(local, network);
        }
    }

    public async Task RefreshStartupVolumesAsync(
        Action<IReadOnlyList<VolumeInfo>, IReadOnlyList<VolumeInfo>> applyVolumes,
        CancellationToken cancellationToken = default)
    {
        if (RuntimePaths.TestRoot != null)
        {
            applyVolumes([], []);
            return;
        }

        // Phase 1: fast local drives only (zero WNet / network stall).
        var localSnapshot = await Task.Run(() => WindowsVolumeSnapshotCache.GetOrScanLocal(), cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var cachedNetwork = WindowsVolumeSnapshotCache.TryGetCachedNetwork()?.NetworkVolumes ?? [];
        applyVolumes(localSnapshot.LocalVolumes, MergeExternalVolumes(localSnapshot.LocalExternalVolumes, cachedNetwork));

        // Phase 2: isolated WNet / mapped network drives so sleeping NAS shares never delay startup.
        var networkSnapshot = await Task.Run(() => WindowsVolumeSnapshotCache.GetOrScanNetwork(), cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (networkSnapshot.NetworkVolumes.Count > 0 || cachedNetwork.Count > 0)
            applyVolumes(localSnapshot.LocalVolumes, MergeExternalVolumes(localSnapshot.LocalExternalVolumes, networkSnapshot.NetworkVolumes));
    }

    private static IReadOnlyList<VolumeInfo> MergeExternalVolumes(
        IReadOnlyList<VolumeInfo> localExternal,
        IReadOnlyList<VolumeInfo> networkVolumes)
    {
        if (networkVolumes.Count == 0)
            return localExternal;

        var list = new List<VolumeInfo>(localExternal.Count + networkVolumes.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in localExternal)
            if (seen.Add(v.Path)) list.Add(v);
        foreach (var v in networkVolumes)
            if (seen.Add(v.Path)) list.Add(v);
        list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
        return list;
    }

    public bool IsExternalVolume(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var normalized = PlatformPath.Normalize(path);
        return ExternalVolumes.Any(v => DirectoryAccess.IsWithin(normalized, v.Path));
    }

    public async Task<bool> EjectVolumeAsync(string volumePath)
        => (await EjectVolumeWithResultAsync(volumePath)).Success;

    public Task<VolumeEjectResult> EjectVolumeWithResultAsync(string volumePath)
    {
        if (string.IsNullOrWhiteSpace(volumePath))
            return Task.FromResult(new VolumeEjectResult(false));

        return Task.Run(() =>
        {
            if (IsNetworkVolumePath(volumePath))
                return WindowsNetworkNative.UnmountWithResult(volumePath);

            var ok = WindowsDiskNative.TryEjectDrive(volumePath);
            if (ok)
                NotifyVolumesChanged();
            return new VolumeEjectResult(ok);
        });
    }

    internal void NotifyVolumesChanged()
    {
        VolumesChanged?.Invoke();
    }

    private static bool IsNetworkVolumePath(string volumePath)
    {
        if (volumePath.StartsWith(@"\\", StringComparison.Ordinal))
            return true;

        try
        {
            var root = Path.GetPathRoot(volumePath);
            if (!string.IsNullOrEmpty(root) && root.Length >= 2 && root[1] == ':')
                return new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch { }

        return false;
    }

    public void Dispose()
    {
        WindowsNetworkNative.MountedVolumesChanged -= OnMountedVolumesChanged;
        VolumesChanged = null;
    }
}
