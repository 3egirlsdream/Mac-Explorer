using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Avalonia;
using Avalonia.Headless.XUnit;
using MacExplorer.Controls;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.Tests;

public sealed class StartupOptimizationTests
{
    [Fact]
    public async Task LocalSendHttpsServer_SupportsChunkedAnd100ContinueAndBodyLimits()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=LocalSendTest", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var loadedCert = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12, ""), "");

        byte[]? receivedUpload = null;
        string? receivedQuery = null;

        await using var server = new LocalSendHttpsServer(0, loadedCert, async ctx =>
        {
            if (ctx.Method == "POST" && ctx.Path == "/chunked")
            {
                receivedQuery = ctx.GetQuery("token");
                ctx.SetMaxRequestBodySize(null);
                using var ms = new MemoryStream();
                await ctx.Body.CopyToAsync(ms, ctx.RequestAborted);
                receivedUpload = ms.ToArray();
                return LocalSendHttpResult.Ok();
            }
            if (ctx.Method == "POST" && ctx.Path == "/limited")
            {
                ctx.SetMaxRequestBodySize(16);
                using var ms = new MemoryStream();
                await ctx.Body.CopyToAsync(ms, ctx.RequestAborted);
                return LocalSendHttpResult.Ok();
            }
            return LocalSendHttpResult.Status(404);
        });
        server.Start();
        Assert.True(server.Port > 0);

        using var handler = new SocketsHttpHandler { UseProxy = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        using var client = new HttpClient(handler);

        // 1) Chunked upload + Expect: 100-continue + URL-encoded query parameter
        var payload = Encoding.UTF8.GetBytes(new string('A', 200_000));
        using var chunkedReq = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{server.Port}/chunked?token=abc%2B123")
        {
            Content = new StreamContent(new MemoryStream(payload))
        };
        chunkedReq.Headers.TransferEncodingChunked = true;
        chunkedReq.Headers.ExpectContinue = true;
        using var chunkedResp = await client.SendAsync(chunkedReq);
        Assert.Equal(HttpStatusCode.OK, chunkedResp.StatusCode);
        Assert.Equal("abc+123", receivedQuery);
        Assert.Equal(payload, receivedUpload);

        // 2) Body limit rejection (fixed Content-Length > 16)
        using var tooBig = await client.PostAsync($"https://127.0.0.1:{server.Port}/limited",
            new ByteArrayContent(new byte[64]));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooBig.StatusCode);
    }

    [AvaloniaFact]
    public void DeferredSingleInstanceStyles_AttachLocallyWithoutMutatingApplicationStyles()
    {
        var app = Application.Current;
        Assert.NotNull(app);
        var beforeCount = app!.Styles.Count;

        var copilot = new Views.CopilotPanelView();
        var verticalTabBar = new VerticalTabBar();
        var editor = new Views.MarkdownEditorView();

        Assert.Contains(copilot.Styles, s => s is Assets.CopilotButtonStyles);
        Assert.Contains(verticalTabBar.Styles, s => s is Assets.VerticalTabBarButtonStyles);
        Assert.Contains(editor.Styles, s => s is Assets.MarkdownEditorButtonStyles);
        Assert.Equal(beforeCount, app.Styles.Count);
    }

    [Fact]
    public void SqliteSchema_AndLazyServices_InitializeAndDisposeCleanlyWhenUnused()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "fkfinder-startup-opt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "index.db");
            var factory = new DatabaseConnectionFactory(dbPath);
            SqliteSchema.EnsureInitialized(factory);
            // Second call hits the read-only up-to-date fast path.
            SqliteSchema.EnsureInitialized(factory);

            // Unused lazy services dispose cleanly without ever opening connections.
            using (var tags = new FileTagService(factory)) { }
            using (var pinned = new PinnedFolderService(factory)) { }
            using (var remote = new RemoteConnectionService(
                Path.Combine(tempDir, "remote-servers.json"),
                new DatabaseCredentialStore("test.sftp", dbPath)))
            {
                Assert.Empty(remote.GetSavedServers());
                Assert.Null(remote.CredentialLoadError);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SortFilterViewModel_LazyFilterDate_StillFiltersByModifiedDate()
    {
        var vm = new SortFilterViewModel();
        var todayFile = new FileSystemEntry
        {
            Name = "today.txt",
            FullPath = "/tmp/today.txt",
            LastModified = DateTime.Now
        };
        var oldFile = new FileSystemEntry
        {
            Name = "old.txt",
            FullPath = "/tmp/old.txt",
            LastModified = DateTime.Now.AddYears(-2)
        };
        vm.SetRawEntries([todayFile, oldFile]);

        // Pass without column filters
        System.Collections.ObjectModel.ObservableCollection<FileSystemEntry>? result = null;
        vm.ApplySortAndGroup(entries => result = entries);
        Assert.Equal(2, result!.Count);

        // Pass with Modified = 今天 column filter lazily populates DateTime.Today
        vm.ColumnFilters = FileListFilterState.Empty.Set(SortField.Modified, "今天", true);
        vm.ApplySortAndGroup(entries => result = entries);
        Assert.Single(result!);
        Assert.Equal("today.txt", result![0].Name);
    }
}
