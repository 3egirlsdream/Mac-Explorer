using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;

namespace MacExplorer.Services.Plugins;

internal sealed record PluginUsageEntry(
    string Title,
    string HowToTrigger,
    string WhereToFind,
    string? FullFormats = null);

internal sealed record PluginUsageSummary(
    string ShortSummary,
    string EntryHint,
    IReadOnlyList<PluginUsageEntry> Entries,
    bool HasSidebarEntry);

internal static class PluginUsageGuide
{
    private const int MaxPreviewFormats = 5;
    private const int MaxPreviewMarkers = 3;

    internal static PluginUsageSummary Build(PluginManifest manifest, bool groupedInExtensions)
    {
        var displayName = manifest.Id == PluginManager.BuiltInId
            ? LocalizationText.Get(manifest.Name)
            : manifest.Name;
        var entries = new List<PluginUsageEntry>();
        var sidebarHint = default(string);
        var menuShortHint = default(string);

        if (manifest.Contributions?.SidebarItems is { Length: > 0 } sidebarItems)
        {
            foreach (var item in sidebarItems)
            {
                var where = LocalizationText.Get("plugins.usage.sidebar_where", item.Title);
                var how = LocalizationText.Get("plugins.usage.sidebar_how");
                entries.Add(new PluginUsageEntry(item.Title, how, where));
                sidebarHint ??= where;
            }
        }

        if (manifest.Commands is { Length: > 0 } commands)
        {
            var menuWhere = FormatMenuEntryPath(displayName, groupedInExtensions);
            var shortEntry = FormatShortMenuEntry(groupedInExtensions);
            foreach (var cmd in commands)
            {
                var title = manifest.Id == PluginManager.BuiltInId
                    ? LocalizationText.Get(cmd.Title)
                    : cmd.Title;
                var (how, fullFormats) = DescribeMatch(cmd.Match);
                entries.Add(new PluginUsageEntry(title, how, menuWhere, fullFormats));
                menuShortHint ??= LocalizationText.Get("plugins.usage.short_with_entry", how, shortEntry);
            }
        }

        if (manifest.Contributions?.ContextMenus is { Length: > 0 } contextMenus)
        {
            var shortEntry = FormatShortMenuEntry(groupedInExtensions);
            foreach (var menu in contextMenus)
            {
                var (how, fullMarkers) = DescribeContextMenu(menu);
                var where = FormatMenuEntryPath(menu.Title, groupedInExtensions);
                entries.Add(new PluginUsageEntry(menu.Title, how, where, fullMarkers));
                menuShortHint ??= LocalizationText.Get("plugins.usage.short_with_entry", how, shortEntry);
            }
        }

        if (manifest.Contributions?.FileDecorations is { } decoration)
        {
            var markers = CollectMarkers(decoration.MarkerDirectories, decoration.MarkerFiles);
            var (preview, full) = FormatBoundedList(markers, MaxPreviewMarkers);
            var how = markers.Length > 0
                ? LocalizationText.Get("plugins.usage.decoration_how_markers", preview)
                : LocalizationText.Get("plugins.usage.decoration_how_generic");
            entries.Add(new PluginUsageEntry(
                LocalizationText.Get("plugins.usage.decoration_title"),
                how,
                LocalizationText.Get("plugins.usage.decoration_where"),
                full));
        }

        if (manifest.Contributions?.Previews is { Length: > 0 } previewProviders)
        {
            var exts = previewProviders.SelectMany(p => p.Extensions).Distinct(StringComparer.Ordinal).ToArray();
            var (preview, full) = FormatBoundedList(exts, MaxPreviewFormats);
            var how = LocalizationText.Get("plugins.usage.preview_how", preview);
            var where = LocalizationText.Get("plugins.usage.preview_where");
            entries.Add(new PluginUsageEntry(
                LocalizationText.Get("plugins.usage.preview_title"),
                how,
                where,
                full));
            menuShortHint ??= LocalizationText.Get("plugins.usage.preview_short", preview);
        }

        var shortSummary = (sidebarHint, menuShortHint) switch
        {
            ({ } s, { } m) => LocalizationText.Get("plugins.usage.short_both", s, m),
            ({ } s, null) => s,
            (null, { } m) => m,
            _ => LocalizationText.Get("plugins.usage.fallback")
        };

        var primaryEntry = sidebarHint ?? (entries.Count > 0 ? entries[0].WhereToFind : FormatMenuEntryPath(displayName, groupedInExtensions));
        return new PluginUsageSummary(shortSummary, primaryEntry, entries, sidebarHint != null);
    }

    internal static string FormatInstallToast(PluginManifest manifest, bool groupedInExtensions)
    {
        var displayName = manifest.Id == PluginManager.BuiltInId
            ? LocalizationText.Get(manifest.Name)
            : manifest.Name;
        var summary = Build(manifest, groupedInExtensions);
        return LocalizationText.Get("plugins.usage.installed_toast", displayName, summary.ShortSummary);
    }

    internal static bool TryBuildSelectionCountHint(
        PluginManifest manifest,
        string displayName,
        IReadOnlyList<PluginFile> files,
        out string hint)
    {
        hint = string.Empty;
        if (files.Count == 0 || manifest.Commands is not { Length: > 0 } commands)
            return false;

        foreach (var cmd in commands)
        {
            var match = cmd.Match;
            if (match == null) continue;
            if (files.Count >= match.MinSelection && files.Count <= match.MaxSelection) continue;
            if (!files.All(file => MatchesEntryIgnoringCount(match, file))) continue;

            var target = FormatTargetLabel(match.Target);
            var requirement = FormatCountRequirement(match.MinSelection, match.MaxSelection, target);
            hint = LocalizationText.Get("plugins.usage.menu_count_hint", displayName, requirement);
            return true;
        }
        return false;
    }

    private static bool MatchesEntryIgnoringCount(PluginMatch match, PluginFile file)
    {
        if (file.Source != "local" || !Path.IsPathFullyQualified(file.Path)) return false;
        var target = string.IsNullOrEmpty(match.Target) ? "files" : match.Target;
        if (file.IsDirectory)
        {
            if (!string.Equals(target, "directories", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(target, "any", StringComparison.OrdinalIgnoreCase))
                return false;
            return match.FileNames.Length == 0 || match.FileNames.Contains(Path.GetFileName(file.Path), StringComparer.OrdinalIgnoreCase);
        }

        if (string.Equals(target, "directories", StringComparison.OrdinalIgnoreCase)) return false;
        if (match.AnyFile) return true;
        if (string.Equals(target, "any", StringComparison.OrdinalIgnoreCase) &&
            match.Extensions.Length == 0 && match.FileNames.Length == 0 && !match.TextFiles)
            return true;
        return match.Extensions.Contains(Path.GetExtension(file.Path), StringComparer.OrdinalIgnoreCase) ||
               match.FileNames.Contains(Path.GetFileName(file.Path), StringComparer.OrdinalIgnoreCase) ||
               (match.TextFiles && Services.TextFileTypes.IsText(file.Path));
    }

    private static (string Description, string? FullFormats) DescribeMatch(PluginMatch? match)
    {
        if (match == null)
            return (LocalizationText.Get("plugins.usage.select_one", FormatTargetLabel("files")), null);

        var target = FormatTargetLabel(match.Target);
        var selection = FormatCountRequirement(match.MinSelection, match.MaxSelection, target);

        if (match.AnyFile || (match.Extensions.Length == 0 && match.FileNames.Length == 0 && !match.TextFiles))
            return (selection, null);

        var parts = new List<string>();
        var fullParts = new List<string>();
        if (match.TextFiles)
        {
            var textLabel = LocalizationText.Get("plugins.usage.text_files");
            parts.Add(textLabel);
            fullParts.Add(textLabel);
        }

        var literals = match.Extensions
            .Concat(match.FileNames)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (literals.Length > 0)
        {
            var (preview, full) = FormatBoundedList(literals, MaxPreviewFormats);
            parts.Add(preview);
            fullParts.Add(full ?? string.Join(ListSeparator(), literals));
        }

        var sep = ListSeparator();
        var formatsText = string.Join(sep, parts);
        var fullText = string.Join(sep, fullParts);
        var hasOverflow = literals.Length > MaxPreviewFormats;
        return (
            LocalizationText.Get("plugins.usage.select_with_formats", selection, formatsText),
            hasOverflow ? fullText : null);
    }

    private static (string Description, string? FullMarkers) DescribeContextMenu(PluginContextMenuContribution menu)
    {
        var scopeText = (menu.Scope ?? "both").ToLowerInvariant() switch
        {
            "selection" => LocalizationText.Get("plugins.usage.scope_selection"),
            "background" => LocalizationText.Get("plugins.usage.scope_background"),
            _ => LocalizationText.Get("plugins.usage.scope_both")
        };

        if (menu.RequiresMarkers is not { Length: > 0 } raw)
            return (scopeText, null);

        var markers = raw.Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.Ordinal).ToArray();
        if (markers.Length == 0)
            return (scopeText, null);

        var (preview, full) = FormatBoundedList(markers, MaxPreviewMarkers);
        return (
            LocalizationText.Get("plugins.usage.scope_with_markers", preview, scopeText),
            full);
    }

    private static string FormatTargetLabel(string? target) => (target ?? "files").ToLowerInvariant() switch
    {
        "directories" => LocalizationText.Get("plugins.usage.target_dirs"),
        "any" => LocalizationText.Get("plugins.usage.target_any"),
        _ => LocalizationText.Get("plugins.usage.target_files")
    };

    private static string FormatCountRequirement(int minSelection, int maxSelection, string target)
    {
        if (minSelection == maxSelection)
            return minSelection <= 1
                ? LocalizationText.Get("plugins.usage.select_one", target)
                : LocalizationText.Get("plugins.usage.select_exact", minSelection, target);
        if (minSelection > 1)
            return LocalizationText.Get("plugins.usage.select_range", minSelection, maxSelection, target);
        return LocalizationText.Get("plugins.usage.select_up_to", maxSelection, target);
    }

    private static string FormatMenuEntryPath(string menuTitle, bool groupedInExtensions)
        => groupedInExtensions
            ? LocalizationText.Get("plugins.usage.entry_grouped", LocalizationText.Get("plugins.menu.extensions"), menuTitle)
            : LocalizationText.Get("plugins.usage.entry_direct", menuTitle);

    private static string FormatShortMenuEntry(bool groupedInExtensions)
        => groupedInExtensions
            ? LocalizationText.Get("plugins.usage.entry_short_grouped", LocalizationText.Get("plugins.menu.extensions"))
            : LocalizationText.Get("plugins.usage.entry_short_direct");

    private static string[] CollectMarkers(string[]? dirs, string[]? files)
        => (dirs ?? []).Concat(files ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static (string Preview, string? Full) FormatBoundedList(string[] items, int maxPreview)
    {
        var sep = ListSeparator();
        if (items.Length == 0) return (string.Empty, null);
        if (items.Length <= maxPreview) return (string.Join(sep, items), null);
        var preview = LocalizationText.Get("plugins.usage.more_items", string.Join(sep, items.Take(maxPreview)), items.Length);
        return (preview, string.Join(sep, items));
    }

    private static string ListSeparator()
        => LocalizationText.Get("plugins.usage.list_sep");
}
