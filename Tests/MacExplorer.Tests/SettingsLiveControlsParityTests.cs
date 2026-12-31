using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Serialization;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SettingsLiveControlsParityTests
{
    [Fact]
    public void DefaultSolid_PreservesImportedImageAndCustomStrength_WithoutReset()
    {
        var settings = new FakeSettingsService();
        var initial = new BackgroundThemeOptions
        {
            Enabled = true,
            PresetId = "",
            ImageFile = "0123456789abcdef0123456789abcdef.png",
            DisplayName = "hero.png",
            Strength = 64,
            TextureStrength = 33
        };
        settings.Set(BackgroundThemeService.SettingKey, JsonSerializer.Serialize(initial, AppJsonContext.Default.BackgroundThemeOptions));
        settings.Set("themed_backdrop_enabled", true);

        using var bg = new BackgroundThemeService(settings, "/virtual/themes");
        var view = CreateView(settings, bgService: bg);

        var page = view.BuildAppearancePageForTest();
        var solidCard = FindByRole<Div>(page, "background-default-solid");
        Assert.NotNull(solidCard.OnClick);

        solidCard.OnClick!(null!);

        Assert.False(bg.Options.Enabled);
        Assert.Equal("0123456789abcdef0123456789abcdef.png", bg.Options.ImageFile);
        Assert.Equal("hero.png", bg.Options.DisplayName);
        Assert.Equal(64, bg.Options.Strength);
        Assert.Equal(33, bg.Options.TextureStrength);
        Assert.False(settings.Get("themed_backdrop_enabled", true));
    }

    [Fact]
    public void DefaultSolid_PreservesPresetTextureStrengthAndImportedImage()
    {
        var settings = new FakeSettingsService();
        var initial = new BackgroundThemeOptions
        {
            Enabled = true,
            PresetId = "cyber-circuit",
            ImageFile = "fedcba9876543210fedcba9876543210.png",
            DisplayName = "custom.webp",
            Strength = 55,
            TextureStrength = 72
        };
        settings.Set(BackgroundThemeService.SettingKey, JsonSerializer.Serialize(initial, AppJsonContext.Default.BackgroundThemeOptions));

        using var bg = new BackgroundThemeService(settings, "/virtual/themes");
        var view = CreateView(settings, bgService: bg);

        var page = view.BuildAppearancePageForTest();
        var solidCard = FindByRole<Div>(page, "background-default-solid");
        solidCard.OnClick!(null!);

        Assert.False(bg.Options.Enabled);
        Assert.Equal("cyber-circuit", bg.Options.PresetId);
        Assert.Equal("fedcba9876543210fedcba9876543210.png", bg.Options.ImageFile);
        Assert.Equal("custom.webp", bg.Options.DisplayName);
        Assert.Equal(55, bg.Options.Strength);
        Assert.Equal(72, bg.Options.TextureStrength);
    }

    [Fact]
    public async Task ChooseBackgroundImage_UsesNativePickerAndOpenReadAsync_AndDisposesStream()
    {
        var settings = new FakeSettingsService();
        using var bg = new BackgroundThemeService(settings, "/virtual/themes");
        var payload = Encoding.UTF8.GetBytes("fake-png-bytes");
        var fakeFile = new FakeReadableStorageFile("sunset.png", payload);
        var picker = new FakeStorageProvider { FilesToReturn = [fakeFile] };

        byte[]? importedBytes = null;
        string? importedName = null;
        var view = CreateView(settings, bgService: bg);
        view.StorageProviderOverride = () => picker;
        view.FeatureAccessTryUseOverride = _ => true;
        view.BackgroundThemeImportOverride = async (_, stream, name, ct) =>
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, ct);
            importedBytes = copy.ToArray();
            importedName = name;
        };

        await view.ChooseBackgroundImageAsync(bg, settings, dark: false);

        Assert.Equal(1, picker.OpenFileCalls);
        Assert.NotNull(picker.LastFileOptions);
        Assert.False(picker.LastFileOptions!.AllowMultiple);
        Assert.NotNull(picker.LastFileOptions.FileTypeFilter);
        Assert.Contains("*.png", picker.LastFileOptions.FileTypeFilter![0].Patterns!);
        Assert.Equal(1, fakeFile.OpenReadCalls);
        Assert.True(fakeFile.Disposed);
        Assert.True(fakeFile.LastStreamDisposed);
        Assert.Equal("sunset.png", importedName);
        Assert.Equal(payload, importedBytes);
        // The import spy consumed fake bytes but did not load real artwork or update Options.
        // Only a successfully loaded service may enable the background flag.
        Assert.False(settings.Get("themed_backdrop_enabled", false));
    }

    [Fact]
    public async Task ChooseBackgroundImage_CancelHasNoSideEffects()
    {
        var settings = new FakeSettingsService();
        settings.Set("themed_backdrop_enabled", false);
        using var bg = new BackgroundThemeService(settings, "/virtual/themes");
        var picker = new FakeStorageProvider { FilesToReturn = [] };
        var importCalled = false;

        var view = CreateView(settings, bgService: bg);
        view.StorageProviderOverride = () => picker;
        view.FeatureAccessTryUseOverride = _ => true;
        view.BackgroundThemeImportOverride = (_, _, _, _) =>
        {
            importCalled = true;
            return Task.CompletedTask;
        };

        await view.ChooseBackgroundImageAsync(bg, settings, dark: false);

        Assert.Equal(1, picker.OpenFileCalls);
        Assert.False(importCalled);
        Assert.False(bg.Options.Enabled);
        Assert.False(settings.Get("themed_backdrop_enabled", true));

        var page = view.BuildAppearancePageForTest();
        var chooseBtn = FindByRole<Div>(page, "background-choose-image");
        Assert.NotNull(chooseBtn.OnClick);
    }

    [Fact]
    public async Task ChooseBackgroundImage_FeatureGated_DoesNotOpenPicker()
    {
        var settings = new FakeSettingsService();
        using var bg = new BackgroundThemeService(settings, "/virtual/themes");
        var picker = new FakeStorageProvider { FilesToReturn = [new FakeReadableStorageFile("blocked.png", [1, 2, 3])] };
        PremiumFeature? requestedFeature = null;

        var view = CreateView(settings, bgService: bg);
        view.StorageProviderOverride = () => picker;
        view.FeatureAccessTryUseOverride = f =>
        {
            requestedFeature = f;
            return false;
        };

        await view.ChooseBackgroundImageAsync(bg, settings, dark: false);

        Assert.Equal(PremiumFeature.BackgroundThemes, requestedFeature);
        Assert.Equal(0, picker.OpenFileCalls);
    }

    [Fact]
    public async Task ChooseBackgroundImage_WhileBusy_DisablesControlsAndIgnoresReentry()
    {
        var settings = new FakeSettingsService();
        using var bg = new BackgroundThemeService(settings, "/virtual/themes");
        var gate = new TaskCompletionSource<IReadOnlyList<IStorageFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var picker = new FakeStorageProvider { OpenFileTaskFactory = _ => gate.Task };

        var view = CreateView(settings, bgService: bg);
        view.StorageProviderOverride = () => picker;
        view.FeatureAccessTryUseOverride = _ => true;

        var inFlight = view.ChooseBackgroundImageAsync(bg, settings, dark: false);

        var busyPage = view.BuildAppearancePageForTest();
        Assert.Null(FindByRole<Div>(busyPage, "background-choose-image").OnClick);
        Assert.Null(FindByRole<Div>(busyPage, "background-default-solid").OnClick);

        // Re-entrant call while busy is ignored
        await view.ChooseBackgroundImageAsync(bg, settings, dark: false);
        Assert.Equal(1, picker.OpenFileCalls);

        gate.SetResult([]);
        await inFlight;

        var idlePage = view.BuildAppearancePageForTest();
        Assert.NotNull(FindByRole<Div>(idlePage, "background-choose-image").OnClick);
        Assert.NotNull(FindByRole<Div>(idlePage, "background-default-solid").OnClick);
    }

    [Fact]
    public void FileTaskConcurrency_ButtonsUpdateLiveBackgroundTaskManager_AndClamp()
    {
        var settings = new FakeSettingsService();
        var manager = new FakeBackgroundTaskManager { MaxConcurrency = 2 };
        var view = CreateView(settings, taskManager: manager);

        var page = view.BuildFilesPageForTest();
        Assert.Equal("2", FindByRole<Span>(page, "file-task-concurrency-value").Attributes["data-value"]);

        FindByRole<Div>(page, "file-task-concurrency-inc").OnClick!(null!);
        Assert.Equal(3, manager.MaxConcurrency);
        Assert.Null(settings.Get("FileTaskConcurrency"));

        page = view.BuildFilesPageForTest();
        FindByRole<Div>(page, "file-task-concurrency-inc").OnClick!(null!);
        Assert.Equal(4, manager.MaxConcurrency);

        page = view.BuildFilesPageForTest();
        Assert.Null(FindByRole<Div>(page, "file-task-concurrency-inc").OnClick);

        FindByRole<Div>(page, "file-task-concurrency-dec").OnClick!(null!);
        page = view.BuildFilesPageForTest();
        FindByRole<Div>(page, "file-task-concurrency-dec").OnClick!(null!);
        page = view.BuildFilesPageForTest();
        FindByRole<Div>(page, "file-task-concurrency-dec").OnClick!(null!);
        Assert.Equal(1, manager.MaxConcurrency);

        page = view.BuildFilesPageForTest();
        Assert.Null(FindByRole<Div>(page, "file-task-concurrency-dec").OnClick);
        Assert.Equal("1", FindByRole<Span>(page, "file-task-concurrency-value").Attributes["data-value"]);
    }

    [Fact]
    public void FileTaskConcurrency_WithoutManager_FallsBackToSettingsService()
    {
        var settings = new FakeSettingsService();
        settings.Set("FileTaskConcurrency", 2);
        var view = CreateView(settings, taskManager: null);

        var page = view.BuildFilesPageForTest();
        FindByRole<Div>(page, "file-task-concurrency-inc").OnClick!(null!);
        Assert.Equal(3, settings.Get("FileTaskConcurrency", 0));

        page = view.BuildFilesPageForTest();
        FindByRole<Div>(page, "file-task-concurrency-dec").OnClick!(null!);
        Assert.Equal(2, settings.Get("FileTaskConcurrency", 0));
    }

    [Fact]
    public void LocalSend_AliasSavesOnBlurAndEnter_NormalizedFromService()
    {
        var settings = new FakeSettingsService();
        var ls = new FakeLocalSendService { Enabled = true };
        var view = CreateView(settings, localSend: ls);

        var page = view.BuildIntegrationsPageForTest();
        var aliasInput = FindByRole<Input>(page, "localsend-alias");
        Assert.NotNull(aliasInput.OnBlur);
        Assert.NotNull(aliasInput.OnSubmit);

        // Blur trims and syncs normalized value from service
        view.SetLocalSendAliasDraftForTest("  Studio Mac  ");
        aliasInput.OnBlur!(null!);
        Assert.Equal("Studio Mac", ls.Alias);
        Assert.Equal("Studio Mac", FindByRole<Input>(view.BuildIntegrationsPageForTest(), "localsend-alias").Value);

        // Blank submit normalizes back to service default
        aliasInput = FindByRole<Input>(view.BuildIntegrationsPageForTest(), "localsend-alias");
        aliasInput.OnSubmit!(null!);
        Assert.Equal(FakeLocalSendService.DefaultAlias, ls.Alias);
        Assert.Equal(FakeLocalSendService.DefaultAlias, FindByRole<Input>(view.BuildIntegrationsPageForTest(), "localsend-alias").Value);

        // Non-empty Enter commit trims and normalizes
        view.CommitLocalSendAliasForTest("  Desk Pro  ");
        Assert.Equal("Desk Pro", ls.Alias);
        Assert.Equal("Desk Pro", FindByRole<Input>(view.BuildIntegrationsPageForTest(), "localsend-alias").Value);
    }

    [Fact]
    public async Task LocalSend_FolderPickerSetsReceiveDirectory_CancelNoOp_AndCapturesError()
    {
        var settings = new FakeSettingsService();
        var ls = new FakeLocalSendService { Enabled = true, ReceiveDirectory = "/virtual/initial" };
        var picker = new FakeStorageProvider { FoldersToReturn = [] };
        var view = CreateView(settings, localSend: ls);
        view.StorageProviderOverride = () => picker;

        // Cancel leaves ReceiveDirectory untouched
        await view.ChooseLocalSendDirectoryAsync(ls);
        Assert.Equal(1, picker.OpenFolderCalls);
        Assert.Equal("/virtual/initial", ls.ReceiveDirectory);

        // Selecting a folder sets ReceiveDirectory and clears status
        picker.FoldersToReturn = [new FakeStorageFolder("received", "/virtual/received")];
        await view.ChooseLocalSendDirectoryAsync(ls);
        Assert.Equal("/virtual/received", ls.ReceiveDirectory);
        var page = view.BuildIntegrationsPageForTest();
        Assert.Equal("/virtual/received", FindByRole<Span>(page, "localsend-directory-text").Attributes["title"]);
        Assert.Null(TryFindByRole<Div>(page, "localsend-status"));

        // Service validation error is surfaced in status
        ls.ReceiveDirectoryValidator = _ => throw new ArgumentException("接收目录不可写");
        picker.FoldersToReturn = [new FakeStorageFolder("readonly", "/virtual/readonly")];
        await view.ChooseLocalSendDirectoryAsync(ls);
        page = view.BuildIntegrationsPageForTest();
        var status = FindByRole<Div>(page, "localsend-status");
        Assert.Equal("接收目录不可写", status.Attributes["data-text"]);
    }

    [Fact]
    public async Task LocalSend_AsyncEnable_BusyDisablesToggle_FailureShowsRetryDisable_AndRetrySucceeds()
    {
        var settings = new FakeSettingsService();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ls = new FakeLocalSendService
        {
            Enabled = true,
            SetEnabledHandler = async enabled =>
            {
                await gate.Task;
                throw new IOException("停止监听失败");
            }
        };
        var view = CreateView(settings, localSend: ls);

        var inFlight = view.SetLocalSendEnabledAsync(ls, false);

        // While busy: toggle and receive button are disabled
        var busyPage = view.BuildIntegrationsPageForTest();
        var toggleHost = FindByRole<Div>(busyPage, "localsend-enable-toggle");
        var toggle = Assert.IsType<CompactSwitchView>(toggleHost.Children[0]);
        Assert.False(toggle.IsEnabled);
        Assert.Null(FindByRole<Div>(busyPage, "localsend-receive").OnClick);

        // Disable fails while service reports Enabled == false -> retry button & error appear
        ls.Enabled = false;
        gate.SetResult();
        await inFlight;

        var errPage = view.BuildIntegrationsPageForTest();
        Assert.Equal("停止监听失败", FindByRole<Div>(errPage, "localsend-status").Attributes["data-text"]);
        var retryBtn = FindByRole<Div>(errPage, "localsend-retry-disable");
        Assert.NotNull(retryBtn.OnClick);
        Assert.Null(FindByRole<Div>(errPage, "localsend-receive").OnClick);

        // Retry disable succeeds -> hides retry button and falls back to ls.LastError
        var retryCalls = 0;
        ls.LastError = null;
        ls.SetEnabledHandler = enabled =>
        {
            retryCalls++;
            Assert.False(enabled);
            ls.Enabled = false;
            return Task.CompletedTask;
        };
        await view.RetryLocalSendDisableAsync(ls);

        Assert.Equal(1, retryCalls);
        var cleanPage = view.BuildIntegrationsPageForTest();
        Assert.Null(TryFindByRole<Div>(cleanPage, "localsend-retry-disable"));
        Assert.Null(TryFindByRole<Div>(cleanPage, "localsend-status"));
    }

    [Fact]
    public void LocalSend_ReceiveButtonDisabledWhenUnavailable_AndEnabledWhenAvailable()
    {
        var settings = new FakeSettingsService();
        var openCount = 0;

        // Unavailable: null service
        var viewNoSvc = CreateView(settings, localSend: null);
        viewNoSvc.OnOpenLocalSendReceive = () => openCount++;
        var pageNoSvc = viewNoSvc.BuildIntegrationsPageForTest();
        Assert.Null(FindByRole<Div>(pageNoSvc, "localsend-receive").OnClick);
        Assert.Contains("disabled", FindByRole<Div>(pageNoSvc, "localsend-receive").Class.Text ?? "", StringComparison.Ordinal);

        // Unavailable: disabled service
        var ls = new FakeLocalSendService { Enabled = false, LastError = "端口占用" };
        var viewDisabled = CreateView(settings, localSend: ls);
        viewDisabled.OnOpenLocalSendReceive = () => openCount++;
        var pageDisabled = viewDisabled.BuildIntegrationsPageForTest();
        Assert.Null(FindByRole<Div>(pageDisabled, "localsend-receive").OnClick);
        Assert.Equal("端口占用", FindByRole<Div>(pageDisabled, "localsend-status").Attributes["data-text"]);

        // Available: enabled service
        ls.Enabled = true;
        ls.LastError = null;
        var pageEnabled = viewDisabled.BuildIntegrationsPageForTest();
        var recvBtn = FindByRole<Div>(pageEnabled, "localsend-receive");
        Assert.NotNull(recvBtn.OnClick);
        recvBtn.OnClick!(null!);
        Assert.Equal(1, openCount);
    }

    // ==================== HELPERS & FAKES ====================

    private static AwSettingsView CreateView(
        FakeSettingsService settings,
        BackgroundThemeService? bgService = null,
        IBackgroundTaskManager? taskManager = null,
        ILocalSendService? localSend = null)
    {
        var services = new FakeServiceProvider();
        services.Add<ISettingsService>(settings);
        if (bgService != null) services.Add(bgService);
        if (taskManager != null) services.Add(taskManager);
        if (localSend != null) services.Add(localSend);
        return new AwSettingsView(null!, services, () => { }, initialSection: "general");
    }

    private static T FindByRole<T>(Node root, string role) where T : ElementNode
    {
        var found = TryFindByRole<T>(root, role);
        Assert.NotNull(found);
        return found!;
    }

    private static T? TryFindByRole<T>(Node root, string role) where T : ElementNode
    {
        if (root is T typed && string.Equals(typed.Attributes["data-role"], role, StringComparison.Ordinal))
            return typed;
        if (root is ElementNode element)
        {
            foreach (var child in element.Children)
            {
                var hit = TryFindByRole<T>(child, role);
                if (hit != null) return hit;
            }
        }
        return null;
    }

    private sealed class FakeServiceProvider : IServiceProvider
    {
        private readonly Dictionary<Type, object> _map = [];

        public void Add<T>(T instance) where T : class => _map[typeof(T)] = instance;

        public object? GetService(Type serviceType) => _map.TryGetValue(serviceType, out var svc) ? svc : null;
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;

        public string? Get(string key) => _store.TryGetValue(key, out var val) ? val : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_store.TryGetValue(key, out var raw)) return defaultValue;
            if (typeof(T) == typeof(string)) return (T)(object)raw;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var b)) return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return (T)(object)i;
            return defaultValue;
        }

        public void Set(string key, string value)
        {
            _store[key] = value;
            SettingChanged?.Invoke(key);
        }

        public void Set<T>(string key, T value)
        {
            _store[key] = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            SettingChanged?.Invoke(key);
        }

        public Dictionary<string, string> GetAll() => new(_store, StringComparer.Ordinal);
    }

    private sealed class FakeBackgroundTaskManager : IBackgroundTaskManager
    {
        public int MaxConcurrency { get; set; } = 2;
        public IReadOnlyList<BackgroundTaskInfo> Tasks { get; } = [];
#pragma warning disable CS0067
        public event Action? TasksChanged;
#pragma warning restore CS0067
        public BackgroundTaskInfo AddTask(string label, Func<Task>? onCompleted = null) => throw new NotSupportedException();
        public BackgroundTaskInfo AddTask(string label, BackgroundTaskKind kind, Func<Task>? onCompleted = null, Func<Task>? retryAction = null) => throw new NotSupportedException();
        public void UpdateProgress(string taskId, double progress, string currentFile, string? label = null) { }
        public void CompleteTask(string taskId) { }
        public void FailTask(string taskId, string error, string? errorDetail = null) { }
        public void CancelTask(string taskId) { }
        public void RetryTask(string taskId) { }
        public void MinimizeTask(string taskId) { }
        public void RemoveTask(string taskId) { }
    }

    private sealed class FakeLocalSendService : ILocalSendService
    {
        public const string DefaultAlias = "Default-Mac";
        private string _alias = DefaultAlias;
        private string _receiveDirectory = "/virtual/Downloads";

        public bool Enabled { get; set; } = true;
        public string? LastError { get; set; }
        public int ListeningPort { get; set; } = 53317;
        public Action<string>? ReceiveDirectoryValidator { get; set; }
        public Func<bool, Task>? SetEnabledHandler { get; set; }

        public string Alias
        {
            get => _alias;
            set => _alias = string.IsNullOrWhiteSpace(value) ? DefaultAlias : value.Trim();
        }

        public string ReceiveDirectory
        {
            get => _receiveDirectory;
            set
            {
                ReceiveDirectoryValidator?.Invoke(value);
                _receiveDirectory = value;
            }
        }

        public Func<LocalSendIncomingRequest, CancellationToken, Task<LocalSendReceiveDecision>>? ConfirmReceiveAsync { get; set; }
        public Func<CancellationToken, Task<string?>>? RequestPinAsync { get; set; }

        public Task StartReceivingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopReceivingAsync() => Task.CompletedTask;

        public Task SetEnabledAsync(bool enabled)
        {
            if (SetEnabledHandler != null) return SetEnabledHandler(enabled);
            Enabled = enabled;
            return Task.CompletedTask;
        }

        public Task<LocalSendDevice> ConnectByAddressAsync(string address, int port, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task SendAsync(LocalSendDevice device, IReadOnlyList<string> paths) => Task.CompletedTask;
    }

    private sealed class FakeStorageProvider : IStorageProvider
    {
        public bool CanOpen => true;
        public bool CanSave => false;
        public bool CanPickFolder => true;
        public int OpenFileCalls { get; private set; }
        public int OpenFolderCalls { get; private set; }
        public FilePickerOpenOptions? LastFileOptions { get; private set; }
        public FolderPickerOpenOptions? LastFolderOptions { get; private set; }
        public IReadOnlyList<IStorageFile> FilesToReturn { get; set; } = [];
        public IReadOnlyList<IStorageFolder> FoldersToReturn { get; set; } = [];
        public Func<FilePickerOpenOptions, Task<IReadOnlyList<IStorageFile>>>? OpenFileTaskFactory { get; set; }

        public Task<IReadOnlyList<IStorageFile>> OpenFilePickerAsync(FilePickerOpenOptions options)
        {
            OpenFileCalls++;
            LastFileOptions = options;
            return OpenFileTaskFactory != null ? OpenFileTaskFactory(options) : Task.FromResult(FilesToReturn);
        }

        public Task<IStorageFile?> SaveFilePickerAsync(FilePickerSaveOptions options)
            => Task.FromResult<IStorageFile?>(null);

        public Task<IReadOnlyList<IStorageFolder>> OpenFolderPickerAsync(FolderPickerOpenOptions options)
        {
            OpenFolderCalls++;
            LastFolderOptions = options;
            return Task.FromResult(FoldersToReturn);
        }

        public Task<IStorageFolder?> TryGetFolderFromPathAsync(Uri folderPath) => Task.FromResult<IStorageFolder?>(null);
        public Task<IStorageFile?> TryGetFileFromPathAsync(Uri filePath) => Task.FromResult<IStorageFile?>(null);
    }

    private sealed class FakeReadableStorageFile(string name, byte[] bytes) : IReadableStorageFile
    {
        public string Name { get; } = name;
        public Uri Path { get; } = new($"fake://storage/{Uri.EscapeDataString(name)}");
        public int OpenReadCalls { get; private set; }
        public bool Disposed { get; private set; }
        public bool LastStreamDisposed { get; private set; }

        public Task<Stream> OpenReadAsync()
        {
            OpenReadCalls++;
            Stream stream = new TrackingMemoryStream(bytes, () => LastStreamDisposed = true);
            return Task.FromResult(stream);
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class TrackingMemoryStream(byte[] bytes, Action onDispose) : MemoryStream(bytes, writable: false)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) onDispose();
            base.Dispose(disposing);
        }
    }

    private sealed class FakeStorageFolder(string name, string localPath) : IStorageFolder
    {
        public string Name { get; } = name;
        public Uri Path { get; } = new($"fake://storage/{Uri.EscapeDataString(name)}");
        public string? TryGetLocalPath() => localPath;
        public void Dispose() { }
    }
}
