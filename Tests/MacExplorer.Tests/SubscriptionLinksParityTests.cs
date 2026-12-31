using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SubscriptionLinksParityTests
{
    private const string ExpectedTermsUrl = "https://www.apple.com/legal/internet-services/itunes/dev/stdeula/";

    [Fact]
    public void LegalButtons_UseLegacyLocalizationKeys_AndDoNotLaunchWithoutUserClick()
    {
        using var store = new FakeSubscriptionStore();
        using var subscription = new SubscriptionService(store, enabled: true);
        using var featureAccess = new FeatureAccessService(subscription, null, enabled: true);
        var launched = new List<Uri>();
        var metadataAssembly = new FakeMetadataAssembly(
            new AssemblyMetadataAttribute("PrivacyPolicyUrl", "https://macexplorer.top/privacy/"));

        var view = new SubscriptionView(
            featureAccess,
            onClose: () => { },
            requestedFeature: PremiumFeature.SplitView,
            subscription: null,
            openUrl: uri => launched.Add(uri),
            metadataAssembly: metadataAssembly);

        var root = BuildNode(view);
        var privacyBtn = FindButtonByLabel(root, LocalizationText.Get("ui.267"));
        var termsBtn = FindButtonByLabel(root, LocalizationText.Get("ui.596"));

        Assert.NotNull(privacyBtn);
        Assert.NotNull(termsBtn);
        Assert.True(HasClass(privacyBtn!, "ghost"));
        Assert.True(HasClass(privacyBtn!, "compact"));
        Assert.False(HasClass(privacyBtn!, "disabled"));
        Assert.NotNull(privacyBtn!.OnClick);

        Assert.True(HasClass(termsBtn!, "ghost"));
        Assert.True(HasClass(termsBtn!, "compact"));
        Assert.False(HasClass(termsBtn!, "disabled"));
        Assert.NotNull(termsBtn!.OnClick);

        // Rendering alone must never launch any URL or trigger StoreKit work.
        Assert.Empty(launched);
        AssertZeroStoreCalls(store);
    }

    [Fact]
    public void ClickingPrivacyAndTerms_LaunchesExactHttpsUris_WithoutPaymentOrStoreCalls()
    {
        const string expectedPrivacyUrl = "https://example.org/macexplorer/privacy/";

        using var store = new FakeSubscriptionStore();
        using var subscription = new SubscriptionService(store, enabled: true);
        using var featureAccess = new FeatureAccessService(subscription, null, enabled: true);
        var launched = new List<Uri>();
        var metadataAssembly = new FakeMetadataAssembly(
            new AssemblyMetadataAttribute("PrivacyPolicyUrl", expectedPrivacyUrl));

        var view = new SubscriptionView(
            featureAccess,
            onClose: () => { },
            requestedFeature: PremiumFeature.BatchRename,
            subscription: null,
            openUrl: uri => launched.Add(uri),
            metadataAssembly: metadataAssembly);

        var root = BuildNode(view);
        var privacyBtn = FindButtonByLabel(root, LocalizationText.Get("ui.267"));
        var termsBtn = FindButtonByLabel(root, LocalizationText.Get("ui.596"));
        Assert.NotNull(privacyBtn?.OnClick);
        Assert.NotNull(termsBtn?.OnClick);

        privacyBtn!.OnClick!.Invoke(new PointerEvent("click", false));
        termsBtn!.OnClick!.Invoke(new PointerEvent("click", false));

        Assert.Equal(2, launched.Count);
        Assert.Equal(Uri.UriSchemeHttps, launched[0].Scheme);
        Assert.Equal(expectedPrivacyUrl, launched[0].AbsoluteUri);
        Assert.Equal(Uri.UriSchemeHttps, launched[1].Scheme);
        Assert.Equal(ExpectedTermsUrl, launched[1].AbsoluteUri);
        AssertZeroStoreCalls(store);
    }

    [Fact]
    public void LauncherException_DisplaysNoticeOnly_AndNeverTriggersPayment()
    {
        using var store = new FakeSubscriptionStore();
        using var subscription = new SubscriptionService(store, enabled: true);
        using var featureAccess = new FeatureAccessService(subscription, null, enabled: true);
        var shouldFail = true;
        var launched = new List<Uri>();
        var metadataAssembly = new FakeMetadataAssembly(
            new AssemblyMetadataAttribute("PrivacyPolicyUrl", "https://example.org/privacy/"));

        var view = new SubscriptionView(
            featureAccess,
            onClose: () => { },
            requestedFeature: PremiumFeature.GlobalSearch,
            subscription: null,
            openUrl: uri =>
            {
                if (shouldFail)
                    throw new InvalidOperationException("launcher unavailable");
                launched.Add(uri);
            },
            metadataAssembly: metadataAssembly);

        var initialRoot = BuildNode(view);
        var privacyBtn = FindButtonByLabel(initialRoot, LocalizationText.Get("ui.267"));
        var termsBtn = FindButtonByLabel(initialRoot, LocalizationText.Get("ui.596"));
        Assert.NotNull(privacyBtn?.OnClick);
        Assert.NotNull(termsBtn?.OnClick);

        // Failing privacy launch shows notice without throwing or triggering purchase/restore/manage.
        privacyBtn!.OnClick!.Invoke(new PointerEvent("click", false));
        var afterPrivacyFailTexts = CollectTexts(BuildNode(view));
        Assert.Contains(LocalizationText.Get("无法打开隐私政策，请稍后重试。"), afterPrivacyFailTexts);
        Assert.Empty(launched);
        Assert.False(subscription.IsBusy);
        Assert.Null(subscription.ActionMessage);
        AssertZeroStoreCalls(store);

        // Failing terms launch shows notice without throwing or triggering payment.
        termsBtn!.OnClick!.Invoke(new PointerEvent("click", false));
        var afterTermsFailTexts = CollectTexts(BuildNode(view));
        Assert.Contains($"无法打开链接：{ExpectedTermsUrl}", afterTermsFailTexts);
        Assert.Empty(launched);
        Assert.False(subscription.IsBusy);
        Assert.Null(subscription.ActionMessage);
        AssertZeroStoreCalls(store);

        // Once launcher recovers, a subsequent user click clears the previous notice.
        shouldFail = false;
        termsBtn.OnClick!.Invoke(new PointerEvent("click", false));
        var afterSuccessTexts = CollectTexts(BuildNode(view));
        Assert.Single(launched);
        Assert.Equal(ExpectedTermsUrl, launched[0].AbsoluteUri);
        Assert.DoesNotContain($"无法打开链接：{ExpectedTermsUrl}", afterSuccessTexts);
        AssertZeroStoreCalls(store);
    }

    [Fact]
    public void MissingOrInvalidPrivacyMetadata_NeverFabricatesUrl_AndBlocksPrivacyLaunch()
    {
        // Real assembly without PrivacyPolicyUrl metadata must return null, never a fallback URL.
        Assert.Null(SubscriptionLinks.ResolvePrivacyUri(typeof(object).Assembly));
        Assert.Null(SubscriptionLinks.ResolvePrivacyUri(new FakeMetadataAssembly()));
        Assert.Null(SubscriptionLinks.ResolvePrivacyUri(new FakeMetadataAssembly(
            new AssemblyMetadataAttribute("UnrelatedKey", "https://example.org/other/"))));
        Assert.Null(SubscriptionLinks.ResolvePrivacyUri(new FakeMetadataAssembly(
            new AssemblyMetadataAttribute("PrivacyPolicyUrl", ""))));
        Assert.Null(SubscriptionLinks.ResolvePrivacyUri(new FakeMetadataAssembly(
            new AssemblyMetadataAttribute("PrivacyPolicyUrl", "   "))));
        Assert.Null(SubscriptionLinks.ResolvePrivacyUri(new FakeMetadataAssembly(
            new AssemblyMetadataAttribute("PrivacyPolicyUrl", "http://insecure.example/privacy/"))));
        Assert.Null(SubscriptionLinks.ResolvePrivacyUri(new FakeMetadataAssembly(
            new AssemblyMetadataAttribute("PrivacyPolicyUrl", "file:///etc/passwd"))));
        Assert.Null(SubscriptionLinks.ResolvePrivacyUri(new FakeMetadataAssembly(
            new AssemblyMetadataAttribute("PrivacyPolicyUrl", "not-a-valid-uri"))));

        using var store = new FakeSubscriptionStore();
        using var subscription = new SubscriptionService(store, enabled: true);
        using var featureAccess = new FeatureAccessService(subscription, null, enabled: true);
        var launched = new List<Uri>();

        var view = new SubscriptionView(
            featureAccess,
            onClose: () => { },
            requestedFeature: PremiumFeature.SplitView,
            subscription: null,
            openUrl: uri => launched.Add(uri),
            metadataAssembly: new FakeMetadataAssembly());

        var root = BuildNode(view);
        var privacyBtn = FindButtonByLabel(root, LocalizationText.Get("ui.267"));
        Assert.NotNull(privacyBtn);
        Assert.True(HasClass(privacyBtn!, "disabled"));
        Assert.Null(privacyBtn!.OnClick);

        // Even if the live handler is invoked directly, it must refuse to launch or fabricate any URL.
        var handlePrivacy = typeof(SubscriptionView).GetMethod("HandlePrivacy", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(handlePrivacy);
        handlePrivacy!.Invoke(view, null);
        Assert.Empty(launched);
        Assert.Contains(LocalizationText.Get("无法打开隐私政策，请稍后重试。"), CollectTexts(BuildNode(view)));

        // Terms (Apple Standard EULA) remains available and launches exact HTTPS URL.
        var termsBtn = FindButtonByLabel(root, LocalizationText.Get("ui.596"));
        Assert.NotNull(termsBtn);
        Assert.False(HasClass(termsBtn!, "disabled"));
        Assert.NotNull(termsBtn!.OnClick);
        termsBtn.OnClick!.Invoke(new PointerEvent("click", false));

        Assert.Single(launched);
        Assert.Equal(ExpectedTermsUrl, launched[0].AbsoluteUri);
        AssertZeroStoreCalls(store);
    }

    [Fact]
    public void WebsiteState_NeverShowsStoreOrAppleTerms_AndMakesZeroCalls()
    {
        using var store = new FakeSubscriptionStore();
        using var subscription = new SubscriptionService(store, enabled: false);
        using var featureAccess = new FeatureAccessService(subscription, null, enabled: false);
        var launched = new List<Uri>();
        var metadataAssembly = new FakeMetadataAssembly(
            new AssemblyMetadataAttribute("PrivacyPolicyUrl", "https://example.org/privacy/"));

        var view = new SubscriptionView(
            featureAccess,
            onClose: () => { },
            requestedFeature: PremiumFeature.Copilot,
            subscription: null,
            openUrl: uri => launched.Add(uri),
            metadataAssembly: metadataAssembly);

        var root = BuildNode(view);
        var texts = CollectTexts(root);

        Assert.Contains("当前官网版本已解锁全部高级功能，无需额外订阅。", texts);
        Assert.Null(FindButtonByLabel(root, LocalizationText.Get("subscription.subscribe")));
        Assert.Null(FindButtonByLabel(root, LocalizationText.Get("ui.594")));
        Assert.Null(FindButtonByLabel(root, LocalizationText.Get("ui.595")));
        Assert.Null(FindButtonByLabel(root, LocalizationText.Get("ui.241")));
        Assert.Null(FindButtonByLabel(root, LocalizationText.Get("ui.267")));
        Assert.Null(FindButtonByLabel(root, LocalizationText.Get("ui.596")));
        Assert.Empty(launched);
        AssertZeroStoreCalls(store);
    }

    [Fact]
    public async Task BusyAndUnavailableStates_KeepLegalLinksResponsiveWithoutStorePayment()
    {
        // 1. Busy StoreKit state keeps Privacy & Terms clickable while Store buttons are disabled.
        var restoreEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoreRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var store = new FakeSubscriptionStore
        {
            OnLoadProduct = _ => Task.FromResult(new SubscriptionProduct("¥68/年", TrialEligible: false, TrialDays: 0)),
            OnRestore = async _ =>
            {
                restoreEntered.TrySetResult();
                await restoreRelease.Task;
            }
        };
        using var subscription = new SubscriptionService(store, enabled: true);
        await subscription.LoadProductAsync();
        using var featureAccess = new FeatureAccessService(subscription, null, enabled: true);
        var launched = new List<Uri>();
        var metadataAssembly = new FakeMetadataAssembly(
            new AssemblyMetadataAttribute("PrivacyPolicyUrl", "https://example.org/privacy/"));

        var view = new SubscriptionView(
            featureAccess,
            onClose: () => { },
            requestedFeature: PremiumFeature.Network,
            subscription: null,
            openUrl: uri => launched.Add(uri),
            metadataAssembly: metadataAssembly);

        var pendingRestore = subscription.RestoreAsync();
        try
        {
            await restoreEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(subscription.IsBusy);

            var busyRoot = BuildNode(view);
            var privacyBtn = FindButtonByLabel(busyRoot, LocalizationText.Get("ui.267"));
            var termsBtn = FindButtonByLabel(busyRoot, LocalizationText.Get("ui.596"));
            Assert.NotNull(privacyBtn?.OnClick);
            Assert.NotNull(termsBtn?.OnClick);
            Assert.False(HasClass(privacyBtn!, "disabled"));
            Assert.False(HasClass(termsBtn!, "disabled"));

            privacyBtn!.OnClick!.Invoke(new PointerEvent("click", false));
            termsBtn!.OnClick!.Invoke(new PointerEvent("click", false));

            Assert.Equal(2, launched.Count);
            Assert.Equal("https://example.org/privacy/", launched[0].AbsoluteUri);
            Assert.Equal(ExpectedTermsUrl, launched[1].AbsoluteUri);
            Assert.Equal(0, store.PurchaseCalls);
            Assert.Equal(1, store.RestoreCalls);
            Assert.Equal(0, store.ManageCalls);
        }
        finally
        {
            restoreRelease.TrySetResult();
            await pendingRestore.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // 2. Non-Website unavailable StoreKit state still exposes Privacy & Terms without Website notice.
        using var unavailableAccess = new FeatureAccessService(null, null, enabled: true);
        var unavailableLaunched = new List<Uri>();
        var unavailableView = new SubscriptionView(
            unavailableAccess,
            onClose: () => { },
            requestedFeature: PremiumFeature.SplitView,
            subscription: null,
            openUrl: uri => unavailableLaunched.Add(uri),
            metadataAssembly: metadataAssembly);

        var unavailableRoot = BuildNode(unavailableView);
        var unavailableTexts = CollectTexts(unavailableRoot);
        Assert.DoesNotContain(unavailableTexts, t => t.Contains("官网", StringComparison.Ordinal));
        Assert.Contains(unavailableTexts, t => t.Contains("不可用", StringComparison.Ordinal));

        var unavailablePrivacy = FindButtonByLabel(unavailableRoot, LocalizationText.Get("ui.267"));
        var unavailableTerms = FindButtonByLabel(unavailableRoot, LocalizationText.Get("ui.596"));
        Assert.NotNull(unavailablePrivacy?.OnClick);
        Assert.NotNull(unavailableTerms?.OnClick);
        unavailablePrivacy!.OnClick!.Invoke(new PointerEvent("click", false));
        unavailableTerms!.OnClick!.Invoke(new PointerEvent("click", false));

        Assert.Equal(2, unavailableLaunched.Count);
        Assert.Equal("https://example.org/privacy/", unavailableLaunched[0].AbsoluteUri);
        Assert.Equal(ExpectedTermsUrl, unavailableLaunched[1].AbsoluteUri);
    }

    private static void AssertZeroStoreCalls(FakeSubscriptionStore store)
    {
        Assert.Equal(0, store.StartCalls);
        Assert.Equal(0, store.CheckCalls);
        Assert.Equal(0, store.LoadProductCalls);
        Assert.Equal(0, store.PurchaseCalls);
        Assert.Equal(0, store.RestoreCalls);
        Assert.Equal(0, store.ManageCalls);
    }

    private static Node BuildNode(global::AwAUI.UI.Component component)
    {
        var build = typeof(global::AwAUI.UI.Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(build);
        return (Node)build!.Invoke(component, null)!;
    }

    private static List<string> CollectTexts(Node node)
    {
        var texts = new List<string>();
        CollectTextsCore(node, texts);
        return texts;
    }

    private static void CollectTextsCore(Node node, List<string> texts)
    {
        var type = node.GetType();
        var textProp = type.GetProperty("Text") ?? type.GetProperty("Content") ?? type.GetProperty("Value");
        if (textProp?.PropertyType == typeof(string) && textProp.GetValue(node) is string s && !string.IsNullOrEmpty(s))
            texts.Add(s);

        foreach (var child in GetChildNodes(node))
            CollectTextsCore(child, texts);
    }

    private static Div? FindButtonByLabel(Node root, string label)
    {
        if (root is Div div && HasClass(div, "btn"))
        {
            var texts = CollectTexts(div);
            if (texts.Contains(label, StringComparer.Ordinal))
                return div;
        }

        foreach (var child in GetChildNodes(root))
        {
            var found = FindButtonByLabel(child, label);
            if (found != null)
                return found;
        }

        return null;
    }

    private static IEnumerable<Node> GetChildNodes(Node node)
    {
        if (node is Div div)
            return div.Children;

        var type = node.GetType();
        if (type.GetProperty("Children")?.GetValue(node) is IEnumerable<Node> children)
            return children;

        if (type.GetProperty("Child")?.GetValue(node) is Node singleChild)
            return new[] { singleChild };

        return Array.Empty<Node>();
    }

    private static bool HasClass(Div el, string className)
    {
        return !string.IsNullOrWhiteSpace(el.Class.ToString())
            && el.Class.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(className, StringComparer.Ordinal);
    }

    private sealed class FakeMetadataAssembly(params AssemblyMetadataAttribute[] metadata) : Assembly
    {
        public override object[] GetCustomAttributes(Type attributeType, bool inherit)
            => attributeType == typeof(AssemblyMetadataAttribute)
                ? metadata
                : Array.Empty<object>();
    }

    private sealed class FakeSubscriptionStore : ISubscriptionStore
    {
        private int _startCalls;
        private int _checkCalls;
        private int _loadProductCalls;
        private int _purchaseCalls;
        private int _restoreCalls;
        private int _manageCalls;

        public int StartCalls => Volatile.Read(ref _startCalls);
        public int CheckCalls => Volatile.Read(ref _checkCalls);
        public int LoadProductCalls => Volatile.Read(ref _loadProductCalls);
        public int PurchaseCalls => Volatile.Read(ref _purchaseCalls);
        public int RestoreCalls => Volatile.Read(ref _restoreCalls);
        public int ManageCalls => Volatile.Read(ref _manageCalls);

        public Func<CancellationToken, Task<SubscriptionSnapshot>>? OnCheck { get; set; }
        public Func<CancellationToken, Task<SubscriptionProduct>>? OnLoadProduct { get; set; }
        public Func<CancellationToken, Task<PurchaseOutcome>>? OnPurchase { get; set; }
        public Func<CancellationToken, Task>? OnRestore { get; set; }
        public Func<CancellationToken, Task>? OnManage { get; set; }

        public event Action? TransactionsChanged;

        public void RaiseTransactionsChanged() => TransactionsChanged?.Invoke();

        public void Start() => Interlocked.Increment(ref _startCalls);

        public Task<SubscriptionSnapshot> CheckAsync(CancellationToken token)
        {
            Interlocked.Increment(ref _checkCalls);
            return OnCheck != null
                ? OnCheck(token)
                : Task.FromResult(new SubscriptionSnapshot(SubscriptionState.VerificationFailed));
        }

        public Task<SubscriptionProduct> LoadProductAsync(CancellationToken token)
        {
            Interlocked.Increment(ref _loadProductCalls);
            return OnLoadProduct != null
                ? OnLoadProduct(token)
                : Task.FromResult(new SubscriptionProduct("¥68/年", TrialEligible: false, TrialDays: 0));
        }

        public Task<PurchaseOutcome> PurchaseAsync(CancellationToken token)
        {
            Interlocked.Increment(ref _purchaseCalls);
            return OnPurchase != null
                ? OnPurchase(token)
                : Task.FromResult(PurchaseOutcome.Cancelled);
        }

        public Task RestoreAsync(CancellationToken token)
        {
            Interlocked.Increment(ref _restoreCalls);
            return OnRestore != null ? OnRestore(token) : Task.CompletedTask;
        }

        public Task ManageAsync(CancellationToken token)
        {
            Interlocked.Increment(ref _manageCalls);
            return OnManage != null ? OnManage(token) : Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}
