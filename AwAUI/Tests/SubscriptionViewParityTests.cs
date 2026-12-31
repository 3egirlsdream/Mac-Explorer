using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SubscriptionViewParityTests
{
    [Fact]
    public void ImplicitSubscriptionFromFeatureAccess_RendersStoreKitAndNeverShowsWebsiteUnlocked()
    {
        using var store = new FakeSubscriptionStore();
        using var subscription = new SubscriptionService(store, enabled: true);
        using var featureAccess = new FeatureAccessService(subscription, null, enabled: true);
        var closed = false;

        // Matches MainShell: does not pass SubscriptionService explicitly.
        var view = new SubscriptionView(featureAccess, () => closed = true, PremiumFeature.SplitView);
        var root = BuildNode(view);
        var texts = CollectTexts(root);

        Assert.DoesNotContain(texts, t => t.Contains("官网", StringComparison.Ordinal));
        Assert.Contains(LocalizationText.Get("subscription.loading_price"), texts);
        Assert.Contains(LocalizationText.Get("subscription.renewal_terms"), texts);

        var subscribeBtn = FindButtonByLabel(root, LocalizationText.Get("subscription.subscribe"));
        Assert.NotNull(subscribeBtn);
        Assert.True(HasClass(subscribeBtn!, "disabled"));
        Assert.Null(subscribeBtn!.OnClick);
        Assert.Equal(0, store.PurchaseCalls);

        var continueBtn = FindButtonByLabel(root, LocalizationText.Get("access.continue"));
        Assert.NotNull(continueBtn);
        Assert.NotNull(continueBtn!.OnClick);
        continueBtn.OnClick!.Invoke(new PointerEvent("click", false));
        Assert.True(closed);
    }

    [Fact]
    public void NonWebsiteWithoutEnabledSubscriptionService_ShowsUnavailableAndAllowsClose()
    {
        using var featureAccess = new FeatureAccessService(null, null, enabled: true);
        var closed = false;

        var view = new SubscriptionView(featureAccess, () => closed = true, PremiumFeature.BatchRename);
        var root = BuildNode(view);
        var texts = CollectTexts(root);

        Assert.DoesNotContain(texts, t => t.Contains("官网", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.Contains("已解锁全部高级功能", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("不可用", StringComparison.Ordinal));

        var continueBtn = FindButtonByLabel(root, LocalizationText.Get("access.continue"));
        Assert.NotNull(continueBtn);
        Assert.False(HasClass(continueBtn!, "disabled"));
        continueBtn!.OnClick!.Invoke(new PointerEvent("click", false));
        Assert.True(closed);

        // Disabled SubscriptionService in non-Website mode also shows unavailable and never calls store.
        using var store = new FakeSubscriptionStore();
        using var disabledSub = new SubscriptionService(store, enabled: false);
        using var disabledFeatureAccess = new FeatureAccessService(disabledSub, null, enabled: true);
        var disabledRoot = BuildNode(new SubscriptionView(disabledFeatureAccess, () => { }));
        var disabledTexts = CollectTexts(disabledRoot);
        Assert.DoesNotContain(disabledTexts, t => t.Contains("官网", StringComparison.Ordinal));
        Assert.Contains(disabledTexts, t => t.Contains("不可用", StringComparison.Ordinal));
        Assert.Equal(0, store.PurchaseCalls);
        Assert.Equal(0, store.StartCalls);
    }

    [Fact]
    public void WebsiteState_ShowsWebsiteUnlockedAndMakesZeroStoreCalls()
    {
        using var store = new FakeSubscriptionStore();
        using var subscription = new SubscriptionService(store, enabled: false);
        using var featureAccess = new FeatureAccessService(subscription, null, enabled: false);

        var view = new SubscriptionView(featureAccess, () => { }, PremiumFeature.GlobalSearch);
        var root = BuildNode(view);
        var texts = CollectTexts(root);

        Assert.Contains("当前官网版本已解锁全部高级功能，无需额外订阅。", texts);
        Assert.Null(FindButtonByLabel(root, LocalizationText.Get("subscription.subscribe")));
        Assert.Null(FindButtonByLabel(root, LocalizationText.Get("ui.594")));
        Assert.Null(FindButtonByLabel(root, LocalizationText.Get("ui.595")));

        Assert.Equal(0, store.StartCalls);
        Assert.Equal(0, store.CheckCalls);
        Assert.Equal(0, store.LoadProductCalls);
        Assert.Equal(0, store.PurchaseCalls);
        Assert.Equal(0, store.RestoreCalls);
        Assert.Equal(0, store.ManageCalls);
    }

    [Fact]
    public async Task NoProductWithProductError_DisablesSubscribeAndDisplaysProductError()
    {
        using var store = new FakeSubscriptionStore
        {
            OnLoadProduct = _ => Task.FromException<SubscriptionProduct>(new InvalidOperationException("offline"))
        };
        using var subscription = new SubscriptionService(store, enabled: true);
        await subscription.LoadProductAsync();

        using var featureAccess = new FeatureAccessService(subscription, null, enabled: true);
        var view = new SubscriptionView(featureAccess, () => { });
        var root = BuildNode(view);
        var texts = CollectTexts(root);

        Assert.Null(subscription.Product);
        Assert.Contains(LocalizationText.Get("subscription.no_price"), texts);
        Assert.Contains(LocalizationText.Get("subscription.load_error"), texts);

        var subscribeBtn = FindButtonByLabel(root, LocalizationText.Get("subscription.subscribe"));
        Assert.NotNull(subscribeBtn);
        Assert.True(HasClass(subscribeBtn!, "disabled"));
        Assert.Null(subscribeBtn!.OnClick);

        subscribeBtn.OnClick?.Invoke(new PointerEvent("click", false));
        // Also verify the live handler itself refuses to purchase when Product is null.
        var handleSubscribe = typeof(SubscriptionView).GetMethod("HandleSubscribe", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(handleSubscribe);
        handleSubscribe!.Invoke(view, null);
        Assert.Equal(0, store.PurchaseCalls);
    }

    [Fact]
    public async Task TrialEligibleProduct_UsesLocalizedTrialButtonAndTerms()
    {
        using var store = new FakeSubscriptionStore
        {
            OnLoadProduct = _ => Task.FromResult(new SubscriptionProduct("¥68/年", TrialEligible: true, TrialDays: 7))
        };
        using var subscription = new SubscriptionService(store, enabled: true);
        await subscription.LoadProductAsync();

        using var featureAccess = new FeatureAccessService(subscription, null, enabled: true);
        var view = new SubscriptionView(featureAccess, () => { });
        var root = BuildNode(view);
        var texts = CollectTexts(root);

        Assert.Contains(LocalizationText.Get("subscription.yearly_price", "¥68/年"), texts);
        Assert.Contains(LocalizationText.Get("subscription.trial_terms", 7, "¥68/年"), texts);

        var trialBtn = FindButtonByLabel(root, LocalizationText.Get("subscription.trial_button", 7));
        Assert.NotNull(trialBtn);
        Assert.False(HasClass(trialBtn!, "disabled"));
        Assert.NotNull(trialBtn!.OnClick);
        Assert.Equal(0, store.PurchaseCalls);
    }

    [Fact]
    public async Task BusyState_DisablesStoreButtonsAndLiveHandlersPreventPurchaseAndDuplicateActions()
    {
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
        var view = new SubscriptionView(featureAccess, () => { });

        // Capture enabled buttons before busy begins to verify live handler gating.
        var idleRoot = BuildNode(view);
        var staleSubscribeBtn = FindButtonByLabel(idleRoot, LocalizationText.Get("subscription.subscribe"));
        var staleRestoreBtn = FindButtonByLabel(idleRoot, LocalizationText.Get("ui.594"));
        var staleRetryBtn = FindButtonByLabel(idleRoot, LocalizationText.Get("ui.595"));
        var staleManageBtn = FindButtonByLabel(idleRoot, LocalizationText.Get("ui.241"));
        Assert.NotNull(staleSubscribeBtn?.OnClick);
        Assert.NotNull(staleRestoreBtn?.OnClick);
        Assert.NotNull(staleRetryBtn?.OnClick);
        Assert.NotNull(staleManageBtn?.OnClick);

        var pendingRestore = subscription.RestoreAsync();
        try
        {
            await restoreEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(subscription.IsBusy);

            var click = new PointerEvent("click", false);
            staleSubscribeBtn!.OnClick!.Invoke(click);
            staleRestoreBtn!.OnClick!.Invoke(click);
            staleRetryBtn!.OnClick!.Invoke(click);
            staleManageBtn!.OnClick!.Invoke(click);

            Assert.Equal(0, store.PurchaseCalls);
            Assert.Equal(1, store.RestoreCalls);
            Assert.Equal(0, store.ManageCalls);
            Assert.Equal(0, store.CheckCalls);
            Assert.Equal(1, store.LoadProductCalls);

            // Rebuilt view while busy must disable all StoreKit action buttons.
            var busyRoot = BuildNode(view);
            var busySubscribeBtn = FindButtonByLabel(busyRoot, LocalizationText.Get("subscription.subscribe"));
            var busyRestoreBtn = FindButtonByLabel(busyRoot, LocalizationText.Get("ui.594"));
            var busyRetryBtn = FindButtonByLabel(busyRoot, LocalizationText.Get("ui.595"));
            var busyManageBtn = FindButtonByLabel(busyRoot, LocalizationText.Get("ui.241"));
            var busyContinueBtn = FindButtonByLabel(busyRoot, LocalizationText.Get("access.continue"));

            Assert.NotNull(busySubscribeBtn);
            Assert.NotNull(busyRestoreBtn);
            Assert.NotNull(busyRetryBtn);
            Assert.NotNull(busyManageBtn);
            Assert.NotNull(busyContinueBtn);

            Assert.True(HasClass(busySubscribeBtn!, "disabled"));
            Assert.Null(busySubscribeBtn!.OnClick);
            Assert.True(HasClass(busyRestoreBtn!, "disabled"));
            Assert.Null(busyRestoreBtn!.OnClick);
            Assert.True(HasClass(busyRetryBtn!, "disabled"));
            Assert.Null(busyRetryBtn!.OnClick);
            Assert.True(HasClass(busyManageBtn!, "disabled"));
            Assert.Null(busyManageBtn!.OnClick);
            Assert.False(HasClass(busyContinueBtn!, "disabled"));
            Assert.NotNull(busyContinueBtn!.OnClick);
        }
        finally
        {
            restoreRelease.TrySetResult();
            await pendingRestore.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RetryButton_InvokesRefreshAndLoadProductWithoutPurchase()
    {
        using var store = new FakeSubscriptionStore
        {
            OnLoadProduct = _ => Task.FromResult(new SubscriptionProduct("¥68/年", TrialEligible: false, TrialDays: 0))
        };
        using var subscription = new SubscriptionService(store, enabled: true);
        subscription.Start();
        await Task.WhenAll(subscription.RefreshAsync(), subscription.LoadProductAsync()).WaitAsync(TimeSpan.FromSeconds(5));

        var retryCheckCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryLoadCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.OnCheck = _ =>
        {
            retryCheckCalled.TrySetResult();
            return Task.FromResult(new SubscriptionSnapshot(SubscriptionState.VerificationFailed));
        };
        store.OnLoadProduct = _ =>
        {
            retryLoadCalled.TrySetResult();
            return Task.FromResult(new SubscriptionProduct("¥68/年", TrialEligible: false, TrialDays: 0));
        };

        using var featureAccess = new FeatureAccessService(subscription, null, enabled: true);
        var view = new SubscriptionView(featureAccess, () => { });
        var root = BuildNode(view);

        var retryBtn = FindButtonByLabel(root, LocalizationText.Get("ui.595"));
        Assert.NotNull(retryBtn);
        Assert.NotNull(retryBtn!.OnClick);

        retryBtn.OnClick!.Invoke(new PointerEvent("click", false));
        await Task.WhenAll(retryCheckCalled.Task, retryLoadCalled.Task).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(store.CheckCalls >= 2);
        Assert.True(store.LoadProductCalls >= 2);
        Assert.Equal(0, store.PurchaseCalls);
    }

    [Fact]
    public async Task ActionMessage_IsVisibleInRenderedView()
    {
        using var store = new FakeSubscriptionStore
        {
            OnLoadProduct = _ => Task.FromResult(new SubscriptionProduct("¥68/年", TrialEligible: false, TrialDays: 0)),
            OnPurchase = _ => Task.FromResult(PurchaseOutcome.Cancelled)
        };
        using var subscription = new SubscriptionService(store, enabled: true);
        await subscription.LoadProductAsync();
        await subscription.PurchaseAsync();

        using var featureAccess = new FeatureAccessService(subscription, null, enabled: true);
        var view = new SubscriptionView(featureAccess, () => { });
        var root = BuildNode(view);
        var texts = CollectTexts(root);

        Assert.Contains(LocalizationText.Get("subscription.cancelled"), texts);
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
