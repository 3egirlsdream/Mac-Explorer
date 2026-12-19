#if WINDOWS
using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Lightweight single-instance Named Pipe bridge on Windows so secondary launches
/// (from shell folder open, Win+E, or /select,&lt;path&gt;) hand their arguments to the
/// already-running MExplorer window instead of spawning duplicate processes.
/// </summary>
internal sealed class WindowsSingleInstanceBridge : IDisposable
{
    private CancellationTokenSource? _cts;
    private Task? _serverTask;
    private bool _disposed;

    public static string GetPipeName()
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        return "MExplorer.SingleInstance." + sid;
    }

    private const int ERROR_FILE_NOT_FOUND = 2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitNamedPipeW(string lpNamedPipeName, uint nTimeOut);

    /// <summary>
    /// Attempts to forward launch arguments to an already-running MExplorer instance.
    /// Returns true if handed off successfully (caller should exit immediately).
    /// </summary>
    public static bool TryForwardToRunningInstance(string[] args)
    {
        try
        {
            var pipeName = GetPipeName();
            // Avoid waiting out NamedPipeClientStream.Connect(120) on cold launches when no server exists.
            if (!WaitNamedPipeW(@"\\.\pipe\" + pipeName, 0)
                && Marshal.GetLastWin32Error() == ERROR_FILE_NOT_FOUND)
            {
                return false;
            }

            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.None);
            client.Connect(120);
            var payload = SerializeArgs(args);
            var bytes = Encoding.UTF8.GetBytes(payload);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void StartListening(Action<string[]> onArgumentsReceived)
    {
        if (_disposed || _serverTask != null)
            return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _serverTask = Task.Run(() => ListenLoopAsync(onArgumentsReceived, token), token);
    }

    private static async Task ListenLoopAsync(Action<string[]> onArgumentsReceived, CancellationToken token)
    {
        var pipeName = GetPipeName();
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                var payload = await reader.ReadToEndAsync(token).ConfigureAwait(false);
                var args = DeserializeArgs(payload);
                onArgumentsReceived(args);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(200, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    internal static string SerializeArgs(string[] args)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var arg in args)
                writer.WriteStringValue(arg ?? string.Empty);
            writer.WriteEndArray();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static string[] DeserializeArgs(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return [];
            var count = doc.RootElement.GetArrayLength();
            var result = new string[count];
            var i = 0;
            foreach (var item in doc.RootElement.EnumerateArray())
                result[i++] = item.GetString() ?? string.Empty;
            return result;
        }
        catch
        {
            return [];
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
    }
}
#endif
