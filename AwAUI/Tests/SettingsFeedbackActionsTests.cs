using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class SettingsFeedbackActionsTests
{
    private static IssueReportDocument Report(string body, bool truncated = false) => new(
        body, IssueReportService.GitHubNewIssueBaseUrl + "?body=synthetic", truncated,
        "/synthetic/logs", "/synthetic/logs/primary.log");

    private sealed class Fixture
    {
        internal IssueReportDocument? Current = Report("redacted first");
        internal bool ClipboardSuccess = true;
        internal bool LaunchSuccess = true;
        internal bool ThrowOnCopy;
        internal string? SavePath = "/synthetic/selected.txt";
        internal int Builds;
        internal List<string> Events { get; } = [];
        internal FeedbackActions Actions => new(
            () => { Builds++; return Current; },
            text =>
            {
                Events.Add("copy:" + text);
                if (ThrowOnCopy) throw new InvalidOperationException();
                return Task.FromResult(ClipboardSuccess);
            },
            text =>
            {
                Events.Add("choose");
                if (SavePath == null) return Task.FromResult(false);
                Events.Add("write:" + SavePath + ":" + text);
                return Task.FromResult(true);
            },
            uri => { Events.Add("launch:" + uri.AbsoluteUri); return Task.FromResult(LaunchSuccess); },
            (path, isFile) => { Events.Add("reveal:" + path + ":" + isFile); return Task.CompletedTask; },
            (key, success) => Events.Add("toast:" + key + ":" + success));
    }

    [Fact]
    public async Task CopyRebuildsAndOnlyReportsSuccessAfterVerifiedWrite()
    {
        var f = new Fixture();
        var actions = f.Actions;
        f.Current = Report("redacted latest");
        await actions.CopyAsync();
        Assert.Equal(1, f.Builds);
        Assert.Equal(["copy:redacted latest", "toast:settings.feedback.copied:True"], f.Events);

        f.Events.Clear();
        f.ClipboardSuccess = false;
        await actions.CopyAsync();
        Assert.Equal(2, f.Builds);
        Assert.Equal(["copy:redacted latest", "toast:settings.feedback.copy_failed:False"], f.Events);
        f.Events.Clear(); f.ThrowOnCopy = true;
        await actions.CopyAsync();
        Assert.Equal(["copy:redacted latest", "toast:settings.feedback.copy_failed:False"], f.Events);
    }

    [Fact]
    public async Task SaveUsesChooserAndNeverWritesOnCancellation()
    {
        var f = new Fixture { SavePath = null };
        var actions = f.Actions;
        await actions.SaveAsync();
        Assert.Equal(["choose"], f.Events);
        f.Events.Clear();
        f.SavePath = "/synthetic/selected.md";
        f.Current = Report("redacted current");
        await actions.SaveAsync();
        Assert.Equal(2, f.Builds);
        Assert.Equal(["choose", "write:/synthetic/selected.md:redacted current", "toast:settings.feedback.saved:True"], f.Events);
    }

    [Fact]
    public async Task TruncatedIssueCopiesFullTextBeforeOpeningShortUrl()
    {
        var f = new Fixture { Current = Report("full redacted report", truncated: true) };
        await f.Actions.SubmitAsync();
        Assert.Equal(1, f.Builds);
        Assert.Equal([
            "copy:full redacted report",
            "launch:" + f.Current.GitHubIssueUrl,
            "toast:settings.feedback.truncated_copied:True"
        ], f.Events);

        f.Events.Clear();
        f.ClipboardSuccess = false;
        await f.Actions.SubmitAsync();
        Assert.Equal(["copy:full redacted report", "toast:settings.feedback.copy_failed:False"], f.Events);
    }

    [Fact]
    public async Task ShortIssueDoesNotCopyAndLaunchFailureIsNotSuccess()
    {
        var f = new Fixture { LaunchSuccess = false };
        await f.Actions.SubmitAsync();
        Assert.Equal(["launch:" + f.Current!.GitHubIssueUrl, "toast:settings.feedback.open_failed:False"], f.Events);
    }

    [Fact]
    public async Task FailedRefreshNeverCopiesWritesOrLaunchesStaleMaterial()
    {
        var f = new Fixture { Current = null };
        var actions = f.Actions;
        await actions.CopyAsync();
        await actions.SaveAsync();
        await actions.SubmitAsync();
        Assert.Equal(3, f.Builds);
        Assert.Equal([
            "toast:settings.feedback.copy_failed:False",
            "toast:toast.error:False",
            "toast:settings.feedback.open_failed:False"
        ], f.Events);
    }

    [Fact]
    public async Task RevealTargetsExactPrimaryLogAndOnlyFallsBackToDirectoryWhenAbsent()
    {
        var f = new Fixture();
        var actions = f.Actions;
        await actions.RevealAsync("/synthetic/logs", "/synthetic/logs/primary.log");
        await actions.RevealAsync("/synthetic/logs", null);
        Assert.Equal(["reveal:/synthetic/logs/primary.log:True", "reveal:/synthetic/logs:False"], f.Events);
        Assert.Equal(0, f.Builds);
    }
}
