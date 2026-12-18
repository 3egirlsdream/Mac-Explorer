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
    private const int PipeConnectTimeoutMs = 150;

    private readonly OptionalComponentsService _components;

    public WindowsQuickLookService() : this(new OptionalComponentsService()) { }

    internal WindowsQuickLookService(OptionalComponentsService components)
    {
        _components = components;
    }

    public bool IsAvailable
        => IsPipeServerAvailable() || _components.GetStatus(OptionalComponentId.QuickLook).IsInstalled;

    public static string GetPipeName()
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
        return "QuickLook.App.Pipe." + sid;
    }

    public static string BuildPipeMessage(string command, string filePath)
        => $"{command}|{filePath}\n";

    public Task PreviewFileAsync(string filePath)
        => TryPreviewFileAsync(filePath);

    public async Task<bool> TryPreviewFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || (!File.Exists(filePath) && !Directory.Exists(filePath)))
            return false;

        if (await TrySendPipeMessageAsync(ToggleCommand, filePath).ConfigureAwait(false))
            return true;

        var status = _components.GetStatus(OptionalComponentId.QuickLook);
        var exePath = status.ResolvedPrimaryPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return false;

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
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

    private static bool IsPipeServerAvailable()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", GetPipeName(), PipeDirection.Out, PipeOptions.None);
            client.Connect(40);
            return client.IsConnected;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> TrySendPipeMessageAsync(string command, string filePath)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", GetPipeName(), PipeDirection.Out, PipeOptions.Asynchronous);
            using var cts = new CancellationTokenSource(PipeConnectTimeoutMs);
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
