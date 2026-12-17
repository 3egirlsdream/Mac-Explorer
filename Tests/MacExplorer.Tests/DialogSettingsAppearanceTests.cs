using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "Window")]
public sealed class DialogSettingsAppearanceTests
{
    [AvaloniaTheory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    public void AllWindowKindsInheritOneOutlineWithoutChangingContentInsets(bool dark)
    {
        foreach (var window in new AppWindow[] { new AppWindow(), new DialogWindow(), new ToolWindow(),
                     new AppWindow { Classes = { "file-delivery" }, ExtendContentToTop = true } })
        {
            var body = new Border();
            window.Content = body;
            window.Width = 440;
            window.Height = 260;
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            window.Show();
            try
            {
                window.UpdateLayout();
                var borders = window.GetVisualDescendants().OfType<Border>().ToArray();
                var frame = borders.Single(x => x.Name == "WindowFrame");
                var outline = borders.Single(x => x.Name == "WindowOutline");
                Assert.Equal(new Thickness(0), frame.BorderThickness);
                Assert.Equal(new Thickness(0.5), outline.BorderThickness);
                Assert.Equal(frame.CornerRadius, outline.CornerRadius);
                Assert.False(outline.IsHitTestVisible);
                AssertResourceColor(window, "WindowBorderBrush", outline.BorderBrush);
                Assert.Equal(0, body.TranslatePoint(default, window)!.Value.X);
                if (window.ExtendContentToTop)
                    Assert.Equal(44, body.TranslatePoint(default, window)!.Value.Y);
                window.WindowState = WindowState.Maximized;
                Assert.True(outline.IsVisible);
                Assert.Equal(new CornerRadius(14), frame.CornerRadius);
                window.WindowState = WindowState.FullScreen;
                Assert.False(outline.IsVisible);
                Assert.Equal(new CornerRadius(0), frame.CornerRadius);
                window.WindowState = WindowState.Normal;
                Assert.True(outline.IsVisible);
                Assert.Equal(new CornerRadius(14), frame.CornerRadius);
            }
            finally { window.Close(); }
        }
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    public void FullHeightDialogKeepsSurfacesToTopAndChromeTransparent(bool dark)
    {
        var rail = new Border { Width = 220, BorderThickness = new Thickness(0, 0, 1, 0) };
        rail.Bind(Border.BackgroundProperty, rail.GetResourceObservable("TitleBarBackgroundBrush"));
        rail.Bind(Border.BorderBrushProperty, rail.GetResourceObservable("DialogDividerBrush"));
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("220,*") };
        body.Children.Add(rail);
        var window = new DialogWindow { FullHeightContent = true, Content = body, Width = 820, Height = 620,
            Title = "Remote", RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
        window.Show();
        try
        {
            window.UpdateLayout();
            var frame = window.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "WindowFrame");
            AssertResourceColor(window, "DialogContentBrush", frame.Background);
            Assert.Equal(new Point(0, 0), body.TranslatePoint(default, window));
            Assert.Equal(window.ClientSize.Height, rail.Bounds.Height);
            var title = window.GetVisualDescendants().OfType<WindowTitleBar>().Single();
            Assert.False(title.FindControl<TextBlock>("TitleText")!.IsVisible);
            Assert.Equal(Colors.Transparent, ((ISolidColorBrush)title.FindControl<Grid>("TitleBarSurface")!.Background!).Color);
            Assert.True(title.FindControl<Button>("CloseButton")!.IsEnabled);
            Assert.False(title.FindControl<Button>("MinimizeButton")!.IsEnabled);
            Assert.False(title.FindControl<Button>("FullScreenButton")!.IsEnabled);
            window.IsModalInteractionBlocked = true;
            Assert.False(title.FindControl<Button>("CloseButton")!.IsEnabled);
            Assert.True(window.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "ModalTitleBarHitShield").IsVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    public void CompressionDialogUsesSharedContentAndGroupColors(bool dark)
    {
        var dialog = new CompressDialog { RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
        dialog.Show();
        try
        {
            var frame = dialog.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "WindowFrame");
            var group = dialog.GetVisualDescendants().OfType<Border>().First(x => x.Classes.Contains("settings-group"));
            AssertResourceColor(dialog, "DialogContentBrush", frame.Background);
            AssertResourceColor(dialog, "DialogGroupBrush", group.Background);
            var divider = dialog.GetVisualDescendants().OfType<Border>().First(x => x.Classes.Contains("settings-divider"));
            AssertResourceColor(dialog, "DialogDividerBrush", divider.BorderBrush);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact(Explicit = true)]
    public void SettingsGroupKeepsRoundedCornersWhenCombinedWithRowClasses()
    {
        var group = new Border { Classes = { "settings-group" } };
        var groupRow = new Border { Classes = { "settings-group", "settings-row" } };
        var groupCompactRow = new Border { Classes = { "settings-group", "settings-compact-row" } };
        var plainRow = new Border { Classes = { "settings-row" } };
        var plainCompactRow = new Border { Classes = { "settings-compact-row" } };
        var dialog = new DialogWindow
        {
            Content = new StackPanel { Children = { group, groupRow, groupCompactRow, plainRow, plainCompactRow } }
        };
        dialog.Styles.Add((Styles)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://MacExplorer/Views/Dialogs/SettingsStyles.axaml")));
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            Assert.True(dialog.TryFindResource("RadiusLg", dialog.ActualThemeVariant, out var expected));
            var radiusLg = Assert.IsType<CornerRadius>(expected);
            Assert.Equal(radiusLg, group.CornerRadius);
            Assert.Equal(radiusLg, groupRow.CornerRadius);
            Assert.Equal(radiusLg, groupCompactRow.CornerRadius);
            Assert.Equal(new CornerRadius(0), plainRow.CornerRadius);
            Assert.Equal(new CornerRadius(0), plainCompactRow.CornerRadius);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact(Explicit = true)]
    public void SmallDialogReservesButtonsAndMainWindowKeepsTitleBar()
    {
        var body = new Border();
        var window = new DialogWindow { Content = body, Width = 440, Height = 230 };
        window.Show();
        try { Assert.Equal(44, body.TranslatePoint(default, window)!.Value.Y); }
        finally { window.Close(); }
        var main = new AppWindow { Content = new Border(), Width = 440, Height = 230, Title = "Main" };
        main.Show();
        try
        {
            Assert.False(main.ExtendContentToTop);
            Assert.True(main.GetVisualDescendants().OfType<WindowTitleBar>().Single().FindControl<TextBlock>("TitleText")!.IsVisible);
        }
        finally { main.Close(); }
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Area", "Remote")]
    public void SingleConnectionDraftSurvivesProtocolSwitchingAndOnlySavePersists()
    {
        using var fixture = new RemoteFixture();
        fixture.Service.SaveServer(new RemoteServerInfo { Id = "first", Host = "first.test" });
        var dialog = new RemoteConnectionDialog(fixture.Service.GetSavedServers()[0]) { Width = 400, Height = 400 };
        dialog.Show(); Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.Null(dialog.FindControl<ListBox>("SavedServersList"));
            var host = dialog.FindControl<TextBox>("HostBox")!;
            Assert.Equal("first.test", host.Text);
            host.Text = "edited.test";
            dialog.FindControl<TextBox>("PortBox")!.Text = "invalid port draft";
            var protocol = dialog.FindControl<ComboBox>("ServiceTypeBox")!;
            protocol.SelectedIndex = 2;
            host.Text = "https://dav.example.test/共享%20Files/";
            Assert.False(dialog.FindControl<Border>("PortRow")!.IsVisible);
            Assert.False(dialog.FindControl<Border>("DefaultPathRow")!.IsVisible);
            protocol.SelectedIndex = 0;
            Assert.Equal("edited.test", host.Text);
            Assert.Equal("invalid port draft", dialog.FindControl<TextBox>("PortBox")!.Text);
            Assert.Equal("first.test", fixture.Service.GetSavedServers()[0].Host);
            protocol.SelectedIndex = 2;
            Assert.Equal("https://dav.example.test/共享%20Files/", host.Text);
            dialog.UpdateLayout();
            foreach (var name in new[] { "SaveButton", "ConnectButton" })
            {
                var button = dialog.FindControl<Button>(name)!;
                var origin = button.TranslatePoint(default, dialog)!.Value;
                Assert.True(origin.Y >= 0 && origin.Y + button.Bounds.Height <= dialog.ClientSize.Height);
                Assert.True(origin.X >= 0 && origin.X + button.Bounds.Width <= dialog.ClientSize.Width);
            }
            Click(dialog, "SaveButton");
            var saved = Assert.Single(fixture.Service.GetSavedServers());
            Assert.Equal("first", saved.Id);
            Assert.Equal(RemoteServiceType.WebDav, saved.ServiceType);
            Assert.Equal(443, saved.Port);
            Assert.Contains("%20Files/", saved.WebDavUrl);
            Assert.False(dialog.Connected);
            Assert.False(dialog.IsVisible);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Area", "Remote")]
    public void NewConnectionStartsEmptyAndDiscardedDraftDoesNotPersist()
    {
        using var fixture = new RemoteFixture();
        var dialog = new RemoteConnectionDialog(); dialog.Show(); Dispatcher.UIThread.RunJobs();
        Assert.Null(dialog.FindControl<Border>("SavedServersPanel"));
        dialog.FindControl<TextBox>("HostBox")!.Text = "unsaved.test";
        dialog.Close();
        Assert.Empty(fixture.Service.GetSavedServers());
        dialog = new RemoteConnectionDialog(); dialog.Show(); Dispatcher.UIThread.RunJobs();
        try { Assert.True(string.IsNullOrEmpty(dialog.FindControl<TextBox>("HostBox")!.Text)); }
        finally { dialog.Close(); }
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Area", "Remote")]
    public void PendingConnectionBlocksEditingAndFailureOrCloseKeepsSavedState(bool close)
    {
        using var fixture = new RemoteFixture(pendingConnection: true);
        var pending = fixture.Pending!;
        var dialog = new RemoteConnectionDialog(); dialog.Show(); Dispatcher.UIThread.RunJobs();
        try
        {
            dialog.FindControl<TextBox>("HostBox")!.Text = "connection.test";
            Click(dialog, "ConnectButton");
            Assert.False(dialog.FindControl<Button>("SaveButton")!.IsEnabled);
            Assert.False(dialog.FindControl<ComboBox>("ServiceTypeBox")!.IsEnabled);
            Assert.False(dialog.FindControl<StackPanel>("ServiceParametersHost")!.IsEnabled);
            Click(dialog, "ConnectButton");
            Assert.Equal(1, pending.Attempts);
            if (close)
            {
                dialog.Close();
                Assert.True(pending.Token.IsCancellationRequested);
            }
            else
            {
                pending.Completion.SetException(new InvalidOperationException("fixture connection failure"));
                Dispatcher.UIThread.RunJobs();
                Assert.True(dialog.FindControl<Button>("SaveButton")!.IsEnabled);
                Assert.True(dialog.FindControl<ComboBox>("ServiceTypeBox")!.IsEnabled);
                Assert.Equal("connection.test", dialog.FindControl<TextBox>("HostBox")!.Text);
                dialog.UpdateLayout();
                Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("fixture connection failure") == true);
            }
            Assert.Empty(fixture.Service.GetSavedServers());
        }
        finally { dialog.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Area", "Remote")]
    public void SuccessfulConnectionSavesAndClosesWithExistingResultContract()
    {
        using var fixture = new RemoteFixture(pendingConnection: true);
        var dialog = new RemoteConnectionDialog(); dialog.Show(); Dispatcher.UIThread.RunJobs();
        using var client = new Renci.SshNet.SftpClient("fixture.test", "fixture", "fixture");
        try
        {
            dialog.FindControl<TextBox>("HostBox")!.Text = "fixture.test";
            Click(dialog, "ConnectButton");
            fixture.Pending!.Completion.SetResult(client);
            Dispatcher.UIThread.RunJobs();
            Assert.False(dialog.IsVisible);
            Assert.True(dialog.Connected);
            var saved = Assert.Single(fixture.Service.GetSavedServers());
            Assert.Equal(dialog.Result!.Id, saved.Id);
            Assert.Equal(RemoteServiceType.Sftp, saved.ServiceType);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(640)]
    [InlineData(900)]
    [Trait("Area", "Network")]
    public void SmbParametersAndProtocolDraftsRemainUsableAtBothSizes(int width)
    {
        using var fixture = new RemoteFixture();
        var dialog = new RemoteConnectionDialog(new RemoteServerInfo { ServiceType = RemoteServiceType.Smb, Host = "nas.local", Port = 445,
            Username = "fixture", ShareName = "共享 Files", Domain = "WORKGROUP" })
            { Width = width, Height = 680 };
        dialog.Show(); Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.True(dialog.FindControl<Border>("SmbParameters")!.IsVisible);
            Assert.False(dialog.FindControl<Border>("AuthMethodPanel")!.IsVisible);
            Assert.Equal("445", dialog.FindControl<TextBox>("PortBox")!.Text);
            dialog.FindControl<TextBox>("ShareBox")!.Text = "long shared folder 中文";
            var type = dialog.FindControl<ComboBox>("ServiceTypeBox")!;
            type.SelectedIndex = 0;
            Assert.Equal("22", dialog.FindControl<TextBox>("PortBox")!.Text);
            type.SelectedIndex = 1;
            Assert.Equal("long shared folder 中文", dialog.FindControl<TextBox>("ShareBox")!.Text);
            Assert.Equal("WORKGROUP", dialog.FindControl<TextBox>("DomainBox")!.Text);
            dialog.UpdateLayout();
            foreach (var name in new[] { "SaveButton", "ConnectButton" })
            {
                var button = dialog.FindControl<Button>(name)!;
                var point = button.TranslatePoint(default, dialog)!.Value;
                Assert.True(point.X >= 0 && point.X + button.Bounds.Width <= dialog.ClientSize.Width);
                Assert.True(point.Y + button.Bounds.Height <= dialog.ClientSize.Height);
            }
            Assert.Empty(fixture.Service.GetSavedServers());
        }
        finally { dialog.Close(); }
    }

    private sealed class PendingRemoteService(RemoteConnectionService inner) : IRemoteConnectionService
    {
        public TaskCompletionSource<Renci.SshNet.SftpClient> Completion { get; } = new();
        public CancellationToken Token { get; private set; }
        public int Attempts { get; private set; }
        public Func<SftpHostKey, CancellationToken, Task<bool>>? ConfirmHostKeyAsync { get; set; }
        public Func<RemoteServerInfo, CancellationToken, Task<(string Passphrase, bool Remember)?>>? RequestPrivateKeyPassphraseAsync { get; set; }
        public string? CredentialLoadError => null;
        public SftpHostKey? GetTrustedHostKey(string host, int port) => null;
        public void ForgetHostKey(string host, int port) { }
        public void RetryCredentialMigration() { }
        public Task<Renci.SshNet.SftpClient> GetOrConnectAsync(RemoteServerInfo server, CancellationToken ct = default) => ConnectAsync(server, ct);
        public Task<Renci.SshNet.SftpClient> ConnectAsync(RemoteServerInfo server, CancellationToken ct = default)
        {
            Attempts++; Token = ct;
            ct.Register(() => Completion.TrySetCanceled(ct));
            return Completion.Task;
        }
        public void Disconnect(string id) { }
        public void DisconnectAll() { }
        public bool IsConnected(string id) => false;
        public Renci.SshNet.SftpClient? GetClient(string id) => null;
        public IReadOnlyList<RemoteServerInfo> GetSavedServers() => inner.GetSavedServers();
        public void SaveServer(RemoteServerInfo server) => inner.SaveServer(server);
        public void RemoveServer(string id) => inner.RemoveServer(id);
        public event EventHandler<string>? ConnectionLost { add { } remove { } }
        public event EventHandler<string>? Reconnecting { add { } remove { } }
        public event EventHandler<string>? ReconnectFailed { add { } remove { } }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void PluginFormNumericUpDownPreservesAllRoundedCorners(bool dark)
    {
        var theme = new FluentTheme();
        var comp = (IStyle)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml"));
        Application.Current!.Styles.Insert(0, theme);
        Application.Current!.Styles.Add(comp);
        try
        {
            var schema = new MacExplorer.PluginSdk.PluginFormSchema
            {
                Title = "导出设置",
                Fields =
                [
                    new MacExplorer.PluginSdk.PluginFormField
                    {
                        Id = "quality",
                        Type = "number",
                        Label = "导出 JPEG 质量",
                        Min = 1,
                        Max = 100,
                        Step = 1,
                        Suffix = "%"
                    }
                ]
            };
            var dialog = new PluginFormDialog(schema)
            {
                RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light
            };
            dialog.Show();
            try
            {
                dialog.UpdateLayout();
                var num = dialog.GetVisualDescendants().OfType<NumericUpDown>().Single();
                var spinner = num.GetVisualDescendants().OfType<ButtonSpinner>().Single();
                var borders = spinner.GetVisualDescendants().OfType<Border>().ToList();
                var decrease = spinner.GetVisualDescendants().OfType<RepeatButton>().Single(b => b.Name == "PART_DecreaseButton");
                var presenter = decrease.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
                var textBox = num.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "PART_TextBox");
                var innerBorder = textBox.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderElement");
                var diag = $"num.CR={num.CornerRadius} spinner.CR={spinner.CornerRadius} " +
                    $"borders=[{string.Join(", ", borders.Select(b => $"{b.Name}:{b.CornerRadius}:clip={b.ClipToBounds}:bg={b.Background}"))}] " +
                    $"dec.CR={decrease.CornerRadius} dec.Bg={decrease.Background} pres.CR={presenter.CornerRadius} pres.Bg={presenter.Background} " +
                    $"tb.Bg={textBox.Background} tbBorder.Vis={innerBorder.IsVisible}";
                Assert.True(borders.First().CornerRadius == new CornerRadius(8), diag);
                Assert.True(borders.First().ClipToBounds, diag);
                Assert.True(decrease.CornerRadius == new CornerRadius(0, 8, 8, 0), diag);
                Assert.True(presenter.CornerRadius == new CornerRadius(0, 8, 8, 0), diag);
                Assert.True(presenter.Background is ISolidColorBrush sb && sb.Color == Colors.Transparent, diag);
                Assert.False(innerBorder.IsVisible, diag);
            }
            finally { dialog.Close(); }
        }
        finally
        {
            Application.Current!.Styles.Remove(comp);
            Application.Current!.Styles.Remove(theme);
        }
    }

    private static void AssertResourceColor(Window window, string resourceKey, IBrush? actual)
    {
        Assert.True(window.TryFindResource(resourceKey, window.ActualThemeVariant, out var expected));
        Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(expected).Color,
            Assert.IsAssignableFrom<ISolidColorBrush>(actual).Color);
    }

    private static void Click(Window dialog, string name) => dialog.FindControl<Button>(name)!
        .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    private sealed class RemoteFixture : IDisposable
    {
        private readonly string _root = Path.Combine(RuntimePaths.TestRoot ?? Path.GetTempPath(), "dialog-" + Guid.NewGuid().ToString("N"));
        private readonly IServiceProvider _previous = App.Services;
        private readonly ServiceProvider _provider;
        private readonly FluentTheme _theme = new();
        public RemoteConnectionService Service { get; }
        public PendingRemoteService? Pending { get; }
        public RemoteFixture(bool pendingConnection = false)
        {
            Application.Current!.Styles.Insert(0, _theme);
            Directory.CreateDirectory(_root);
            Service = new RemoteConnectionService(Path.Combine(_root, "servers.json"), new PrivacySecurityFollowupTests.MemoryCredentials());
            Pending = pendingConnection ? new PendingRemoteService(Service) : null;
            _provider = new ServiceCollection().AddSingleton<IRemoteConnectionService>((IRemoteConnectionService?)Pending ?? Service).BuildServiceProvider();
            App.Services = _provider;
        }
        public void Dispose()
        {
            App.Services = _previous;
            Application.Current!.Styles.Remove(_theme);
            _provider.Dispose(); Service.Dispose(); Directory.Delete(_root, true);
        }
    }
}
