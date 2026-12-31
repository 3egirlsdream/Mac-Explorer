using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Styles;
using Xunit;
using ArchiveCompressionLevel = MacExplorer.Models.CompressionLevel;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class CompressDialogParityTests : IDisposable
{
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    private readonly string _tempDir;

    public CompressDialogParityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"macexplorer-compress-dialog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private static Node BuildNode(Component component)
        => (Node)(ComponentBuildMethod.Invoke(component, null)
            ?? throw new InvalidOperationException($"{component.GetType().Name}.Build() returned null."));

    private static List<ElementNode> FlattenElements(Node? root)
    {
        var list = new List<ElementNode>();
        Walk(root, list);
        return list;

        static void Walk(Node? node, List<ElementNode> results)
        {
            if (node == null) return;
            if (node is Component comp)
            {
                Walk(BuildNode(comp), results);
                return;
            }
            if (node is ElementNode el)
            {
                results.Add(el);
                foreach (var child in el.Children)
                    Walk(child, results);
            }
        }
    }

    private static List<string> CollectTexts(Node? root)
    {
        var texts = new List<string>();
        Walk(root, texts);
        return texts;

        static void Walk(Node? node, List<string> results)
        {
            if (node == null) return;
            if (node is Component comp)
            {
                Walk(BuildNode(comp), results);
                return;
            }
            if (node is TextNode tn && !string.IsNullOrEmpty(tn.Text))
                results.Add(tn.Text);
            if (node is Text t && !string.IsNullOrEmpty(t.Content))
                results.Add(t.Content);
            if (node is ElementNode el)
            {
                foreach (var child in el.Children)
                    Walk(child, results);
            }
        }
    }

    private static Input FindInputByRole(Node root, string role)
        => FlattenElements(root)
            .OfType<Input>()
            .Single(el => string.Equals(el.Attributes["data-role"], role, StringComparison.Ordinal));

    private static Div? FindDivByAttribute(Node root, string attr, string value)
        => FlattenElements(root)
            .OfType<Div>()
            .FirstOrDefault(el => string.Equals(el.Attributes[attr], value, StringComparison.Ordinal));

    private static Div RequireDivByAttribute(Node root, string attr, string value)
        => FindDivByAttribute(root, attr, value)
            ?? throw new InvalidOperationException($"Expected Div with {attr}='{value}'.");

    private static void Click(Div button)
    {
        Assert.NotNull(button.OnClick);
        button.OnClick!(null!);
    }

    private static void TypeText(Input input, string value)
    {
        Assert.NotNull(input.OnInput);
        input.OnInput!(new InputEvent("input", value));
    }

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
            if (typeof(T) == typeof(double) && double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
                return (T)(object)d;
            return defaultValue;
        }

        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }

        public void Set<T>(string key, T value)
        {
            _values[key] = value?.ToString() ?? string.Empty;
            SettingChanged?.Invoke(key);
        }

        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class RecordingArchiveService : IArchiveService
    {
        private readonly Func<CompressOptions, Task<string>> _compressHandler;
        public List<CompressOptions> ReceivedOptions { get; } = [];

        public RecordingArchiveService(Func<CompressOptions, Task<string>> compressHandler)
            => _compressHandler = compressHandler;

        public bool IsArchiveFile(string filePath) => false;
        public bool IsEncrypted(string archivePath) => false;

        public Task<IReadOnlyList<FileSystemEntry>> GetArchiveContentsAsync(
            string archivePath, string internalPath = "", string? password = null)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);

        public Task ExtractAsync(
            string archivePath, string destinationPath,
            IProgress<ArchiveProgress>? progress = null,
            CancellationToken ct = default,
            string? password = null)
            => Task.CompletedTask;

        public Task<string> ExtractEntryToTempAsync(string archivePath, string entryKey, string? password = null)
            => Task.FromResult(string.Empty);

        public Task<string> CompressAsync(
            CompressOptions options,
            IProgress<ArchiveProgress>? progress = null,
            CancellationToken ct = default)
        {
            lock (ReceivedOptions)
                ReceivedOptions.Add(options);
            return _compressHandler(options);
        }
    }

    [Fact]
    public void Show_RendersWidth420_ThreeFormats_ThreeLevels_AndZipOnlySensitivePasswordToggle()
    {
        var sourceFile = Path.Combine(_tempDir, "notes.txt");
        var prepared = new CompressOptions
        {
            Format = ArchiveFormat.Zip,
            Level = ArchiveCompressionLevel.Standard,
            ArchiveName = "notes",
            OutputDirectory = _tempDir,
            SourcePaths = [sourceFile]
        };

        var (modalId, content) = AwCompressDialog.ShowForTest(prepared, _ => { });
        Assert.NotEqual(0, modalId);
        Assert.True(AwModalHost.HasOpenModal);

        var entry = Assert.Single(AwModalHost.Snapshot());
        Assert.Equal(420, entry.Width);
        Assert.Equal("压缩文件", entry.Title);

        var overlayNode = BuildNode(new AwModalOverlay());
        var texts = CollectTexts(overlayNode);
        Assert.Contains("压缩文件", texts);
        Assert.Contains("名称", texts);
        Assert.Contains("格式", texts);
        Assert.Contains("ZIP", texts);
        Assert.Contains("tar.gz", texts);
        Assert.Contains("tar.bz2", texts);
        Assert.Contains("压缩级别", texts);
        Assert.Contains("快速", texts);
        Assert.Contains("标准", texts);
        Assert.Contains("最大", texts);
        Assert.Contains("密码（可选）", texts);
        Assert.Contains("取消", texts);
        Assert.Contains("压缩", texts);

        var passwordInput = FindInputByRole(overlayNode, "compress-password-input");
        Assert.Equal("password", passwordInput.InputType);
        Assert.True(passwordInput.IsSensitive);

        // Type secret password and toggle visibility — IsSensitive must remain true and secret must not leak into labels/texts
        const string secret = "S3cr3t!Pass";
        TypeText(passwordInput, secret);
        Click(RequireDivByAttribute(overlayNode, "data-action", "toggle-password-visibility"));

        var shownNode = content.BuildForTest();
        var shownPasswordInput = FindInputByRole(shownNode, "compress-password-input");
        Assert.Equal("text", shownPasswordInput.InputType);
        Assert.True(shownPasswordInput.IsSensitive);
        Assert.Equal("true", RequireDivByAttribute(shownNode, "data-action", "toggle-password-visibility").Attributes["aria-pressed"]);
        Assert.DoesNotContain(secret, CollectTexts(shownNode));
        foreach (var el in FlattenElements(shownNode))
        {
            Assert.NotEqual(secret, el.Attributes["title"]);
            Assert.NotEqual(secret, el.Attributes["aria-label"]);
        }

        // Toggle back to hidden
        Click(RequireDivByAttribute(shownNode, "data-action", "toggle-password-visibility"));
        var hiddenAgain = content.BuildForTest();
        var hiddenPasswordInput = FindInputByRole(hiddenAgain, "compress-password-input");
        Assert.Equal("password", hiddenPasswordInput.InputType);
        Assert.True(hiddenPasswordInput.IsSensitive);

        // Switching to tar.gz and tar.bz2 hides the password section; switching back to ZIP restores it
        Click(RequireDivByAttribute(hiddenAgain, "data-format", nameof(ArchiveFormat.TarGz)));
        var tarGzNode = content.BuildForTest();
        Assert.Null(FindDivByAttribute(tarGzNode, "data-role", "compress-password-section"));
        Assert.Equal("true", RequireDivByAttribute(tarGzNode, "data-format", nameof(ArchiveFormat.TarGz)).Attributes["aria-pressed"]);

        Click(RequireDivByAttribute(tarGzNode, "data-format", nameof(ArchiveFormat.TarBz2)));
        var tarBz2Node = content.BuildForTest();
        Assert.Null(FindDivByAttribute(tarBz2Node, "data-role", "compress-password-section"));

        Click(RequireDivByAttribute(tarBz2Node, "data-format", nameof(ArchiveFormat.Zip)));
        var zipAgainNode = content.BuildForTest();
        Assert.NotNull(FindDivByAttribute(zipAgainNode, "data-role", "compress-password-section"));
        Assert.True(FindInputByRole(zipAgainNode, "compress-password-input").IsSensitive);
    }

    [Fact]
    public void Confirm_ZipSelectsLevelAndPassword_StripsZipExtension_AndPreservesMetadata()
    {
        var source1 = Path.Combine(_tempDir, "a.txt");
        var source2 = Path.Combine(_tempDir, "b.txt");
        var tag = new FileTag("重要", FileTagCatalog.CustomTagColor, FileTagKind.Custom, SortOrder: 1);
        var prepared = new CompressOptions
        {
            Format = ArchiveFormat.Zip,
            Level = ArchiveCompressionLevel.Standard,
            ArchiveName = "initial",
            OutputDirectory = _tempDir,
            SourcePaths = [source1, source2],
            Tag = tag
        };

        CompressOptions? confirmed = null;
        var confirmCalls = 0;
        var cancelCalls = 0;

        var (_, content) = AwCompressDialog.ShowForTest(
            prepared,
            onConfirm: opt => { confirmCalls++; confirmed = opt; },
            onCancel: () => cancelCalls++);

        var tree = content.BuildForTest();
        Assert.Contains("min-width:80px", RequireDivByAttribute(tree, "data-action", "cancel").Style.Text);
        Assert.Contains("min-width:80px", RequireDivByAttribute(tree, "data-action", "confirm").Style.Text);
        TypeText(FindInputByRole(tree, "compress-name-input"), "  bundle.ZIP  ");
        Click(RequireDivByAttribute(tree, "data-level", nameof(ArchiveCompressionLevel.Maximum)));
        TypeText(FindInputByRole(tree, "compress-password-input"), "p@ss 123");

        tree = content.BuildForTest();
        Click(RequireDivByAttribute(tree, "data-action", "confirm"));

        Assert.False(AwModalHost.HasOpenModal);
        Assert.Equal(1, confirmCalls);
        Assert.Equal(0, cancelCalls);
        Assert.NotNull(confirmed);
        Assert.Equal("bundle", confirmed!.ArchiveName);
        Assert.Equal("bundle.zip", confirmed.OutputFileName);
        Assert.Equal(ArchiveFormat.Zip, confirmed.Format);
        Assert.Equal(ArchiveCompressionLevel.Maximum, confirmed.Level);
        Assert.Equal("p@ss 123", confirmed.Password);
        Assert.Equal(_tempDir, confirmed.OutputDirectory);
        Assert.Equal([source1, source2], confirmed.SourcePaths);
        Assert.Equal(tag, confirmed.Tag);
    }

    [Fact]
    public void Confirm_NonZipFormats_StripSelectedFullExtension_AndForceNullPassword()
    {
        var source = Path.Combine(_tempDir, "doc.md");

        // 1. tar.gz: strips full .tar.gz extension and drops password typed in ZIP mode
        CompressOptions? tarGzResult = null;
        var (_, tarGzContent) = AwCompressDialog.ShowForTest(
            new CompressOptions
            {
                Format = ArchiveFormat.Zip,
                Level = ArchiveCompressionLevel.Standard,
                ArchiveName = "doc",
                OutputDirectory = _tempDir,
                SourcePaths = [source],
                Password = "initial-secret"
            },
            onConfirm: opt => tarGzResult = opt);

        var tree = tarGzContent.BuildForTest();
        TypeText(FindInputByRole(tree, "compress-password-input"), "typed-secret");
        Click(RequireDivByAttribute(tree, "data-format", nameof(ArchiveFormat.TarGz)));
        Click(RequireDivByAttribute(tree, "data-level", nameof(ArchiveCompressionLevel.Fast)));
        TypeText(FindInputByRole(tree, "compress-name-input"), "release.v1.TAR.GZ");
        Click(RequireDivByAttribute(tarGzContent.BuildForTest(), "data-action", "confirm"));

        Assert.NotNull(tarGzResult);
        Assert.Equal("release.v1", tarGzResult!.ArchiveName);
        Assert.Equal("release.v1.tar.gz", tarGzResult.OutputFileName);
        Assert.Equal(ArchiveFormat.TarGz, tarGzResult.Format);
        Assert.Equal(ArchiveCompressionLevel.Fast, tarGzResult.Level);
        Assert.Null(tarGzResult.Password);

        // 2. tar.bz2: strips full .tar.bz2 extension and keeps Password null
        CompressOptions? tarBz2Result = null;
        var (_, tarBz2Content) = AwCompressDialog.ShowForTest(
            new CompressOptions
            {
                Format = ArchiveFormat.TarBz2,
                Level = ArchiveCompressionLevel.Standard,
                ArchiveName = "backup.tar.bz2",
                OutputDirectory = _tempDir,
                SourcePaths = [source],
                Password = "should-be-cleared"
            },
            onConfirm: opt => tarBz2Result = opt);

        Click(RequireDivByAttribute(tarBz2Content.BuildForTest(), "data-action", "confirm"));
        Assert.NotNull(tarBz2Result);
        Assert.Equal("backup", tarBz2Result!.ArchiveName);
        Assert.Equal("backup.tar.bz2", tarBz2Result.OutputFileName);
        Assert.Equal(ArchiveFormat.TarBz2, tarBz2Result.Format);
        Assert.Null(tarBz2Result.Password);

        // 3. Switching to tar.gz does NOT strip an unrelated .zip suffix, and exact extension ".tar.gz" is not stripped to empty
        CompressOptions? unrelatedResult = null;
        var (_, unrelatedContent) = AwCompressDialog.ShowForTest(
            new CompressOptions
            {
                Format = ArchiveFormat.TarGz,
                ArchiveName = "archive.zip",
                OutputDirectory = _tempDir,
                SourcePaths = [source]
            },
            onConfirm: opt => unrelatedResult = opt);
        Click(RequireDivByAttribute(unrelatedContent.BuildForTest(), "data-action", "confirm"));
        Assert.Equal("archive.zip", unrelatedResult!.ArchiveName);
        Assert.Equal("archive.zip.tar.gz", unrelatedResult.OutputFileName);

        CompressOptions? exactExtResult = null;
        var (_, exactExtContent) = AwCompressDialog.ShowForTest(
            new CompressOptions
            {
                Format = ArchiveFormat.TarGz,
                ArchiveName = ".tar.gz",
                OutputDirectory = _tempDir,
                SourcePaths = [source]
            },
            onConfirm: opt => exactExtResult = opt);
        Click(RequireDivByAttribute(exactExtContent.BuildForTest(), "data-action", "confirm"));
        Assert.Equal(".tar.gz", exactExtResult!.ArchiveName);
    }

    [Fact]
    public void ValidationErrors_KeepModalOpen_SendNoRequest_AndRecoverAfterFix()
    {
        var sourceFile = Path.Combine(_tempDir, "item.txt");
        var confirmCalls = 0;
        var cancelCalls = 0;
        CompressOptions? confirmed = null;

        var (_, content) = AwCompressDialog.ShowForTest(
            new CompressOptions
            {
                Format = ArchiveFormat.Zip,
                ArchiveName = "item",
                OutputDirectory = _tempDir,
                SourcePaths = [sourceFile]
            },
            onConfirm: opt => { confirmCalls++; confirmed = opt; },
            onCancel: () => cancelCalls++);

        var invalidChar = Path.GetInvalidFileNameChars()[0];
        foreach (var badName in new[] { "", "   ", ".", "..", "bad/name", $"bad{invalidChar}name" })
        {
            var tree = content.BuildForTest();
            TypeText(FindInputByRole(tree, "compress-name-input"), badName);
            Click(RequireDivByAttribute(tree, "data-action", "confirm"));

            Assert.True(AwModalHost.HasOpenModal);
            Assert.Equal(0, confirmCalls);
            Assert.Equal(0, cancelCalls);
            Assert.Contains("请输入有效的压缩包名称。", CollectTexts(content.BuildForTest()));
        }

        // Recover with a valid name
        var validTree = content.BuildForTest();
        TypeText(FindInputByRole(validTree, "compress-name-input"), "recovered");
        Click(RequireDivByAttribute(validTree, "data-action", "confirm"));

        Assert.False(AwModalHost.HasOpenModal);
        Assert.Equal(1, confirmCalls);
        Assert.Equal(0, cancelCalls);
        Assert.Equal("recovered", confirmed!.ArchiveName);

        // Output directory inside source directory keeps modal open and triggers no request
        var sourceDir = Path.Combine(_tempDir, "source_folder");
        var nestedDir = Path.Combine(sourceDir, "nested");
        Directory.CreateDirectory(nestedDir);

        foreach (var badOutputDir in new[] { sourceDir, nestedDir })
        {
            var insideConfirmCalls = 0;
            var (_, insideContent) = AwCompressDialog.ShowForTest(
                new CompressOptions
                {
                    Format = ArchiveFormat.Zip,
                    ArchiveName = "archive",
                    OutputDirectory = badOutputDir,
                    SourcePaths = [sourceDir]
                },
                onConfirm: _ => insideConfirmCalls++);

            Click(RequireDivByAttribute(insideContent.BuildForTest(), "data-action", "confirm"));
            Assert.True(AwModalHost.HasOpenModal);
            Assert.Equal(0, insideConfirmCalls);
            Assert.Contains("无法将压缩包保存到待压缩的文件夹内。", CollectTexts(insideContent.BuildForTest()));
            AwModalHost.CloseAll();
        }
    }

    [Fact]
    public void CancelAndDismiss_FireCancelCallbackOnce_AndStartNoArchiveTask()
    {
        var source = Path.Combine(_tempDir, "alpha.txt");

        // 1. Cancel button fires onCancel once and blocks subsequent cancel/confirm
        var confirmCalls = 0;
        var cancelCalls = 0;
        var (_, cancelContent) = AwCompressDialog.ShowForTest(
            new CompressOptions { ArchiveName = "alpha", OutputDirectory = _tempDir, SourcePaths = [source] },
            onConfirm: _ => confirmCalls++,
            onCancel: () => cancelCalls++);

        Click(RequireDivByAttribute(cancelContent.BuildForTest(), "data-action", "cancel"));
        cancelContent.CancelAndClose();
        cancelContent.HandleDismissed();
        cancelContent.Confirm();

        Assert.False(AwModalHost.HasOpenModal);
        Assert.Equal(0, confirmCalls);
        Assert.Equal(1, cancelCalls);

        // 2. DismissTop (Escape / backdrop / close button) fires onCancel once
        var dismissConfirmCalls = 0;
        var dismissCancelCalls = 0;
        var (_, dismissContent) = AwCompressDialog.ShowForTest(
            new CompressOptions { ArchiveName = "alpha", OutputDirectory = _tempDir, SourcePaths = [source] },
            onConfirm: _ => dismissConfirmCalls++,
            onCancel: () => dismissCancelCalls++);

        AwModalHost.DismissTop();
        dismissContent.HandleDismissed();
        dismissContent.Confirm();

        Assert.False(AwModalHost.HasOpenModal);
        Assert.Equal(0, dismissConfirmCalls);
        Assert.Equal(1, dismissCancelCalls);

        // 3. Legacy entry cancelled -> zero archive calls, zero toasts, zero background tasks
        var fakeArchive = new RecordingArchiveService(opt => Task.FromResult(Path.Combine(opt.OutputDirectory, opt.OutputFileName)));
        var toasts = new List<(string Message, string Type)>();
        var startedTasks = 0;
        var completed = 0;

        var (_, legacyContent) = AwCompressDialog.ShowLegacyForTest(
            fakeArchive,
            [source],
            onCompleted: () => completed++,
            showToast: (msg, kind) => toasts.Add((msg, kind)),
            onTaskStarted: _ => startedTasks++);

        Assert.NotNull(legacyContent);
        Click(RequireDivByAttribute(legacyContent!.BuildForTest(), "data-action", "cancel"));

        Assert.False(AwModalHost.HasOpenModal);
        Assert.Empty(fakeArchive.ReceivedOptions);
        Assert.Empty(toasts);
        Assert.Equal(0, startedTasks);
        Assert.Equal(0, completed);
    }

    [Fact]
    public async Task Confirm_IsNonReentrant_FiresCallbackAndLegacyTaskOnlyOnce()
    {
        var source = Path.Combine(_tempDir, "single.txt");

        // 1. Reusable modal: re-entrant Confirm inside callback + duplicate clicks + Enter only invoke once
        var confirmCalls = 0;
        var cancelCalls = 0;
        AwCompressDialog.CompressModalContent? modalRef = null;
        var (_, content) = AwCompressDialog.ShowForTest(
            new CompressOptions { ArchiveName = "single", OutputDirectory = _tempDir, SourcePaths = [source] },
            onConfirm: _ =>
            {
                confirmCalls++;
                modalRef?.Confirm();
                modalRef?.CancelAndClose();
            },
            onCancel: () => cancelCalls++);
        modalRef = content;

        var entry = Assert.Single(AwModalHost.Snapshot());
        var confirmBtn = RequireDivByAttribute(content.BuildForTest(), "data-action", "confirm");
        Click(confirmBtn);
        Click(confirmBtn);
        entry.OnEnterConfirm?.Invoke();
        content.HandleDismissed();

        Assert.False(AwModalHost.HasOpenModal);
        Assert.Equal(1, confirmCalls);
        Assert.Equal(0, cancelCalls);

        // 2. Legacy entry: duplicate confirm only invokes CompressAsync once
        var fakeArchive = new RecordingArchiveService(opt => Task.FromResult(Path.Combine(opt.OutputDirectory, opt.OutputFileName)));
        var tasks = new List<Task>();
        var (_, legacyContent) = AwCompressDialog.ShowLegacyForTest(
            fakeArchive,
            [source],
            onTaskStarted: t => tasks.Add(t));

        var legacyEntry = Assert.Single(AwModalHost.Snapshot());
        var legacyConfirmBtn = RequireDivByAttribute(legacyContent!.BuildForTest(), "data-action", "confirm");
        Click(legacyConfirmBtn);
        Click(legacyConfirmBtn);
        legacyEntry.OnEnterConfirm?.Invoke();

        var task = Assert.Single(tasks);
        await task;
        Assert.Single(fakeArchive.ReceivedOptions);
    }

    [Fact]
    public void PrepareOptions_ReadsArchivePreferencesDefaultFormat_AndMatchesLegacyNamingRules()
    {
        var settings = new FakeSettingsService();

        var singleFile = Path.Combine(_tempDir, "report.v2.txt");
        var dotFile = Path.Combine(_tempDir, ".env");
        var folderWithDot = Path.Combine(_tempDir, "my.project");
        var secondFile = Path.Combine(_tempDir, "other.txt");
        Directory.CreateDirectory(folderWithDot);

        // Default (unset) -> Zip; single file strips final extension
        var fileOpts = AwCompressDialog.PrepareOptions([singleFile], settings);
        Assert.NotNull(fileOpts);
        Assert.Equal(ArchiveFormat.Zip, fileOpts!.Format);
        Assert.Equal(ArchiveCompressionLevel.Standard, fileOpts.Level);
        Assert.Equal("report.v2", fileOpts.ArchiveName);
        Assert.Equal(_tempDir, fileOpts.OutputDirectory);

        // Single dotfile keeps full name (never empty)
        var dotOpts = AwCompressDialog.PrepareOptions([dotFile], settings);
        Assert.NotNull(dotOpts);
        Assert.Equal(".env", dotOpts!.ArchiveName);

        // Single directory keeps full directory name including dot (with or without trailing separator)
        settings.Set(ArchivePreferences.DefaultFormat, nameof(ArchiveFormat.TarGz));
        var dirOpts = AwCompressDialog.PrepareOptions([folderWithDot + Path.DirectorySeparatorChar], settings);
        Assert.NotNull(dirOpts);
        Assert.Equal(ArchiveFormat.TarGz, dirOpts!.Format);
        Assert.Equal("my.project", dirOpts.ArchiveName);
        Assert.Equal(_tempDir, dirOpts.OutputDirectory);

        // Multi-select uses parent directory name and honors TarBz2 preference
        settings.Set(ArchivePreferences.DefaultFormat, nameof(ArchiveFormat.TarBz2));
        var multiOpts = AwCompressDialog.PrepareOptions([singleFile, secondFile], settings);
        Assert.NotNull(multiOpts);
        Assert.Equal(ArchiveFormat.TarBz2, multiOpts!.Format);
        Assert.Equal(Path.GetFileName(_tempDir), multiOpts.ArchiveName);
        Assert.Equal(_tempDir, multiOpts.OutputDirectory);

        // Invalid setting falls back to Zip; empty/relative paths return null without opening modal
        settings.Set(ArchivePreferences.DefaultFormat, "NotAFormat");
        Assert.Equal(ArchiveFormat.Zip, AwCompressDialog.PrepareOptions([singleFile], settings)!.Format);
        Assert.Null(AwCompressDialog.PrepareOptions([], settings));
        Assert.Null(AwCompressDialog.PrepareOptions(["relative.txt"], settings));
        Assert.Equal(0, AwCompressDialog.ShowLegacy(archiveService: null, ["relative.txt"], settings: settings));
        Assert.False(AwModalHost.HasOpenModal);
    }

    [Fact]
    public async Task LegacyCompatEntry_UsesActualReturnedPathInToast_AndSupportsShowDialogAsync()
    {
        var file1 = Path.Combine(_tempDir, "alpha.txt");
        var file2 = Path.Combine(_tempDir, "beta.txt");
        var settings = new FakeSettingsService();
        settings.Set(ArchivePreferences.DefaultFormat, nameof(ArchiveFormat.TarGz));

        var actualDeduplicatedPath = Path.Combine(_tempDir, "renamed_actual 2.tar.gz");
        var fakeArchive = new RecordingArchiveService(_ => Task.FromResult(actualDeduplicatedPath));
        var toasts = new List<(string Message, string Type)>();
        var completed = 0;
        Task? backgroundTask = null;

        var (modalId, content) = AwCompressDialog.ShowLegacyForTest(
            fakeArchive,
            [file1, file2],
            settings: settings,
            onCompleted: () => completed++,
            showToast: (msg, kind) => { lock (toasts) toasts.Add((msg, kind)); },
            onTaskStarted: t => backgroundTask = t);

        Assert.NotEqual(0, modalId);
        Assert.NotNull(content);

        // Keeps legacy compatibility texts expected by ViewsAndDialogsParityTests
        var overlayTexts = CollectTexts(BuildNode(new AwModalOverlay()));
        Assert.Contains("压缩文件", overlayTexts);
        Assert.Contains("开始压缩", overlayTexts);
        Assert.Contains("ZIP", overlayTexts);
        Assert.Contains("tar.gz", overlayTexts);
        Assert.Contains("tar.bz2", overlayTexts);
        Assert.Equal(ArchiveFormat.TarGz, content!.SelectedFormat);

        Click(RequireDivByAttribute(content.BuildForTest(), "data-action", "confirm"));
        Assert.False(AwModalHost.HasOpenModal);
        Assert.NotNull(backgroundTask);
        await backgroundTask!;

        var received = Assert.Single(fakeArchive.ReceivedOptions);
        Assert.Equal(ArchiveFormat.TarGz, received.Format);
        Assert.Null(received.Password);
        Assert.Equal(1, completed);
        Assert.Contains(toasts, t => t.Message == "正在后台压缩…" && t.Type == "info");
        Assert.Contains(toasts, t => t.Message == "已创建 renamed_actual 2.tar.gz" && t.Type == "success");

        // Verify ShowDialogAsync cancellation resolves null cleanly
        using var cts = new CancellationTokenSource();
        var dialogTask = AwCompressDialog.ShowDialogAsync(
            new CompressOptions { ArchiveName = "async_test", OutputDirectory = _tempDir, SourcePaths = [file1] },
            cts.Token);
        Assert.True(AwModalHost.HasOpenModal);
        cts.Cancel();
        Assert.Null(await dialogTask);
        Assert.False(AwModalHost.HasOpenModal);
    }
}
