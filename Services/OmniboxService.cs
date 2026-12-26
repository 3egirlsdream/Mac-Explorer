using System.Runtime.CompilerServices;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.Services;

public static class OmniboxService
{
    private const int FastProviderPriorityThreshold = 10;
    private static readonly List<IOmniboxProvider> _providers = [];

    /// <summary>Register an omnibox provider. Called at startup from App.axaml.cs.</summary>
    public static void RegisterProvider(IOmniboxProvider provider)
    {
        if (!_providers.Contains(provider))
            _providers.Add(provider);
    }

    /// <summary>Clear all registered providers (for testing).</summary>
    public static void ClearProviders() => _providers.Clear();

    internal static IReadOnlyList<IOmniboxProvider> Providers => _providers;

    internal sealed class LazyOmniboxProvider(string name, int priority, Func<IOmniboxProvider> factory) : IOmniboxProvider
    {
        private readonly object _gate = new();
        private IOmniboxProvider? _instance;

        public string Name => name;
        public int Priority => priority;
        internal bool IsMaterialized => Volatile.Read(ref _instance) != null;

        private IOmniboxProvider GetOrCreate()
        {
            var existing = Volatile.Read(ref _instance);
            if (existing != null)
                return existing;
            lock (_gate)
                return _instance ??= factory();
        }

        public Task<IReadOnlyList<OmniboxSuggestion>> GetSuggestionsAsync(
            FileListViewModel viewModel, string input, CancellationToken cancellationToken)
            => GetOrCreate().GetSuggestionsAsync(viewModel, input, cancellationToken);
    }

    public static async Task<IReadOnlyList<OmniboxSuggestion>> GetSuggestionsAsync(
        FileListViewModel viewModel,
        string? input,
        CancellationToken cancellationToken)
    {
        var value = input?.Trim() ?? string.Empty;

        // If no providers registered, return empty (providers are registered at startup)
        if (_providers.Count == 0)
            return [];

        var ordered = _providers.OrderBy(p => p.Priority).ToArray();
        var results = await RunProvidersParallelAsync(ordered, viewModel, value, cancellationToken);
        return MergeSuggestions(results, cancellationToken);
    }

    public static async IAsyncEnumerable<IReadOnlyList<OmniboxSuggestion>> GetSuggestionsProgressiveAsync(
        FileListViewModel viewModel,
        string? input,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        TimeSpan? slowProviderDelay = null)
    {
        var value = input?.Trim() ?? string.Empty;
        if (_providers.Count == 0)
        {
            yield return [];
            yield break;
        }

        var ordered = _providers.OrderBy(p => p.Priority).ToArray();
        var fastProviders = ordered.Where(p => p.Priority < FastProviderPriorityThreshold).ToArray();
        var slowProviders = ordered.Where(p => p.Priority >= FastProviderPriorityThreshold).ToArray();

        IReadOnlyList<OmniboxSuggestion>[] fastBatches = [];
        IReadOnlyList<OmniboxSuggestion> fastMerged = [];
        var yielded = false;

        if (fastProviders.Length > 0)
        {
            fastBatches = await RunProvidersParallelAsync(fastProviders, viewModel, value, cancellationToken);
            fastMerged = MergeSuggestions(fastBatches, cancellationToken);
            if (fastMerged.Count > 0 || slowProviders.Length == 0)
            {
                yielded = true;
                yield return fastMerged;
            }
        }

        if (slowProviders.Length == 0)
            yield break;

        if (slowProviderDelay is { } delay
            && delay > TimeSpan.Zero
            && value.Length > 0
            && !PathOmniboxProvider.IsExplicitPathInput(value))
        {
            await Task.Delay(delay, cancellationToken);
        }

        var slowBatches = await RunProvidersParallelAsync(slowProviders, viewModel, value, cancellationToken);
        var combined = MergeSuggestions(fastBatches.Concat(slowBatches), cancellationToken);
        if (!yielded || !SameSuggestionValues(fastMerged, combined))
            yield return combined;
    }

    private static async Task<IReadOnlyList<OmniboxSuggestion>[]> RunProvidersParallelAsync(
        IOmniboxProvider[] providers,
        FileListViewModel viewModel,
        string value,
        CancellationToken cancellationToken)
    {
        if (providers.Length == 0)
            return [];
        if (providers.Length == 1)
            return [await RunProviderSafeAsync(providers[0], viewModel, value, cancellationToken)];

        var tasks = new Task<IReadOnlyList<OmniboxSuggestion>>[providers.Length];
        for (var i = 0; i < providers.Length; i++)
            tasks[i] = RunProviderSafeAsync(providers[i], viewModel, value, cancellationToken);
        return await Task.WhenAll(tasks);
    }

    private static async Task<IReadOnlyList<OmniboxSuggestion>> RunProviderSafeAsync(
        IOmniboxProvider provider,
        FileListViewModel viewModel,
        string value,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await provider.GetSuggestionsAsync(viewModel, value, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            /* A failing provider should not break the entire palette */
            return [];
        }
    }

    private static List<OmniboxSuggestion> MergeSuggestions(
        IEnumerable<IReadOnlyList<OmniboxSuggestion>> batches,
        CancellationToken cancellationToken)
    {
        var allSuggestions = new List<OmniboxSuggestion>();
        var seenValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var results in batches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var suggestion in results)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Deduplicate by Value (path or command title)
                if (seenValues.Add(suggestion.Value))
                    allSuggestions.Add(suggestion);
            }
        }

        return allSuggestions;
    }

    private static bool SameSuggestionValues(
        IReadOnlyList<OmniboxSuggestion> first,
        IReadOnlyList<OmniboxSuggestion> second)
    {
        if (first.Count != second.Count)
            return false;
        for (var i = 0; i < first.Count; i++)
        {
            if (!string.Equals(first[i].Value, second[i].Value, StringComparison.OrdinalIgnoreCase)
                || first[i].Kind != second[i].Kind)
                return false;
        }
        return true;
    }

    public static async Task ExecuteAsync(
        FileListViewModel viewModel,
        OmniboxSuggestion suggestion)
    {
        // If the suggestion has an explicit execute action (e.g., commands), run it
        if (suggestion.ExecuteAction != null)
        {
            await suggestion.ExecuteAction();
            return;
        }

        // Result: reveal the file in the list
        if (suggestion.Kind == OmniboxSuggestionKind.Result && suggestion.Entry != null)
        {
            await viewModel.RevealFileAsync(suggestion.Entry);
            return;
        }

        // Path or RecentDirectory: navigate to the path
        await NavigateToPathAsync(viewModel, suggestion.Value);
    }

    public static async Task ExecuteInputAsync(
        FileListViewModel viewModel,
        string input)
    {
        var value = input.Trim();
        var path = NormalizePath(value);
        // Never allow bare \\host UNC input to fall through into SearchAsync and trigger a full-drive index scan.
        if (SmbAddress.TryParseUncHost(path, out var uncHost))
        {
            if (OperatingSystem.IsWindows())
                await viewModel.NavigateToAsync(SmbAddress.NormalizeUncHostPath(uncHost));
            else
                viewModel.StatusText = LocalizationText.Get("network.unc_host_macos_hint", uncHost);
            return;
        }
        if (IsNavigablePath(path))
            await NavigateToPathAsync(viewModel, value);
        else
            await viewModel.SearchAsync(value);
    }

    // ── Static helpers used by ExecuteAsync / ExecuteInputAsync ──

    internal static bool IsNavigablePath(string path)
        => Directory.Exists(path)
           || File.Exists(path)
           || VirtualPath.IsRemotePath(path)
           || (OperatingSystem.IsWindows() && SmbAddress.TryParseUncHost(path, out _));

    internal static string NormalizePath(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile)
            value = uri.LocalPath;
        else
        {
            try { value = Uri.UnescapeDataString(value); }
            catch (UriFormatException) { }
        }

        if (value.StartsWith('~'))
        {
            var home = RuntimePaths.HomeDirectory;
            value = home + value[1..];
        }

        return value;
    }

    private static async Task NavigateToPathAsync(
        FileListViewModel viewModel,
        string value)
    {
        var path = NormalizePath(value);
        if (viewModel.IsRemoteView
            && !VirtualPath.IsRemotePath(path)
            && viewModel.CurrentRemoteServerId != null)
        {
            path = VirtualPath.BuildRemotePath(viewModel.CurrentRemoteServerId, path);
        }

        if (VirtualPath.IsRemotePath(path))
        {
            await viewModel.NavigateToAsync(path);
            return;
        }

        if (OperatingSystem.IsWindows() && SmbAddress.TryParseUncHost(path, out var uncHost))
        {
            await viewModel.NavigateToAsync(SmbAddress.NormalizeUncHostPath(uncHost));
            return;
        }

        if (Directory.Exists(path))
            await viewModel.NavigateToAsync(Path.GetFullPath(path));
        else if (File.Exists(path))
            await viewModel.RevealFileAsync(new FileSystemEntry
            {
                FullPath = Path.GetFullPath(path),
                Name = Path.GetFileName(path)
            });
    }
}
