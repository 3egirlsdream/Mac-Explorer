using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Win32 WNet (mpr.dll) and NetApi (netapi32.dll) wrapper for mounting, enumerating,
/// and unmounting SMB and WebDAV shares on Windows without spawning external net.exe consoles.
/// </summary>
internal static class WindowsNetworkNative
{
    private const uint RESOURCE_CONNECTED = 0x00000001;
    private const uint RESOURCETYPE_ANY = 0x00000000;
    private const uint RESOURCETYPE_DISK = 0x00000001;

    private const uint NO_ERROR = 0;
    private const uint ERROR_ACCESS_DENIED = 5;
    private const uint ERROR_BAD_NETPATH = 53;
    private const uint ERROR_BAD_NET_NAME = 67;
    private const uint ERROR_INVALID_PASSWORD = 86;
    private const uint ERROR_MORE_DATA = 234;
    private const uint ERROR_NO_MORE_ITEMS = 259;
    private const uint ERROR_NO_NET_OR_BAD_PATH = 1203;
    private const uint ERROR_SESSION_CREDENTIAL_CONFLICT = 1219;
    private const uint ERROR_NOT_AUTHENTICATED = 1244;
    private const uint ERROR_LOGON_FAILURE = 1326;
    private const uint ERROR_CANT_ACCESS_FILE = 1920;
    private const uint ERROR_NOT_CONNECTED = 2250;

    private const uint STYPE_DISKTREE = 0x00000000;
    private const uint STYPE_MASK = 0x000000FF;
    private const uint STYPE_SPECIAL = 0x80000000;
    private const uint MAX_PREFERRED_LENGTH = 0xFFFFFFFF;

    internal sealed record ShareEntry(string Name, string Remark, bool IsHidden = false, bool IsSpecial = false);
    internal sealed record ShareListOutcome(IReadOnlyList<ShareEntry> Shares, SmbShareErrorKind ErrorKind, string? ErrorMessage);

    /// <summary>Raised when a mount or unmount modifies Windows network connections.</summary>
    internal static event Action? MountedVolumesChanged;

    public static IReadOnlyList<VolumeInfo> GetMountedNetworkVolumes()
    {
        var result = new List<VolumeInfo>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Network)
                    continue;
                var root = drive.RootDirectory.FullName;
                var localName = root.TrimEnd('\\');
                var remote = GetRemoteName(localName);
                var sourceUrl = ConvertWindowsRemoteNameToSourceUrl(remote);
                string label = string.Empty;
                try
                {
                    if (drive.IsReady)
                        label = drive.VolumeLabel;
                }
                catch { }

                var displayName = !string.IsNullOrWhiteSpace(label)
                    ? $"{label.Trim()} ({localName})"
                    : (!string.IsNullOrWhiteSpace(remote)
                        ? $"{ExtractDisplayNameFromRemote(remote)} ({localName})"
                        : localName);

                if (seenPaths.Add(root))
                {
                    result.Add(new VolumeInfo
                    {
                        Path = root,
                        DisplayName = displayName,
                        SourceUrl = sourceUrl,
                        IsNetwork = true,
                        IsRemovable = true
                    });
                }
            }
            catch { }
        }

        foreach (var conn in EnumerateConnectedDiskResources())
        {
            var remote = conn.RemoteName;
            if (string.IsNullOrWhiteSpace(remote))
                continue;

            var trimmedRemote = remote.TrimEnd('\\');
            if (IsAdministrativeIpcShare(trimmedRemote))
                continue;

            if (!string.IsNullOrWhiteSpace(conn.LocalName))
            {
                var driveRoot = conn.LocalName.EndsWith('\\') ? conn.LocalName : conn.LocalName + "\\";
                if (!seenPaths.Add(driveRoot))
                    continue;

                result.Add(new VolumeInfo
                {
                    Path = driveRoot,
                    DisplayName = $"{ExtractDisplayNameFromRemote(trimmedRemote)} ({conn.LocalName.TrimEnd('\\')})",
                    SourceUrl = ConvertWindowsRemoteNameToSourceUrl(trimmedRemote),
                    IsNetwork = true,
                    IsRemovable = true
                });
                continue;
            }

            // Driveless UNC connection: must include at least \\host\share to be browseable.
            if (!HasUncShareSegment(trimmedRemote))
                continue;

            if (!seenPaths.Add(trimmedRemote))
                continue;

            result.Add(new VolumeInfo
            {
                Path = trimmedRemote,
                DisplayName = ExtractDisplayNameFromRemote(trimmedRemote),
                SourceUrl = ConvertWindowsRemoteNameToSourceUrl(trimmedRemote),
                IsNetwork = true,
                IsRemovable = true
            });
        }

        return result;
    }

    public static Task<string[]> MountAsync(string uriText, string user, string password, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var isWebDav = false;
            var isHttpPlain = false;
            if (Uri.TryCreate(uriText, UriKind.Absolute, out var parsedUri))
            {
                if (parsedUri.Scheme.Equals("smb", StringComparison.OrdinalIgnoreCase))
                {
                    if (parsedUri.Port > 0 && parsedUri.Port != 445)
                        throw new IOException(LocalizationText.Get("network.windows-smb-port-unsupported"));
                }
                else if (parsedUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                    || parsedUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                {
                    isWebDav = true;
                    isHttpPlain = parsedUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase);
                }
            }

            var remoteName = ConvertUriToWindowsRemoteName(uriText);
            if (string.IsNullOrEmpty(remoteName))
                throw new IOException(LocalizationText.Get("network.windows-invalid-path", uriText));

            if (!isWebDav && !HasUncShareSegment(remoteName))
                throw new IOException(LocalizationText.Get("network.windows-smb-share-required"));

            var netResource = new NETRESOURCEW
            {
                dwType = RESOURCETYPE_DISK,
                lpRemoteName = remoteName
            };

            var effectiveUser = ExtractEffectiveUsername(uriText, user);
            var effectivePass = string.IsNullOrEmpty(password) ? null : password;

            var code = WNetAddConnection2W(ref netResource, effectivePass, effectiveUser, 0);
            if (code == ERROR_SESSION_CREDENTIAL_CONFLICT)
            {
                if (string.IsNullOrEmpty(effectiveUser) && Directory.Exists(remoteName))
                {
                    NotifyMountedVolumesChanged();
                    return new[] { remoteName };
                }
                throw new IOException(LocalizationText.Get("network.windows-credential-conflict"));
            }

            if (code != NO_ERROR)
                throw new IOException(FormatMountError(code, isWebDav, isHttpPlain));

            NotifyMountedVolumesChanged();
            return new[] { remoteName };
        }, ct);
    }

    public static async Task<IReadOnlyList<ShareEntry>> ListSharesAsync(
        string host, string? domain, string? user, string? password, CancellationToken ct)
    {
        var outcome = await ListSharesDetailedAsync(host, domain, user, password, includeHidden: false, ct).ConfigureAwait(false);
        if (outcome.ErrorKind != SmbShareErrorKind.None)
            throw new IOException(outcome.ErrorMessage ?? LocalizationText.Get("network.windows-share-enum-failed", outcome.ErrorKind.ToString()));
        return outcome.Shares;
    }

    public static async Task<ShareListOutcome> ListSharesDetailedAsync(
        string host, string? domain, string? user, string? password, bool includeHidden, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host))
            return new ShareListOutcome([], SmbShareErrorKind.Unreachable, LocalizationText.Get("network.host-required"));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeoutCts.Token;

        var work = Task.Run(() =>
        {
            var establishedIpc = false;
            var uncHost = FormatUncHost(host.Trim());
            var ipcPath = $@"\\{uncHost}\IPC$";
            var shares = new List<ShareEntry>();
            try
            {
                token.ThrowIfCancellationRequested();

                var effectiveUser = FormatWindowsUsername(domain, user);
                var effectivePass = string.IsNullOrEmpty(password) ? null : password;

                if (!string.IsNullOrEmpty(effectiveUser) || !string.IsNullOrEmpty(effectivePass))
                {
                    var ipcResource = new NETRESOURCEW
                    {
                        dwType = RESOURCETYPE_ANY,
                        lpRemoteName = ipcPath
                    };
                    var ipcCode = WNetAddConnection2W(ref ipcResource, effectivePass, effectiveUser, 0);
                    if (ipcCode == NO_ERROR)
                    {
                        establishedIpc = true;
                        if (token.IsCancellationRequested)
                            return new ShareListOutcome([], SmbShareErrorKind.Unreachable, LocalizationText.Get("network.mount-timeout"));
                    }
                    else if (token.IsCancellationRequested)
                    {
                        return new ShareListOutcome([], SmbShareErrorKind.Unreachable, LocalizationText.Get("network.mount-timeout"));
                    }
                    else if (ipcCode == ERROR_SESSION_CREDENTIAL_CONFLICT)
                        return new ShareListOutcome([], SmbShareErrorKind.CredentialConflict, LocalizationText.Get("network.windows-credential-conflict"));
                    else if (ClassifyShareError(ipcCode) is var authErr && authErr != SmbShareErrorKind.None)
                        return new ShareListOutcome([], authErr, LocalizationText.Get("network.windows-share-enum-failed", new Win32Exception((int)ipcCode).Message));
                }

                uint resumeHandle = 0;
                uint status;
                var structSize = Marshal.SizeOf<SHARE_INFO_1_RAW>();
                const int maxPages = 1024;
                var page = 0;
                do
                {
                    token.ThrowIfCancellationRequested();
                    var previousResume = resumeHandle;
                    status = NetShareEnum(
                        $@"\\{uncHost}",
                        1,
                        out var bufPtr,
                        MAX_PREFERRED_LENGTH,
                        out var entriesRead,
                        out _,
                        ref resumeHandle);

                    if (status != NO_ERROR && status != ERROR_MORE_DATA)
                    {
                        if (bufPtr != IntPtr.Zero)
                            NetApiBufferFree(bufPtr);
                        var kind = ClassifyShareError(status);
                        return new ShareListOutcome(
                            [],
                            kind == SmbShareErrorKind.None ? SmbShareErrorKind.Unreachable : kind,
                            LocalizationText.Get("network.windows-share-enum-failed", new Win32Exception((int)status).Message));
                    }

                    try
                    {
                        if (bufPtr != IntPtr.Zero)
                        {
                            for (var i = 0; i < entriesRead; i++)
                            {
                                var itemPtr = IntPtr.Add(bufPtr, i * structSize);
                                var raw = Marshal.PtrToStructure<SHARE_INFO_1_RAW>(itemPtr);
                                var shareType = raw.shi1_type;
                                if ((shareType & STYPE_MASK) != STYPE_DISKTREE)
                                    continue;

                                var name = raw.shi1_netname != IntPtr.Zero ? Marshal.PtrToStringUni(raw.shi1_netname) : null;
                                if (string.IsNullOrWhiteSpace(name))
                                    continue;
                                if (name.Equals("IPC$", StringComparison.OrdinalIgnoreCase))
                                    continue;

                                var isSpecial = (shareType & STYPE_SPECIAL) != 0;
                                var isHidden = name.EndsWith('$');
                                if (!includeHidden && (isSpecial || isHidden))
                                    continue;

                                var remark = raw.shi1_remark != IntPtr.Zero ? Marshal.PtrToStringUni(raw.shi1_remark) ?? string.Empty : string.Empty;
                                shares.Add(new ShareEntry(name, remark, isHidden, isSpecial));
                            }
                        }
                    }
                    finally
                    {
                        if (bufPtr != IntPtr.Zero)
                            NetApiBufferFree(bufPtr);
                    }

                    if (status == ERROR_MORE_DATA && (bufPtr == IntPtr.Zero || entriesRead == 0 || resumeHandle == previousResume || ++page >= maxPages))
                        break;
                }
                while (status == ERROR_MORE_DATA);

                shares.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
                return new ShareListOutcome(shares, SmbShareErrorKind.None, null);
            }
            catch (OperationCanceledException)
            {
                return new ShareListOutcome([], SmbShareErrorKind.Unreachable, LocalizationText.Get("network.mount-timeout"));
            }
            finally
            {
                if (establishedIpc && (token.IsCancellationRequested || shares.Count == 0))
                    WNetCancelConnection2W(ipcPath, 0, fForce: false);
            }
        }, CancellationToken.None);

        try
        {
            return await work.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = work.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            if (!ct.IsCancellationRequested)
                return new ShareListOutcome([], SmbShareErrorKind.Unreachable, LocalizationText.Get("network.mount-timeout"));
            throw;
        }
    }

    public static async Task<SmbShareErrorKind> ProbeShareAccessAsync(string shareUncPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shareUncPath))
            return SmbShareErrorKind.Unreachable;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        var probe = Task.Run(() =>
        {
            try
            {
                _ = Directory.EnumerateFileSystemEntries(shareUncPath).Any();
                return SmbShareErrorKind.None;
            }
            catch (UnauthorizedAccessException)
            {
                return SmbShareErrorKind.AccessDenied;
            }
            catch (IOException ex)
            {
                var hresult = (uint)ex.HResult;
                if ((hresult & 0xFFFF0000) != 0x80070000)
                    return SmbShareErrorKind.Unreachable;
                var win32 = hresult & 0xFFFF;
                return ClassifyShareError(win32) switch
                {
                    SmbShareErrorKind.None => SmbShareErrorKind.Unreachable,
                    var k => k
                };
            }
        }, CancellationToken.None);

        try
        {
            return await probe.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return SmbShareErrorKind.Unreachable;
        }
    }

    public static async Task<(bool Success, SmbShareErrorKind ErrorKind, string? ErrorMessage)> MountShareWithResultAsync(
        string shareUncPath, string? domain, string? user, string? password, CancellationToken ct)
    {
        if (!HasUncShareSegment(shareUncPath))
            return (false, SmbShareErrorKind.Unreachable, LocalizationText.Get("network.windows-smb-share-required"));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeoutCts.Token;
        var target = shareUncPath.TrimEnd('\\');

        var work = Task.Run<(bool Success, SmbShareErrorKind ErrorKind, string? ErrorMessage)>(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var netResource = new NETRESOURCEW
                {
                    dwType = RESOURCETYPE_DISK,
                    lpRemoteName = target
                };
                var effectiveUser = FormatWindowsUsername(domain, user);
                var effectivePass = string.IsNullOrEmpty(password) ? null : password;
                var code = WNetAddConnection2W(ref netResource, effectivePass, effectiveUser, 0);
                if (code == NO_ERROR)
                {
                    if (token.IsCancellationRequested)
                    {
                        WNetCancelConnection2W(target, 0, fForce: false);
                        return (false, SmbShareErrorKind.Unreachable, LocalizationText.Get("network.mount-timeout"));
                    }
                    NotifyMountedVolumesChanged();
                    return (true, SmbShareErrorKind.None, null);
                }
                if (token.IsCancellationRequested)
                    return (false, SmbShareErrorKind.Unreachable, LocalizationText.Get("network.mount-timeout"));
                if (code == ERROR_SESSION_CREDENTIAL_CONFLICT)
                {
                    if (string.IsNullOrEmpty(effectiveUser) && Directory.Exists(shareUncPath))
                    {
                        NotifyMountedVolumesChanged();
                        return (true, SmbShareErrorKind.None, null);
                    }
                    return (false, SmbShareErrorKind.CredentialConflict, LocalizationText.Get("network.windows-credential-conflict"));
                }

                var kind = ClassifyShareError(code);
                return (false, kind == SmbShareErrorKind.None ? SmbShareErrorKind.Unreachable : kind, FormatMountError(code, false, false));
            }
            catch (OperationCanceledException)
            {
                return (false, SmbShareErrorKind.Unreachable, LocalizationText.Get("network.mount-timeout"));
            }
        }, CancellationToken.None);

        try
        {
            return await work.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = work.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            if (!ct.IsCancellationRequested)
                return (false, SmbShareErrorKind.Unreachable, LocalizationText.Get("network.mount-timeout"));
            throw;
        }
    }

    private static SmbShareErrorKind ClassifyShareError(uint win32Code) => win32Code switch
    {
        ERROR_ACCESS_DENIED or ERROR_LOGON_FAILURE or ERROR_INVALID_PASSWORD or ERROR_NOT_AUTHENTICATED
            => SmbShareErrorKind.AccessDenied,
        ERROR_SESSION_CREDENTIAL_CONFLICT
            => SmbShareErrorKind.CredentialConflict,
        ERROR_BAD_NETPATH or ERROR_BAD_NET_NAME or ERROR_NO_NET_OR_BAD_PATH or ERROR_CANT_ACCESS_FILE
            => SmbShareErrorKind.Unreachable,
        _ => SmbShareErrorKind.None
    };

    public static bool Unmount(string mountPath) => UnmountWithResult(mountPath).Success;

    public static VolumeEjectResult UnmountWithResult(string mountPath)
    {
        if (string.IsNullOrWhiteSpace(mountPath))
            return new VolumeEjectResult(false);

        var target = mountPath.TrimEnd('\\');
        var code = WNetCancelConnection2W(target, 0, fForce: false);
        if (code == NO_ERROR || code == ERROR_NOT_CONNECTED)
        {
            NotifyMountedVolumesChanged();
            return new VolumeEjectResult(true);
        }

        return new VolumeEjectResult(false, $"{new Win32Exception((int)code).Message} (Win32={code})");
    }

    internal static string? ConvertUriToWindowsRemoteName(string uriText)
    {
        if (string.IsNullOrWhiteSpace(uriText))
            return null;

        if (uriText.StartsWith(@"\\", StringComparison.Ordinal))
            return uriText.TrimEnd('\\');

        if (!Uri.TryCreate(uriText, UriKind.Absolute, out var uri))
            return null;

        if (uri.Scheme.Equals("smb", StringComparison.OrdinalIgnoreCase))
        {
            var host = FormatUncHost(uri.Host);
            var path = Uri.UnescapeDataString(uri.AbsolutePath).Trim('/').Replace('/', '\\');
            return string.IsNullOrEmpty(path) ? $@"\\{host}" : $@"\\{host}\{path}";
        }

        if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            var isSsl = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
            var host = FormatUncHost(uri.Host);
            var defaultPort = isSsl ? 443 : 80;
            var hostQualifier = isSsl ? "@SSL" : string.Empty;
            if (uri.Port > 0 && uri.Port != defaultPort)
                hostQualifier += "@" + uri.Port;

            var path = Uri.UnescapeDataString(uri.AbsolutePath).Trim('/').Replace('/', '\\');
            return string.IsNullOrEmpty(path)
                ? $@"\\{host}{hostQualifier}\DavWWWRoot"
                : $@"\\{host}{hostQualifier}\DavWWWRoot\{path}";
        }

        return null;
    }

    internal static string ConvertWindowsRemoteNameToSourceUrl(string? remoteName)
    {
        if (string.IsNullOrWhiteSpace(remoteName))
            return string.Empty;

        var trimmed = remoteName.Trim();
        if (trimmed.StartsWith("smb://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        if (!trimmed.StartsWith(@"\\", StringComparison.Ordinal))
            return string.Empty;

        var segments = trimmed.TrimStart('\\').TrimEnd('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return string.Empty;

        var hostToken = segments[0];
        var hasDavRoot = segments.Length >= 2 && segments[1].Equals("DavWWWRoot", StringComparison.OrdinalIgnoreCase);
        var hasAtQualifier = hostToken.Contains('@', StringComparison.Ordinal);

        if (hasDavRoot || hasAtQualifier)
        {
            var tokens = hostToken.Split('@', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
                return string.Empty;

            var host = ParseUncHost(tokens[0]);
            var isSsl = false;
            int? port = null;
            for (var i = 1; i < tokens.Length; i++)
            {
                if (tokens[i].Equals("SSL", StringComparison.OrdinalIgnoreCase))
                    isSsl = true;
                else if (int.TryParse(tokens[i], out var parsedPort) && parsedPort is >= 1 and <= 65535)
                    port = parsedPort;
            }

            var scheme = isSsl ? "https" : "http";
            var effectivePort = port ?? (isSsl ? 443 : 80);
            var pathSegments = hasDavRoot ? segments.Skip(2) : segments.Skip(1);
            var escapedPath = "/" + string.Join("/", pathSegments.Select(Uri.EscapeDataString));
            return new UriBuilder(scheme, host, effectivePort, escapedPath).Uri.AbsoluteUri;
        }

        if (segments.Length < 2)
            return string.Empty;

        var smbHost = ParseUncHost(hostToken);
        var smbPath = "/" + string.Join("/", segments.Skip(1).Select(Uri.EscapeDataString));
        return new UriBuilder("smb", smbHost, 445, smbPath).Uri.AbsoluteUri;
    }

    internal static string? FormatWindowsUsername(string? domain, string? username)
    {
        var cleanUser = username?.Trim();
        if (string.IsNullOrEmpty(cleanUser))
            return null;

        var cleanDomain = domain?.Trim();
        if (string.IsNullOrEmpty(cleanDomain) || cleanUser.Contains('\\') || cleanUser.Contains('@'))
            return cleanUser;

        return $@"{cleanDomain}\{cleanUser}";
    }

    internal static string? ExtractEffectiveUsername(string uriText, string? user)
    {
        if (!string.IsNullOrWhiteSpace(user))
            return user.Trim();

        if (!Uri.TryCreate(uriText, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.UserInfo))
            return null;

        var userInfo = uri.UserInfo;
        var colon = userInfo.IndexOf(':');
        if (colon >= 0)
            userInfo = userInfo[..colon];

        var parts = userInfo.Split([';', '\\'], 2);
        if (parts.Length == 2)
        {
            var domain = Uri.UnescapeDataString(parts[0]).Trim();
            var account = Uri.UnescapeDataString(parts[1]).Trim();
            return FormatWindowsUsername(domain, account);
        }

        var unescaped = Uri.UnescapeDataString(userInfo).Trim();
        return string.IsNullOrEmpty(unescaped) ? null : unescaped;
    }

    internal static bool HasUncShareSegment(string remoteName)
    {
        if (string.IsNullOrWhiteSpace(remoteName) || !remoteName.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        var segments = remoteName.TrimStart('\\').TrimEnd('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2;
    }

    private static string FormatUncHost(string host)
    {
        var clean = host.Trim().Trim('[', ']');
        if (IPAddress.TryParse(clean, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.ToString().Replace(':', '-').Replace('%', 's') + ".ipv6-literal.net";
        return clean;
    }

    private static string ParseUncHost(string uncHost)
    {
        const string suffix = ".ipv6-literal.net";
        if (uncHost.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            var body = uncHost[..^suffix.Length].Replace('-', ':');
            var zoneIdx = body.LastIndexOf('s');
            if (zoneIdx > 0 && IPAddress.TryParse(body[..zoneIdx], out _))
                body = body[..zoneIdx];
            if (IPAddress.TryParse(body, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
                return ip.ToString();
        }
        return uncHost;
    }

    private static bool IsAdministrativeIpcShare(string uncPath)
    {
        if (!uncPath.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        var segments = uncPath.TrimStart('\\').TrimEnd('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 2 && segments[1].Equals("IPC$", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractDisplayNameFromRemote(string remote)
    {
        var segments = remote.TrimStart('\\').TrimEnd('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return remote;
        var last = segments[^1];
        if (last.Equals("DavWWWRoot", StringComparison.OrdinalIgnoreCase) && segments.Length >= 1)
            return segments[0].Split('@')[0];
        return last;
    }

    private static string FormatMountError(uint code, bool isWebDav, bool isHttpPlain)
    {
        var winMessage = new Win32Exception((int)code).Message;
        if (isWebDav && code is ERROR_BAD_NET_NAME or ERROR_BAD_NETPATH or ERROR_NO_NET_OR_BAD_PATH or ERROR_NOT_AUTHENTICATED or ERROR_CANT_ACCESS_FILE)
        {
            return isHttpPlain
                ? LocalizationText.Get("network.windows-webdav-http-error", winMessage, code)
                : LocalizationText.Get("network.windows-webdav-service-error", winMessage, code);
        }
        return LocalizationText.Get("network.windows-mount-failed", winMessage, code);
    }

    private static void NotifyMountedVolumesChanged()
    {
        try { MountedVolumesChanged?.Invoke(); }
        catch { }
    }

    private sealed record ConnectedResource(string? LocalName, string? RemoteName);

    private static IReadOnlyList<ConnectedResource> EnumerateConnectedDiskResources()
    {
        var items = new List<ConnectedResource>();
        if (WNetOpenEnumW(RESOURCE_CONNECTED, RESOURCETYPE_DISK, 0, IntPtr.Zero, out var handle) != NO_ERROR)
            return items;

        const int bufferBytes = 16 * 1024;
        var buffer = Marshal.AllocHGlobal(bufferBytes);
        try
        {
            var structSize = Marshal.SizeOf<NETRESOURCEW_RAW>();
            while (true)
            {
                uint count = 0xFFFFFFFF;
                uint size = bufferBytes;
                var code = WNetEnumResourceW(handle, ref count, buffer, ref size);
                if (code == ERROR_NO_MORE_ITEMS)
                    break;
                if (code != NO_ERROR && code != ERROR_MORE_DATA)
                    break;

                for (var i = 0; i < count; i++)
                {
                    var itemPtr = IntPtr.Add(buffer, i * structSize);
                    var raw = Marshal.PtrToStructure<NETRESOURCEW_RAW>(itemPtr);
                    var local = raw.lpLocalName != IntPtr.Zero ? Marshal.PtrToStringUni(raw.lpLocalName) : null;
                    var remote = raw.lpRemoteName != IntPtr.Zero ? Marshal.PtrToStringUni(raw.lpRemoteName) : null;
                    items.Add(new ConnectedResource(local, remote));
                }

                if (code != ERROR_MORE_DATA)
                    break;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            WNetCloseEnum(handle);
        }

        return items;
    }

    private static string? GetRemoteName(string localDrive)
    {
        uint length = 512;
        var buffer = new char[length];
        var code = WNetGetConnectionW(localDrive, buffer, ref length);
        if (code != NO_ERROR)
            return null;
        var nul = Array.IndexOf(buffer, '\0');
        return nul < 0 ? new string(buffer) : new string(buffer, 0, nul);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCEW
    {
        public uint dwScope;
        public uint dwType;
        public uint dwDisplayType;
        public uint dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NETRESOURCEW_RAW
    {
        public uint dwScope;
        public uint dwType;
        public uint dwDisplayType;
        public uint dwUsage;
        public IntPtr lpLocalName;
        public IntPtr lpRemoteName;
        public IntPtr lpComment;
        public IntPtr lpProvider;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHARE_INFO_1_RAW
    {
        public IntPtr shi1_netname;
        public uint shi1_type;
        public IntPtr shi1_remark;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern uint WNetAddConnection2W(
        ref NETRESOURCEW lpNetResource,
        string? lpPassword,
        string? lpUserName,
        uint dwFlags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern uint WNetCancelConnection2W(
        string lpName,
        uint dwFlags,
        [MarshalAs(UnmanagedType.Bool)] bool fForce);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern uint WNetGetConnectionW(
        string lpLocalName,
        [Out] char[] lpRemoteName,
        ref uint lpnLength);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern uint WNetOpenEnumW(
        uint dwScope,
        uint dwType,
        uint dwUsage,
        IntPtr lpNetResource,
        out IntPtr lphEnum);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern uint WNetEnumResourceW(
        IntPtr hEnum,
        ref uint lpcCount,
        IntPtr lpBuffer,
        ref uint lpBufferSize);

    [DllImport("mpr.dll")]
    private static extern uint WNetCloseEnum(IntPtr hEnum);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint NetShareEnum(
        string servername,
        uint level,
        out IntPtr bufptr,
        uint prefmaxlen,
        out uint entriesread,
        out uint totalentries,
        ref uint resume_handle);

    [DllImport("netapi32.dll")]
    private static extern uint NetApiBufferFree(IntPtr buffer);
}
