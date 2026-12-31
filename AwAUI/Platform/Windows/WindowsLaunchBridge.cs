#if WINDOWS
using System;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Platforms.Windows.Services;
using MacExplorer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Platform.Windows;

/// <summary>
/// Coordinates Windows launch handoff, existing default file manager hook synchronization,
/// single-instance pipe listening, and clean shutdown release for Program.cs.
/// Never modifies user default file manager settings during initialization or tests.
/// </summary>
public sealed class WindowsLaunchBridge : IDisposable
{
    private WindowsSingleInstanceBridge? _singleInstance;
    private Action<string, bool>? _registeredLaunchTarget;
    private Action<int>? _registeredShutdownAction;
    private bool _enabled;
    private bool _runtimeIntegrationEnabled;
    private bool _released;

    public bool IsEnabled => _enabled && !_released;

    public static bool ShouldBypassIntegration(string[]? args)
        => App.ShouldBypassWindowsIntegration(
            args,
            RuntimePaths.TestRoot,
            Environment.GetEnvironmentVariable("MACEXPLORER_BENCH_IPC_DIR"));

    public static (string? Path, bool RevealInParent) ParseLaunchTarget(string[]? args)
        => App.ParseWindowsLaunchTarget(args);

    /// <summary>
    /// Handles Windows pre-UI CLI invocations before constructing the desktop shell:
    /// --restore-default-fm, --delegate-execute, non-home virtual shell forwarding,
    /// single-instance forwarding, and cold --exit-background exit.
    /// Returns true when the process should exit immediately with <paramref name="exitCode"/>.
    /// </summary>
    public static bool TryHandlePreLaunchArgs(string[]? args, bool bypassSingleInstance, out int exitCode)
    {
        var safeArgs = args ?? [];
        exitCode = 0;

        switch (App.ClassifyWindowsPreLaunch(safeArgs, bypassSingleInstance))
        {
            case WindowsPreLaunchAction.RestoreDefaultFileManager:
            {
                using var defaultApp = new WindowsDefaultAppService();
                var (ok, _) = defaultApp.ResetDefaultFolderHandler();
                exitCode = ok ? 0 : 1;
                return true;
            }
            case WindowsPreLaunchAction.RunDelegateExecuteServer:
                exitCode = WindowsDelegateExecuteServer.RunStandaloneServer();
                return true;

            case WindowsPreLaunchAction.ForwardVirtualShellToExplorer:
                return WindowsDefaultAppService.TryForwardVirtualShellArgument(safeArgs);

            case WindowsPreLaunchAction.ForwardToRunningInstance:
                if (WindowsSingleInstanceBridge.TryForwardToRunningInstance(safeArgs))
                    return true;
                if (Array.Exists(safeArgs, static a => string.Equals(a, App.ExitBackgroundCliArgument, StringComparison.OrdinalIgnoreCase)))
                    return true;
                return false;

            default:
                if (Array.Exists(safeArgs, static a => string.Equals(a, App.ExitBackgroundCliArgument, StringComparison.OrdinalIgnoreCase)))
                    return true;
                return false;
        }
    }

    /// <summary>
    /// Binds external launch handoff to App.HandleWindowsLaunchArgs, starts single-instance
    /// listening, and synchronizes Win+E / COM DelegateExecute runtime hooks only if the user
    /// has already configured MExplorer as the default file manager.
    /// Must be invoked on the UI (STA) thread when <paramref name="enableRuntimeIntegration"/> is true.
    /// </summary>
    public void Enable(
        Action<string, bool>? onExternalLaunchTarget = null,
        bool enableRuntimeIntegration = true,
        Action? onExplicitExit = null)
    {
        if (_released || _enabled)
            return;

        _enabled = true;
        if (onExternalLaunchTarget != null)
        {
            _registeredLaunchTarget = onExternalLaunchTarget;
            App.OnExternalLaunchTarget = onExternalLaunchTarget;
        }

        if (onExplicitExit != null && App.DesktopLifetime.ShutdownAction == null)
        {
            Action<int> shutdownAction = _ => onExplicitExit();
            _registeredShutdownAction = shutdownAction;
            App.DesktopLifetime.ShutdownAction = shutdownAction;
        }

        if (!enableRuntimeIntegration || RuntimePaths.TestRoot != null)
            return;

        _runtimeIntegrationEnabled = true;

        _singleInstance = new WindowsSingleInstanceBridge();
        _singleInstance.StartListening(App.HandleWindowsLaunchArgs);

        SyncExistingDefaultAppState();
    }

    /// <summary>
    /// Synchronizes runtime Win+E hook and COM DelegateExecute server strictly according to
    /// existing registry state. Never enables default file manager or alters user settings.
    /// </summary>
    public static void SyncExistingDefaultAppState()
    {
        if (RuntimePaths.TestRoot != null)
            return;

        try
        {
            if (App.Services?.GetService<IDefaultAppService>() is WindowsDefaultAppService defaultApp)
                defaultApp.SyncRuntimeHook();
        }
        catch { }
    }

    /// <summary>
    /// Releases single-instance pipe listener, clears launch callbacks, and tears down any
    /// active Win+E hook / COM DelegateExecute registration on normal shutdown.
    /// </summary>
    public void Release()
    {
        if (_released)
            return;

        _released = true;
        _enabled = false;

        try { _singleInstance?.Dispose(); }
        catch { }
        _singleInstance = null;

        if (_registeredLaunchTarget != null && ReferenceEquals(App.OnExternalLaunchTarget, _registeredLaunchTarget))
            App.OnExternalLaunchTarget = null;
        _registeredLaunchTarget = null;

        if (_registeredShutdownAction != null && ReferenceEquals(App.DesktopLifetime.ShutdownAction, _registeredShutdownAction))
            App.DesktopLifetime.ShutdownAction = null;
        _registeredShutdownAction = null;

        if (_runtimeIntegrationEnabled)
        {
            _runtimeIntegrationEnabled = false;
            App.ReleaseWindowsIntegration();
        }
    }

    public void Dispose() => Release();
}
#endif
