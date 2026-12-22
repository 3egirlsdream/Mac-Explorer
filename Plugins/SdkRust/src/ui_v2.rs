use crate::{PluginLocalAction, PluginUiV2Binding, PluginUiV2Node};
use serde_json::{json, Value};

/// Builds a `tile` configuration object for `canvas` / `canvas.render` layers.
///
/// The host renderer requires `tile` to be a JSON object (up to 256 tiles per layer):
/// `{ "spacingX": ..., "spacingY": ..., "staggerX"?: ..., "margin"?: ..., "angle"?: ... }`.
pub fn canvas_tile(
    spacing_x: f64,
    spacing_y: f64,
    stagger_x: Option<f64>,
    margin: Option<f64>,
    angle_deg: Option<f64>,
) -> Value {
    let mut obj = json!({
        "spacingX": spacing_x.max(24.0),
        "spacingY": spacing_y.max(24.0),
    });
    if let Some(sx) = stagger_x {
        obj["staggerX"] = json!(sx);
    }
    if let Some(m) = margin {
        obj["margin"] = json!(m.max(0.0));
    }
    if let Some(a) = angle_deg {
        obj["angle"] = json!(a);
    }
    obj
}

/// Helper for building a `table` column specification object.
pub fn table_column(
    key: &str,
    title: &str,
    width: &str,
    sortable: bool,
    align: &str,
) -> Value {
    json!({
        "key": key,
        "title": title,
        "width": width,
        "sortable": sortable,
        "align": align,
    })
}

/// Strongly-typed fluent builders covering **all 47** MacExplorer A2UI v2 catalog components.
pub mod builders {
    use super::*;

    /// Horizontal `flex` container (`alignItems: "center"`).
    pub fn flex_row(gap: f64, children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("flex")
            .prop("direction", json!("row"))
            .prop("gap", json!(gap))
            .prop("alignItems", json!("center"))
            .children(children)
    }

    /// Vertical `flex` container.
    pub fn flex_col(gap: f64, children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("flex")
            .prop("direction", json!("column"))
            .prop("gap", json!(gap))
            .children(children)
    }

    /// Wrapping horizontal flex layout (`wrap`).
    pub fn wrap(gap: f64, children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("wrap")
            .prop("gap", json!(gap))
            .children(children)
    }

    /// Horizontal `StackPanel` (`row`).
    pub fn row(spacing: f64, children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("row").prop("spacing", json!(spacing)).children(children)
    }

    /// Vertical `StackPanel` (`column`).
    pub fn column(spacing: f64, children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("column").prop("spacing", json!(spacing)).children(children)
    }

    /// Explicit column/row grid (`"Auto,*,120"`).
    pub fn grid(columns: Option<&str>, rows: Option<&str>, children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        let mut node = PluginUiV2Node::new("grid").children(children);
        if let Some(c) = columns { node = node.prop("columns", json!(c)); }
        if let Some(r) = rows { node = node.prop("rows", json!(r)); }
        node
    }

    /// Responsive card grid that adapts column count based on available width.
    pub fn responsive_grid(min_item_width: f64, gap: f64, children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("responsive_grid")
            .prop("minItemWidth", json!(min_item_width))
            .prop("gap", json!(gap))
            .children(children)
    }

    /// Dock layout container (`DockPanel`). Attach `.dock("top"|"bottom"|"left"|"right")` to children.
    pub fn dock(children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("dock").children(children)
    }

    /// Resizable multi-pane splitter.
    pub fn split_pane(horizontal: bool, sizes: &[&str], min_sizes: &[f64], children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("split_pane")
            .prop("orientation", json!(if horizontal { "horizontal" } else { "vertical" }))
            .prop("sizes", json!(sizes))
            .prop("minSizes", json!(min_sizes))
            .children(children)
    }

    /// Horizontal workspace splitter using native hairline dividers.
    pub fn workspace_split(sizes: &[&str], min_sizes: &[f64], children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        split_pane(true, sizes, min_sizes, children).prop("variant", json!("workspace"))
    }

    /// Edge-to-edge workspace pane container.
    pub fn pane(children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("pane").children(children)
    }

    /// Pane header bar with optional bottom hairline divider (`border: true` by default).
    pub fn pane_header(children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("pane_header").children(children)
    }

    /// Pane footer bar with optional top hairline divider (`border: true` by default).
    pub fn pane_footer(children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("pane_footer").children(children)
    }

    /// Stacked overlay panel (`clipToBounds: true` by default).
    pub fn overlay(children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("overlay").children(children)
    }

    /// General-purpose styled `Border` container (`box`). Supports `click` and `hoverBackground`.
    pub fn box_node(children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("box").children(children)
    }

    /// Grouped rounded card surface (`settings-group`). `padding` uses Avalonia thickness order.
    pub fn card(padding: &str, children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("card").prop("padding", json!(padding)).children(children)
    }

    /// Segmented pill tab switcher. Attach `.tab(id, title)` to each direct child.
    pub fn tabs(bind_path: &str, tab_children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("tabs")
            .bind("value", PluginUiV2Binding::path(bind_path))
            .children(tab_children)
    }

    /// Collapsible disclosure section with static initial state.
    pub fn expander(title: &str, expanded: bool, children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("expander")
            .prop("title", json!(title))
            .prop("expanded", json!(expanded))
            .children(children)
    }

    /// Collapsible disclosure section bound reactively to a boolean DataModel path.
    pub fn expander_bound(title: &str, expanded_binding: PluginUiV2Binding, children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("expander")
            .prop("title", json!(title))
            .bind("expanded", expanded_binding)
            .children(children)
    }

    /// Scroll container (`ScrollViewer`). Supports optional `on("load_more", ...)`.
    pub fn scroll(children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("scroll").children(children)
    }

    /// 1px hairline divider (`WorkspaceDividerBrush`).
    pub fn divider(vertical: bool) -> PluginUiV2Node {
        PluginUiV2Node::new("divider").prop("orientation", json!(if vertical { "vertical" } else { "horizontal" }))
    }

    /// Transparent layout spacer.
    pub fn spacer(width: f64, height: f64) -> PluginUiV2Node {
        PluginUiV2Node::new("spacer").prop("width", json!(width)).prop("height", json!(height))
    }

    /// Centered empty state placeholder with icon, title, description, and optional action children.
    pub fn empty_state(icon: &str, title: &str, description: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("empty_state")
            .prop("icon", json!(icon))
            .prop("title", json!(title))
            .prop("description", json!(description))
    }

    /// File/folder drag-and-drop target.
    /// `on.drop` receives `payload.files` (and `payload.value`) as `[{ path, name, isDirectory, size }]`.
    pub fn drop_zone(placeholder: &str, accept_extensions: &[&str], on_drop: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("drop_zone")
            .prop("placeholder", json!(placeholder))
            .prop("acceptExtensions", json!(accept_extensions))
            .on("drop", on_drop)
    }

    /// Scoped template repeater (`layout`: `"column"` | `"row"` | `"flex"` | `"wrap"` | `"responsive_grid"`).
    /// Exposes `$item`, `$index`, `$count`, `$itemId`, and `$parent.*` inside `template`.
    pub fn repeat(items_path: &str, layout: &str, template: PluginUiV2Node) -> PluginUiV2Node {
        PluginUiV2Node::new("repeat")
            .prop("layout", json!(layout))
            .bind("items", PluginUiV2Binding::path(items_path))
            .template(template)
    }

    /// Interactive list supporting preset variants (`"default"`, `"repos"`, `"files"`, `"history"`) or custom `template`.
    pub fn list(items_path: &str, selected_id_path: &str, empty_text: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("list")
            .prop("emptyText", json!(empty_text))
            .bind("items", PluginUiV2Binding::path(items_path))
            .bind("selectedId", PluginUiV2Binding::path(selected_id_path))
    }

    /// Sortable data table. Each column object accepts `{ key, title, width?, sortable?, align?, template? }`.
    pub fn table(items_path: &str, selected_id_path: &str, columns: Vec<Value>) -> PluginUiV2Node {
        PluginUiV2Node::new("table")
            .prop("columns", Value::Array(columns))
            .bind("items", PluginUiV2Binding::path(items_path))
            .bind("selectedId", PluginUiV2Binding::path(selected_id_path))
    }

    /// Body text label.
    pub fn text(content: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("text").prop("text", json!(content))
    }

    /// Text label whose `text` property is bound declaratively.
    pub fn text_bind(binding: PluginUiV2Binding) -> PluginUiV2Node {
        PluginUiV2Node::new("text").bind("text", binding)
    }

    /// Text label with semantic variant (`"title"`, `"section"`, `"muted"`, `"caption"`, `"mono"`, `"body"`).
    pub fn text_variant(content: &str, variant: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("text").prop("text", json!(content)).prop("variant", json!(variant))
    }

    /// Fluent vector icon from the host icon catalog.
    pub fn icon(icon_name: &str, size: f64) -> PluginUiV2Node {
        PluginUiV2Node::new("icon").prop("icon", json!(icon_name)).prop("size", json!(size))
    }

    /// Status/count badge (`tone`: `"neutral"` | `"accent"` | `"success"` | `"warning"` | `"danger"`).
    pub fn badge(content: &str, tone: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("badge").prop("text", json!(content)).prop("tone", json!(tone))
    }

    /// Monospace compact chip-style badge with optional icon.
    pub fn badge_chip(content: &str, icon_name: Option<&str>) -> PluginUiV2Node {
        let mut n = PluginUiV2Node::new("badge").prop("text", json!(content)).prop("variant", json!("chip"));
        if let Some(ic) = icon_name { n = n.prop("icon", json!(ic)); }
        n
    }

    /// Clickable tag chip (`tag-chip`) with static active state.
    pub fn chip(label: &str, active: bool) -> PluginUiV2Node {
        PluginUiV2Node::new("chip").prop("label", json!(label)).prop("active", json!(active))
    }

    /// Clickable tag chip whose active state is bound to the DataModel.
    pub fn chip_bound(label: &str, active_binding: PluginUiV2Binding) -> PluginUiV2Node {
        PluginUiV2Node::new("chip").prop("label", json!(label)).bind("active", active_binding)
    }

    /// Semantic callout banner (`severity`: `"info"` | `"success"` | `"warning"` | `"danger"`).
    pub fn banner(severity: &str, title: &str, message: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("banner")
            .prop("severity", json!(severity))
            .prop("title", json!(title))
            .prop("message", json!(message))
    }

    /// Horizontal progress bar (`value` range: `0..=100`).
    pub fn progress_bar(value_path: Option<&str>, indeterminate: bool) -> PluginUiV2Node {
        let mut n = PluginUiV2Node::new("progress")
            .prop("variant", json!("bar"))
            .prop("indeterminate", json!(indeterminate));
        if let Some(p) = value_path { n = n.bind("value", PluginUiV2Binding::path(p)); }
        n
    }

    /// Circular progress ring (`value` range: `0..=100`).
    pub fn progress_ring(size: f64, indeterminate: bool) -> PluginUiV2Node {
        PluginUiV2Node::new("progress")
            .prop("variant", json!("ring"))
            .prop("size", json!(size))
            .prop("indeterminate", json!(indeterminate))
    }

    /// Native compact button (`style`: `"primary"` | `"secondary"` | `"ghost"`) invoking a remote action.
    pub fn button(label: &str, style: &str, on_click: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("button")
            .prop("label", json!(label))
            .prop("style", json!(style))
            .on("click", on_click)
    }

    /// Pure zero-IPC button that runs `local_on("click", ...)` without sending a remote event.
    pub fn local_button(label: &str, style: &str, actions: Vec<PluginLocalAction>) -> PluginUiV2Node {
        PluginUiV2Node::new("button")
            .prop("label", json!(label))
            .prop("style", json!(style))
            .local_on("click", actions)
    }

    /// Ghost icon-only button with tooltip.
    pub fn icon_button(icon_name: &str, tooltip: &str, on_click: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("button")
            .prop("icon", json!(icon_name))
            .prop("style", json!("ghost"))
            .prop("tooltip", json!(tooltip))
            .on("click", on_click)
    }

    /// Segmented pill selector.
    pub fn segmented(options: Vec<Value>, bind_path: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("segmented")
            .prop("options", Value::Array(options))
            .bind("value", PluginUiV2Binding::path(bind_path))
    }

    /// Full-width equal-segment pill selector.
    pub fn segmented_stretch(options: Vec<Value>, bind_path: &str) -> PluginUiV2Node {
        segmented(options, bind_path).prop("stretch", json!(true))
    }

    /// Numeric range slider bound two-way to `bind_path`.
    pub fn slider(min: f64, max: f64, step: f64, bind_path: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("slider")
            .prop("min", json!(min))
            .prop("max", json!(max))
            .prop("step", json!(step))
            .bind("value", PluginUiV2Binding::path(bind_path))
    }

    /// Compact switch toggle bound two-way to `bind_path`.
    pub fn toggle(label: &str, bind_path: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("toggle")
            .prop("label", json!(label))
            .bind("value", PluginUiV2Binding::path(bind_path))
    }

    /// Checkbox bound two-way to `bind_path`.
    pub fn checkbox(label: &str, bind_path: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("checkbox")
            .prop("label", json!(label))
            .bind("value", PluginUiV2Binding::path(bind_path))
    }

    /// Single-line text input (default 220ms `change` debounce).
    pub fn text_input(placeholder: &str, bind_path: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("text_input")
            .prop("placeholder", json!(placeholder))
            .bind("value", PluginUiV2Binding::path(bind_path))
    }

    /// Search bar input with clear button and 220ms default debounce.
    pub fn search_input(placeholder: &str, bind_path: &str) -> PluginUiV2Node {
        text_input(placeholder, bind_path).prop("variant", json!("search"))
    }

    /// Password input (`secret: true`).
    pub fn password_input(placeholder: &str, bind_path: &str) -> PluginUiV2Node {
        text_input(placeholder, bind_path).prop("variant", json!("password")).prop("secret", json!(true))
    }

    /// Multi-line text input.
    pub fn multiline_input(placeholder: &str, min_height: f64, bind_path: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("text_input")
            .prop("multiline", json!(true))
            .prop("minHeight", json!(min_height))
            .prop("placeholder", json!(placeholder))
            .bind("value", PluginUiV2Binding::path(bind_path))
    }

    /// Commit message multi-line input (`variant: "commit"`, submits on `Cmd+Enter` / `Ctrl+Enter`).
    pub fn commit_input(placeholder: &str, min_height: f64, bind_path: &str) -> PluginUiV2Node {
        multiline_input(placeholder, min_height, bind_path).prop("variant", json!("commit"))
    }

    /// Numeric stepper input (`NumericUpDown`).
    pub fn number_input(min: f64, max: f64, step: f64, bind_path: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("number_input")
            .prop("min", json!(min))
            .prop("max", json!(max))
            .prop("step", json!(step))
            .bind("value", PluginUiV2Binding::path(bind_path))
    }

    /// Dropdown select control.
    pub fn select(options: Vec<Value>, bind_path: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("select")
            .prop("options", Value::Array(options))
            .bind("value", PluginUiV2Binding::path(bind_path))
    }

    /// Color picker backed by host `ColorPalette`. Emits `#RRGGBB` when opaque, or `#AARRGGBB` when alpha < 255.
    pub fn color_picker(bind_path: &str, allow_alpha: bool) -> PluginUiV2Node {
        PluginUiV2Node::new("color_picker")
            .prop("allowAlpha", json!(allow_alpha))
            .bind("value", PluginUiV2Binding::path(bind_path))
    }

    /// Native file/folder/save picker. `mode`: `"file"` (default) | `"directory"` | `"save"`.
    pub fn file_picker(mode: &str, button_label: &str, bind_path: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("file_picker")
            .prop("mode", json!(mode))
            .prop("buttonLabel", json!(button_label))
            .bind("value", PluginUiV2Binding::path(bind_path))
    }

    /// Image display control (`fit`: `"contain"` | `"cover"` | `"fill"` | `"none"`).
    pub fn image(fit: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("image").prop("fit", json!(fit))
    }

    /// Image display control bound to a local virtual path.
    pub fn image_path(fit: &str, path_binding: PluginUiV2Binding) -> PluginUiV2Node {
        image(fit).bind("path", path_binding)
    }

    /// Image display control bound to a remote `http://`/`https://` URL (requires `network` permission).
    pub fn image_url(fit: &str, url_binding: PluginUiV2Binding) -> PluginUiV2Node {
        image(fit).bind("imageUrl", url_binding)
    }

    /// Live Skia 2D preview canvas sharing `canvas.render` layer grammar.
    /// Layer values support `{ "$bind": "..." }` and `{ "$expr": "..." }`.
    /// For tiling, pass `tile: canvas_tile(...)` object (NOT a boolean).
    pub fn canvas(width: i32, height: i32, background_color: &str, layers: Vec<Value>) -> PluginUiV2Node {
        PluginUiV2Node::new("canvas")
            .prop("width", json!(width))
            .prop("height", json!(height))
            .prop("backgroundColor", json!(background_color))
            .prop("layers", Value::Array(layers))
    }

    /// Interactive zoom-and-pan viewport (`zoom`: factor or percent, `resetSeq`: bump to reset).
    pub fn zoom_viewport(zoom_path: &str, reset_seq_path: &str, children: Vec<PluginUiV2Node>) -> PluginUiV2Node {
        PluginUiV2Node::new("zoom_viewport")
            .bind("zoom", PluginUiV2Binding::path(zoom_path))
            .bind("resetSeq", PluginUiV2Binding::path(reset_seq_path))
            .children(children)
    }

    /// Draggable before/after curtain divider handle.
    pub fn compare_slider(bind_path: &str, percent: bool) -> PluginUiV2Node {
        PluginUiV2Node::new("compare_slider")
            .prop("percent", json!(percent))
            .bind("value", PluginUiV2Binding::path(bind_path))
    }

    /// Native dual-pane / unified diff previewer.
    pub fn diff_viewer(text_path: &str, unified_binding: PluginUiV2Binding, empty_text: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("diff_viewer")
            .prop("emptyText", json!(empty_text))
            .bind("text", PluginUiV2Binding::path(text_path))
            .bind("unified", unified_binding)
    }

    /// Native Markdown viewer (`MarkdownPreviewView`).
    pub fn markdown(text_path: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("markdown").bind("text", PluginUiV2Binding::path(text_path))
    }

    /// Monospace code block with built-in copy button and 1.2s check feedback.
    pub fn code_block(text_path: &str, language: &str) -> PluginUiV2Node {
        PluginUiV2Node::new("code_block")
            .prop("language", json!(language))
            .prop("copyable", json!(true))
            .bind("text", PluginUiV2Binding::path(text_path))
    }
}

pub use builders::*;

/// Fluent style and property modifiers on `PluginUiV2Node`.
///
/// Style modifiers write to `node.style` (which overrides matching `props.*` keys on the host).
/// `padding` and `margin` use **Avalonia order**: `"all"`, `"h,v"`, or `"left,top,right,bottom"`.
impl PluginUiV2Node {
    pub fn col(self, index: i32) -> Self { self.style_mut(|s| s.grid_col = Some(index)) }
    pub fn row(self, index: i32) -> Self { self.style_mut(|s| s.grid_row = Some(index)) }
    pub fn col_span(self, span: i32) -> Self { self.style_mut(|s| s.grid_col_span = Some(span)) }
    pub fn row_span(self, span: i32) -> Self { self.style_mut(|s| s.grid_row_span = Some(span)) }
    pub fn col_spacing(self, spacing: f64) -> Self { self.style_mut(|s| s.column_gap = Some(spacing)) }
    pub fn row_spacing(self, spacing: f64) -> Self { self.style_mut(|s| s.row_gap = Some(spacing)) }
    pub fn gap(self, gap: f64) -> Self { self.style_mut(|s| s.gap = Some(gap)) }
    pub fn grow(self, factor: f64) -> Self { self.style_mut(|s| s.flex_grow = Some(factor)) }
    pub fn shrink(self, factor: f64) -> Self { self.style_mut(|s| s.flex_shrink = Some(factor)) }
    pub fn basis(self, basis: impl Into<String>) -> Self { self.style_mut(|s| s.flex_basis = Some(basis.into())) }
    pub fn justify(self, justify: &str) -> Self { self.prop("justify", json!(justify)) }
    pub fn align_items(self, align: &str) -> Self { self.prop("alignItems", json!(align)) }
    pub fn align_self(self, align: &str) -> Self { self.style_mut(|s| s.align_self = Some(align.into())) }
    pub fn padding(self, padding: &str) -> Self { self.style_mut(|s| s.padding = Some(padding.into())) }
    pub fn margin(self, margin: &str) -> Self { self.style_mut(|s| s.margin = Some(margin.into())) }
    pub fn width(self, width: f64) -> Self { self.style_mut(|s| s.width = Some(width)) }
    pub fn height(self, height: f64) -> Self { self.style_mut(|s| s.height = Some(height)) }
    pub fn min_width(self, width: f64) -> Self { self.style_mut(|s| s.min_width = Some(width)) }
    pub fn min_height(self, height: f64) -> Self { self.style_mut(|s| s.min_height = Some(height)) }
    pub fn max_width(self, width: f64) -> Self { self.style_mut(|s| s.max_width = Some(width)) }
    pub fn max_height(self, height: f64) -> Self { self.style_mut(|s| s.max_height = Some(height)) }
    pub fn bg(self, background: impl Into<String>) -> Self { self.style_mut(|s| s.background = Some(background.into())) }
    pub fn hover_bg(self, background: impl Into<String>) -> Self { self.prop("hoverBackground", json!(background.into())) }
    pub fn border(self, color: impl Into<String>, width: f64) -> Self {
        self.style_mut(|s| { s.border_color = Some(color.into()); s.border_width = Some(width); })
    }
    pub fn radius(self, radius: f64) -> Self { self.style_mut(|s| s.corner_radius = Some(radius)) }
    pub fn shadow(self, shadow: &str) -> Self { self.style_mut(|s| s.shadow = Some(shadow.into())) }
    pub fn opacity(self, opacity: f64) -> Self { self.style_mut(|s| s.opacity = Some(opacity)) }
    pub fn cursor(self, cursor: &str) -> Self { self.style_mut(|s| s.cursor = Some(cursor.into())) }
    pub fn font_size(self, size: f64) -> Self { self.style_mut(|s| s.font_size = Some(size)) }
    pub fn font_weight(self, weight: &str) -> Self { self.style_mut(|s| s.font_weight = Some(weight.into())) }
    pub fn font_family(self, family: impl Into<String>) -> Self { self.style_mut(|s| s.font_family = Some(family.into())) }
    pub fn text_align(self, align: &str) -> Self { self.style_mut(|s| s.text_align = Some(align.into())) }
    pub fn color(self, color: impl Into<String>) -> Self { self.style_mut(|s| s.color = Some(color.into())) }
    pub fn dock(self, dock: &str) -> Self { self.style_mut(|s| s.dock = Some(dock.into())) }
    pub fn z_index(self, z: i32) -> Self { self.style_mut(|s| s.z_index = Some(z)) }
    pub fn align_h(self, align: &str) -> Self { self.style_mut(|s| s.horizontal_alignment = Some(align.into())) }
    pub fn align_v(self, align: &str) -> Self { self.style_mut(|s| s.vertical_alignment = Some(align.into())) }
    pub fn icon(self, icon: &str) -> Self { self.prop("icon", json!(icon)) }
    pub fn tooltip(self, tip: &str) -> Self { self.prop("tooltip", json!(tip)) }
    pub fn clip(self, clip: bool) -> Self { self.style_mut(|s| s.clip_to_bounds = Some(clip)) }
    pub fn tab(self, id: &str, title: &str) -> Self {
        self.prop("tabId", json!(id)).prop("tabTitle", json!(title))
    }
    pub fn tab_icon(self, icon: &str) -> Self { self.prop("tabIcon", json!(icon)) }
    pub fn debounce_ms(self, ms: i32) -> Self { self.prop("debounceMs", json!(ms)) }
    pub fn checkable(self, checkable: bool) -> Self { self.prop("checkable", json!(checkable)) }
    pub fn collapsible_groups(self, enabled: bool) -> Self { self.prop("collapsibleGroups", json!(enabled)) }
    pub fn variant(self, variant: &str) -> Self { self.prop("variant", json!(variant)) }
    pub fn stretch(self, stretch: bool) -> Self { self.prop("stretch", json!(stretch)) }
    pub fn suffix(self, suffix: &str) -> Self { self.prop("suffix", json!(suffix)) }
    pub fn key_field(self, field: &str) -> Self { self.prop("keyField", json!(field)) }
    pub fn empty_text(self, text: &str) -> Self { self.prop("emptyText", json!(text)) }
    pub fn placeholder(self, text: &str) -> Self { self.prop("placeholder", json!(text)) }
    pub fn read_only(self, read_only: bool) -> Self { self.prop("readOnly", json!(read_only)) }
    pub fn bold(self, bold: bool) -> Self { self.prop("bold", json!(bold)) }
    pub fn selectable(self, selectable: bool) -> Self { self.prop("selectable", json!(selectable)) }
    pub fn wrap_text(self, wrap: bool) -> Self { self.prop("wrap", json!(wrap)) }
    pub fn max_lines(self, max_lines: i32) -> Self { self.prop("maxLines", json!(max_lines)) }
    pub fn scrollable(self, scrollable: bool) -> Self { self.prop("scrollable", json!(scrollable)) }
    pub fn min_item_width(self, width: f64) -> Self { self.prop("minItemWidth", json!(width)) }
    pub fn item_aspect_ratio(self, ratio: f64) -> Self { self.prop("itemAspectRatio", json!(ratio)) }
    pub fn columns_count(self, count: i32) -> Self { self.prop("columns", json!(count)) }
    pub fn checkerboard(self, enabled: bool) -> Self { self.prop("checkerboard", json!(enabled)) }
    pub fn bind_x(self, key: &str) -> Self { self.prop("bindX", json!(key)) }
    pub fn bind_y(self, key: &str) -> Self { self.prop("bindY", json!(key)) }
    pub fn adaptive_thumbnail(self, enabled: bool) -> Self { self.prop("adaptiveThumbnail", json!(enabled)) }
    pub fn allow_alpha(self, allow: bool) -> Self { self.prop("allowAlpha", json!(allow)) }
    pub fn accept_extensions(self, exts: &[&str]) -> Self { self.prop("acceptExtensions", json!(exts)) }
    pub fn copy_text(self, text: &str) -> Self { self.prop("copyText", json!(text)) }
    pub fn open_url(self, url: &str) -> Self { self.prop("openUrl", json!(url)) }
}
