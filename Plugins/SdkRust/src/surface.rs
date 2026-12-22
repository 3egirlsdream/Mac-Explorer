use crate::surface_v2::PluginSurfaceV2Schema;
use crate::{PluginFile, PluginFormSchema, PluginInvocation, PluginResult, PluginUiAction};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::BTreeMap;

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginUiBinding {
    pub path: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub format: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub equals_value: Option<Value>,
    #[serde(default)]
    pub negate: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub fallback: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub all: Option<Vec<PluginUiBinding>>,
}

impl PluginUiBinding {
    pub fn path(path: impl Into<String>) -> Self {
        Self {
            path: path.into(),
            ..Default::default()
        }
    }

    pub fn formatted(path: impl Into<String>, format: impl Into<String>) -> Self {
        Self {
            path: path.into(),
            format: Some(format.into()),
            ..Default::default()
        }
    }

    pub fn equals(path: impl Into<String>, value: Value) -> Self {
        Self {
            path: path.into(),
            equals_value: Some(value),
            ..Default::default()
        }
    }

    pub fn all(conditions: Vec<PluginUiBinding>) -> Self {
        Self {
            all: Some(conditions),
            ..Default::default()
        }
    }

    pub fn not(mut self) -> Self {
        self.negate = !self.negate;
        self
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginUiNode {
    #[serde(default)]
    pub id: String,
    #[serde(rename = "type")]
    pub node_type: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub props: Option<BTreeMap<String, Value>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub bindings: Option<BTreeMap<String, PluginUiBinding>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub visible: Option<PluginUiBinding>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub enabled: Option<PluginUiBinding>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub children: Option<Vec<PluginUiNode>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub context_menu: Option<Vec<PluginUiAction>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub on: Option<BTreeMap<String, String>>,
}

impl PluginUiNode {
    pub fn new(node_type: impl Into<String>) -> Self {
        Self {
            node_type: node_type.into(),
            ..Default::default()
        }
    }

    pub fn id(mut self, id: impl Into<String>) -> Self {
        self.id = id.into();
        self
    }

    pub fn prop(mut self, key: impl Into<String>, val: Value) -> Self {
        self.props.get_or_insert_with(BTreeMap::new).insert(key.into(), val);
        self
    }

    pub fn bind(mut self, prop: impl Into<String>, binding: PluginUiBinding) -> Self {
        self.bindings.get_or_insert_with(BTreeMap::new).insert(prop.into(), binding);
        self
    }

    pub fn visible(mut self, binding: PluginUiBinding) -> Self {
        self.visible = Some(binding);
        self
    }

    pub fn enabled(mut self, binding: PluginUiBinding) -> Self {
        self.enabled = Some(binding);
        self
    }

    pub fn children(mut self, children: Vec<PluginUiNode>) -> Self {
        self.children = Some(children);
        self
    }

    pub fn on(mut self, event: impl Into<String>, action_id: impl Into<String>) -> Self {
        self.on.get_or_insert_with(BTreeMap::new).insert(event.into(), action_id.into());
        self
    }

    pub fn context_menu(mut self, items: Vec<PluginUiAction>) -> Self {
        self.context_menu = Some(items);
        self
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginSurfaceSchema {
    #[serde(default = "default_surface_id")]
    pub surface_id: String,
    pub title: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub subtitle: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub icon: Option<String>,
    #[serde(default = "default_presentation")]
    pub presentation: String,
    #[serde(default = "default_surface_width")]
    pub width: i32,
    #[serde(default = "default_surface_height")]
    pub height: i32,
    #[serde(default = "default_true_val")]
    pub resizable: bool,
    #[serde(default)]
    pub refresh_interval_seconds: i32,
    #[serde(default)]
    pub hide_header: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub footer_left_key: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub footer_right_key: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub footer_tone_key: Option<String>,
    #[serde(default)]
    pub header_actions: Vec<PluginUiAction>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub status_text: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub data_model: Option<BTreeMap<String, Value>>,
    /// Top-level DataModel keys returned with surface events. Set this for large lists; host requests over 1 MiB are rejected.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub send_data_keys: Option<Vec<String>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub root: Option<PluginUiNode>,
}

fn default_surface_id() -> String {
    "main".to_string()
}
fn default_presentation() -> String {
    "dialog".to_string()
}
fn default_surface_width() -> i32 {
    980
}
fn default_surface_height() -> i32 {
    680
}
fn default_true_val() -> bool {
    true
}

/// Host-side confirmation prompt requested by a plugin surface update.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginConfirmModal {
    pub title: String,
    pub message: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub confirm_label: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cancel_label: Option<String>,
    #[serde(default)]
    pub destructive: bool,
    pub submit_action_id: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub payload: Option<BTreeMap<String, Value>>,
}

impl PluginConfirmModal {
    pub fn new(
        title: impl Into<String>,
        message: impl Into<String>,
        submit_action_id: impl Into<String>,
    ) -> Self {
        Self {
            title: title.into(),
            message: message.into(),
            submit_action_id: submit_action_id.into(),
            ..Default::default()
        }
    }

    pub fn labels(mut self, confirm: impl Into<String>, cancel: impl Into<String>) -> Self {
        self.confirm_label = Some(confirm.into());
        self.cancel_label = Some(cancel.into());
        self
    }

    pub fn destructive(mut self, destructive: bool) -> Self {
        self.destructive = destructive;
        self
    }

    pub fn with_payload(mut self, key: impl Into<String>, val: Value) -> Self {
        self.payload.get_or_insert_with(BTreeMap::new).insert(key.into(), val);
        self
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginHostAction {
    #[serde(rename = "type")]
    pub action_type: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub target: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub severity: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub payload: Option<BTreeMap<String, Value>>,
}

impl PluginHostAction {
    pub fn toast(message: impl Into<String>, severity: &str) -> Self {
        Self {
            action_type: "toast".into(),
            message: Some(message.into()),
            severity: Some(severity.into()),
            ..Default::default()
        }
    }

    pub fn open_folder(path: impl Into<String>) -> Self {
        Self {
            action_type: "open_folder".into(),
            target: Some(path.into()),
            ..Default::default()
        }
    }

    pub fn open_terminal(path: impl Into<String>) -> Self {
        Self {
            action_type: "open_terminal".into(),
            target: Some(path.into()),
            ..Default::default()
        }
    }

    pub fn copy_text(text: impl Into<String>) -> Self {
        Self {
            action_type: "copy_text".into(),
            message: Some(text.into()),
            ..Default::default()
        }
    }

    pub fn refresh_directory(root: Option<String>) -> Self {
        Self {
            action_type: "refresh_directory".into(),
            target: root,
            ..Default::default()
        }
    }

    pub fn open_plugin_settings() -> Self {
        Self {
            action_type: "open_plugin_settings".into(),
            ..Default::default()
        }
    }
}

/// Fluent builder for incremental `PluginSurfaceUpdate` patches so plugins never accidentally
/// overwrite unrelated user UI state keys (such as split/unified diff mode or zoom level).
#[derive(Debug, Clone, Default)]
pub struct SurfacePatch {
    update: PluginSurfaceUpdate,
}

impl SurfacePatch {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn set(mut self, key: impl Into<String>, value: Value) -> Self {
        self.update
            .patch_data
            .get_or_insert_with(BTreeMap::new)
            .insert(key.into(), value);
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
        self.update
            .remove_data_keys
            .get_or_insert_with(Vec::new)
            .push(key.into());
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

    pub fn host_action(mut self, action: PluginHostAction) -> Self {
        self.update
            .host_actions
            .get_or_insert_with(Vec::new)
            .push(action);
        self
    }

    pub fn toast(self, message: impl Into<String>, severity: &str) -> Self {
        self.host_action(PluginHostAction::toast(message, severity))
    }

    pub fn confirm(mut self, modal: PluginConfirmModal) -> Self {
        self.update.confirm_modal = Some(modal);
        self
    }

    pub fn result(mut self, result: PluginResult, completed: bool) -> Self {
        self.update.result = Some(result);
        self.update.completed = completed;
        self
    }

    pub fn build(self) -> PluginSurfaceUpdate {
        self.update
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginSurfaceEventRequest {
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

impl PluginSurfaceEventRequest {
    pub fn payload_str(&self, key: &str) -> Option<&str> {
        self.payload.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_str())
    }

    pub fn payload_bool(&self, key: &str) -> Option<bool> {
        self.payload.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_bool())
    }

    pub fn data_str(&self, key: &str) -> Option<&str> {
        self.data_model.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_str())
    }

    pub fn data_f64(&self, key: &str) -> Option<f64> {
        self.data_model.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_f64())
    }

    pub fn data_bool(&self, key: &str) -> Option<bool> {
        self.data_model.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_bool())
    }

    pub fn form_str(&self, key: &str) -> Option<&str> {
        self.form_values.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_str())
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginSurfaceUpdate {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub title: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub subtitle: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub status_text: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub header_actions: Option<Vec<PluginUiAction>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub replace_root: Option<PluginUiNode>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub patch_data: Option<BTreeMap<String, Value>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub remove_data_keys: Option<Vec<String>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub form_modal: Option<PluginFormSchema>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub form_modal_submit_action_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub confirm_modal: Option<PluginConfirmModal>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub child_surface: Option<PluginSurfaceSchema>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub host_actions: Option<Vec<PluginHostAction>>,
    #[serde(default)]
    pub completed: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub result: Option<PluginResult>,
}

// ── Host Extension RPC Models ────────────────────────────────────────────────

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginDecorateDirectoryRequest {
    pub directory_path: String,
    pub marker_root: String,
    pub entry_names: Vec<String>,
    #[serde(default)]
    pub culture: String,
    #[serde(default)]
    pub relative_directory: Option<String>,
    #[serde(default)]
    pub platform: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginFileBadge {
    pub text: String,
    pub color: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tooltip: Option<String>,
    #[serde(default)]
    pub has_changes: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginDecorateDirectoryResult {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub repo_root: Option<String>,
    pub items: BTreeMap<String, PluginFileBadge>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginSidebarBadgeRequest {
    pub sidebar_id: String,
    #[serde(default)]
    pub culture: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginSidebarBadgeResult {
    pub count: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tooltip: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginDynamicMenuRequest {
    pub menu_id: String,
    pub scope: String,
    pub directory_path: String,
    #[serde(default)]
    pub marker_root: Option<String>,
    #[serde(default)]
    pub files: Vec<PluginFile>,
    #[serde(default)]
    pub culture: String,
    #[serde(default)]
    pub relative_directory: Option<String>,
    #[serde(default)]
    pub platform: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginDynamicMenuItem {
    #[serde(default)]
    pub id: String,
    #[serde(default)]
    pub label: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub icon: Option<String>,
    #[serde(default = "default_true_val")]
    pub enabled: bool,
    #[serde(default)]
    pub separator: bool,
    #[serde(default = "default_action_kind")]
    pub kind: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub surface_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub target_path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub confirm: Option<PluginConfirmModal>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub payload: Option<BTreeMap<String, Value>>,
}

fn default_action_kind() -> String {
    "action".to_string()
}

impl PluginDynamicMenuItem {
    pub fn sep() -> Self {
        Self {
            separator: true,
            ..Default::default()
        }
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginDynamicMenuResult {
    pub items: Vec<PluginDynamicMenuItem>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginMenuInvokeRequest {
    pub menu_id: String,
    pub item_id: String,
    pub directory_path: String,
    #[serde(default)]
    pub marker_root: Option<String>,
    #[serde(default)]
    pub files: Vec<PluginFile>,
    #[serde(default)]
    pub payload: Option<BTreeMap<String, Value>>,
    #[serde(default)]
    pub culture: String,
    #[serde(default)]
    pub relative_directory: Option<String>,
    #[serde(default)]
    pub platform: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginMenuInvokeResult {
    #[serde(default = "default_true_val")]
    pub ok: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
    #[serde(default)]
    pub refresh_directory: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub invalidate_decorations_root: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub notify_surface_ids: Option<Vec<String>>,
    /// Legacy A2UI v1 surface opened after invoking the menu item. Ignored when `open_surface_v2` is set.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub open_surface: Option<PluginSurfaceSchema>,
    /// API v4 / A2UI v2 surface opened after invoking the menu item (takes precedence over `open_surface`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub open_surface_v2: Option<PluginSurfaceV2Schema>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub host_actions: Option<Vec<PluginHostAction>>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcessExecResult {
    #[serde(default)]
    pub not_found: bool,
    #[serde(default)]
    pub executable: String,
    #[serde(default)]
    pub resolved_path: Option<String>,
    #[serde(default)]
    pub exit_code: i32,
    #[serde(default)]
    pub stdout: String,
    #[serde(default)]
    pub stderr: String,
    #[serde(default)]
    pub timed_out: bool,
    #[serde(default)]
    pub truncated: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcessSpawnResult {
    #[serde(default)]
    pub not_found: bool,
    #[serde(default)]
    pub job_id: String,
    #[serde(default)]
    pub pid: i32,
    #[serde(default)]
    pub executable: String,
    #[serde(default)]
    pub resolved_path: Option<String>,
    #[serde(default)]
    pub cwd: String,
    #[serde(default)]
    pub label: String,
    #[serde(default)]
    pub running: bool,
    #[serde(default)]
    pub exit_code: Option<i32>,
    #[serde(default)]
    pub output: String,
    #[serde(default)]
    pub stderr: String,
    #[serde(default)]
    pub started_at: Option<String>,
    #[serde(default)]
    pub exited_at: Option<String>,
    #[serde(default)]
    pub log_length: usize,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcessStopResult {
    #[serde(default)]
    pub job_id: String,
    #[serde(default)]
    pub stopped: bool,
    #[serde(default)]
    pub running: bool,
    #[serde(default)]
    pub exit_code: Option<i32>,
    #[serde(default)]
    pub output: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ManagedProcessInfo {
    #[serde(default)]
    pub job_id: String,
    #[serde(default)]
    pub pid: i32,
    #[serde(default)]
    pub executable: String,
    #[serde(default)]
    pub resolved_path: Option<String>,
    #[serde(default)]
    pub cwd: String,
    #[serde(default)]
    pub label: String,
    #[serde(default)]
    pub running: bool,
    #[serde(default)]
    pub exit_code: Option<i32>,
    #[serde(default)]
    pub started_at: Option<String>,
    #[serde(default)]
    pub exited_at: Option<String>,
    #[serde(default)]
    pub log_length: usize,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcessLogsResult {
    #[serde(default)]
    pub job_id: String,
    #[serde(default)]
    pub running: bool,
    #[serde(default)]
    pub exit_code: Option<i32>,
    #[serde(default)]
    pub offset: usize,
    #[serde(default)]
    pub next_offset: usize,
    #[serde(default)]
    pub text: String,
    #[serde(default)]
    pub truncated: bool,
}

/// Convenience helper for building `segmented` / `select` option arrays.
pub fn ui_option(value: &str, label: &str) -> Value {
    json!({ "value": value, "label": label })
}
