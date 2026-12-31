using System.Collections.Concurrent;
using System.Diagnostics;

namespace MacExplorer.Platforms.MacCatalyst.Services;

internal static class MacHelperProcessGuard
{
    internal const string ExitWithParentEnvVar = "MACEXPLORER_EXIT_WITH_PARENT";
    private static readonly ConcurrentDictionary<Process, byte> ActiveProcesses = new();

    static MacHelperProcessGuard()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAllActive();
    }

    public static void ConfigureParentBoundHelper(ProcessStartInfo startInfo)
    {
        startInfo.RedirectStandardInput = true;
        startInfo.Environment[ExitWithParentEnvVar] = "1";
    }

    public static IDisposable Track(Process process)
    {
        ActiveProcesses.TryAdd(process, 0);
        return new Registration(process);
    }

    public static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }

    private static void KillAllActive()
    {
        foreach (var process in ActiveProcesses.Keys)
            TryKillProcess(process);
    }

    private sealed class Registration(Process process) : IDisposable
    {
        private Process? _process = process;

        public void Dispose()
        {
            var target = Interlocked.Exchange(ref _process, null);
            if (target == null) return;
            ActiveProcesses.TryRemove(target, out _);
            TryKillProcess(target);
        }
    }
}
