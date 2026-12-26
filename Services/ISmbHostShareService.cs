namespace MacExplorer.Services;

public enum SmbShareErrorKind
{
    None,
    AccessDenied,
    CredentialConflict,
    Unreachable,
    Unsupported
}

public sealed record SmbHostShare(string Name, string Remark, bool IsHidden, bool IsSpecial);

public sealed record SmbShareListResult(
    IReadOnlyList<SmbHostShare> Shares,
    SmbShareErrorKind ErrorKind,
    string? ErrorMessage = null)
{
    public bool Succeeded => ErrorKind == SmbShareErrorKind.None;
}

public interface ISmbHostShareService
{
    bool IsSupported { get; }

    Task<SmbShareListResult> ListSharesAsync(
        string host,
        string? domain = null,
        string? username = null,
        string? password = null,
        bool includeHidden = false,
        CancellationToken ct = default);

    Task<SmbShareErrorKind> ProbeShareAccessAsync(
        string shareUncPath,
        CancellationToken ct = default);

    Task<(bool Success, SmbShareErrorKind ErrorKind, string? ErrorMessage)> MountShareAsync(
        string shareUncPath,
        string? domain,
        string? username,
        string? password,
        CancellationToken ct = default);
}
