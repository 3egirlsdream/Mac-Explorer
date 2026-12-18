using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Platforms.Abstractions;

/// <summary>
/// Platform-specific composition root and application lifecycle hooks.
/// Implemented separately per OS so shared code stays platform-agnostic.
/// </summary>
public interface IPlatformServicesModule
{
    void RegisterPlatformServices(IServiceCollection services);
    void OnApplicationInitialized(App app);
    void OnFrameworkInitializationCompleted(App app);
}
