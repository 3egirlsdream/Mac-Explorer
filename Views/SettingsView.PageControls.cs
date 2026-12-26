using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace MacExplorer.Views;

public partial class SettingsView
{
    // general
    private Border RestoreFolderTabsRow => GetPageControl<Border>("general", "RestoreFolderTabsRow");
    private ToggleSwitch RestoreFolderTabsToggle => GetPageControl<ToggleSwitch>("general", "RestoreFolderTabsToggle");
    private Border KeepRunningBackgroundRow => GetPageControl<Border>("general", "KeepRunningBackgroundRow");
    private ToggleSwitch KeepRunningBackgroundToggle => GetPageControl<ToggleSwitch>("general", "KeepRunningBackgroundToggle");
    private TextBlock DirectoryAccessStatus => GetPageControl<TextBlock>("general", "DirectoryAccessStatus");
    private StackPanel DirectoryAccessRows => GetPageControl<StackPanel>("general", "DirectoryAccessRows");
    private StackPanel DirectoryAccessGroup => GetPageControl<StackPanel>("general", "DirectoryAccessGroup");
    private StackPanel PrivacySection => GetPageControl<StackPanel>("general", "PrivacySection");
    private TextBlock PhotoLocationStatus => GetPageControl<TextBlock>("general", "PhotoLocationStatus");
    private ToggleSwitch PhotoLocationToggle => GetPageControl<ToggleSwitch>("general", "PhotoLocationToggle");
    private TextBlock GeneralStatusText => GetPageControl<TextBlock>("general", "GeneralStatusText");
    private Border GeneralStatusBorder => GetPageControl<Border>("general", "GeneralStatusBorder");
    private Border AiAnalysisRow => GetPageControl<Border>("general", "AiAnalysisRow");
    private ToggleSwitch AiAnalysisToggle => GetPageControl<ToggleSwitch>("general", "AiAnalysisToggle");
    private ToggleSwitch DefaultManagerToggle => GetPageControl<ToggleSwitch>("general", "DefaultManagerToggle");
    private TextBlock DefaultManagerDescription => GetPageControl<TextBlock>("general", "DefaultManagerDescription");
    private TextBlock DefaultManagerStatus => GetPageControl<TextBlock>("general", "DefaultManagerStatus");
    private Border DefaultManagerRow => GetPageControl<Border>("general", "DefaultManagerRow");
    private ComboBox LanguageCombo => GetPageControl<ComboBox>("general", "LanguageCombo");
    private StackPanel WindowsOptionalComponentsGroup => GetPageControl<StackPanel>("general", "WindowsOptionalComponentsGroup");
    private TextBlock QuickLookComponentStatus => GetPageControl<TextBlock>("general", "QuickLookComponentStatus");
    private Button QuickLookPickButton => GetPageControl<Button>("general", "QuickLookPickButton");
    private Button QuickLookDownloadButton => GetPageControl<Button>("general", "QuickLookDownloadButton");
    private Button QuickLookRemoveButton => GetPageControl<Button>("general", "QuickLookRemoveButton");
    private Border FfmpegComponentRow => GetPageControl<Border>("general", "FfmpegComponentRow");
    private TextBlock FfmpegComponentStatus => GetPageControl<TextBlock>("general", "FfmpegComponentStatus");
    private Button FfmpegDownloadButton => GetPageControl<Button>("general", "FfmpegDownloadButton");
    private Button FfmpegRemoveButton => GetPageControl<Button>("general", "FfmpegRemoveButton");
    private Border OnnxComponentRow => GetPageControl<Border>("general", "OnnxComponentRow");
    private TextBlock OnnxComponentStatus => GetPageControl<TextBlock>("general", "OnnxComponentStatus");
    private Button OnnxDownloadButton => GetPageControl<Button>("general", "OnnxDownloadButton");
    private Button OnnxRemoveButton => GetPageControl<Button>("general", "OnnxRemoveButton");

    // appearance
    private TextBlock InteractionStyleStatusText => GetPageControl<TextBlock>("appearance", "InteractionStyleStatusText");
    private MacExplorer.Controls.ColorPalette InteractionPalette => GetPageControl<MacExplorer.Controls.ColorPalette>("appearance", "InteractionPalette");
    private TextBlock InteractionSelectedTokenText => InteractionPalette.DescriptionBlock;
    private TextBlock InteractionTextHighlightColorValue => GetPageControl<TextBlock>("appearance", "InteractionTextHighlightColorValue");
    private Border InteractionTextHighlightColorPreview => GetPageControl<Border>("appearance", "InteractionTextHighlightColorPreview");
    private Button InteractionTextHighlightColorButton => GetPageControl<Button>("appearance", "InteractionTextHighlightColorButton");
    private TextBlock InteractionSelectedHoverColorValue => GetPageControl<TextBlock>("appearance", "InteractionSelectedHoverColorValue");
    private Border InteractionSelectedHoverColorPreview => GetPageControl<Border>("appearance", "InteractionSelectedHoverColorPreview");
    private Button InteractionSelectedHoverColorButton => GetPageControl<Button>("appearance", "InteractionSelectedHoverColorButton");
    private TextBlock InteractionSelectedColorValue => GetPageControl<TextBlock>("appearance", "InteractionSelectedColorValue");
    private Border InteractionSelectedColorPreview => GetPageControl<Border>("appearance", "InteractionSelectedColorPreview");
    private Button InteractionSelectedColorButton => GetPageControl<Button>("appearance", "InteractionSelectedColorButton");
    private TextBlock InteractionHoverColorValue => GetPageControl<TextBlock>("appearance", "InteractionHoverColorValue");
    private Border InteractionHoverColorPreview => GetPageControl<Border>("appearance", "InteractionHoverColorPreview");
    private Button InteractionHoverColorButton => GetPageControl<Button>("appearance", "InteractionHoverColorButton");
    private ComboBox InteractionThemeVariantCombo => GetPageControl<ComboBox>("appearance", "InteractionThemeVariantCombo");
    private ComboBox TypographyPresetCombo => GetPageControl<ComboBox>("appearance", "TypographyPresetCombo");
    private ComboBox ThemeModeCombo => GetPageControl<ComboBox>("appearance", "ThemeModeCombo");

    // display
    private ToggleSwitch FolderPhotoCoversToggle => GetPageControl<ToggleSwitch>("display", "FolderPhotoCoversToggle");
    private ListBox FolderCoverStylePicker => GetPageControl<ListBox>("display", "FolderCoverStylePicker");
    private ListBoxItem DefaultFolderStyleItem => GetPageControl<ListBoxItem>("display", "DefaultFolderStyleItem");
    private TextBlock DefaultFolderStyleLabel => GetPageControl<TextBlock>("display", "DefaultFolderStyleLabel");
    private ToggleSwitch HideDotFoldersToggle => GetPageControl<ToggleSwitch>("display", "HideDotFoldersToggle");
    private ToggleSwitch HideDotFilesToggle => GetPageControl<ToggleSwitch>("display", "HideDotFilesToggle");
    private ToggleSwitch HideSystemFilesToggle => GetPageControl<ToggleSwitch>("display", "HideSystemFilesToggle");
    private StackPanel DirectoryDefaultsPanel => GetPageControl<StackPanel>("display", "DirectoryDefaultsPanel");
    private ToggleSwitch GlobalDirectoryDefaultsOverrideToggle => GetPageControl<ToggleSwitch>("display", "GlobalDirectoryDefaultsOverrideToggle");
    private TextBlock FileNameTruncationPreview => GetPageControl<TextBlock>("display", "FileNameTruncationPreview");
    private Border DefaultGridLayoutRow => GetPageControl<Border>("display", "DefaultGridLayoutRow");
    private Border DefaultGridDensityRow => GetPageControl<Border>("display", "DefaultGridDensityRow");
    private Border FolderSizeToggleRow => GetPageControl<Border>("display", "FolderSizeToggleRow");
    private ToggleSwitch FolderSizeEnabledToggle => GetPageControl<ToggleSwitch>("display", "FolderSizeEnabledToggle");
    private Border FolderSizePolicyRow => GetPageControl<Border>("display", "FolderSizePolicyRow");
    private ComboBox FolderSizePolicyCombo => GetPageControl<ComboBox>("display", "FolderSizePolicyCombo");
    private Border FolderSizeStatusRow => GetPageControl<Border>("display", "FolderSizeStatusRow");
    private TextBlock FolderSizeStatusText => GetPageControl<TextBlock>("display", "FolderSizeStatusText");
    private Button RecalcFolderSizeButton => GetPageControl<Button>("display", "RecalcFolderSizeButton");
    private Button ClearFolderSizeCacheButton => GetPageControl<Button>("display", "ClearFolderSizeCacheButton");

    // sidebar
    private StackPanel PanelSidebar => GetPageControl<StackPanel>("sidebar", "PanelSidebar");

    // files
    private ToggleSwitch DoubleClickEmptyAreaGoUpToggle => GetPageControl<ToggleSwitch>("files", "DoubleClickEmptyAreaGoUpToggle");
    private ToggleSwitch SelectAfterPasteToggle => GetPageControl<ToggleSwitch>("files", "SelectAfterPasteToggle");
    private ToggleSwitch ConfirmBeforeTrashToggle => GetPageControl<ToggleSwitch>("files", "ConfirmBeforeTrashToggle");
    private NumericUpDown FileTaskConcurrencyInput => GetPageControl<NumericUpDown>("files", "FileTaskConcurrencyInput");

    // search
    private Border SearchBackendDot => GetPageControl<Border>("search", "SearchBackendDot");
    private TextBlock SearchBackendTitleText => GetPageControl<TextBlock>("search", "SearchBackendTitleText");
    private TextBlock SearchBackendSubtitleText => GetPageControl<TextBlock>("search", "SearchBackendSubtitleText");
    private Button NtfsInstallServiceButton => GetPageControl<Button>("search", "NtfsInstallServiceButton");
    private Button NtfsStartServiceButton => GetPageControl<Button>("search", "NtfsStartServiceButton");
    private Button NtfsStopServiceButton => GetPageControl<Button>("search", "NtfsStopServiceButton");
    private Button NtfsUninstallServiceButton => GetPageControl<Button>("search", "NtfsUninstallServiceButton");
    private Button SearchBackendRefreshButton => GetPageControl<Button>("search", "SearchBackendRefreshButton");
    private ToggleSwitch StartupIndexToggle => GetPageControl<ToggleSwitch>("search", "StartupIndexToggle");
    private Border StartupIndexScopeRow => GetPageControl<Border>("search", "StartupIndexScopeRow");
    private ComboBox StartupIndexScopeCombo => GetPageControl<ComboBox>("search", "StartupIndexScopeCombo");
    private TextBlock StartupIndexStatusText => GetPageControl<TextBlock>("search", "StartupIndexStatusText");
    private Button IndexNowButton => GetPageControl<Button>("search", "IndexNowButton");
    private Button StopIndexButton => GetPageControl<Button>("search", "StopIndexButton");
    private TextBlock DatabaseStorageStatusText => GetPageControl<TextBlock>("search", "DatabaseStorageStatusText");
    private Button OptimizeDatabaseButton => GetPageControl<Button>("search", "OptimizeDatabaseButton");
    private Button RemoveSearchLocationButton => GetPageControl<Button>("search", "RemoveSearchLocationButton");
    private ListBox SearchLocationsList => GetPageControl<ListBox>("search", "SearchLocationsList");
    private ListBox DefaultSearchLocationsList => GetPageControl<ListBox>("search", "DefaultSearchLocationsList");
    private StackPanel EmptySearchLocationsPanel => GetPageControl<StackPanel>("search", "EmptySearchLocationsPanel");

    // openwith
    private StackPanel ConfiguredAppsPanel => GetPageControl<StackPanel>("openwith", "ConfiguredAppsPanel");
    private StackPanel EmptyApplicationsPanel => GetPageControl<StackPanel>("openwith", "EmptyApplicationsPanel");
    private StackPanel InstalledAppsPanel => GetPageControl<StackPanel>("openwith", "InstalledAppsPanel");
    private TextBlock InstalledAppsLoadingText => GetPageControl<TextBlock>("openwith", "InstalledAppsLoadingText");
    private TextBox ApplicationSearchBox => GetPageControl<TextBox>("openwith", "ApplicationSearchBox");
    private Popup AddApplicationPopup => GetPageControl<Popup>("openwith", "AddApplicationPopup");

    // integrations
    private ToggleSwitch FileDeliveryToggle => GetPageControl<ToggleSwitch>("integrations", "FileDeliveryToggle");
    private Button LocalSendReceiveButton => GetPageControl<Button>("integrations", "LocalSendReceiveButton");
    private TextBlock LocalSendStatus => GetPageControl<TextBlock>("integrations", "LocalSendStatus");
    private Button LocalSendRetryButton => GetPageControl<Button>("integrations", "LocalSendRetryButton");
    private TextBlock LocalSendDirectoryText => GetPageControl<TextBlock>("integrations", "LocalSendDirectoryText");
    private TextBox LocalSendAliasBox => GetPageControl<TextBox>("integrations", "LocalSendAliasBox");
    private ToggleSwitch LocalSendEnabledToggle => GetPageControl<ToggleSwitch>("integrations", "LocalSendEnabledToggle");

    // plugins
    private ToggleSwitch GroupPluginMenusToggle => GetPageControl<ToggleSwitch>("plugins", "GroupPluginMenusToggle");
    private StackPanel PluginRows => GetPageControl<StackPanel>("plugins", "PluginRows");
    private TextBlock PluginStatusText => GetPageControl<TextBlock>("plugins", "PluginStatusText");

    // copilot
    private TextBox CopilotSkillContentBox => GetPageControl<TextBox>("copilot", "CopilotSkillContentBox");
    private TextBox CopilotSkillNameBox => GetPageControl<TextBox>("copilot", "CopilotSkillNameBox");
    private ComboBox CopilotSkillPicker => GetPageControl<ComboBox>("copilot", "CopilotSkillPicker");
    private TextBlock CopilotConsentStatus => GetPageControl<TextBlock>("copilot", "CopilotConsentStatus");
    private TextBlock CopilotSettingsStatus => GetPageControl<TextBlock>("copilot", "CopilotSettingsStatus");
    private TextBox CopilotKeyBox => GetPageControl<TextBox>("copilot", "CopilotKeyBox");
    private TextBox CopilotModelBox => GetPageControl<TextBox>("copilot", "CopilotModelBox");
    private TextBox CopilotEndpointBox => GetPageControl<TextBox>("copilot", "CopilotEndpointBox");
    private ToggleSwitch CopilotEnabledToggle => GetPageControl<ToggleSwitch>("copilot", "CopilotEnabledToggle");

    // shortcuts
    private ContentControl ShortcutSettingsHost => GetPageControl<ContentControl>("shortcuts", "ShortcutSettingsHost");

    // about
    private Border SubscriptionSettings => GetPageControl<Border>("about", "SubscriptionSettings");
    private TextBlock PrivacyPolicyStatus => GetPageControl<TextBlock>("about", "PrivacyPolicyStatus");
    private Button ReviewButton => GetPageControl<Button>("about", "ReviewButton");
    private TextBlock ChangelogText => GetPageControl<TextBlock>("about", "ChangelogText");
    private TextBlock ChangelogTitle => GetPageControl<TextBlock>("about", "ChangelogTitle");
    private Border ChangelogBorder => GetPageControl<Border>("about", "ChangelogBorder");
    private ProgressBar UpdateProgress => GetPageControl<ProgressBar>("about", "UpdateProgress");
    private Button UpdateButton => GetPageControl<Button>("about", "UpdateButton");
    private TextBlock UpdateStatus => GetPageControl<TextBlock>("about", "UpdateStatus");
    private TextBlock AboutTagline => GetPageControl<TextBlock>("about", "AboutTagline");
    private TextBlock AboutVersion => GetPageControl<TextBlock>("about", "AboutVersion");
    private Button IssueReportToggleButton => GetPageControl<Button>("about", "IssueReportToggleButton");
    private Border IssueReportBody => GetPageControl<Border>("about", "IssueReportBody");
    private PathIcon IssueReportChevron => GetPageControl<PathIcon>("about", "IssueReportChevron");
    private CheckBox RedactReportCheckBox => GetPageControl<CheckBox>("about", "RedactReportCheckBox");
    private CheckBox IncludeLogsCheckBox => GetPageControl<CheckBox>("about", "IncludeLogsCheckBox");
    private TextBox IssueReportPreviewBox => GetPageControl<TextBox>("about", "IssueReportPreviewBox");
}
