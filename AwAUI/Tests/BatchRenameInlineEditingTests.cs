using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using Xunit;
using HeadlessPlatform = AwAUI.Headless.HeadlessPlatform;
using HeadlessWindow = AwAUI.Headless.HeadlessWindow;

namespace MacExplorer.AwAUI.Tests;

[Trait("Area", "BatchRename")]
[Collection("AwAUIViewsAndDialogs")]
public sealed class BatchRenameInlineEditingTests : IDisposable
{
    private static readonly Action<Action> SyncUi = static action => action();
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");
    private readonly string _virtualDir = Path.Combine(
        Path.GetTempPath(), $"__awaui-batch-rename-inline-{Guid.NewGuid():N}__");

    public BatchRenameInlineEditingTests()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }
    [Theory]
    [InlineData("switch")]
    [InlineData("blur")]
    [InlineData("enter")]
    [InlineData("escape")]
    public async Task InlineEdit_UsesOriginalCommitAndCancelSemantics(string action)
    {
        using var access = new FeatureAccessScope(allowed: true);
        using var ui = new HeadlessUiFixture();
        var files = CreateInMemoryFiles("alpha-note.txt", "beta-note.txt");
        var spy = new NoRenameBatchService(new BatchRenameService(files));
        var request = new BatchRenameRequest
        {
            Entries = files.Entries,
            Rules = [new BatchRenameRule { Type = BatchRenameRuleType.AddPrefix, PrefixText = "2026_" }],
            Options = new BatchRenameOptions()
        };

        var (modalId, content) = ui.RunOnUi(() => AwBatchRenameDialog.ShowForTest(
            spy, null, null, new InMemorySettings(), files.Entries,
            initialRequest: request, postToUi: null, previewDebounceMs: 150));
        Assert.NotEqual(0, modalId);
        Assert.NotNull(content);
        await AwaitPreviewAsync(content!);
        var host = ui.Owner.Host!;
        var w = (HeadlessWindow)host.Window;
        IEnumerable<Element> All() => Descendants(host.Root.RootElement);
        void Click(Element el)
        {
            var r = el.GetBoundingClientRect();
            var p = new global::AwAUI.Point(r.X+r.Width/2,r.Y+r.Height/2);
            Console.WriteLine($"click {p}");
            foreach(var t in new[]{RawPointerEventType.Down,RawPointerEventType.Up})
                w.SendPointer(new RawPointerEvent(t,PointerType.Mouse,1,p,PointerButtons.Left,t==RawPointerEventType.Down?PointerButtons.Left:PointerButtons.None,KeyModifiers.None,TimeSpan.FromTicks(DateTime.UtcNow.Ticks)));
            host.RunFrame();
        }
        void Frame() => ui.RunOnUi(()=>host.RunFrame());
        Frame();
        ui.RunOnUi(()=>Click(All().First(e=>e.GetAttribute("data-role")=="batch-preview-new")));
        Frame();
        ui.RunOnUi(()=>{
            var i=All().OfType<InputElement>().Single(e=>e.Value=="2026_alpha-note.txt");
            Console.WriteLine($"first focus={i.IsFocused} selection={i.SelectionStart}-{i.SelectionEnd}");
            Assert.True(i.IsFocused);
            Assert.Equal(0,i.SelectionStart);
            Assert.Equal(i.Value.Length,i.SelectionEnd);
            w.TypeText("draft.txt");
            Console.WriteLine($"typed={i.Value}");
            host.RunFrame();
            switch(action)
            {
                case "blur": Click(All().OfType<InputElement>().Single(e=>e.Value=="2026_")); break;
                case "enter": w.TypeKey(PhysicalKey.Enter); break;
                case "escape": w.TypeKey(PhysicalKey.Escape); break;
                default: Click(All().Single(e=>e.GetAttribute("data-role")=="batch-preview-new")); break;
            }
        });
        Frame();
        await AwaitPreviewAsync(content!);
        Frame();
        ui.RunOnUi(()=>{
            Console.WriteLine(string.Join(",",content!.PreviewRows.Select(r=>r.NewName)));
            foreach(var i in All().OfType<InputElement>())Console.WriteLine($"input {i.Value} focus={i.IsFocused} selection={i.SelectionStart}-{i.SelectionEnd}");
            Assert.Equal(action=="escape"?"2026_alpha-note.txt":"draft.txt",content.PreviewRows[0].NewName);
            Assert.False(content.IsClosed);
            Assert.DoesNotContain(All().OfType<InputElement>(),i=>i.Value=="draft.txt");
            if(action=="switch")
            {
                var second = All().OfType<InputElement>().Single(e=>e.Value=="2026_beta-note.txt");
                Assert.True(second.IsFocused);
                Assert.Equal(0,second.SelectionStart);
                Assert.Equal(second.Value.Length,second.SelectionEnd);
            }
        });
        Assert.Equal(0,spy.ExecuteCalls);
        Assert.Equal(0,files.RenameCallCount);
    }
    private static async Task AwaitPreviewAsync(AwBatchRenameDialog.BatchRenameContent content)
    {
        if (content.InFlightPreviewTask is { } task)
            await task;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.True(condition(), "condition did not become true in time");
    }

    private InMemoryLocalFileService CreateInMemoryFiles(params string[] names)
    {
        var entries = names.Select(name => new FileSystemEntry
        {
            FullPath = Path.Combine(_virtualDir, name),
            Name = name,
            Extension = Path.GetExtension(name),
            Size = 128,
            Created = new DateTime(2026, 1, 1),
            LastModified = new DateTime(2026, 1, 2),
            IsDirectory = false
        }).ToArray();
        return new InMemoryLocalFileService(_virtualDir, entries);
    }

    private static IEnumerable<Element> Descendants(Element root)
    {
        yield return root;
        foreach (var child in root.Children)
            foreach (var nested in Descendants(child))
                yield return nested;
    }

    private sealed class FeatureAccessScope : IDisposable
    {
        private readonly FeatureAccessService? _previous;
        private readonly FeatureAccessService _current;

        public FeatureAccessScope(bool allowed)
        {
            _previous = FeatureAccess.Current;
            _current = new FeatureAccessService(subscription: null, store: null, enabled: !allowed);
            FeatureAccess.Current = _current;
        }

        public void Dispose()
        {
            FeatureAccess.Current = _previous;
            _current.Dispose();
        }
    }

    private sealed class NoRenameBatchService(IBatchRenameService inner) : IBatchRenameService
    {
        public int ExecuteCalls { get; private set; }

        public Task<BatchRenamePlan> GeneratePreviewAsync(
            BatchRenameRequest request, CancellationToken cancellationToken = default)
            => inner.GeneratePreviewAsync(request, cancellationToken);

        public List<BatchRenamePreviewItem> GeneratePreview(
            IReadOnlyList<FileSystemEntry> entries, IReadOnlyList<BatchRenameRule> rules)
            => inner.GeneratePreview(entries, rules);

        public Task<BatchRenameResult> ExecuteAsync(
            BatchRenamePlan plan, IProgress<BatchRenameProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => Fail();

        public Task<BatchRenameResult> ExecuteAsync(
            List<BatchRenamePreviewItem> previewItems, IProgress<BatchRenameProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => Fail();

        private Task<BatchRenameResult> Fail()
        {
            ExecuteCalls++;
            throw new InvalidOperationException("Real rename must never execute in visual parity tests.");
        }
    }

    private sealed class InMemorySettings : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.GetValueOrDefault(key);
        public T Get<T>(string key, T defaultValue) => defaultValue;
        public void Set(string key, string value) { _values[key] = value; SettingChanged?.Invoke(key); }
        public void Set<T>(string key, T value) { _values[key] = value?.ToString() ?? ""; SettingChanged?.Invoke(key); }
        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class InMemoryLocalFileService(string root, IReadOnlyList<FileSystemEntry> entries) : IFileService
    {
        private readonly Dictionary<string, FileSystemEntry> _byPath =
            entries.ToDictionary(e => e.FullPath, StringComparer.Ordinal);

        public IReadOnlyList<FileSystemEntry> Entries { get; } = entries;
        public int RenameCallCount { get; private set; }
        public string HomeDirectory => root;
        public string RootDirectory => root;
        public string TrashDirectory => Path.Combine(root, ".Trash");
        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult(_byPath.GetValueOrDefault(path));
        public Task<bool> ExistsAsync(string path) => Task.FromResult(_byPath.ContainsKey(path));
        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(
            string path, CancellationToken cancellationToken = default) => Task.FromResult(Entries);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return Entries;
        }

        public Task RenameAsync(string path, string newName)
        {
            RenameCallCount++;
            throw new InvalidOperationException("Real filesystem rename is forbidden in visual parity tests.");
        }

        public Task<string> CreateFolderAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool moveToTrash = true) => throw new NotSupportedException();
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => throw new NotSupportedException();
        public Task CopyAsync(string sourcePath, string destinationDirectory) => throw new NotSupportedException();
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? root;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => [root];
        public Task DeletePermanentlyAsync(string path) => throw new NotSupportedException();
        public Task EmptyTrashAsync() => throw new NotSupportedException();
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class HeadlessUiFixture : IDisposable
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo ApplicationLifetimeField =
            typeof(Application).GetField("<Lifetime>k__BackingField", PrivateInstance)
            ?? throw new MissingFieldException(typeof(Application).FullName, "<Lifetime>k__BackingField");
        private static readonly FieldInfo ApplicationStylesField =
            typeof(Application).GetField("<Styles>k__BackingField", PrivateInstance)
            ?? throw new MissingFieldException(typeof(Application).FullName, "<Styles>k__BackingField");
        private static readonly FieldInfo ApplicationPlatformServicesField =
            typeof(Application).GetField("_platformServices", PrivateInstance)
            ?? throw new MissingFieldException(typeof(Application).FullName, "_platformServices");
        private static readonly FieldInfo ApplicationCurrentField =
            typeof(Application).GetField("<Current>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(Application).FullName, "<Current>k__BackingField");
        private static readonly FieldInfo AwDispatcherField =
            typeof(Dispatcher).GetField("_awDispatcher", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(Dispatcher).FullName, "_awDispatcher");
        private static readonly FieldInfo UiThreadIdField =
            typeof(Dispatcher).GetField("_uiThreadId", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(Dispatcher).FullName, "_uiThreadId");

        private readonly object? _savedAwDispatcher;
        private readonly int _savedUiThreadId;
        private readonly Application? _previousApplication;
        private readonly global::AwAUI.UI.Window? _previousHostBridgeWindow;
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _ready = new();
        private Exception? _startupError;
        private int _disposed;
        private volatile bool _loopExited;
        private Application? _activeApplication;

        public HeadlessUiFixture()
        {
            _savedAwDispatcher = AwDispatcherField.GetValue(null);
            _savedUiThreadId = (int)(UiThreadIdField.GetValue(null) ?? 0);
            _previousApplication = Application.Current;
            _previousHostBridgeWindow = AwHostBridge.MainWindow;
            _thread = new Thread(RunUiThread) { IsBackground = true, Name = "BatchRenameInlineEditingHeadless" };
            _thread.Start();
            if (!_ready.Wait(TimeSpan.FromSeconds(10)))
            {
                RestoreStatics();
                throw new TimeoutException("Headless UI loop did not start.");
            }
            if (_startupError != null)
            {
                RestoreStatics();
                throw new InvalidOperationException("Headless UI loop failed to start.", _startupError);
            }
        }

        public HeadlessPlatform Platform { get; private set; } = null!;
        public UIHost BootstrapHost { get; private set; } = null!;
        public SoftwareRenderBackend Renderer { get; private set; } = null!;
        public DesktopApplicationLifetime Lifetime { get; private set; } = null!;
        public Application UiApplication { get; private set; } = null!;
        public global::AwAUI.UI.Window Owner { get; private set; } = null!;

        private void RunUiThread()
        {
            try
            {
                Platform = new HeadlessPlatform { DefaultScale = 1.0 };
                Dispatcher.Attach(Platform.Dispatcher);
                Dispatcher.SetUiThread();
                BootstrapHost = AwAppBuilder.Create()
                    .UsePlatform(Platform)
                    .UseSoftwareRenderer()
                    .CreateHost(new Div());
                Renderer = new SoftwareRenderBackend();
                Lifetime = new DesktopApplicationLifetime(Platform, Renderer, BootstrapHost.Root.TextEngine!);
                Lifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                UiApplication = new Application { WindowManager = new DesktopWindowManager(Lifetime) };
                ApplicationLifetimeField.SetValue(UiApplication, Lifetime);
                ApplicationStylesField.SetValue(UiApplication, new List<global::AwAUI.Css.StyleSheet>());
                ApplicationPlatformServicesField.SetValue(UiApplication, BootstrapHost.Platform);
                ApplicationCurrentField.SetValue(null, UiApplication);
                _activeApplication = UiApplication;

                ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
                Owner = new global::AwAUI.UI.Window(new WindowOptions
                {
                    Title = "batch-rename-test-owner",
                    Size = new global::AwAUI.Size(1280, 800),
                    Decorations = WindowDecorations.ExtendClientArea
                })
                {
                    Content = new AwModalOverlay()
                };
                Owner.Show();
                Owner.Host!.RunFrame();
                AwHostBridge.MainWindow = Owner;

                _ready.Set();
                Platform.Run();
            }
            catch (Exception ex)
            {
                _startupError ??= ex;
                _ready.Set();
            }
            finally
            {
                _loopExited = true;
            }
        }

        public T RunOnUi<T>(Func<T> func)
            => Dispatcher.UIThread.InvokeAsync(func).GetAwaiter().GetResult();

        public void RunOnUi(Action action)
            => Dispatcher.UIThread.InvokeAsync(action).GetTask().GetAwaiter().GetResult();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (!_loopExited && Platform != null)
            {
                try
                {
                    var shutdown = Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        AwModalHost.CloseAll();
                        try { if (!Owner.IsClosed) Owner.Close(); } catch { }
                        try { BootstrapHost.Dispose(); } catch { }
                        try { Renderer.Dispose(); } catch { }
                        try { Platform.Exit(); } catch { }
                    }).GetTask();
                    shutdown.Wait(TimeSpan.FromSeconds(5));
                }
                catch
                {
                    try { Platform.Exit(); } catch { }
                }
                _thread.Join(TimeSpan.FromSeconds(5));
            }
            RestoreStatics();
            _ready.Dispose();
        }

        private void RestoreStatics()
        {
            AwDispatcherField.SetValue(null, _savedAwDispatcher);
            UiThreadIdField.SetValue(null, _savedUiThreadId);
            AwHostBridge.MainWindow = _previousHostBridgeWindow;
            if (ReferenceEquals(Application.Current, _activeApplication))
                ApplicationCurrentField.SetValue(null, _previousApplication);
        }
    }
}
