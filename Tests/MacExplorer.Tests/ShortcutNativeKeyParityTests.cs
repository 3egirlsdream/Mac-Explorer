using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Avalonia.Input;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Render;
using AwAUI.UI;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Xunit;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;
using HeadlessWindowHandle = AwAUI.Headless.HeadlessWindow;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class ShortcutNativeKeyParityTests
{
    private static readonly KeyModifiers Primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
    private static readonly AwKeyModifiers PrimaryAw = OperatingSystem.IsMacOS() ? AwKeyModifiers.Meta : AwKeyModifiers.Control;

    [Fact]
    public void InjectedResignKeyObserver_CancelsImmediatelyWithoutRunFrame_AndKeepsBinding()
    {
        using var fixture = new HeadlessTwoWindowFixture();
        using var service = new ShortcutService(null);
        var invalidations = 0;
        var probe = new ObserverProbe();
        var controller = new ShortcutSettingsController(service, () => invalidations++);
        controller.RecordingKeyObserverFactoryForTesting = probe.Create;

        try
        {
            controller.Attach(fixture.WindowA);
            var original = service.GetBindings(ShortcutIds.PageSearch).ToArray();
            fixture.ResetFrameRequested();

            controller.StartRecording(ShortcutIds.PageSearch);

            Assert.True(service.IsRecording);
            Assert.True(controller.IsRecording);
            Assert.Equal(ShortcutIds.PageSearch, controller.RecordingId);
            Assert.Single(probe.All);
            Assert.False(probe.Last.IsDisposed);
            Assert.True(controller.IsKeyObserverArmedForTesting);
            Assert.False(controller.IsPollTimerArmedForTesting);
            Assert.False(controller.IsFrameObserverArmedForTesting);

            probe.Last.TriggerResignKey();

            AssertReleased(controller, service, probe.Last);
            Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());
            AssertNoFrameRequested(fixture);
            Assert.True(invalidations > 0);
        }
        finally
        {
            controller.Detach();
        }
    }

    [Fact]
    public void WindowBKey_WithInactiveOwner_RejectsAndInvalidatesSession_WithoutRunFrame()
    {
        using var fixture = new HeadlessTwoWindowFixture();
        using var service = new ShortcutService(null);
        var probe = new ObserverProbe();
        var controllerA = new ShortcutSettingsController(service, static () => { });
        controllerA.RecordingKeyObserverFactoryForTesting = probe.Create;

        try
        {
            controllerA.Attach(fixture.WindowA);
            var original = service.GetBindings(ShortcutIds.PageSearch).ToArray();
            controllerA.StartRecording(ShortcutIds.PageSearch);
            fixture.SetActiveWithoutNotification(fixture.WindowA, false);
            fixture.ResetFrameRequested();

            var dispatcherB = new ShortcutDispatcher(service);
            var accepted = dispatcherB.CaptureRecording(
                "y",
                PrimaryAw | AwKeyModifiers.Alt,
                fixture.WindowB);

            Assert.False(accepted);
            AssertReleased(controllerA, service, probe.Last);
            Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());
            AssertNoFrameRequested(fixture);
        }
        finally
        {
            controllerA.Detach();
        }
    }

    [Fact]
    public void WindowBKey_WhileOwnerStillReportsActive_RejectsBySourceWindow()
    {
        using var fixture = new HeadlessTwoWindowFixture();
        using var service = new ShortcutService(null);
        var probe = new ObserverProbe();
        var controllerA = new ShortcutSettingsController(service, static () => { });
        controllerA.RecordingKeyObserverFactoryForTesting = probe.Create;

        try
        {
            controllerA.Attach(fixture.WindowA);
            var original = service.GetBindings(ShortcutIds.PageSearch).ToArray();
            controllerA.StartRecording(ShortcutIds.PageSearch);
            Assert.True(fixture.WindowA.IsActive);
            fixture.ResetFrameRequested();

            var dispatcherB = new ShortcutDispatcher(service);
            var accepted = dispatcherB.CaptureRecording(
                "y",
                PrimaryAw | AwKeyModifiers.Alt,
                fixture.WindowB);

            Assert.False(accepted);
            AssertReleased(controllerA, service, probe.Last);
            Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());
            AssertNoFrameRequested(fixture);
        }
        finally
        {
            controllerA.Detach();
        }
    }

    [Fact]
    public void UnknownSourceWindow_WithKnownOwner_RejectsWhileLegacyDirectRecordingStillCaptures()
    {
        using var fixture = new HeadlessTwoWindowFixture();
        using var service = new ShortcutService(null);
        var probe = new ObserverProbe();
        var controller = new ShortcutSettingsController(service, static () => { });
        controller.RecordingKeyObserverFactoryForTesting = probe.Create;

        try
        {
            controller.Attach(fixture.WindowA);
            var original = service.GetBindings(ShortcutIds.PageSearch).ToArray();
            controller.StartRecording(ShortcutIds.PageSearch);
            fixture.ResetFrameRequested();

            var dispatcher = new ShortcutDispatcher(service);
            Assert.False(dispatcher.CaptureRecording("y", PrimaryAw | AwKeyModifiers.Alt));
            AssertReleased(controller, service, probe.Last);
            Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());
            AssertNoFrameRequested(fixture);

            Key? captured = null;
            using (service.BeginRecording((key, _) => captured = key))
            {
                Assert.True(dispatcher.CaptureRecording("y", PrimaryAw | AwKeyModifiers.Alt));
            }
            Assert.Equal(Key.Y, captured);
            Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());
        }
        finally
        {
            controller.Detach();
        }
    }

    [Fact]
    public void StartRecording_RechecksActiveAfterArmingObserver()
    {
        using var fixture = new HeadlessTwoWindowFixture();
        using var service = new ShortcutService(null);
        var probe = new ObserverProbe();
        var controller = new ShortcutSettingsController(service, static () => { });
        controller.RecordingKeyObserverFactoryForTesting = (window, onResignKey) =>
        {
            fixture.SetActiveWithoutNotification(window, false);
            return probe.Create(window, onResignKey);
        };

        try
        {
            controller.Attach(fixture.WindowA);
            var original = service.GetBindings(ShortcutIds.PageSearch).ToArray();
            fixture.ResetFrameRequested();

            controller.StartRecording(ShortcutIds.PageSearch);

            Assert.Single(probe.All);
            AssertReleased(controller, service, probe.Last);
            Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());
            AssertNoFrameRequested(fixture);
        }
        finally
        {
            controller.Detach();
        }
    }

    [Fact]
    public void DirectServiceCapture_WithInactiveOwner_DoesNotCommitBinding()
    {
        using var fixture = new HeadlessTwoWindowFixture();
        using var service = new ShortcutService(null);
        var probe = new ObserverProbe();
        var controllerA = new ShortcutSettingsController(service, static () => { });
        controllerA.RecordingKeyObserverFactoryForTesting = probe.Create;

        try
        {
            controllerA.Attach(fixture.WindowA);
            var original = service.GetBindings(ShortcutIds.PageSearch).ToArray();
            controllerA.StartRecording(ShortcutIds.PageSearch);
            fixture.SetActiveWithoutNotification(fixture.WindowA, false);
            fixture.ResetFrameRequested();

            service.Capture(Key.Y, Primary | KeyModifiers.Alt);

            AssertReleased(controllerA, service, probe.Last);
            Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());
            AssertNoFrameRequested(fixture);
        }
        finally
        {
            controllerA.Detach();
        }
    }

    [Fact]
    public void TwoWindowRecordingReplacement_CleansPreviousControllerAndLeavesBindingsIndependent()
    {
        using var fixture = new HeadlessTwoWindowFixture();
        using var service = new ShortcutService(null);
        var invalidationsA = 0;
        var invalidationsB = 0;
        var probeA = new ObserverProbe();
        var probeB = new ObserverProbe();
        var controllerA = new ShortcutSettingsController(service, () => invalidationsA++);
        var controllerB = new ShortcutSettingsController(service, () => invalidationsB++);
        controllerA.RecordingKeyObserverFactoryForTesting = probeA.Create;
        controllerB.RecordingKeyObserverFactoryForTesting = probeB.Create;

        try
        {
            controllerA.Attach(fixture.WindowA);
            controllerB.Attach(fixture.WindowB);
            var pageSearchOriginal = service.GetBindings(ShortcutIds.PageSearch).ToArray();
            var newTabOriginal = service.GetBindings(ShortcutIds.NewTab).ToArray();
            fixture.ResetFrameRequested();

            controllerA.StartRecording(ShortcutIds.PageSearch);
            Assert.True(service.IsRecording);
            Assert.True(controllerA.IsRecording);
            Assert.Single(probeA.All);

            controllerB.StartRecording(ShortcutIds.NewTab);

            Assert.True(service.IsRecording);
            Assert.False(controllerA.IsRecording);
            Assert.Null(controllerA.RecordingId);
            Assert.True(probeA.Last.IsDisposed);
            Assert.False(controllerA.IsKeyObserverArmedForTesting);
            Assert.False(controllerA.IsPollTimerArmedForTesting);
            Assert.False(controllerA.IsFrameObserverArmedForTesting);
            Assert.True(controllerB.IsRecording);
            Assert.Equal(ShortcutIds.NewTab, controllerB.RecordingId);
            Assert.Single(probeB.All);
            Assert.False(probeB.Last.IsDisposed);
            Assert.True(invalidationsA > 0);

            probeA.Last.TriggerResignKey();
            Assert.True(service.IsRecording);
            Assert.True(controllerB.IsRecording);

            var captured = new ShortcutBinding(Key.Y, Primary | KeyModifiers.Alt);
            var dispatcherB = new ShortcutDispatcher(service);
            Assert.True(dispatcherB.CaptureRecording("y", PrimaryAw | AwKeyModifiers.Alt, fixture.WindowB));

            AssertReleased(controllerB, service, probeB.Last);
            Assert.Equal(pageSearchOriginal, service.GetBindings(ShortcutIds.PageSearch).ToArray());
            Assert.Equal(new[] { captured }, service.GetBindings(ShortcutIds.NewTab).ToArray());
            Assert.NotEqual(newTabOriginal, service.GetBindings(ShortcutIds.NewTab).ToArray());
            AssertNoFrameRequested(fixture);
        }
        finally
        {
            controllerA.Detach();
            controllerB.Detach();
        }
    }

    [Fact]
    public void CancelEscapeAndWindowSwitch_KeepBindingAndReleaseObservations()
    {
        using var fixture = new HeadlessTwoWindowFixture();
        using var service = new ShortcutService(null);
        var probe = new ObserverProbe();
        var controller = new ShortcutSettingsController(service, static () => { });
        controller.RecordingKeyObserverFactoryForTesting = probe.Create;

        try
        {
            controller.Attach(fixture.WindowA);
            var original = service.GetBindings(ShortcutIds.PageSearch).ToArray();

            controller.StartRecording(ShortcutIds.PageSearch);
            controller.CancelRecording();
            AssertReleased(controller, service, probe.Last);
            Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());

            controller.StartRecording(ShortcutIds.PageSearch);
            fixture.ResetFrameRequested();
            var dispatcher = new ShortcutDispatcher(service);
            Assert.True(dispatcher.CaptureRecording("Escape", AwKeyModifiers.None, fixture.WindowA));
            AssertReleased(controller, service, probe.Last);
            Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());
            AssertNoFrameRequested(fixture);

            controller.StartRecording(ShortcutIds.PageSearch);
            var switchedObserver = probe.Last;
            controller.Attach(fixture.WindowB);
            AssertReleased(controller, service, switchedObserver);
            Assert.Same(fixture.WindowB, controller.AttachedWindowForTesting);
            Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());
        }
        finally
        {
            controller.Detach();
        }
    }

    [Fact]
    public void RealAppDeactivation_CancelsThroughWindowIsActiveChanged_AndKeepsBinding()
    {
        using var fixture = new HeadlessTwoWindowFixture();
        using var service = new ShortcutService(null);
        var probe = new ObserverProbe();
        var controller = new ShortcutSettingsController(service, static () => { });
        controller.RecordingKeyObserverFactoryForTesting = probe.Create;

        try
        {
            controller.Attach(fixture.WindowA);
            var original = service.GetBindings(ShortcutIds.PageSearch).ToArray();
            var activeEvents = new List<bool>();
            fixture.WindowA.IsActiveChanged += (_, active) => activeEvents.Add(active);

            controller.StartRecording(ShortcutIds.PageSearch);
            Assert.True(service.IsRecording);
            fixture.ResetFrameRequested();

            fixture.HeadlessA.SendActivated(false);

            Assert.False(fixture.WindowA.IsActive);
            Assert.Equal(new[] { false }, activeEvents);
            AssertReleased(controller, service, probe.Last);
            Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());
        }
        finally
        {
            controller.Detach();
        }
    }

    [Fact]
    public void Detach_CancelsRecordingAndReleasesWindowAndObservers()
    {
        using var fixture = new HeadlessTwoWindowFixture();
        using var service = new ShortcutService(null);
        var probe = new ObserverProbe();
        var controller = new ShortcutSettingsController(service, static () => { });
        controller.RecordingKeyObserverFactoryForTesting = probe.Create;

        var original = service.GetBindings(ShortcutIds.PageSearch).ToArray();
        controller.Attach(fixture.WindowA);
        controller.StartRecording(ShortcutIds.PageSearch);
        var observer = probe.Last;
        fixture.ResetFrameRequested();

        controller.Detach();

        Assert.Null(controller.AttachedWindowForTesting);
        AssertReleased(controller, service, observer);
        Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());
        AssertNoFrameRequested(fixture);
    }

    [Fact]
    public void FallbackPollTimer_ControllerUnit_IsArmedOnlyWithoutNativeObserver_AndDisposedOnCancel()
    {
        using var fixture = new HeadlessTwoWindowFixture();
        using var service = new ShortcutService(null);
        var controller = new ShortcutSettingsController(service, static () => { });

        try
        {
            controller.Attach(fixture.WindowA);
            var original = service.GetBindings(ShortcutIds.PageSearch).ToArray();
            fixture.ResetFrameRequested();

            controller.StartRecording(ShortcutIds.PageSearch);

            Assert.True(service.IsRecording);
            Assert.False(controller.IsKeyObserverArmedForTesting);
            Assert.True(controller.IsPollTimerArmedForTesting);
            Assert.True(controller.IsFrameObserverArmedForTesting);

            fixture.SetActiveWithoutNotification(fixture.WindowA, false);
            controller.PollRecordingWindowForTesting();

            AssertReleased(controller, service);
            Assert.Equal(original, service.GetBindings(ShortcutIds.PageSearch).ToArray());
            AssertNoFrameRequested(fixture);
        }
        finally
        {
            controller.Detach();
        }
    }

    private static void AssertReleased(
        ShortcutSettingsController controller,
        ShortcutService service,
        FakeWindowKeyObserver? observer = null)
    {
        Assert.False(service.IsRecording);
        Assert.False(controller.IsRecording);
        Assert.Null(controller.RecordingId);
        Assert.False(controller.IsKeyObserverArmedForTesting);
        Assert.False(controller.IsPollTimerArmedForTesting);
        Assert.False(controller.IsFrameObserverArmedForTesting);
        if (observer != null) Assert.True(observer.IsDisposed);
    }

    private static void AssertNoFrameRequested(HeadlessTwoWindowFixture fixture)
    {
        Assert.False(fixture.FrameRequested(fixture.WindowA));
        Assert.False(fixture.FrameRequested(fixture.WindowB));
    }

    private sealed class FakeWindowKeyObserver(Window window, Action onResignKey) : IDisposable
    {
        public Window Window { get; } = window;
        public bool IsDisposed { get; private set; }
        public int TriggerCount { get; private set; }

        public void TriggerResignKey()
        {
            if (IsDisposed) return;
            TriggerCount++;
            onResignKey();
        }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class ObserverProbe
    {
        public List<FakeWindowKeyObserver> All { get; } = [];
        public FakeWindowKeyObserver Last => All[^1];

        public IDisposable? Create(Window window, Action onResignKey)
        {
            var observer = new FakeWindowKeyObserver(window, onResignKey);
            All.Add(observer);
            return observer;
        }
    }

    private sealed class HeadlessTwoWindowFixture : IDisposable
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo ApplicationCurrentField =
            typeof(Application).GetField("<Current>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(Application).FullName, "<Current>k__BackingField");
        private static readonly FieldInfo HeadlessActiveField =
            typeof(HeadlessWindowHandle).GetField("_active", PrivateInstance)
            ?? throw new MissingFieldException(typeof(HeadlessWindowHandle).FullName, "_active");
        private static readonly FieldInfo FrameRequestedField =
            typeof(HeadlessWindowHandle).GetField("<FrameRequested>k__BackingField", PrivateInstance)
            ?? throw new MissingFieldException(typeof(HeadlessWindowHandle).FullName, "<FrameRequested>k__BackingField");

        private readonly HeadlessPlatform _platform;
        private readonly UIHost _bootstrapHost;
        private readonly UIHost _hostA;
        private readonly UIHost _hostB;
        private readonly Application? _previousApplication;

        public HeadlessTwoWindowFixture()
        {
            _platform = new HeadlessPlatform();
            _bootstrapHost = AwAppBuilder.Create()
                .UsePlatform(_platform)
                .UseSoftwareRenderer()
                .CreateHost(new Div());

            var lifetime = new DesktopApplicationLifetime(
                _platform,
                new SoftwareRenderBackend(),
                _bootstrapHost.Root.TextEngine);
            var application = new Application();
            typeof(Application).GetField("<Lifetime>k__BackingField", PrivateInstance)!
                .SetValue(application, lifetime);
            application.WindowManager = new DesktopWindowManager(lifetime);
            typeof(Application).GetField("<Styles>k__BackingField", PrivateInstance)!
                .SetValue(application, new List<global::AwAUI.Css.StyleSheet>());
            typeof(Application).GetField("_platformServices", PrivateInstance)!
                .SetValue(application, _bootstrapHost.Platform);

            _previousApplication = Application.Current;
            ApplicationCurrentField.SetValue(null, application);

            WindowA = CreateWindow(out var hostA, out var headlessA);
            _hostA = hostA;
            HeadlessA = headlessA;
            WindowB = CreateWindow(out var hostB, out var headlessB);
            _hostB = hostB;
            HeadlessB = headlessB;
        }

        public Window WindowA { get; }
        public Window WindowB { get; }
        public HeadlessWindowHandle HeadlessA { get; }
        public HeadlessWindowHandle HeadlessB { get; }

        public void SetActiveWithoutNotification(Window window, bool active)
        {
            var headless = ReferenceEquals(window, WindowA) ? HeadlessA : HeadlessB;
            HeadlessActiveField.SetValue(headless, active);
        }

        public bool FrameRequested(Window window)
        {
            var headless = ReferenceEquals(window, WindowA) ? HeadlessA : HeadlessB;
            return (bool)FrameRequestedField.GetValue(headless)!;
        }

        public void ResetFrameRequested()
        {
            FrameRequestedField.SetValue(HeadlessA, false);
            FrameRequestedField.SetValue(HeadlessB, false);
        }

        public void Dispose()
        {
            try { WindowA.Close(); } catch { }
            try { WindowB.Close(); } catch { }
            try { _hostA.Dispose(); } catch { }
            try { _hostB.Dispose(); } catch { }
            try { _bootstrapHost.Dispose(); } catch { }
            ApplicationCurrentField.SetValue(null, _previousApplication);
        }

        private static Window CreateWindow(out UIHost host, out HeadlessWindowHandle headless)
        {
            var window = new Window { Content = new Div() };
            window.Show();
            host = window.Host
                ?? throw new InvalidOperationException("Headless window did not create a UIHost.");
            headless = (HeadlessWindowHandle)host.Window;
            headless.SetClientSize(new global::AwAUI.Size(800f, 600f));
            host.RunFrame();
            return window;
        }
    }
}
