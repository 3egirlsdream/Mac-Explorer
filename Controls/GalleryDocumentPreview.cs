using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Services;
using MacExplorer.Models;
using MacExplorer.Services;

namespace MacExplorer.AwAUI.Controls;

internal enum GalleryPreviewKind
{
    Folder,
    Image,
    Video,
    Text,
    Document,
    Audio,
    Placeholder
}

internal enum GalleryTextLoadStatus
{
    Ready,
    TooLarge,
    Unreadable
}

internal readonly record struct GalleryTextLoadResult(
    GalleryTextLoadStatus Status,
    string? Text,
    bool IsTruncated);

/// <summary>
/// Shared file classification, bounded async text/snippet reading, and stage/filmstrip preview builders
/// for non-image files (plain text, JSON/code, diff, Markdown as plain text, PDF/Office documents, audio).
/// </summary>
internal sealed class GalleryDocumentPreview
{
    private const long MaxInspectableFileBytes = 8L * 1024 * 1024;
    private const int MaxPreviewReadBytes = 512 * 1024;
    private const int MaxPreviewChars = 120_000;
    private const int MaxFilmstripSnippetBytes = 2048;
    private const int MaxFilmstripSnippetLines = 7;
    private const int MaxFilmstripSnippetLineChars = 28;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".heic", ".heif",
        ".bmp", ".tif", ".tiff", ".svg", ".svgz", ".ico", ".icns", ".avif"
    };

    private static readonly HashSet<string> DirectImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".svg"
    };

    private static readonly HashSet<string> TransparentImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".webp", ".svg", ".svgz", ".gif", ".ico", ".icns", ".tif", ".tiff"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".mkv", ".avi", ".webm", ".wmv", ".flv", ".ts", ".mts"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".aac", ".m4a", ".ogg", ".opus", ".aiff", ".aif", ".wma", ".alac"
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".odt", ".ods", ".odp", ".pages", ".numbers", ".key", ".rtf",
        ".emmx", ".psd", ".ai", ".eps", ".sketch"
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".7z", ".rar", ".jar", ".war", ".cbz", ".cbr"
    };

    private static readonly HashSet<string> NonThumbnailBinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dmg", ".pkg", ".iso", ".dylib", ".so", ".dll", ".exe", ".o", ".a", ".bin", ".wasm", ".app"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".text", ".log", ".json", ".jsonc", ".jsonl",
        ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf", ".env", ".properties",
        ".csv", ".tsv", ".md", ".markdown", ".mdown", ".mkd", ".mdx", ".diff", ".patch",
        ".cs", ".csx", ".csproj", ".sln", ".props", ".targets", ".fs", ".fsx", ".vb",
        ".c", ".h", ".cc", ".cpp", ".cxx", ".hpp", ".hh", ".m", ".mm", ".swift",
        ".rs", ".go", ".java", ".kt", ".kts", ".scala", ".py", ".pyi", ".rb", ".php", ".pl", ".lua", ".r",
        ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".mts", ".cts", ".vue", ".svelte",
        ".html", ".htm", ".xhtml", ".css", ".scss", ".sass", ".less",
        ".sql", ".graphql", ".gql", ".sh", ".bash", ".zsh", ".fish", ".ps1", ".bat", ".cmd",
        ".axaml", ".xaml", ".plist", ".strings", ".proto", ".tf", ".hcl", ".nix", ".zig", ".dart",
        ".ex", ".exs", ".erl", ".hs", ".ml", ".clj", ".el", ".vim", ".tex", ".bib",
        ".srt", ".vtt", ".ass", ".sub", ".nfo",
        ".editorconfig", ".gitignore", ".gitattributes", ".dockerignore",
        ".npmrc", ".eslintrc", ".prettierrc", ".babelrc", ".zshrc", ".bashrc", ".profile", ".zprofile", ".bash_profile"
    };

    private static readonly HashSet<string> KnownTextFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "README", "LICENSE", "COPYING", "NOTICE", "CHANGELOG", "AUTHORS",
        "Makefile", "GNUmakefile", "Dockerfile", "Containerfile",
        "Podfile", "Gemfile", "Rakefile", "Brewfile", "Procfile", "Vagrantfile", "Justfile", "Caddyfile",
        ".gitignore", ".gitattributes", ".editorconfig", ".env", ".zshrc", ".bashrc", ".profile"
    };

    private readonly BoundedLruDictionary<string, GalleryTextLoadResult> _textCache = new(32, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _textInflight = new(StringComparer.Ordinal);
    private readonly BoundedLruDictionary<string, string?> _snippetCache = new(128, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _snippetInflight = new(StringComparer.Ordinal);
    private CancellationTokenSource? _activeTextCts;

    internal static bool CanLoadLocalPreview(FileSystemEntry? entry)
        => entry != null
            && !entry.IsVirtual
            && !entry.IsCloudOnly
            && !entry.IsCloudDownloading
            && entry.IsReadable
            && !string.IsNullOrWhiteSpace(entry.FullPath)
            && Path.IsPathFullyQualified(entry.FullPath);

    internal static bool IsImageExtension(string? ext)
        => !string.IsNullOrEmpty(ext) && ImageExtensions.Contains(ext);

    internal static bool IsDirectImageExtension(string? ext)
        => !string.IsNullOrEmpty(ext) && DirectImageExtensions.Contains(ext);

    internal static bool SupportsTransparency(string? ext)
        => !string.IsNullOrEmpty(ext) && TransparentImageExtensions.Contains(ext);

    internal static bool IsVideoExtension(string? ext)
        => !string.IsNullOrEmpty(ext) && VideoExtensions.Contains(ext);

    internal static bool IsAudioExtension(string? ext)
        => !string.IsNullOrEmpty(ext) && AudioExtensions.Contains(ext);

    internal static bool IsDocumentExtension(string? ext)
        => !string.IsNullOrEmpty(ext) && DocumentExtensions.Contains(ext);

    internal static bool IsArchiveExtension(string? ext)
        => !string.IsNullOrEmpty(ext) && ArchiveExtensions.Contains(ext);

    internal static bool IsTextEntry(FileSystemEntry entry)
    {
        if (entry.IsDirectory) return false;
        var ext = GetNormalizedExtension(entry);
        if (!string.IsNullOrEmpty(ext) && TextExtensions.Contains(ext))
            return true;
        return !string.IsNullOrEmpty(entry.Name) && KnownTextFileNames.Contains(entry.Name);
    }

    internal static bool ShouldRequestFilmstripThumbnail(FileSystemEntry entry)
    {
        if (!CanLoadLocalPreview(entry) || entry.IsDirectory || entry.IsApplication)
            return false;
        var ext = GetNormalizedExtension(entry);
        if (string.IsNullOrEmpty(ext))
            return IsTextEntry(entry);
        return !ArchiveExtensions.Contains(ext) && !NonThumbnailBinaryExtensions.Contains(ext);
    }

    internal static GalleryPreviewKind Classify(FileSystemEntry entry)
    {
        if (entry.IsDirectory)
            return entry.IsApplication ? GalleryPreviewKind.Placeholder : GalleryPreviewKind.Folder;

        if (!CanLoadLocalPreview(entry))
            return GalleryPreviewKind.Placeholder;

        var ext = GetNormalizedExtension(entry);
        if (IsImageExtension(ext)) return GalleryPreviewKind.Image;
        if (IsVideoExtension(ext)) return GalleryPreviewKind.Video;
        if (IsAudioExtension(ext)) return GalleryPreviewKind.Audio;
        if (IsTextEntry(entry)) return GalleryPreviewKind.Text;
        if (IsDocumentExtension(ext)) return GalleryPreviewKind.Document;
        return GalleryPreviewKind.Placeholder;
    }

    internal static string GetNormalizedExtension(FileSystemEntry entry)
    {
        var ext = !string.IsNullOrEmpty(entry.Extension)
            ? entry.Extension
            : Path.GetExtension(entry.Name);
        if (string.IsNullOrEmpty(ext)) return string.Empty;
        return ext[0] == '.' ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant();
    }

    internal static string BuildCacheKey(FileSystemEntry entry)
        => $"{entry.FullPath}|{entry.LastModified.Ticks}|{entry.Size}";

    internal bool TryGetCachedText(FileSystemEntry entry, out GalleryTextLoadResult result)
        => _textCache.TryGetValue(BuildCacheKey(entry), out result);

    internal string? GetReadyText(FileSystemEntry entry)
    {
        if (!CanLoadLocalPreview(entry) || !IsTextEntry(entry))
            return null;
        return TryGetCachedText(entry, out var result) && result.Status == GalleryTextLoadStatus.Ready
            ? result.Text
            : null;
    }

    internal GalleryTextLoadResult? GetOrQueueText(FileSystemEntry entry, Action onReady)
    {
        if (!CanLoadLocalPreview(entry) || !IsTextEntry(entry))
            return null;

        var key = BuildCacheKey(entry);
        if (_textCache.TryGetValue(key, out var cached))
            return cached;

        if (!_textInflight.TryAdd(key, 1))
            return null;

        CancelActiveTextLoad();
        var cts = new CancellationTokenSource();
        _activeTextCts = cts;
        var token = cts.Token;
        var path = entry.FullPath;

        var task = Task.Run(async () =>
        {
            try
            {
                var loaded = await ReadTextFileAsync(path, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    _textCache.Set(key, loaded);
                    onReady();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (!token.IsCancellationRequested)
                {
                    _textCache.Set(key, new GalleryTextLoadResult(GalleryTextLoadStatus.Unreadable, null, false));
                    onReady();
                }
            }
            finally
            {
                _textInflight.TryRemove(key, out _);
            }
        });
        GC.KeepAlive(task);
        return null;
    }

    internal string? GetOrQueueFilmstripSnippet(FileSystemEntry entry, Action onReady)
    {
        if (!CanLoadLocalPreview(entry) || !IsTextEntry(entry))
            return null;

        var key = BuildCacheKey(entry);
        if (_snippetCache.TryGetValue(key, out var cached))
            return cached;

        if (_textCache.TryGetValue(key, out var fullText) && fullText.Status == GalleryTextLoadStatus.Ready && !string.IsNullOrEmpty(fullText.Text))
        {
            var derived = BuildCompactSnippet(fullText.Text);
            _snippetCache.Set(key, derived);
            return derived;
        }

        if (!_snippetInflight.TryAdd(key, 1))
            return null;

        var path = entry.FullPath;
        var task = Task.Run(async () =>
        {
            try
            {
                var snippet = await ReadFilmstripSnippetAsync(path, CancellationToken.None).ConfigureAwait(false);
                _snippetCache.Set(key, snippet);
                if (!string.IsNullOrEmpty(snippet))
                    onReady();
            }
            catch
            {
                _snippetCache.Set(key, null);
            }
            finally
            {
                _snippetInflight.TryRemove(key, out _);
            }
        });
        GC.KeepAlive(task);
        return null;
    }

    internal void InvalidatePath(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath)) return;
        _textCache.Clear();
        _snippetCache.Clear();
    }

    internal void CancelActiveTextLoad()
    {
        var prev = Interlocked.Exchange(ref _activeTextCts, null);
        if (prev == null) return;
        try { prev.Cancel(); } catch { }
        prev.Dispose();
    }

    internal void Dispose()
    {
        CancelActiveTextLoad();
        _textInflight.Clear();
        _snippetInflight.Clear();
    }

    internal static async Task<GalleryTextLoadResult> ReadTextFileAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return new GalleryTextLoadResult(GalleryTextLoadStatus.Unreadable, null, false);

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 16 * 1024,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (stream.Length > MaxInspectableFileBytes)
            return new GalleryTextLoadResult(GalleryTextLoadStatus.TooLarge, null, false);

        if (stream.Length == 0)
            return new GalleryTextLoadResult(GalleryTextLoadStatus.Ready, string.Empty, false);

        var targetRead = (int)Math.Min(stream.Length, MaxPreviewReadBytes + 1);
        var buffer = new byte[targetRead];
        var totalRead = 0;
        while (totalRead < targetRead)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(totalRead, targetRead - totalRead), ct).ConfigureAwait(false);
            if (n <= 0) break;
            totalRead += n;
        }

        var truncated = totalRead > MaxPreviewReadBytes || stream.Length > MaxPreviewReadBytes;
        var effectiveLength = Math.Min(totalRead, MaxPreviewReadBytes);
        if (LooksBinary(buffer, effectiveLength))
            return new GalleryTextLoadResult(GalleryTextLoadStatus.Unreadable, null, false);

        var text = DecodeText(buffer, effectiveLength);
        if (text.Length > MaxPreviewChars)
        {
            var cut = text.LastIndexOf('\n', MaxPreviewChars - 1);
            text = text[..(cut > MaxPreviewChars / 2 ? cut : MaxPreviewChars)];
            truncated = true;
        }

        return new GalleryTextLoadResult(GalleryTextLoadStatus.Ready, text, truncated);
    }

    private static async Task<string?> ReadFilmstripSnippetAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (stream.Length == 0 || stream.Length > MaxInspectableFileBytes)
            return null;

        var targetRead = (int)Math.Min(stream.Length, MaxFilmstripSnippetBytes);
        var buffer = new byte[targetRead];
        var totalRead = 0;
        while (totalRead < targetRead)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(totalRead, targetRead - totalRead), ct).ConfigureAwait(false);
            if (n <= 0) break;
            totalRead += n;
        }

        if (totalRead <= 0 || LooksBinary(buffer, totalRead))
            return null;

        var text = DecodeText(buffer, totalRead);
        return BuildCompactSnippet(text);
    }

    private static bool LooksBinary(byte[] buffer, int length)
    {
        if (length >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF)))
            return false;
        var limit = Math.Min(length, 8192);
        for (var i = 0; i < limit; i++)
        {
            if (buffer[i] == 0)
                return true;
        }
        return false;
    }

    private static string DecodeText(byte[] buffer, int length)
    {
        Encoding encoding = Encoding.UTF8;
        var offset = 0;
        if (length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
        {
            offset = 3;
        }
        else if (length >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
        {
            encoding = Encoding.Unicode;
            offset = 2;
        }
        else if (length >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF)
        {
            encoding = Encoding.BigEndianUnicode;
            offset = 2;
        }

        var raw = encoding.GetString(buffer, offset, Math.Max(0, length - offset));
        return raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    private static string? BuildCompactSnippet(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new StringBuilder(256);
        var lineCount = 0;
        var start = 0;
        while (start < text.Length && lineCount < MaxFilmstripSnippetLines)
        {
            var nl = text.IndexOf('\n', start);
            var end = nl < 0 ? text.Length : nl;
            var line = text.AsSpan(start, end - start).TrimEnd();
            if (line.Length > 0 || lineCount > 0)
            {
                if (lineCount > 0) sb.Append('\n');
                if (line.Length > MaxFilmstripSnippetLineChars)
                    sb.Append(line[..MaxFilmstripSnippetLineChars]);
                else
                    sb.Append(line);
                lineCount++;
            }
            if (nl < 0) break;
            start = nl + 1;
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    internal static Node BuildTextPreviewNode(
        FileSystemEntry entry,
        GalleryTextLoadResult? result,
        ScrollController scrollController,
        bool dark,
        Action onFocusRoot)
    {
        var textColor = dark ? "#E5E7EB" : "#1D1D1F";
        var mutedColor = dark ? "#9CA3AF" : "#59606B";

        Node bodyContent;
        if (result == null)
        {
            var loading = new Div
            {
                Key = $"gallery-text-loading:{entry.FullPath}",
                Style = "flex:1;display:flex;align-items:center;justify-content:center;padding:8px;background:transparent;",
                Children =
                {
                    new Span("正在加载文本预览…")
                    {
                        Style = $"font-size:13px;color:{mutedColor};"
                    }
                }
            };
            loading.Attributes["data-gallery-preview"] = "text-loading";
            bodyContent = loading;
        }
        else if (result.Value.Status == GalleryTextLoadStatus.TooLarge)
        {
            var tooLarge = new Div
            {
                Key = $"gallery-text-too-large:{entry.FullPath}",
                Style = "flex:1;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;padding:8px;background:transparent;",
                Children =
                {
                    new Span("文件过大，暂不支持文本预览")
                    {
                        Style = $"font-size:13px;color:{mutedColor};"
                    }
                }
            };
            tooLarge.Attributes["data-gallery-preview"] = "text-too-large";
            bodyContent = tooLarge;
        }
        else
        {
            var text = result.Value.Text ?? string.Empty;
            var display = text.Length == 0 ? "（空文件）" : text;
            var textSpan = new Span(display)
            {
                Key = $"gallery-text-span:{entry.FullPath}",
                Style = text.Length == 0
                    ? $"font-size:13px;color:{mutedColor};display:block;text-align:left;"
                    : $"font-family:Menlo,Monaco,\"Cascadia Mono\",Consolas,monospace;font-size:13px;line-height:1.54;color:{textColor};white-space:pre-wrap;word-break:break-word;display:block;text-align:left;"
            };
            textSpan.Attributes["data-gallery-preview"] = "text";

            var scrollContent = new Div
            {
                Key = $"gallery-text-content:{entry.FullPath}",
                ScrollController = scrollController,
                Style = "width:100%;height:100%;overflow-y:auto;overflow-x:auto;padding:8px;box-sizing:border-box;background:transparent;user-select:text;",
                Children = { textSpan }
            };
            scrollContent.Attributes["data-gallery-preview"] = "text";

            if (result.Value.IsTruncated)
            {
                scrollContent.Children.Add(new Div
                {
                    Style = $"margin-top:16px;padding-top:10px;border-top:1px solid var(--workspace-divider);font-size:11.5px;color:{mutedColor};",
                    Children = { new Span("文件内容较长，已截断显示前 512 KB") }
                });
            }

            bodyContent = AppScrollArea.Wrap(
                scrollContent,
                hostStyle: "position:relative;flex:1;width:100%;min-height:0;overflow:hidden;background:transparent;",
                vertical: true,
                horizontal: false,
                controller: scrollController,
                key: $"gallery-text-scroll:{entry.FullPath}");
        }

        // Matches Views/SuperPreviewView.axaml PreviewTextScroll inside FileGalleryView.axaml GalleryPreviewHost:
        // flat transparent text directly on the stage surface with 8px padding and no white rounded card or shadow.
        var wrap = new Div
        {
            Key = $"hero-text:{entry.FullPath}",
            Style = "position:relative;flex:1;width:100%;height:100%;min-height:0;min-width:0;display:flex;flex-direction:column;background:transparent;border:none;border-radius:0;overflow:hidden;cursor:text;",
            OnPointerDown = e =>
            {
                e.StopPropagation();
                onFocusRoot();
            },
            Children = { bodyContent }
        };
        wrap.Attributes["data-gallery-preview"] = result?.Status == GalleryTextLoadStatus.Ready ? "text" : "text-pending";
        return wrap;
    }

    internal static Node BuildDocumentPreviewNode(
        FileSystemEntry entry,
        ImageSource source,
        bool dark)
    {
        var frameBg = dark ? "#23272E" : "#FFFFFF";
        var img = new Image
        {
            Key = $"hero-doc-img:{entry.FullPath}",
            Source = source,
            Style = "max-width:100%;max-height:100%;object-fit:contain;display:block;"
        };
        img.Attributes["data-gallery-preview"] = "document";

        var frame = new Div
        {
            Key = $"hero-doc:{entry.FullPath}",
            Style = $"max-width:100%;max-height:100%;display:flex;align-items:center;justify-content:center;border-radius:8px;overflow:hidden;border:1px solid var(--gallery-frame-border);box-shadow:var(--gallery-stage-shadow);background:{frameBg};",
            Children = { img }
        };
        frame.Attributes["data-gallery-preview"] = "document";
        return frame;
    }

    internal static Node BuildAudioHeroCard(
        FileSystemEntry entry,
        ImageSource? artworkSource,
        bool dark,
        ISettingsService? settings,
        ITypographyService? typography,
        Action onPlay)
    {
        var kindLine = !string.IsNullOrWhiteSpace(entry.FormattedSize)
            ? $"{entry.KindText} · {entry.FormattedSize}"
            : entry.KindText;

        Node visual;
        if (artworkSource != null)
        {
            visual = new Image
            {
                Key = $"hero-audio-art:{entry.FullPath}",
                Source = artworkSource,
                Width = 148,
                Height = 148,
                Style = "width:148px;height:148px;border-radius:12px;object-fit:cover;box-shadow:var(--gallery-stage-shadow);"
            };
        }
        else
        {
            visual = new Div
            {
                Style = $"width:112px;height:112px;border-radius:20px;background:{(dark ? "rgba(116,168,255,0.14)" : "rgba(36,99,212,0.10)")};display:flex;align-items:center;justify-content:center;",
                Children = { FluentIcon.Create(AppIcons.Play, 40, dark ? "#8AB4FF" : "#2463D4") }
            };
        }

        var cardBody = new Div
        {
            Style = "position:relative;z-index:1;display:flex;flex-direction:column;align-items:center;gap:12px;padding:24px 24px 20px 24px;min-width:260px;max-width:420px;border-radius:16px;background:var(--gallery-card-surface);box-sizing:border-box;",
            Children =
            {
                visual,
                new Div
                {
                    Style = "display:flex;flex-direction:column;align-items:center;gap:3px;max-width:100%;",
                    Children =
                    {
                        new GalleryFileName
                        {
                            Key = "gallery-audio-name",
                            Text = entry.DisplayName,
                            FontSize = 18f,
                            LineHeight = 26f,
                            FontWeight = global::AwAUI.Graphics.Text.FontWeight.SemiBold,
                            Color = dark ? global::AwAUI.Color.FromRgb(236, 238, 242) : global::AwAUI.Color.FromRgb(29, 29, 31),
                            TextAlign = global::AwAUI.Text.TextAlign.Center,
                            MaxWidth = 360f,
                            StretchWidth = false,
                            Settings = settings,
                            Typography = typography
                        },
                        new Span(kindLine)
                        {
                            Style = "font-size:12px;color:var(--text-muted);text-align:center;max-width:360px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                        }
                    }
                },
                new Div
                {
                    OnPointerDown = e => e.StopPropagation(),
                    Children =
                    {
                        GlobalControls.Button("播放", onPlay, "secondary", compact: true, iconPath: AppIcons.Play, iconSize: 14)
                    }
                }
            }
        };

        var wrap = new Div
        {
            Key = $"hero-audio:{entry.FullPath}",
            Style = "position:relative;overflow:visible;border-radius:16px;",
            Children =
            {
                cardBody,
                OuterShadowSurface.CreateLayer(ShadowPreset.SurfaceCard, 16f, isDarkOverride: dark, zIndex: 2)
            }
        };
        wrap.Attributes["data-gallery-preview"] = "audio";
        return wrap;
    }

    internal static Node BuildFilmstripTextThumbnail(string fullPath, string snippet, int iconSize, bool dark)
    {
        var paperBg = dark ? "#252932" : "#FFFFFF";
        var textColor = dark ? "#CBD5E1" : "#374151";
        var shadow = dark ? "0 0 3px rgba(0,0,0,0.5)" : "0 0 3px rgba(0,0,0,0.22)";
        var width = Math.Max(22, (int)Math.Round(iconSize * 0.78));

        var paper = new Div
        {
            Key = $"gallery-tile-text:{fullPath}",
            Style = $"width:{width}px;height:{iconSize}px;background:{paperBg};box-shadow:{shadow};padding:3px 4px;box-sizing:border-box;overflow:hidden;display:flex;align-items:flex-start;justify-content:flex-start;",
            Children =
            {
                new Span(snippet)
                {
                    Style = $"font-family:\"SF Mono\",Menlo,Monaco,Consolas,monospace;font-size:5.5px;line-height:1.28;color:{textColor};white-space:pre;overflow:hidden;display:block;"
                }
            }
        };
        paper.Attributes["data-thumb-kind"] = "text-snippet";
        return paper;
    }
}
