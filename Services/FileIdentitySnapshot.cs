using System.Security.Cryptography;

namespace MacExplorer.Services;

internal sealed record FileIdentitySnapshot(string Identity, string Signature)
{
    public static FileIdentitySnapshot? Capture(string path, bool content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (VirtualPath.IsRemotePath(path)) return null;
        if (!File.Exists(path) && !Directory.Exists(path) && new FileInfo(path).LinkTarget == null) return null;
        var info = (File.GetAttributes(path) & FileAttributes.Directory) != 0
            ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
        string? identity;
        if (OperatingSystem.IsMacOS())
            identity = Platforms.MacOS.MacSandboxNative.FileIdentity(path);
#if WINDOWS
        else if (OperatingSystem.IsWindows())
            identity = Platforms.Windows.Native.WindowsFileSystemNative.GetFileIdentity(path) ?? info.CreationTimeUtc.Ticks.ToString();
#endif
        else
            identity = info.CreationTimeUtc.Ticks.ToString();
        if (identity == null) return null;
        if (!content) return new(identity, "");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[]? buffer = null;
        void Add(string value) => digest.AppendData(System.Text.Encoding.UTF8.GetBytes(value + "\0"));
        void Visit(FileSystemInfo entry, string relative)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileTaskContext.Checkpoint();
            entry.Refresh();
            Add(relative); Add(entry.LinkTarget ?? "");
            Add(entry.LastWriteTimeUtc.Ticks.ToString()); Add(((int)entry.Attributes).ToString());
            if (entry.LinkTarget != null) return;
            if (entry is DirectoryInfo dir)
            {
                foreach (var child in dir.EnumerateFileSystemInfos().OrderBy(x => x.Name, StringComparer.Ordinal))
                    Visit(child, relative + "/" + child.Name);
            }
            else
            {
                using var stream = OperatingSystem.IsMacOS()
                    ? new FileStream(Platforms.MacOS.MacSandboxNative.OpenRegularRead(entry.FullName), FileAccess.Read)
                    : File.OpenRead(entry.FullName);
                AppendContent(digest, stream, buffer ??= new byte[128 * 1024], cancellationToken);
            }
        }
        Visit(info, "");
        return new(identity, Convert.ToHexString(digest.GetHashAndReset()));
    }

    internal static void AppendContent(IncrementalHash digest, Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileTaskContext.Checkpoint();
            var read = stream.Read(buffer);
            cancellationToken.ThrowIfCancellationRequested();
            if (read == 0) return;
            digest.AppendData(buffer.AsSpan(0, read));
        }
    }
}
