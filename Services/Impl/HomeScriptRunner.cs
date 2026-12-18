using System.Diagnostics;
using System.Text;
using MacExplorer.Models;

namespace MacExplorer.Services.Impl;

public sealed class HomeScriptRunner
{
    internal static string BuildTerminalScript(string path, HomeScriptCommand command)
    {
        DistributionChannel.RequireWebsite("运行终端脚本");
        path = HomeWorkspaceService.NormalizePath(path);
        command = command.Validate();
        if (!File.Exists(path)) throw new FileNotFoundException("脚本不存在或已被移动。", path);
        var parent = Path.GetDirectoryName(path)!;
        var directory = string.IsNullOrWhiteSpace(command.WorkingDirectory) ? parent : command.WorkingDirectory;
        if (directory == "~" || directory.StartsWith("~/", StringComparison.Ordinal) || directory.StartsWith("~\\", StringComparison.Ordinal))
            directory = RuntimePaths.HomeDirectory + directory[1..];
        directory = HomeWorkspaceService.NormalizePath(directory);
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException($"工作目录不存在：{directory}");

        if (OperatingSystem.IsWindows())
            return BuildWindowsTerminalScript(path, parent, directory, command);

        if (!File.Exists(command.Shell)) throw new FileNotFoundException("所选 Shell 不存在。", command.Shell);

        // Quote each value separately; only the user's command is interpreted by their chosen shell.
        // The terminal owns stdin/stdout and the process lifetime after Launch Services hands off the file.
        return $"""
            #!/bin/sh
            /bin/rm -f -- "$0"
            export SCRIPT={Quote(path)}
            export SCRIPT_DIR={Quote(parent)}
            export PATH="/opt/homebrew/bin:/usr/local/bin:$PATH"
            cd {Quote(directory)} || exit 1
            exec {Quote(command.Shell)} -c {Quote(command.Command)}

            """;
    }

    private static string BuildWindowsTerminalScript(string path, string parent, string directory, HomeScriptCommand command)
    {
        if (string.Equals(command.Shell, "cmd", StringComparison.OrdinalIgnoreCase))
        {
            return $"""
                @echo off
                chcp 65001 >nul
                set "SCRIPT={EscapeBatchValue(path)}"
                set "SCRIPT_DIR={EscapeBatchValue(parent)}"
                cd /d "{directory.Replace("\"", "\"\"")}" || exit /b 1
                {command.Command}
                set "EXIT_CODE=%ERRORLEVEL%"
                (goto) 2>nul & del /f /q "%~f0" & exit /b %EXIT_CODE%

                """;
        }

        return $$"""
            $ErrorActionPreference = 'Continue'
            $env:SCRIPT = {{QuotePowerShell(path)}}
            $env:SCRIPT_DIR = {{QuotePowerShell(parent)}}
            try {
                Set-Location -LiteralPath {{QuotePowerShell(directory)}}
                {{command.Command}}
            }
            finally {
                Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
            }

            """;
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private static string QuotePowerShell(string value) => "'" + value.Replace("'", "''") + "'";

    private static string EscapeBatchValue(string value) => value.Replace("%", "%%");

    internal static async Task<string> CreateCommandFileAsync(string path, HomeScriptCommand command, string launchDirectory)
    {
        var script = BuildTerminalScript(path, command);
        Directory.CreateDirectory(launchDirectory);
        var extension = OperatingSystem.IsWindows()
            ? (string.Equals(command.Shell, "cmd", StringComparison.OrdinalIgnoreCase) ? ".cmd" : ".ps1")
            : ".command";
        var launchPath = Path.Combine(launchDirectory, $"{AppBranding.DataDirectoryName}-{Guid.NewGuid():N}{extension}");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

            await using var stream = new FileStream(launchPath, options);
            var encoding = OperatingSystem.IsWindows() && extension == ".ps1"
                ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
                : new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            await stream.WriteAsync(encoding.GetBytes(script));
            return launchPath;
        }
        catch
        {
            File.Delete(launchPath);
            throw;
        }
    }

    internal static ProcessStartInfo BuildTerminalStartInfo(string launchPath, string? shell = null)
    {
        if (OperatingSystem.IsWindows())
            return BuildWindowsTerminalStartInfo(launchPath, shell);

        var start = new ProcessStartInfo("/usr/bin/open")
        {
            UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true
        };
        // Let Launch Services choose the user's default .command handler instead of forcing Terminal.app.
        start.ArgumentList.Add(launchPath);
        return start;
    }

    private static ProcessStartInfo BuildWindowsTerminalStartInfo(string launchPath, string? shell)
    {
        var isCmd = string.Equals(shell, "cmd", StringComparison.OrdinalIgnoreCase)
            || launchPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
        var shellExe = isCmd
            ? "cmd.exe"
            : (string.Equals(shell, "pwsh", StringComparison.OrdinalIgnoreCase) && FindExecutableOnPath("pwsh.exe") != null
                ? "pwsh.exe"
                : "powershell.exe");

        var wt = FindWindowsTerminal();
        if (wt != null)
        {
            var start = new ProcessStartInfo(wt)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("new-tab");
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(shellExe);
            if (isCmd)
            {
                start.ArgumentList.Add("/k");
                start.ArgumentList.Add(launchPath);
            }
            else
            {
                start.ArgumentList.Add("-NoExit");
                start.ArgumentList.Add("-ExecutionPolicy");
                start.ArgumentList.Add("Bypass");
                start.ArgumentList.Add("-File");
                start.ArgumentList.Add(launchPath);
            }
            return start;
        }

        var fallback = new ProcessStartInfo(shellExe)
        {
            UseShellExecute = true
        };
        if (isCmd)
        {
            fallback.ArgumentList.Add("/k");
            fallback.ArgumentList.Add(launchPath);
        }
        else
        {
            fallback.ArgumentList.Add("-NoExit");
            fallback.ArgumentList.Add("-ExecutionPolicy");
            fallback.ArgumentList.Add("Bypass");
            fallback.ArgumentList.Add("-File");
            fallback.ArgumentList.Add(launchPath);
        }
        return fallback;
    }

    private static string? FindWindowsTerminal()
    {
        var onPath = FindExecutableOnPath("wt.exe");
        if (onPath != null) return onPath;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            var candidate = Path.Combine(localAppData, "Microsoft", "WindowsApps", "wt.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string? FindExecutableOnPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (dir.Length == 0) continue;
            try
            {
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    public async Task RunAsync(string path, HomeScriptCommand command)
    {
        var launchPath = await CreateCommandFileAsync(path, command, RuntimePaths.TestRoot ?? Path.GetTempPath());
        try
        {
            var startInfo = BuildTerminalStartInfo(launchPath, command.Shell);
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("无法打开默认终端。");
            if (startInfo.RedirectStandardError)
            {
                var errorTask = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                var error = await errorTask;
                if (process.ExitCode != 0)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(error)
                        ? "无法在默认终端中执行命令。" : error.Trim());
            }
            // The terminal reads the file asynchronously; the wrapper removes itself when it starts.
        }
        catch
        {
            File.Delete(launchPath);
            throw;
        }
    }
}
