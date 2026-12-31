using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Render;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using Xunit;
using HeadlessWindowHandle = AwAUI.Headless.HeadlessWindow;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class DiskManagementRenderedFocusParityTests
{
    [Fact]
    public void WideClick_AfterRealRender_FocusesNewlySelectedDiskRow()
    {
        using var fixture = CreateDiskFixture();

        var oldRow = FindLiveElement(fixture.Root, "data-disk-identity", "a");
        Assert.NotNull(oldRow);
        Assert.True(oldRow!.Focus());
        Assert.Same(oldRow, fixture.Root.FocusManager.FocusedElement);

        ClickDiskRow(fixture.View, "b");
        fixture.RunFrame();

        Assert.Equal("b", fixture.View.SelectedIdentity);
        var newRow = FindLiveElement(fixture.Root, "data-disk-identity", "b");
        Assert.NotNull(newRow);
        Assert.Same(newRow, fixture.Root.FocusManager.FocusedElement);
        Assert.True(newRow!.IsFocused);
    }

    [Fact]
    public void WideClick_WhenFocusMovesBeforeRender_DoesNotStealFocus()
    {
        var view = CreateDiskView();
        var hostComponent = new DiskHostComponent(view);
        using var fixture = new HeadlessWindowFixture(hostComponent, 1240f, 760f);
        view.SetLayoutWidthForTesting(1024f);
        fixture.RunFrame();

        var oldRow = FindLiveElement(fixture.Root, "data-disk-identity", "a");
        Assert.NotNull(oldRow);
        Assert.True(oldRow!.Focus());

        ClickDiskRow(view, "b");
        var other = hostComponent.OtherRef.Current;
        Assert.NotNull(other);
        Assert.True(other!.Focus());

        fixture.RunFrame();

        Assert.Same(other, fixture.Root.FocusManager.FocusedElement);
    }

    [Fact]
    public void CompactClick_AfterRealRender_FocusesBackButton()
    {
        using var fixture = CreateDiskFixture();

        var selectedRow = FindLiveElement(fixture.Root, "data-disk-identity", "a");
        Assert.NotNull(selectedRow);
        Assert.True(selectedRow!.Focus());

        fixture.View.SetLayoutWidthForTesting(600f);
        fixture.RunFrame();
        Assert.True(fixture.View.IsCompactForTesting);
        Assert.False(fixture.View.IsShowingDetailForTesting);

        ClickDiskRow(fixture.View, "b");
        fixture.RunFrame();

        Assert.True(fixture.View.IsShowingDetailForTesting);
        Assert.Equal("b", fixture.View.SelectedIdentity);
        var focused = fixture.Root.FocusManager.FocusedElement;
        Assert.NotNull(focused);
        Assert.Equal("back", focused!.GetAttribute("data-disk-action"));
        Assert.True(focused.IsFocused);
    }

    [Fact]
    public void CompactBack_AfterRealRender_RestoresFocusToSelectedDiskRow()
    {
        using var fixture = CreateDiskFixture();
        fixture.View.SetLayoutWidthForTesting(600f);
        fixture.RunFrame();

        ClickDiskRow(fixture.View, "b");
        fixture.RunFrame();
        var back = FindLiveElement(fixture.Root, "data-disk-action", "back");
        Assert.NotNull(back);
        Assert.True(back!.IsFocused);

        var backNode = FindVirtualDiv(fixture.View.BuildDetailPaneForTesting(), "data-disk-action", "back");
        Assert.NotNull(backNode?.OnClick);
        backNode!.OnClick!(new PointerEvent("click", false));
        fixture.RunFrame();

        Assert.False(fixture.View.IsShowingDetailForTesting);
        var selectedRow = FindLiveElement(fixture.Root, "data-disk-identity", "b");
        Assert.NotNull(selectedRow);
        Assert.Same(selectedRow, fixture.Root.FocusManager.FocusedElement);
        Assert.True(selectedRow!.IsFocused);
    }

    private static HeadlessDiskFixture CreateDiskFixture()
    {
        var view = CreateDiskView();
        var fixture = new HeadlessWindowFixture(view, 1240f, 760f);
        return new HeadlessDiskFixture(view, fixture);
    }

    private static DiskManagementView CreateDiskView()
    {
        var service = new StaticDiskInformationService(
        [
            CreateDisk("a", "Internal A"),
            CreateDisk("b", "External B")
        ]);
        var view = new DiskManagementView(
            fileList: null,
            navigate: static _ => { },
            diskInfoService: service,
            delayAsync: static (_, token) => Task.Delay(Timeout.Infinite, token),
            uiPostOverride: static action => action());
        var testMounted = typeof(DiskManagementView).GetField(
            "_testMounted",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(DiskManagementView).FullName, "_testMounted");
        testMounted.SetValue(view, true);
        return view;
    }

    private static DiskInfo CreateDisk(string identity, string name) => new()
    {
        Identity = identity,
        Path = $"/Volumes/{identity}",
        Name = name,
        Format = "apfs",
        TotalBytes = 1_000_000_000,
        FreeBytes = 600_000_000,
        AvailableBytes = 600_000_000,
        IsReadOnly = false,
        IsExternal = true,
        CanEject = true
    };

    private static void ClickDiskRow(DiskManagementView view, string identity)
    {
        var row = FindVirtualDiv(view.BuildForTesting(), "data-disk-identity", identity);
        Assert.NotNull(row?.OnClick);
        row!.OnClick!(new PointerEvent("click", false));
    }

    private static Element? FindLiveElement(UIRoot root, string attribute, string value)
        => Descendants(root.RootElement).FirstOrDefault(element =>
            string.Equals(element.GetAttribute(attribute), value, StringComparison.Ordinal));

    private static IEnumerable<Element> Descendants(Element root)
    {
        yield return root;
        foreach (var child in root.Children)
            foreach (var nested in Descendants(child))
                yield return nested;
    }

    private static Div? FindVirtualDiv(Node root, string attribute, string value)
        => VirtualDivs(root).FirstOrDefault(div =>
            string.Equals(div.Attributes[attribute]?.ToString(), value, StringComparison.Ordinal));

    private static IEnumerable<Div> VirtualDivs(Node node)
    {
        if (node is Div div)
            yield return div;
        if (node is ElementNode elementNode)
        {
            foreach (var child in elementNode.Children)
                foreach (var nested in VirtualDivs(child))
                    yield return nested;
            yield break;
        }
        if (node is AwBackdropGlassSurface { Child: { } childNode })
        {
            foreach (var nested in VirtualDivs(childNode))
                yield return nested;
        }
    }

    private sealed class StaticDiskInformationService(IReadOnlyList<DiskInfo> disks) : IDiskInformationService
    {
        public Task<IReadOnlyList<DiskInfo>> GetMountedDisksAsync(CancellationToken cancellationToken)
            => Task.FromResult(disks);
    }

    private sealed class HeadlessDiskFixture : IDisposable
    {
        private readonly HeadlessWindowFixture _fixture;

        public HeadlessDiskFixture(DiskManagementView view, HeadlessWindowFixture fixture)
        {
            View = view;
            _fixture = fixture;
        }

        public DiskManagementView View { get; }
        public UIRoot Root => _fixture.Root;
        public void RunFrame() => _fixture.RunFrame();
        public void Dispose() => _fixture.Dispose();
    }

    private sealed class DiskHostComponent : Component
    {
        public DiskHostComponent(DiskManagementView view) => View = view;

        public DiskManagementView View { get; }
        public Ref<Element> OtherRef { get; } = new();

        protected override Node Build()
        {
            var other = new Div
            {
                Ref = OtherRef,
                TabIndex = 0,
                Style = "width:80px;height:40px;flex-shrink:0;"
            };
            other.Attributes["data-test-other-focus"] = "true";
            return new Div
            {
                Style = "display:flex;flex-direction:row;min-width:0;min-height:0;flex:1;",
                Children = { View, other }
            };
        }
    }

    private sealed class HeadlessWindowFixture : IDisposable
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo ApplicationCurrentField =
            typeof(Application).GetField("<Current>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(Application).FullName, "<Current>k__BackingField");

        private readonly HeadlessPlatform _platform;
        private readonly UIHost _bootstrapHost;
        private readonly UIHost _host;
        private readonly HeadlessWindowHandle _headlessWindow;
        private readonly Application? _previousApplication;

        public HeadlessWindowFixture(Node content, float width = 1240f, float height = 760f)
        {
            _platform = new HeadlessPlatform();
            _bootstrapHost = AwAppBuilder.Create()
                .UsePlatform(_platform)
                .UseSoftwareRenderer()
                .CreateHost(new Div());

            var lifetime = new DesktopApplicationLifetime(
                _platform,
                new SoftwareRenderBackend(),
                _bootstrapHost.Root.TextEngine!);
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

            Window = new Window { Content = content };
            Window.Show();
            _host = Window.Host
                ?? throw new InvalidOperationException("Headless window did not create a UIHost.");
            _headlessWindow = (HeadlessWindowHandle)_host.Window;
            _headlessWindow.SetClientSize(new global::AwAUI.Size(width, height));
            _host.RunFrame();
        }

        public Window Window { get; }
        public UIRoot Root => _host.Root;

        public void RunFrame() => _host.RunFrame();

        public void Dispose()
        {
            try { Window.Close(); } catch { }
            try { _host.Dispose(); } catch { }
            try { _bootstrapHost.Dispose(); } catch { }
            ApplicationCurrentField.SetValue(null, _previousApplication);
        }
    }
}
