using System.Text.Json;
using MacExplorer.Controls.PluginUi;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Plugins.Capabilities;
using SkiaSharp;
using Xunit;

namespace MacExplorer.Tests;

public sealed class PluginSurfaceAndCliTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "macexplorer-a2ui-tests-" + Guid.NewGuid().ToString("N"));
    private CancellationToken Token => TestContext.Current.CancellationToken;

    private static string RepoRoot
    {
        get
        {
            var dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "MacExplorer.csproj")))
                    return dir;
                dir = Path.GetDirectoryName(dir);
            }
            return Directory.GetCurrentDirectory();
        }
    }

    public PluginSurfaceAndCliTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    // ── 1. A2UI DataModel & AOT JSON Tests ──────────────────────────────────

    [Fact]
    public void DataModelNotifiesOnlyChangedKeysAndEvaluatesBindings()
    {
        var model = new PluginDataModel(new Dictionary<string, JsonElement>
        {
            ["mode"] = JsonSerializer.SerializeToElement("curtain", PluginJsonContext.Default.String),
            ["opacity"] = JsonSerializer.SerializeToElement(50.0, PluginJsonContext.Default.Double),
            ["zoom"] = JsonSerializer.SerializeToElement(100.0, PluginJsonContext.Default.Double)
        });

        int opacityHits = 0;
        int modeHits = 0;
        using var sub1 = model.Subscribe("opacity", _ => opacityHits++);
        using var sub2 = model.Subscribe("mode", _ => modeHits++);

        model.SetDouble("opacity", 75.0);
        Assert.Equal(1, opacityHits);
        Assert.Equal(0, modeHits);

        // Setting same value must be a no-op
        model.SetDouble("opacity", 75.0);
        Assert.Equal(1, opacityHits);

        Assert.Equal("75%", model.EvaluateString(new PluginUiBinding { Path = "opacity", Format = "{0:0}%" }));
        Assert.True(model.EvaluateBool(new PluginUiBinding
        {
            Path = "mode",
            EqualsValue = JsonSerializer.SerializeToElement("curtain", PluginJsonContext.Default.String)
        }));
        Assert.False(model.EvaluateBool(new PluginUiBinding
        {
            Path = "mode",
            EqualsValue = JsonSerializer.SerializeToElement("curtain", PluginJsonContext.Default.String),
            Negate = true
        }));

        // Composite AND binding (PluginUiBinding.All)
        model.SetBool("hasRepo", false);
        model.SetString("tab", "changes");
        var composite = new PluginUiBinding
        {
            All =
            [
                new PluginUiBinding { Path = "hasRepo" },
                new PluginUiBinding { Path = "tab", EqualsValue = JsonSerializer.SerializeToElement("changes", PluginJsonContext.Default.String) }
            ]
        };
        Assert.False(model.EvaluateBool(composite));
        model.SetBool("hasRepo", true);
        Assert.True(model.EvaluateBool(composite));
        model.SetString("tab", "history");
        Assert.False(model.EvaluateBool(composite));

        model.ApplyPatch(new Dictionary<string, JsonElement>
        {
            ["mode"] = JsonSerializer.SerializeToElement("overlay", PluginJsonContext.Default.String)
        }, removeKeys: ["zoom"]);
        Assert.Equal(1, modeHits);
        Assert.Null(model.Get("zoom"));
    }

    [Fact]
    public void SurfaceSchemaAndContributionsRoundTripViaAotJsonContext()
    {
        var manifest = new PluginManifest
        {
            Id = "com.test.svn",
            Name = "SVN",
            Version = "1.0.0",
            ApiVersion = 3,
            Runtime = "wasm-wasip1",
            Architecture = "wasm32",
            Entry = "svn.wasm",
            Permissions = [PluginPermissions.ProcessExec, PluginPermissions.WorkspacePick],
            AllowedCommands = ["svn"],
            Contributions = new PluginContributions
            {
                SidebarItems = [new PluginSidebarContribution { Id = "ws", Title = "SVN 工作区", Icon = "svn", SurfaceId = "workspace", BadgeAction = "sidebar_badge" }],
                FileDecorations = new PluginFileDecorationContribution { MarkerDirectories = [".svn"], Action = "decorate_directory", TtlSeconds = 5 },
                ContextMenus = [new PluginContextMenuContribution { Id = "menu", Title = "SVN", Scope = "both", RequiresMarkers = [".svn"] }]
            }
        };

        var json = JsonSerializer.Serialize(manifest, PluginJsonContext.Default.PluginManifest);
        var back = JsonSerializer.Deserialize(json, PluginJsonContext.Default.PluginManifest);
        Assert.NotNull(back);
        Assert.Equal(["svn"], back!.AllowedCommands);
        Assert.Single(back.Contributions!.SidebarItems);
        Assert.Equal(".svn", Assert.Single(back.Contributions.FileDecorations!.MarkerDirectories));
        Assert.Single(back.Contributions.ContextMenus);

        var schema = new PluginSurfaceSchema { SendDataKeys = ["opacity"], DataModel = new() };
        var schemaJson = JsonSerializer.Serialize(schema, PluginJsonContext.Default.PluginSurfaceSchema);
        var schemaBack = JsonSerializer.Deserialize(schemaJson, PluginJsonContext.Default.PluginSurfaceSchema);
        Assert.Equal(["opacity"], schemaBack!.SendDataKeys);
    }

    [Fact]
    public void FileSystemEntryStatusBadgePrioritizesGitAndFallsBackToPluginBadge()
    {
        var entry = new FileSystemEntry { Name = "main.rs", FullPath = "/repo/main.rs" };
        Assert.False(entry.HasStatusBadge);

        entry.PluginBadgeText = "C";
        entry.PluginBadgeColor = "#FF5722";
        Assert.True(entry.HasStatusBadge);
        Assert.Equal("C", entry.StatusBadgeText);
        Assert.Equal("#FF5722", entry.StatusBadgeColor);

        // Git badge takes priority when both are set
        entry.GitStatus = GitFileStatus.Added;
        Assert.Equal("A", entry.StatusBadgeText);
        Assert.Equal("#4CAF50", entry.StatusBadgeColor);

        // Clearing Git restores plugin badge
        entry.GitStatus = GitFileStatus.None;
        Assert.True(entry.HasStatusBadge);
        Assert.Equal("C", entry.StatusBadgeText);
    }

    [Fact]
    public void VirtualPathPluginRouteBuildsAndParsesCleanly()
    {
        var route = VirtualPath.BuildPluginPath("com.macexplorer.svn-workspace", "workspace");
        Assert.True(VirtualPath.IsPluginPath(route));
        Assert.True(VirtualPath.TryParsePluginPath(route, out var pluginId, out var surfaceId));
        Assert.Equal("com.macexplorer.svn-workspace", pluginId);
        Assert.Equal("workspace", surfaceId);
    }

    // ── 2. Controlled CLI (process:exec) Security Boundary Tests ────────────

    [Fact]
    public async Task ProcessExecEnforcesWhitelistForbidsShellsAndBlocksUnauthorizedCwd()
    {
        var storage = new PluginStorageService(Path.Combine(_root, "cli.db"));
        var authorizedDir = Path.Combine(_root, "authorized");
        var forbiddenDir = Path.Combine(_root, "forbidden");
        Directory.CreateDirectory(authorizedDir);
        Directory.CreateDirectory(forbiddenDir);

        var manifest = new PluginManifest
        {
            Id = "com.test.cli",
            Name = "CLI Test",
            Permissions = [PluginPermissions.ProcessExec],
            AllowedCommands = ["echo"]
        };

        var cap = new PluginProcessCapability(
            manifest,
            storage,
            cwd => string.Equals(Path.GetFullPath(cwd), Path.GetFullPath(authorizedDir), StringComparison.Ordinal)
                ? authorizedDir : null);

        // 1. Forbidden shell interpreter is always blocked
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            cap.ExecuteAsync(JsonDocument.Parse("""{"executable":"sh","args":["-c","id"]}""").RootElement, Token));

        // 2. Undeclared command is blocked
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            cap.ExecuteAsync(JsonDocument.Parse("""{"executable":"ls","args":[]}""").RootElement, Token));

        // 3. Path separators in executable are blocked
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            cap.ExecuteAsync(JsonDocument.Parse("""{"executable":"/bin/echo","args":["hi"]}""").RootElement, Token));

        // 4. Unauthorized cwd is blocked
        var badCwdJson = JsonSerializer.Serialize(new Dictionary<string, JsonElement>
        {
            ["executable"] = JsonSerializer.SerializeToElement("echo", PluginJsonContext.Default.String),
            ["cwd"] = JsonSerializer.SerializeToElement(forbiddenDir, PluginJsonContext.Default.String),
            ["args"] = JsonSerializer.SerializeToElement(new[] { "hi" }, PluginJsonContext.Default.StringArray)
        }, PluginJsonContext.Default.DictionaryStringJsonElement);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            cap.ExecuteAsync(JsonDocument.Parse(badCwdJson).RootElement, Token));

        // 5. Shell metacharacters are passed literally via ArgumentList (no shell injection!)
        // Windows does not ship a standalone echo.exe (echo is a cmd.exe built-in).
        if (OperatingSystem.IsWindows())
            return;
        var markerFile = Path.Combine(authorizedDir, "pwned");
        var safePayload = JsonSerializer.Serialize(new Dictionary<string, JsonElement>
        {
            ["executable"] = JsonSerializer.SerializeToElement("echo", PluginJsonContext.Default.String),
            ["cwd"] = JsonSerializer.SerializeToElement(authorizedDir, PluginJsonContext.Default.String),
            ["args"] = JsonSerializer.SerializeToElement(new[] { $"; touch {markerFile}" }, PluginJsonContext.Default.StringArray)
        }, PluginJsonContext.Default.DictionaryStringJsonElement);

        var res = await cap.ExecuteAsync(JsonDocument.Parse(safePayload).RootElement, Token);
        Assert.False(res.GetProperty("notFound").GetBoolean());
        Assert.Equal(0, res.GetProperty("exitCode").GetInt32());
        Assert.Contains("; touch", res.GetProperty("stdout").GetString());
        Assert.False(File.Exists(markerFile));
    }

    [Fact]
    public async Task ProcessExecReturnsStructuredNotFoundForMissingBinary()
    {
        var storage = new PluginStorageService(Path.Combine(_root, "missing.db"));
        var manifest = new PluginManifest
        {
            Id = "com.test.missing",
            Name = "Missing Tool",
            Permissions = [PluginPermissions.ProcessExec],
            AllowedCommands = ["definitely-nonexistent-cli-xyz"]
        };
        var cap = new PluginProcessCapability(manifest, storage, _ => _root);
        var res = await cap.ExecuteAsync(
            JsonDocument.Parse("""{"executable":"definitely-nonexistent-cli-xyz","args":["--version"]}""").RootElement, Token);

        Assert.True(res.GetProperty("notFound").GetBoolean());
        Assert.Equal(-1, res.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public void ManifestValidationRejectsForbiddenShellInAllowedCommands()
    {
        var dir = Path.Combine(_root, "bad-plugin");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "bad.wasm"), [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), """
        {
          "id": "com.test.bad-shell",
          "name": "Bad Shell",
          "version": "1.0.0",
          "apiVersion": 3,
          "runtime": "wasm-wasip1",
          "architecture": "wasm32",
          "entry": "bad.wasm",
          "permissions": ["process:exec"],
          "allowedCommands": ["bash"],
          "commands": [{ "id": "run", "title": "Run", "match": { "target": "files", "anyFile": true } }]
        }
        """);

        Assert.Throws<InvalidDataException>(() => PluginPackage.ReadManifest(dir));
    }

    // ── 3. End-to-End Wasm Showcase Tests ───────────────────────────────────

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task ImageCompareWasmPluginOpensDialogSurfaceSwapsAndExportsRealPng()
    {
        var pkgPath = Path.Combine(RepoRoot, "Tests", "MacExplorer.Tests", "Fixtures", "Plugins", "com.macexplorer.image-compare.mexplug");
        Assert.SkipWhen(!File.Exists(pkgPath), $"ImageComparePlugin package not found at {pkgPath}");

        await using var manager = CreateIsolatedManager();
        await manager.InitializeAsync(Token);
        var installed = await manager.InstallAsync(pkgPath, "local", Token);
        Assert.Equal("com.macexplorer.image-compare", installed.Manifest.Id);

        var imgA = Path.Combine(_root, "before.png");
        var imgB = Path.Combine(_root, "after.png");
        WriteSolidPng(imgA, 320, 240, SKColors.Crimson);
        WriteSolidPng(imgB, 320, 240, SKColors.RoyalBlue);

        var files = new[] { new PluginFile(imgA), new PluginFile(imgB) };
        await using var session = await manager.StartAsync(installed.Manifest.Id, "compare", files, Token);
        var inv = new PluginInvocation("cmp-1", "compare", files, session.WorkDirectory);

        var prep = await session.PrepareAsync(inv, TimeSpan.FromSeconds(20), Token);
        Assert.NotNull(prep.Surface);
        Assert.Equal("dialog", prep.Surface!.Presentation);
        Assert.Equal("image-compare", prep.Surface.SurfaceId);
        Assert.NotNull(prep.Surface.Root);
        Assert.Equal("curtain", prep.Surface.DataModel!["mode"].GetString());

        // Swap A/B via surface_event -> incremental PatchData (no tree rebuild!)
        var swapUpdate = await session.InvokeSurfaceEventAsync(new PluginSurfaceEventRequest
        {
            Invocation = inv,
            SurfaceId = prep.Surface.SurfaceId,
            ActionId = "swap",
            DataModel = prep.Surface.DataModel
        }, null, TimeSpan.FromSeconds(15), Token);

        Assert.Null(swapUpdate.ReplaceRoot);
        Assert.NotNull(swapUpdate.PatchData);
        Assert.Equal(prep.Surface.DataModel["imageB"].GetString(), swapUpdate.PatchData!["imageA"].GetString());
        Assert.Equal(prep.Surface.DataModel["imageA"].GetString(), swapUpdate.PatchData["imageB"].GetString());

        // Export comparison image via canvas.render
        var exportUpdate = await session.InvokeSurfaceEventAsync(new PluginSurfaceEventRequest
        {
            Invocation = inv,
            SurfaceId = prep.Surface.SurfaceId,
            ActionId = "export",
            DataModel = prep.Surface.DataModel
        }, null, TimeSpan.FromSeconds(20), Token);

        Assert.NotNull(exportUpdate.Result);
        var outFile = Assert.Single(exportUpdate.Result!.Outputs);
        Assert.True(File.Exists(outFile.Path));
        using var decoded = SKBitmap.Decode(outFile.Path);
        Assert.NotNull(decoded);
        Assert.Equal(320, decoded!.Width);
        Assert.Equal(240, decoded.Height);
    }

    [Fact]
    [Trait("Kind", "Integration")]
    public async Task SvnWorkspaceWasmPluginProvidesSidebarBadgesDecorationsMenusAndThreePaneWorkspace()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses a bash mock svn shim with Unix execute mode.");
        var pkgPath = Path.Combine(RepoRoot, "Tests", "MacExplorer.Tests", "Fixtures", "Plugins", "com.macexplorer.svn-workspace.mexplug");
        Assert.SkipWhen(!File.Exists(pkgPath), $"SvnWorkspacePlugin package not found at {pkgPath}");

        // Create a realistic fake SVN working copy + controlled mock `svn` executable shim
        var repoDir = Path.Combine(_root, "demo-svn-repo");
        Directory.CreateDirectory(Path.Combine(repoDir, ".svn"));
        Directory.CreateDirectory(Path.Combine(repoDir, "src"));
        await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "hello", Token);
        await File.WriteAllTextAsync(Path.Combine(repoDir, "src", "app.rs"), "fn main() {}", Token);
        await File.WriteAllTextAsync(Path.Combine(repoDir, "notes.txt"), "untracked", Token);

        var plainDir = Path.Combine(_root, "plain-folder");
        Directory.CreateDirectory(plainDir);
        await File.WriteAllTextAsync(Path.Combine(plainDir, "a.txt"), "plain", Token);

        var mockSvn = CreateMockSvnShim(Path.Combine(_root, "svn"));
        var uiBridge = new PluginHostUiBridge
        {
            ExecutableResolverOverride = exe => string.Equals(exe, "svn", StringComparison.Ordinal) ? mockSvn : null,
            PickDirectoryOverride = (_, _) => Task.FromResult<string?>(repoDir)
        };

        await using var manager = CreateIsolatedManager(uiBridge);
        await manager.InitializeAsync(Token);
        var installed = await manager.InstallAsync(pkgPath, "local", Token);
        Assert.Equal("com.macexplorer.svn-workspace", installed.Manifest.Id);
        Assert.Equal(["svn"], installed.Manifest.AllowedCommands);

        // Authorize demo SVN working copy
        manager.Storage.AddAuthorizedDirectory(installed.Manifest.Id, repoDir);

        using var coordinator = new PluginContributionCoordinator(manager);

        // 1. Sidebar item + dirty count badge
        var sidebarItems = coordinator.GetSidebarItems();
        var svnSidebar = Assert.Single(sidebarItems);
        Assert.Equal("SVN 工作区", svnSidebar.Title);
        Assert.Equal("__plugin:com.macexplorer.svn-workspace:workspace", svnSidebar.VirtualRoute);

        await coordinator.RefreshSidebarBadgesAsync(Token);
        // Wait briefly for Dispatcher.UIThread.Post or query directly via service session
        var badgeDirect = await manager.InvokeServiceAsync(
            installed.Manifest.Id,
            (s, ct) => s.QuerySidebarBadgeAsync("sidebar_badge", new PluginSidebarBadgeRequest("svn-workspace"), TimeSpan.FromSeconds(15), ct),
            Token);
        Assert.Equal(1, badgeDirect.Count);

        // 2. File list decorations on `.svn` directory (including subdirectory rollup!) and zero-cost skip on plain directory
        var repoEntries = new[]
        {
            new FileSystemEntry { Name = "README.md", FullPath = Path.Combine(repoDir, "README.md") },
            new FileSystemEntry { Name = "src", FullPath = Path.Combine(repoDir, "src"), IsDirectory = true },
            new FileSystemEntry { Name = "notes.txt", FullPath = Path.Combine(repoDir, "notes.txt") }
        };
        var badges = await coordinator.DecorateDirectoryAsync(repoDir, repoEntries, Token);
        Assert.Equal("M", badges["README.md"].Text);
        Assert.Equal("M", badges["src"].Text); // rolled up from src/app.rs!
        Assert.Equal("?", badges["notes.txt"].Text);

        var plainBadges = await coordinator.DecorateDirectoryAsync(
            plainDir,
            [new FileSystemEntry { Name = "a.txt", FullPath = Path.Combine(plainDir, "a.txt") }],
            Token);
        Assert.Empty(plainBadges);

        // 3. Dynamic context menu loading + invoking Diff & History dialogs
        var menuRes = await manager.InvokeServiceAsync(
            installed.Manifest.Id,
            (s, ct) => s.LoadDynamicMenuAsync(
                "load_menu",
                new PluginDynamicMenuRequest("svn-menu", "selection", repoDir, repoDir, [new PluginFile(Path.Combine(repoDir, "README.md"))]),
                TimeSpan.FromSeconds(15), ct),
            Token);
        Assert.Contains(menuRes.Items, i => i.Id == "diff" && i.Enabled);
        Assert.Contains(menuRes.Items, i => i.Id == "revert" && i.Confirm != null);
        Assert.Contains(menuRes.Items, i => i.Id == "open_workspace" && i.Kind == "open_surface_tab");

        var diffAction = await manager.InvokeServiceAsync(
            installed.Manifest.Id,
            (s, ct) => s.InvokeMenuActionAsync(
                new PluginMenuInvokeRequest("svn-menu", "diff", repoDir, repoDir, [new PluginFile(Path.Combine(repoDir, "README.md"))]),
                TimeSpan.FromSeconds(15), ct),
            Token);
        Assert.True(diffAction.Ok);
        Assert.NotNull(diffAction.OpenSurface);
        Assert.Equal("dialog", diffAction.OpenSurface!.Presentation);
        Assert.Contains("Index: README.md", diffAction.OpenSurface.DataModel!["diffText"].GetString());

        // 4. Open Three-Pane SVN Workspace tab AND run service decoration concurrently (dual-track sessions!)
        await using var surfaceSession = await manager.OpenSurfaceSessionAsync(installed.Manifest.Id, [], Token);
        var inv = new PluginInvocation("svn-ws", "workspace", [], surfaceSession.WorkDirectory);
        var wsSurface = await surfaceSession.OpenSurfaceAsync("workspace", inv, null, null, TimeSpan.FromSeconds(20), Token);
        Assert.Equal("tab", wsSurface.Presentation);
        Assert.Equal("split_pane", wsSurface.Root!.Type);
        Assert.Equal(3, wsSurface.Root.Children!.Length);
        Assert.True(wsSurface.DataModel!["hasSelectedRepo"].GetBoolean());
        Assert.Equal("r42", wsSurface.DataModel["selectedRepoRevision"].GetString());

        // Concurrently call service decoration while workspace tab session is open (must not throw busy!)
        coordinator.InvalidateDecorations(repoDir);
        var concurrentBadges = await coordinator.DecorateDirectoryAsync(repoDir, repoEntries, Token);
        Assert.Equal("M", concurrentBadges["README.md"].Text);

        // Switch to History tab & verify commits + diff load cleanly
        var histUpdate = await surfaceSession.InvokeSurfaceEventAsync(new PluginSurfaceEventRequest
        {
            Invocation = inv,
            SurfaceId = "workspace",
            ActionId = "switch_tab",
            Payload = new Dictionary<string, JsonElement>
            {
                ["value"] = JsonSerializer.SerializeToElement("history", PluginJsonContext.Default.String)
            },
            DataModel = wsSurface.DataModel
        }, null, TimeSpan.FromSeconds(20), Token);

        Assert.NotNull(histUpdate.PatchData);
        Assert.Equal("history", histUpdate.PatchData!["middleTab"].GetString());
        Assert.Equal("42", histUpdate.PatchData["selectedRevision"].GetString());
        Assert.Contains("Index: README.md", histUpdate.PatchData["diffText"].GetString());
    }

    private PluginManager CreateIsolatedManager(PluginHostUiBridge? uiBridge = null)
    {
        var workRoot = Path.Combine(_root, "pm-" + Guid.NewGuid().ToString("N"));
        var storage = new PluginStorageService(Path.Combine(workRoot, "plugins.db"));
        var store = new PluginStore(
            builtInRoot: Path.Combine(workRoot, "builtin-empty"),
            legacyBuiltInConversionDir: Path.Combine(workRoot, "legacy-empty"),
            installedRoot: Path.Combine(workRoot, "installed"),
            dataRoot: Path.Combine(workRoot, "data"),
            storage: storage);
        return new PluginManager(workRoot, store, uiBridge: uiBridge);
    }

    private static void WriteSolidPng(string path, int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bmp)) canvas.Clear(color);
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    [Fact]
    public async Task ManagedProcessSpawnListReadLogsAndStopSupportsMultipleConcurrentJobs()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses Unix sleep binary.");
        var dbPath = Path.Combine(_root, "managed-proc.db");
        var storage = new PluginStorageService(dbPath);
        var projectA = Path.Combine(_root, "proj-a");
        var projectB = Path.Combine(_root, "proj-b");
        Directory.CreateDirectory(projectA);
        Directory.CreateDirectory(projectB);

        var manifest = new PluginManifest
        {
            Id = "com.test.launcher",
            Name = "Dev Launcher",
            Version = "1.1.0",
            ApiVersion = 3,
            Runtime = "wasm-wasip1",
            Architecture = "wasm32",
            Entry = "launcher.wasm",
            Permissions = [PluginPermissions.ProcessExec],
            AllowedCommands = ["sleep"]
        };

        var registry = new PluginManagedProcessRegistry();
        var cap = new PluginProcessCapability(
            manifest,
            storage,
            dir => dir.StartsWith(_root, StringComparison.Ordinal) ? dir : null,
            managedProcesses: registry);

        try
        {
            var spawnA = await cap.SpawnAsync(
                JsonDocument.Parse($$"""{"executable":"sleep","args":["30"],"cwd":{{JsonSerializer.Serialize(projectA)}},"label":"AppA","startupWaitMs":150}""").RootElement,
                Token);
            var spawnB = await cap.SpawnAsync(
                JsonDocument.Parse($$"""{"executable":"sleep","args":["30"],"cwd":{{JsonSerializer.Serialize(projectB)}},"label":"AppB","startupWaitMs":150}""").RootElement,
                Token);

            Assert.True(spawnA.GetProperty("running").GetBoolean());
            Assert.True(spawnB.GetProperty("running").GetBoolean());
            var jobA = spawnA.GetProperty("jobId").GetString()!;
            var jobB = spawnB.GetProperty("jobId").GetString()!;
            Assert.NotEqual(jobA, jobB);

            var list = cap.ListJobs(JsonDocument.Parse("""{"includeExited":false}""").RootElement);
            Assert.Equal(2, list.GetProperty("jobs").GetArrayLength());

            var logsA = cap.ReadLogs(JsonDocument.Parse($$"""{"jobId":"{{jobA}}","offset":0}""").RootElement);
            Assert.True(logsA.GetProperty("running").GetBoolean());

            // Stop job A while job B keeps running independently
            var stopA = await cap.StopAsync(JsonDocument.Parse($$"""{"jobId":"{{jobA}}"}""").RootElement, Token);
            Assert.True(stopA.GetProperty("stopped").GetBoolean());
            Assert.False(stopA.GetProperty("running").GetBoolean());

            var listRunning = cap.ListJobs(JsonDocument.Parse("""{"includeExited":false}""").RootElement);
            Assert.Equal(1, listRunning.GetProperty("jobs").GetArrayLength());
            Assert.Equal(jobB, listRunning.GetProperty("jobs")[0].GetProperty("jobId").GetString());
        }
        finally
        {
            registry.StopAll();
        }
    }

    private static string CreateMockSvnShim(string path)
    {
        const string script = """
#!/usr/bin/env bash
set -euo pipefail
# Skip --non-interactive
if [[ "${1:-}" == "--non-interactive" ]]; then shift; fi
cmd="${1:-}"
case "$cmd" in
  info)
    cat <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<info><entry kind="dir" path="." revision="42">
<url>https://svn.example.com/demo/trunk</url>
<relative-url>^/trunk</relative-url>
<repository><root>https://svn.example.com/demo</root></repository>
</entry></info>
EOF
    ;;
  status)
    cat <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<status><target path=".">
  <entry path="README.md"><wc-status item="modified" props="none" revision="42"/></entry>
  <entry path="src/app.rs"><wc-status item="added" props="none"/></entry>
  <entry path="notes.txt"><wc-status item="unversioned" props="none"/></entry>
</target></status>
EOF
    ;;
  diff)
    cat <<'EOF'
Index: README.md
===================================================================
--- README.md	(revision 41)
+++ README.md	(working copy)
@@ -1 +1,2 @@
 hello
+world
EOF
    ;;
  log)
    cat <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<log>
  <logentry revision="42">
    <author>tester</author>
    <date>2026-12-17T06:00:00.000000Z</date>
    <paths><path action="M" kind="file">/trunk/README.md</path></paths>
    <msg>feat: update readme</msg>
  </logentry>
</log>
EOF
    ;;
  add|revert|resolve|update|cleanup|commit)
    echo "Committed revision 43."
    ;;
  *)
    echo "unsupported mock svn command: $cmd" >&2
    exit 1
    ;;
esac
""";
        File.WriteAllText(path, script);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return path;
    }
}
