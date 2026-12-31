using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Copilot;
using MacExplorer.Models;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SettingsOpenWithCopilotParityTests
{
    private sealed class EmptyServices : IServiceProvider
    {
        public object? GetService(Type type) => null;
    }

    private static AwSettingsView View() => new(null!, new EmptyServices(), () => { });

    [Fact]
    public void OpenWithVisiblePickerOnlyRequestsFiveUnconfiguredMatchingApps()
    {
        var installed = Enumerable.Range(0, 12)
            .Select(i => new AppListItem { Name = $"Synthetic {i}", BundleId = $"app.{i}", AppPath = $"/fixture/{i}.app" })
            .ToArray();
        var configured = new[] { new OpenWithApp { BundleId = "app.0" } };
        Assert.Equal(["app.1", "app.2", "app.3", "app.4", "app.5"],
            AwSettingsView.VisibleOpenWithApps(installed, configured, "").Select(app => app.BundleId));
        Assert.Equal(["app.10", "app.11"],
            AwSettingsView.VisibleOpenWithApps(installed, configured, "synthetic 1")
                .Where(app => app.BundleId != "app.1").Select(app => app.BundleId));
    }

    [Fact]
    public void OpeningPickerAnchorsToAddControlAndOutsideClickDismisses()
    {
        var view = View();
        view.SelectSection("openwith"); // no installed-app service registered; no real scanning
        var add = Find(view.BuildShellForTest(), "openwith-add");
        add.OnClick?.Invoke(null!);
        var shell = Assert.IsType<Div>(view.BuildShellForTest());
        Assert.Equal("true", Find(shell, "openwith-add").Attributes["aria-expanded"]);
        Assert.NotNull(Find(shell, "openwith-picker"));
        shell.OnClick?.Invoke(null!);
        Assert.Equal("false", Find(view.BuildShellForTest(), "openwith-add").Attributes["aria-expanded"]);
    }

    [Fact]
    public void GitCheckImmediatelyDisablesButtonAndShowsCheckingWithoutRealProbe()
    {
        var view = View();
        var pending = new TaskCompletionSource<string?>();
        var calls = 0;
        view.CheckGitAvailabilityOverride = () => { calls++; return pending.Task; };
        view.SelectSection("integrations");
        var button = Find(view.BuildIntegrationsPageForTest(), "settings-git-check");
        Assert.Equal(1, calls);
        Assert.Null(button.OnClick);
        Assert.Contains("disabled", button.Class.ToString());
        pending.SetResult("synthetic version");
    }

    [Fact]
    public void SkillResetAndFailureLeavePendingConnectionDraftUntouched()
    {
        var view = View();
        Set(view, "_copilotEndpointDraft", "https://synthetic.invalid/v1");
        Set(view, "_copilotModelDraft", "synthetic-model");
        Set(view, "_copilotKeyDraft", "synthetic-unsaved-key");
        Set(view, "_selectedSkillName", "synthetic");
        view.ApplyCopilotSkillChange(() => { }, () => [new CopilotSkill("synthetic", "restored", true, true)], "restored");
        Assert.Equal("restored", Get(view, "_skillContentDraft"));
        Assert.Equal("https://synthetic.invalid/v1", Get(view, "_copilotEndpointDraft"));
        Assert.Equal("synthetic-model", Get(view, "_copilotModelDraft"));
        Assert.Equal("synthetic-unsaved-key", Get(view, "_copilotKeyDraft"));
        view.ApplyCopilotSkillChange(() => throw new InvalidOperationException("synthetic failure"), () => throw new Exception(), "not shown");
        Assert.Equal("synthetic failure", Get(view, "_copilotStatus"));
        Assert.Equal("synthetic-unsaved-key", Get(view, "_copilotKeyDraft"));
    }

    private static FieldInfo Field(string name) => typeof(AwSettingsView).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void Set(AwSettingsView view, string name, string value) => Field(name).SetValue(view, value);
    private static string? Get(AwSettingsView view, string name) => Field(name).GetValue(view) as string;

    private static Div Find(Node root, string role) => Assert.Single(FindAll(root, role));
    private static IEnumerable<Div> FindAll(Node root, string role)
    {
        if (root is Div div && div.Attributes["data-role"] == role) yield return div;
        if (root is AwBackdropGlassSurface glass && glass.Child != null)
            foreach (var found in FindAll(glass.Child, role)) yield return found;
        if (root is ElementNode element)
            foreach (var child in element.Children)
                foreach (var found in FindAll(child, role)) yield return found;
    }
}
