using System.Collections.Concurrent;

namespace MacExplorer.Services.Impl;

/// <summary>
/// Zero-allocation span-based interning for lowercased file extensions (with leading dot, e.g. ".txt")
/// and their resolved FileIconResolver keys, shared across Windows and macOS enumerators.
/// </summary>
internal static class ExtensionInternCache
{
    internal readonly record struct Meta(string Extension, string FileIconKey, string BundleIconKey);

    private static readonly Meta EmptyMeta = new(string.Empty, "file-generic", "folder");

    private static readonly ConcurrentDictionary<string, Meta> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Meta>.AlternateLookup<ReadOnlySpan<char>> SpanLookup =
        Cache.GetAlternateLookup<ReadOnlySpan<char>>();

    public static Meta ResolveFromName(ReadOnlySpan<char> fileName, bool isDirectory)
    {
        var dot = fileName.LastIndexOf('.');
        if (dot <= 0 || dot >= fileName.Length - 1)
            return EmptyMeta;

        var extSpan = fileName[dot..];
        if (extSpan.Length > 32)
            return EmptyMeta;

        if (SpanLookup.TryGetValue(extSpan, out var meta))
            return meta;

        var lowered = extSpan.ToString().ToLowerInvariant();
        var fileIcon = FileIconResolver.ResolveIconKey(lowered);
        var bundleIcon = FileIconResolver.ResolveBundleIconKey(lowered);
        meta = new Meta(lowered, fileIcon, bundleIcon);

        // Cap cache to guard against adversarial random extensions.
        if (Cache.Count < 4096)
            Cache.TryAdd(lowered, meta);

        return meta;
    }
}
