using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Git")]
public sealed class GitExecutableResolutionTests
{
    [Fact]
    public void MacGitCandidatesReadPathBeforePlatformFallbacks()
    {
        var candidates = GitStatusService.BuildGitCandidates(
            "/custom/bin:\"/quoted/bin\"::/usr/bin:/custom/bin",
            ':',
            "git",
            ["/opt/homebrew/bin", "/usr/local/bin", "/custom/bin"],
            (directory, executable) => $"{directory}/{executable}");

        Assert.Equal(
        [
            "/custom/bin/git",
            "/quoted/bin/git",
            "/usr/bin/git",
            "/opt/homebrew/bin/git",
            "/usr/local/bin/git"
        ], candidates);
    }

    [Fact]
    public void WindowsGitCandidatesReadPathBeforeInstallLocationsCaseInsensitively()
    {
        var candidates = GitStatusService.BuildGitCandidates(
            @"C:\Tools;""C:\Program Files\Git\cmd"";;c:\tools;C:\Custom",
            ';',
            "git.exe",
            [@"C:\Program Files\Git\cmd", @"D:\PortableGit"],
            (directory, executable) => $"{directory}\\{executable}");

        Assert.Equal(
        [
            @"C:\Tools\git.exe",
            @"C:\Program Files\Git\cmd\git.exe",
            @"C:\Custom\git.exe",
            @"D:\PortableGit\git.exe"
        ], candidates);
    }

    [Fact]
    public void UnusablePathGitFallsBackToTheNextCandidate()
    {
        var attempts = new List<string>();
        var candidates = new[] { "/first/git", "/second/git" };

        var selected = GitStatusService.FindAvailableGit(candidates, path =>
        {
            attempts.Add(path);
            return path == "/second/git" ? "git version 2.98.0" : null;
        });

        Assert.Equal(("/second/git", "2.98.0"), selected);
        Assert.Equal(candidates, attempts);
    }
}
