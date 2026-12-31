using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class InfoPanelRowGeometryParityTests
{
    private const string SampleSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    [Fact]
    public void Stylesheet_DefinesParityRowHeightsAndFirstRowOffset()
    {
        var css = InfoPanelView.StylesheetCss;

        var baseRowRule = ExtractCssBlock(css, ".info-field-row");
        Assert.Contains("min-height: 28px;", baseRowRule, StringComparison.Ordinal);
        Assert.DoesNotContain("min-height: 27px;", baseRowRule, StringComparison.Ordinal);
        Assert.Contains("padding: 5px 0;", baseRowRule, StringComparison.Ordinal);
        Assert.Contains("border-bottom: 1px solid var(--workspace-divider);", baseRowRule, StringComparison.Ordinal);
        Assert.Contains("box-sizing: border-box;", baseRowRule, StringComparison.Ordinal);

        var firstRowRule = ExtractCssBlock(css, ".info-field-row.first-row");
        Assert.Contains("margin-top: 1px;", firstRowRule, StringComparison.Ordinal);

        var trailingRule = ExtractCssBlock(css, ".info-field-row.with-trailing");
        Assert.Contains("grid-template-columns: 72px minmax(0, 1fr) auto;", trailingRule, StringComparison.Ordinal);

        var hashRowRule = ExtractCssBlock(css, ".info-field-row.hash-row");
        Assert.Contains("padding: 5px 0;", hashRowRule, StringComparison.Ordinal);
        Assert.DoesNotContain("min-height: 39px;", hashRowRule, StringComparison.Ordinal);

        var readyHashRowRule = ExtractCssBlock(css, ".info-field-row.hash-row.hash-ready");
        Assert.Contains("min-height: 39px;", readyHashRowRule, StringComparison.Ordinal);

        var copyBtnRule = ExtractCssBlock(css, ".info-hash-copy");
        Assert.Contains("width: 28px;", copyBtnRule, StringComparison.Ordinal);
        Assert.Contains("height: 28px;", copyBtnRule, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConventionalMetadataRows_MarkOnlyFirstRowWithTopOffset_AndKeepStandardRowClasses()
    {
        var entry = CreateLocalTextEntry("parity-doc.txt", 1024);
        var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new InfoPanelView(entry);
        view.ConfigureForTesting(
            uiPost: static action => action(),
            hashCalculator: (_, _, _) => Task.FromResult<string?>(SampleSha256),
            textSnippetLoader: (_, _) => Task.FromResult<string?>("sample text"),
            onInvalidated: () =>
            {
                if (view.IsHashReady)
                    readyTcs.TrySetResult(true);
            });

        view.MountForTesting();
        try
        {
            await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var tree = view.BuildForTesting();
            var rows = CollectFieldRows(tree);

            Assert.Equal(7, rows.Count);

            // First metadata row (Created) carries the +1px top offset; standard 28px row height.
            Assert.True(HasClass(rows[0], "info-field-row"));
            Assert.True(HasClass(rows[0], "first-row"));
            Assert.False(HasClass(rows[0], "hash-row"));
            Assert.False(HasClass(rows[0], "hash-ready"));

            // Remaining 5 conventional metadata rows stay standard 28px rows without first-row or hash-ready.
            for (var i = 1; i < 6; i++)
            {
                Assert.True(HasClass(rows[i], "info-field-row"));
                Assert.False(HasClass(rows[i], "first-row"));
                Assert.False(HasClass(rows[i], "hash-row"));
                Assert.False(HasClass(rows[i], "hash-ready"));
            }

            // Path row preserves full path tooltip.
            var pathValue = Assert.IsType<Span>(rows[2].Children[1]);
            Assert.Equal(entry.FullPath, pathValue.Attributes["title"]);

            // 7th row is the Ready SHA-256 row with explicit 39px hash-ready class and copy button.
            var hashRow = rows[6];
            Assert.True(HasClass(hashRow, "info-field-row"));
            Assert.True(HasClass(hashRow, "with-trailing"));
            Assert.True(HasClass(hashRow, "hash-row"));
            Assert.True(HasClass(hashRow, "hash-ready"));
            Assert.False(HasClass(hashRow, "first-row"));
            Assert.Contains(hashRow.Children.OfType<Div>(), child => HasClass(child, "info-hash-copy"));
        }
        finally
        {
            view.UnmountForTesting();
        }
    }

    [Fact]
    public async Task HashRow_ReadyState_UsesReadyClass_PreservesHashTextAndCopyCallback()
    {
        var entry = CreateLocalTextEntry("ready-hash.txt", 512);
        var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var copiedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new InfoPanelView(entry);
        view.ConfigureForTesting(
            uiPost: static action => action(),
            hashCalculator: (_, _, _) => Task.FromResult<string?>(SampleSha256),
            textSnippetLoader: (_, _) => Task.FromResult<string?>("ready"),
            copyText: text =>
            {
                copiedTcs.TrySetResult(text);
                return Task.CompletedTask;
            },
            onInvalidated: () =>
            {
                if (view.IsHashReady)
                    readyTcs.TrySetResult(true);
            });

        view.MountForTesting();
        try
        {
            await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(view.IsHashReady);
            Assert.Equal(SampleSha256, view.CurrentSha256);

            var row = view.BuildHashRowForTesting();
            Assert.True(HasClass(row, "info-field-row"));
            Assert.True(HasClass(row, "with-trailing"));
            Assert.True(HasClass(row, "hash-row"));
            Assert.True(HasClass(row, "hash-ready"));

            var valueSpan = Assert.IsType<Span>(row.Children[1]);
            Assert.Equal("info-field-value info-hash-value", valueSpan.Class.Text);
            Assert.Equal(SampleSha256, valueSpan.Attributes["title"]);

            var copyButton = Assert.Single(row.Children.OfType<Div>(), child => HasClass(child, "info-hash-copy"));
            Assert.True(HasClass(copyButton, "info-panel-icon"));
            Assert.NotNull(copyButton.OnClick);

            copyButton.OnClick!.Invoke(null!);
            var copied = await copiedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(SampleSha256, copied);
        }
        finally
        {
            view.UnmountForTesting();
        }
    }

    [Fact]
    public async Task HashRow_LoadingAndTransitionToReady_EnlargesOnlyWhenCopyButtonIsPresent()
    {
        var entry = CreateLocalTextEntry("loading-hash.txt", 512);
        var pendingHash = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new InfoPanelView(entry);
        view.ConfigureForTesting(
            uiPost: static action => action(),
            hashCalculator: (_, _, _) => pendingHash.Task,
            textSnippetLoader: (_, _) => Task.FromResult<string?>("loading"),
            onInvalidated: () =>
            {
                if (view.IsHashReady)
                    readyTcs.TrySetResult(true);
            });

        view.MountForTesting();
        try
        {
            Assert.True(view.IsHashComputing);

            var loadingRow = view.BuildHashRowForTesting();
            Assert.True(HasClass(loadingRow, "info-field-row"));
            Assert.True(HasClass(loadingRow, "with-trailing"));
            Assert.True(HasClass(loadingRow, "hash-row"));
            Assert.False(HasClass(loadingRow, "hash-ready"));
            Assert.DoesNotContain(loadingRow.Children.OfType<Div>(), child => HasClass(child, "info-hash-copy"));
            Assert.Contains(loadingRow.Children.OfType<Div>(), child => HasClass(child, "info-hash-btn"));

            pendingHash.TrySetResult(SampleSha256);
            await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var readyRow = view.BuildHashRowForTesting();
            Assert.True(HasClass(readyRow, "hash-ready"));
            Assert.Contains(readyRow.Children.OfType<Div>(), child => HasClass(child, "info-hash-copy"));
        }
        finally
        {
            pendingHash.TrySetCanceled();
            view.UnmountForTesting();
        }
    }

    [Fact]
    public async Task HashRow_FailureCancelledOnDemandAndDirectory_DoNotEnlargeToReadyHeight()
    {
        // 1. Failure state
        var failingEntry = CreateLocalTextEntry("failed-hash.txt", 256);
        var failedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedView = new InfoPanelView(failingEntry);
        failedView.ConfigureForTesting(
            uiPost: static action => action(),
            hashCalculator: (_, _, _) => Task.FromException<string?>(new IOException("read failed")),
            textSnippetLoader: (_, _) => Task.FromResult<string?>("failed"),
            onInvalidated: () =>
            {
                if (failedView.IsHashFailed)
                    failedTcs.TrySetResult(true);
            });

        failedView.MountForTesting();
        try
        {
            await failedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(failedView.IsHashFailed);

            var failedRow = failedView.BuildHashRowForTesting();
            Assert.True(HasClass(failedRow, "info-field-row"));
            Assert.True(HasClass(failedRow, "hash-row"));
            Assert.False(HasClass(failedRow, "hash-ready"));
            Assert.DoesNotContain(failedRow.Children.OfType<Div>(), child => HasClass(child, "info-hash-copy"));

            var statusSpan = Assert.IsType<Span>(failedRow.Children[1]);
            Assert.Equal("info-field-value hash-status", statusSpan.Class.Text);
            Assert.Equal("read failed", statusSpan.Attributes["title"]);
        }
        finally
        {
            failedView.UnmountForTesting();
        }

        // 2. Cancelled state (via cancel button click while computing)
        var pendingHash = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelView = new InfoPanelView(CreateLocalTextEntry("cancel-hash.txt", 256));
        cancelView.ConfigureForTesting(
            uiPost: static action => action(),
            hashCalculator: (_, _, _) => pendingHash.Task,
            textSnippetLoader: (_, _) => Task.FromResult<string?>("cancel"));

        cancelView.MountForTesting();
        try
        {
            Assert.True(cancelView.IsHashComputing);
            var loadingRow = cancelView.BuildHashRowForTesting();
            var cancelBtn = Assert.Single(loadingRow.Children.OfType<Div>(), child => HasClass(child, "info-hash-btn"));
            cancelBtn.OnClick!.Invoke(null!);

            Assert.True(cancelView.IsHashCancelled);
            var cancelledRow = cancelView.BuildHashRowForTesting();
            Assert.False(HasClass(cancelledRow, "hash-ready"));
            Assert.DoesNotContain(cancelledRow.Children.OfType<Div>(), child => HasClass(child, "info-hash-copy"));
        }
        finally
        {
            pendingHash.TrySetCanceled();
            cancelView.UnmountForTesting();
        }

        // 3. On-demand state (file larger than automatic hash limit)
        var largeView = new InfoPanelView(CreateLocalTextEntry("large-hash.txt", FileHashCalculator.AutomaticByteLimit + 1));
        largeView.ConfigureForTesting(
            uiPost: static action => action(),
            textSnippetLoader: (_, _) => Task.FromResult<string?>("large"));

        largeView.MountForTesting();
        try
        {
            Assert.True(largeView.IsHashOnDemand);
            var onDemandRow = largeView.BuildHashRowForTesting();
            Assert.True(HasClass(onDemandRow, "hash-row"));
            Assert.False(HasClass(onDemandRow, "hash-ready"));
            Assert.DoesNotContain(onDemandRow.Children.OfType<Div>(), child => HasClass(child, "info-hash-copy"));
        }
        finally
        {
            largeView.UnmountForTesting();
        }

        // 4. Directory / non-hashable entry keeps plain 28px row without trailing action
        var dirEntry = new FileSystemEntry
        {
            Name = "Docs",
            FullPath = Path.Combine(Path.GetTempPath(), "awaui-info-panel-row-parity-dir"),
            IsDirectory = true
        };
        var dirView = new InfoPanelView(dirEntry);
        dirView.ConfigureForTesting(uiPost: static action => action());
        dirView.MountForTesting();
        try
        {
            var dirHashRow = dirView.BuildHashRowForTesting();
            Assert.Equal("info-field-row", dirHashRow.Class.Text);
            Assert.False(HasClass(dirHashRow, "hash-row"));
            Assert.False(HasClass(dirHashRow, "hash-ready"));
            Assert.Equal(2, dirHashRow.Children.Count);
        }
        finally
        {
            dirView.UnmountForTesting();
        }
    }

    private static FileSystemEntry CreateLocalTextEntry(string name, long size) => new()
    {
        Name = name,
        FullPath = Path.Combine(Path.GetTempPath(), $"awaui-info-panel-parity-{name}"),
        Extension = ".txt",
        Size = size,
        IsDirectory = false,
        Created = new DateTime(2026, 1, 2, 10, 20, 0, DateTimeKind.Local),
        LastModified = new DateTime(2026, 1, 3, 11, 30, 0, DateTimeKind.Local)
    };

    private static List<Div> CollectFieldRows(Node root)
    {
        var all = new List<Div>();
        CollectDivs(root, all);
        return all.Where(div => HasClass(div, "info-field-row")).ToList();
    }

    private static void CollectDivs(Node? node, List<Div> results)
    {
        if (node is Div div)
        {
            results.Add(div);
            foreach (var child in div.Children)
                CollectDivs(child, results);
        }
        else if (node is AwBackdropGlassSurface glass)
        {
            CollectDivs(glass.Child, results);
        }
    }

    private static bool HasClass(Div div, string className)
        => !string.IsNullOrWhiteSpace(div.Class.Text)
           && div.Class.Text
               .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .Contains(className, StringComparer.Ordinal);

    private static string ExtractCssBlock(string css, string selector)
    {
        var pattern = $@"(?m)^{Regex.Escape(selector)}\s*\{{(?<body>[^}}]*)\}}";
        var match = Regex.Match(css, pattern);
        Assert.True(match.Success, $"Expected CSS selector '{selector}' in InfoPanelView.StylesheetCss.");
        return match.Groups["body"].Value;
    }
}
