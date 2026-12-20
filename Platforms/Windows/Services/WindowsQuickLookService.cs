#if WINDOWS
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Integrates with QuickLook for Windows (QL-Win/QuickLook) via its official Named Pipe IPC
/// protocol, with automatic fallback to launching QuickLook.exe from the optional components
/// directory or a system installation.
/// </summary>
public sealed class WindowsQuickLookService : IQuickLookService
{
    public const string ToggleCommand = "QuickLook.App.PipeMessages.Toggle";
    public const string SwitchCommand = "QuickLook.App.PipeMessages.Switch";
    private const int PipeConnectTimeoutMs = 500;
    private const int WarmupRetryCount = 6;
    private const int WarmupRetryDelayMs = 200;
    private static readonly TimeSpan StuckManagedZombieThreshold = TimeSpan.FromSeconds(10);
    private static readonly SemaphoreSlim LaunchGate = new(1, 1);

    private readonly OptionalComponentsService _components;

    public WindowsQuickLookService() : this(new OptionalComponentsService()) { }

    internal WindowsQuickLookService(OptionalComponentsService components)
    {
        _components = components;
    }

    // Never connect/disconnect QuickLook's named pipe just to probe availability;
    // empty connections can disturb QL-Win's pipe server loop on every file selection.
    public bool IsAvailable
        => IsPipePresent() || IsQuickLookProcessRunning() || _components.GetStatus(OptionalComponentId.QuickLook).IsInstalled;

    public static string GetPipeName()
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
        return "QuickLook.App.Pipe." + sid;
    }

    public static string BuildPipeMessage(string command, string filePath)
        => $"{command}|{filePath}\n";

    internal static bool ShouldSpawnNewProcess(bool isAlreadyRunning, bool pipeDelivered, string? exePath)
        => !pipeDelivered
           && !isAlreadyRunning
           && !string.IsNullOrWhiteSpace(exePath)
           && Path.IsPathRooted(exePath)
           && File.Exists(exePath);

    public Task PreviewFileAsync(string filePath)
        => TryPreviewFileAsync(filePath);

    public async Task<bool> TryPreviewFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || (!File.Exists(filePath) && !Directory.Exists(filePath)))
            return false;

        await LaunchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsPipePresent() && await TrySendPipeMessageAsync(ToggleCommand, filePath, PipeConnectTimeoutMs).ConfigureAwait(false))
                return true;

            if (IsQuickLookProcessRunning())
            {
                // An instance is already running (possibly still initializing on cold start).
                // Wait briefly for its pipe instead of spawning a duplicate QuickLook.exe process.
                for (var attempt = 0; attempt < WarmupRetryCount; attempt++)
                {
                    await Task.Delay(WarmupRetryDelayMs).ConfigureAwait(false);
                    if (IsPipePresent() && await TrySendPipeMessageAsync(ToggleCommand, filePath, PipeConnectTimeoutMs).ConfigureAwait(false))
                        return true;
                }

                // If only our own managed QuickLook copies are running, none opened a pipe, and all
                // have been alive past startup, clear those stuck zombies and start one clean copy.
                if (!IsPipePresent() && TryTerminateStuckManagedQuickLook(_components.GetComponentDirectory(OptionalComponentId.QuickLook)))
                {
                    await Task.Delay(250).ConfigureAwait(false);
                }
                else
                {
                    return false;
                }
            }

            var status = _components.GetStatus(OptionalComponentId.QuickLook);
            var exePath = status.ResolvedPrimaryPath;
            if (!ShouldSpawnNewProcess(isAlreadyRunning: false, pipeDelivered: false, exePath))
                return false;

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = exePath!,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                    UseShellExecute = false
                };
                startInfo.ArgumentList.Add(filePath);
                Process.Start(startInfo);
                return true;
            }
            catch
            {
                return false;
            }
        }
        finally
        {
            LaunchGate.Release();
        }
    }

    internal static bool IsPipePresent()
    {
        try
        {
            var pipeName = GetPipeName();
            foreach (var entry in Directory.EnumerateFiles(@"\\.\pipe\", pipeName))
            {
                if (string.Equals(Path.GetFileName(entry), pipeName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsQuickLookProcessRunning()
    {
        try
        {
            var processes = Process.GetProcessesByName("QuickLook");
            try
            {
                return processes.Length > 0;
            }
            finally
            {
                foreach (var p in processes) p.Dispose();
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool TryTerminateStuckManagedQuickLook(string managedDirectory)
    {
        if (string.IsNullOrWhiteSpace(managedDirectory) || !Directory.Exists(managedDirectory))
            return false;

        var normalizedDir = Path.GetFullPath(managedDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var processes = Process.GetProcessesByName("QuickLook");
        try
        {
            if (processes.Length == 0)
                return false;

            var now = DateTime.UtcNow;
            foreach (var proc in processes)
            {
                try
                {
                    var path = proc.MainModule?.FileName;
                    if (string.IsNullOrEmpty(path) || !path.StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase))
                        return false;
                    if (now - proc.StartTime.ToUniversalTime() < StuckManagedZombieThreshold)
                        return false;
                }
                catch
                {
                    return false;
                }
            }

            foreach (var proc in processes)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1000);
                }
                catch { }
            }
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
    }

    private static async Task<bool> TrySendPipeMessageAsync(string command, string filePath, int timeoutMs)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", GetPipeName(), PipeDirection.Out, PipeOptions.Asynchronous);
            using var cts = new CancellationTokenSource(timeoutMs);
            await client.ConnectAsync(cts.Token).ConfigureAwait(false);
            var payload = Encoding.UTF8.GetBytes(BuildPipeMessage(command, filePath));
            await client.WriteAsync(payload, cts.Token).ConfigureAwait(false);
            await client.FlushAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
#endif
