use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::BTreeMap;

pub mod surface;
pub mod ui;
pub use surface::*;

#[cfg(target_arch = "wasm32")]
#[link(wasm_import_module = "macexplorer")]
extern "C" {
    fn host_call(op_ptr: i32, op_len: i32, req_ptr: i32, req_len: i32) -> i32;
    fn host_read_response(dst_ptr: i32, dst_len: i32) -> i32;
    fn host_progress(json_ptr: i32, json_len: i32);
    fn host_log(level: i32, msg_ptr: i32, msg_len: i32);
}

// Native-target mockable host bridge so plugin crates can run full end-to-end `cargo test`
// suites locally (mocking process.exec, storage, image.info, etc.) in 100% safe Rust on 64-bit hosts.
#[cfg(not(target_arch = "wasm32"))]
pub mod mock_host {
    use serde_json::Value;
    use std::cell::RefCell;

    type MockHandler = Box<dyn FnMut(&str, &Value) -> Result<Value, String>>;

    thread_local! {
        static HANDLER: RefCell<Option<MockHandler>> = RefCell::new(None);
    }

    /// Runs `body` with a thread-local mock handler intercepting every `host::*` call.
    pub fn with_mock<F, R, T>(handler: F, body: R) -> T
    where
        F: FnMut(&str, &Value) -> Result<Value, String> + 'static,
        R: FnOnce() -> T,
    {
        HANDLER.with(|h| *h.borrow_mut() = Some(Box::new(handler)));
        struct Reset;
        impl Drop for Reset {
            fn drop(&mut self) {
                HANDLER.with(|h| *h.borrow_mut() = None);
            }
        }
        let _guard = Reset;
        body()
    }

    pub(crate) fn invoke(op: &str, payload: &Value) -> Result<Value, String> {
        HANDLER.with(|h| {
            let mut opt = h.borrow_mut();
            match opt.as_mut() {
                Some(func) => func(op, payload),
                None => Err(format!("Host call '{op}' unavailable outside Wasm runtime (register mock_host::with_mock in tests)")),
            }
        })
    }
}

#[cfg(not(target_arch = "wasm32"))]
unsafe fn host_progress(_json_ptr: i32, _json_len: i32) {}

#[cfg(not(target_arch = "wasm32"))]
unsafe fn host_log(_level: i32, _msg_ptr: i32, _msg_len: i32) {}

pub const LOG_INFO: i32 = 0;
pub const LOG_WARN: i32 = 1;
pub const LOG_ERROR: i32 = 2;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginFile {
    pub path: String,
    #[serde(default = "default_source")]
    pub source: String,
    #[serde(default)]
    pub is_directory: bool,
    #[serde(default)]
    pub virtual_path: Option<String>,
    #[serde(default)]
    pub file_name: Option<String>,
}

impl PluginFile {
    /// Returns the human-readable file or folder name, falling back to the last path segment.
    pub fn display_name(&self) -> String {
        self.file_name
            .clone()
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| {
                self.path
                    .trim_end_matches('/')
                    .rsplit('/')
                    .next()
                    .unwrap_or(&self.path)
                    .to_string()
            })
    }

    /// Returns the sandbox virtual path if populated, otherwise `path`.
    pub fn effective_path(&self) -> &str {
        self.virtual_path
            .as_deref()
            .filter(|s| !s.is_empty())
            .unwrap_or(self.path.as_str())
    }
}

fn default_source() -> String {
    "local".to_string()
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginInvocation {
    pub invocation_id: String,
    pub command_id: String,
    pub files: Vec<PluginFile>,
    pub work_directory: String,
    #[serde(default)]
    pub parameters: Option<BTreeMap<String, Value>>,
    #[serde(default = "default_culture")]
    pub culture: String,
}

impl PluginInvocation {
    pub fn param(&self, key: &str) -> Option<&Value> {
        self.parameters.as_ref().and_then(|map| map.get(key))
    }

    pub fn param_str(&self, key: &str) -> Option<&str> {
        self.param(key).and_then(|v| v.as_str())
    }

    pub fn param_bool(&self, key: &str) -> Option<bool> {
        self.param(key).and_then(|v| v.as_bool())
    }

    pub fn param_i64(&self, key: &str) -> Option<i64> {
        self.param(key)
            .and_then(|v| v.as_i64().or_else(|| v.as_f64().map(|f| f as i64)))
    }

    pub fn param_f64(&self, key: &str) -> Option<f64> {
        self.param(key).and_then(|v| v.as_f64())
    }
}

fn default_culture() -> String {
    "zh-CN".to_string()
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginConfiguration {
    pub kind: String,
    pub title: String,
    pub width: i32,
    pub height: i32,
    pub format: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub options: Option<Value>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginSelectOption {
    pub value: String,
    pub label: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginFormField {
    pub id: String,
    #[serde(rename = "type")]
    pub field_type: String,
    pub label: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub placeholder: Option<String>,
    #[serde(default)]
    pub required: bool,
    #[serde(default)]
    pub secret: bool,
    #[serde(default)]
    pub read_only: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub default: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub min: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub max: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub step: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub suffix: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub aspect_ratio_group: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub options: Option<Vec<PluginSelectOption>>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginFormSection {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub title: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
    #[serde(default)]
    pub fields: Vec<PluginFormField>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginFormSchema {
    pub title: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub subtitle: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub submit_label: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cancel_label: Option<String>,
    #[serde(default)]
    pub sections: Vec<PluginFormSection>,
    #[serde(default)]
    pub fields: Vec<PluginFormField>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub initial_values: Option<BTreeMap<String, Value>>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginUiAction {
    pub id: String,
    pub label: String,
    #[serde(default = "default_secondary")]
    pub style: String,
    #[serde(default = "default_true")]
    pub enabled: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub payload: Option<BTreeMap<String, Value>>,
}

fn default_secondary() -> String {
    "secondary".to_string()
}

fn default_true() -> bool {
    true
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginPanelCard {
    pub id: String,
    pub title: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub subtitle: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub badge: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub image_path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub primary_action: Option<PluginUiAction>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub secondary_action: Option<PluginUiAction>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginPanelPane {
    pub title: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub search_placeholder: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub search_query: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub search_action_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub empty_text: Option<String>,
    #[serde(default)]
    pub items: Vec<PluginPanelCard>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub footer_action: Option<PluginUiAction>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginPanelSchema {
    pub title: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub subtitle: Option<String>,
    #[serde(default = "default_panel_width")]
    pub width: i32,
    #[serde(default = "default_panel_height")]
    pub height: i32,
    #[serde(default)]
    pub header_actions: Vec<PluginUiAction>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub left_pane: Option<PluginPanelPane>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub right_pane: Option<PluginPanelPane>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub status_text: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub footer_hint: Option<String>,
    #[serde(default)]
    pub completed: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub result: Option<PluginResult>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub form_modal: Option<PluginFormSchema>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub form_modal_submit_action_id: Option<String>,
}

fn default_panel_width() -> i32 {
    900
}

fn default_panel_height() -> i32 {
    620
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginPanelActionRequest {
    pub invocation: PluginInvocation,
    pub action_id: String,
    #[serde(default)]
    pub payload: Option<BTreeMap<String, Value>>,
    #[serde(default)]
    pub search_query: Option<String>,
    #[serde(default)]
    pub form_values: Option<BTreeMap<String, Value>>,
}

impl PluginPanelActionRequest {
    pub fn payload_str(&self, key: &str) -> Option<&str> {
        self.payload.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_str())
    }

    pub fn payload_i64(&self, key: &str) -> Option<i64> {
        self.payload
            .as_ref()
            .and_then(|m| m.get(key))
            .and_then(|v| v.as_i64().or_else(|| v.as_f64().map(|f| f as i64)))
    }

    pub fn form_str(&self, key: &str) -> Option<&str> {
        self.form_values.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_str())
    }

    pub fn form_bool(&self, key: &str) -> Option<bool> {
        self.form_values.as_ref().and_then(|m| m.get(key)).and_then(|v| v.as_bool())
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginPreparation {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub configuration: Option<PluginConfiguration>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub form: Option<PluginFormSchema>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub panel: Option<PluginPanelSchema>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub surface: Option<PluginSurfaceSchema>,
}

impl PluginPreparation {
    pub fn with_form(form: PluginFormSchema) -> Self {
        Self { form: Some(form), ..Default::default() }
    }

    pub fn with_panel(panel: PluginPanelSchema) -> Self {
        Self { panel: Some(panel), ..Default::default() }
    }

    pub fn with_surface(surface: PluginSurfaceSchema) -> Self {
        Self { surface: Some(surface), ..Default::default() }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginOutput {
    pub path: String,
    pub suggested_name: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub source_path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub subdirectory: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginResultItem {
    pub label: String,
    pub value: String,
    #[serde(default = "default_true")]
    pub copyable: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginResultViewSchema {
    pub title: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub summary: Option<String>,
    #[serde(default)]
    pub items: Vec<PluginResultItem>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub copy_all_text: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub open_url: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub open_url_label: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginResult {
    #[serde(default)]
    pub outputs: Vec<PluginOutput>,
    #[serde(default)]
    pub warnings: Vec<String>,
    #[serde(default)]
    pub modified_paths: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub clipboard_text: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub notification: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub result_view: Option<PluginResultViewSchema>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginProgress {
    pub message: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub percent: Option<f64>,
    #[serde(default)]
    pub show_in_task_panel: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub task_title: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginTrial {
    pub started_at: Option<String>,
    pub expires_at: Option<String>,
    pub checked_at: Option<String>,
    #[serde(default)]
    pub active: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginAccessRequest {
    pub invocation: PluginInvocation,
    pub trial: PluginTrial,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginAccessResult {
    pub status: String,
    #[serde(default)]
    pub message: String,
}

#[cfg(target_arch = "wasm32")]
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct HostCallEnvelope {
    ok: bool,
    result: Option<Value>,
    error: Option<String>,
}

#[cfg(not(target_arch = "wasm32"))]
pub fn call_host(op: &str, payload: &Value) -> Result<Value, String> {
    mock_host::invoke(op, payload)
}

#[cfg(target_arch = "wasm32")]
pub fn call_host(op: &str, payload: &Value) -> Result<Value, String> {
    let payload_bytes = serde_json::to_vec(payload).map_err(|e| e.to_string())?;
    let resp_len = unsafe {
        host_call(
            op.as_ptr() as i32,
            op.len() as i32,
            payload_bytes.as_ptr() as i32,
            payload_bytes.len() as i32,
        )
    };
    let abs_len = resp_len.unsigned_abs() as usize;
    if abs_len == 0 {
        return if resp_len >= 0 {
            Ok(Value::Null)
        } else {
            Err(format!("Host call '{op}' failed with empty response"))
        };
    }
    let mut buf = vec![0u8; abs_len];
    let copied = unsafe { host_read_response(buf.as_mut_ptr() as i32, buf.len() as i32) };
    if copied <= 0 {
        return Err(format!("Failed to read response for host call '{op}'"));
    }
    buf.truncate(copied as usize);
    let envelope: HostCallEnvelope = serde_json::from_slice(&buf)
        .map_err(|e| format!("Invalid host response for '{op}': {e}"))?;
    if envelope.ok {
        Ok(envelope.result.unwrap_or(Value::Null))
    } else {
        Err(envelope
            .error
            .unwrap_or_else(|| format!("Host call '{op}' failed")))
    }
}

pub fn report_progress(progress: &PluginProgress) {
    if let Ok(bytes) = serde_json::to_vec(progress) {
        unsafe {
            host_progress(bytes.as_ptr() as i32, bytes.len() as i32);
        }
    }
}

pub fn log_msg(level: i32, message: &str) {
    unsafe {
        host_log(level, message.as_ptr() as i32, message.len() as i32);
    }
}

pub fn log_info(message: &str) {
    log_msg(LOG_INFO, message);
}

pub fn log_warn(message: &str) {
    log_msg(LOG_WARN, message);
}

pub fn log_error(message: &str) {
    log_msg(LOG_ERROR, message);
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ZipEntry {
    pub name: String,
    #[serde(default)]
    pub length: u64,
    #[serde(default)]
    pub compressed_length: u64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FsStat {
    #[serde(default)]
    pub exists: bool,
    #[serde(default)]
    pub is_directory: bool,
    #[serde(default)]
    pub size: u64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FsEntry {
    pub name: String,
    #[serde(default)]
    pub is_directory: bool,
    #[serde(default)]
    pub size: u64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ImageInfo {
    #[serde(default)]
    pub width: i32,
    #[serde(default)]
    pub height: i32,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ExifInfo {
    #[serde(default)]
    pub width: i32,
    #[serde(default)]
    pub height: i32,
    #[serde(default)]
    pub orientation: i32,
    pub make: Option<String>,
    pub model: Option<String>,
    pub lens_make: Option<String>,
    pub lens_model: Option<String>,
    pub focal_length: Option<String>,
    #[serde(rename = "focalLength35mm")]
    pub focal_length_35mm: Option<String>,
    pub f_number: Option<String>,
    pub exposure_time: Option<String>,
    pub shutter_speed_value: Option<String>,
    pub exposure_bias_value: Option<String>,
    pub iso: Option<String>,
    pub date_time_original: Option<String>,
    pub date_time: Option<String>,
    pub software: Option<String>,
    pub artist: Option<String>,
    pub copyright: Option<String>,
    pub image_description: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CanvasRenderResult {
    #[serde(default)]
    pub width: i32,
    #[serde(default)]
    pub height: i32,
    #[serde(default)]
    pub bytes: u64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TextMetrics {
    #[serde(default)]
    pub width: f64,
    #[serde(default)]
    pub height: f64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ConversionOutputFile {
    pub path: String,
    pub suggested_name: String,
    pub subdirectory: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ConversionResult {
    #[serde(default)]
    pub output_path: String,
    pub output_subdirectory: Option<String>,
    #[serde(default)]
    pub output_files: Vec<ConversionOutputFile>,
    #[serde(default)]
    pub warnings: Vec<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct PathInfo {
    #[serde(default)]
    pub normalized: String,
    #[serde(default)]
    pub file_name: String,
    #[serde(default)]
    pub directory: String,
    #[serde(default)]
    pub root: String,
    #[serde(default)]
    pub is_root: bool,
    #[serde(default)]
    pub is_absolute: bool,
    #[serde(default)]
    pub separator: String,
    #[serde(default)]
    pub case_insensitive: bool,
    #[serde(default)]
    pub platform: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct PathRelativeResult {
    #[serde(default)]
    pub relative_path: String,
    #[serde(default)]
    pub is_within_root: bool,
}

pub mod host {
    use super::*;

    pub fn hash_file(algorithm: &str, virtual_path: &str) -> Result<String, String> {
        let res = call_host("hash.file", &json!({ "algorithm": algorithm, "path": virtual_path }))?;
        res.get("hex")
            .and_then(|v| v.as_str())
            .map(|s| s.to_string())
            .ok_or_else(|| "Missing hash hex".to_string())
    }

    pub fn hash_bytes(algorithm: &str, text: &str) -> Result<String, String> {
        let res = call_host("hash.bytes", &json!({ "algorithm": algorithm, "text": text }))?;
        res.get("hex")
            .and_then(|v| v.as_str())
            .map(|s| s.to_string())
            .ok_or_else(|| "Missing hash hex".to_string())
    }

    pub fn hash_bytes_base64(algorithm: &str, base64: &str) -> Result<String, String> {
        let res = call_host("hash.bytes", &json!({ "algorithm": algorithm, "base64": base64 }))?;
        res.get("hex")
            .and_then(|v| v.as_str())
            .map(|s| s.to_string())
            .ok_or_else(|| "Missing hash hex".to_string())
    }

    pub fn zip_list(archive_path: &str) -> Result<Vec<ZipEntry>, String> {
        let res = call_host("zip.list", &json!({ "archive": archive_path }))?;
        let entries = res.get("entries").cloned().unwrap_or(Value::Array(Vec::new()));
        serde_json::from_value(entries).map_err(|e| format!("Invalid zip.list response: {e}"))
    }

    pub fn zip_extract(archive_path: &str, dest_dir: &str) -> Result<Value, String> {
        call_host("zip.extract", &json!({ "archive": archive_path, "destination": dest_dir }))
    }

    pub fn zip_create(source_paths: &[&str], output_archive: &str) -> Result<Value, String> {
        call_host("zip.create", &json!({ "sources": source_paths, "output": output_archive }))
    }

    pub fn image_info(virtual_path: &str) -> Result<Value, String> {
        call_host("image.info", &json!({ "path": virtual_path }))
    }

    pub fn image_info_typed(virtual_path: &str) -> Result<ImageInfo, String> {
        let res = image_info(virtual_path)?;
        serde_json::from_value(res).map_err(|e| format!("Invalid image.info response: {e}"))
    }

    pub fn image_convert(payload: &Value) -> Result<Value, String> {
        call_host("image.convert", payload)
    }

    pub fn pdf_op(op: &str, payload: &Value) -> Result<Value, String> {
        call_host(op, payload)
    }

    pub fn document_op(op: &str, payload: &Value) -> Result<Value, String> {
        call_host(op, payload)
    }

    pub fn media_convert(payload: &Value) -> Result<Value, String> {
        call_host("media.convert", payload)
    }

    pub fn exif_read(virtual_path: &str) -> Result<Value, String> {
        call_host("exif.read", &json!({ "path": virtual_path }))
    }

    pub fn exif_read_typed(virtual_path: &str) -> Result<ExifInfo, String> {
        let res = exif_read(virtual_path)?;
        serde_json::from_value(res).map_err(|e| format!("Invalid exif.read response: {e}"))
    }

    pub fn canvas_render(payload: &Value) -> Result<Value, String> {
        call_host("canvas.render", payload)
    }

    pub fn canvas_measure_text(payload: &Value) -> Result<Value, String> {
        call_host("canvas.measureText", payload)
    }

    pub fn clipboard_read_text() -> Result<String, String> {
        let res = call_host("clipboard.readText", &json!({}))?;
        Ok(res.get("text").and_then(|v| v.as_str()).unwrap_or("").to_string())
    }

    pub fn clipboard_write_text(text: &str) -> Result<(), String> {
        call_host("clipboard.writeText", &json!({ "text": text }))?;
        Ok(())
    }

    pub fn http_request(payload: &Value) -> Result<Value, String> {
        call_host("http.request", payload)
    }

    pub fn http_download(url: &str, output_virtual_path: &str, headers: Option<&Value>) -> Result<Value, String> {
        let mut obj = json!({ "url": url, "output": output_virtual_path });
        if let Some(h) = headers {
            obj["headers"] = h.clone();
        }
        call_host("http.download", &obj)
    }

    pub fn http_upload_file(payload: &Value) -> Result<Value, String> {
        call_host("http.uploadFile", payload)
    }

    pub fn storage_get(key: &str) -> Result<Option<String>, String> {
        let res = call_host("storage.get", &json!({ "key": key }))?;
        Ok(res.get("value").and_then(|v| v.as_str()).map(|s| s.to_string()))
    }

    pub fn storage_set(key: &str, value: &str) -> Result<(), String> {
        call_host("storage.set", &json!({ "key": key, "value": value }))?;
        Ok(())
    }

    pub fn storage_delete(key: &str) -> Result<(), String> {
        call_host("storage.delete", &json!({ "key": key }))?;
        Ok(())
    }

    pub fn storage_list_keys(prefix: Option<&str>) -> Result<Vec<String>, String> {
        let payload = match prefix {
            Some(p) => json!({ "prefix": p }),
            None => json!({}),
        };
        let res = call_host("storage.listKeys", &payload)?;
        let keys = res.get("keys").cloned().unwrap_or(Value::Array(Vec::new()));
        serde_json::from_value(keys).map_err(|e| format!("Invalid storage.listKeys response: {e}"))
    }

    /// Reads a non-secret `settingsSchema` field saved by the host (`settings:<field_id>`).
    pub fn setting_get(field_id: &str) -> Result<Option<String>, String> {
        storage_get(&format!("settings:{field_id}"))
    }

    pub fn secret_get(key: &str) -> Result<Option<String>, String> {
        let res = call_host("secrets.get", &json!({ "key": key }))?;
        Ok(res.get("value").and_then(|v| v.as_str()).map(|s| s.to_string()))
    }

    pub fn secret_set(key: &str, value: &str) -> Result<(), String> {
        call_host("secrets.set", &json!({ "key": key, "value": value }))?;
        Ok(())
    }

    pub fn secret_delete(key: &str) -> Result<(), String> {
        call_host("secrets.delete", &json!({ "key": key }))?;
        Ok(())
    }

    pub fn fs_stat(virtual_path: &str) -> Result<FsStat, String> {
        let res = call_host("fs.stat", &json!({ "path": virtual_path }))?;
        serde_json::from_value(res).map_err(|e| format!("Invalid fs.stat response: {e}"))
    }

    pub fn fs_list(virtual_path: &str) -> Result<Vec<FsEntry>, String> {
        let res = call_host("fs.list", &json!({ "path": virtual_path }))?;
        let entries = res.get("entries").cloned().unwrap_or(Value::Array(Vec::new()));
        serde_json::from_value(entries).map_err(|e| format!("Invalid fs.list response: {e}"))
    }

    /// Executes a manifest-whitelisted native CLI tool without invoking a shell (`process:exec`).
    pub fn process_exec(
        executable: &str,
        args: &[&str],
        cwd: Option<&str>,
        timeout_seconds: Option<i32>,
    ) -> Result<ProcessExecResult, String> {
        let mut obj = json!({
            "executable": executable,
            "args": args
        });
        if let Some(dir) = cwd {
            obj["cwd"] = json!(dir);
        }
        if let Some(t) = timeout_seconds {
            obj["timeoutSeconds"] = json!(t);
        }
        let res = call_host("process.exec", &obj)?;
        serde_json::from_value(res).map_err(|e| format!("Invalid process.exec response: {e}"))
    }

    /// Spawns a managed background CLI process without blocking the Wasm UI (`process:exec`).
    pub fn process_spawn(
        executable: &str,
        args: &[&str],
        cwd: Option<&str>,
        label: Option<&str>,
        executable_setting_key: Option<&str>,
        startup_wait_ms: Option<i32>,
    ) -> Result<ProcessSpawnResult, String> {
        let mut obj = json!({
            "executable": executable,
            "args": args
        });
        if let Some(dir) = cwd {
            obj["cwd"] = json!(dir);
        }
        if let Some(lbl) = label {
            obj["label"] = json!(lbl);
        }
        if let Some(key) = executable_setting_key {
            obj["executableSettingKey"] = json!(key);
        }
        if let Some(ms) = startup_wait_ms {
            obj["startupWaitMs"] = json!(ms);
        }
        let res = call_host("process.spawn", &obj)?;
        serde_json::from_value(res).map_err(|e| format!("Invalid process.spawn response: {e}"))
    }

    /// Stops a managed background process previously created with `process_spawn`.
    pub fn process_stop(job_id: &str) -> Result<ProcessStopResult, String> {
        let res = call_host("process.stop", &json!({ "jobId": job_id }))?;
        serde_json::from_value(res).map_err(|e| format!("Invalid process.stop response: {e}"))
    }

    /// Lists managed background processes owned by the current plugin.
    pub fn process_list(include_exited: bool) -> Result<Vec<ManagedProcessInfo>, String> {
        let res = call_host("process.list", &json!({ "includeExited": include_exited }))?;
        let jobs = res.get("jobs").cloned().unwrap_or(Value::Array(Vec::new()));
        serde_json::from_value(jobs).map_err(|e| format!("Invalid process.list response: {e}"))
    }

    /// Reads buffered stdout/stderr output from a managed background process.
    pub fn process_read_logs(
        job_id: &str,
        offset: usize,
        max_bytes: Option<usize>,
    ) -> Result<ProcessLogsResult, String> {
        let mut obj = json!({
            "jobId": job_id,
            "offset": offset
        });
        if let Some(max) = max_bytes {
            obj["maxBytes"] = json!(max);
        }
        let res = call_host("process.readLogs", &obj)?;
        serde_json::from_value(res).map_err(|e| format!("Invalid process.readLogs response: {e}"))
    }

    /// Opens the host folder picker and persists read/CLI authorization for the selected directory (`workspace:pick`).
    pub fn pick_directory(title: Option<&str>) -> Result<Option<String>, String> {
        let payload = match title {
            Some(t) => json!({ "title": t }),
            None => json!({}),
        };
        let res = call_host("host.pickDirectory", &payload)?;
        if res.get("cancelled").and_then(|v| v.as_bool()).unwrap_or(true) {
            return Ok(None);
        }
        Ok(res.get("path").and_then(|v| v.as_str()).map(|s| s.to_string()))
    }

    pub fn list_authorized_directories() -> Result<Vec<String>, String> {
        let res = call_host("host.listAuthorizedDirectories", &json!({}))?;
        let dirs = res.get("directories").cloned().unwrap_or(Value::Array(Vec::new()));
        serde_json::from_value(dirs).map_err(|e| format!("Invalid host.listAuthorizedDirectories response: {e}"))
    }

    pub fn revoke_authorized_directory(path: &str) -> Result<(), String> {
        call_host("host.revokeAuthorizedDirectory", &json!({ "path": path }))?;
        Ok(())
    }

    pub fn open_folder(path: &str) -> Result<(), String> {
        call_host("host.openFolder", &json!({ "path": path }))?;
        Ok(())
    }

    pub fn open_terminal(path: &str) -> Result<(), String> {
        call_host("host.openTerminal", &json!({ "path": path }))?;
        Ok(())
    }

    /// Pure host-side path inspection backed by `PlatformPath` / `System.IO.Path` (no permission required).
    pub fn path_info(path: &str) -> Result<PathInfo, String> {
        let res = call_host("path.info", &json!({ "path": path }))?;
        serde_json::from_value(res).map_err(|e| format!("Invalid path.info response: {e}"))
    }

    /// Pure host-side path join. Keeps `/work`, `/data`, `/in/...` sandbox paths strictly POSIX `/`.
    pub fn path_join(base: &str, parts: &[&str]) -> Result<String, String> {
        let res = call_host("path.join", &json!({ "base": base, "parts": parts }))?;
        res.get("path")
            .and_then(|v| v.as_str())
            .map(|s| s.to_string())
            .ok_or_else(|| "Missing path in path.join response".to_string())
    }

    /// Pure host-side relative path computation. Always normalizes returned relative separators to `/`.
    pub fn path_relative(root: &str, path: &str) -> Result<PathRelativeResult, String> {
        let res = call_host("path.relative", &json!({ "root": root, "path": path }))?;
        serde_json::from_value(res).map_err(|e| format!("Invalid path.relative response: {e}"))
    }

    /// Pure host-side platform-aware path equality comparison (case-insensitive on Windows).
    pub fn path_equals(left: &str, right: &str) -> Result<bool, String> {
        let res = call_host("path.equals", &json!({ "left": left, "right": right }))?;
        Ok(res.get("equal").and_then(|v| v.as_bool()).unwrap_or(false))
    }
}

/// Low-level ABI helpers used by `export_plugin!`.
pub mod abi {
    use super::*;
    use std::alloc::{alloc, dealloc, Layout};

    pub fn guest_alloc(size: i32) -> i32 {
        if size <= 0 {
            return 0;
        }
        let layout = match Layout::from_size_align(size as usize, 8) {
            Ok(l) => l,
            Err(_) => return 0,
        };
        unsafe { alloc(layout) as i32 }
    }

    pub fn guest_free(ptr: i32, size: i32) {
        if ptr == 0 || size <= 0 {
            return;
        }
        if let Ok(layout) = Layout::from_size_align(size as usize, 8) {
            unsafe { dealloc(ptr as *mut u8, layout) };
        }
    }

    pub fn pack_response(bytes: &[u8]) -> u64 {
        let len = bytes.len() as i32;
        let ptr = guest_alloc(len.max(1));
        if ptr == 0 {
            return 0;
        }
        if len > 0 {
            unsafe {
                std::ptr::copy_nonoverlapping(bytes.as_ptr(), ptr as *mut u8, len as usize);
            }
        }
        ((ptr as u32 as u64) << 32) | (len as u32 as u64)
    }

    pub fn dispatch<F>(action_ptr: i32, action_len: i32, req_ptr: i32, req_len: i32, handler: F) -> u64
    where
        F: FnOnce(&str, &[u8]) -> Result<Vec<u8>, String>,
    {
        let action = unsafe {
            let slice = std::slice::from_raw_parts(action_ptr as *const u8, action_len.max(0) as usize);
            std::str::from_utf8(slice).unwrap_or("")
        };
        let req = unsafe {
            std::slice::from_raw_parts(req_ptr as *const u8, req_len.max(0) as usize)
        };
        let envelope = match handler(action, req) {
            Ok(data) => {
                let parsed: Value = serde_json::from_slice(&data).unwrap_or(Value::Null);
                json!({ "ok": true, "result": parsed })
            }
            Err(err) => json!({ "ok": false, "error": err }),
        };
        let bytes = serde_json::to_vec(&envelope).unwrap_or_else(|_| b"{\"ok\":false,\"error\":\"serialization failed\"}".to_vec());
        pack_response(&bytes)
    }
}

#[macro_export]
macro_rules! export_plugin {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn mep_alloc(size: i32) -> i32 {
            $crate::abi::guest_alloc(size)
        }

        #[no_mangle]
        pub extern "C" fn mep_free(ptr: i32, size: i32) {
            $crate::abi::guest_free(ptr, size);
        }

        #[no_mangle]
        pub extern "C" fn mep_invoke(action_ptr: i32, action_len: i32, req_ptr: i32, req_len: i32) -> u64 {
            $crate::abi::dispatch(action_ptr, action_len, req_ptr, req_len, $handler)
        }
    };
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn invocation_param_helpers_parse_types() {
        let mut params = BTreeMap::new();
        params.insert("name".into(), json!("demo"));
        params.insert("enabled".into(), json!(true));
        params.insert("count".into(), json!(42));
        params.insert("ratio".into(), json!(1.5));

        let inv = PluginInvocation {
            invocation_id: "id".into(),
            command_id: "cmd".into(),
            files: vec![PluginFile {
                path: "/in/0/photo.jpg".into(),
                source: "local".into(),
                is_directory: false,
                virtual_path: Some("/in/0/photo.jpg".into()),
                file_name: None,
            }],
            work_directory: "/work".into(),
            parameters: Some(params),
            culture: "zh-CN".into(),
        };

        assert_eq!(inv.param_str("name"), Some("demo"));
        assert_eq!(inv.param_bool("enabled"), Some(true));
        assert_eq!(inv.param_i64("count"), Some(42));
        assert_eq!(inv.param_f64("ratio"), Some(1.5));
        assert_eq!(inv.files[0].display_name(), "photo.jpg");
        assert_eq!(inv.files[0].effective_path(), "/in/0/photo.jpg");
    }

    #[test]
    fn host_response_types_deserialize_camel_case() {
        let stat: FsStat = serde_json::from_value(json!({
            "exists": true,
            "isDirectory": false,
            "size": 2048
        }))
        .unwrap();
        assert!(stat.exists && !stat.is_directory && stat.size == 2048);

        let entry: ZipEntry = serde_json::from_value(json!({
            "name": "dir/file.txt",
            "length": 100,
            "compressedLength": 55
        }))
        .unwrap();
        assert_eq!(entry.name, "dir/file.txt");
        assert_eq!(entry.compressed_length, 55);

        let exif: ExifInfo = serde_json::from_value(json!({
            "width": 4000,
            "height": 3000,
            "orientation": 1,
            "make": "Sony",
            "focalLength35mm": "50"
        }))
        .unwrap();
        assert_eq!(exif.make.as_deref(), Some("Sony"));
        assert_eq!(exif.focal_length_35mm.as_deref(), Some("50"));
    }

    #[test]
    fn mock_host_intercepts_host_calls_and_typed_ui_builders_work() {
        let out = mock_host::with_mock(
            |op, req| match op {
                "process.exec" => Ok(json!({
                    "notFound": false,
                    "executable": req["executable"],
                    "exitCode": 0,
                    "stdout": "r123\n",
                    "stderr": "",
                    "timedOut": false,
                    "truncated": false
                })),
                "storage.get" => Ok(json!({ "value": "cached-val" })),
                _ => Err(format!("unexpected op {op}")),
            },
            || {
                let res = host::process_exec("svn", &["info"], Some("/repo"), Some(10)).unwrap();
                assert_eq!(res.exit_code, 0);
                assert_eq!(res.stdout, "r123\n");
                host::storage_get("k").unwrap()
            },
        );
        assert_eq!(out.as_deref(), Some("cached-val"));

        let node = ui::split_pane(true, &["240", "*"], &[180.0, 260.0], vec![
            ui::card("8", vec![ui::text("left")]),
            ui::diff_viewer("diffText", PluginUiBinding::equals("mode", json!("unified")), "empty"),
        ]);
        assert_eq!(node.node_type, "split_pane");

        let upd = SurfacePatch::new()
            .set("opacity", json!(75.0))
            .host_action(PluginHostAction::open_plugin_settings())
            .build();
        assert_eq!(upd.patch_data.unwrap()["opacity"], json!(75.0));
        assert_eq!(upd.host_actions.unwrap()[0].action_type, "open_plugin_settings");
    }
}
