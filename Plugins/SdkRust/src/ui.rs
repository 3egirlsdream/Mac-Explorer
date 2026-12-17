use crate::{PluginUiBinding, PluginUiNode};
use serde_json::{json, Value};

/// Strongly-typed fluent builders for every MacExplorer A2UI catalog component.
/// Eliminates string-key typos at compile time while producing the exact host JSON contract.
pub mod builders {
    use super::*;

    pub fn row(spacing: f64, children: Vec<PluginUiNode>) -> PluginUiNode {
        PluginUiNode::new("row")
            .prop("spacing", json!(spacing))
            .children(children)
    }

    pub fn column(spacing: f64, children: Vec<PluginUiNode>) -> PluginUiNode {
        PluginUiNode::new("column")
            .prop("spacing", json!(spacing))
            .children(children)
    }

    pub fn grid(columns: Option<&str>, rows: Option<&str>, children: Vec<PluginUiNode>) -> PluginUiNode {
        let mut node = PluginUiNode::new("grid").children(children);
        if let Some(c) = columns {
            node = node.prop("columns", json!(c));
        }
        if let Some(r) = rows {
            node = node.prop("rows", json!(r));
        }
        node
    }

    pub fn split_pane(
        horizontal: bool,
        sizes: &[&str],
        min_sizes: &[f64],
        children: Vec<PluginUiNode>,
    ) -> PluginUiNode {
        PluginUiNode::new("split_pane")
            .prop("orientation", json!(if horizontal { "horizontal" } else { "vertical" }))
            .prop("sizes", json!(sizes))
            .prop("minSizes", json!(min_sizes))
            .children(children)
    }

    pub fn workspace_split(
        sizes: &[&str],
        min_sizes: &[f64],
        children: Vec<PluginUiNode>,
    ) -> PluginUiNode {
        split_pane(true, sizes, min_sizes, children).prop("variant", json!("workspace"))
    }

    pub fn pane(children: Vec<PluginUiNode>) -> PluginUiNode {
        PluginUiNode::new("pane").children(children)
    }

    pub fn pane_header(children: Vec<PluginUiNode>) -> PluginUiNode {
        PluginUiNode::new("pane_header").children(children)
    }

    pub fn pane_footer(children: Vec<PluginUiNode>) -> PluginUiNode {
        PluginUiNode::new("pane_footer").children(children)
    }

    pub fn overlay(children: Vec<PluginUiNode>) -> PluginUiNode {
        PluginUiNode::new("overlay").children(children)
    }

    pub fn card(padding: &str, children: Vec<PluginUiNode>) -> PluginUiNode {
        PluginUiNode::new("card")
            .prop("padding", json!(padding))
            .children(children)
    }

    pub fn scroll(children: Vec<PluginUiNode>) -> PluginUiNode {
        PluginUiNode::new("scroll").children(children)
    }

    pub fn divider(vertical: bool) -> PluginUiNode {
        PluginUiNode::new("divider")
            .prop("orientation", json!(if vertical { "vertical" } else { "horizontal" }))
    }

    pub fn spacer(width: f64, height: f64) -> PluginUiNode {
        PluginUiNode::new("spacer")
            .prop("width", json!(width))
            .prop("height", json!(height))
    }

    pub fn empty_state(icon: &str, title: &str, description: &str) -> PluginUiNode {
        PluginUiNode::new("empty_state")
            .prop("icon", json!(icon))
            .prop("title", json!(title))
            .prop("description", json!(description))
    }

    pub fn text(content: &str) -> PluginUiNode {
        PluginUiNode::new("text").prop("text", json!(content))
    }

    pub fn text_variant(content: &str, variant: &str) -> PluginUiNode {
        PluginUiNode::new("text")
            .prop("text", json!(content))
            .prop("variant", json!(variant))
    }

    pub fn badge(content: &str, tone: &str) -> PluginUiNode {
        PluginUiNode::new("badge")
            .prop("text", json!(content))
            .prop("tone", json!(tone))
    }

    pub fn badge_chip(content: &str, icon: Option<&str>) -> PluginUiNode {
        let mut n = PluginUiNode::new("badge")
            .prop("text", json!(content))
            .prop("variant", json!("chip"));
        if let Some(ic) = icon {
            n = n.prop("icon", json!(ic));
        }
        n
    }

    pub fn banner(severity: &str, title: &str, message: &str) -> PluginUiNode {
        PluginUiNode::new("banner")
            .prop("severity", json!(severity))
            .prop("title", json!(title))
            .prop("message", json!(message))
    }

    pub fn button(label: &str, style: &str, on_click: &str) -> PluginUiNode {
        PluginUiNode::new("button")
            .prop("label", json!(label))
            .prop("style", json!(style))
            .on("click", on_click)
    }

    pub fn icon_button(icon: &str, tooltip: &str, on_click: &str) -> PluginUiNode {
        PluginUiNode::new("button")
            .prop("icon", json!(icon))
            .prop("style", json!("ghost"))
            .prop("tooltip", json!(tooltip))
            .on("click", on_click)
    }

    pub fn segmented(options: Vec<Value>, bind_path: &str) -> PluginUiNode {
        PluginUiNode::new("segmented")
            .prop("options", Value::Array(options))
            .bind("value", PluginUiBinding::path(bind_path))
    }

    pub fn segmented_stretch(options: Vec<Value>, bind_path: &str) -> PluginUiNode {
        segmented(options, bind_path).prop("stretch", json!(true))
    }

    pub fn slider(min: f64, max: f64, step: f64, bind_path: &str) -> PluginUiNode {
        PluginUiNode::new("slider")
            .prop("min", json!(min))
            .prop("max", json!(max))
            .prop("step", json!(step))
            .bind("value", PluginUiBinding::path(bind_path))
    }

    pub fn toggle(label: &str, bind_path: &str) -> PluginUiNode {
        PluginUiNode::new("toggle")
            .prop("label", json!(label))
            .bind("value", PluginUiBinding::path(bind_path))
    }

    pub fn text_input(placeholder: &str, bind_path: &str) -> PluginUiNode {
        PluginUiNode::new("text_input")
            .prop("placeholder", json!(placeholder))
            .bind("value", PluginUiBinding::path(bind_path))
    }

    pub fn search_input(placeholder: &str, bind_path: &str) -> PluginUiNode {
        text_input(placeholder, bind_path).prop("variant", json!("search"))
    }

    pub fn multiline_input(placeholder: &str, min_height: f64, bind_path: &str) -> PluginUiNode {
        PluginUiNode::new("text_input")
            .prop("multiline", json!(true))
            .prop("minHeight", json!(min_height))
            .prop("placeholder", json!(placeholder))
            .bind("value", PluginUiBinding::path(bind_path))
    }

    pub fn commit_input(placeholder: &str, min_height: f64, bind_path: &str) -> PluginUiNode {
        multiline_input(placeholder, min_height, bind_path).prop("variant", json!("commit"))
    }

    pub fn select(options: Vec<Value>, bind_path: &str) -> PluginUiNode {
        PluginUiNode::new("select")
            .prop("options", Value::Array(options))
            .bind("value", PluginUiBinding::path(bind_path))
    }

    pub fn image(fit: &str) -> PluginUiNode {
        PluginUiNode::new("image").prop("fit", json!(fit))
    }

    pub fn zoom_viewport(zoom_path: &str, reset_seq_path: &str, children: Vec<PluginUiNode>) -> PluginUiNode {
        PluginUiNode::new("zoom_viewport")
            .bind("zoom", PluginUiBinding::path(zoom_path))
            .bind("resetSeq", PluginUiBinding::path(reset_seq_path))
            .children(children)
    }

    pub fn compare_slider(bind_path: &str, percent: bool) -> PluginUiNode {
        PluginUiNode::new("compare_slider")
            .prop("percent", json!(percent))
            .bind("value", PluginUiBinding::path(bind_path))
    }

    pub fn diff_viewer(text_path: &str, unified_binding: PluginUiBinding, empty_text: &str) -> PluginUiNode {
        PluginUiNode::new("diff_viewer")
            .prop("emptyText", json!(empty_text))
            .bind("text", PluginUiBinding::path(text_path))
            .bind("unified", unified_binding)
    }

    pub fn list(items_path: &str, selected_id_path: &str, empty_text: &str) -> PluginUiNode {
        PluginUiNode::new("list")
            .prop("emptyText", json!(empty_text))
            .bind("items", PluginUiBinding::path(items_path))
            .bind("selectedId", PluginUiBinding::path(selected_id_path))
    }
}

pub use builders::*;

/// Ergonomic typed layout & property modifiers on `PluginUiNode`.
impl PluginUiNode {
    pub fn col(self, index: i32) -> Self {
        self.prop("col", json!(index))
    }

    pub fn row(self, index: i32) -> Self {
        self.prop("row", json!(index))
    }

    pub fn col_span(self, span: i32) -> Self {
        self.prop("colSpan", json!(span))
    }

    pub fn row_span(self, span: i32) -> Self {
        self.prop("rowSpan", json!(span))
    }

    pub fn col_spacing(self, spacing: f64) -> Self {
        self.prop("columnSpacing", json!(spacing))
    }

    pub fn row_spacing(self, spacing: f64) -> Self {
        self.prop("rowSpacing", json!(spacing))
    }

    pub fn padding(self, padding: &str) -> Self {
        self.prop("padding", json!(padding))
    }

    pub fn margin(self, margin: &str) -> Self {
        self.prop("margin", json!(margin))
    }

    pub fn width(self, width: f64) -> Self {
        self.prop("width", json!(width))
    }

    pub fn height(self, height: f64) -> Self {
        self.prop("height", json!(height))
    }

    pub fn max_height(self, height: f64) -> Self {
        self.prop("maxHeight", json!(height))
    }

    pub fn align_h(self, align: &str) -> Self {
        self.prop("horizontalAlignment", json!(align))
    }

    pub fn align_v(self, align: &str) -> Self {
        self.prop("verticalAlignment", json!(align))
    }

    pub fn icon(self, icon: &str) -> Self {
        self.prop("icon", json!(icon))
    }

    pub fn tooltip(self, tip: &str) -> Self {
        self.prop("tooltip", json!(tip))
    }

    pub fn clip(self, clip: bool) -> Self {
        self.prop("clipToBounds", json!(clip))
    }

    pub fn debounce_ms(self, ms: i32) -> Self {
        self.prop("debounceMs", json!(ms))
    }

    pub fn checkable(self, checkable: bool) -> Self {
        self.prop("checkable", json!(checkable))
    }

    pub fn collapsible_groups(self, enabled: bool) -> Self {
        self.prop("collapsibleGroups", json!(enabled))
    }

    pub fn variant(self, variant: &str) -> Self {
        self.prop("variant", json!(variant))
    }

    pub fn stretch(self, stretch: bool) -> Self {
        self.prop("stretch", json!(stretch))
    }
}
