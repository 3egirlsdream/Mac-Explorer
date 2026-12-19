using MacExplorer.Services;
using MacExplorer.TextShaping;

namespace MacExplorer.Platforms.MacOS;

internal static class MacFontTableLifetime
{
    internal static void Prepare()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows()) return;
        var installed = PohTextShaping.TryInstall();
        MemoryDiagnostics.Record("fonts.table_allocator", new FontTableAllocator(installed, "poh", "12.2.2"));
    }
}
