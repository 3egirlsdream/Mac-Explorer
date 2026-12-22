use serde::{Deserialize, Serialize};

use crate::{default_culture, PluginFile};

pub const PREVIEW_FEATURES: &[&str] = &["preview-v1", "stateless-render"];

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginPreviewOpenRequest {
    pub session_id: String,
    pub provider_id: String,
    pub file: PluginFile,
    pub viewport_width_px: i32,
    pub viewport_height_px: i32,
    pub scale_factor: f64,
    #[serde(default = "default_culture")]
    pub culture: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginPreviewPageInfo {
    pub index: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub width_px: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub height_px: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub label: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginPreviewOpenResult {
    pub page_count: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub default_aspect_ratio: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub pages: Option<Vec<PluginPreviewPageInfo>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub title: Option<String>,
    #[serde(default = "default_supports_zoom")]
    pub supports_zoom: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub warnings: Option<Vec<String>>,
}

fn default_supports_zoom() -> bool {
    true
}

/// Self-contained stateless page render request.
/// Deliberately carries no `theme` field: the host owns UI chrome and dynamic theme brushes.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginPreviewRenderRequest {
    pub session_id: String,
    pub provider_id: String,
    pub file: PluginFile,
    pub page_index: i32,
    pub target_width_px: i32,
    pub target_height_px: i32,
    pub scale_factor: f64,
    pub output_dir: String,
    pub render_seq: i64,
    #[serde(default = "default_culture")]
    pub culture: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginPreviewRenderResult {
    pub path: String,
    pub width_px: i32,
    pub height_px: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub format: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub page_aspect_ratio: Option<f64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginPreviewCloseRequest {
    pub session_id: String,
    pub provider_id: String,
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn preview_render_request_is_self_contained_and_has_no_theme_field() {
        let req = PluginPreviewRenderRequest {
            session_id: "s1".to_string(),
            provider_id: "main-preview".to_string(),
            file: PluginFile {
                path: "/work/.preview-in/s1/sample.mepvw".to_string(),
                source: "local".to_string(),
                is_directory: false,
                virtual_path: Some("/work/.preview-in/s1/sample.mepvw".to_string()),
                file_name: Some("sample.mepvw".to_string()),
            },
            page_index: 0,
            target_width_px: 1024,
            target_height_px: 768,
            scale_factor: 2.0,
            output_dir: "/work/preview/s1".to_string(),
            render_seq: 1,
            culture: "zh-CN".to_string(),
        };
        let encoded = serde_json::to_value(&req).unwrap();
        assert_eq!(encoded["file"]["virtualPath"], "/work/.preview-in/s1/sample.mepvw");
        assert!(encoded.get("theme").is_none());

        let parsed: PluginPreviewRenderResult = serde_json::from_value(json!({
            "path": "/work/preview/s1/page-0.png",
            "widthPx": 1024,
            "heightPx": 768,
            "format": "png"
        }))
        .unwrap();
        assert_eq!(parsed.path, "/work/preview/s1/page-0.png");
    }
}
