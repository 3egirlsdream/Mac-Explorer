using global::AwAUI.UI;

namespace MacExplorer.Styles;

/// <summary>
/// Pixel-exact design tokens, keyframes, reduced-motion overrides, and component stylesheets
/// migrated from Assets/ThemeTokens.axaml, TypographyTokens.axaml, HomeStyles.axaml,
/// CopilotStyles.axaml, DiskManagementStyles.axaml, and ToastStyles.axaml.
/// </summary>
public static class ThemeStylesheet
{
    private const string TokenSheetName = "macexplorer.tokens";
    private const string ComponentSheetName = "macexplorer.components";

    public static bool IsDark { get; private set; }
    public static bool IsThemedBackdrop { get; private set; }
    public static event Action<bool>? Changed;

    public static void Apply(bool dark, bool themedBackdrop = false)
    {
        IsDark = dark;
        IsThemedBackdrop = themedBackdrop;
        var rootVars = dark ? DarkTokens : LightTokens;
        var backdropVars = themedBackdrop
            ? (dark ? ThemedBackdropDarkTokens : ThemedBackdropLightTokens)
            : "";
        AppStyleSheets.RegisterOrUpdate($"{rootVars}\n{backdropVars}", TokenSheetName);
        AppStyleSheets.RegisterOrUpdate(BaseCss, ComponentSheetName);
        Changed?.Invoke(dark);
    }

    public const string LightTokens = """
:root {
  /* Spacing & radii (ThemeTokens.axaml) */
  --space-1: 4px; --space-2: 8px; --space-3: 12px; --space-4: 16px; --space-5: 20px; --space-6: 24px;
  --radius-sm: 4px; --radius-md: 7px; --radius-lg: 10px; --radius-xl: 14px; --radius-full: 999px;
  --interaction-radius: 8px; --interaction-disabled-opacity: 0.45;
  --column-stack-radius: 12px 0 0 12px;

  /* Typography (TypographyTokens.axaml) */
  --font-ui: -apple-system, BlinkMacSystemFont, "SF Pro Text", "PingFang SC", "Apple Color Emoji", "Segoe UI", "Microsoft YaHei UI", "Helvetica Neue", Arial, sans-serif;
  --font-mono: Menlo, Monaco, "Cascadia Mono", Consolas, monospace;
  --font-shortcut: Menlo, Monaco, "Segoe UI", "Microsoft YaHei UI", monospace;
  --font-size-badge-tiny: 6px;
  --font-size-icon-glyph: 10px;
  --font-size-meta: 10px;
  --font-size-caption: 11px;
  --font-size-label: 12px;
  --font-size-body: 13px;
  --font-size-body-large: 14px;
  --font-size-title: 18px;
  --font-size-heading: 16px;
  --font-size-display: 24px;
  --line-height-meta: 14px;
  --line-height-caption: 16px;
  --line-height-label: 18px;
  --line-height-body: 20px;
  --line-height-body-large: 22px;
  --line-height-heading: 24px;
  --line-height-title: 26px;
  --line-height-display: 32px;
  --list-row-min-height: 28px;
  --text-control-min-height: 34px;
  --inline-editor-height: 22px;
  --settings-row-min-height: 44px;
  --settings-compact-row-min-height: 32px;

  /* Window chrome & sliders */
  --window-close: #FF5F57; --window-minimize: #FEBC2E; --window-maximize: #28C840;
  --slider-fill: #3778F5; --slider-thumb: #FDFDFE; --slider-thumb-focus: #A4BCF2;
  --slider-rail: #E9E9EB; --slider-tick: #B4B4BD; --slider-thumb-border: #DFDFE3;
  --slider-disabled-fill: #C9CFD9; --slider-disabled-thumb: #EBEDF2;
  --progress-ring-end: #13AFC4;

  /* Surfaces & workspace */
  --window-bg: #F3F4F6;
  --titlebar-bg: #F7F7F8;
  --workspace-content-bg: #FFFFFF;
  --workspace-surface-bg: #FFFFFF;
  --workspace-info-bg: #FFFFFF;
  --workspace-tab-bg: #FFFFFF;
  --workspace-stripe-bg: #F7F8FA;
  --workspace-themed-stripe-bg: rgba(255, 255, 255, 0.141);
  --workspace-divider: #E1E4E9;
  --workspace-inactive-overlay: rgba(225, 227, 230, 0.15);
  --workspace-preview-badge: rgba(32, 32, 36, 0.722);
  --workspace-preview-action: rgba(32, 32, 36, 0.851);
  --file-list-alt-row: #F7F8FA;
  --window-border: #E8E8E8;
  --border-color: #E1E4E9;
  --border-hover: #C7CDD6;
  --border-strong: #7C8491;

  --surface-bg: #FFFFFF;
  --surface-elevated: #FFFFFF;
  --surface-muted: #F3F4F6;
  --workspace-preview-bg: #F3F4F6;
  --dialog-content-bg: #FFFFFF;
  --dialog-group-bg: #F8F8F8;
  --dialog-divider: #EEEEEE;
  --overlay-panel-surface: #FFFFFF;
  --overlay-bg: rgba(255, 255, 255, 0.722);

  /* Typography colors */
  --text-primary: #1D1D1F;
  --text-secondary: #4A505A;
  --text-muted: #59606B;
  --text-subtle: #737A86;
  --text-disabled: #A0A5AF;
  --text-on-accent: #FFFFFF;

  /* Sidebar visual tokens */
  --sidebar-hover-bg: transparent;
  --sidebar-hover-outline: inset 0 1px 0 0 rgba(255, 255, 255, 0.80), inset 0 -1px 0 0 rgba(33, 39, 48, 0.141);
  --sidebar-selected-bg: transparent;
  --sidebar-selected-outline: inset 0 0 0 1px rgba(36, 99, 212, 0.44);
  --sidebar-section-title: #848C99;
  --sidebar-chevron: #94A0B0;
  --sidebar-brand-folder: #29C5F6;
  --menu-icon-accent: #0284C7;
  --sidebar-divider: rgba(15, 23, 42, 0.059);
  --sidebar-badge-bg: rgba(15, 23, 42, 0.059);
  --sidebar-badge-fg: #6B7280;
  --sidebar-icon-volume: #64748B;
  --sidebar-icon-ai: #6366F1;
  --sidebar-icon-settings: #646D7A;
  --sidebar-icon-git: #F97316;
  --sidebar-pin-slot-bg: rgba(36, 99, 212, 0.078);
  --sidebar-pin-slot-border: rgba(36, 99, 212, 0.439);
  --sidebar-footer-grad: linear-gradient(to bottom, rgba(15, 23, 42, 0), rgba(15, 23, 42, 0.02));

  /* Accents & status */
  --accent: #2463D4;
  --accent-hover: #1F56BA;
  --accent-pressed: #1A4BA3;
  --accent-medium: rgba(59, 130, 246, 0.165);
  --input-caret: #007AFF;
  --focus-ring: #2463D4;
  --success: #23784D;
  --danger: #BF3B43;
  --danger-hover: #A32E38;
  --warning: #946200;
  --info: #007AFF;
  --btn-primary-fg: #FFFFFF;
  --btn-danger-fg: #FFFFFF;
  --update-badge-bg: #1EA845;
  --update-badge-hover: #18913A;
  --update-badge-pressed: #147D31;
  --update-badge-fg: #FFFFFF;

  /* Git & Diff */
  --git-success-bg: rgba(35, 120, 77, 0.11);
  --git-warning-bg: rgba(148, 98, 0, 0.122);
  --git-danger-bg: rgba(191, 59, 67, 0.102);
  --git-danger-border: rgba(191, 59, 67, 0.251);
  --git-warning-border: rgba(148, 98, 0, 0.271);
  --diff-added-bg: rgba(35, 120, 77, 0.094);
  --diff-removed-bg: rgba(191, 59, 67, 0.094);
  --diff-added-gutter: rgba(35, 120, 77, 0.149);
  --diff-removed-gutter: rgba(191, 59, 67, 0.149);
  --diff-hunk-bg: #F3F6FB;
  --diff-empty-bg: #FAFBFD;

  /* Toast semantic tokens (ThemeTokens.axaml + ToastStyles.axaml) */
  --toast-success-fg: #20A844;
  --toast-success-bg: rgba(32, 182, 75, 0.098);
  --toast-error-fg: #E52636;
  --toast-error-bg: rgba(255, 59, 77, 0.094);
  --toast-warning-fg: #CE7900;
  --toast-warning-bg: rgba(245, 166, 35, 0.102);
  --toast-info-fg: #007AFF;
  --toast-info-bg: rgba(0, 122, 255, 0.094);
  --toast-surface-bg: rgba(250, 252, 255, 0.863);
  --toast-border: rgba(255, 255, 255, 0.902);
  --toast-shadow: 0 3px 12px 0 rgba(15, 35, 63, 0.141);

  /* Pane preview tokens */
  --pane-preview-fill: #E0E3E8;
  --pane-preview-border: #CBD0D8;
  --pane-preview-selected-fill: #9FC7FF;
  --pane-preview-selected-border: #72AEFF;

  /* Interaction tokens */
  --interaction-hover: #ECEEF2;
  --interaction-pressed: #E0E4EA;
  --interaction-selected: #E5EEFC;
  --interaction-selected-hover: #D8E6FA;
  --interaction-text-highlight: rgba(0, 0, 0, 0.133);
  --checkbox-surface: #E9E9E9;
  --checkbox-surface-hover: #DCDFE5;
  --checkbox-surface-pressed: #CFD4DC;
  --checkbox-checked-hover: #006BE0;
  --checkbox-checked-pressed: #005EC7;

  /* Switches & segmented pills */
  --switch-off: #C4C9D2;
  --switch-off-hover: #B0B7C3;
  --switch-off-pressed: #9CA5B4;
  --switch-on: #2463D4;
  --switch-on-hover: #1F56BA;
  --switch-on-pressed: #1A4BA3;
  --switch-knob: #FFFFFF;
  --switch-knob-shadow: 0 1px 2px 0 rgba(0, 0, 0, 0.149);
  --pill-track: #EFF1F5;
  --pill-hover: rgba(15, 23, 42, 0.039);
  --pill-active: #FFFFFF;
  --view-mode-bg: #EFEFF1;
  --view-mode-hover: #E5E5E9;
  --view-mode-selected: #FFFFFF;
  --addressbar-bg: rgba(15, 23, 42, 0.031);
  --addressbar-hover: rgba(15, 23, 42, 0.063);
  --addressbar-focus: rgba(255, 255, 255, 0.98);

  /* Glass surfaces */
  --popup-glass-bg: rgba(255, 255, 255, 0.40);
  --popup-glass-bg-readable: rgba(252, 253, 255, 0.88);
  --popup-glass-blur: 18px;
  --popup-glass-rim: rgba(255, 255, 255, 0.50);
  --floating-glass-bg: rgba(255, 255, 255, 0.50);
  --themed-card-glass-bg: rgba(255, 255, 255, 0.24);
  --themed-card-glass-blur: 5.7px;
  --themed-card-glass-rim: rgba(255, 255, 255, 0.50);
  --overlay-panel-glass-bg: rgba(255, 255, 255, 0.345);
  --overlay-panel-glass-blur: 28px;
  --file-list-header-glass-bg: rgba(255, 255, 255, 0.761);
  --file-list-header-glass-blur: 14px;
  --column-stack-glass-bg: rgba(255, 255, 255, 0.839);
  --column-stack-glass-blur: 18px;
  --more-tile-bg: rgba(15, 23, 42, 0.051);
  --more-tile-hover: rgba(15, 23, 42, 0.09);
  --more-tile-pressed: rgba(15, 23, 42, 0.133);
  --more-icon-badge: rgba(255, 255, 255, 0.50);

  /* Gallery tokens */
  --gallery-stage-bg: #F5F6F8;
  --gallery-filmstrip-bg: #FFFFFF;
  --gallery-tile-surface: #F1F2F6;
  --gallery-tile-border: rgba(15, 23, 42, 0.078);
  --gallery-selected-ring: #2463D4;
  --gallery-selected-shadow: 0 4px 12px -3px rgba(36, 99, 212, 0.22), 0 1px 3px 0 rgba(0, 0, 0, 0.094);
  --gallery-stage-shadow: 0 14px 34px -12px rgba(15, 23, 42, 0.149), 0 3px 10px -3px rgba(15, 23, 42, 0.078);
  --gallery-frame-border: rgba(15, 23, 42, 0.094);
  --gallery-checker-light: #FFFFFF;
  --gallery-checker-dark: #E9EBEF;
  --gallery-media-badge: rgba(20, 22, 26, 0.80);
  --gallery-card-surface: #FFFFFF;
  --gallery-card-border: rgba(15, 23, 42, 0.086);
  --gallery-counter-pill: rgba(15, 23, 42, 0.063);
  --gallery-splitter-handle: rgba(15, 23, 42, 0.133);
  --gallery-splitter-hover: rgba(15, 23, 42, 0.314);

  /* Home dashboard tokens */
  --home-glass-bg: rgba(255, 255, 255, 0.157);
  --home-glass-blur: 16px;
  --home-expanded-glass-blur: 16px;
  --home-glass-rim: rgba(255, 255, 255, 0.50);
  --home-glass-shadow: 0 1px 12px 0 rgba(0, 0, 0, 0.063);
  --home-launchpad-scrim: linear-gradient(135deg, #E5EDFA 0%, #F6F2EC 50%, #E8E2F4 100%);
  --home-tile-bg: rgba(255, 255, 255, 0.282);
  --home-edge: rgba(255, 255, 255, 0.722);
  --home-canvas: transparent;
  --home-card-bg: #F7F8FA;
  --home-card-subtle: #FFFFFF;
  --home-card-border: #E8EBF0;
  --home-card-divider: #EAECEF;
  --home-row-hover: #ECEFF4;
  --home-meter-track: #E5E8EE;
  --home-mini-seg-bg: #EFF1F5;
  --home-kbd-bg: #FFFFFF;
  --home-kbd-border: #E1E4EA;
  --home-script-run-bg: #E6F4EC;
  --home-script-run-fg: #23784D;
  --home-script-setup-bg: #EAECEF;
  --home-script-setup-fg: #565D67;

  /* Search highlight & scrollbars */
  --search-match-bg: rgba(245, 196, 35, 0.40);
  --search-match-fg: #1D1D1F;
  --scrollbar-thumb: rgba(110, 118, 130, 0.29);
  --scrollbar-thumb-hover: rgba(74, 82, 94, 0.66);
  --scrollbar-thumb-pressed: rgba(48, 56, 68, 0.85);

  /* Shadows (exact ThemeTokens.axaml values) */
  --shadow-sm: 0 0 2px 0 rgba(0, 0, 0, 0.086);
  --shadow-md: 0 0 34px -10px rgba(0, 0, 0, 0.188);
  --shadow-thumbnail: 0 0 3px 0 rgba(0, 0, 0, 0.157);
  --shadow-preview-bar: 0 0 4px 0 rgba(0, 0, 0, 0.051), 0 0 1px 0 rgba(0, 0, 0, 0.039);
  --shadow-settings: 0 0 6px 0 rgba(0, 0, 0, 0.078), 0 0 1px 0 rgba(0, 0, 0, 0.063);
  --settings-surface-shadow: var(--shadow-settings);
  --shadow-control: 0 0 4px 0 rgba(0, 0, 0, 0.086), 0 0 1px 0 rgba(0, 0, 0, 0.078);
  --control-surface-shadow: var(--shadow-control);
  --shadow-card: 0 0 8px -3px rgba(0, 0, 0, 0.18), 0 0 3px -1px rgba(0, 0, 0, 0.125);
  --shadow-workspace: 0 0 6px 0 rgba(0, 0, 0, 0.102);
  --shadow-workspace-panel: 0 0 6px 0 rgba(0, 0, 0, 0.063);
  --workspace-panel-card-shadow: var(--shadow-workspace-panel);
  --shadow-column-stack: -5px 0 12px -2px rgba(0, 0, 0, 0.071), -1px 0 3px 0 rgba(0, 0, 0, 0.031);
  --shadow-task: 0 6px 16px -4px rgba(0, 0, 0, 0.141), 0 2px 5px -1px rgba(0, 0, 0, 0.078);
  --shadow-window: 0 0 32px -6px rgba(0, 0, 0, 0.251);
  --shadow-popup: 0 0 20px -4px rgba(0, 0, 0, 0.282), 0 0 4px -1px rgba(0, 0, 0, 0.157);
  --popup-shadow: var(--shadow-popup);
  --shadow-popup-glass: 0 2px 9px 0 rgba(0, 0, 0, 0.141);
  --settings-card-css-shadow: var(--shadow-settings);
  --home-card-css-shadow: var(--shadow-settings);
  --shadow-pill-active: 0 1px 3px 0 rgba(0, 0, 0, 0.11), 0 0 1px 0 rgba(0, 0, 0, 0.063);
  --shadow-inset-hairline: inset 0 0 0 1px rgba(0, 0, 0, 0.024);
  --shadow-input-focus: 0 0 28px -18px rgba(0, 0, 0, 0.165), inset 0 0 0 1px rgba(0, 0, 0, 0.063);
  --shadow-home-search: 0 0 34px -22px rgba(0, 0, 0, 0.157), inset 0 0 0 1px rgba(0, 0, 0, 0.024);
  --shadow-home-search-focus: 0 0 42px -24px rgba(0, 0, 0, 0.188), inset 0 0 0 1px rgba(0, 0, 0, 0.063);
  --shadow-slider-thumb: 0 1px 2px 0 rgba(15, 26, 44, 0.133);
  --shadow-combobox-dropdown: 0 4px 16px -8px rgba(0, 0, 0, 0.149);
  --focus-outline-shadow: inset 0 0 0 2px #2463D4;
}
""";

    public const string DarkTokens = """
:root {
  /* Spacing & radii (ThemeTokens.axaml) */
  --space-1: 4px; --space-2: 8px; --space-3: 12px; --space-4: 16px; --space-5: 20px; --space-6: 24px;
  --radius-sm: 4px; --radius-md: 7px; --radius-lg: 10px; --radius-xl: 14px; --radius-full: 999px;
  --interaction-radius: 8px; --interaction-disabled-opacity: 0.45;
  --column-stack-radius: 12px 0 0 12px;

  /* Typography (TypographyTokens.axaml) */
  --font-ui: -apple-system, BlinkMacSystemFont, "SF Pro Text", "PingFang SC", "Apple Color Emoji", "Segoe UI", "Microsoft YaHei UI", "Helvetica Neue", Arial, sans-serif;
  --font-mono: Menlo, Monaco, "Cascadia Mono", Consolas, monospace;
  --font-shortcut: Menlo, Monaco, "Segoe UI", "Microsoft YaHei UI", monospace;
  --font-size-badge-tiny: 6px;
  --font-size-icon-glyph: 10px;
  --font-size-meta: 10px;
  --font-size-caption: 11px;
  --font-size-label: 12px;
  --font-size-body: 13px;
  --font-size-body-large: 14px;
  --font-size-title: 18px;
  --font-size-heading: 16px;
  --font-size-display: 24px;
  --line-height-meta: 14px;
  --line-height-caption: 16px;
  --line-height-label: 18px;
  --line-height-body: 20px;
  --line-height-body-large: 22px;
  --line-height-heading: 24px;
  --line-height-title: 26px;
  --line-height-display: 32px;
  --list-row-min-height: 28px;
  --text-control-min-height: 34px;
  --inline-editor-height: 22px;
  --settings-row-min-height: 44px;
  --settings-compact-row-min-height: 32px;

  /* Window chrome & sliders */
  --window-close: #FF5F57; --window-minimize: #FEBC2E; --window-maximize: #28C840;
  --slider-fill: #3778F5; --slider-thumb: #FDFDFE; --slider-thumb-focus: #A4BCF2;
  --slider-rail: #454B56; --slider-tick: #A1A8B5; --slider-thumb-border: #B6C0CE;
  --slider-disabled-fill: #535C6A; --slider-disabled-thumb: #89919E;
  --progress-ring-end: #54D6E6;

  /* Surfaces & workspace */
  --window-bg: #17191D;
  --titlebar-bg: #202329;
  --workspace-content-bg: #1B1D21;
  --workspace-surface-bg: #1B1D21;
  --workspace-info-bg: #1B1D21;
  --workspace-tab-bg: #1B1D21;
  --workspace-stripe-bg: #202329;
  --workspace-themed-stripe-bg: rgba(32, 35, 41, 0.094);
  --workspace-divider: #343942;
  --workspace-inactive-overlay: rgba(56, 58, 63, 0.15);
  --workspace-preview-badge: rgba(32, 32, 36, 0.722);
  --workspace-preview-action: rgba(32, 32, 36, 0.851);
  --file-list-alt-row: #202329;
  --window-border: #3A3D42;
  --border-color: #343942;
  --border-hover: #4B5260;
  --border-strong: #A4AAB5;

  --surface-bg: #1B1D21;
  --surface-elevated: #292D34;
  --surface-muted: #24272D;
  --workspace-preview-bg: #262930;
  --dialog-content-bg: #1B1D21;
  --dialog-group-bg: #292D34;
  --dialog-divider: #343942;
  --overlay-panel-surface: #282C33;
  --overlay-bg: rgba(0, 0, 0, 0.463);

  /* Typography colors */
  --text-primary: #ECEEF2;
  --text-secondary: #B8BEC8;
  --text-muted: #A4AAB5;
  --text-subtle: #8E98A8;
  --text-disabled: #686F7C;
  --text-on-accent: #FFFFFF;

  /* Sidebar visual tokens */
  --sidebar-hover-bg: rgba(255, 255, 255, 0.047);
  --sidebar-hover-outline: 0 0 0 0 transparent;
  --sidebar-selected-bg: rgba(255, 255, 255, 0.086);
  --sidebar-selected-outline: none;
  --sidebar-section-title: #7C8494;
  --sidebar-chevron: #7C8494;
  --sidebar-brand-folder: #59DBFE;
  --menu-icon-accent: #59DBFE;
  --sidebar-divider: rgba(255, 255, 255, 0.071);
  --sidebar-badge-bg: rgba(255, 255, 255, 0.078);
  --sidebar-badge-fg: #9AA3B2;
  --sidebar-icon-volume: #94A3B8;
  --sidebar-icon-ai: #818CF8;
  --sidebar-icon-settings: #9AA3B2;
  --sidebar-icon-git: #FB923C;
  --sidebar-pin-slot-bg: rgba(89, 219, 254, 0.141);
  --sidebar-pin-slot-border: rgba(89, 219, 254, 0.533);
  --sidebar-footer-grad: linear-gradient(to bottom, rgba(0, 0, 0, 0), rgba(0, 0, 0, 0.141));

  /* Accents & status */
  --accent: #8AB4FF;
  --accent-hover: #A3C4FF;
  --accent-pressed: #6F9FF5;
  --accent-medium: rgba(91, 155, 255, 0.251);
  --input-caret: #0A84FF;
  --focus-ring: #8AB4FF;
  --success: #7AC99A;
  --danger: #FF8D94;
  --danger-hover: #FFA6AC;
  --warning: #EBC16A;
  --info: #65ADFF;
  --btn-primary-fg: #17253D;
  --btn-danger-fg: #381A20;
  --update-badge-bg: #25B54E;
  --update-badge-hover: #2ECA5A;
  --update-badge-pressed: #1E9B41;
  --update-badge-fg: #FFFFFF;

  /* Git & Diff */
  --git-success-bg: rgba(122, 201, 154, 0.141);
  --git-warning-bg: rgba(235, 193, 106, 0.141);
  --git-danger-bg: rgba(255, 141, 148, 0.141);
  --git-danger-border: rgba(255, 141, 148, 0.302);
  --git-warning-border: rgba(235, 193, 106, 0.302);
  --diff-added-bg: rgba(122, 201, 154, 0.133);
  --diff-removed-bg: rgba(255, 141, 148, 0.133);
  --diff-added-gutter: rgba(122, 201, 154, 0.196);
  --diff-removed-gutter: rgba(255, 141, 148, 0.196);
  --diff-hunk-bg: #212630;
  --diff-empty-bg: #181A1F;

  /* Toast semantic tokens (ThemeTokens.axaml + ToastStyles.axaml) */
  --toast-success-fg: #65D884;
  --toast-success-bg: rgba(101, 216, 132, 0.141);
  --toast-error-fg: #FF7582;
  --toast-error-bg: rgba(255, 117, 130, 0.141);
  --toast-warning-fg: #FFC266;
  --toast-warning-bg: rgba(255, 194, 102, 0.141);
  --toast-info-fg: #65ADFF;
  --toast-info-bg: rgba(101, 173, 255, 0.141);
  --toast-surface-bg: rgba(41, 45, 53, 0.922);
  --toast-border: rgba(255, 255, 255, 0.125);
  --toast-shadow: 0 3px 12px 0 rgba(0, 0, 0, 0.314);

  /* Pane preview tokens */
  --pane-preview-fill: #424750;
  --pane-preview-border: #5A626E;
  --pane-preview-selected-fill: #365E97;
  --pane-preview-selected-border: #689EED;

  /* Interaction tokens */
  --interaction-hover: #2B3038;
  --interaction-pressed: #363D48;
  --interaction-selected: #283E61;
  --interaction-selected-hover: #324C74;
  --interaction-text-highlight: rgba(255, 255, 255, 0.20);
  --checkbox-surface: #454545;
  --checkbox-surface-hover: #525761;
  --checkbox-surface-pressed: #5E6470;
  --checkbox-checked-hover: #2894FF;
  --checkbox-checked-pressed: #0070E0;

  /* Switches & segmented pills */
  --switch-off: #454B56;
  --switch-off-hover: #535A67;
  --switch-off-pressed: #5F6776;
  --switch-on: #3778F5;
  --switch-on-hover: #4E8BF7;
  --switch-on-pressed: #2D6AE0;
  --switch-knob: #FDFDFE;
  --switch-knob-shadow: 0 1px 3px 0 rgba(0, 0, 0, 0.322);
  --pill-track: rgba(255, 255, 255, 0.078);
  --pill-hover: rgba(255, 255, 255, 0.055);
  --pill-active: #353B46;
  --view-mode-bg: #24272D;
  --view-mode-hover: #2B3038;
  --view-mode-selected: #484C54;
  --addressbar-bg: rgba(255, 255, 255, 0.063);
  --addressbar-hover: rgba(255, 255, 255, 0.094);
  --addressbar-focus: rgba(37, 40, 48, 0.949);

  /* Glass surfaces */
  --popup-glass-bg: rgba(48, 48, 47, 0.80);
  --popup-glass-bg-readable: rgba(34, 37, 43, 0.90);
  --popup-glass-blur: 24px;
  --popup-glass-rim: rgba(255, 255, 255, 0.102);
  --floating-glass-bg: rgba(32, 36, 43, 0.698);
  --themed-card-glass-bg: rgba(36, 39, 46, 0.722);
  --themed-card-glass-blur: 7.4px;
  --themed-card-glass-rim: rgba(255, 255, 255, 0.102);
  --overlay-panel-glass-bg: rgba(37, 40, 47, 0.722);
  --overlay-panel-glass-blur: 28px;
  --file-list-header-glass-bg: rgba(27, 29, 33, 0.745);
  --file-list-header-glass-blur: 16px;
  --column-stack-glass-bg: rgba(27, 29, 33, 0.80);
  --column-stack-glass-blur: 18px;
  --more-tile-bg: rgba(255, 255, 255, 0.071);
  --more-tile-hover: rgba(255, 255, 255, 0.118);
  --more-tile-pressed: rgba(255, 255, 255, 0.157);
  --more-icon-badge: rgba(255, 255, 255, 0.094);

  /* Gallery tokens */
  --gallery-stage-bg: #14161A;
  --gallery-filmstrip-bg: #1B1D21;
  --gallery-tile-surface: #242830;
  --gallery-tile-border: rgba(255, 255, 255, 0.11);
  --gallery-selected-ring: #74A8FF;
  --gallery-selected-shadow: 0 4px 14px -2px rgba(0, 0, 0, 0.40), 0 0 0 1px rgba(116, 168, 255, 0.267);
  --gallery-stage-shadow: 0 16px 38px -10px rgba(0, 0, 0, 0.533), 0 3px 10px -2px rgba(0, 0, 0, 0.333);
  --gallery-frame-border: rgba(255, 255, 255, 0.133);
  --gallery-checker-light: #23272E;
  --gallery-checker-dark: #2D323B;
  --gallery-media-badge: rgba(16, 18, 22, 0.831);
  --gallery-card-surface: #21252C;
  --gallery-card-border: rgba(255, 255, 255, 0.11);
  --gallery-counter-pill: rgba(255, 255, 255, 0.102);
  --gallery-splitter-handle: rgba(255, 255, 255, 0.149);
  --gallery-splitter-hover: rgba(255, 255, 255, 0.345);

  /* Home dashboard tokens */
  --home-glass-bg: rgba(48, 48, 47, 0.80);
  --home-glass-blur: 24px;
  --home-expanded-glass-blur: 24px;
  --home-glass-rim: transparent;
  --home-glass-shadow: 0 0 0 0 transparent;
  --home-launchpad-scrim: linear-gradient(135deg, #2B3449 0%, #37353D 50%, #3B3049 100%);
  --home-tile-bg: rgba(63, 65, 72, 0.157);
  --home-edge: transparent;
  --home-canvas: transparent;
  --home-card-bg: #22252C;
  --home-card-subtle: #2A2E37;
  --home-card-border: #303540;
  --home-card-divider: #2D323C;
  --home-row-hover: #2B303A;
  --home-meter-track: #2E333D;
  --home-mini-seg-bg: #262A33;
  --home-kbd-bg: #2A2E37;
  --home-kbd-border: #383E4A;
  --home-script-run-bg: rgba(111, 209, 150, 0.141);
  --home-script-run-fg: #6FD196;
  --home-script-setup-bg: #2B303A;
  --home-script-setup-fg: #B8BEC8;

  /* Search highlight & scrollbars */
  --search-match-bg: rgba(234, 179, 8, 0.349);
  --search-match-fg: #FFFBEB;
  --scrollbar-thumb: rgba(184, 192, 204, 0.25);
  --scrollbar-thumb-hover: rgba(198, 206, 218, 0.60);
  --scrollbar-thumb-pressed: rgba(222, 228, 238, 0.82);

  /* Shadows (exact ThemeTokens.axaml values) */
  --shadow-sm: 0 0 2px 0 rgba(0, 0, 0, 0.439);
  --shadow-md: 0 0 34px -10px rgba(0, 0, 0, 0.565);
  --shadow-thumbnail: 0 0 3px 0 rgba(0, 0, 0, 0.439);
  --shadow-preview-bar: 0 0 4px 0 rgba(0, 0, 0, 0.141), 0 0 1px 0 rgba(255, 255, 255, 0.078);
  --shadow-settings: 0 0 8px 0 rgba(0, 0, 0, 0.18);
  --settings-surface-shadow: var(--shadow-settings);
  --shadow-control: 0 0 5px 0 rgba(0, 0, 0, 0.40), 0 0 1px 0 rgba(255, 255, 255, 0.141);
  --control-surface-shadow: var(--shadow-control);
  --shadow-card: 0 0 8px -3px rgba(0, 0, 0, 0.439), 0 0 3px -1px rgba(0, 0, 0, 0.345), inset 0 0 0 1px rgba(255, 255, 255, 0.094);
  --shadow-workspace: 0 0 6px 0 rgba(0, 0, 0, 0.502), 0 0 0 0.5px rgba(255, 255, 255, 0.141);
  --shadow-workspace-panel: 0 0 6px 0 rgba(0, 0, 0, 0.141), 0 0 0 0.5px rgba(255, 255, 255, 0.078);
  --workspace-panel-card-shadow: var(--shadow-workspace-panel);
  --shadow-column-stack: -6px 0 14px -2px rgba(0, 0, 0, 0.22), -1px 0 0 0 rgba(255, 255, 255, 0.078);
  --shadow-task: 0 8px 20px -4px rgba(0, 0, 0, 0.40), 0 2px 6px -1px rgba(0, 0, 0, 0.259);
  --shadow-window: 0 0 32px -6px rgba(0, 0, 0, 0.659);
  --shadow-popup: 0 0 20px -4px rgba(0, 0, 0, 0.69), 0 0 4px -1px rgba(0, 0, 0, 0.439);
  --popup-shadow: var(--shadow-popup);
  --shadow-popup-glass: 0 2px 9px 0 rgba(0, 0, 0, 0.141);
  --settings-card-css-shadow: var(--shadow-settings);
  --home-card-css-shadow: var(--shadow-settings);
  --shadow-pill-active: 0 1px 3px 0 rgba(0, 0, 0, 0.333), inset 0 1px 0 0 rgba(255, 255, 255, 0.118);
  --shadow-inset-hairline: inset 0 0 0 1px rgba(0, 0, 0, 0.212);
  --shadow-input-focus: 0 0 28px -18px rgba(0, 0, 0, 0.565), inset 0 0 0 1px rgba(0, 0, 0, 0.259);
  --shadow-home-search: 0 0 34px -22px rgba(0, 0, 0, 0.565), inset 0 0 0 1px rgba(0, 0, 0, 0.212);
  --shadow-home-search-focus: 0 0 42px -24px rgba(0, 0, 0, 0.627), inset 0 0 0 1px rgba(0, 0, 0, 0.259);
  --shadow-slider-thumb: 0 1px 2px 0 rgba(15, 26, 44, 0.133);
  --shadow-combobox-dropdown: 0 4px 16px -8px rgba(0, 0, 0, 0.439);
  --focus-outline-shadow: inset 0 0 0 2px #8AB4FF;
}
""";

    private const string ThemedBackdropLightTokens = """
:root {
  --window-bg: transparent;
  --workspace-content-bg: transparent;
  --workspace-surface-bg: transparent;
  --surface-elevated: rgba(255, 255, 255, 0.42);
  --surface-muted: rgba(255, 255, 255, 0.34);
  --workspace-preview-bg: rgba(255, 255, 255, 0.34);
  --view-mode-bg: rgba(15, 23, 42, 0.06);
  --file-list-header-glass-bg: rgba(255, 255, 255, 0.46);
  --popup-glass-bg-readable: rgba(252, 253, 255, 0.90);
  --workspace-info-bg: rgba(255, 255, 255, 0.24);
  --workspace-tab-bg: rgba(255, 255, 255, 0.32);
  --workspace-stripe-bg: var(--workspace-themed-stripe-bg);
  --dialog-group-bg: var(--themed-card-glass-bg);
  --dialog-divider: rgba(15, 23, 42, 0.08);
  --home-card-bg: var(--themed-card-glass-bg);
  --home-card-subtle: rgba(255, 255, 255, 0.62);
  --home-card-divider: rgba(15, 23, 42, 0.08);
  --home-row-hover: rgba(15, 23, 42, 0.06);
  --home-mini-seg-bg: rgba(15, 23, 42, 0.065);
  --pill-track: rgba(15, 23, 42, 0.07);
  --pill-active: rgba(255, 255, 255, 0.88);
  --settings-card-css-shadow: none;
  --home-card-css-shadow: none;
}
""";

    private const string ThemedBackdropDarkTokens = """
:root {
  --window-bg: transparent;
  --workspace-content-bg: transparent;
  --workspace-surface-bg: transparent;
  --surface-elevated: rgba(34, 37, 44, 0.48);
  --surface-muted: rgba(34, 37, 44, 0.38);
  --workspace-preview-bg: rgba(34, 37, 44, 0.38);
  --view-mode-bg: rgba(255, 255, 255, 0.08);
  --file-list-header-glass-bg: rgba(27, 29, 33, 0.52);
  --popup-glass-bg-readable: rgba(32, 35, 42, 0.92);
  --workspace-info-bg: rgba(27, 29, 33, 0.32);
  --workspace-tab-bg: rgba(27, 29, 33, 0.38);
  --workspace-stripe-bg: var(--workspace-themed-stripe-bg);
  --dialog-group-bg: var(--themed-card-glass-bg);
  --dialog-divider: rgba(255, 255, 255, 0.09);
  --home-card-bg: var(--themed-card-glass-bg);
  --home-card-subtle: rgba(44, 48, 56, 0.64);
  --home-card-divider: rgba(255, 255, 255, 0.09);
  --home-row-hover: rgba(255, 255, 255, 0.08);
  --home-mini-seg-bg: rgba(255, 255, 255, 0.08);
  --pill-track: rgba(255, 255, 255, 0.09);
  --pill-active: rgba(66, 72, 84, 0.88);
  --settings-card-css-shadow: none;
  --home-card-css-shadow: none;
}
""";

    public const string BaseCss = """
/* ===== Keyframes & Motion ===== */
@keyframes aw-fade-in {
  from { opacity: 0; }
  to { opacity: 1; }
}

@keyframes aw-slide-up {
  from { opacity: 0; transform: translateY(8px); }
  to { opacity: 1; transform: translateY(0); }
}

@keyframes aw-task-open {
  from { opacity: 0; transform: translateY(10px) scale(0.97); }
  to { opacity: 1; transform: translateY(0) scale(1); }
}

@keyframes aw-launchpad-open {
  from { opacity: 0; transform: scale(0.95); }
  to { opacity: 1; transform: scale(1); }
}

@keyframes aw-toast-in {
  from { opacity: 0; transform: translateY(12px) scale(0.96); }
  to { opacity: 1; transform: translateY(0) scale(1); }
}

@keyframes aw-pulse {
  0%, 100% { opacity: 1; }
  50% { opacity: 0.55; }
}

@keyframes aw-shimmer {
  0% { transform: translateX(-100%); }
  100% { transform: translateX(260%); }
}

/* ===== Base Reset ===== */
* {
  box-sizing: border-box;
  font-family: var(--font-ui);
  user-select: none;
  scrollbar-width: thin;
  scrollbar-color: var(--scrollbar-thumb) transparent;
}

.app-scroll-inner {
  scrollbar-width: none;
}

input,
textarea {
  user-select: text;
}

.selectable-text,
.copilot-assistant-bubble,
.copilot-user-bubble,
.settings-report-preview {
  user-select: text;
}

input::placeholder,
textarea::placeholder {
  color: var(--text-subtle);
  opacity: 1;
}

.app-shell {
  width: 100%;
  height: 100%;
  display: flex;
  flex-direction: column;
  background: var(--workspace-content-bg);
  color: var(--text-primary);
  border: none;
  box-shadow: none;
  overflow: hidden;
}

.titlebar {
  height: 44px;
  min-height: 44px;
  display: flex;
  flex-direction: row;
  align-items: stretch;
  background: var(--titlebar-bg);
  border: none;
  padding-left: 78px;
  padding-right: 8px;
  gap: 6px;
}

.tab-content-join {
  height: 8px;
  min-height: 8px;
  background: var(--workspace-tab-bg);
  flex-shrink: 0;
}

.tab-strip {
  flex: 1;
  display: flex;
  flex-direction: row;
  align-items: flex-end;
  gap: 2px;
  overflow: hidden;
  padding-top: 8px;
}

.tab-item {
  height: 36px;
  min-width: 96px;
  max-width: 220px;
  flex: 1;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 7px;
  padding: 0 10px 0 12px;
  border-radius: 9px 9px 0 0;
  background: transparent;
  color: var(--text-secondary);
  font-size: var(--font-size-body);
  cursor: pointer;
  transition: background-color 140ms ease, color 140ms ease;
}

.tab-item:hover {
  background: var(--interaction-hover);
  color: var(--text-primary);
}

.tab-item.active {
  background: var(--workspace-tab-bg);
  color: var(--text-primary);
  box-shadow: var(--shadow-workspace);
}

.tab-item-title {
  flex: 1;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.title-actions {
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 6px;
}

/* ===== Buttons ===== */
.btn {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  justify-content: center;
  gap: 6px;
  height: 30px;
  padding: 0 12px;
  border-radius: var(--interaction-radius);
  border: none;
  font-size: var(--font-size-body);
  font-weight: 500;
  white-space: nowrap;
  flex-shrink: 0;
  cursor: pointer;
  transition: background-color 120ms ease, opacity 120ms ease, transform 100ms ease;
}

.btn.compact {
  height: 26px;
  padding: 0 9px;
  font-size: var(--font-size-label);
}

.btn.primary {
  background: var(--accent);
  color: var(--btn-primary-fg);
}

.btn.primary:hover {
  background: var(--accent-hover);
}

.btn.primary:active {
  background: var(--accent-pressed);
}

.btn.secondary {
  background: var(--surface-elevated);
  color: var(--text-primary);
  box-shadow: var(--shadow-control);
}

.btn.secondary:hover {
  background: var(--interaction-hover);
}

.btn.secondary:active {
  background: var(--interaction-pressed);
}

.btn:focus-visible,
.workspace-nav-button:focus-visible,
.segment-btn:focus-visible,
.sidebar-item:focus-visible,
.delivery-tab:focus-visible,
.settings-pill-item:focus-visible,
.more-column-chip:focus-visible,
.more-tool-tile:focus-visible,
.home-tag-pill:focus-visible,
.tag-chip:focus-visible,
.pagination-btn:focus-visible {
  outline: none;
  box-shadow: var(--focus-outline-shadow);
}

.btn.ghost {
  background: transparent;
  color: var(--text-secondary);
}

.btn.ghost:hover {
  background: var(--interaction-hover);
  color: var(--text-primary);
}

.btn.ghost:active {
  background: var(--interaction-pressed);
}

.btn.icon-btn {
  width: 28px;
  height: 28px;
  padding: 0;
  border-radius: var(--radius-md);
}

.btn.title-update-button {
  height: 24px;
  padding: 0 10px;
  border-radius: var(--radius-full);
  background: var(--update-badge-bg);
  color: var(--update-badge-fg);
  font-size: var(--font-size-caption);
  font-weight: 600;
}

.btn.title-update-button:hover {
  background: var(--update-badge-hover);
}

.btn.title-update-button:active {
  background: var(--update-badge-pressed);
}

/* ===== Layout Shell ===== */
.workspace-host {
  flex: 1;
  display: flex;
  flex-direction: row;
  padding: 0 8px 8px 8px;
  background: var(--workspace-content-bg);
  gap: 8px;
  min-height: 0;
  overflow: hidden;
}

.card-clip-inner {
  border-radius: 10px;
  overflow: hidden;
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
}

.sidebar-surface {
  width: 240px;
  min-width: 180px;
  max-width: 340px;
  margin: 4px 4px 4px 4px;
  border: none;
  border-radius: 10px;
  background: var(--surface-elevated);
  box-shadow: none;
  overflow: visible;
  display: flex;
  flex-direction: column;
}

.sidebar-surface.rail-mode {
  width: 48px;
  min-width: 48px;
  max-width: 48px;
}

.sidebar-section-header {
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  font-size: 11px;
  font-weight: 600;
  color: var(--sidebar-section-title);
  letter-spacing: 0.33px;
  min-height: 24px;
  padding: 3px 8px 3px 10px;
  border-radius: 7px;
}

.sidebar-item {
  min-height: 28px;
  padding: 3px 8px 3px 10px;
  margin: 1px 4px;
  border-radius: 8px;
  font-size: 13px;
  color: var(--text-primary);
  background: transparent;
  cursor: pointer;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
  transition: background-color 110ms ease, box-shadow 110ms ease;
}

.sidebar-item:hover {
  background: var(--sidebar-hover-bg);
  box-shadow: var(--sidebar-hover-outline);
}

.sidebar-item.active {
  background: var(--sidebar-selected-bg);
  box-shadow: var(--sidebar-selected-outline);
  color: var(--text-primary);
  font-weight: 500;
}

.sidebar-footer {
  border-top: 1px solid var(--sidebar-divider);
  background: var(--sidebar-footer-grad);
  padding: 6px 4px;
  border-radius: 0 0 10px 10px;
  flex-shrink: 0;
}

.sidebar-count-pill {
  background: var(--sidebar-badge-bg);
  color: var(--sidebar-badge-fg);
  border-radius: 999px;
  font-size: 10px;
  font-weight: 600;
  padding: 1px 6px;
  margin-left: auto;
}

.sidebar-pin-slot {
  height: 28px;
  border-radius: 7px;
  background: var(--sidebar-pin-slot-bg);
  border: 1px dashed var(--sidebar-pin-slot-border);
}

.sidebar-pin-line {
  height: 2px;
  background: var(--accent);
  border-radius: 999px;
  pointer-events: none;
}

.sidebar-badge {
  margin-left: auto;
  padding: 1px 6px;
  border-radius: var(--radius-full);
  background: var(--sidebar-badge-bg);
  color: var(--sidebar-badge-fg);
  font-size: var(--font-size-meta);
}

.workspace-surface {
  flex: 1;
  display: flex;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
  border: none;
  border-radius: 0;
  background: var(--workspace-surface-bg);
  box-shadow: none;
  overflow: hidden;
}

.workspace-surface.split {
  border-radius: var(--radius-lg);
  box-shadow: var(--shadow-workspace);
}

.workspace-panel-card {
  margin: 4px 4px 0 4px;
  border: none;
  border-radius: 10px;
  background: var(--workspace-content-bg);
  box-shadow: none;
  overflow: visible;
}

/* ===== Navigation & Toolbar ===== */
.nav-row {
  height: 40px;
  min-height: 40px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
  padding: 0 12px;
  border: none;
}

.workspace-nav-button {
  width: 32px;
  height: 32px;
  min-width: 32px;
  min-height: 32px;
  padding: 0;
  display: flex;
  align-items: center;
  justify-content: center;
  background: transparent;
  border: none;
  border-radius: var(--interaction-radius);
  color: var(--text-secondary);
  cursor: pointer;
  flex-shrink: 0;
  transition: background-color 110ms ease, opacity 110ms ease;
}

.workspace-nav-button:hover {
  background: var(--interaction-hover);
}

.workspace-nav-button:active {
  background: var(--interaction-pressed);
}

.workspace-nav-button.disabled,
.workspace-nav-button:disabled {
  opacity: 0.45;
  cursor: default;
  pointer-events: none;
}

.fsb-header-action {
  opacity: 0;
  pointer-events: none;
  transition: background-color 110ms ease, opacity 110ms ease;
}

.fsb-section-header:hover .fsb-header-action,
.fsb-section-header:focus-within .fsb-header-action,
.fsb-header-action:focus-visible {
  opacity: 1;
  pointer-events: auto;
}

.fsb-item-action {
  opacity: 0;
  pointer-events: none;
  transition: background-color 110ms ease, opacity 110ms ease;
}

.fsb-item:hover .fsb-item-action,
.fsb-item:focus-within .fsb-item-action,
.fsb-item-action:focus-visible {
  opacity: 1;
  pointer-events: auto;
}

.vtab-close-btn {
  opacity: 0;
  pointer-events: none;
  transition: opacity 110ms ease, background-color 110ms ease;
}

.vtab-card:hover .vtab-close-btn,
.vtab-card:focus-within .vtab-close-btn,
.vtab-close-btn.visible {
  opacity: 1;
  pointer-events: auto;
}

.fsb-root.light.rail-mode .fsb-item.active,
.fsb-root.light.rail-mode .fsb-item.active:hover {
  background: rgba(15, 23, 42, 0.045);
  box-shadow: none;
}

.fsb-root.light.rail-mode .fsb-item:focus-visible,
.fsb-root.light.rail-mode .fsb-item.active:focus-visible {
  outline: none;
  box-shadow: var(--focus-outline-shadow);
}

.delivery-panel {
  background: var(--dialog-content-bg);
  border-radius: var(--radius-lg);
  border: 0.5px solid var(--window-border);
  box-sizing: border-box;
}

.delivery-tab {
  height: 28px;
  min-height: 28px;
  padding: 0 8px;
  border: 1px solid transparent;
  border-radius: var(--interaction-radius);
  display: flex;
  align-items: center;
  gap: 6px;
  background: transparent;
  color: var(--text-primary);
  cursor: pointer;
  box-sizing: border-box;
  transition: background-color 110ms ease, border-color 110ms ease;
}

.delivery-tab-text {
  height: 18px;
  line-height: 18px;
  font-size: 13px;
  white-space: nowrap;
}

.delivery-tab:hover {
  background: var(--interaction-hover);
}

.delivery-tab.selected {
  background: var(--interaction-selected);
  border-color: var(--accent);
}

.delivery-drop-surface {
  background: var(--dialog-content-bg);
  border-radius: var(--radius-lg);
  border: 1px solid transparent;
  box-sizing: border-box;
  transition: background-color 110ms ease, box-shadow 110ms ease;
}

.delivery-drop-surface.drag-over {
  background: var(--sidebar-hover-bg);
  box-shadow: var(--sidebar-hover-outline);
}

.breadcrumb-bar {
  flex: 1;
  height: 30px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 4px;
  padding: 0 10px;
  border: none;
  border-radius: 8px;
  background: var(--surface-elevated);
  box-shadow: var(--control-surface-shadow);
  font-size: var(--font-size-label);
  color: var(--text-secondary);
  overflow: hidden;
}

.breadcrumb-segment {
  padding: 2px 6px;
  border-radius: var(--radius-sm);
  cursor: pointer;
  white-space: nowrap;
}

.breadcrumb-segment:hover {
  background: var(--interaction-hover);
  color: var(--text-primary);
}

.breadcrumb-segment.current {
  color: var(--text-primary);
  font-weight: 500;
}

.search-pill {
  width: 220px;
  height: 28px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 6px;
  padding: 0 8px;
  border-radius: var(--radius-md);
  background: var(--surface-elevated);
  box-shadow: var(--shadow-control);
}

.search-input {
  flex: 1;
  border: none;
  outline: none;
  background: transparent;
  color: var(--text-primary);
  font-size: var(--font-size-label);
  caret-color: var(--input-caret);
}

.breadcrumb-input,
.omnibox-input,
.settings-inline-input {
  flex: 1;
  min-width: 0;
  border: none;
  outline: none;
  background: transparent;
  color: var(--text-primary);
  font-size: var(--font-size-label);
  caret-color: var(--input-caret);
  box-shadow: none;
}

.breadcrumb-input:hover,
.breadcrumb-input:focus,
.omnibox-input:hover,
.omnibox-input:focus,
.settings-inline-input:hover,
.settings-inline-input:focus {
  border: none;
  outline: none;
  background: transparent;
  box-shadow: none;
}

.toolbar-popup,
.omnibox-popup {
  border: none;
  border-radius: 12px;
  background: transparent;
}

.toolbar-row {
  height: 40px;
  min-height: 40px;
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  gap: 4px;
  padding: 0 12px;
  border: none;
}

.view-mode-segmented {
  width: 164px;
  height: 32px;
  background: var(--view-mode-bg);
  border-radius: 8px;
  padding: 2px;
  position: relative;
  display: flex;
  flex-direction: row;
  align-items: center;
}

.view-mode-segmented.five {
  width: 164px;
}

.view-mode-segmented.three {
  width: 100px;
}

.popup-seg-track {
  width: 100%;
  height: 30px;
  padding: 2px;
  border-radius: 8px;
  background: var(--view-mode-bg);
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 2px;
  box-sizing: border-box;
}

.popup-seg-track .segment-btn {
  flex: 1;
  min-width: 0;
  height: 26px;
  padding: 0 6px;
  border-radius: 6px;
  gap: 4px;
  font-size: var(--font-size-caption);
}

.popup-seg-track .segment-btn.active {
  background: var(--view-mode-selected);
  color: var(--text-primary);
  font-weight: 500;
  box-shadow: var(--shadow-pill-active);
}

.view-mode-slider-thumb {
  position: absolute;
  top: 2px;
  left: 2px;
  width: 32px;
  height: 28px;
  border-radius: 6px;
  background: var(--view-mode-selected);
  box-shadow: var(--control-surface-shadow);
  transition: transform 0.18s cubic-bezier(0.2, 0.9, 0.3, 1);
  pointer-events: none;
}

.segment-btn {
  height: 24px;
  min-width: 28px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  padding: 0 8px;
  border: none;
  border-radius: 5px;
  background: transparent;
  color: var(--text-secondary);
  font-size: var(--font-size-label);
  white-space: nowrap;
  flex-shrink: 0;
  cursor: pointer;
  transition: background-color 140ms ease, box-shadow 140ms ease, color 140ms ease;
}

.segment-btn:hover {
  color: var(--text-primary);
}

.segment-btn.active {
  background: var(--interaction-selected);
  color: var(--text-primary);
  font-weight: 600;
  box-shadow: none;
}

/* ===== File List & Status ===== */
.file-list-container {
  flex: 1;
  display: flex;
  flex-direction: column;
  min-height: 0;
  overflow: hidden;
  position: relative;
}

.file-list-header {
  height: 38px;
  min-height: 38px;
  display: flex;
  flex-direction: row;
  align-items: center;
  padding: 0 13px;
  border: none;
  background: var(--file-list-header-glass-bg);
  font-size: var(--font-size-caption);
  color: var(--text-muted);
  font-weight: 500;
  user-select: none;
}

.status-bar {
  height: 28px;
  min-height: 28px;
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  padding: 0 8px 0 12px;
  border: none;
  background: transparent;
  color: var(--text-muted);
  font-size: 11px;
}

/* ===== Info Panel ===== */
.info-panel {
  width: 280px;
  min-width: 240px;
  display: flex;
  flex-direction: column;
  padding: 14px;
  gap: 10px;
  border: none;
  border-radius: var(--radius-lg);
  background: var(--surface-elevated);
  box-shadow: none;
  overflow: visible;
}

.info-section-title {
  font-size: var(--font-size-caption);
  font-weight: 600;
  color: var(--text-muted);
  margin-top: 6px;
}

.info-field-row {
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  padding: 6px 0;
  border-bottom: 1px solid var(--dialog-divider);
  font-size: var(--font-size-label);
  gap: 8px;
}

.info-field-label {
  color: var(--text-muted);
  white-space: nowrap;
}

.info-field-value {
  color: var(--text-primary);
  text-align: right;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.info-source-badge {
  padding: 1px 4px;
  border-radius: 3px;
  background: var(--interaction-selected);
  color: var(--accent);
  font-size: 9px;
  font-weight: 600;
}

/* ===== Settings ===== */
.settings-group {
  display: flex;
  flex-direction: column;
  border-radius: var(--radius-lg);
  background: var(--dialog-group-bg);
  box-shadow: var(--settings-card-css-shadow);
  overflow: hidden;
}

.settings-row {
  min-height: 40px;
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  padding: 8px 14px;
  gap: 12px;
  border-bottom: 1px solid var(--dialog-divider);
  font-size: var(--font-size-body);
}

.settings-row:last-child {
  border-bottom: none;
}

.settings-pill-track {
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 2px;
  padding: 3px;
  border: none;
  border-radius: 9px;
  background: var(--pill-track);
}

.settings-pill-item {
  flex: 1;
  min-width: 0;
  height: 28px;
  min-height: 28px;
  padding: 0 8px;
  border: none;
  border-radius: 7px;
  background: transparent;
  color: var(--text-secondary);
  font-size: var(--font-size-label);
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  justify-content: center;
  gap: 5px;
  cursor: pointer;
  white-space: nowrap;
  transition: background-color 120ms ease, color 120ms ease, box-shadow 120ms ease;
}

.settings-pill-item:hover {
  background: var(--pill-hover);
  color: var(--text-primary);
}

.settings-pill-item.active {
  background: var(--pill-active);
  color: var(--text-primary);
  font-weight: 600;
  box-shadow: var(--shadow-pill-active);
}

.settings-about-nav {
  margin-top: 8px;
  padding-top: 8px;
  border-top: 1px solid var(--dialog-divider);
}

/* ===== Home Dashboard (HomeStyles.axaml) ===== */
.home-grid {
  display: flex;
  flex-direction: column;
  gap: 14px;
  padding: 20px 24px;
  overflow-y: auto;
  flex: 1;
}

.home-search-box {
  height: 38px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
  padding: 0 12px;
  border: none;
  border-radius: var(--radius-lg);
  background: var(--home-card-bg);
  box-shadow: var(--home-card-css-shadow);
}

.home-card-surface {
  border: none;
  border-radius: var(--radius-lg);
  background: var(--home-card-bg);
  box-shadow: var(--home-card-css-shadow);
  padding: 14px 16px;
  display: flex;
  flex-direction: column;
  gap: 10px;
}

.home-card-surface.drop-target {
  box-shadow: 0 0 0 1.5px var(--accent);
  background: var(--accent-medium);
}

.home-location {
  min-width: 0;
  font-size: var(--font-size-caption);
  color: var(--text-muted);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.home-card-toolbar {
  padding: 10px 12px 4px 12px;
  border-bottom: 1px solid var(--home-card-divider);
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}

.home-mini-segmented {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  gap: 2px;
  padding: 2px;
  border: none;
  border-radius: 7px;
  background: var(--home-mini-seg-bg);
  box-shadow: var(--shadow-sm);
}

.home-disk-card {
  flex: 1;
  min-width: 0;
  padding: 11px 13px;
  border-radius: var(--radius-lg);
  background: var(--home-card-bg);
  box-shadow: var(--home-card-css-shadow);
  display: flex;
  flex-direction: column;
  gap: 8px;
  cursor: pointer;
  transition: background-color 120ms ease, box-shadow 120ms ease;
}

.home-disk-card:hover,
.home-preset-card:hover {
  background: var(--home-row-hover);
}

.home-preset-card {
  cursor: pointer;
  transition: background-color 120ms ease, box-shadow 120ms ease;
}

.home-grid-tile {
  transition: background-color 120ms ease, box-shadow 120ms ease;
}
.home-grid-tile:hover {
  background: var(--home-row-hover) !important;
}

.home-disk-eject {
  opacity: 0;
  pointer-events: none;
  transition: opacity 110ms ease, background-color 110ms ease;
}

.home-disk-card:hover .home-disk-eject,
.home-disk-card:focus-within .home-disk-eject,
.home-disk-eject:focus-visible {
  opacity: 1;
  pointer-events: auto;
}

.home-disk-meter-track {
  height: 5px;
  border-radius: var(--radius-full);
  background: var(--home-meter-track);
  overflow: hidden;
}

.home-disk-meter-fill {
  height: 5px;
  border-radius: var(--radius-full);
  background: var(--accent);
}

.home-disk-meter-fill.warn {
  background: var(--warning);
}

.home-row-container {
  position: relative;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
  padding: 6px 8px;
  border-radius: var(--radius-md);
  background: transparent;
  transition: background-color 110ms ease;
}

.home-row-container:hover {
  background: var(--home-row-hover);
}

.home-row-meta {
  opacity: 1;
  transition: opacity 110ms ease;
}

.home-row-container:hover .home-row-meta,
.home-row-container:focus-within .home-row-meta {
  opacity: 0;
  pointer-events: none;
}

.home-row-actions {
  opacity: 0;
  pointer-events: none;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 2px;
  transition: opacity 110ms ease;
}

.home-row-container:hover .home-row-actions,
.home-row-container:focus-within .home-row-actions {
  opacity: 1;
  pointer-events: auto;
}

.home-tag-pill {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  gap: 5px;
  padding: 3px 10px;
  border-radius: var(--radius-full);
  background: var(--home-card-subtle);
  color: var(--text-secondary);
  font-size: var(--font-size-caption);
  box-shadow: var(--shadow-sm);
  cursor: pointer;
  transition: background-color 120ms ease, color 120ms ease;
}

.home-tag-pill:hover {
  background: var(--home-row-hover);
  color: var(--text-primary);
}

.home-tag-pill.active {
  background: var(--interaction-selected);
  color: var(--accent);
  font-weight: 500;
}

.home-script-run {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  justify-content: center;
  gap: 4px;
  padding: 3px 9px;
  border-radius: var(--radius-full);
  background: var(--home-script-run-bg);
  color: var(--home-script-run-fg);
  font-size: var(--font-size-caption);
  font-weight: 500;
  border: none;
  cursor: pointer;
}

.home-kbd-badge {
  padding: 2px 6px;
  border-radius: 5px;
  background: var(--home-kbd-bg);
  color: var(--text-muted);
  font-family: var(--font-shortcut);
  font-size: var(--font-size-meta);
  box-shadow: var(--shadow-sm);
}

.home-git-pill {
  padding: 1px 5px;
  border-radius: var(--radius-sm);
  background: var(--home-card-subtle);
  color: var(--text-secondary);
  font-size: var(--font-size-caption);
  box-shadow: var(--shadow-sm);
}

/* ===== Tag Chips ===== */
.tag-chip {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  justify-content: center;
  gap: 6px;
  height: 26px;
  padding: 0 10px;
  border-radius: var(--radius-full);
  border: none;
  background: var(--surface-elevated);
  color: var(--text-primary);
  font-size: var(--font-size-label);
  box-shadow: var(--shadow-sm);
  cursor: pointer;
  transition: background-color 120ms ease;
}

.tag-chip:hover {
  background: var(--interaction-hover);
}

.tag-label {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.tag-count {
  padding: 1px 5px;
  border-radius: var(--radius-full);
  background: var(--sidebar-badge-bg);
  color: var(--text-muted);
  font-size: var(--font-size-meta);
}

/* ===== Copilot (CopilotStyles.axaml) ===== */
.copilot-composer {
  background: var(--surface-elevated);
  border-radius: var(--radius-lg);
  padding: 10px 8px;
  box-shadow: var(--shadow-card);
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.copilot-bubble-user {
  align-self: flex-end;
  max-width: 85%;
  padding: 8px 11px;
  border-radius: var(--radius-lg);
  background: var(--interaction-selected);
  color: var(--text-primary);
  font-size: var(--font-size-body);
  line-height: var(--line-height-body);
}

.copilot-bubble-assistant {
  align-self: flex-start;
  max-width: 92%;
  padding: 8px 11px;
  border-radius: var(--radius-lg);
  background: var(--surface-muted);
  color: var(--text-primary);
  font-size: var(--font-size-body);
  line-height: var(--line-height-body);
  box-shadow: var(--shadow-settings);
}

.copilot-tool-card,
.copilot-thinking-card {
  background: var(--surface-elevated);
  border-radius: var(--radius-lg);
  padding: 6px 8px;
  box-shadow: var(--shadow-settings);
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.copilot-tool-details {
  margin: 3px 0 1px 11px;
  padding: 1px 0 1px 10px;
  border-left: 1px solid var(--border-color);
  font-size: var(--font-size-caption);
  color: var(--text-muted);
}

.copilot-attachment-chip {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  gap: 4px;
  padding: 3px;
  border-radius: var(--radius-sm);
  background: var(--surface-muted);
  color: var(--text-primary);
  font-size: var(--font-size-caption);
  box-shadow: var(--shadow-sm);
  position: relative;
}

/* ===== Compact Toggle Switch ===== */
.toggle-switch-host {
  display: inline-flex;
  align-items: center;
  justify-content: flex-end;
  flex-shrink: 0;
  overflow: visible;
}

.toggle-switch {
  width: 36px;
  height: 20px;
  min-width: 36px;
  min-height: 20px;
  padding: 2px;
  margin: 0;
  border: none;
  border-radius: 10px;
  background: var(--switch-off);
  display: inline-flex;
  align-items: center;
  flex-shrink: 0;
  overflow: visible;
  cursor: pointer;
  outline: none;
  transition: background-color 120ms ease, opacity 120ms ease, box-shadow 120ms ease;
}

.toggle-switch:hover,
.toggle-switch.hovered {
  background: var(--switch-off-hover);
}

.toggle-switch:active,
.toggle-switch.pressed {
  background: var(--switch-off-pressed);
}

.toggle-switch.on {
  background: var(--switch-on);
}

.toggle-switch.on:hover,
.toggle-switch.on.hovered {
  background: var(--switch-on-hover);
}

.toggle-switch.on:active,
.toggle-switch.on.pressed {
  background: var(--switch-on-pressed);
}

.toggle-switch:focus {
  outline: none;
}

.toggle-switch:focus-visible {
  outline: none;
  box-shadow: 0 0 0 2px var(--focus-ring);
}

.toggle-switch.disabled,
.toggle-switch[aria-disabled="true"] {
  opacity: var(--interaction-disabled-opacity);
  cursor: default;
  pointer-events: none;
}

.toggle-switch.disabled:hover,
.toggle-switch.disabled:active {
  background: var(--switch-off);
}

.toggle-switch.on.disabled:hover,
.toggle-switch.on.disabled:active {
  background: var(--switch-on);
}

.toggle-knob {
  width: 16px;
  height: 16px;
  border-radius: 8px;
  background: var(--switch-knob);
  box-shadow: var(--switch-knob-shadow);
  flex-shrink: 0;
  pointer-events: none;
  transform: translateX(0px);
  transition: transform 150ms cubic-bezier(0.22, 1, 0.36, 1);
}

.toggle-switch.on .toggle-knob {
  transform: translateX(16px);
}

.toggle-switch.dragging .toggle-knob {
  transition: none;
}

/* ===== Modals, Overlays, More Panel, Launchpad & Toasts ===== */
.modal-overlay {
  position: absolute;
  inset: 0;
  background: rgba(0, 0, 0, 0.28);
  display: flex;
  align-items: center;
  justify-content: center;
  z-index: 100;
  animation: aw-fade-in 160ms ease both;
}

.dialog-card {
  border-radius: var(--radius-xl);
  background: var(--dialog-content-bg);
  box-shadow: var(--shadow-window);
  display: flex;
  flex-direction: column;
  overflow: hidden;
  max-width: 92%;
  max-height: 90%;
  animation: aw-slide-up 200ms cubic-bezier(0.22, 1, 0.36, 1) both;
}

.sort-popover {
  position: relative;
  min-width: 188px;
  padding: 6px;
  border: none;
  border-radius: 12px;
  background: transparent;
  display: flex;
  flex-direction: column;
  gap: 2px;
  z-index: 1;
}

.more-panel {
  position: relative;
  width: 100%;
  padding: 12px;
  border: none;
  border-radius: 12px;
  background: transparent;
  display: flex;
  flex-direction: column;
  gap: 10px;
  z-index: 1;
}

.ws-display-popup,
.fl-filter-popup {
  border: none;
  background: transparent;
}

.pagination-bar {
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 6px;
  flex-shrink: 0;
}

.pagination-btn {
  width: 26px;
  height: 26px;
  min-width: 26px;
  min-height: 26px;
  padding: 0;
  border: none;
  border-radius: 6px;
  background: transparent;
  color: var(--text-secondary);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  transition: background-color 110ms ease, color 110ms ease, opacity 110ms ease;
}

.pagination-btn:hover {
  background: var(--interaction-hover);
  color: var(--text-primary);
}

.pagination-btn.disabled,
.pagination-btn:disabled {
  opacity: 0.35;
  pointer-events: none;
  cursor: default;
}

.more-panel-dock {
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 2px;
  padding: 3px;
  border-radius: var(--radius-md);
  background: var(--more-tile-bg);
}

.more-column-chip {
  height: 32px;
  min-height: 32px;
  min-width: 0;
  padding: 0 10px;
  border: none;
  border-radius: var(--radius-md);
  background: var(--more-tile-bg);
  color: var(--text-secondary);
  font-size: var(--font-size-label);
  font-weight: 500;
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  justify-content: center;
  gap: 5px;
  cursor: pointer;
  transition: background-color 110ms ease, color 110ms ease;
}

.more-column-chip:hover {
  background: var(--more-tile-hover);
  color: var(--text-primary);
}

.more-column-chip.active {
  background: var(--interaction-selected);
  color: var(--accent);
  font-weight: 600;
}

.more-column-chip.active:hover {
  background: var(--interaction-selected-hover);
  color: var(--accent);
}

.more-tool-tile {
  height: 38px;
  min-height: 38px;
  min-width: 0;
  padding: 0 11px;
  border: none;
  border-radius: var(--radius-md);
  background: var(--more-tile-bg);
  color: var(--text-primary);
  font-size: var(--font-size-label);
  font-weight: 500;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
  cursor: pointer;
  transition: background-color 110ms ease;
}

.more-tool-tile:hover {
  background: var(--more-tile-hover);
}

.more-tool-tile:active {
  background: var(--more-tile-pressed);
}

.btn.disabled {
  opacity: var(--interaction-disabled-opacity);
  pointer-events: none;
  cursor: default;
}

.segmented-control {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  gap: 2px;
  padding: 3px;
  border-radius: 9px;
  background: var(--pill-track);
}

.segmented-control .segment-btn {
  height: 26px;
  min-height: 26px;
  padding: 0 12px;
  border-radius: 7px;
  font-size: var(--font-size-label);
  color: var(--text-secondary);
  background: transparent;
  box-shadow: none;
}

.segmented-control .segment-btn:hover {
  color: var(--text-primary);
  background: var(--pill-hover);
}

.segmented-control .segment-btn.active {
  background: var(--interaction-selected);
  color: var(--text-primary);
  font-weight: 600;
  box-shadow: none;
}

/* ===== Plugin Marketplace & Settings (SettingsStyles.axaml) ===== */
.plugins-page {
  max-width: 980px;
  gap: 16px;
}

.plugin-icon-box {
  background: var(--surface-muted);
  display: flex;
  align-items: center;
  justify-content: center;
  overflow: hidden;
  flex-shrink: 0;
}

.plugin-official-text {
  color: var(--success);
  font-weight: 500;
}

.plugin-pending-text {
  color: var(--text-muted);
}

.plugin-hero-badge {
  display: inline-flex;
  align-items: center;
  align-self: flex-start;
  background: var(--interaction-selected);
  color: var(--accent);
  border-radius: 6px;
  padding: 3px 8px;
  font-size: var(--font-size-caption);
  line-height: 16px;
  font-weight: 600;
}

.plugin-tag-pill {
  display: inline-flex;
  align-items: center;
  background: var(--surface-muted);
  color: var(--text-secondary);
  border-radius: 6px;
  padding: 2px 7px;
  font-size: 11px;
  line-height: 16px;
}

.plugin-search-input {
  width: 220px;
  height: 28px;
  min-height: 28px;
  padding: 0 10px;
  border-radius: var(--radius-md);
  background: var(--surface-elevated);
  box-shadow: var(--shadow-control);
  color: var(--text-primary);
  font-size: var(--font-size-label);
  border: none;
  outline: none;
  caret-color: var(--input-caret);
}

.plugin-title-link {
  background: transparent;
  border: none;
  padding: 0;
  color: var(--text-primary);
  cursor: pointer;
  text-align: left;
  display: inline-flex;
  align-items: center;
  min-width: 0;
  max-width: 100%;
  transition: color 110ms ease;
}

.plugin-title-link:hover {
  color: var(--accent);
}

.plugin-inline-action {
  height: 22px;
  min-height: 22px;
  padding: 0 6px;
  border-radius: 6px;
  background: transparent;
  border: none;
  color: var(--text-muted);
  font-size: var(--font-size-caption);
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  justify-content: center;
  gap: 4px;
  cursor: pointer;
  white-space: nowrap;
  transition: background-color 110ms ease, color 110ms ease;
}

.plugin-inline-action:hover {
  background: var(--interaction-hover);
  color: var(--text-primary);
}

.plugin-category-chip {
  height: 28px;
  min-height: 28px;
  padding: 0 10px;
  border-radius: 8px;
  background: transparent;
  border: none;
  color: var(--text-secondary);
  font-size: var(--font-size-label);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  white-space: nowrap;
  transition: background-color 110ms ease, color 110ms ease;
}

.plugin-category-chip:hover {
  background: var(--interaction-hover);
  color: var(--text-primary);
}

.plugin-category-chip.active {
  background: var(--interaction-selected);
  color: var(--text-primary);
  font-weight: 600;
}

.plugin-liked,
.plugin-liked span {
  color: var(--danger);
}

.plugin-select-option {
  transition: background-color 100ms ease;
}

.plugin-select-option:hover {
  background: var(--interaction-hover);
}

.plugin-select-option.selected:hover {
  background: var(--interaction-selected-hover);
}

.more-tile {
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 6px;
  padding: 10px;
  border-radius: var(--radius-md);
  background: var(--more-tile-bg);
  color: var(--text-primary);
  font-size: var(--font-size-caption);
  cursor: pointer;
  transition: background-color 110ms ease;
}

.more-tile:hover {
  background: var(--more-tile-hover);
}

.more-tile:active {
  background: var(--more-tile-pressed);
}

.task-panel-enter {
  animation: none;
}

.toast-enter {
  animation: aw-toast-in 180ms cubic-bezier(0.16, 1, 0.3, 1) both;
}

.launchpad-sheet {
  border-radius: var(--radius-xl);
  border: 0.5px solid var(--home-glass-rim);
  background: var(--home-glass-bg);
  box-shadow: none;
  backdrop-filter: blur(var(--home-expanded-glass-blur));
  animation: none;
}

/* ===== Progress Controls ===== */
.aw-progress-bar {
  width: 100%;
  height: 5px;
  border-radius: var(--radius-full);
  background: var(--slider-rail);
  overflow: hidden;
  position: relative;
}

.aw-progress-fill {
  height: 100%;
  border-radius: var(--radius-full);
  background: var(--slider-fill);
  transition: width 200ms cubic-bezier(0.22, 1, 0.36, 1);
}

.aw-progress-fill.warn {
  background: var(--warning);
}

.aw-progress-indeterminate {
  position: absolute;
  top: 0;
  bottom: 0;
  width: 40%;
  border-radius: var(--radius-full);
  background: linear-gradient(90deg, transparent 0%, var(--slider-fill) 35%, var(--progress-ring-end) 65%, transparent 100%);
  animation: aw-shimmer 1300ms cubic-bezier(0.4, 0, 0.2, 1) infinite;
}

/* ===== Reduced Motion Accessibility ===== */
@media (prefers-reduced-motion: reduce) {
  *, *::before, *::after {
    animation-duration: 0.01ms !important;
    animation-iteration-count: 1 !important;
    transition-duration: 0.01ms !important;
  }
}
""";
}
