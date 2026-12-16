use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::BTreeMap;

#[link(wasm_import_module = "macexplorer")]
extern "C" {
    fn host_call(op_ptr: i32, op_len: i32, req_ptr: i32, req_len: i32) -> i32;
    fn host_read_response(dst_ptr: i32, dst_len: i32) -> i32;
    fn host_progress(json_ptr: i32, json_len: i32);
    fn host_log(level: i32, msg_ptr: i32, msg_len: i32);
}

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

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginPreparation {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub configuration: Option<PluginConfiguration>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub form: Option<PluginFormSchema>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub panel: Option<PluginPanelSchema>,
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

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct HostCallEnvelope {
    ok: bool,
    result: Option<Value>,
    error: Option<String>,
}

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

pub mod host {
    use super::*;

    pub fn hash_file(algorithm: &str, virtual_path: &str) -> Result<String, String> {
        let res = call_host("hash.file", &json!({ "algorithm": algorithm, "path": virtual_path }))?;
        res.get("hex")
            .and_then(|v| v.as_str())
            .map(|s| s.to_string())
            .ok_or_else(|| "Missing hash hex".to_string())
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
