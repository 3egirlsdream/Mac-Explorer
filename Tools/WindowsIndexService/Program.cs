using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using MacExplorer.Platforms.Shared;
using MacExplorer.Platforms.Windows.Native;

namespace MacExplorer.WindowsIndexService;

/// <summary>
/// Minimal, stateless, strictly read-only Windows Service proxy for NTFS MFT + USN enumeration.
/// Runs as LocalSystem under BELOW_NORMAL_PRIORITY_CLASS with zero resident file index RAM.
/// Pipe ACL restricts access strictly to SYSTEM and the authorizing user SID recorded at install time.
/// </summary>
internal static class Program
{
    private const uint BELOW_NORMAL_PRIORITY_CLASS = 0x00004000;
    private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const uint SERVICE_STOPPED = 0x00000001;
    private const uint SERVICE_START_PENDING = 0x00000002;
    private const uint SERVICE_STOP_PENDING = 0x00000003;
    private const uint SERVICE_RUNNING = 0x00000004;
    private const uint SERVICE_ACCEPT_STOP = 0x00000001;
    private const uint SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_CONTROL_SHUTDOWN = 0x00000005;
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint PIPE_ACCESS_DUPLEX = 0x00000003;
    private const uint FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint PIPE_TYPE_BYTE = 0x00000000;
    private const uint PIPE_READMODE_BYTE = 0x00000000;
    private const uint PIPE_WAIT = 0x00000000;
    private const uint PIPE_REJECT_REMOTE_CLIENTS = 0x00000008;
    private const int MaxConcurrentClients = 4;
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(30);
    private static readonly IntPtr InvalidHandleValue = new(-1);

    private static readonly CancellationTokenSource StopCts = new();
    private static IntPtr _statusHandle;

    private static string InstallDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MExplorer", "IndexService");

    private static string InstalledExePath =>
        Path.Combine(InstallDirectory, "MExplorer.IndexService.exe");

    private static int Main(string[] args)
    {
        if (args.Length > 0)
        {
            return args[0].ToLowerInvariant() switch
            {
                "--install" => RunInstall(args),
                "--uninstall" => RunUninstall(),
                "--start" => RunSc("start " + NtfsIndexProtocol.ServiceName),
                "--stop" => RunSc("stop " + NtfsIndexProtocol.ServiceName),
                "--service" => RunAsWindowsService(),
                _ => 2
            };
        }

        return RunAsWindowsService();
    }

    private static int RunInstall(string[] args)
    {
        string? userSid = null;
        string? sourceExe = null;
        for (var i = 1; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--user-sid", StringComparison.OrdinalIgnoreCase))
                userSid = args[++i];
            else if (args[i].Equals("--source", StringComparison.OrdinalIgnoreCase))
                sourceExe = args[++i];
        }

        if (string.IsNullOrWhiteSpace(userSid))
            return 3;
        try { _ = new SecurityIdentifier(userSid); }
        catch { return 3; }

        var src = string.IsNullOrWhiteSpace(sourceExe) ? Environment.ProcessPath : sourceExe;
        if (string.IsNullOrWhiteSpace(src) || !File.Exists(src))
            return 4;

        Directory.CreateDirectory(InstallDirectory);

        // Stop existing service and wait for SCM to report SERVICE_STOPPED before replacing the binary.
        _ = RunSc("stop " + NtfsIndexProtocol.ServiceName);
        _ = WaitForServiceStopped(TimeSpan.FromSeconds(15));
        if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(InstalledExePath), StringComparison.OrdinalIgnoreCase))
            File.Copy(src, InstalledExePath, overwrite: true);

        using (var key = Registry.LocalMachine.CreateSubKey(NtfsIndexProtocol.RegistryKeyPath, writable: true))
        {
            key.SetValue(NtfsIndexProtocol.AllowedSidValueName, userSid, RegistryValueKind.String);
        }

        var binPath = $"\\\"{InstalledExePath}\\\" --service";
        var createCode = RunSc($"create {NtfsIndexProtocol.ServiceName} binPath= \"{binPath}\" start= delayed-auto DisplayName= \"MExplorer NTFS Index Service\"");
        if (createCode != 0)
            _ = RunSc($"config {NtfsIndexProtocol.ServiceName} binPath= \"{binPath}\" start= delayed-auto DisplayName= \"MExplorer NTFS Index Service\"");

        _ = RunSc($"description {NtfsIndexProtocol.ServiceName} \"Read-only NTFS MFT and USN journal helper for MExplorer.\"");
        _ = RunSc($"failure {NtfsIndexProtocol.ServiceName} reset= 86400 actions= restart/5000/restart/15000/restart/60000");
        return RunSc("start " + NtfsIndexProtocol.ServiceName);
    }

    private static int RunUninstall()
    {
        _ = RunSc("stop " + NtfsIndexProtocol.ServiceName);
        _ = WaitForServiceStopped(TimeSpan.FromSeconds(15));
        var deleteCode = RunSc("delete " + NtfsIndexProtocol.ServiceName);
        try { Registry.LocalMachine.DeleteSubKeyTree(NtfsIndexProtocol.RegistryKeyPath, throwOnMissingSubKey: false); } catch { }
        try
        {
            if (Directory.Exists(InstallDirectory))
                Directory.Delete(InstallDirectory, recursive: true);
        }
        catch { }
        return deleteCode;
    }

    private static bool WaitForServiceStopped(TimeSpan timeout)
    {
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return false;
        try
        {
            var svc = OpenServiceW(scm, NtfsIndexProtocol.ServiceName, SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return true;
            try
            {
                var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
                while (Environment.TickCount64 < deadline)
                {
                    if (!QueryServiceStatus(svc, out var status))
                        return false;
                    if (status.dwCurrentState == SERVICE_STOPPED)
                        return true;
                    Thread.Sleep(150);
                }
                return false;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private static int RunSc(string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "sc.exe"),
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc == null) return -1;
            proc.WaitForExit(15_000);
            return proc.HasExited ? proc.ExitCode : -1;
        }
        catch { return -1; }
    }

    private static unsafe int RunAsWindowsService()
    {
        SetPriorityClass(GetCurrentProcess(), BELOW_NORMAL_PRIORITY_CLASS);

        var table = new SERVICE_TABLE_ENTRYW[2];
        var serviceMainPtr = (delegate* unmanaged[Stdcall]<uint, IntPtr, void>)&ServiceMain;
        table[0] = new SERVICE_TABLE_ENTRYW
        {
            lpServiceName = Marshal.StringToHGlobalUni(NtfsIndexProtocol.ServiceName),
            lpServiceProc = new IntPtr(serviceMainPtr)
        };
        try
        {
            return StartServiceCtrlDispatcherW(table) ? 0 : Marshal.GetLastPInvokeError();
        }
        finally
        {
            Marshal.FreeHGlobal(table[0].lpServiceName);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void ServiceMain(uint argc, IntPtr argv)
    {
        var handlerPtr = (delegate* unmanaged[Stdcall]<uint, void>)&ServiceCtrlHandler;
        fixed (char* namePtr = NtfsIndexProtocol.ServiceName)
            _statusHandle = RegisterServiceCtrlHandlerW(new IntPtr(namePtr), new IntPtr(handlerPtr));
        if (_statusHandle == IntPtr.Zero)
            return;

        ReportStatus(SERVICE_START_PENDING, 0, 5000);
        NamedPipeServerStream? initialPipe = null;
        byte[]? sdBytes = null;
        uint exitCode = 0;

        try
        {
            sdBytes = BuildPipeSecurity().GetSecurityDescriptorBinaryForm();
            initialPipe = CreateServerPipe(sdBytes, firstInstance: true);
            ReportStatus(SERVICE_RUNNING, SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN, 0);
            RunPipeServerAsync(sdBytes, initialPipe, StopCts.Token).GetAwaiter().GetResult();
            initialPipe = null;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            exitCode = (uint)(ex is Win32Exception w32 && w32.NativeErrorCode != 0 ? w32.NativeErrorCode : 1);
        }
        finally
        {
            initialPipe?.Dispose();
            ReportStatus(SERVICE_STOPPED, 0, 0, exitCode);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void ServiceCtrlHandler(uint control)
    {
        if (control is SERVICE_CONTROL_STOP or SERVICE_CONTROL_SHUTDOWN)
        {
            ReportStatus(SERVICE_STOP_PENDING, 0, 5000);
            StopCts.Cancel();
        }
    }

    private static void ReportStatus(uint currentState, uint controlsAccepted, uint waitHint, uint win32ExitCode = 0)
    {
        var status = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = currentState,
            dwControlsAccepted = controlsAccepted,
            dwWin32ExitCode = win32ExitCode,
            dwWaitHint = waitHint
        };
        SetServiceStatus(_statusHandle, ref status);
    }

    private static PipeSecurity BuildPipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        security.AddAccessRule(new PipeAccessRule(networkSid, PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(systemSid, PipeAccessRights.FullControl, AccessControlType.Allow));

        var allowedSidText = ReadAllowedUserSid();
        if (!string.IsNullOrWhiteSpace(allowedSidText))
        {
            var userSid = new SecurityIdentifier(allowedSidText);
            security.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        }
        return security;
    }

    private static unsafe NamedPipeServerStream CreateServerPipe(byte[] securityDescriptor, bool firstInstance)
    {
        var fullPipeName = $@"\\.\pipe\{NtfsIndexProtocol.PipeName}";
        var openMode = PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | (firstInstance ? FILE_FLAG_FIRST_PIPE_INSTANCE : 0u);
        var pipeMode = PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS;
        fixed (byte* sdPtr = securityDescriptor)
        {
            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = (uint)sizeof(SECURITY_ATTRIBUTES),
                lpSecurityDescriptor = new IntPtr(sdPtr),
                bInheritHandle = 0
            };
            var rawHandle = CreateNamedPipeW(
                fullPipeName,
                openMode,
                pipeMode,
                MaxConcurrentClients,
                nOutBufferSize: 512 * 1024,
                nInBufferSize: 64 * 1024,
                nDefaultTimeOut: 0,
                ref sa);
            if (rawHandle == InvalidHandleValue)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            var safeHandle = new SafePipeHandle(rawHandle, ownsHandle: true);
            try
            {
                return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, safeHandle);
            }
            catch
            {
                safeHandle.Dispose();
                throw;
            }
        }
    }

    private static string? ReadAllowedUserSid()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(NtfsIndexProtocol.RegistryKeyPath, writable: false);
            return key?.GetValue(NtfsIndexProtocol.AllowedSidValueName) as string;
        }
        catch { return null; }
    }

    private static async Task RunPipeServerAsync(byte[] securityDescriptor, NamedPipeServerStream initialPipe, CancellationToken ct)
    {
        using var slots = new SemaphoreSlim(MaxConcurrentClients - 1, MaxConcurrentClients - 1);
        var active = new List<Task>(MaxConcurrentClients);
        var activeLock = new object();
        var nextPipe = initialPipe;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var pipe = nextPipe;
                nextPipe = null;
                try
                {
                    await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    pipe.Dispose();
                    break;
                }
                catch
                {
                    pipe.Dispose();
                    if (!ct.IsCancellationRequested)
                        nextPipe = CreateServerPipe(securityDescriptor, firstInstance: false);
                    continue;
                }

                // Dispatch connected client and immediately open the replacement listener while a slot is free.
                var clientTask = Task.Run(async () =>
                {
                    try
                    {
                        using (pipe)
                            await HandleClientAsync(pipe, ct).ConfigureAwait(false);
                    }
                    catch { /* Ignore aborted client disconnect and keep serving cleanly */ }
                    finally
                    {
                        slots.Release();
                    }
                });
                lock (activeLock)
                {
                    active.RemoveAll(static t => t.IsCompleted);
                    active.Add(clientTask);
                }

                await slots.WaitAsync(ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested)
                    nextPipe = CreateServerPipe(securityDescriptor, firstInstance: false);
            }
        }
        finally
        {
            nextPipe?.Dispose();
            Task[] remaining;
            lock (activeLock) remaining = [.. active];
            if (remaining.Length > 0)
            {
                try { await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch { }
            }
        }
    }

    private static bool IsFixedDrive(char driveLetter)
    {
        try { return new DriveInfo($"{driveLetter}:\\").DriveType == DriveType.Fixed; }
        catch { return false; }
    }

    private static async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && pipe.IsConnected)
        {
            using var frameCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            frameCts.CancelAfter(FrameTimeout);
            var frame = await NtfsIndexProtocol.ReadFrameAsync(pipe, frameCts.Token, maxPayloadBytes: 64).ConfigureAwait(false);
            if (frame == null)
                break;

            var (header, payload) = frame.Value;
            switch (header.Op)
            {
                case NtfsIndexProtocol.OpCode.Ping:
                    await NtfsIndexProtocol.WriteFrameAsync(pipe, NtfsIndexProtocol.OpCode.Ping, NtfsIndexProtocol.StatusCode.Ok, ReadOnlyMemory<byte>.Empty, frameCts.Token).ConfigureAwait(false);
                    break;

                case NtfsIndexProtocol.OpCode.ListNtfsVolumes:
                {
                    var volumes = WindowsNtfsIndexNative.ListNtfsVolumes();
                    var encoded = NtfsIndexProtocol.EncodeVolumes(volumes);
                    await NtfsIndexProtocol.WriteFrameAsync(pipe, NtfsIndexProtocol.OpCode.ListNtfsVolumes, NtfsIndexProtocol.StatusCode.Ok, encoded, frameCts.Token).ConfigureAwait(false);
                    break;
                }

                case NtfsIndexProtocol.OpCode.EnumerateMft:
                    if (!NtfsIndexProtocol.TryDecodeDriveRequest(payload, out var mftDrive))
                    {
                        await NtfsIndexProtocol.WriteFrameAsync(pipe, NtfsIndexProtocol.OpCode.EnumerateMftEnd, NtfsIndexProtocol.StatusCode.BadRequest, ReadOnlyMemory<byte>.Empty, frameCts.Token).ConfigureAwait(false);
                        break;
                    }
                    if (!IsFixedDrive(mftDrive))
                    {
                        await NtfsIndexProtocol.WriteFrameAsync(pipe, NtfsIndexProtocol.OpCode.EnumerateMftEnd, NtfsIndexProtocol.StatusCode.UnsupportedVolume, ReadOnlyMemory<byte>.Empty, frameCts.Token).ConfigureAwait(false);
                        break;
                    }
                    await StreamMftAsync(pipe, mftDrive, ct).ConfigureAwait(false);
                    break;

                case NtfsIndexProtocol.OpCode.ReadUsn:
                    if (!NtfsIndexProtocol.TryDecodeReadUsnRequest(payload, out var usnDrive, out var journalId, out var startUsn, out var maxBytes))
                    {
                        await NtfsIndexProtocol.WriteFrameAsync(pipe, NtfsIndexProtocol.OpCode.ReadUsn, NtfsIndexProtocol.StatusCode.BadRequest, ReadOnlyMemory<byte>.Empty, frameCts.Token).ConfigureAwait(false);
                        break;
                    }
                    if (!IsFixedDrive(usnDrive))
                    {
                        await NtfsIndexProtocol.WriteFrameAsync(pipe, NtfsIndexProtocol.OpCode.ReadUsn, NtfsIndexProtocol.StatusCode.UnsupportedVolume, ReadOnlyMemory<byte>.Empty, frameCts.Token).ConfigureAwait(false);
                        break;
                    }
                    var delta = WindowsNtfsIndexNative.ReadUsnJournal(usnDrive, journalId, startUsn, maxBytes);
                    var encodedDelta = NtfsIndexProtocol.EncodeUsnDelta(delta.JournalId, delta.NextUsn, delta.Records);
                    await NtfsIndexProtocol.WriteFrameAsync(pipe, NtfsIndexProtocol.OpCode.ReadUsn, delta.Status, encodedDelta, frameCts.Token).ConfigureAwait(false);
                    break;

                default:
                    await NtfsIndexProtocol.WriteFrameAsync(pipe, header.Op, NtfsIndexProtocol.StatusCode.BadRequest, ReadOnlyMemory<byte>.Empty, frameCts.Token).ConfigureAwait(false);
                    break;
            }
        }
    }

    private static async Task StreamMftAsync(NamedPipeServerStream pipe, char driveLetter, CancellationToken ct)
    {
        const int chunkPayloadCapacity = 512 * 1024;
        var chunk = ArrayPool<byte>.Shared.Rent(NtfsIndexProtocol.HeaderSize + chunkPayloadCapacity);
        var chunkPos = NtfsIndexProtocol.HeaderSize;
        var maxChunkEnd = NtfsIndexProtocol.HeaderSize + chunkPayloadCapacity;

        void FlushChunk()
        {
            var payloadLen = chunkPos - NtfsIndexProtocol.HeaderSize;
            if (payloadLen <= 0) return;
            NtfsIndexProtocol.WriteFrameHeader(
                chunk.AsSpan(0, NtfsIndexProtocol.HeaderSize),
                NtfsIndexProtocol.OpCode.EnumerateMftChunk,
                NtfsIndexProtocol.StatusCode.Ok,
                payloadLen);
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeCts.CancelAfter(FrameTimeout);
            pipe.WriteAsync(chunk.AsMemory(0, chunkPos), writeCts.Token).AsTask().GetAwaiter().GetResult();
            chunkPos = NtfsIndexProtocol.HeaderSize;
        }

        try
        {
            var ok = WindowsNtfsIndexNative.TryStreamEnumerateMft(
                $"{driveLetter}:\\",
                out var volumeSerial,
                out var journalId,
                out var nextUsn,
                (frn, parentFrn, attrs, utf16NameBytes) =>
                {
                    var written = NtfsIndexProtocol.WriteMftRecord(
                        chunk.AsSpan(chunkPos, maxChunkEnd - chunkPos), frn, parentFrn, attrs, utf16NameBytes);
                    if (written == -1)
                    {
                        FlushChunk();
                        written = NtfsIndexProtocol.WriteMftRecord(
                            chunk.AsSpan(chunkPos, maxChunkEnd - chunkPos), frn, parentFrn, attrs, utf16NameBytes);
                    }
                    if (written > 0) chunkPos += written;
                },
                ct);

            if (!ok)
            {
                using var endCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                endCts.CancelAfter(FrameTimeout);
                await NtfsIndexProtocol.WriteFrameAsync(pipe, NtfsIndexProtocol.OpCode.EnumerateMftEnd, NtfsIndexProtocol.StatusCode.UnsupportedVolume, ReadOnlyMemory<byte>.Empty, endCts.Token).ConfigureAwait(false);
                return;
            }

            FlushChunk();
            await pipe.FlushAsync(ct).ConfigureAwait(false);
            var endBytes = NtfsIndexProtocol.EncodeMftEnd(volumeSerial, journalId, nextUsn);
            using var finalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            finalCts.CancelAfter(FrameTimeout);
            await NtfsIndexProtocol.WriteFrameAsync(pipe, NtfsIndexProtocol.OpCode.EnumerateMftEnd, NtfsIndexProtocol.StatusCode.Ok, endBytes, finalCts.Token).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_TABLE_ENTRYW
    {
        public IntPtr lpServiceName;
        public IntPtr lpServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public uint nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateNamedPipeW(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        ref SECURITY_ATTRIBUTES lpSecurityAttributes);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceCtrlDispatcherW([In] SERVICE_TABLE_ENTRYW[] lpServiceStartTable);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerW(IntPtr lpServiceName, IntPtr lpHandlerProc);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr hServiceStatus, ref SERVICE_STATUS lpServiceStatus);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);
}
