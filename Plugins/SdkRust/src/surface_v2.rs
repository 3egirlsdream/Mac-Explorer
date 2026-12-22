use crate::surface::PluginConfirmModal;
use crate::{PluginFormSchema, PluginHostAction, PluginInvocation, PluginResult, PluginUiAction};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::{BTreeMap, BTreeSet};

/// Current plugin protocol API version supporting A2UI v2.
pub const API_VERSION: i32 = 4;
/// Current A2UI schema version.
pub const A2UI_VERSION: i32 = 2;

/// All 47 native A2UI v2 catalog component types supported by the host renderer.
pub const A2UI_V2_COMPONENTS: &[&str] = &[
    "flex", "row", "column", "wrap", "grid", "responsive_grid", "dock",
    "split_pane", "overlay", "box", "card", "pane", "pane_header", "pane_footer",
    "tabs", "expander", "scroll", "divider", "spacer", "empty_state", "drop_zone",
    "repeat", "list", "table",
    "text", "icon", "badge", "chip", "banner", "progress",
    "button", "segmented", "slider", "toggle", "checkbox", "text_input",
    "number_input", "select", "color_picker", "file_picker",
    "image", "canvas", "zoom_viewport", "compare_slider", "diff_viewer",
    "markdown", "code_block",
];

/// Supported A2UI v2 binding operator keys.
pub const A2UI_V2_BINDING_OPS: &[&str] = &[
    "path", "format", "template", "expr", "equalsValue", "notEqualsValue",
    "gt", "gte", "lt", "lte", "notEmpty", "negate", "all", "any", "map", "fallback",
];

/// Supported zero-IPC `localOn` action operations.
pub const A2UI_V2_LOCAL_ACTION_OPS: &[&str] = &[
    "set", "toggle", "clear", "append", "remove", "increment", "reset",
];

/// Supported incremental `patchNodes` operations.
pub const A2UI_V2_PATCH_OPS: &[&str] = &[
    "replace", "update", "remove", "appendChild", "insertChild", "clearChildren",
];

/// Supported `canvas` layer types and feature identifiers.
pub const A2UI_V2_CANVAS_FEATURES: &[&str] = &[
    "rect", "gradient", "image", "svg", "text", "line", "qr",
    "rotation", "anchor", "blendMode", "tile", "livePointer",
    "srcRect", "flipX", "flipY", "tone", "blurMask",
];

/// Strict whitelist of pure functions allowed inside `PluginUiV2Binding.expr` and `{ "$expr": ... }`.
pub const EXPR_ALLOWED_FUNCTIONS: &[&str] = &[
    "min", "max", "clamp", "round", "floor", "ceil", "abs",
    "len", "upper", "lower", "trim", "coalesce", "concat", "string",
];

fn default_a2ui_version() -> i32 { A2UI_VERSION }
fn default_surface_id() -> String { "main".to_string() }
fn default_presentation() -> String { "dialog".to_string() }
fn default_size_to_content() -> String { "none".to_string() }
fn default_width() -> i32 { 980 }
fn default_height() -> i32 { 680 }
fn default_true() -> bool { true }

/// Declarative A2UI v2 binding connecting any node property or style field to the `DataModel`.
///
/// Supports dot/array paths (`items[0].title`), scoped template variables (`$item`, `$index`,
/// `$count`, `$itemId`, `$parent.<field>`), templates (`#{$index}: {$item.name}`), safe AST
/// expressions (max 512 chars, depth <= 16, steps <= 128), comparisons, combinators, and maps.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginUiV2Binding {
    /// Flat, dot, or indexed DataModel path (e.g. `"opacity"`, `"items[0].title"`, `"$item.name"`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub path: Option<String>,
    /// Optional single-value .NET format string (e.g. `"{0:0}%"`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub format: Option<String>,
    /// Optional multi-placeholder string template (e.g. `"{width} × {height}"`, supports `{path:fmt}`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub template: Option<String>,
    /// Optional safe declarative expression (non-JS AST; arithmetic, ternary, comparisons, 14 whitelisted functions).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub expr: Option<String>,
    /// Evaluates true when resolved value equals this literal JSON value.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub equals_value: Option<Value>,
    /// Evaluates true when resolved value does not equal this literal JSON value.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub not_equals_value: Option<Value>,
    /// Numeric strictly greater-than comparison (`>`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub gt: Option<f64>,
    /// Numeric greater-than-or-equal comparison (`>=`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub gte: Option<f64>,
    /// Numeric strictly less-than comparison (`<`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub lt: Option<f64>,
    /// Numeric less-than-or-equal comparison (`<=`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub lte: Option<f64>,
    /// When true, evaluates whether the resolved value is non-null and non-empty.
    #[serde(default)]
    pub not_empty: bool,
    /// When true, negates the boolean result.
    #[serde(default)]
    pub negate: bool,
    /// Logical AND over child bindings.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub all: Option<Vec<PluginUiV2Binding>>,
    /// Logical OR over child bindings.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub any: Option<Vec<PluginUiV2Binding>>,
    /// Enum lookup table mapping resolved string key to a literal JSON value.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub map: Option<BTreeMap<String, Value>>,
    /// Fallback value used when resolution yields null/undefined or misses `map`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub fallback: Option<Value>,
}

impl PluginUiV2Binding {
    pub fn path(path: impl Into<String>) -> Self {
        Self { path: Some(path.into()), ..Default::default() }
    }
    pub fn path_or(path: impl Into<String>, fallback: Value) -> Self {
        Self { path: Some(path.into()), fallback: Some(fallback), ..Default::default() }
    }
    pub fn formatted(path: impl Into<String>, format: impl Into<String>) -> Self {
        Self { path: Some(path.into()), format: Some(format.into()), ..Default::default() }
    }
    pub fn template(template: impl Into<String>) -> Self {
        Self { template: Some(template.into()), ..Default::default() }
    }
    pub fn expr(expr: impl Into<String>) -> Self {
        Self { expr: Some(expr.into()), ..Default::default() }
    }
    pub fn equals(path: impl Into<String>, value: Value) -> Self {
        Self { path: Some(path.into()), equals_value: Some(value), ..Default::default() }
    }
    pub fn not_equals(path: impl Into<String>, value: Value) -> Self {
        Self { path: Some(path.into()), not_equals_value: Some(value), ..Default::default() }
    }
    pub fn gt(path: impl Into<String>, threshold: f64) -> Self {
        Self { path: Some(path.into()), gt: Some(threshold), ..Default::default() }
    }
    pub fn gte(path: impl Into<String>, threshold: f64) -> Self {
        Self { path: Some(path.into()), gte: Some(threshold), ..Default::default() }
    }
    pub fn lt(path: impl Into<String>, threshold: f64) -> Self {
        Self { path: Some(path.into()), lt: Some(threshold), ..Default::default() }
    }
    pub fn lte(path: impl Into<String>, threshold: f64) -> Self {
        Self { path: Some(path.into()), lte: Some(threshold), ..Default::default() }
    }
    pub fn not_empty(path: impl Into<String>) -> Self {
        Self { path: Some(path.into()), not_empty: true, ..Default::default() }
    }
    pub fn map(path: impl Into<String>, table: BTreeMap<String, Value>, fallback: Option<Value>) -> Self {
        Self { path: Some(path.into()), map: Some(table), fallback, ..Default::default() }
    }
    pub fn all(conds: Vec<PluginUiV2Binding>) -> Self {
        Self { all: Some(conds), ..Default::default() }
    }
    pub fn any(conds: Vec<PluginUiV2Binding>) -> Self {
        Self { any: Some(conds), ..Default::default() }
    }
    pub fn fallback(mut self, value: Value) -> Self {
        self.fallback = Some(value);
        self
    }
    pub fn not(mut self) -> Self {
        self.negate = !self.negate;
        self
    }
}

/// Declarative style and layout overrides for any A2UI v2 node.
///
/// Unset fields inherit the host's compact macOS styles and dynamic light/dark theme tokens.
/// `padding` and `margin` follow **Avalonia thickness order**: `"all"`, `"horizontal,vertical"`,
/// or `"left,top,right,bottom"` (note: NOT CSS `top right bottom left` order).
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginUiStyle {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub width: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub height: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub min_width: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub min_height: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub max_width: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub max_height: Option<f64>,
    /// Avalonia order: `"all"`, `"h,v"`, or `"left,top,right,bottom"`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub padding: Option<String>,
    /// Avalonia order: `"all"`, `"h,v"`, or `"left,top,right,bottom"`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub margin: Option<String>,
    /// Overrides container `props.gap` / `props.spacing`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub gap: Option<f64>,
    /// Overrides container `props.columnGap` / `props.columnSpacing`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub column_gap: Option<f64>,
    /// Overrides container `props.rowGap` / `props.rowSpacing`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub row_gap: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub corner_radius: Option<f64>,
    /// Theme brush key (e.g. `"SurfaceMutedBrush"`, `"InteractionSelectedBrush"`) or hex color.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub background: Option<String>,
    /// Theme brush key or hex color.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub border_color: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub border_width: Option<f64>,
    /// `"none"`, `"sm"`, `"card"`, or `"surface"`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub shadow: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub opacity: Option<f64>,
    /// `"default"`, `"hand"`, `"cross"`, `"text"`, `"ew"`, or `"ns"`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cursor: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub font_size: Option<f64>,
    /// `"light"`, `"regular"`, `"medium"`, `"semibold"`, or `"bold"`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub font_weight: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub font_family: Option<String>,
    /// `"left"`, `"center"`, or `"right"`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub text_align: Option<String>,
    /// Theme brush key or hex color.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub color: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub flex_grow: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub flex_shrink: Option<f64>,
    /// Flex basis in pixels encoded as string (e.g. `"240"`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub flex_basis: Option<String>,
    /// `"start"`, `"center"`, `"end"`, or `"stretch"`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub align_self: Option<String>,
    /// `"left"`/`"start"`, `"center"`, `"right"`/`"end"`, or `"stretch"`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub horizontal_alignment: Option<String>,
    /// `"top"`/`"start"`, `"center"`, `"bottom"`/`"end"`, or `"stretch"`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub vertical_alignment: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub grid_col: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub grid_row: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub grid_col_span: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub grid_row_span: Option<i32>,
    /// `"left"`, `"top"`, `"right"`, or `"bottom"`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub dock: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub z_index: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub clip_to_bounds: Option<bool>,
}

/// Zero-IPC mutation executed synchronously on the host UI thread **before** any remote `on` IPC event.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginLocalAction {
    /// `"set"`, `"toggle"`, `"clear"`, `"append"`, `"remove"`, `"increment"`, or `"reset"`.
    pub op: String,
    /// Target key or dot path in the DataModel.
    pub key: String,
    /// Constant JSON argument for `set`/`append`/`remove`/`increment`/`reset`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub value: Option<Value>,
    /// Dynamic source variable or path (`"$value"`, `"$itemId"`, `"$item.id"`, etc.).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub value_from: Option<String>,
}

impl PluginLocalAction {
    pub fn set(key: impl Into<String>, value: Value) -> Self {
        Self { op: "set".into(), key: key.into(), value: Some(value), value_from: None }
    }
    pub fn set_from(key: impl Into<String>, value_from: impl Into<String>) -> Self {
        Self { op: "set".into(), key: key.into(), value: None, value_from: Some(value_from.into()) }
    }
    pub fn toggle(key: impl Into<String>) -> Self {
        Self { op: "toggle".into(), key: key.into(), value: None, value_from: None }
    }
    pub fn clear(key: impl Into<String>) -> Self {
        Self { op: "clear".into(), key: key.into(), value: None, value_from: None }
    }
    pub fn append(key: impl Into<String>, value: Value) -> Self {
        Self { op: "append".into(), key: key.into(), value: Some(value), value_from: None }
    }
    pub fn append_from(key: impl Into<String>, value_from: impl Into<String>) -> Self {
        Self { op: "append".into(), key: key.into(), value: None, value_from: Some(value_from.into()) }
    }
    pub fn remove(key: impl Into<String>, value: Value) -> Self {
        Self { op: "remove".into(), key: key.into(), value: Some(value), value_from: None }
    }
    pub fn remove_from(key: impl Into<String>, value_from: impl Into<String>) -> Self {
        Self { op: "remove".into(), key: key.into(), value: None, value_from: Some(value_from.into()) }
    }
    pub fn increment(key: impl Into<String>, delta: f64) -> Self {
        Self { op: "increment".into(), key: key.into(), value: Some(json!(delta)), value_from: None }
    }
    /// Removes `key` from DataModel (use `reset_to` to reset to a literal value).
    pub fn reset(key: impl Into<String>) -> Self {
        Self { op: "reset".into(), key: key.into(), value: None, value_from: None }
    }
    /// Resets `key` to the provided literal value.
    pub fn reset_to(key: impl Into<String>, value: Value) -> Self {
        Self { op: "reset".into(), key: key.into(), value: Some(value), value_from: None }
    }
}

/// Keyboard shortcut bound to an A2UI v2 surface.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginSurfaceShortcut {
    /// Avalonia `Key` enum name (case-insensitive), e.g. `"R"`, `"D1"`/`"1"`, `"Enter"`, `"Space"`.
    pub key: String,
    /// Optional modifiers: `"Meta"`/`"Cmd"`, `"Control"`/`"Ctrl"`, `"Alt"`/`"Option"`, `"Shift"`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub modifiers: Option<Vec<String>>,
    /// Remote plugin `actionId` dispatched after `local_actions`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub action_id: Option<String>,
    /// Zero-IPC local actions run immediately on keypress.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub local_actions: Option<Vec<PluginLocalAction>>,
}

impl PluginSurfaceShortcut {
    pub fn action(key: impl Into<String>, action_id: impl Into<String>) -> Self {
        Self { key: key.into(), modifiers: None, action_id: Some(action_id.into()), local_actions: None }
    }
    pub fn local(key: impl Into<String>, actions: Vec<PluginLocalAction>) -> Self {
        Self { key: key.into(), modifiers: None, action_id: None, local_actions: Some(actions) }
    }
    pub fn local_and_action(
        key: impl Into<String>,
        actions: Vec<PluginLocalAction>,
        action_id: impl Into<String>,
    ) -> Self {
        Self {
            key: key.into(),
            modifiers: None,
            action_id: Some(action_id.into()),
            local_actions: Some(actions),
        }
    }
    pub fn with_modifiers(mut self, modifiers: &[&str]) -> Self {
        self.modifiers = Some(modifiers.iter().map(|s| (*s).to_string()).collect());
        self
    }
}

/// Composable A2UI v2 UI node.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginUiV2Node {
    #[serde(default)]
    pub id: String,
    #[serde(rename = "type")]
    pub node_type: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub props: Option<BTreeMap<String, Value>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub style: Option<PluginUiStyle>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub bindings: Option<BTreeMap<String, PluginUiV2Binding>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub visible: Option<PluginUiV2Binding>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub enabled: Option<PluginUiV2Binding>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub children: Option<Vec<PluginUiV2Node>>,
    /// Single template child used by `repeat`, virtualized `list`, or custom cells.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub template: Option<Box<PluginUiV2Node>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub context_menu: Option<Vec<PluginUiAction>>,
    /// Remote event map: event name -> plugin `actionId`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub on: Option<BTreeMap<String, String>>,
    /// Zero-IPC local actions executed synchronously before `on` for the same event.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub local_on: Option<BTreeMap<String, Vec<PluginLocalAction>>>,
}

impl PluginUiV2Node {
    pub fn new(node_type: impl Into<String>) -> Self {
        Self { node_type: node_type.into(), ..Default::default() }
    }
    pub fn id(mut self, id: impl Into<String>) -> Self {
        self.id = id.into();
        self
    }
    pub fn prop(mut self, key: impl Into<String>, val: Value) -> Self {
        self.props.get_or_insert_with(BTreeMap::new).insert(key.into(), val);
        self
    }
    pub fn style_mut<F: FnOnce(&mut PluginUiStyle)>(mut self, f: F) -> Self {
        f(self.style.get_or_insert_with(PluginUiStyle::default));
        self
    }
    pub fn bind(mut self, prop: impl Into<String>, binding: PluginUiV2Binding) -> Self {
        self.bindings.get_or_insert_with(BTreeMap::new).insert(prop.into(), binding);
        self
    }
    pub fn visible(mut self, binding: PluginUiV2Binding) -> Self {
        self.visible = Some(binding);
        self
    }
    pub fn enabled(mut self, binding: PluginUiV2Binding) -> Self {
        self.enabled = Some(binding);
        self
    }
    pub fn children(mut self, children: Vec<PluginUiV2Node>) -> Self {
        self.children = Some(children);
        self
    }
    pub fn template(mut self, template: PluginUiV2Node) -> Self {
        self.template = Some(Box::new(template));
        self
    }
    pub fn on(mut self, event: impl Into<String>, action_id: impl Into<String>) -> Self {
        self.on.get_or_insert_with(BTreeMap::new).insert(event.into(), action_id.into());
        self
    }
    pub fn local_on(mut self, event: impl Into<String>, actions: Vec<PluginLocalAction>) -> Self {
        self.local_on.get_or_insert_with(BTreeMap::new).insert(event.into(), actions);
        self
    }
    pub fn context_menu(mut self, items: Vec<PluginUiAction>) -> Self {
        self.context_menu = Some(items);
        self
    }
}

/// API v4 / A2UI v2 declarative surface schema rendered in a dialog or main-window tab.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginSurfaceV2Schema {
    #[serde(default = "default_a2ui_version")]
    pub a2_ui_version: i32,
    #[serde(default = "default_surface_id")]
    pub surface_id: String,
    pub title: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub subtitle: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub icon: Option<String>,
    /// `"dialog"` (default) or `"tab"`.
    #[serde(default = "default_presentation")]
    pub presentation: String,
    #[serde(default = "default_width")]
    pub width: i32,
    #[serde(default = "default_height")]
    pub height: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub min_width: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub min_height: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub max_width: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub max_height: Option<i32>,
    /// `"none"` (default), `"height"`, or `"widthAndHeight"`.
    #[serde(default = "default_size_to_content")]
    pub size_to_content: String,
    #[serde(default = "default_true")]
    pub resizable: bool,
    #[serde(default)]
    pub hide_header: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub show_title_bar_divider: Option<bool>,
    /// Avalonia thickness string (`"14"`, `"16,12"`, `"16,12,16,16"`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub content_padding: Option<String>,
    /// Silent periodic `"refresh"` polling interval in seconds (`0` disables, otherwise clamped 3..=300).
    #[serde(default)]
    pub refresh_interval_seconds: i32,
    #[serde(default)]
    pub header_actions: Vec<PluginUiAction>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub status_text: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub footer_left_key: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub footer_right_key: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub footer_tone_key: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub data_model: Option<BTreeMap<String, Value>>,
    /// Top-level DataModel keys returned on `surface_event` (max 1 MiB outbound payload).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub send_data_keys: Option<Vec<String>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub shortcuts: Option<Vec<PluginSurfaceShortcut>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub root: Option<PluginUiV2Node>,
}

impl PluginSurfaceV2Schema {
    pub fn new(surface_id: impl Into<String>, title: impl Into<String>) -> Self {
        Self {
            a2_ui_version: A2UI_VERSION,
            surface_id: surface_id.into(),
            title: title.into(),
            presentation: default_presentation(),
            width: default_width(),
            height: default_height(),
            size_to_content: default_size_to_content(),
            resizable: true,
            ..Default::default()
        }
    }
    pub fn subtitle(mut self, subtitle: impl Into<String>) -> Self { self.subtitle = Some(subtitle.into()); self }
    pub fn icon(mut self, icon: impl Into<String>) -> Self { self.icon = Some(icon.into()); self }
    pub fn presentation(mut self, presentation: impl Into<String>) -> Self { self.presentation = presentation.into(); self }
    pub fn size(mut self, width: i32, height: i32) -> Self { self.width = width; self.height = height; self }
    pub fn min_size(mut self, width: i32, height: i32) -> Self { self.min_width = Some(width); self.min_height = Some(height); self }
    pub fn max_size(mut self, width: i32, height: i32) -> Self { self.max_width = Some(width); self.max_height = Some(height); self }
    pub fn size_to_content(mut self, mode: impl Into<String>) -> Self { self.size_to_content = mode.into(); self }
    pub fn resizable(mut self, resizable: bool) -> Self { self.resizable = resizable; self }
    pub fn hide_header(mut self, hide: bool) -> Self { self.hide_header = hide; self }
    pub fn show_title_bar_divider(mut self, show: bool) -> Self { self.show_title_bar_divider = Some(show); self }
    pub fn content_padding(mut self, padding: impl Into<String>) -> Self { self.content_padding = Some(padding.into()); self }
    pub fn refresh_interval(mut self, seconds: i32) -> Self { self.refresh_interval_seconds = seconds; self }
    pub fn header_action(mut self, action: PluginUiAction) -> Self { self.header_actions.push(action); self }
    pub fn header_actions(mut self, actions: Vec<PluginUiAction>) -> Self { self.header_actions = actions; self }
    pub fn footer_keys(mut self, left: Option<&str>, right: Option<&str>, tone: Option<&str>) -> Self {
        self.footer_left_key = left.map(|s| s.to_string());
        self.footer_right_key = right.map(|s| s.to_string());
        self.footer_tone_key = tone.map(|s| s.to_string());
        self
    }
    pub fn data(mut self, key: impl Into<String>, value: Value) -> Self {
        self.data_model.get_or_insert_with(BTreeMap::new).insert(key.into(), value);
        self
    }
    pub fn data_map(mut self, map: BTreeMap<String, Value>) -> Self { self.data_model = Some(map); self }
    pub fn send_data_keys(mut self, keys: &[&str]) -> Self {
        self.send_data_keys = Some(keys.iter().map(|s| (*s).to_string()).collect());
        self
    }
    pub fn shortcut(mut self, shortcut: PluginSurfaceShortcut) -> Self {
        self.shortcuts.get_or_insert_with(Vec::new).push(shortcut);
        self
    }
    pub fn shortcuts(mut self, shortcuts: Vec<PluginSurfaceShortcut>) -> Self {
        self.shortcuts = Some(shortcuts);
        self
    }
    pub fn root(mut self, root: PluginUiV2Node) -> Self { self.root = Some(root); self }
}

/// Incremental node-level patch applied without rebuilding unrelated sibling controls.
///
/// - `replace`: replaces the target node entirely (retaining grid/dock position).
/// - `update`: shallow-merges `props`, `bindings`, `style`, `on`, and `localOn` into the target node;
///   replaces `visible`/`enabled`/`contextMenu`/`template`/`children` only when provided.
/// - `remove`: removes the target node and disposes its scope.
/// - `appendChild` / `insertChild`: appends or inserts at 0-based `index` (out-of-range appends).
/// - `clearChildren`: removes all children of the target container and disposes their scopes.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginNodePatch {
    pub op: String,
    pub target_id: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub index: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub node: Option<PluginUiV2Node>,
}

impl PluginNodePatch {
    pub fn replace(target_id: impl Into<String>, node: PluginUiV2Node) -> Self {
        Self { op: "replace".into(), target_id: target_id.into(), index: None, node: Some(node) }
    }
    pub fn update(target_id: impl Into<String>, node: PluginUiV2Node) -> Self {
        Self { op: "update".into(), target_id: target_id.into(), index: None, node: Some(node) }
    }
    pub fn remove(target_id: impl Into<String>) -> Self {
        Self { op: "remove".into(), target_id: target_id.into(), index: None, node: None }
    }
    pub fn append_child(target_id: impl Into<String>, node: PluginUiV2Node) -> Self {
        Self { op: "appendChild".into(), target_id: target_id.into(), index: None, node: Some(node) }
    }
    pub fn insert_child(target_id: impl Into<String>, index: i32, node: PluginUiV2Node) -> Self {
        Self { op: "insertChild".into(), target_id: target_id.into(), index: Some(index), node: Some(node) }
    }
    pub fn clear_children(target_id: impl Into<String>) -> Self {
        Self { op: "clearChildren".into(), target_id: target_id.into(), index: None, node: None }
    }
}

/// Event payload dispatched from an A2UI v2 surface to the plugin (`surface_event` / `open_surface`).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginSurfaceV2EventRequest {
    /// A2UI protocol version of the emitting surface (accepts `"a2UiVersion"` alias for convenience).
    #[serde(default = "default_a2ui_version", alias = "a2UiVersion")]
    pub surface_version: i32,
    pub invocation: PluginInvocation,
    #[serde(default = "default_surface_id")]
    pub surface_id: String,
    pub action_id: String,
    #[serde(default)]
    pub node_id: Option<String>,
    #[serde(default)]
    pub event_type: Option<String>,
    #[serde(default)]
    pub payload: Option<BTreeMap<String, Value>>,
    #[serde(default)]
    pub data_model: Option<BTreeMap<String, Value>>,
    #[serde(default)]
    pub form_values: Option<BTreeMap<String, Value>>,
}

impl PluginSurfaceV2EventRequest {
    pub fn payload_str(&self, key: &str) -> Option<&str> {
        self.payload.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_str())
    }
    pub fn payload_bool(&self, key: &str) -> Option<bool> {
        self.payload.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_bool())
    }
    pub fn payload_f64(&self, key: &str) -> Option<f64> {
        self.payload.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_f64())
    }
    pub fn payload_i64(&self, key: &str) -> Option<i64> {
        self.payload
            .as_ref()
            .and_then(|m| m.get(key))
            .and_then(|v| v.as_i64().or_else(|| v.as_f64().map(|f| f as i64)))
    }
    pub fn payload_array(&self, key: &str) -> Option<&[Value]> {
        self.payload.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_array()).map(|a| a.as_slice())
    }
    pub fn data_str(&self, key: &str) -> Option<&str> {
        self.data_model.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_str())
    }
    pub fn data_f64(&self, key: &str) -> Option<f64> {
        self.data_model.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_f64())
    }
    pub fn data_i64(&self, key: &str) -> Option<i64> {
        self.data_model
            .as_ref()
            .and_then(|m| m.get(key))
            .and_then(|v| v.as_i64().or_else(|| v.as_f64().map(|f| f as i64)))
    }
    pub fn data_bool(&self, key: &str) -> Option<bool> {
        self.data_model.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_bool())
    }
    pub fn data_array(&self, key: &str) -> Option<&[Value]> {
        self.data_model.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_array()).map(|a| a.as_slice())
    }
    pub fn data_strings(&self, key: &str) -> Vec<String> {
        self.data_array(key)
            .map(|arr| arr.iter().filter_map(|v| v.as_str().map(|s| s.to_string())).collect())
            .unwrap_or_default()
    }
    pub fn form_str(&self, key: &str) -> Option<&str> {
        self.form_values.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_str())
    }
    pub fn form_bool(&self, key: &str) -> Option<bool> {
        self.form_values.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_bool())
    }
    pub fn form_i64(&self, key: &str) -> Option<i64> {
        self.form_values
            .as_ref()
            .and_then(|m| m.get(key))
            .and_then(|v| v.as_i64().or_else(|| v.as_f64().map(|f| f as i64)))
    }
    pub fn form_f64(&self, key: &str) -> Option<f64> {
        self.form_values.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_f64())
    }
}

/// Incremental update returned by an API v4 / A2UI v2 plugin from `surface_event`.
///
/// Host application order: `remove_data_keys` -> `patch_data` -> `validation_errors` (`__errors.<field>`)
/// -> `replace_root` / `patch_nodes` -> `focus_node_id` -> header fields -> `host_actions` -> `completed` -> modals/child surface.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginSurfaceV2Update {
    #[serde(default = "default_a2ui_version")]
    pub a2_ui_version: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub title: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub subtitle: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub status_text: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub header_actions: Option<Vec<PluginUiAction>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub replace_root: Option<PluginUiV2Node>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub patch_nodes: Option<Vec<PluginNodePatch>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub patch_data: Option<BTreeMap<String, Value>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub remove_data_keys: Option<Vec<String>>,
    /// Written into DataModel as `__errors.<field>` keys for declarative binding display.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub validation_errors: Option<BTreeMap<String, String>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub focus_node_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub form_modal: Option<PluginFormSchema>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub form_modal_submit_action_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub confirm_modal: Option<PluginConfirmModal>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub child_surface_v2: Option<PluginSurfaceV2Schema>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub host_actions: Option<Vec<PluginHostAction>>,
    #[serde(default)]
    pub completed: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub result: Option<PluginResult>,
}

/// Fluent builder for incremental `PluginSurfaceV2Update` patches.
#[derive(Debug, Clone, Default)]
pub struct SurfaceV2Patch {
    update: PluginSurfaceV2Update,
}

impl SurfaceV2Patch {
    pub fn new() -> Self {
        Self { update: PluginSurfaceV2Update { a2_ui_version: A2UI_VERSION, ..Default::default() } }
    }
    pub fn title(mut self, title: impl Into<String>) -> Self {
        self.update.title = Some(title.into());
        self
    }
    pub fn subtitle(mut self, subtitle: impl Into<String>) -> Self {
        self.update.subtitle = Some(subtitle.into());
        self
    }
    pub fn status(mut self, status: impl Into<String>) -> Self {
        self.update.status_text = Some(status.into());
        self
    }
    pub fn header_actions(mut self, actions: Vec<PluginUiAction>) -> Self {
        self.update.header_actions = Some(actions);
        self
    }
    pub fn set(mut self, key: impl Into<String>, value: Value) -> Self {
        self.update.patch_data.get_or_insert_with(BTreeMap::new).insert(key.into(), value);
        self
    }
    pub fn merge_map(mut self, map: BTreeMap<String, Value>) -> Self {
        let target = self.update.patch_data.get_or_insert_with(BTreeMap::new);
        for (k, v) in map {
            target.insert(k, v);
        }
        self
    }
    pub fn remove(mut self, key: impl Into<String>) -> Self {
        self.update.remove_data_keys.get_or_insert_with(Vec::new).push(key.into());
        self
    }
    pub fn replace_root(mut self, root: PluginUiV2Node) -> Self {
        self.update.replace_root = Some(root);
        self
    }
    pub fn patch_node(mut self, patch: PluginNodePatch) -> Self {
        self.update.patch_nodes.get_or_insert_with(Vec::new).push(patch);
        self
    }
    pub fn replace_node(self, target_id: impl Into<String>, node: PluginUiV2Node) -> Self {
        self.patch_node(PluginNodePatch::replace(target_id, node))
    }
    pub fn update_node(self, target_id: impl Into<String>, node: PluginUiV2Node) -> Self {
        self.patch_node(PluginNodePatch::update(target_id, node))
    }
    pub fn remove_node(self, target_id: impl Into<String>) -> Self {
        self.patch_node(PluginNodePatch::remove(target_id))
    }
    pub fn append_child(self, target_id: impl Into<String>, node: PluginUiV2Node) -> Self {
        self.patch_node(PluginNodePatch::append_child(target_id, node))
    }
    pub fn insert_child(self, target_id: impl Into<String>, index: i32, node: PluginUiV2Node) -> Self {
        self.patch_node(PluginNodePatch::insert_child(target_id, index, node))
    }
    pub fn clear_children(self, target_id: impl Into<String>) -> Self {
        self.patch_node(PluginNodePatch::clear_children(target_id))
    }
    pub fn validation_error(mut self, field: impl Into<String>, message: impl Into<String>) -> Self {
        self.update.validation_errors.get_or_insert_with(BTreeMap::new).insert(field.into(), message.into());
        self
    }
    pub fn validation_errors(mut self, errors: BTreeMap<String, String>) -> Self {
        self.update.validation_errors = Some(errors);
        self
    }
    pub fn focus(mut self, node_id: impl Into<String>) -> Self {
        self.update.focus_node_id = Some(node_id.into());
        self
    }
    pub fn form_modal(mut self, schema: PluginFormSchema, submit_action_id: impl Into<String>) -> Self {
        self.update.form_modal = Some(schema);
        self.update.form_modal_submit_action_id = Some(submit_action_id.into());
        self
    }
    pub fn host_action(mut self, action: PluginHostAction) -> Self {
        self.update.host_actions.get_or_insert_with(Vec::new).push(action);
        self
    }
    pub fn toast(self, message: impl Into<String>, severity: &str) -> Self {
        self.host_action(PluginHostAction::toast(message, severity))
    }
    pub fn confirm(mut self, modal: PluginConfirmModal) -> Self {
        self.update.confirm_modal = Some(modal);
        self
    }
    pub fn child_surface(mut self, child: PluginSurfaceV2Schema) -> Self {
        self.update.child_surface_v2 = Some(child);
        self
    }
    pub fn result(mut self, result: PluginResult, completed: bool) -> Self {
        self.update.result = Some(result);
        self.update.completed = completed;
        self
    }
    pub fn build(self) -> PluginSurfaceV2Update {
        self.update
    }
}

/// Host capability summary returned by `host::capabilities()`.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginUiV2Capabilities {
    pub api_version: i32,
    pub a2_ui_version: i32,
    pub components: Vec<String>,
    pub binding_ops: Vec<String>,
    pub local_action_ops: Vec<String>,
    pub patch_ops: Vec<String>,
    pub canvas_features: Vec<String>,
    #[serde(default)]
    pub features: Vec<String>,
}

impl PluginUiV2Capabilities {
    pub fn supports_feature(&self, feature: &str) -> bool {
        self.features.iter().any(|c| c == feature)
    }
    pub fn supports_component(&self, name: &str) -> bool {
        self.components.iter().any(|c| c == name)
    }
    pub fn supports_binding_op(&self, op: &str) -> bool {
        self.binding_ops.iter().any(|c| c == op)
    }
    pub fn supports_local_action(&self, op: &str) -> bool {
        self.local_action_ops.iter().any(|c| c == op)
    }
    pub fn supports_patch_op(&self, op: &str) -> bool {
        self.patch_ops.iter().any(|c| c == op)
    }
    pub fn supports_canvas_feature(&self, feature: &str) -> bool {
        self.canvas_features.iter().any(|c| c == feature)
    }
}

/// Statically validates an A2UI v2 surface schema during unit tests (`cargo test`).
///
/// Checks component types against the 47-item catalog, duplicate non-empty node IDs,
/// `localOn` op names, `shortcuts` local action op names, `expr` length/paren balance/function
/// whitelist, and `canvas` `tile` object shape. Returns an empty `Vec` when no issues are found.
pub fn validate_surface_v2(schema: &PluginSurfaceV2Schema) -> Vec<String> {
    let mut issues = Vec::new();
    if schema.a2_ui_version != A2UI_VERSION {
        issues.push(format!("a2UiVersion should be {A2UI_VERSION}, got {}", schema.a2_ui_version));
    }
    if !matches!(schema.presentation.as_str(), "dialog" | "tab") {
        issues.push(format!("Invalid presentation '{}', expected 'dialog' or 'tab'", schema.presentation));
    }
    if !matches!(schema.size_to_content.as_str(), "none" | "height" | "widthAndHeight") {
        issues.push(format!("Invalid sizeToContent '{}', expected 'none', 'height', or 'widthAndHeight'", schema.size_to_content));
    }
    if let Some(shortcuts) = &schema.shortcuts {
        for (idx, sc) in shortcuts.iter().enumerate() {
            if let Some(actions) = &sc.local_actions {
                validate_local_actions(&format!("shortcuts[{idx}]"), actions, &mut issues);
            }
        }
    }
    if let Some(root) = &schema.root {
        let mut seen_ids = BTreeSet::new();
        validate_node(root, "root", &mut seen_ids, &mut issues);
    }
    issues
}

fn validate_local_actions(loc: &str, actions: &[PluginLocalAction], issues: &mut Vec<String>) {
    for (idx, act) in actions.iter().enumerate() {
        if !A2UI_V2_LOCAL_ACTION_OPS.contains(&act.op.as_str()) {
            issues.push(format!("{loc}.localActions[{idx}]: unknown op '{}'", act.op));
        }
        if act.key.trim().is_empty() {
            issues.push(format!("{loc}.localActions[{idx}]: key must not be empty"));
        }
    }
}

fn validate_binding(loc: &str, b: &PluginUiV2Binding, issues: &mut Vec<String>) {
    if let Some(expr) = &b.expr {
        validate_expr(loc, expr, issues);
    }
    if let Some(all) = &b.all {
        for (i, sub) in all.iter().enumerate() {
            validate_binding(&format!("{loc}.all[{i}]"), sub, issues);
        }
    }
    if let Some(any) = &b.any {
        for (i, sub) in any.iter().enumerate() {
            validate_binding(&format!("{loc}.any[{i}]"), sub, issues);
        }
    }
}

fn validate_expr(loc: &str, expr: &str, issues: &mut Vec<String>) {
    if expr.len() > 512 {
        issues.push(format!("{loc}: expr exceeds 512 chars ({})", expr.len()));
    }
    let bytes = expr.as_bytes();
    let mut i = 0;
    let mut depth: i32 = 0;
    let mut in_quote: Option<u8> = None;
    while i < bytes.len() {
        let c = bytes[i];
        if let Some(q) = in_quote {
            if c == b'\\' && i + 1 < bytes.len() {
                i += 2;
                continue;
            }
            if c == q {
                in_quote = None;
            }
            i += 1;
            continue;
        }
        match c {
            b'\'' | b'"' => { in_quote = Some(c); i += 1; }
            b'(' => { depth += 1; i += 1; }
            b')' => {
                depth -= 1;
                if depth < 0 {
                    issues.push(format!("{loc}: unmatched ')' in expr '{expr}'"));
                    return;
                }
                i += 1;
            }
            b'a'..=b'z' | b'A'..=b'Z' | b'_' => {
                let start = i;
                while i < bytes.len() && (bytes[i].is_ascii_alphanumeric() || matches!(bytes[i], b'_' | b'.')) {
                    i += 1;
                }
                let mut j = i;
                while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                    j += 1;
                }
                if j < bytes.len() && bytes[j] == b'(' {
                    let fn_name = &expr[start..i].to_ascii_lowercase();
                    if !EXPR_ALLOWED_FUNCTIONS.contains(&fn_name.as_str()) {
                        issues.push(format!("{loc}: disallowed expr function '{}'", &expr[start..i]));
                    }
                }
            }
            _ => { i += 1; }
        }
    }
    if in_quote.is_some() {
        issues.push(format!("{loc}: unterminated string literal in expr '{expr}'"));
    }
    if depth != 0 {
        issues.push(format!("{loc}: unbalanced parentheses in expr '{expr}'"));
    }
}

fn validate_canvas_value(loc: &str, v: &Value, issues: &mut Vec<String>) {
    match v {
        Value::Object(map) => {
            if let Some(Value::String(expr)) = map.get("$expr") {
                validate_expr(&format!("{loc}.$expr"), expr, issues);
            }
            if let Some(tile) = map.get("tile") {
                if !tile.is_object() {
                    issues.push(format!(
                        "{loc}.tile must be an object ({{ spacingX, spacingY, staggerX, margin, angle }}), got {tile}"
                    ));
                }
            }
            if let Some(Value::String(layer_type)) = map.get("type") {
                match layer_type.as_str() {
                    "gradient" => {
                        if map.contains_key("angle") {
                            issues.push(format!(
                                "{loc}: gradient layer does not support 'angle'; use 'direction': 'vertical' | 'horizontal'"
                            ));
                        }
                    }
                    "qr" => {
                        if let Some(Value::String(data)) = map.get("data").or_else(|| map.get("text")) {
                            if data.len() > 62 {
                                issues.push(format!(
                                    "{loc}: qr data exceeds 62 UTF-8 bytes ({} bytes; ISO/IEC 18004 ECC M versions 1-4)",
                                    data.len()
                                ));
                            }
                        }
                    }
                    "image" => {
                        if let Some(Value::Object(tone)) = map.get("tone") {
                            for key in ["warmth", "contrast"] {
                                if let Some(val) = tone.get(key).and_then(|x| x.as_f64()) {
                                    if !(-1.0..=1.0).contains(&val) {
                                        issues.push(format!("{loc}.tone.{key} must be in [-1, 1], got {val}"));
                                    }
                                }
                            }
                            if let Some(val) = tone.get("vignette").and_then(|x| x.as_f64()) {
                                if !(0.0..=1.0).contains(&val) {
                                    issues.push(format!("{loc}.tone.vignette must be in [0, 1], got {val}"));
                                }
                            }
                        }
                    }
                    _ => {}
                }
            }
            for (k, child) in map {
                validate_canvas_value(&format!("{loc}.{k}"), child, issues);
            }
        }
        Value::Array(arr) => {
            for (i, item) in arr.iter().enumerate() {
                validate_canvas_value(&format!("{loc}[{i}]"), item, issues);
            }
        }
        _ => {}
    }
}

fn validate_node(
    node: &PluginUiV2Node,
    loc: &str,
    seen_ids: &mut BTreeSet<String>,
    issues: &mut Vec<String>,
) {
    if !A2UI_V2_COMPONENTS.contains(&node.node_type.as_str()) {
        issues.push(format!("{loc}: unknown component type '{}'", node.node_type));
    }
    if !node.id.is_empty() && !seen_ids.insert(node.id.clone()) {
        issues.push(format!("{loc}: duplicate node id '{}'", node.id));
    }
    if let Some(bindings) = &node.bindings {
        for (k, b) in bindings {
            validate_binding(&format!("{loc}.bindings.{k}"), b, issues);
        }
    }
    if let Some(vis) = &node.visible {
        validate_binding(&format!("{loc}.visible"), vis, issues);
    }
    if let Some(en) = &node.enabled {
        validate_binding(&format!("{loc}.enabled"), en, issues);
    }
    if let Some(local_on) = &node.local_on {
        for (ev, acts) in local_on {
            validate_local_actions(&format!("{loc}.localOn.{ev}"), acts, issues);
        }
    }
    if node.node_type == "canvas" {
        if let Some(layers) = node.props.as_ref().and_then(|p| p.get("layers")) {
            validate_canvas_value(&format!("{loc}.props.layers"), layers, issues);
        }
    }
    if let Some(tpl) = &node.template {
        validate_node(tpl, &format!("{loc}.template"), seen_ids, issues);
    }
    if let Some(children) = &node.children {
        for (i, c) in children.iter().enumerate() {
            validate_node(c, &format!("{loc}.children[{i}]"), seen_ids, issues);
        }
    }
}
