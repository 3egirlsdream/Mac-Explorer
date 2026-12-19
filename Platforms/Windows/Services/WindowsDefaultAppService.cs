using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;
using MacExplorer.Views;
using Microsoft.Win32;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Windows default file manager integration:
/// - Intercepts HKCU Folder/Directory/Drive shell open commands (no admin required)
/// - Backs up original command and DelegateExecute values to JSON for lossless restore
/// - Forwards non-filesystem virtual CLSIDs (e.g. ::{...}, shell:...) to explorer.exe
/// - Installs lightweight WH_KEYBOARD_LL Win+E hook while enabled, unhooked immediately on reset/exit
/// </summary>
public sealed class WindowsDefaultAppService : IDefaultAppService, IDisposable
{
    public const string RestoreCliArgument = "--restore-default-fm";
    public const string BackgroundCliArgument = "--background";

    private const string WinEExplorerClsidCommandKey = @"CLSID\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\shell\opennewwindow\command";
    private const string RunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "MExplorer";

    private static readonly string[] TargetSubKeys =
    [
        @"Folder\shell\open\command",
        @"Directory\shell\open\command",
        @"Drive\shell\open\command",
        WinEExplorerClsidCommandKey
    ];

    private readonly string _classesSubKeyRoot;
    private readonly string _backupFilePath;
    private readonly bool _enableWinEHook;
    private readonly string _executablePath;
    private WindowsWinEHook? _winEHook;
    private WindowsDelegateExecuteServer? _delegateExecuteServer;

    internal event Action<bool>? DefaultStateChanged;

    public WindowsDefaultAppService()
        : this(
            classesSubKeyRoot: @"Software\Classes",
            backupFilePath: Path.Combine(RuntimePaths.DataDirectory, "default_fm_backup.json"),
            enableWinEHook: true,
            executablePath: null)
    {
    }

    internal WindowsDefaultAppService(
        string classesSubKeyRoot,
        string backupFilePath,
        bool enableWinEHook,
        string? executablePath = null)
    {
        _classesSubKeyRoot = classesSubKeyRoot.TrimEnd('\\');
        _backupFilePath = backupFilePath;
        _enableWinEHook = enableWinEHook;
        _executablePath = executablePath ?? Environment.ProcessPath ?? string.Empty;
    }

    public bool IsDefaultFolderHandler() => GetFolderHandlerStatus().IsDefault == true;

    public DefaultFolderHandlerStatus GetFolderHandlerStatus()
    {
        var matched = 0;
        foreach (var subKey in TargetSubKeys)
        {
            var fullPath = $@"{_classesSubKeyRoot}\{subKey}";
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(fullPath, writable: false);
                var cmd = key?.GetValue(null) as string;
                if (IsOurCommand(cmd))
                    matched++;
            }
            catch { }
        }

        if (matched == TargetSubKeys.Length)
            return new DefaultFolderHandlerStatus(true, false, IsPartial: false);
        if (matched > 0)
            return new DefaultFolderHandlerStatus(false, false, IsPartial: true);
        return new DefaultFolderHandlerStatus(false, false, IsPartial: false);
    }

    public (bool Success, string Message) SetAsDefaultFolderHandler()
    {
        if (string.IsNullOrWhiteSpace(_executablePath))
            return (false, "无法定位当前程序路径。");

        try
        {
            EnsureBackupSaved();

            var localServerKeyPath = $@"{_classesSubKeyRoot}\CLSID\{WindowsDelegateExecuteServer.ClsidString}\LocalServer32";
            using (var localServerKey = Registry.CurrentUser.CreateSubKey(localServerKeyPath, writable: true)
                ?? throw new InvalidOperationException($"无法写入注册表项：{localServerKeyPath}"))
            {
                localServerKey.SetValue(null, $"\"{_executablePath}\" {WindowsDelegateExecuteServer.DelegateExecuteCliArgument}", RegistryValueKind.String);
            }

            var openCommand = $"\"{_executablePath}\" \"%1\"";
            var winECommand = $"\"{_executablePath}\"";
            foreach (var subKey in TargetSubKeys)
            {
                var fullPath = $@"{_classesSubKeyRoot}\{subKey}";
                using var key = Registry.CurrentUser.CreateSubKey(fullPath, writable: true)
                    ?? throw new InvalidOperationException($"无法写入注册表项：{fullPath}");
                var cmd = string.Equals(subKey, WinEExplorerClsidCommandKey, StringComparison.OrdinalIgnoreCase)
                    ? winECommand
                    : openCommand;
                key.SetValue(null, cmd, RegistryValueKind.String);
                // DelegateExecute COM handler receives exact SHOpenFolderAndSelectItems file selection.
                key.SetValue("DelegateExecute", WindowsDelegateExecuteServer.ClsidString, RegistryValueKind.String);
            }

            // Never register a background startup entry so closing the app leaves no resident process.
            if (_enableWinEHook)
                SetBackgroundAutoStart(enabled: false);

            StartRuntimeHooksIfNeeded();
            DefaultStateChanged?.Invoke(true);
            return (true, "已将 MExplorer 设为默认文件管理器，并接管 Win+E 与「打开文件所在位置」。");
        }
        catch (Exception ex)
        {
            return (false, $"设置默认文件管理器失败：{ex.Message}");
        }
    }

    public (bool Success, string Message) ResetDefaultFolderHandler()
    {
        StopWinEHook();

        try
        {
            var backup = LoadBackup();
            foreach (var subKey in TargetSubKeys)
            {
                var fullPath = $@"{_classesSubKeyRoot}\{subKey}";
                if (backup?.Entries.TryGetValue(subKey, out var entry) == true)
                {
                    if (!entry.KeyExisted)
                    {
                        DeleteSubKeyTreeSafe(fullPath);
                        CleanupEmptyShellParents(subKey);
                    }
                    else
                    {
                        using var key = Registry.CurrentUser.CreateSubKey(fullPath, writable: true);
                        if (key != null)
                        {
                            if (entry.DefaultValue != null)
                                key.SetValue(null, entry.DefaultValue, RegistryValueKind.String);
                            else
                                key.DeleteValue(string.Empty, throwOnMissingValue: false);

                            if (entry.DelegateExecuteExisted)
                                key.SetValue("DelegateExecute", entry.DelegateExecuteValue ?? string.Empty, RegistryValueKind.String);
                            else
                                key.DeleteValue("DelegateExecute", throwOnMissingValue: false);
                        }
                    }
                }
                else
                {
                    // No backup file found: only remove entries that point to us.
                    using var key = Registry.CurrentUser.OpenSubKey(fullPath, writable: false);
                    if (IsOurCommand(key?.GetValue(null) as string))
                    {
                        DeleteSubKeyTreeSafe(fullPath);
                        CleanupEmptyShellParents(subKey);
                    }
                }
            }

            DeleteSubKeyTreeSafe($@"{_classesSubKeyRoot}\CLSID\{WindowsDelegateExecuteServer.ClsidString}");
            if (_enableWinEHook)
                SetBackgroundAutoStart(enabled: false);

            if (File.Exists(_backupFilePath))
                File.Delete(_backupFilePath);

            DefaultStateChanged?.Invoke(false);
            return (true, "已无损恢复系统默认文件管理器与 Win+E 快捷键。");
        }
        catch (Exception ex)
        {
            return (false, $"恢复默认文件管理器失败：{ex.Message}");
        }
    }

    public void SyncRuntimeHook()
    {
        // Clean up any legacy --background auto-start entry from older builds.
        if (_enableWinEHook)
            SetBackgroundAutoStart(enabled: false);

        if (IsDefaultFolderHandler())
            StartRuntimeHooksIfNeeded();
        else
            StopWinEHook();
    }

    /// <summary>
    /// Detects Windows virtual shell CLSIDs (e.g. ::{20D04FE0-...}, shell:ControlPanelFolder)
    /// that cannot be browsed as local filesystem paths and forwards them to explorer.exe.
    /// Returns true if forwarded and caller should exit immediately.
    /// </summary>
    public static bool TryForwardVirtualShellArgument(string[] args)
    {
        if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]))
            return false;

        var arg = args[0].Trim();
        if (!IsVirtualShellTarget(arg))
            return false;

        try
        {
            var psi = new ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = true
            };
            psi.ArgumentList.Add(arg);
            Process.Start(psi);
        }
        catch { }
        return true;
    }

    private static readonly HashSet<string> HomeShellClsids = new(StringComparer.OrdinalIgnoreCase)
    {
        "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", // This PC (此电脑)
        "::{F874310E-B6B7-47DC-BC84-B9E6B38F5903}", // Home (主页)
        "::{679F85CB-0220-4080-B29B-5540CC05AAB6}"  // Quick Access (快速访问)
    };

    internal static bool IsHomeShellTarget(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim().Trim('"');
        if (HomeShellClsids.Contains(trimmed))
            return true;

        return trimmed.Equals("shell:MyComputerFolder", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("shell:HomeFolder", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsVirtualShellTarget(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim().Trim('"');
        if (IsHomeShellTarget(trimmed))
            return false;

        return trimmed.StartsWith("::{", StringComparison.Ordinal)
            || trimmed.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("search-ms:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase);
    }

    private void StartRuntimeHooksIfNeeded()
    {
        if (!_enableWinEHook)
            return;

        if (_winEHook?.IsActive != true)
        {
            _winEHook = new WindowsWinEHook(OnWinEPressed);
            _winEHook.Install();
        }

        if (_delegateExecuteServer?.IsRegistered != true)
        {
            _delegateExecuteServer = new WindowsDelegateExecuteServer(OnDelegateExecuteInvoked);
            _delegateExecuteServer.Register();
        }
    }

    private void StopWinEHook()
    {
        _winEHook?.Dispose();
        _winEHook = null;
        _delegateExecuteServer?.Dispose();
        _delegateExecuteServer = null;
    }

    private static void OnDelegateExecuteInvoked(IReadOnlyList<string> paths, string? directory)
    {
        var args = WindowsDelegateExecuteServer.BuildLaunchArgs(paths, directory);
        if (args.Length == 1 && IsVirtualShellTarget(args[0]))
        {
            TryForwardVirtualShellArgument(args);
            return;
        }
        App.HandleWindowsLaunchArgs(args);
    }

    private void SetBackgroundAutoStart(bool enabled)
    {
        try
        {
            using var runKey = Registry.CurrentUser.CreateSubKey(RunSubKeyPath, writable: true);
            if (runKey == null) return;
            if (enabled)
                runKey.SetValue(RunValueName, $"\"{_executablePath}\" {BackgroundCliArgument}", RegistryValueKind.String);
            else
                runKey.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch { }
    }

    private static void OnWinEPressed()
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                var window = App.ShowMainWindow();
                if (window.TryGetPlatformHandle() is { Handle: var hwnd } && hwnd != IntPtr.Zero)
                    WindowsWinEHook.BringWindowToFront(hwnd);
            }
            catch { }
        });
    }

    private bool IsOurCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command) || string.IsNullOrWhiteSpace(_executablePath))
            return false;

        return command.Contains(_executablePath, StringComparison.OrdinalIgnoreCase);
    }

    private void EnsureBackupSaved()
    {
        if (File.Exists(_backupFilePath))
            return;

        var backup = new DefaultFmBackup();
        foreach (var subKey in TargetSubKeys)
        {
            var fullPath = $@"{_classesSubKeyRoot}\{subKey}";
            using var key = Registry.CurrentUser.OpenSubKey(fullPath, writable: false);
            if (key == null)
            {
                backup.Entries[subKey] = new BackupEntry { KeyExisted = false };
            }
            else
            {
                var existingCmd = key.GetValue(null) as string;
                var delegateVal = key.GetValue("DelegateExecute");
                backup.Entries[subKey] = new BackupEntry
                {
                    KeyExisted = true,
                    DefaultValue = existingCmd,
                    DelegateExecuteExisted = delegateVal != null,
                    DelegateExecuteValue = delegateVal as string
                };
            }
        }

        var dir = Path.GetDirectoryName(_backupFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(backup, DefaultFmBackupJsonContext.Default.DefaultFmBackup);
        File.WriteAllText(_backupFilePath, json);
    }

    private DefaultFmBackup? LoadBackup()
    {
        try
        {
            if (!File.Exists(_backupFilePath))
                return null;
            var json = File.ReadAllText(_backupFilePath);
            return JsonSerializer.Deserialize(json, DefaultFmBackupJsonContext.Default.DefaultFmBackup);
        }
        catch
        {
            return null;
        }
    }

    private static void DeleteSubKeyTreeSafe(string subKeyPath)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(subKeyPath, throwOnMissingSubKey: false);
        }
        catch { }
    }

    private void CleanupEmptyShellParents(string subKey)
    {
        // subKey is e.g. "Folder\shell\open\command" -> clean up empty "open" and "shell" if we created them.
        var parts = subKey.Split('\\');
        for (var len = parts.Length - 1; len >= 2; len--)
        {
            var parentPath = $@"{_classesSubKeyRoot}\{string.Join('\\', parts[..len])}";
            try
            {
                using var parent = Registry.CurrentUser.OpenSubKey(parentPath, writable: false);
                if (parent != null && parent.SubKeyCount == 0 && parent.ValueCount == 0)
                    Registry.CurrentUser.DeleteSubKey(parentPath, throwOnMissingSubKey: false);
                else
                    break;
            }
            catch { break; }
        }
    }

    public void Dispose() => StopWinEHook();
}

internal sealed class DefaultFmBackup
{
    public Dictionary<string, BackupEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class BackupEntry
{
    public bool KeyExisted { get; set; }
    public string? DefaultValue { get; set; }
    public bool DelegateExecuteExisted { get; set; }
    public string? DelegateExecuteValue { get; set; }
}

[JsonSerializable(typeof(DefaultFmBackup))]
internal sealed partial class DefaultFmBackupJsonContext : JsonSerializerContext;
