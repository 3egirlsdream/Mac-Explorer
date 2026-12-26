using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;

namespace MacExplorer.Platforms.Windows.Services;

public sealed class WindowsSmbHostShareService : ISmbHostShareService
{
    public bool IsSupported => true;

    public async Task<SmbShareListResult> ListSharesAsync(
        string host,
        string? domain = null,
        string? username = null,
        string? password = null,
        bool includeHidden = false,
        CancellationToken ct = default)
    {
        var outcome = await WindowsNetworkNative
            .ListSharesDetailedAsync(host, domain, username, password, includeHidden, ct)
            .ConfigureAwait(false);
        var shares = outcome.Shares
            .Select(s => new SmbHostShare(s.Name, s.Remark, s.IsHidden, s.IsSpecial))
            .ToArray();
        return new SmbShareListResult(shares, outcome.ErrorKind, outcome.ErrorMessage);
    }

    public Task<SmbShareErrorKind> ProbeShareAccessAsync(string shareUncPath, CancellationToken ct = default)
        => WindowsNetworkNative.ProbeShareAccessAsync(shareUncPath, ct);

    public Task<(bool Success, SmbShareErrorKind ErrorKind, string? ErrorMessage)> MountShareAsync(
        string shareUncPath,
        string? domain,
        string? username,
        string? password,
        CancellationToken ct = default)
        => WindowsNetworkNative.MountShareWithResultAsync(shareUncPath, domain, username, password, ct);
}
