using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class PluginMarketplaceTests
{
    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;
        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var v)) return defaultValue;
            if (typeof(T) == typeof(string)) return (T)(object)v;
            if (typeof(T) == typeof(bool) && bool.TryParse(v, out var b)) return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(v, out var i)) return (T)(object)i;
            return defaultValue;
        }
        public void Set(string key, string value) { _values[key] = value; SettingChanged?.Invoke(key); }
        public void Set<T>(string key, T value) { _values[key] = value?.ToString() ?? ""; SettingChanged?.Invoke(key); }
        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private class NullProxy : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) => null;
    }

    private static (AwSettingsView View, FakeSettingsService Settings, PluginManager Plugins) CreateSettingsView()
    {
        var settings = new FakeSettingsService();
        var fileService = System.Reflection.DispatchProxy.Create<IFileService, NullProxy>();
        var services = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IFileService>(fileService)
            .AddSingleton<PluginManager>()
            .BuildServiceProvider();
        var pm = services.GetRequiredService<PluginManager>();
        var vm = new FileListViewModel(
            new NavigationViewModel(fileService),
            new FileOpsViewModel(fileService: fileService),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fileService, null, null, null, null, null, null, null,
            settings, null, null, null, null, null, null, null, null, null, null, null, null, pm);
        var view = new AwSettingsView(vm, services, () => { }, initialSection: "plugins");
        return (view, settings, pm);
    }

    private static PluginMarketItem MakeItem(
        string id,
        string name,
        string version = "1.2.0",
        bool official = false,
        string? reviewStatus = null,
        string category = "files",
        bool liked = false,
        long likes = 12,
        long installs = 340,
        string icon = "convert",
        string[]? tags = null,
        string[]? previewExtensions = null)
    {
        var manifest = new PluginManifest
        {
            Id = id,
            Name = name,
            Version = version,
            ApiVersion = PluginProtocol.ApiVersion,
            Platform = "wasm",
            Architecture = "wasm32-wasip1",
            Entry = "plugin.wasm",
            Icon = icon,
            Developer = official ? PluginMarketClient.OfficialCommunityName : "第三方作者",
            Summary = $"{name} 的简短描述",
            Description = $"{name} 的详细介绍",
            Category = category,
            Tags = tags ?? [],
            Permissions = [PluginPermissions.FilesRead, PluginPermissions.ToolsImage],
            Homepage = "https://example.com/plugin",
            Repository = "https://github.com/example/plugin",
            Changelog = "修复若干问题并优化速度。"
        };
        return new PluginMarketItem(
            manifest,
            "https://example.com/download.mexplug",
            48 * 1024,
            new string('a', 64),
            PublisherName: official ? PluginMarketClient.OfficialCommunityName : "第三方作者",
            IsOfficial: official,
            Verified: official,
            ReviewStatus: reviewStatus,
            Category: category,
            Summary: manifest.Summary,
            InstallCount: installs,
            WeeklyInstallCount: 40,
            LikeCount: likes,
            Liked: liked,
            PreviewExtensions: previewExtensions);
    }

    private static void CollectText(Node? node, List<string> output)
    {
        if (node == null) return;
        if (node is TextNode tn && !string.IsNullOrEmpty(tn.Text))
            output.Add(tn.Text);
        if (node is Text t && !string.IsNullOrEmpty(t.Content))
            output.Add(t.Content);
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                CollectText(child, output);
        }
    }

    private static void CollectClasses(Node? node, HashSet<string> output)
    {
        if (node == null) return;
        if (node is ElementNode el)
        {
            var cls = el.Class.Text;
            if (!string.IsNullOrWhiteSpace(cls))
            {
                foreach (var c in cls.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    output.Add(c);
            }
            foreach (var child in el.Children)
                CollectClasses(child, output);
        }
    }

    [Fact]
    public void ThemeStylesheet_DefinesAllPluginMarketplaceAndSegmentedClasses()
    {
        string[] required =
        [
            ".plugins-page",
            ".plugin-icon-box",
            ".plugin-official-text",
            ".plugin-pending-text",
            ".plugin-hero-badge",
            ".plugin-tag-pill",
            ".plugin-search-input",
            ".plugin-title-link",
            ".plugin-inline-action",
            ".plugin-category-chip",
            ".plugin-liked",
            ".segmented-control",
            ".btn.disabled"
        ];
        foreach (var selector in required)
            Assert.Contains(selector, ThemeStylesheet.BaseCss);
    }

    [Fact]
    public void PluginIconHelper_ResolvesAllIconKeys_AndValidatesIconBytesSafely()
    {
        string[] keys = ["compare", "split", "svn", "image", "document", "pdf", "table", "code", "video", "audio", "compress", "options", "apps", "unknown"];
        foreach (var k in keys)
        {
            var svg = AwPluginIconHelper.ResolvePluginIconSvg(k);
            Assert.False(string.IsNullOrWhiteSpace(svg));
        }

        Assert.False(AwPluginIconHelper.ValidateIconBytes(null));
        Assert.False(AwPluginIconHelper.ValidateIconBytes([]));
        Assert.False(AwPluginIconHelper.ValidateIconBytes(new byte[AwPluginIconHelper.MaxCustomPluginIconBytes + 1]));
        Assert.False(AwPluginIconHelper.ValidateIconBytes(Encoding.UTF8.GetBytes("not-an-image")));

        var perms = AwPluginIconHelper.FormatPermissions([PluginPermissions.FilesRead, PluginPermissions.ProcessExec, PluginPermissions.HostNavigation]);
        Assert.Contains("读取所选文件", perms);
        Assert.Contains("调用本机命令行工具", perms);
        Assert.Contains("打开目录与终端", perms);
        Assert.Equal("无特殊权限", AwPluginIconHelper.FormatPermissions(null));
    }

    [Fact]
    public void AwSettingsView_UsesCanonicalPluginMenuPreferenceKey()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../AwAUI/Views/SettingsView.Plugins.cs"));
        Assert.Contains("PluginMenuPreferences.GroupInExtensionsKey", source);
        Assert.DoesNotContain("\"group_plugin_menus\"", source);
    }

    [Fact]
    public void AwSettingsView_DiscoverTab_RendersHeroLeaderboardsFiltersCardsAndPagination()
    {
        var (view, _, pm) = CreateSettingsView();
        var featured = MakeItem("com.test.featured", "精选对比器", official: true, icon: "compare", installs: 1520, likes: 210, liked: true);
        var topUsed = MakeItem("com.test.used", "热门转换器", official: true, category: "media", installs: 2400);
        var topLiked = MakeItem("com.test.liked", "待审社区工具", official: false, reviewStatus: "pending", category: "dev", likes: 95);
        var categories = new[]
        {
            new PluginMarketCategoryCount("all", 3),
            new PluginMarketCategoryCount("files", 1),
            new PluginMarketCategoryCount("media", 1),
            new PluginMarketCategoryCount("dev", 1),
            new PluginMarketCategoryCount("network", 0)
        };
        var discover = new PluginMarketDiscoverResponse("2026-12-28", featured, [topUsed], [topLiked], categories, 3);
        view.SetPluginMarketListSnapshotForTest(pm, [featured, topUsed, topLiked], categories, hasMore: true, total: 3);
        view.SetPluginMarketDiscoverSnapshotForTest(pm, discover);

        var tree = view.BuildPluginsPageForTest();
        var texts = new List<string>();
        var classes = new HashSet<string>(StringComparer.Ordinal);
        CollectText(tree, texts);
        CollectClasses(tree, classes);
        var joined = string.Join(" | ", texts);

        Assert.Contains("本周精选", joined);
        Assert.Contains("今日推荐", joined);
        Assert.Contains("用的人最多", joined);
        Assert.Contains("最受好评", joined);
        Assert.Contains("精选对比器", joined);
        Assert.Contains("热门转换器", joined);
        Assert.Contains("待审社区工具", joined);
        Assert.Contains("未审核", joined);
        Assert.Contains("加载更多", joined);
        Assert.Contains("导入本地包", joined);
        Assert.DoesNotContain("网络与同步", joined); // 0-count category filtered out

        Assert.Contains("segmented-control", classes);
        Assert.Contains("plugin-hero-badge", classes);
        Assert.Contains("plugin-category-chip", classes);
        Assert.Contains("plugin-official-text", classes);
        Assert.Contains("plugin-pending-text", classes);
        Assert.Contains("plugin-liked", classes);
    }

    [Fact]
    public async Task AwSettingsView_MarketClientListAndEmptyState_Work()
    {
        var capturedUrls = new List<string>();
        var emptyJson = JsonSerializer.Serialize(
            new PluginMarketPage([], HasMore: false, Total: 0, Categories: [new PluginMarketCategoryCount("all", 0)]),
            PluginMarketJsonContext.Default.PluginMarketPage);
        var handler = new StubHttpHandler((req, _) =>
        {
            capturedUrls.Add(req.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(emptyJson, Encoding.UTF8, new System.Net.Http.Headers.MediaTypeHeaderValue("application/json"))
            });
        });
        using var http = new HttpClient(handler);
        var market = new PluginMarketClient(http, "https://localhost:5001/api/PluginMarket/");
        var (view, _, pm) = CreateSettingsView();
        view.ConfigurePluginMarketForTest(pm, market);
        view.OpenPluginMarketSearch(".DWG");

        await Task.Delay(150);
        Assert.Contains(capturedUrls, u => u.Contains("keyword=dwg", StringComparison.OrdinalIgnoreCase));

        var texts = new List<string>();
        CollectText(view.BuildPluginsPageForTest(), texts);
        Assert.Contains(texts, t => t.Contains("暂无匹配的在线插件"));
    }

    [Fact]
    public void AwSettingsView_InstalledAndBuiltInTabs_RenderEmptyStatesCleanly()
    {
        var (view, _, _) = CreateSettingsView();

        view.SelectPluginSubTabForTest("installed");
        var installedTexts = new List<string>();
        CollectText(view.BuildPluginsPageForTest(), installedTexts);
        Assert.True(
            (installedTexts.Exists(t => t.Contains("尚未安装任何外部插件")) && installedTexts.Contains("前往发现页")) ||
            (installedTexts.Contains(LocalizationText.Get("plugins.usage.button")) && installedTexts.Contains("日志")),
            $"Unexpected installed tab texts: {string.Join(" | ", installedTexts)}");

        view.SelectPluginSubTabForTest("builtin");
        var builtInTexts = new List<string>();
        CollectText(view.BuildPluginsPageForTest(), builtInTexts);
        Assert.True(
            builtInTexts.Exists(t => t.Contains("当前没有内置插件")) ||
            builtInTexts.Exists(t => t.Contains("内置")),
            "Expected built-in tab to render either built-in plugin cards or empty state.");
    }

    [Fact]
    public void AwPluginDetailDialog_And_UsageDialog_ShowAndDismissCleanly()
    {
        var item = MakeItem(
            "com.test.cad",
            "CAD 预览器",
            official: true,
            tags: ["CAD", "图纸"],
            previewExtensions: [".dwg", ".dxf"]);

        var detailId = AwPluginDetailDialog.Show(item, null, null, null, null, groupPluginMenus: false);
        Assert.True(AwModalHost.HasOpenModal);
        AwModalHost.Close(detailId);
        Assert.False(AwModalHost.HasOpenModal);

        var usageContent = AwPluginUsageDialog.BuildContent(item.Manifest, groupedInExtensions: true);
        var usageTexts = new List<string>();
        CollectText(usageContent, usageTexts);
        Assert.NotEmpty(usageTexts);
    }

    [Fact]
    public void SuperPreview_And_InfoPanel_ExposeFindPluginButtonForUnsupportedExtensions()
    {
        string? captured = null;
        var dwg = new FileSystemEntry { FullPath = "/tmp/sample.dwg", Name = "sample.dwg", IsDirectory = false };

        var preview = new SuperPreviewView(dwg, () => { }, onFindPreviewPlugin: kw => captured = kw);
        var previewTexts = new List<string>();
        CollectText(typeof(SuperPreviewView)
            .GetMethod("Build", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(preview, null) as Node, previewTexts);
        Assert.Contains("查找预览插件", previewTexts);
        Assert.Null(captured);

        var info = new InfoPanelView(dwg, onFindPreviewPlugin: kw => captured = kw);
        var infoTexts = new List<string>();
        CollectText(typeof(InfoPanelView)
            .GetMethod("Build", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(info, null) as Node, infoTexts);
        Assert.Contains("查找预览插件", infoTexts);
    }
}
