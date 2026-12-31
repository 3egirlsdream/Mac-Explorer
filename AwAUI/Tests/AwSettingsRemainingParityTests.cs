using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services;
using Xunit;
using AwImage = AwAUI.UI.Image;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class AwSettingsRemainingParityTests
{
    [Fact]
    public void General_LanguageOptions_IncludeFollowSystemFirst_FallbackSystem_AndOnlyWriteOnGenuineSelection()
    {
        var loc = new FakeLocalizationService(initialLanguage: "");
        var view = CreateView(loc: loc);

        var page = view.BuildGeneralPageForTest();
        var langDropdown = FindByAttr(page, "data-dropdown-id", "general-lang");
        Assert.NotNull(langDropdown);
        Assert.Equal(AppLanguage.System, GetAttr(langDropdown!, "data-selected-value"));
        Assert.Empty(loc.SetLanguageCalls);

        var trigger = FindDivByRole(page, "dropdown-trigger:general-lang");
        Assert.NotNull(trigger);
        trigger!.OnClick!.Invoke(null!);

        var openedPage = view.BuildGeneralPageForTest();
        var options = FindAllDivsByRole(openedPage, "dropdown-option:general-lang");
        Assert.True(options.Count >= 5);
        Assert.Equal(AppLanguage.System, GetAttr(options[0], "data-value"));
        Assert.Equal(loc["language.system"], GetAttr(options[0], "data-label"));
        Assert.Empty(loc.SetLanguageCalls);

        // Selecting a genuinely different language writes once.
        var englishOption = options.Single(o => GetAttr(o, "data-value") == "en");
        englishOption.OnClick!.Invoke(null!);
        Assert.Equal(["en"], loc.SetLanguageCalls);

        var afterEnglish = view.BuildGeneralPageForTest();
        var afterDropdown = FindByAttr(afterEnglish, "data-dropdown-id", "general-lang");
        Assert.Equal("en", GetAttr(afterDropdown!, "data-selected-value"));

        // Re-selecting the already chosen language does not spuriously write again.
        FindDivByRole(afterEnglish, "dropdown-trigger:general-lang")!.OnClick!.Invoke(null!);
        var reopened = view.BuildGeneralPageForTest();
        FindAllDivsByRole(reopened, "dropdown-option:general-lang")
            .Single(o => GetAttr(o, "data-value") == "en")
            .OnClick!.Invoke(null!);
        Assert.Equal(["en"], loc.SetLanguageCalls);

        // Switching back to Follow System writes AppLanguage.System.
        FindDivByRole(view.BuildGeneralPageForTest(), "dropdown-trigger:general-lang")!.OnClick!.Invoke(null!);
        var reopenedAgain = view.BuildGeneralPageForTest();
        FindAllDivsByRole(reopenedAgain, "dropdown-option:general-lang")
            .Single(o => GetAttr(o, "data-value") == AppLanguage.System)
            .OnClick!.Invoke(null!);
        Assert.Equal(["en", AppLanguage.System], loc.SetLanguageCalls);
    }

    [Fact]
    public void General_DefaultManager_UnknownOrThrowingStatus_DisablesToggleAndNeverMutates()
    {
        var loc = new FakeLocalizationService();
        var throwingService = new FakeDefaultAppService { ThrowOnStatus = true };
        var view = CreateView(loc: loc, defaultApp: throwingService, isWindows: true, supportsSystemIntegration: true);

        var page = view.BuildGeneralPageForTest();
        var desc = FindByRole(page, "default-manager-description");
        Assert.Equal(loc["settings.default_manager.description.windows"], GetAttr(desc!, "data-text"));

        var status = FindByRole(page, "default-manager-status");
        Assert.NotNull(status);
        Assert.Equal("settings.default_manager.read_failed", GetAttr(status!, "data-status-key"));
        Assert.Equal(loc["settings.default_manager.read_failed"], GetAttr(status!, "data-text"));

        var toggleHost = FindDivByRole(page, "default-manager-toggle");
        Assert.Equal("true", GetAttr(toggleHost!, "data-disabled"));
        var toggle = FindCompactSwitch(toggleHost!);
        Assert.False(toggle.IsEnabled);
        Assert.False(toggle.IsChecked);

        // Even an explicit callback invocation while unknown must remain a no-op.
        toggle.OnToggle?.Invoke(true);
        Assert.Equal(0, throwingService.SetCalls);
        Assert.Equal(0, throwingService.ResetCalls);
    }

    [Theory]
    [InlineData(true, false, true, "settings.default_manager.partial")]
    [InlineData(true, true, false, "settings.default_manager.pending")]
    [InlineData(false, true, false, "settings.default_manager.restore_pending")]
    [InlineData(false, null, false, "settings.default_manager.read_failed")]
    [InlineData(false, false, false, null)]
    public void General_DefaultManager_MapsStatusKeys_AndOnlySwitchesOnExplicitUserToggle(
        bool isDefault,
        bool? requiresRestart,
        bool isPartial,
        string? expectedStatusKey)
    {
        var loc = new FakeLocalizationService();
        var defaultApp = new FakeDefaultAppService
        {
            Status = new DefaultFolderHandlerStatus(isDefault, requiresRestart, isPartial)
        };
        var view = CreateView(loc: loc, defaultApp: defaultApp, isWindows: false, supportsSystemIntegration: true);

        var page = view.BuildGeneralPageForTest();
        var desc = FindByRole(page, "default-manager-description");
        Assert.Equal(loc["settings.default_manager.description"], GetAttr(desc!, "data-text"));

        var statusNode = FindByRole(page, "default-manager-status");
        if (expectedStatusKey == null)
        {
            Assert.Null(statusNode);
        }
        else
        {
            Assert.NotNull(statusNode);
            Assert.Equal(expectedStatusKey, GetAttr(statusNode!, "data-status-key"));
            Assert.Equal(loc[expectedStatusKey], GetAttr(statusNode!, "data-text"));
        }

        // Rendering alone never touches Set/Reset.
        Assert.Equal(0, defaultApp.SetCalls);
        Assert.Equal(0, defaultApp.ResetCalls);

        var toggle = FindCompactSwitch(FindDivByRole(page, "default-manager-toggle")!);
        Assert.True(toggle.IsEnabled);
        Assert.Equal(isDefault, toggle.IsChecked);

        toggle.OnToggle?.Invoke(!isDefault);
        Assert.Equal(isDefault ? 0 : 1, defaultApp.SetCalls);
        Assert.Equal(isDefault ? 1 : 0, defaultApp.ResetCalls);

        var afterToggle = view.BuildGeneralPageForTest();
        var banner = FindByRole(afterToggle, "general-status-banner");
        Assert.NotNull(banner);
        Assert.Equal("true", GetAttr(banner!, "data-success"));
        Assert.Equal("fake-result-message", GetAttr(banner!, "data-text"));
    }

    [Fact]
    public void General_DefaultManager_HiddenWhenSystemIntegrationUnsupported()
    {
        var defaultApp = new FakeDefaultAppService();
        var view = CreateView(loc: new FakeLocalizationService(), defaultApp: defaultApp, supportsSystemIntegration: false);

        var page = view.BuildGeneralPageForTest();
        Assert.Null(FindByRole(page, "default-manager-row"));
        Assert.Equal(0, defaultApp.StatusCalls);
    }

    [Fact]
    public void General_StartupDescriptions_RestoreTrayCopyAndOmitExtraRestoreSubtitle()
    {
        var loc = new FakeLocalizationService();
        var view = CreateView(loc: loc, isWindows: true);

        var page = view.BuildGeneralPageForTest();
        var restoreRow = FindDivByRole(page, "restore-folder-tabs-row");
        Assert.NotNull(restoreRow);
        Assert.Null(FindByRole(restoreRow!, "row-subtitle"));
        var restoreSwitch = FindCompactSwitch(restoreRow!);
        Assert.Equal(loc["settings.restore_folder_tabs.description"], restoreSwitch.Tooltip);

        var trayRow = FindDivByRole(page, "keep-running-background-row");
        Assert.NotNull(trayRow);
        var traySubtitle = FindByRole(trayRow!, "row-subtitle");
        Assert.NotNull(traySubtitle);
        Assert.Equal(loc["settings.keep_running_background.description"], GetAttr(traySubtitle!, "data-text"));
    }

    [Fact]
    public void Files_DeleteConfirmationRow_UsesOriginalLocalizedDescription()
    {
        var loc = new FakeLocalizationService();
        var view = CreateView(loc: loc);

        var page = view.BuildFilesPageForTest();
        var confirmRow = FindDivByRole(page, "files-confirm-trash-row");
        Assert.NotNull(confirmRow);
        var subtitle = FindByRole(confirmRow!, "row-subtitle");
        Assert.NotNull(subtitle);
        Assert.Equal(loc["settings.confirm_trash.description"], GetAttr(subtitle!, "data-text"));
    }

    [Fact]
    public void Display_FolderCoverGrid_IsCenteredAtMaxWidth660_WithGenuinePreviewImages()
    {
        var view = CreateView(loc: new FakeLocalizationService());

        var page = view.BuildDisplayPageForTest();
        var picker = FindDivByRole(page, "folder-style-picker");
        Assert.NotNull(picker);
        var style = picker!.Style.Text ?? "";
        Assert.Contains("max-width:660px", style, StringComparison.Ordinal);
        Assert.Contains("margin:0 auto", style, StringComparison.Ordinal);
        Assert.Contains("align-self:center", style, StringComparison.Ordinal);
        Assert.Contains("grid-template-columns:repeat(3, minmax(0, 1fr))", style, StringComparison.Ordinal);

        var options = FindAllDivsByRole(picker, "folder-style-option");
        Assert.Equal(6, options.Count);
        Assert.NotEmpty(EnumerateNodes(picker).OfType<AwImage>());
    }

    [Fact]
    public void Integrations_LocalSendDirectory_WrapsWithoutEllipsis_WithDynamicRowHeightAndNoExtraSend()
    {
        var longDir = "/Users/example/Documents/VeryLongNestedFolderPath/SubFolderAlpha/SubFolderBeta/LocalSendIncomingFiles";
        var ls = new FakeLocalSendService { Enabled = true, ReceiveDirectory = longDir };
        var view = CreateView(loc: new FakeLocalizationService(), localSend: ls);

        var page = view.BuildIntegrationsPageForTest();
        var dirRow = FindDivByRole(page, "localsend-directory-row");
        Assert.NotNull(dirRow);
        var rowStyle = dirRow!.Style.Text ?? "";
        Assert.Contains("min-height:48px", rowStyle, StringComparison.Ordinal);
        Assert.Contains("height:auto", rowStyle, StringComparison.Ordinal);

        var dirSpan = EnumerateNodes(dirRow).OfType<Span>()
            .Single(s => GetAttr(s, "data-role") == "localsend-directory-text");
        Assert.Equal(longDir, GetAttr(dirSpan, "data-text"));
        var spanStyle = dirSpan.Style.Text ?? "";
        Assert.Contains("white-space:normal", spanStyle, StringComparison.Ordinal);
        Assert.Contains("overflow-wrap:anywhere", spanStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("white-space:nowrap", spanStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("text-overflow:ellipsis", spanStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("overflow:hidden", spanStyle, StringComparison.Ordinal);

        Assert.NotNull(FindByRole(page, "localsend-receive"));
        Assert.Null(FindByRole(page, "localsend-send"));
    }

    [Fact]
    public void Nav_RowCssAndLayout_MatchOriginalPitchAndPreserveFocusAndKeys()
    {
        var css = AwSettingsView.SettingsLocalCssForTest;
        Assert.Contains("min-height: 35px;", css, StringComparison.Ordinal);
        Assert.Contains("height: 35px;", css, StringComparison.Ordinal);
        Assert.Contains("padding: 5px 10px;", css, StringComparison.Ordinal);
        Assert.Contains("margin: 1px 0;", css, StringComparison.Ordinal);
        Assert.Contains(".settings-nav-item.settings-about-nav", css, StringComparison.Ordinal);
        Assert.Contains(".settings-nav-item:focus-visible", css, StringComparison.Ordinal);

        var view = CreateView(loc: new FakeLocalizationService());
        var shell = view.BuildShellForTest();

        var navList = FindDivByRole(shell, "settings-nav-list");
        Assert.NotNull(navList);
        Assert.Contains("gap:0", navList!.Style.Text ?? "", StringComparison.Ordinal);

        var divider = FindDivByRole(shell, "settings-about-divider");
        Assert.NotNull(divider);
        Assert.Contains("margin:8px 8px", divider!.Style.Text ?? "", StringComparison.Ordinal);

        var navItems = FindAllDivsByRole(shell, "settings-nav-item");
        Assert.Equal(12, navItems.Count);
        foreach (var item in navItems)
        {
            Assert.Equal(0, item.TabIndex);
            Assert.NotNull(item.OnKeyDown);
        }

        var aboutItem = navItems.Single(i => GetAttr(i, "data-section") == "about");
        Assert.Contains("settings-about-nav", aboutItem.Class.Text ?? "", StringComparison.Ordinal);

        var filesItem = navItems.Single(i => GetAttr(i, "data-section") == "files");
        filesItem.OnClick!.Invoke(null!);
        Assert.Equal("files", view.ActiveSectionForTest);
    }

    private static AwSettingsView CreateView(
        ILocalizationService? loc = null,
        IDefaultAppService? defaultApp = null,
        ILocalSendService? localSend = null,
        bool isWindows = false,
        bool supportsSystemIntegration = true)
    {
        var services = new FakeServiceProvider();
        if (loc != null) services.Add(typeof(ILocalizationService), loc);
        if (defaultApp != null) services.Add(typeof(IDefaultAppService), defaultApp);
        if (localSend != null) services.Add(typeof(ILocalSendService), localSend);

        return new AwSettingsView(null!, services, () => { }, initialSection: "general")
        {
            IsWindowsPlatformOverride = () => isWindows,
            SupportsSystemIntegrationOverride = () => supportsSystemIntegration,
            IsAiSupportedOverride = () => false
        };
    }

    private static IEnumerable<Node> EnumerateNodes(Node root)
    {
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            yield return current;

            if (current is Div div)
            {
                for (var i = div.Children.Count - 1; i >= 0; i--)
                    stack.Push(div.Children[i]);
                continue;
            }

            var childProp = current.GetType().GetProperty("Child");
            if (childProp?.GetValue(current) is Node singleChild)
                stack.Push(singleChild);

            var contentProp = current.GetType().GetProperty("Content");
            if (contentProp?.GetValue(current) is Node contentNode)
                stack.Push(contentNode);

            var childrenProp = current.GetType().GetProperty("Children");
            if (childrenProp?.GetValue(current) is IEnumerable<Node> children)
            {
                var list = children.ToList();
                for (var i = list.Count - 1; i >= 0; i--)
                    stack.Push(list[i]);
            }
        }
    }

    private static string? GetAttr(Node node, string key) => node switch
    {
        Div d => d.Attributes[key],
        Span s => s.Attributes[key],
        AwImage img => img.Attributes[key],
        _ => null
    };

    private static Node? FindByRole(Node root, string role)
        => EnumerateNodes(root).FirstOrDefault(n => string.Equals(GetAttr(n, "data-role"), role, StringComparison.Ordinal));

    private static Node? FindByAttr(Node root, string attr, string value)
        => EnumerateNodes(root).FirstOrDefault(n => string.Equals(GetAttr(n, attr), value, StringComparison.Ordinal));

    private static Div? FindDivByRole(Node root, string role)
        => FindByRole(root, role) as Div;

    private static List<Div> FindAllDivsByRole(Node root, string role)
        => EnumerateNodes(root).OfType<Div>()
            .Where(d => string.Equals(GetAttr(d, "data-role"), role, StringComparison.Ordinal))
            .ToList();

    private static CompactSwitchView FindCompactSwitch(Node root)
        => EnumerateNodes(root).OfType<CompactSwitchView>().First();

    private sealed class FakeServiceProvider : IServiceProvider
    {
        private readonly Dictionary<Type, object> _map = new();
        public void Add(Type type, object instance) => _map[type] = instance;
        public object? GetService(Type serviceType) => _map.TryGetValue(serviceType, out var v) ? v : null;
    }

    private sealed class FakeLocalizationService : ILocalizationService
    {
        private static readonly Dictionary<string, string> Strings = new(StringComparer.Ordinal)
        {
            ["language.system"] = "Follow System",
            ["settings.general"] = "General",
            ["settings.general.description"] = "General settings",
            ["settings.system"] = "System",
            ["settings.language"] = "Language",
            ["settings.default_manager"] = "Default file manager",
            ["settings.default_manager.description"] = "Open folders in this app by default",
            ["settings.default_manager.description.windows"] = "Open folders and Win+E with lossless restore",
            ["settings.default_manager.read_failed"] = "Failed to read default handler status",
            ["settings.default_manager.partial"] = "Partially configured as default",
            ["settings.default_manager.pending"] = "Pending Explorer restart",
            ["settings.default_manager.restore_pending"] = "Restore pending Explorer restart",
            ["settings.startup"] = "Startup",
            ["settings.restore_folder_tabs"] = "Restore folder tabs on startup",
            ["settings.restore_folder_tabs.description"] = "Restore folder tabs tooltip copy",
            ["settings.keep_running_background"] = "Keep running in background",
            ["settings.keep_running_background.description"] = "Minimize to tray when closing window",
            ["settings.privacy"] = "Privacy",
            ["settings.photo_location"] = "Photo location lookup",
            ["settings.photo_location.description"] = "Resolve GPS coordinates online",
            ["settings.confirm_trash"] = "Confirm before moving to Trash",
            ["settings.confirm_trash.description"] = "Remote, permanent delete, and empty Trash always require confirmation.",
            ["ui.244"] = "Default file manager toggle"
        };

        public FakeLocalizationService(string initialLanguage = AppLanguage.System)
        {
            Language = initialLanguage;
        }

        public event Action? LanguageChanged;
        public event PropertyChangedEventHandler? PropertyChanged;

        public string Language { get; private set; }
        public List<string> SetLanguageCalls { get; } = [];
        public IReadOnlyList<LanguageOption> AvailableLanguages { get; } =
        [
            new("zh-CN", "简体中文"),
            new("zh-TW", "繁體中文"),
            new("en", "English"),
            new("fr", "Français")
        ];
        public CultureInfo Culture => CultureInfo.InvariantCulture;

        public string this[string key] => Strings.TryGetValue(key, out var val) ? val : key;
        public string Get(string key, params object?[] arguments) => arguments.Length == 0 ? this[key] : string.Format(Culture, this[key], arguments);

        public void SetLanguage(string language)
        {
            SetLanguageCalls.Add(language);
            Language = language;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
            LanguageChanged?.Invoke();
        }
    }

    private sealed class FakeDefaultAppService : IDefaultAppService
    {
        public DefaultFolderHandlerStatus Status { get; set; } = new(false, false, false);
        public bool ThrowOnStatus { get; set; }
        public int StatusCalls { get; private set; }
        public int SetCalls { get; private set; }
        public int ResetCalls { get; private set; }

        public bool IsDefaultFolderHandler() => Status.IsDefault == true;

        public DefaultFolderHandlerStatus GetFolderHandlerStatus()
        {
            StatusCalls++;
            if (ThrowOnStatus) throw new InvalidOperationException("Simulated registry read failure");
            return Status;
        }

        public (bool Success, string Message) SetAsDefaultFolderHandler()
        {
            SetCalls++;
            Status = new DefaultFolderHandlerStatus(true, false, false);
            return (true, "fake-result-message");
        }

        public (bool Success, string Message) ResetDefaultFolderHandler()
        {
            ResetCalls++;
            Status = new DefaultFolderHandlerStatus(false, false, false);
            return (true, "fake-result-message");
        }
    }

    private sealed class FakeLocalSendService : ILocalSendService
    {
        public bool Enabled { get; set; }
        public string? LastError { get; set; }
        public int ListeningPort { get; set; } = 53317;
        public string Alias { get; set; } = "TestHost";
        public string ReceiveDirectory { get; set; } = "/tmp/fake-downloads";
        public Func<LocalSendIncomingRequest, CancellationToken, Task<LocalSendReceiveDecision>>? ConfirmReceiveAsync { get; set; }
        public Func<CancellationToken, Task<string?>>? RequestPinAsync { get; set; }
        public Task StartReceivingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopReceivingAsync() => Task.CompletedTask;
        public Task SetEnabledAsync(bool enabled) { Enabled = enabled; return Task.CompletedTask; }
        public Task<LocalSendDevice> ConnectByAddressAsync(string address, int port, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task SendAsync(LocalSendDevice device, IReadOnlyList<string> paths)
            => throw new NotSupportedException();
    }
}
