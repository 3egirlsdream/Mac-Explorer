using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Trait("Area", "BatchRename")]
[Trait("Kind", "Unit")]
[Collection("AwAUIViewsAndDialogs")]
public sealed class BatchRenameControlUiParityTests : IDisposable
{
    private static readonly Action<Action> SyncUi = static action => action();
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    private readonly string _virtualDir = Path.Combine(
        Path.GetTempPath(),
        $"__awaui-batch-rename-ui-parity-no-disk-{Guid.NewGuid():N}__");

    public BatchRenameControlUiParityTests()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    [Fact]
    public async Task PresetDropdown_DefaultsToCustom_AppliesBuiltInPreset_ResetsOnEdit_AndClosesOnEscape()
    {
        using var access = new FeatureAccessScope(allowed: true);
        var files = CreateInMemoryFiles("alpha.txt", "beta.txt");
        var spy = new NoRenameBatchService(new BatchRenameService(files));
        var settings = new InMemorySettings();

        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            spy, operationService: null, historyService: null, settingsService: settings,
            files.Entries, postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotEqual(0, modalId);
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            var initial = content.BuildForTest();
            var presetTrigger = RequireDivByRole(initial, "batch-preset-dropdown");
            Assert.Equal("combobox", presetTrigger.Attributes["role"]);
            Assert.Equal("false", presetTrigger.Attributes["aria-expanded"]);
            Assert.Contains("自定义", CollectTexts(presetTrigger));
            Assert.Null(FindDivByRole(initial, "batch-dropdown-menu"));

            // Open preset dropdown -> Escape closes dropdown without closing modal
            Click(presetTrigger);
            Assert.Equal("preset", content.OpenDropdownId);
            var opened = content.BuildForTest();
            Assert.Equal("true", RequireDivByRole(opened, "batch-preset-dropdown").Attributes["aria-expanded"]);
            var menu = RequireDivByRole(opened, "batch-dropdown-menu");
            Assert.Equal("preset", menu.Attributes["data-dropdown-id"]);
            var optionLabels = FindDropdownOptions(opened, "preset").Select(o => string.Concat(CollectTexts(o))).ToArray();
            Assert.Equal(new[] { "照片日期编号", "项目编号", "清理下载名称" }, optionLabels);

            Assert.True(content.TryHandleEscape());
            Assert.Null(content.OpenDropdownId);
            Assert.False(content.IsClosed);

            // Re-open and choose "项目编号" preset
            Click(RequireDivByRole(content.BuildForTest(), "batch-preset-dropdown"));
            var projectOption = RequireDropdownOption(content.BuildForTest(), "preset", "项目编号");
            Click(projectOption);
            await AwaitPreviewAsync(content);

            Assert.Null(content.OpenDropdownId);
            Assert.Equal("项目编号", content.SelectedPresetName);
            Assert.Equal(BatchRenameRuleType.Template, content.SelectedRule.Type);
            Assert.Equal(new[] { "项目_001.txt", "项目_002.txt" }, content.PreviewRows.Select(r => r.NewName).ToArray());

            var afterPreset = content.BuildForTest();
            Assert.Contains("项目编号", CollectTexts(RequireDivByRole(afterPreset, "batch-preset-dropdown")));

            // Mutating a rule clears preset selection back to placeholder "自定义"
            content.MutateSelectedRule(r => r.TemplateText = "doc_{n:000}");
            await AwaitPreviewAsync(content);
            Assert.Null(content.SelectedPresetName);
            Assert.Contains("自定义", CollectTexts(RequireDivByRole(content.BuildForTest(), "batch-preset-dropdown")));

            Assert.Equal(0, spy.ExecuteCalls);
            Assert.Equal(0, files.RenameCallCount);
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Fact]
    public async Task RuleTypeDropdown_CoversAllElevenTypes_UpdatesPrefixPreviewWithBlueAccentAndNoGreenPill()
    {
        using var access = new FeatureAccessScope(allowed: true);
        var files = CreateInMemoryFiles("alpha.txt", "beta.txt");
        var spy = new NoRenameBatchService(new BatchRenameService(files));

        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            spy, operationService: null, historyService: null, settingsService: null,
            files.Entries, postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            var initial = content.BuildForTest();
            var ruleTrigger = RequireDivByRole(initial, "batch-rule-type-dropdown");
            Assert.Equal("combobox", ruleTrigger.Attributes["role"]);
            Assert.Contains("替换文本", CollectTexts(ruleTrigger));

            // Open rule type dropdown and verify all 11 rule types
            Click(ruleTrigger);
            var opened = content.BuildForTest();
            var options = FindDropdownOptions(opened, "rule-type");
            Assert.Equal(Enum.GetValues<BatchRenameRuleType>().Length, options.Count);
            Assert.Equal(11, options.Count);

            // Select AddPrefix via dropdown option
            Click(RequireDropdownOption(opened, "rule-type", nameof(BatchRenameRuleType.AddPrefix)));
            await AwaitPreviewAsync(content);
            Assert.Null(content.OpenDropdownId);
            Assert.Equal(BatchRenameRuleType.AddPrefix, content.SelectedRule.Type);

            var prefixView = content.BuildForTest();
            Assert.Contains("添加前缀", CollectTexts(RequireDivByRole(prefixView, "batch-rule-type-dropdown")));
            var prefixInput = RequireInputByRole(prefixView, "batch-prefix-input");
            TypeText(prefixInput, "2026_");
            await AwaitPreviewAsync(content);

            Assert.Equal(new[] { "2026_alpha.txt", "2026_beta.txt" }, content.PreviewRows.Select(r => r.NewName).ToArray());

            // Verify old RenameDiffText parity: blue accent on added "2026_", no green background pill or red strikethrough
            var previewBuilt = content.BuildForTest();
            var newCells = FindDivsByRole(previewBuilt, "batch-preview-new");
            Assert.Equal(2, newCells.Count);

            var accentSpans = newCells
                .SelectMany(cell => FlattenElements(cell).OfType<Span>())
                .Where(s => string.Equals(s.Attributes["data-role"], "batch-diff-accent", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(2, accentSpans.Count);
            foreach (var accent in accentSpans)
            {
                var accentStyle = accent.Style.Text ?? "";
                Assert.Equal("2026_", string.Concat(CollectTexts(accent)));
                Assert.Contains("color:var(--accent)", accentStyle);
                Assert.Contains("font-weight:600", accentStyle);
                Assert.DoesNotContain("background:", accentStyle);
                Assert.DoesNotContain("rgba(32,168,68", accentStyle);
                Assert.DoesNotContain("rgba(52,211,153", accentStyle);
            }

            foreach (var origCell in FindDivsByRole(previewBuilt, "batch-preview-original"))
            {
                foreach (var el in FlattenElements(origCell))
                    Assert.DoesNotContain("line-through", el.Style.Text ?? "");
            }

            // Switch through remaining rule types via dropdown to verify all 11 render cleanly
            foreach (var ruleType in Enum.GetValues<BatchRenameRuleType>())
            {
                Click(RequireDivByRole(content.BuildForTest(), "batch-rule-type-dropdown"));
                Click(RequireDropdownOption(content.BuildForTest(), "rule-type", ruleType.ToString()));
                await AwaitPreviewAsync(content);
                Assert.Equal(ruleType, content.SelectedRule.Type);
                Assert.NotNull(content.BuildForTest());
            }

            Assert.Equal(0, spy.ExecuteCalls);
            Assert.Equal(0, files.RenameCallCount);
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Fact]
    public async Task RegexAndCaseSensitiveCheckboxes_UseCheckboxSemanticsNotToggle_AndMutatePreviewState()
    {
        using var access = new FeatureAccessScope(allowed: true);
        var files = CreateInMemoryFiles("Doc1.txt", "doc2.txt");
        var spy = new NoRenameBatchService(new BatchRenameService(files));

        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            spy, operationService: null, historyService: null, settingsService: null,
            files.Entries, postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            var initial = content.BuildForTest();

            // Must NOT use CompactSwitchView toggle switches in FindReplace editor
            Assert.Empty(FlattenAllComponents(initial).OfType<CompactSwitchView>());

            var regexBox = RequireCheckbox(initial, "useRegex");
            var caseBox = RequireCheckbox(initial, "caseSensitive");
            Assert.Equal("checkbox", regexBox.Attributes["role"]);
            Assert.Equal("false", regexBox.Attributes["aria-checked"]);
            Assert.Equal("checkbox", caseBox.Attributes["role"]);
            Assert.Equal("false", caseBox.Attributes["aria-checked"]);

            // Enter find/replace pattern "doc" -> "file" (case-insensitive initially -> changes both)
            TypeText(RequireInputByRole(initial, "batch-find-input"), "doc");
            TypeText(RequireInputByRole(content.BuildForTest(), "batch-replace-input"), "file");
            await AwaitPreviewAsync(content);
            Assert.Equal(new[] { "file1.txt", "file2.txt" }, content.PreviewRows.Select(r => r.NewName).ToArray());

            // Click case-sensitive checkbox -> only lowercase "doc2.txt" changes
            Click(RequireCheckbox(content.BuildForTest(), "caseSensitive"));
            await AwaitPreviewAsync(content);
            Assert.True(content.SelectedRule.CaseSensitive);
            var afterCase = content.BuildForTest();
            Assert.Equal("true", RequireCheckbox(afterCase, "caseSensitive").Attributes["aria-checked"]);
            Assert.Equal(new[] { "Doc1.txt", "file2.txt" }, content.PreviewRows.Select(r => r.NewName).ToArray());

            // Toggle regex checkbox with Space key and test regex replacement
            var regexBeforeSpace = RequireCheckbox(afterCase, "useRegex");
            PressKey(regexBeforeSpace, " ");
            await AwaitPreviewAsync(content);
            Assert.True(content.SelectedRule.UseRegex);
            Assert.Equal("true", RequireCheckbox(content.BuildForTest(), "useRegex").Attributes["aria-checked"]);

            TypeText(RequireInputByRole(content.BuildForTest(), "batch-find-input"), "\\d+");
            TypeText(RequireInputByRole(content.BuildForTest(), "batch-replace-input"), "99");
            await AwaitPreviewAsync(content);
            Assert.Equal(new[] { "Doc99.txt", "doc99.txt" }, content.PreviewRows.Select(r => r.NewName).ToArray());

            Assert.Equal(0, spy.ExecuteCalls);
            Assert.Equal(0, files.RenameCallCount);
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Fact]
    public async Task FilterAndStepDropdowns_ShowStepForSingleAndMultiRule_AndUpdateDisplayedRows()
    {
        using var access = new FeatureAccessScope(allowed: true);
        var files = CreateInMemoryFiles("alpha.txt", "beta.txt");
        var spy = new NoRenameBatchService(new BatchRenameService(files));
        var initialReq = new BatchRenameRequest
        {
            Entries = files.Entries,
            Rules = [new BatchRenameRule { Type = BatchRenameRuleType.FindReplace, FindText = "alpha", ReplaceText = "ALPHA" }]
        };

        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            spy, operationService: null, historyService: null, settingsService: null,
            files.Entries, initialRequest: initialReq, postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            // 1. Single-rule state: BOTH FilterCombo ("全部项目") and StepCombo ("最终结果") are visible
            var singleRoot = content.BuildForTest();
            var filterTrigger = RequireDivByRole(singleRoot, "batch-filter-dropdown");
            var stepTrigger = RequireDivByRole(singleRoot, "batch-step-dropdown");
            Assert.Contains("全部项目", CollectTexts(filterTrigger));
            Assert.Contains("最终结果", CollectTexts(stepTrigger));
            Assert.Equal(2, FindDivsByRole(singleRoot, "batch-preview-row").Count);

            // Open single-rule StepCombo -> contains "最终结果" and "第 1 步 · 替换文本"
            Click(stepTrigger);
            var stepOpenedSingle = content.BuildForTest();
            var singleStepLabels = FindDropdownOptions(stepOpenedSingle, "preview-step")
                .Select(o => string.Concat(CollectTexts(o)))
                .ToArray();
            Assert.Equal(new[] { "最终结果", "第 1 步 · 替换文本" }, singleStepLabels);

            // Select step 1 in single-rule mode
            Click(RequireDropdownOption(stepOpenedSingle, "preview-step", "1"));
            Assert.Equal(1, content.StepIndex);
            var afterStep1Single = content.BuildForTest();
            Assert.Equal("第 1 步结果", string.Concat(CollectTexts(RequireSpanByRole(afterStep1Single, "batch-preview-name-heading"))));
            Assert.Equal("ALPHA.txt", content.PreviewRows[0].DisplayedName);

            // Return to final result ("0")
            Click(RequireDivByRole(afterStep1Single, "batch-step-dropdown"));
            Click(RequireDropdownOption(content.BuildForTest(), "preview-step", "0"));
            Assert.Equal(0, content.StepIndex);
            Assert.Equal("新名称", string.Concat(CollectTexts(RequireSpanByRole(content.BuildForTest(), "batch-preview-name-heading"))));

            // 2. Filter dropdown: select "仅看变化" ("1") -> only alpha.txt row rendered
            Click(RequireDivByRole(content.BuildForTest(), "batch-filter-dropdown"));
            var filterOpened = content.BuildForTest();
            var filterLabels = FindDropdownOptions(filterOpened, "preview-filter")
                .Select(o => string.Concat(CollectTexts(o)))
                .ToArray();
            Assert.Equal(new[] { "全部项目", "仅看变化", "仅看冲突", "仅看失败", "仅看问题" }, filterLabels);

            Click(RequireDropdownOption(filterOpened, "preview-filter", "1"));
            Assert.Equal(1, content.FilterIndex);
            var changedOnlyView = content.BuildForTest();
            Assert.Contains("仅看变化", CollectTexts(RequireDivByRole(changedOnlyView, "batch-filter-dropdown")));
            var visibleRows = FindDivsByRole(changedOnlyView, "batch-preview-row");
            Assert.Single(visibleRows);
            Assert.Equal(files.Entries[0].FullPath, visibleRows[0].Attributes["data-path"]);

            // Restore filter to "全部项目" ("0")
            Click(RequireDivByRole(changedOnlyView, "batch-filter-dropdown"));
            Click(RequireDropdownOption(content.BuildForTest(), "preview-filter", "0"));
            Assert.Equal(0, content.FilterIndex);
            Assert.Equal(2, FindDivsByRole(content.BuildForTest(), "batch-preview-row").Count);

            // 3. Multi-rule state: add AddPrefix + AddSuffix and inspect step 1 vs step 2 vs final
            content.SetSelectedRuleType(BatchRenameRuleType.AddPrefix);
            content.MutateSelectedRule(r => r.PrefixText = "2026_");
            content.AddRule(new BatchRenameRule { Type = BatchRenameRuleType.AddSuffix, SuffixText = "_v2" });
            await AwaitPreviewAsync(content);

            Click(RequireDivByRole(content.BuildForTest(), "batch-step-dropdown"));
            var multiStepOpened = content.BuildForTest();
            var multiStepLabels = FindDropdownOptions(multiStepOpened, "preview-step")
                .Select(o => string.Concat(CollectTexts(o)))
                .ToArray();
            Assert.Equal(new[] { "最终结果", "第 1 步 · 添加前缀", "第 2 步 · 添加后缀" }, multiStepLabels);

            // Step 1 shows prefix only
            Click(RequireDropdownOption(multiStepOpened, "preview-step", "1"));
            Assert.Equal(1, content.StepIndex);
            Assert.Equal(new[] { "2026_alpha.txt", "2026_beta.txt" }, content.PreviewRows.Select(r => r.DisplayedName).ToArray());

            // Step 2 shows prefix + suffix
            Click(RequireDivByRole(content.BuildForTest(), "batch-step-dropdown"));
            Click(RequireDropdownOption(content.BuildForTest(), "preview-step", "2"));
            Assert.Equal(2, content.StepIndex);
            Assert.Equal(new[] { "2026_alpha_v2.txt", "2026_beta_v2.txt" }, content.PreviewRows.Select(r => r.DisplayedName).ToArray());

            // Final shows prefix + suffix
            Click(RequireDivByRole(content.BuildForTest(), "batch-step-dropdown"));
            Click(RequireDropdownOption(content.BuildForTest(), "preview-step", "0"));
            Assert.Equal(0, content.StepIndex);
            Assert.Equal(new[] { "2026_alpha_v2.txt", "2026_beta_v2.txt" }, content.PreviewRows.Select(r => r.DisplayedName).ToArray());

            Assert.Equal(0, spy.ExecuteCalls);
            Assert.Equal(0, files.RenameCallCount);
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Fact]
    public async Task NumberInput_SupportsStepperButtonsAndKeyboard_ClampsBoundaries_AndInvalidValueBlocksExecution()
    {
        using var access = new FeatureAccessScope(allowed: true);
        var files = CreateInMemoryFiles("foo_foo.txt");
        var spy = new NoRenameBatchService(new BatchRenameService(files));
        var initialReq = new BatchRenameRequest
        {
            Entries = files.Entries,
            Rules = [new BatchRenameRule { Type = BatchRenameRuleType.FindReplace, FindText = "foo", ReplaceText = "bar", MatchOccurrence = 0 }]
        };

        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            spy, operationService: null, historyService: null, settingsService: null,
            files.Entries, initialRequest: initialReq, postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);
            Assert.True(content.CanApply);
            Assert.Equal("bar_bar.txt", content.PreviewRows[0].NewName);

            // Stepper Increase: 0 -> 1 (replaces first occurrence only)
            var root0 = content.BuildForTest();
            Click(RequireNumberButton(root0, "matchOccurrence", inc: true));
            await AwaitPreviewAsync(content);
            Assert.Equal(1, content.SelectedRule.MatchOccurrence);
            Assert.Equal("bar_foo.txt", content.PreviewRows[0].NewName);

            // Keyboard ArrowDown: 1 -> 0 -> -1 (replaces last occurrence only)
            PressKey(RequireNumberInput(content.BuildForTest(), "matchOccurrence"), "ArrowDown");
            await AwaitPreviewAsync(content);
            Assert.Equal(0, content.SelectedRule.MatchOccurrence);

            PressKey(RequireNumberInput(content.BuildForTest(), "matchOccurrence"), "ArrowDown");
            await AwaitPreviewAsync(content);
            Assert.Equal(-1, content.SelectedRule.MatchOccurrence);
            Assert.Equal("foo_bar.txt", content.PreviewRows[0].NewName);

            // At lower bound (-1): dec button is disabled & ArrowDown stays clamped at -1
            var atLowerBound = content.BuildForTest();
            var decAtMin = RequireNumberButton(atLowerBound, "matchOccurrence", inc: false);
            Assert.Equal("true", decAtMin.Attributes["aria-disabled"]);
            Assert.Null(decAtMin.OnClick);
            PressKey(RequireNumberInput(atLowerBound, "matchOccurrence"), "ArrowDown");
            Assert.Equal(-1, content.SelectedRule.MatchOccurrence);
            Assert.False(content.HasNumericErrors);

            // Invalid inputs (non-numeric, below min, above max) block execution and disable Apply
            foreach (var badValue in new[] { "abc", "", "-2", "100001" })
            {
                TypeText(RequireNumberInput(content.BuildForTest(), "matchOccurrence"), badValue);
                Assert.True(content.HasNumericErrors);
                Assert.True(content.StatusIsError);
                Assert.False(content.CanApply);

                var errRoot = content.BuildForTest();
                Assert.Equal("true", RequireNumberInput(errRoot, "matchOccurrence").Attributes["aria-invalid"]);
                Assert.Equal("true", RequireDivByAttribute(errRoot, "data-action", "apply").Attributes["aria-disabled"]);

                var blocked = await content.ExecuteAsync();
                Assert.Null(blocked);
                Assert.Equal(0, spy.ExecuteCalls);
                Assert.Equal(0, files.RenameCallCount);
            }

            // Recover from invalid draft via Increase stepper -> valid & CanApply restored
            Click(RequireNumberButton(content.BuildForTest(), "matchOccurrence", inc: true));
            await AwaitPreviewAsync(content);
            Assert.False(content.HasNumericErrors);
            Assert.Equal(0, content.SelectedRule.MatchOccurrence);
            Assert.True(content.CanApply);

            // Check upper boundary on Sequence padding (range 0..12)
            content.SetSelectedRuleType(BatchRenameRuleType.Sequence);
            content.MutateSelectedRule(r => r.SequencePadding = 12);
            await AwaitPreviewAsync(content);

            var atUpperBound = content.BuildForTest();
            var incAtMax = RequireNumberButton(atUpperBound, "seqPadding", inc: true);
            Assert.Equal("true", incAtMax.Attributes["aria-disabled"]);
            Assert.Null(incAtMax.OnClick);
            PressKey(RequireNumberInput(atUpperBound, "seqPadding"), "ArrowUp");
            Assert.Equal(12, content.SelectedRule.SequencePadding);
            Assert.False(content.HasNumericErrors);

            Assert.Equal(0, spy.ExecuteCalls);
            Assert.Equal(0, files.RenameCallCount);
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    [Fact]
    public async Task DisabledWhileExecutingAndAfterCancel_LocksAllControlsAndNeverPerformsRename()
    {
        using var access = new FeatureAccessScope(allowed: true);
        var files = CreateInMemoryFiles("alpha.txt", "beta.txt");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedService = new GatedCancelOnlyBatchService(new BatchRenameService(files), started);
        var initialReq = new BatchRenameRequest
        {
            Entries = files.Entries,
            Rules = [new BatchRenameRule { Type = BatchRenameRuleType.FindReplace, FindText = "alpha", ReplaceText = "ALPHA" }]
        };

        // 1. While executing: all editing dropdowns, checkboxes, text & numeric steppers are disabled
        var (execModalId, execContent) = AwBatchRenameDialog.ShowForTest(
            gatedService, operationService: null, historyService: null, settingsService: null,
            files.Entries, initialRequest: initialReq, postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(execContent);
            await AwaitPreviewAsync(execContent!);
            Assert.True(execContent.CanApply);

            var execTask = execContent.ExecuteAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(execContent.IsExecuting);

            var locked = execContent.BuildForTest();
            AssertControlDisabled(RequireDivByRole(locked, "batch-preset-dropdown"));
            AssertControlDisabled(RequireDivByRole(locked, "batch-rule-type-dropdown"));
            AssertControlDisabled(RequireCheckbox(locked, "useRegex"));
            AssertControlDisabled(RequireCheckbox(locked, "caseSensitive"));
            AssertControlDisabled(RequireNumberButton(locked, "matchOccurrence", inc: true));
            AssertControlDisabled(RequireNumberButton(locked, "matchOccurrence", inc: false));

            var lockedNumInput = RequireNumberInput(locked, "matchOccurrence");
            Assert.True(lockedNumInput.Disabled);
            Assert.True(lockedNumInput.ReadOnly);
            Assert.Null(lockedNumInput.OnInput);
            Assert.Null(lockedNumInput.OnKeyDown);

            // Stop execution via CancelOrStop before any rename occurs
            execContent.CancelOrStop();
            var cancelledResult = await execTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(cancelledResult);
            Assert.False(execContent.IsExecuting);
            Assert.Equal(0, files.RenameCallCount);
        }
        finally
        {
            if (execModalId != 0) AwModalHost.Close(execModalId);
        }

        // 2. Cancel button closes modal, clears open dropdown, disables controls, and blocks late execution
        var spy = new NoRenameBatchService(new BatchRenameService(files));
        var (cancelModalId, cancelContent) = AwBatchRenameDialog.ShowForTest(
            spy, operationService: null, historyService: null, settingsService: null,
            files.Entries, initialRequest: initialReq, postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotNull(cancelContent);
            await AwaitPreviewAsync(cancelContent!);

            // Open a dropdown before clicking Cancel
            Click(RequireDivByRole(cancelContent.BuildForTest(), "batch-rule-type-dropdown"));
            Assert.Equal("rule-type", cancelContent.OpenDropdownId);

            Click(RequireDivByAttribute(cancelContent.BuildForTest(), "data-action", "cancel"));
            Assert.True(cancelContent.IsClosed);
            Assert.False(cancelContent.CanApply);

            var closedTree = cancelContent.BuildForTest();
            Assert.Null(cancelContent.OpenDropdownId);
            Assert.Null(FindDivByRole(closedTree, "batch-dropdown-menu"));
            AssertControlDisabled(RequireDivByRole(closedTree, "batch-preset-dropdown"));
            AssertControlDisabled(RequireDivByRole(closedTree, "batch-rule-type-dropdown"));
            AssertControlDisabled(RequireDivByRole(closedTree, "batch-filter-dropdown"));
            AssertControlDisabled(RequireDivByRole(closedTree, "batch-step-dropdown"));
            AssertControlDisabled(RequireCheckbox(closedTree, "useRegex"));
            AssertControlDisabled(RequireNumberButton(closedTree, "matchOccurrence", inc: true));
            Assert.True(RequireNumberInput(closedTree, "matchOccurrence").Disabled);

            Assert.Null(await cancelContent.ExecuteAsync());
            Assert.Equal(0, spy.ExecuteCalls);
            Assert.Equal(0, files.RenameCallCount);
        }
        finally
        {
            if (cancelModalId != 0) AwModalHost.Close(cancelModalId);
        }
    }

    [Fact]
    public async Task FixedModalGeometry_StaysStableAt1160x720AcrossRuleTypeSwitchesAndPreservesScrollAndFooter()
    {
        using var access = new FeatureAccessScope(allowed: true);
        var files = CreateInMemoryFiles("alpha.txt", "beta.txt", "gamma.txt");
        var spy = new NoRenameBatchService(new BatchRenameService(files));

        var (modalId, content) = AwBatchRenameDialog.ShowForTest(
            spy, operationService: null, historyService: null, settingsService: null,
            files.Entries, postToUi: SyncUi, previewDebounceMs: 0);
        try
        {
            Assert.NotEqual(0, modalId);
            Assert.NotNull(content);
            await AwaitPreviewAsync(content!);

            var entry = Assert.Single(AwModalHost.Snapshot(), m => m.Id == modalId);
            Assert.Equal(1160, entry.Width);
            Assert.Equal(720, entry.FixedHeight);
            Assert.Equal(720, entry.MaxHeight);
            Assert.False(entry.ScrollBody);

            var overlay = new AwModalOverlay();
            static (string ShadowWrapStyle, string CardStyle) CaptureOverlayFrame(AwModalOverlay host)
            {
                var layer = Assert.IsType<Div>(BuildComponentNode(host));
                var shadowWrap = layer.Children.OfType<Div>().First();
                var card = shadowWrap.Children
                    .OfType<Div>()
                    .First(d => string.Equals(d.Attributes["role"], "dialog", StringComparison.Ordinal));
                return (shadowWrap.Style.Text ?? "", card.Style.Text ?? "");
            }

            static void AssertStableWorkbenchGeometry(Node tree)
            {
                var rootStyle = RequireDivByRole(tree, "batch-rename-dialog").Style.Text ?? "";
                Assert.Contains("flex:1", rootStyle);
                Assert.Contains("min-height:0", rootStyle);
                Assert.Contains("overflow:hidden", rootStyle);

                var bodyStyle = RequireDivByRole(tree, "batch-rename-body").Style.Text ?? "";
                Assert.Contains("flex:1", bodyStyle);
                Assert.Contains("min-height:0", bodyStyle);
                Assert.Contains("overflow:hidden", bodyStyle);

                var rulesStyle = RequireDivByRole(tree, "batch-rules-pane").Style.Text ?? "";
                Assert.Contains("min-height:0", rulesStyle);
                Assert.Contains("overflow:hidden", rulesStyle);

                var editorStyle = RequireDivByRole(tree, "batch-editor-pane").Style.Text ?? "";
                Assert.Contains("min-height:0", editorStyle);
                Assert.Contains("overflow:hidden", editorStyle);

                var editorScrollStyle = RequireDivByRole(tree, "batch-editor-scroll").Style.Text ?? "";
                Assert.Contains("flex:1", editorScrollStyle);
                Assert.Contains("min-height:0", editorScrollStyle);
                Assert.Contains("overflow-y:auto", editorScrollStyle);

                var previewPaneStyle = RequireDivByRole(tree, "batch-preview-pane").Style.Text ?? "";
                Assert.Contains("min-height:0", previewPaneStyle);
                Assert.Contains("overflow:hidden", previewPaneStyle);

                var previewListStyle = RequireDivByRole(tree, "batch-preview-list").Style.Text ?? "";
                Assert.Contains("flex:1", previewListStyle);
                Assert.Contains("min-height:0", previewListStyle);
                Assert.Contains("overflow-y:auto", previewListStyle);

                var footer = RequireDivByRole(tree, "batch-rename-footer");
                Assert.Contains("flex-shrink:0", footer.Style.Text ?? "");
                var statusStyle = RequireDivByRole(footer, "batch-rename-status").Style.Text ?? "";
                Assert.Contains("min-width:0", statusStyle);
                Assert.Contains("max-width:520px", statusStyle);
                Assert.Contains("overflow:hidden", statusStyle);
                Assert.NotNull(RequireDivByAttribute(footer, "data-action", "cancel"));
                Assert.NotNull(RequireDivByAttribute(footer, "data-action", "apply"));
            }

            var initialFrame = CaptureOverlayFrame(overlay);
            Assert.Contains("width:min(1160px, 92vw);", initialFrame.ShadowWrapStyle);
            Assert.Contains("height:min(720px, 88vh);max-height:88vh;", initialFrame.ShadowWrapStyle);
            Assert.Contains("height:min(720px, 88vh);max-height:88vh;", initialFrame.CardStyle);
            AssertStableWorkbenchGeometry(content.BuildForTest());

            // Switch from default FindReplace -> AddPrefix -> every rule type, plus expanded advanced options
            var ruleSequence = new[]
            {
                BatchRenameRuleType.AddPrefix,
                BatchRenameRuleType.Template,
                BatchRenameRuleType.Sequence,
                BatchRenameRuleType.Date,
                BatchRenameRuleType.Cleanup,
                BatchRenameRuleType.Extension,
                BatchRenameRuleType.FindReplace
            };

            foreach (var ruleType in ruleSequence)
            {
                Click(RequireDivByRole(content.BuildForTest(), "batch-rule-type-dropdown"));
                Click(RequireDropdownOption(content.BuildForTest(), "rule-type", ruleType.ToString()));
                await AwaitPreviewAsync(content);

                Assert.Equal(ruleType, content.SelectedRule.Type);
                var currentEntry = Assert.Single(AwModalHost.Snapshot(), m => m.Id == modalId);
                Assert.Equal(1160, currentEntry.Width);
                Assert.Equal(720, currentEntry.FixedHeight);

                var frameAfterSwitch = CaptureOverlayFrame(overlay);
                Assert.Equal(initialFrame.ShadowWrapStyle, frameAfterSwitch.ShadowWrapStyle);
                Assert.Equal(initialFrame.CardStyle, frameAfterSwitch.CardStyle);
                AssertStableWorkbenchGeometry(content.BuildForTest());
            }

            // Expanding advanced options inside Template must keep modal height fixed and editor scrollable
            content.SetSelectedRuleType(BatchRenameRuleType.Template);
            await AwaitPreviewAsync(content);
            Click(RequireDivByRole(content.BuildForTest(), "batch-advanced-toggle"));
            var frameWithAdvanced = CaptureOverlayFrame(overlay);
            Assert.Equal(initialFrame.ShadowWrapStyle, frameWithAdvanced.ShadowWrapStyle);
            Assert.Equal(initialFrame.CardStyle, frameWithAdvanced.CardStyle);
            AssertStableWorkbenchGeometry(content.BuildForTest());

            Assert.Equal(0, spy.ExecuteCalls);
            Assert.Equal(0, files.RenameCallCount);
        }
        finally
        {
            if (modalId != 0) AwModalHost.Close(modalId);
        }
    }

    // ── Tree Inspection & Event Helpers ──

    private static async Task AwaitPreviewAsync(AwBatchRenameDialog.BatchRenameContent content)
    {
        if (content.InFlightPreviewTask is { } task)
            await task;
    }

    private static Node BuildComponentNode(Component component)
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
            if (node is AwBackdropGlassSurface glass)
            {
                Walk(glass.Child, results);
                return;
            }
            if (node is Component comp)
            {
                Walk(BuildComponentNode(comp), results);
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

    private static List<Component> FlattenAllComponents(Node? root)
    {
        var list = new List<Component>();
        Walk(root, list);
        return list;

        static void Walk(Node? node, List<Component> results)
        {
            if (node == null) return;
            if (node is Component comp)
            {
                results.Add(comp);
                if (comp is AwBackdropGlassSurface glass)
                    Walk(glass.Child, results);
                return;
            }
            if (node is ElementNode el)
            {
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
            if (node is AwBackdropGlassSurface glass)
            {
                Walk(glass.Child, results);
                return;
            }
            if (node is Component comp)
            {
                Walk(BuildComponentNode(comp), results);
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

    private static Div? FindDivByRole(Node root, string role)
        => FlattenElements(root)
            .OfType<Div>()
            .FirstOrDefault(el => string.Equals(el.Attributes["data-role"], role, StringComparison.Ordinal));

    private static Div RequireDivByRole(Node root, string role)
        => FindDivByRole(root, role)
            ?? throw new InvalidOperationException($"Expected Div with data-role='{role}'.");

    private static List<Div> FindDivsByRole(Node root, string role)
        => FlattenElements(root)
            .OfType<Div>()
            .Where(el => string.Equals(el.Attributes["data-role"], role, StringComparison.Ordinal))
            .ToList();

    private static Div RequireDivByAttribute(Node root, string attr, string value)
        => FlattenElements(root)
            .OfType<Div>()
            .FirstOrDefault(el => string.Equals(el.Attributes[attr], value, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Expected Div with {attr}='{value}'.");

    private static Span RequireSpanByRole(Node root, string role)
        => FlattenElements(root)
            .OfType<Span>()
            .FirstOrDefault(el => string.Equals(el.Attributes["data-role"], role, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Expected Span with data-role='{role}'.");

    private static Input RequireInputByRole(Node root, string role)
        => FlattenElements(root)
            .OfType<Input>()
            .FirstOrDefault(el => string.Equals(el.Attributes["data-role"], role, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Expected Input with data-role='{role}'.");

    private static Input RequireNumberInput(Node root, string fieldKey)
        => FlattenElements(root)
            .OfType<Input>()
            .FirstOrDefault(el =>
                string.Equals(el.Attributes["data-role"], "batch-number-input", StringComparison.Ordinal)
                && string.Equals(el.Attributes["data-field"], fieldKey, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Expected numeric Input for field '{fieldKey}'.");

    private static Div RequireNumberButton(Node root, string fieldKey, bool inc)
    {
        var role = inc ? "batch-number-inc" : "batch-number-dec";
        return FlattenElements(root)
            .OfType<Div>()
            .FirstOrDefault(el =>
                string.Equals(el.Attributes["data-role"], role, StringComparison.Ordinal)
                && string.Equals(el.Attributes["data-field"], fieldKey, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Expected numeric button '{role}' for field '{fieldKey}'.");
    }

    private static Div RequireCheckbox(Node root, string fieldKey)
        => FlattenElements(root)
            .OfType<Div>()
            .FirstOrDefault(el =>
                string.Equals(el.Attributes["data-role"], "batch-checkbox", StringComparison.Ordinal)
                && string.Equals(el.Attributes["data-field"], fieldKey, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Expected checkbox for field '{fieldKey}'.");

    private static List<Div> FindDropdownOptions(Node root, string dropdownId)
        => FlattenElements(root)
            .OfType<Div>()
            .Where(el =>
                string.Equals(el.Attributes["data-role"], "batch-dropdown-option", StringComparison.Ordinal)
                && string.Equals(el.Attributes["data-dropdown-id"], dropdownId, StringComparison.Ordinal))
            .ToList();

    private static Div RequireDropdownOption(Node root, string dropdownId, string optionKey)
        => FindDropdownOptions(root, dropdownId)
            .FirstOrDefault(el => string.Equals(el.Attributes["data-option-key"], optionKey, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Expected dropdown option '{optionKey}' for '{dropdownId}'.");

    private static void AssertControlDisabled(Div control)
    {
        Assert.Equal("true", control.Attributes["aria-disabled"]);
        Assert.Null(control.OnClick);
        Assert.Null(control.OnKeyDown);
    }

    private static void Click(Div element)
    {
        Assert.NotNull(element.OnClick);
        element.OnClick!(null!);
    }

    private static void TypeText(Input input, string value)
    {
        Assert.NotNull(input.OnInput);
        input.OnInput!(new InputEvent("input", value));
    }

    private static void PressKey(ElementNode element, string key)
    {
        Assert.NotNull(element.OnKeyDown);
        var e = new KeyEvent("keydown");
        typeof(KeyEvent).GetProperty(nameof(e.Key))!.SetValue(e, key);
        element.OnKeyDown!(e);
    }

    private InMemoryLocalFileService CreateInMemoryFiles(params string[] fileNames)
    {
        var entries = fileNames.Select(name => new FileSystemEntry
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

    // ── In-Memory Fakes (Zero Disk Writes / Zero Real Renames) ──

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

        public Task<BatchRenamePlan> GeneratePreviewAsync(BatchRenameRequest request, CancellationToken cancellationToken = default)
            => inner.GeneratePreviewAsync(request, cancellationToken);

        public List<BatchRenamePreviewItem> GeneratePreview(IReadOnlyList<FileSystemEntry> entries, IReadOnlyList<BatchRenameRule> rules)
            => inner.GeneratePreview(entries, rules);

        public Task<BatchRenameResult> ExecuteAsync(BatchRenamePlan plan, IProgress<BatchRenameProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecuteCalls++;
            throw new InvalidOperationException("Real rename must not execute in UI parity tests.");
        }

        public Task<BatchRenameResult> ExecuteAsync(List<BatchRenamePreviewItem> previewItems, IProgress<BatchRenameProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecuteCalls++;
            throw new InvalidOperationException("Real rename must not execute in UI parity tests.");
        }
    }

    private sealed class GatedCancelOnlyBatchService(IBatchRenameService inner, TaskCompletionSource started) : IBatchRenameService
    {
        public Task<BatchRenamePlan> GeneratePreviewAsync(BatchRenameRequest request, CancellationToken cancellationToken = default)
            => inner.GeneratePreviewAsync(request, cancellationToken);

        public List<BatchRenamePreviewItem> GeneratePreview(IReadOnlyList<FileSystemEntry> entries, IReadOnlyList<BatchRenameRule> rules)
            => inner.GeneratePreview(entries, rules);

        public Task<BatchRenameResult> ExecuteAsync(BatchRenamePlan plan, IProgress<BatchRenameProgress>? progress = null, CancellationToken cancellationToken = default)
            => ExecuteAsync(plan.Items.ToList(), progress, cancellationToken);

        public async Task<BatchRenameResult> ExecuteAsync(List<BatchRenamePreviewItem> previewItems, IProgress<BatchRenameProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable: gated test execution must cancel instead of renaming.");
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
        private readonly Dictionary<string, FileSystemEntry> _byPath = entries.ToDictionary(e => e.FullPath, StringComparer.Ordinal);

        public IReadOnlyList<FileSystemEntry> Entries { get; } = entries;
        public int RenameCallCount { get; private set; }

        public string HomeDirectory => root;
        public string RootDirectory => root;
        public string TrashDirectory => Path.Combine(root, ".Trash");

        public Task<FileSystemEntry?> GetEntryAsync(string path)
            => Task.FromResult(_byPath.GetValueOrDefault(path));

        public Task<bool> ExistsAsync(string path)
            => Task.FromResult(_byPath.ContainsKey(path));

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult(Entries);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return Entries;
        }

        public Task RenameAsync(string path, string newName)
        {
            RenameCallCount++;
            throw new InvalidOperationException("Real filesystem rename is forbidden in BatchRenameControlUiParityTests.");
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
}
