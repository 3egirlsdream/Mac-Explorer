using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;

namespace MacExplorer.Platforms.Windows.Services;

public sealed class WindowsApplicationLauncherService : IApplicationLauncherService
{
    public Task OpenFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return Task.CompletedTask;

        return Task.Run(() =>
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        });
    }

    public Task OpenFileWithAppAsync(string filePath, string bundleIdentifier)
        => OpenFilesWithAppAsync([filePath], bundleIdentifier);

    public Task OpenFilesWithAppAsync(IReadOnlyList<string> filePaths, string bundleIdentifier)
    {
        var validPaths = filePaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        if (validPaths.Length == 0)
            return Task.CompletedTask;

        if (string.IsNullOrWhiteSpace(bundleIdentifier))
            return Task.WhenAll(validPaths.Select(OpenFileAsync));

        return Task.Run(() =>
        {
            var resolvedExe = WindowsContextMenuService.ResolveExecutablePath(bundleIdentifier);
            if (resolvedExe != null)
            {
                var start = new ProcessStartInfo(resolvedExe) { UseShellExecute = false };
                foreach (var path in validPaths)
                    start.ArgumentList.Add(path);
                Process.Start(start);
                return;
            }

            // Fallback: ShellExecute default association
            foreach (var path in validPaths)
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        });
    }

    public Task OpenInTerminalAsync(string directoryPath)
    {
        var workingDir = Directory.Exists(directoryPath)
            ? directoryPath
            : Path.GetDirectoryName(directoryPath) ?? RuntimePaths.HomeDirectory;

        return Task.Run(() =>
        {
            try
            {
                var wt = new ProcessStartInfo("wt.exe")
                {
                    UseShellExecute = true,
                    WorkingDirectory = workingDir
                };
                wt.ArgumentList.Add("-d");
                wt.ArgumentList.Add(workingDir);
                Process.Start(wt);
            }
            catch
            {
                Process.Start(new ProcessStartInfo("powershell.exe")
                {
                    UseShellExecute = true,
                    WorkingDirectory = workingDir
                });
            }
        });
    }

    public Task OpenInEditorAsync(string path, string cliName, string bundleId)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Task.CompletedTask;

        return Task.Run(() =>
        {
            var resolved = WindowsContextMenuService.ResolveExecutablePath(bundleId)
                ?? WindowsContextMenuService.ResolveExecutablePath(cliName);
            if (resolved != null)
            {
                try
                {
                    var psi = new ProcessStartInfo(resolved) { UseShellExecute = false };
                    psi.ArgumentList.Add(path);
                    Process.Start(psi);
                    return;
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(cliName))
            {
                try
                {
                    var psi = new ProcessStartInfo(cliName) { UseShellExecute = true };
                    psi.ArgumentList.Add(path);
                    Process.Start(psi);
                    return;
                }
                catch { }
            }

            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        });
    }

    public async Task RevealInFinderAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        if (await App.RevealPathInMainWindowAsync(path).ConfigureAwait(false))
            return;

        await Task.Run(() =>
        {
            var psi = new ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = true,
                Arguments = File.Exists(path) || Directory.Exists(path)
                    ? $"/select,\"{path}\""
                    : $"\"{Path.GetDirectoryName(path) ?? path}\""
            };
            Process.Start(psi);
        }).ConfigureAwait(false);
    }

    public Task ShowPropertiesAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Task.CompletedTask;

        return Task.Run(() => WindowsShellNative.ShowPropertiesDialog(path));
    }
}
